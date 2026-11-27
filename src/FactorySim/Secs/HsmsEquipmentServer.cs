using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace FactorySim.Secs;

/// <summary>
/// HSMS (SEMI E37) passive side over the machines' PlcMemory: the PLC image tunnel of PlcImageTunnel, device ID = session ID, one HSMS-SS session
/// per connection. NOT CONNECTED → NOT SELECTED (accepted) → SELECTED (Select.req). A data message before Select is answered with Reject.req reason 4, a
/// connection not selected within T7 is closed, Linktest is answered in either state, Separate.req closes. Deselect is not served (Reject, SType not supported).
/// Messages: S1F13/14, S1F3/4, S2F41/42 from the host; S6F11 to the host each time a device's image changed since the last report (a snapshot of PlcMemory
/// compared every ReportPeriod, PlcMemory having no change event), for every device the host established communication with (S1F13). S6F12 is read and not
/// waited for. Anything else with the W bit is aborted (function 0). A host write is checked with the same ownership rule as OPC UA and SLMP (HCACK 3, nothing
/// written). A malformed frame (a length past MaxMessageLength or under the header, a message not complete within T8, a body that is not one SECS-II item)
/// ends that connection only; the server keeps accepting.
/// Not GEM: no communication or control state model, no event or report definitions, no alarms, traces or spooling (docs/plc-map.md).
/// SECURITY: HSMS has no authentication; anything that reaches the port reads every device and writes the host area. The listener binds 127.0.0.1 only and
/// has no setting to widen it, and FactorySim starts it only when FactorySim:Hsms:Port is set. Never expose this port to another network.
/// </summary>
public sealed class HsmsEquipmentServer : IAsyncDisposable
{
    readonly IReadOnlyDictionary<ushort, (PlcMemory Memory, PlcMap Map)> _devices;
    readonly int _requestedPort;
    readonly List<TcpClient> _clients = [];
    readonly List<Task> _sessions = [];

    /// <summary>Sessions still kept: the running ones, plus any that ended since the last accept (each accept drops the ended ones).</summary>
    public int SessionCount { get { lock (_clients) return _sessions.Count; } }

    /// <summary>An ended session task; its fault, if any, was logged when it happened and is observed here so it never surfaces again.</summary>
    static bool Ended(Task session)
    {
        if (!session.IsCompleted) return false;
        _ = session.Exception;
        return true;
    }
    TcpListener? _listener;
    CancellationTokenSource? _stop;
    Task? _accepting;

    /// <param name="port">0 takes a free port (Port tells which once started).</param>
    public HsmsEquipmentServer(IReadOnlyDictionary<ushort, (PlcMemory Memory, PlcMap Map)> devices, int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        foreach (var (id, (_, map)) in devices)
        {
            if (id is 0 or Hsms.ControlSession) throw new ArgumentException($"HSMS 장치 ID {id} 는 쓸 수 없습니다(1~65534).", nameof(devices));
            // the largest message is the image report: both images and about 40 bytes of list and header around them
            if (Hsms.HeaderLength + 64 + (map.BitCount + 7) / 8 + map.WordCount * 2 > Hsms.MaxMessageLength)
                throw new ArgumentException($"장치 {id} 의 맵 {map.Name} 이미지가 HSMS 메시지 한도 {Hsms.MaxMessageLength}바이트를 넘습니다.", nameof(devices));
        }
        _devices = devices;
        _requestedPort = port;
    }

    /// <summary>Called with each host bit right after it landed in PlcMemory, like SlmpServer.HostBitWritten. Must return at once.</summary>
    public Action<ushort, int, bool>? HostBitWritten { get; init; }

    /// <summary>Test hook: called after an S2F41 was applied, before its S2F42 goes out. True closes the connection unanswered (a link lost mid-write).</summary>
    public Func<HsmsMessage, bool>? CutAfterApply { get; init; }

    /// <summary>Where a retried accept and a session that ended with an unexpected exception are reported (warnings). Nothing by default.</summary>
    public ILogger Log { get; init; } = NullLogger.Instance;

    public TimeSpan T7 { get; init; } = Hsms.T7;
    public TimeSpan T8 { get; init; } = Hsms.T8;
    /// <summary>How often each reported device's memory is compared with its last report [가정: SLMP 폴링 50 ms 와 같은 크기].</summary>
    public TimeSpan ReportPeriod { get; init; } = TimeSpan.FromMilliseconds(20);

    public int Port { get; private set; }

    public Task StartAsync()
    {
        if (_listener is not null) throw new InvalidOperationException("HSMS 서버가 이미 켜져 있습니다.");
        var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _stop = new CancellationTokenSource();
        _accepting = AcceptAsync(listener, _stop.Token);
        return Task.CompletedTask;
    }

    /// <summary>Stops listening and closes every connection, so a host sees the link go. As SlmpServer.StopAsync: a faulted session neither throws here nor skips the cleanup.</summary>
    public async Task StopAsync()
    {
        if (_listener is not { } listener) return;
        Volatile.Write(ref _listener, null);
        listener.Stop();
        try
        {
            await _stop!.CancelAsync();
            lock (_clients) foreach (var c in _clients) c.Dispose();
            try { await _accepting!; } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException) { }
            Task[] sessions;
            lock (_clients) sessions = [.. _sessions];
            foreach (var session in sessions)
                try { await session; } catch { /* the session's link is gone either way; one bad session must not stop the others' cleanup */ }
        }
        finally
        {
            lock (_clients) { _clients.Clear(); _sessions.Clear(); }
            _stop!.Dispose();
            _stop = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _listener), listener))
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (SocketException e) when (!ct.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _listener), listener))
            {
                Log.LogWarning(e, "HSMS 연결 받기가 실패했습니다({Error}). 50ms 뒤 다시 받습니다", e.SocketErrorCode);
                await Task.Delay(50, ct);
                continue;
            }
            client.NoDelay = true;
            lock (_clients)
            {
                _sessions.RemoveAll(Ended); // carry note C25: a session that ended is not kept until the server stops
                _clients.Add(client);
                _sessions.Add(new Session(this, client).RunAsync(ct));
            }
        }
    }

    /// <summary>One connection. Every message out goes while holding _send; an S2F41 is applied and answered while holding it too, and S1F4 and the report loop
    /// take their snapshots while holding it, so images reach the host in the order they were taken, and a report taken before a host write reaches the host
    /// before that write's S2F42 while one taken after includes it.</summary>
    sealed class Session(HsmsEquipmentServer server, TcpClient client)
    {
        readonly SemaphoreSlim _send = new(1, 1);
        readonly Dictionary<ushort, (bool[] Bits, ushort[] Words)?> _reported = [];
        NetworkStream _stream = null!;
        volatile bool _selected;
        uint _dataId, _systemBytes;

        public async Task RunAsync(CancellationToken stop)
        {
            await Task.Yield();
            using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
            try
            {
                _stream = client.GetStream();
                _ = CloseIfNotSelectedAsync(end.Token);
                var reporting = ReportAsync(end.Token);
                try { await ReceiveAsync(end.Token); }
                finally
                {
                    await end.CancelAsync();
                    try { await reporting; } catch (Exception e) when (Ends(e)) { }
                }
            }
            catch (Exception e) when (Ends(e)) { }
            catch (Exception e)
            {
                // an exception no catch above knows (a HostBitWritten callback that threw): the connection ends, the server stays up, and it is said once here
                server.Log.LogWarning(e, "HSMS 세션이 예기치 않은 오류로 끝났습니다. 연결을 닫고 서버는 계속 받습니다");
                throw;
            }
            finally
            {
                client.Dispose();
                lock (server._clients) server._clients.Remove(client);
            }
        }

        static bool Ends(Exception e) => e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or FormatException or TimeoutException;

        async Task CloseIfNotSelectedAsync(CancellationToken ct)
        {
            try { await Task.Delay(server.T7, ct); } catch (OperationCanceledException) { return; }
            if (!_selected) client.Dispose(); // T7: a host that connects and never selects does not hold the connection
        }

        async Task ReceiveAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var m = Hsms.Parse(await Hsms.ReadMessageAsync(_stream, server.T8, ct));
                var h = m.Header;
                if (h.PType != 0) { await SendAsync(Hsms.Reject(h, Hsms.RejectPTypeNotSupported), ct); continue; }
                switch (h.SType)
                {
                    case Hsms.STypeData when !_selected:
                        await SendAsync(Hsms.Reject(h, Hsms.RejectNotSelected), ct);
                        break;
                    case Hsms.STypeData:
                        await DataAsync(m, ct);
                        break;
                    case Hsms.STypeSelectReq:
                        var status = _selected ? Hsms.SelectAlreadyActive : Hsms.SelectOk;
                        _selected = true;
                        await SendAsync(Hsms.Control(Hsms.STypeSelectRsp, h.SystemBytes, status), ct);
                        break;
                    case Hsms.STypeLinktestReq:
                        await SendAsync(Hsms.Control(Hsms.STypeLinktestRsp, h.SystemBytes), ct);
                        break;
                    case Hsms.STypeSeparateReq:
                        return;
                    case Hsms.STypeRejectReq:
                        server.Log.LogDebug("HSMS 호스트가 메시지를 거부했습니다(이유 {Reason}, sys {Sys})", h.Byte3, h.SystemBytes);
                        break;
                    case Hsms.STypeSelectRsp or Hsms.STypeDeselectRsp or Hsms.STypeLinktestRsp:
                        await SendAsync(Hsms.Reject(h, Hsms.RejectTransactionNotOpen), ct); // this side never asks for them
                        break;
                    default:
                        await SendAsync(Hsms.Reject(h, Hsms.RejectSTypeNotSupported), ct);
                        break;
                }
            }
        }

        async Task DataAsync(HsmsMessage m, CancellationToken ct)
        {
            var h = m.Header;
            if (!h.ReplyExpected) return; // S6F12 and any other message that wants no answer
            if (!server._devices.TryGetValue(h.SessionId, out var device))
            {
                await SendAsync(Abort(h), ct);
                return;
            }
            switch ((h.Stream, h.Function))
            {
                case (1, 13):
                    await _send.WaitAsync(ct);
                    try
                    {
                        _reported[h.SessionId] = null; // the next report pass sends the current image
                        await _stream.WriteAsync(Hsms.Reply(h, PlcImageTunnel.EstablishAnswer()), ct);
                    }
                    finally { _send.Release(); }
                    break;
                case (1, 3):
                    // the snapshot is taken while holding _send like a report's, so images reach the host in the order they were taken
                    await _send.WaitAsync(ct);
                    try
                    {
                        var (bits, words) = Snapshot(device.Memory);
                        await _stream.WriteAsync(Hsms.Reply(h, PlcImageTunnel.StatusAnswer(m.Body, bits, words)), ct);
                    }
                    finally { _send.Release(); }
                    break;
                case (2, 41):
                    await _send.WaitAsync(ct);
                    try
                    {
                        var hcack = Write(h.SessionId, device.Memory, device.Map, PlcImageTunnel.ReadCommand(m.Body));
                        if (server.CutAfterApply?.Invoke(m) == true)
                        {
                            client.Dispose();
                            return;
                        }
                        await _stream.WriteAsync(Hsms.Reply(h, PlcImageTunnel.CommandAnswer(hcack)), ct);
                    }
                    finally { _send.Release(); }
                    break;
                default:
                    await SendAsync(Abort(h), ct);
                    break;
            }
        }

        static byte[] Abort(HsmsHeader h) => Hsms.Data(h.SessionId, h.Stream, 0, false, h.SystemBytes, null);

        /// <summary>One image of the memory, bits and words under one lock (PlcMemory.Snapshot): what S1F4 and S6F11 carry is a single moment of the PLC (carry note C20).</summary>
        static (bool[] Bits, ushort[] Words) Snapshot(PlcMemory memory) => memory.Snapshot();

        /// <summary>Applies one host write after checking every address it touches: a refused write changes nothing.</summary>
        byte Write(ushort deviceId, PlcMemory memory, PlcMap map, SecsWriteCommand? command)
        {
            if (command is null) return PlcImageTunnel.HcackBadParameter;
            var host = new PlcView(memory, PlcWriter.Host, map);
            var (address, data) = (command.Address, command.Data);
            switch (command.Rcmd)
            {
                case PlcImageTunnel.WriteBits:
                    if (address < 0 || data.Length == 0 || address + data.Length > memory.BitCount) return PlcImageTunnel.HcackBadParameter;
                    for (var i = 0; i < data.Length; i++)
                        if (data[i] > 1 || map.OwnerOfBit(address + i) != PlcWriter.Host) return PlcImageTunnel.HcackBadParameter;
                    for (var i = 0; i < data.Length; i++)
                    {
                        host.SetBit(address + i, data[i] == 1);
                        server.HostBitWritten?.Invoke(deviceId, address + i, data[i] == 1);
                    }
                    return PlcImageTunnel.HcackOk;
                case PlcImageTunnel.WriteWords:
                    if (address < 0 || data.Length == 0 || data.Length % 2 != 0 || address + data.Length / 2 > memory.WordCount) return PlcImageTunnel.HcackBadParameter;
                    if (map.OwnerOfWords(address, data.Length / 2) != PlcWriter.Host) return PlcImageTunnel.HcackBadParameter;
                    host.SetWords(address, Hsms.UnpackWords(data));
                    return PlcImageTunnel.HcackOk;
                default:
                    return PlcImageTunnel.HcackNoSuchCommand;
            }
        }

        /// <summary>Every ReportPeriod: for each device the host established, an S6F11 if its image differs from the last one reported.</summary>
        async Task ReportAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(server.ReportPeriod);
            while (await timer.WaitForNextTickAsync(ct))
            {
                await _send.WaitAsync(ct);
                try
                {
                    foreach (var id in _reported.Keys.ToArray())
                    {
                        var now = Snapshot(server._devices[id].Memory);
                        if (_reported[id] is { } last && last.Bits.AsSpan().SequenceEqual(now.Bits) && last.Words.AsSpan().SequenceEqual(now.Words)) continue;
                        await _stream.WriteAsync(Hsms.Data(id, 6, 11, true, ++_systemBytes, PlcImageTunnel.Report(++_dataId, now.Bits, now.Words)), ct);
                        _reported[id] = now;
                    }
                }
                finally { _send.Release(); }
            }
        }

        async Task SendAsync(byte[] frame, CancellationToken ct)
        {
            await _send.WaitAsync(ct);
            try { await _stream.WriteAsync(frame, ct); }
            finally { _send.Release(); }
        }
    }
}
