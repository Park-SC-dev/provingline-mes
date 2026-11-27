using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Slmp;

using Slmp = ProvingLine.Contracts.Plc.Slmp; // the frame encoder, not this namespace

/// <summary>
/// SLMP 3E binary server over the machines' PlcMemory: batch read 0401 and batch write 1401 on B (bits) and W (words), one station per machine.
/// The same ownership rule as the OPC UA node manager: the host may write only host-owned bits and words (PlcMap.OwnerOfBit/OwnerOfWords), checked before
/// anything is written, so a refused write (EndWriteRefused) changes nothing. An unknown station or a range past the memory answers EndOutOfRange.
/// SECURITY: SLMP has no authentication; anything that reaches the port reads and writes the host area. The listener binds 127.0.0.1 only and has no setting
/// to widen it. Never expose this port to another network.
/// </summary>
public sealed class SlmpServer : IAsyncDisposable
{
    readonly IReadOnlyDictionary<byte, (PlcMemory Memory, PlcMap Map)> _stations;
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
    public SlmpServer(IReadOnlyDictionary<byte, (PlcMemory Memory, PlcMap Map)> stations, int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        _stations = stations;
        _requestedPort = port;
    }

    /// <summary>Called with each host bit right after it landed in PlcMemory, like OpcMachine.HostBitWritten. Must return at once.</summary>
    public Action<byte, int, bool>? HostBitWritten { get; init; }

    /// <summary>Test hook: called after a request was applied, before its answer goes out. True closes the connection unanswered (a link lost mid-write).</summary>
    public Func<SlmpRequest, bool>? CutAfterApply { get; init; }

    /// <summary>Where a retried accept and a session that ended with an unexpected exception are reported (warnings). Nothing by default.</summary>
    public ILogger Log { get; init; } = NullLogger.Instance;

    public int Port { get; private set; }

    public Task StartAsync()
    {
        if (_listener is not null) throw new InvalidOperationException("SLMP 서버가 이미 켜져 있습니다.");
        var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _stop = new CancellationTokenSource();
        _accepting = AcceptAsync(listener, _stop.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops listening and closes every connection, so a client sees the link go. The listener stops before the first await, so a caller on a session's
    /// thread (a test's CutAfterApply) knows no new connection is accepted once this returns its task. A session that ended with an unexpected exception
    /// does not make this throw and does not skip the cleanup.
    /// </summary>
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

    /// <summary>Accepts until stopped. A transient accept error (a client reset before accept completed, too many open files) does not end the server.</summary>
    async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Listening(listener))
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (SocketException e) when (!ct.IsCancellationRequested && Listening(listener))
            {
                LogAcceptRetry(Log, e);
                await Task.Delay(AcceptRetryDelay, ct);
                continue;
            }
            client.NoDelay = true;
            lock (_clients)
            {
                _sessions.RemoveAll(Ended); // carry note C25: a session that ended is not kept until the server stops
                _clients.Add(client);
                _sessions.Add(ServeAsync(client, ct));
            }
        }
    }

    /// <summary>False once StopAsync took this listener away (it clears the field before it stops the listener), so its accept error ends the loop.</summary>
    bool Listening(TcpListener listener) => ReferenceEquals(Volatile.Read(ref _listener), listener);

    static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>A transient accept error, retried after AcceptRetryDelay: one warning per retry, so a listener that keeps failing shows in the log.</summary>
    public static void LogAcceptRetry(ILogger log, SocketException e) =>
        log.LogWarning(e, "SLMP 연결 받기가 실패했습니다({Error}). {Delay}ms 뒤 다시 받습니다", e.SocketErrorCode, AcceptRetryDelay.TotalMilliseconds);

    /// <summary>One connection: one request, one answer, in order. A malformed frame or a closed link ends the connection; the client connects again.</summary>
    async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            var stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                var request = Slmp.ParseRequest(await Slmp.ReadFrameAsync(stream, ct));
                var answer = Handle(request);
                if (CutAfterApply?.Invoke(request) == true) return;
                await stream.WriteAsync(answer, ct);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or FormatException) { }
        catch (Exception e)
        {
            // an exception no catch above knows (a HostBitWritten callback that threw): the connection ends unanswered, the server stays up, and it is said once
            // here, when it happens; StopAsync later swallows the faulted task without a second word
            Log.LogWarning(e, "SLMP 세션이 예기치 않은 오류로 끝났습니다. 연결을 닫고 서버는 계속 받습니다");
            throw;
        }
        finally
        {
            client.Dispose();
            lock (_clients) _clients.Remove(client);
        }
    }

    byte[] Handle(SlmpRequest r)
    {
        if (!_stations.TryGetValue(r.Station, out var station)) return Slmp.ErrorResponse(r, Slmp.EndOutOfRange);
        var (memory, map) = station;
        return (r.Command, r.Subcommand, r.Device) switch
        {
            (Slmp.CmdBatchRead, Slmp.SubBit, Slmp.DeviceB) => Inside(r, memory.BitCount, Slmp.MaxBitPoints)
                ? Slmp.Response(r.Station, Slmp.EndOk, Slmp.PackBits(memory.GetBits().AsSpan(r.Head, r.Points)))
                : Slmp.ErrorResponse(r, Slmp.EndOutOfRange),
            (Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW) => Inside(r, memory.WordCount, Slmp.MaxWordPoints)
                ? Slmp.Response(r.Station, Slmp.EndOk, Slmp.PackWords(memory.GetWords(r.Head, r.Points)))
                : Slmp.ErrorResponse(r, Slmp.EndOutOfRange),
            (Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB) => WriteBits(r, memory, map),
            (Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW) => WriteWords(r, memory, map),
            _ => Slmp.ErrorResponse(r, Slmp.EndUnsupported),
        };
    }

    byte[] WriteBits(SlmpRequest r, PlcMemory memory, PlcMap map)
    {
        if (!Inside(r, memory.BitCount, Slmp.MaxBitPoints) || r.Data.Length != (r.Points + 1) / 2) return Slmp.ErrorResponse(r, Slmp.EndOutOfRange);
        bool[] bits;
        try { bits = Slmp.UnpackBits(r.Data, r.Points); }
        catch (FormatException) { return Slmp.ErrorResponse(r, Slmp.EndOutOfRange); }
        // Ownership of every bit first, so a refused write changes nothing.
        for (var i = 0; i < r.Points; i++)
            if (map.OwnerOfBit(r.Head + i) != PlcWriter.Host) return Slmp.ErrorResponse(r, Slmp.EndWriteRefused);
        var host = new PlcView(memory, PlcWriter.Host, map);
        for (var i = 0; i < r.Points; i++)
        {
            host.SetBit(r.Head + i, bits[i]);
            HostBitWritten?.Invoke(r.Station, r.Head + i, bits[i]);
        }
        return Slmp.Response(r.Station, Slmp.EndOk);
    }

    static byte[] WriteWords(SlmpRequest r, PlcMemory memory, PlcMap map)
    {
        if (!Inside(r, memory.WordCount, Slmp.MaxWordPoints) || r.Data.Length != r.Points * 2) return Slmp.ErrorResponse(r, Slmp.EndOutOfRange);
        if (map.OwnerOfWords(r.Head, r.Points) != PlcWriter.Host) return Slmp.ErrorResponse(r, Slmp.EndWriteRefused);
        new PlcView(memory, PlcWriter.Host, map).SetWords(r.Head, Slmp.UnpackWords(r.Data));
        return Slmp.Response(r.Station, Slmp.EndOk);
    }

    static bool Inside(SlmpRequest r, int size, int maxPoints) => r.Points is > 0 && r.Points <= maxPoints && r.Head + r.Points <= size;
}
