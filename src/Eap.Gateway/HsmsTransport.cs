using System.Collections.Concurrent;
using System.Net.Sockets;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace Eap.Gateway;

/// <summary>
/// One machine over HSMS (SEMI E37), the active side: a PLC image tunnel, not GEM. Connect: TCP, Select.req (T6), S1F13 (T3), S1F3 for the
/// current image (T3). Then the equipment sends S6F11 each time its image changed; each one replaces the image here, is acknowledged with S6F12 and wakes
/// the worker. ReadBitsAsync and ReadWordsAsync copy the last image into Mirror without a round trip. A host write is one S2F41 waited for synchronously
/// (CommandTimeout, shorter than T3), so the order of host writes on the wire is the order of the calls (payload, checksum, request bit). HCACK other than 0, or an aborted command
/// (function 0), throws SecsCommandRefusedException: a bug to report, not a link failure.
/// One socket, one receive loop, replies matched to requests by system bytes. Linktest every LinktestPeriod (T6). A closed link, a reply not in time (T3, T6),
/// a Reject.req, a Separate.req or a message this side cannot read marks the link lost and wakes the worker, which connects again (IsLinkFailure).
/// The equipment reports in the order it applied the writes: an S6F11 taken before a host write arrives before that write's S2F42, so the image here takes
/// the written value once the S2F42 came, and a later S6F11 carries it anyway.
/// SECURITY: HSMS has no authentication. Talk only to a server on this machine (FactorySim binds 127.0.0.1); never route it over another network.
/// </summary>
public sealed class HsmsTransport : IPlcTransport
{
    readonly string _host;
    readonly int _port;
    readonly ushort _device;
    readonly Action _wake;
    readonly ILogger _log;
    readonly object _gate = new();
    bool[] _bits;
    ushort[] _words;
    /// <summary>Which link's message the image came from, and that message's place in the link's arrival order: an older image never replaces a newer one.</summary>
    Link? _imageLink;
    long _imageArrival;
    int _systemBytes;
    volatile Link? _link;

    /// <summary>One TCP connection and what belongs to it alone, so a loop of an old connection never touches a new one.</summary>
    sealed class Link(TcpClient tcp, TimeSpan writeTimeout)
    {
        public readonly TcpClient Tcp = tcp;
        // a synchronous write (a host command) to an equipment that stopped reading ends after writeTimeout instead of waiting for the TCP buffer (carry note C21)
        public readonly NetworkStream Stream = Stalls(tcp.GetStream(), writeTimeout);

        static NetworkStream Stalls(NetworkStream s, TimeSpan writeTimeout)
        {
            s.WriteTimeout = (int)writeTimeout.TotalMilliseconds;
            return s;
        }

        public readonly CancellationTokenSource Stop = new();
        public readonly SemaphoreSlim Send = new(1, 1);
        public readonly ConcurrentDictionary<uint, TaskCompletionSource<(HsmsMessage Message, long Arrival)>> Pending = new();
        public volatile bool Ready, Lost;
        /// <summary>Messages received so far; only the receive loop counts.</summary>
        public long Received;

        /// <summary>Every request still waiting fails with IOException: the link it was sent on is gone.</summary>
        public void Fail(Exception why)
        {
            Lost = true;
            foreach (var key in Pending.Keys)
                if (Pending.TryRemove(key, out var waiting)) waiting.TrySetException(new IOException($"HSMS 연결이 끊겼습니다: {why.Message}", why));
        }
    }

    public HsmsTransport(string endpoint, ushort deviceId, PlcMap map, Action wake, ILogger log)
    {
        (_host, _port) = ParseEndpoint(endpoint);
        if (deviceId is 0 or Hsms.ControlSession) throw new ArgumentOutOfRangeException(nameof(deviceId), $"HSMS 장치 ID {deviceId} 는 쓸 수 없습니다(1~65534).");
        _device = deviceId; _wake = wake; _log = log;
        Map = map;
        Mirror = new PlcMemory(map.BitCount, map.WordCount);
        Host = new HsmsHostView(this, Mirror, map);
        _bits = new bool[map.BitCount];
        _words = new ushort[map.WordCount];
    }

    public TimeSpan T3 { get; init; } = Hsms.T3;
    public TimeSpan T6 { get; init; } = Hsms.T6;
    public TimeSpan T8 { get; init; } = Hsms.T8;
    public TimeSpan LinktestPeriod { get; init; } = Hsms.LinktestPeriod;

    /// <summary>
    /// How long a host write (one S2F41, sent and answered synchronously on the worker's thread) may take: the send lock, the socket write (NetworkStream
    /// WriteTimeout) and the S2F42 each. Not T3 (45 s): the equipment is a server on this machine that applies a write in milliseconds, and a stalled one must
    /// not hold a pool thread for 45 s; past this the link is lost and the worker connects again [가정, SLMP monitoring time 4 s와 같은 크기] (carry note C21).
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public PlcMap Map { get; }
    public PlcMemory Mirror { get; }
    public PlcView Host { get; }
    public bool Connected => _link is { Ready: true, Lost: false };

    public bool IsLinkFailure(Exception e) => e is IOException or SocketException or ObjectDisposedException or TimeoutException;

    public async Task ConnectAsync(CancellationToken ct)
    {
        Drop();
        var tcp = new TcpClient { NoDelay = true };
        try { await tcp.ConnectAsync(_host, _port, ct); }
        catch
        {
            tcp.Dispose();
            throw;
        }
        var link = new Link(tcp, CommandTimeout);
        _link = link;
        _ = ReceiveAsync(link);
        try
        {
            var (select, _) = await AskAsync(link, Hsms.Control(Hsms.STypeSelectReq, NextSystemBytes(out var sys)), sys, T6, ct);
            if (select.Header.SType != Hsms.STypeSelectRsp || select.Header.Byte3 != Hsms.SelectOk)
                throw new IOException($"장치 {_device}: HSMS Select 가 받아들여지지 않았습니다(SType {select.Header.SType}, 상태 {select.Header.Byte3}).");
            var (established, _) = await AskDataAsync(link, 1, 13, PlcImageTunnel.EstablishRequest(), ct);
            if (Read(established, PlcImageTunnel.Commack) is var commack and not PlcImageTunnel.CommackOk)
                throw new IOException($"장치 {_device}: S1F14 COMMACK {commack}, 통신 수립이 거부됐습니다.");
            var (status, arrival) = await AskDataAsync(link, 1, 3, PlcImageTunnel.StatusRequest(), ct);
            var (bits, words) = Read(status, b => PlcImageTunnel.StatusImage(b, Map.BitCount, Map.WordCount));
            SetImage(link, arrival, bits, words);
            link.Ready = true;
        }
        catch
        {
            Drop();
            throw;
        }
        _ = LinktestAsync(link);
        _log.LogInformation("장치 {Device}: HSMS 연결·Select·S1F13 완료 {Host}:{Port}", _device, _host, _port);
    }

    public void Drop()
    {
        if (Interlocked.Exchange(ref _link, null) is not { } link) return;
        link.Lost = true;
        try { link.Stop.Cancel(); } catch (ObjectDisposedException) { }
        link.Fail(new IOException("연결을 정리했습니다."));
        try { link.Tcp.Dispose(); }
        catch (Exception e) when (IsLinkFailure(e)) { _log.LogDebug(e, "HSMS 연결 정리 중 오류"); }
    }

    /// <summary>
    /// The bits of the last image. ReadBitsAsync and ReadWordsAsync are two calls of the worker's protocol (bits, then words), as over SLMP and OPC UA, so a
    /// report may land between them: handshake safety rests on words never being older than the bits read before them (an image only ever replaces an older
    /// one, SetImage), not on one image per read; a torn payload is caught by the checksum and double read (carry note C20). Each read copies only its array.
    /// </summary>
    public Task<bool[]> ReadBitsAsync(CancellationToken ct)
    {
        Usable();
        bool[] bits;
        lock (_gate) bits = (bool[])_bits.Clone();
        for (var i = 0; i < bits.Length; i++) Mirror.SetBit(i, bits[i]);
        return Task.FromResult(bits);
    }

    /// <summary>The words of the last image (see ReadBitsAsync for why words never lag the bits read before them).</summary>
    public Task<ushort[]> ReadWordsAsync(CancellationToken ct)
    {
        Usable();
        ushort[] words;
        lock (_gate) words = (ushort[])_words.Clone();
        Mirror.SetWords(0, words);
        return Task.FromResult(words);
    }

    /// <summary>The image is only as good as the link that keeps it current: once the link is lost, a read is a link failure, not old data.</summary>
    Link Usable() => _link is { Ready: true, Lost: false } link ? link : throw new IOException($"장치 {_device}: HSMS 연결이 없습니다.");

    /// <summary>Takes an image from message number arrival of link, unless the link is not the current one or a later message of it already gave one. True if it changed.</summary>
    bool SetImage(Link link, long arrival, bool[] bits, ushort[] words)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(link, _link) || (ReferenceEquals(link, _imageLink) && arrival <= _imageArrival)) return false;
            var changed = !bits.AsSpan().SequenceEqual(_bits) || !words.AsSpan().SequenceEqual(_words);
            (_bits, _words, _imageLink, _imageArrival) = (bits, words, link, arrival);
            return changed;
        }
    }

    uint NextSystemBytes(out uint sys) => sys = unchecked((uint)Interlocked.Increment(ref _systemBytes));

    /// <summary>Reads a reply's body; a reply this side cannot read means the two sides do not speak the same tunnel, so the link goes (a link failure).</summary>
    T Read<T>(HsmsMessage reply, Func<SecsItem?, T> read)
    {
        try { return read(reply.Body); }
        catch (FormatException e)
        {
            _link?.Fail(e);
            throw new IOException($"장치 {_device}: {reply.Header} 를 읽지 못했습니다: {e.Message}", e);
        }
    }

    async Task<(HsmsMessage Message, long Arrival)> AskDataAsync(Link link, int stream, int function, SecsItem body, CancellationToken ct)
    {
        var (reply, arrival) = await AskAsync(link, Hsms.Data(_device, stream, function, true, NextSystemBytes(out var sys), body), sys, T3, ct);
        return (Checked(reply, stream, function), arrival);
    }

    HsmsMessage Checked(HsmsMessage reply, int stream, int function)
    {
        if (reply.Header is { IsData: true, Function: 0 }) throw new SecsCommandRefusedException(-1, $"장치 {_device} 가 S{stream}F{function} 을 중단했습니다(F0).");
        if (reply.Header is not { IsData: true } h || h.Stream != stream || h.Function != function + 1)
            throw new IOException($"장치 {_device}: S{stream}F{function} 에 {reply.Header} 가 왔습니다.");
        return reply;
    }

    /// <summary>Sends a request and waits for the message with its system bytes. Not answered in time: the link is lost (TimeoutException, a link failure).</summary>
    async Task<(HsmsMessage Message, long Arrival)> AskAsync(Link link, byte[] frame, uint sys, TimeSpan timeout, CancellationToken ct)
    {
        var answer = Register(link, sys);
        try
        {
            await link.Send.WaitAsync(ct);
            try { await link.Stream.WriteAsync(frame, ct); }
            finally { link.Send.Release(); }
            return await answer.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            link.Fail(new TimeoutException("응답 시간 초과"));
            throw new TimeoutException($"장치 {_device}: HSMS 응답이 {timeout.TotalSeconds}초 안에 오지 않았습니다(sys {sys}).");
        }
        finally { link.Pending.TryRemove(sys, out _); }
    }

    /// <summary>
    /// The synchronous form for host writes, which IPlcTransport keeps synchronous because their order is the protocol. Every wait is bounded by timeout
    /// (CommandTimeout): the send lock, the socket write (WriteTimeout, an IOException) and the reply. Any of them failing loses the link.
    /// </summary>
    HsmsMessage Ask(Link link, byte[] frame, uint sys, TimeSpan timeout)
    {
        var answer = Register(link, sys);
        try
        {
            if (!link.Send.Wait(timeout)) throw new TimeoutException("송신 잠금 대기 시간 초과");
            try { link.Stream.Write(frame); }
            finally { link.Send.Release(); }
            return answer.WaitAsync(timeout).GetAwaiter().GetResult().Message;
        }
        catch (TimeoutException)
        {
            link.Fail(new TimeoutException("응답 시간 초과"));
            throw new TimeoutException($"장치 {_device}: HSMS 호스트 쓰기가 {timeout.TotalSeconds}초 안에 끝나지 않았습니다(sys {sys}).");
        }
        catch (IOException e)
        {
            link.Fail(e); // the write did not go out in time or the socket closed: the stream is no longer in step
            throw;
        }
        finally { link.Pending.TryRemove(sys, out _); }
    }

    static Task<(HsmsMessage Message, long Arrival)> Register(Link link, uint sys)
    {
        if (link.Lost) throw new IOException("HSMS 연결이 끊겼습니다.");
        var answer = new TaskCompletionSource<(HsmsMessage, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Pending[sys] = answer;
        return answer.Task;
    }

    /// <summary>One S2F41, waited for (CommandTimeout). The image takes the written values once the equipment said it applied them.</summary>
    void Command(SecsItem body, string what, Action applied)
    {
        var link = Usable();
        var reply = Checked(Ask(link, Hsms.Data(_device, 2, 41, true, NextSystemBytes(out var sys), body), sys, CommandTimeout), 2, 41);
        var hcack = Read(reply, PlcImageTunnel.Hcack);
        if (hcack != PlcImageTunnel.HcackOk) throw new SecsCommandRefusedException(hcack, $"장치 {_device} {what}");
        lock (_gate) applied();
    }

    async Task ReceiveAsync(Link link)
    {
        await Task.Yield();
        try
        {
            while (true)
            {
                var m = Hsms.Parse(await Hsms.ReadMessageAsync(link.Stream, T8, link.Stop.Token));
                var arrival = ++link.Received;
                var h = m.Header;
                if (h.PType != 0)
                {
                    await SendAsync(link, Hsms.Reject(h, Hsms.RejectPTypeNotSupported));
                    continue;
                }
                switch (h.SType)
                {
                    case Hsms.STypeData when h is { Stream: 6, Function: 11 }:
                        await ReportAsync(link, m, arrival);
                        break;
                    case Hsms.STypeData when h.Function % 2 == 0:
                        Answer(link, m, arrival); // a reply (function 0 included)
                        break;
                    case Hsms.STypeData:
                        if (h.ReplyExpected) await SendAsync(link, Hsms.Data(h.SessionId, h.Stream, 0, false, h.SystemBytes, null)); // nothing else is served here
                        break;
                    case Hsms.STypeSelectRsp or Hsms.STypeLinktestRsp:
                        Answer(link, m, arrival);
                        break;
                    case Hsms.STypeLinktestReq:
                        await SendAsync(link, Hsms.Control(Hsms.STypeLinktestRsp, h.SystemBytes));
                        break;
                    case Hsms.STypeRejectReq:
                        // the equipment refused one of ours: the two sides disagree about the session, so start it again
                        throw new IOException($"장치 {_device}: HSMS Reject.req(이유 {h.Byte3}, sys {h.SystemBytes}).");
                    case Hsms.STypeSeparateReq:
                        throw new IOException($"장치 {_device}: 설비가 HSMS 세션을 끊었습니다(Separate.req).");
                    default:
                        await SendAsync(link, Hsms.Reject(h, Hsms.RejectSTypeNotSupported));
                        break;
                }
            }
        }
        catch (Exception e)
        {
            link.Fail(e);
            if (link.Stop.IsCancellationRequested || !ReferenceEquals(_link, link)) return; // dropped on purpose
            _log.LogDebug(e, "장치 {Device}: HSMS 수신 중 연결 끊김", _device);
            _wake();
        }
    }

    async Task ReportAsync(Link link, HsmsMessage m, long arrival)
    {
        if (m.Header.SessionId == _device)
        {
            var (bits, words) = PlcImageTunnel.ReportImage(m.Body, Map.BitCount, Map.WordCount); // a report this side cannot read ends the link (FormatException)
            if (SetImage(link, arrival, bits, words) && link.Ready) _wake();
        }
        if (m.Header.ReplyExpected) await SendAsync(link, Hsms.Reply(m.Header, PlcImageTunnel.ReportAck()));
    }

    static void Answer(Link link, HsmsMessage m, long arrival)
    {
        if (link.Pending.TryRemove(m.Header.SystemBytes, out var waiting)) waiting.TrySetResult((m, arrival));
        // a reply nobody waits for any more (its request timed out and the link is going) is dropped
    }

    static async Task SendAsync(Link link, byte[] frame)
    {
        await link.Send.WaitAsync(link.Stop.Token);
        try { await link.Stream.WriteAsync(frame, link.Stop.Token); }
        finally { link.Send.Release(); }
    }

    /// <summary>Every LinktestPeriod a Linktest.req; no Linktest.rsp within T6 loses the link and wakes the worker.</summary>
    async Task LinktestAsync(Link link)
    {
        try
        {
            using var timer = new PeriodicTimer(LinktestPeriod);
            while (await timer.WaitForNextTickAsync(link.Stop.Token))
                await AskAsync(link, Hsms.Control(Hsms.STypeLinktestReq, NextSystemBytes(out var sys)), sys, T6, link.Stop.Token);
        }
        catch (Exception e)
        {
            if (link.Stop.IsCancellationRequested || !ReferenceEquals(_link, link)) return;
            link.Fail(e);
            _log.LogDebug(e, "장치 {Device}: HSMS Linktest 실패", _device);
            _wake();
        }
    }

    /// <summary>Writes over HSMS after PlcView checked ownership; the equipment checks it again (HCACK 3). Synchronous on purpose: the order of host writes is the protocol.</summary>
    sealed class HsmsHostView(HsmsTransport t, PlcMemory mirror, PlcMap map) : PlcView(mirror, PlcWriter.Host, map)
    {
        public override void SetBit(int address, bool value)
        {
            base.SetBit(address, value);
            t.Command(PlcImageTunnel.WriteBitsCommand(address, [value]), $"WRITE_B {address}", () => t._bits[address] = value);
        }

        public override void SetWords(int address, ReadOnlySpan<ushort> values)
        {
            base.SetWords(address, values);
            var written = values.ToArray();
            t.Command(PlcImageTunnel.WriteWordsCommand(address, written), $"WRITE_W {address}+{written.Length}", () => written.CopyTo(t._words, address));
        }
    }

    static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint.AsSpan(colon + 1), out var port) || port is < 1 or > 65535)
            throw new ArgumentException($"HSMS 주소 '{endpoint}' 는 host:port 형식이 아닙니다(예 127.0.0.1:48610).", nameof(endpoint));
        return (endpoint[..colon], port);
    }

    public ValueTask DisposeAsync()
    {
        Drop();
        return ValueTask.CompletedTask;
    }
}
