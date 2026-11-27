using System.Threading.Channels;
using ProvingLine.Contracts.Plc;

namespace Eap.Gateway;

/// <summary>
/// The handshake of one equipment. Every pass reads the current bits and acts on what it finds, so the same code runs in normal operation,
/// after a restart and after a reconnect: state is read, never remembered and never taken from a notification. No Hold or route logic lives here.
/// Bits and words are two reads (OPC UA or SLMP, IPlcTransport), not one snapshot. A record is used only if the bits are the same before and after it; otherwise the pass is dropped and runs again.
///
/// Track-in: store the request, MES answers through the forwarder, write the answer in map order. No answer, no Ack: the equipment stays fail-closed.
/// An answer is written only from an answered row. A closed row whose request is up again goes back to MES: an old allow must never start a run twice.
/// Start: announced by TrackInReq falling. Store the record, close the Track-in row, then lower the Ack. Req down with no Start after an allow is counted as dropped.
/// The Ack comes down only once the Start is stored: with the Ack up the equipment overwrites nothing, so a Start cannot be lost by reading it late.
/// Track-out: store the record, commit, TrackOutAck, then forward. MES is not waited for. A refusal of a Start or a Track-out stays in the spool as quarantine.
/// The map says what each bit announces (EquipmentRecord.RequestBody, StartBody, ResultBody): on a crane the same three steps are the move request, the pick and the put (J20),
/// and an equipment report (ResultCode 4~8, J22) comes on the Track-out bit like a result. The bytes are the ones lockstep's DirectChannel hands MES (DecodeParityTests).
/// </summary>
public sealed partial class HandshakeWorker : IAsyncDisposable
{
    static readonly TimeSpan FirstReread = TimeSpan.FromMilliseconds(25), LastReread = TimeSpan.FromSeconds(1);

    readonly string _code;
    readonly IPlcTransport _plc;
    readonly PlcMap _map;
    readonly Spool _spool;
    readonly Forwarder _forwarder;
    readonly GatewayOptions _options;
    readonly ILogger _log;
    readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    readonly int _inReq, _outReq, _inAck, _inNg, _outAck, _heartbeat;

    /// <summary>The bits a pass acts on. The heartbeats are left out: they change all the time and mean nothing here.</summary>
    readonly record struct Handshake(bool InReq, bool OutReq, bool InAck, bool InNg, bool OutAck);

    TimeSpan _reread = FirstReread, _nextReread;
    bool _rereadDue;
    long _lastBeat = Environment.TickCount64;
    long _lastRefusedSeq = -1;
    const int HeartbeatMs = 1000;

    public HandshakeWorker(string code, PlcMap map, Spool spool, Forwarder forwarder, GatewayOptions options, ILoggerFactory logs)
    {
        _code = code; _map = map; _spool = spool; _forwarder = forwarder; _options = options;
        _log = logs.CreateLogger<HandshakeWorker>();
        _plc = PlcTransports.Create(options, code, map, Wake, logs);
        _inReq = _map.Bit("TrackInReq").Address;
        _outReq = _map.Bit("TrackOutReq").Address;
        _inAck = _map.Bit("TrackInAck").Address;
        _inNg = _map.Bit("TrackInNg").Address;
        _outAck = _map.Bit("TrackOutAck").Address;
        _heartbeat = _map.Bit("HostHeartbeat").Address;
    }

    public bool Connected => _plc.Connected;

    /// <summary>Something may have changed: a bit moved, MES answered, the link broke.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!_plc.Connected) await _plc.ConnectAsync(ct);
                    await PassAsync(ct);
                    await WaitAsync(_rereadDue ? _nextReread : _options.ReadPeriod, ct);
                }
                catch (Exception e) when (_plc.IsLinkFailure(e))
                {
                    _plc.Drop();
                    LogLinkLost(_log, _code, _options.Transport, e.Message, _options.ReconnectDelay.TotalMilliseconds);
                    await Task.Delay(_options.ReconnectDelay, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await _plc.DisposeAsync(); }
    }

    /// <summary>RunAsync closes the link itself; this covers a worker that never ran (startup check failed). Closing twice is harmless.</summary>
    public ValueTask DisposeAsync() => _plc.DisposeAsync();

    async Task WaitAsync(TimeSpan period, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(period);
        try { await _wake.Reader.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    async Task PassAsync(CancellationToken ct)
    {
        _rereadDue = false;
        Heartbeat();
        var seen = await ReadHandshakeAsync(ct); // the bit first; data is only read after a bit said so
        if (!seen.OutReq) seen = await TrackOutFinishedAsync(seen, ct);
        if (!seen.InReq && (seen.InAck || seen.InNg))
        {
            await TrackInEndedAsync(seen, ct);
            return;
        }
        if (seen.OutReq && !seen.OutAck) await TrackOutAsync(seen, ct);
        else if (seen.InReq) await TrackInAsync(seen, ct);
        else if (!seen.InAck) await _spool.DropWithdrawnAsync(_code, currentSeq: null, ct);
    }

    async Task<Handshake> ReadHandshakeAsync(CancellationToken ct)
    {
        var bits = await _plc.ReadBitsAsync(ct);
        return new Handshake(bits[_inReq], bits[_outReq], bits[_inAck], bits[_inNg], bits[_outAck]);
    }

    void Heartbeat()
    {
        if (Environment.TickCount64 - _lastBeat < HeartbeatMs) return;
        _lastBeat = Environment.TickCount64;
        _plc.Host.SetBit(_heartbeat, !_plc.Mirror.GetBit(_heartbeat));
    }

    /// <summary>A bit comes down only after the other side answered: the equipment dropped its request, so the host drops its Ack.</summary>
    async Task<Handshake> TrackOutFinishedAsync(Handshake seen, CancellationToken ct)
    {
        // A crash between Ack and release leaves a row stored. The request bit is gone, so its Ack was seen.
        if (await _spool.ReleaseAllStoredAsync(_code, ct)) _forwarder.Kick(_code);
        if (!seen.OutAck) return seen;
        _plc.Host.SetBit(_outAck, false);
        return seen with { OutAck = false };
    }

    /// <summary>
    /// The equipment dropped TrackInReq with our answer up. The bit falling is how a Start is announced, so the record is read now, and the Ack stays up until
    /// the Start is committed: the equipment does not overwrite the record while it is up, so a crash here loses nothing.
    /// </summary>
    async Task TrackInEndedAsync(Handshake seen, CancellationToken ct)
    {
        if (await ReadRecordAsync(seen, _ => true, ct) is not { } record) return; // torn or moved: Ack stays up, read again
        var answeredSeq = _map.ReadHostSeq(_plc.Mirror);
        if (record.ResultCode == PlcMap.ResultStarted) await StoreStartAsync(record, answeredSeq);
        else await CloseWithoutStartAsync(answeredSeq, ct);
        HostAnswer.Lower(_plc.Host, _map);
        Wake(); // this pass acted on bits that are now out of date
    }

    async Task StoreStartAsync(EquipmentRecord record, long answeredSeq)
    {
        await _spool.AppendStartAsync(new NewEntry(_code, record.Seq, SpoolKind.Start, record.Fingerprint, record.StartBody(_code), SpoolStatus.Pending), answeredSeq);
        _forwarder.Kick(_code);
    }

    /// <summary>The request behind this answer is over and no Start came. An allow nobody used is counted; a refusal has nothing to start.</summary>
    async Task CloseWithoutStartAsync(long answeredSeq, CancellationToken ct)
    {
        if (await _spool.FindAnsweredAsync(_code, answeredSeq, ct) is not { ResponseJson: { } response }) return;
        await _spool.FinishAnsweredAsync(_code, answeredSeq, unconsumed: TrackInAnswer.FromResponse(response).Allow);
    }

    async Task TrackOutAsync(Handshake seen, CancellationToken ct)
    {
        if (await ReadRecordAsync(seen, r => _map.IsResultRecord(r.ResultCode), ct) is not { } record) return;
        var row = await _spool.FindAsync(_code, record.Seq, record.Fingerprint, ct)
            ?? await _spool.AppendAsync(new NewEntry(_code, record.Seq, SpoolKind.TrackOut, record.Fingerprint, record.ResultBody(_code), SpoolStatus.Stored));
        _plc.Host.SetBit(_outAck, true); // the row is committed: this is "kept", not "accepted by MES"
        await _spool.ReleaseStoredAsync(row.Id);
        _forwarder.Kick(_code);
    }

    async Task TrackInAsync(Handshake seen, CancellationToken ct)
    {
        if (seen.InAck)
        {
            await AnswerIsUpAsync(seen, ct);
            return;
        }
        if (await ReadRecordAsync(seen, r => r.ResultCode == PlcMap.ResultRequest, ct) is not { } record) return;
        var row = await _spool.FindAsync(_code, record.Seq, record.Fingerprint, ct);
        if (row is null)
        {
            await _spool.AppendAsync(new NewEntry(_code, record.Seq, SpoolKind.TrackIn, record.Fingerprint, record.RequestBody(_code), SpoolStatus.Pending));
            _forwarder.Kick(_code);
            return;
        }
        await _spool.DropWithdrawnAsync(_code, record.Seq, ct);
        if (row.Status == SpoolStatus.Done)
        {
            // The same request again after it was closed. The old answer says nothing about now: MES decides.
            switch (await _spool.ReopenAsync(row.Id, _code))
            {
                case ReopenResult.Reopened: _forwarder.Kick(_code); break;
                case ReopenResult.Held: LogHeld(_log, _code, record.Seq); break;
            }
            return;
        }
        if (row is not { Status: SpoolStatus.Answered, ResponseJson: { } response }) return; // still with MES, dead-lettered or held: no Ack, the equipment stays waiting
        // The row stays answered until a Start, or the request falling, ends it.
        if (!TryWriteAnswer(_plc.Host, _map, record.Seq, TrackInAnswer.FromResponse(response), out var why) && _lastRefusedSeq != record.Seq)
        {
            // Nothing was written, so the equipment stays waiting and fail-closed. A person fixes the limit, the tag scale or the answer's text. Logged once per request, not on every pass.
            _lastRefusedSeq = record.Seq;
            LogAnswerUnwritable(_log, _code, record.Seq, why);
        }
    }

    /// <summary>
    /// Writes an answer, or says why it cannot be written. Any per-request encoding failure (a refused limit, a text too long for its words, a number that overflows) leaves
    /// the request unanswered and must never stop the other lanes. Link failures are not caught here.
    /// </summary>
    public static bool TryWriteAnswer(PlcView host, PlcMap map, long seq, TrackInAnswer answer, out string why)
    {
        try { HostAnswer.Write(host, map, seq, answer); why = ""; return true; }
        catch (Exception e) when (e is HostAnswerRefusedException or ArgumentException or OverflowException)
        {
            why = e.Message;
            return false;
        }
    }

    /// <summary>
    /// Request and answer are both up. Usually the equipment just has not taken the answer yet. A different number means one of two very different things:
    /// the equipment is starting (the Start record is written and the request bit is about to fall), or the answer is old and a new request stands behind it.
    /// Only a complete request record proves old. Taking a Start for an old answer would lower the Ack and lose the Start.
    /// </summary>
    async Task AnswerIsUpAsync(Handshake seen, CancellationToken ct)
    {
        await _plc.ReadWordsAsync(ct);
        if (_map.ReadHostSeq(_plc.Mirror) == _map.ReadEquipmentSeq(_plc.Mirror) && _map.IsHostRecordConsistent(_plc.Mirror)) return;
        if (await ReadRecordAsync(seen, r => r.ResultCode is PlcMap.ResultRequest or PlcMap.ResultStarted, ct) is not { } record) return;
        var answeredSeq = _map.ReadHostSeq(_plc.Mirror);
        if (record.ResultCode == PlcMap.ResultStarted)
        {
            await StoreStartAsync(record, answeredSeq); // the Ack stays up: it comes down after the request falls
            return;
        }
        await CloseWithoutStartAsync(answeredSeq, ct); // nobody will use the old answer. Close it while its number is still readable
        HostAnswer.Lower(_plc.Host, _map);           // then clear the way for the new one
        Wake();
    }

    /// <summary>
    /// Reads the record twice and uses it only if the checksum holds, nothing moved between the reads, and it is the kind of record the bit announced.
    /// Anything else is a torn read: counted, not processed, read again soon. The bit stays where it is, so nothing is lost by waiting.
    /// If the bits changed around the read, the record and the bits belong to different moments: nothing is decided, and a new pass starts at once.
    /// </summary>
    async Task<EquipmentRecord?> ReadRecordAsync(Handshake seen, Func<EquipmentRecord, bool> expected, CancellationToken ct)
    {
        var first = await _plc.ReadWordsAsync(ct);
        var whole = _map.IsEquipmentRecordConsistent(_plc.Mirror);
        var second = await _plc.ReadWordsAsync(ct);
        if (await ReadHandshakeAsync(ct) != seen)
        {
            Wake();
            return null;
        }
        var range = _map.EquipmentWords;
        var stable = first.AsSpan(range.Start, range.Length).SequenceEqual(second.AsSpan(range.Start, range.Length));
        if (whole && stable)
        {
            var record = EquipmentRecord.Decode(_map, second);
            if (expected(record))
            {
                _reread = FirstReread;
                return record;
            }
        }
        await _spool.CountTornReadAsync(_code);
        LogTornRead(_log, _code, whole, stable);
        _rereadDue = true;
        _nextReread = _reread;
        _reread = _reread * 2 < LastReread ? _reread * 2 : LastReread;
        return null;
    }

    [LoggerMessage(EventId = 3101, Level = LogLevel.Warning, Message = "{Equipment}: PLC 연결({Transport})이 끊겼습니다 ({Why}). {Delay}ms 뒤 다시 연결합니다")]
    static partial void LogLinkLost(ILogger log, string equipment, PlcTransportKind transport, string why, double delay);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Error, Message = "{Equipment} seq {Seq}: 시작이 MES에 전달되지 않아 같은 요청에 응답하지 않습니다. 담당자가 확인해야 합니다")]
    static partial void LogHeld(ILogger log, string equipment, long seq);

    [LoggerMessage(EventId = 3103, Level = LogLevel.Error, Message = "{Equipment} seq {Seq}: MES 의 답을 설비 단어에 쓸 수 없어 응답하지 않습니다: {Why}")]
    static partial void LogAnswerUnwritable(ILogger log, string equipment, long seq, string why);

    [LoggerMessage(EventId = 3104, Level = LogLevel.Warning, Message = "{Equipment}: 기록이 완성되지 않아 처리하지 않고 다시 읽습니다 (체크섬 {Whole}, 두 번 읽기 일치 {Stable})")]
    static partial void LogTornRead(ILogger log, string equipment, bool whole, bool stable);
}
