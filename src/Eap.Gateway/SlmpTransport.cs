using System.Net.Sockets;
using ProvingLine.Contracts.Plc;

namespace Eap.Gateway;

/// <summary>
/// One machine over SLMP 3E binary (MC protocol), batch read 0401 and batch write 1401 on B and W, station = the machine's number on the server.
/// One TCP connection; every request and its response hold the wire (one SemaphoreSlim), so a host write and a poll never interleave on it.
/// Reads and the poll are asynchronous: each waits at most the SLMP monitoring time (a linked token; the socket's ReceiveTimeout does not reach an async read)
/// and then throws TimeoutException, a link failure. Host writes stay synchronous, as IPlcTransport says, and use the socket's own timeouts.
/// SLMP has no subscription: every poll period the bits are read, and a change wakes the worker, like the OPC UA subscription does. As there, the poll carries
/// no data the worker trusts: the worker reads again itself.
/// Reads: bits B0 onward, BitCount points in bit units; words W0 onward, WordCount points in word units (within the 960-point batch limit).
/// SECURITY: SLMP has no authentication. Talk only to a server on this machine (FactorySim binds 127.0.0.1); never route it over another network.
/// </summary>
public sealed class SlmpTransport : IPlcTransport
{
    /// <summary>Bit poll period [가정: 관행 100–500 ms 는 E, 출처 없음].</summary>
    public static readonly TimeSpan DefaultPoll = TimeSpan.FromMilliseconds(50);

    readonly string _host;
    readonly int _port;
    readonly byte _station;
    readonly Action _wake;
    readonly ILogger _log;
    readonly TimeSpan _poll;
    readonly SemaphoreSlim _wire = new(1, 1);
    TcpClient? _tcp;
    volatile NetworkStream? _stream;
    CancellationTokenSource? _polling;
    volatile bool _linkLost = true;

    public SlmpTransport(string endpoint, byte station, PlcMap map, Action wake, ILogger log, TimeSpan poll)
    {
        (_host, _port) = ParseEndpoint(endpoint);
        if (station is < 1 or > Slmp.MaxStation) throw new ArgumentOutOfRangeException(nameof(station), $"SLMP 국번 {station} 은 1~{Slmp.MaxStation} 밖입니다.");
        if (map.WordCount > Slmp.MaxWordPoints) throw new ArgumentException($"맵 {map.Name} 의 워드 {map.WordCount}개는 한 번에 읽는 {Slmp.MaxWordPoints}점을 넘습니다.", nameof(map));
        _station = station; _wake = wake; _log = log; _poll = poll;
        Map = map;
        Mirror = new PlcMemory(map.BitCount, map.WordCount);
        Host = new SlmpHostView(this, Mirror, map);
    }

    public PlcMap Map { get; }
    public PlcMemory Mirror { get; }
    public PlcView Host { get; }
    public bool Connected => !_linkLost && _tcp is { Connected: true };

    public bool IsLinkFailure(Exception e) => e is IOException or SocketException or ObjectDisposedException or TimeoutException;

    public async Task ConnectAsync(CancellationToken ct)
    {
        Drop();
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(_host, _port, ct);
            // A server that stops answering: the read times out after the monitoring timer, which is a link failure.
            tcp.ReceiveTimeout = tcp.SendTimeout = (int)Slmp.MonitoringTime.TotalMilliseconds;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
        _stream = tcp.GetStream();
        _tcp = tcp;
        _linkLost = false;
        var polling = new CancellationTokenSource();
        _polling = polling;
        _ = PollAsync(polling.Token);
        _log.LogInformation("국번 {Station}: SLMP 연결됨 {Host}:{Port}", _station, _host, _port);
    }

    public void Drop()
    {
        _linkLost = true;
        var polling = Interlocked.Exchange(ref _polling, null);
        try { polling?.Cancel(); } catch (ObjectDisposedException) { }
        polling?.Dispose();
        // Without holding the wire: closing the socket is what ends a read that is stuck on it.
        var tcp = Interlocked.Exchange(ref _tcp, null);
        _stream = null;
        try { tcp?.Dispose(); }
        catch (Exception e) when (IsLinkFailure(e)) { _log.LogDebug(e, "SLMP 연결 정리 중 오류"); }
    }

    public async Task<bool[]> ReadBitsAsync(CancellationToken ct)
    {
        var bits = await ReadBitsCoreAsync(ct);
        for (var i = 0; i < bits.Length; i++) Mirror.SetBit(i, bits[i]);
        return bits;
    }

    public async Task<ushort[]> ReadWordsAsync(CancellationToken ct)
    {
        var data = await ExchangeAsync(Slmp.Request(_station, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0, Map.WordCount), "워드 읽기", ct);
        var words = Slmp.UnpackWords(data);
        if (words.Length != Map.WordCount) throw new IOException($"SLMP 워드 {Map.WordCount}점을 읽었는데 {words.Length}점이 왔습니다.");
        Mirror.SetWords(0, words);
        return words;
    }

    async Task<bool[]> ReadBitsCoreAsync(CancellationToken ct) =>
        Slmp.UnpackBits(await ExchangeAsync(Slmp.Request(_station, Slmp.CmdBatchRead, Slmp.SubBit, Slmp.DeviceB, 0, Map.BitCount), "비트 읽기", ct), Map.BitCount);

    /// <summary>
    /// Sends one request and reads its answer while holding the wire, at most the monitoring time. A link that closes throws IOException and one that stays
    /// silent TimeoutException (both link failures); a non-zero end code throws SlmpEndCodeException (a bug, not a link failure). If the caller cancels
    /// part way, the answer may still arrive and would be taken for the next request's, so the link is marked lost and not used again.
    /// </summary>
    async Task<byte[]> ExchangeAsync(byte[] request, string what, CancellationToken ct)
    {
        await _wire.WaitAsync(ct);
        try
        {
            var stream = _stream ?? throw new IOException("SLMP 연결이 없습니다.");
            using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(ct);
            monitoring.CancelAfter(Slmp.MonitoringTime);
            byte[] frame;
            try
            {
                await stream.WriteAsync(request, monitoring.Token);
                frame = await Slmp.ReadFrameAsync(stream, monitoring.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"국번 {_station} {what}: SLMP 감시 시간 {Slmp.MonitoringTime.TotalSeconds}초 안에 응답이 없습니다.");
            }
            catch (OperationCanceledException)
            {
                if (ReferenceEquals(_stream, stream)) _linkLost = true;
                throw;
            }
            return Answer(frame, what);
        }
        finally { _wire.Release(); }
    }

    /// <summary>The synchronous exchange of a host write: the same wire, the socket's own timeouts (the monitoring time) end a silent read with IOException.</summary>
    byte[] Exchange(byte[] request, string what)
    {
        _wire.Wait();
        try
        {
            var stream = _stream ?? throw new IOException("SLMP 연결이 없습니다.");
            stream.Write(request);
            return Answer(Slmp.ReadFrame(stream), what);
        }
        finally { _wire.Release(); }
    }

    byte[] Answer(byte[] frame, string what)
    {
        var (endCode, data) = Slmp.ParseResponse(frame);
        if (endCode != Slmp.EndOk) throw new SlmpEndCodeException(endCode, $"국번 {_station} {what}");
        return data;
    }

    /// <summary>Reads the bits every poll period and wakes the worker when they changed. A broken link wakes it too, so it reconnects at once.</summary>
    async Task PollAsync(CancellationToken ct)
    {
        bool[]? last = null;
        using var timer = new PeriodicTimer(_poll);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var bits = await ReadBitsCoreAsync(ct);
                if (last is not null && !bits.AsSpan().SequenceEqual(last)) _wake();
                last = bits;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (IsLinkFailure(e) || e is SlmpEndCodeException or FormatException)
        {
            if (ct.IsCancellationRequested) return; // dropped while reading: the link was closed on purpose
            _log.LogDebug(e, "국번 {Station}: SLMP 폴링 중 연결 끊김", _station);
            _linkLost = true;
            _wake();
        }
    }

    void Write(byte[] request, string what) => Exchange(request, what);

    /// <summary>Writes over SLMP after PlcView checked ownership; the server checks it again. Synchronous on purpose: the order of host writes is the protocol.</summary>
    sealed class SlmpHostView(SlmpTransport t, PlcMemory mirror, PlcMap map) : PlcView(mirror, PlcWriter.Host, map)
    {
        public override void SetBit(int address, bool value)
        {
            base.SetBit(address, value);
            t.Write(Slmp.Request(t._station, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, address, 1, Slmp.PackBits([value])), $"B{address:X} 쓰기");
        }

        public override void SetWords(int address, ReadOnlySpan<ushort> values)
        {
            base.SetWords(address, values);
            t.Write(Slmp.Request(t._station, Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW, address, values.Length, Slmp.PackWords(values)), $"W{address:X} 쓰기");
        }
    }

    static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint.AsSpan(colon + 1), out var port) || port is < 1 or > 65535)
            throw new ArgumentException($"SLMP 주소 '{endpoint}' 는 host:port 형식이 아닙니다(예 127.0.0.1:48510).", nameof(endpoint));
        return (endpoint[..colon], port);
    }

    public ValueTask DisposeAsync()
    {
        Drop();
        return ValueTask.CompletedTask;
    }
}
