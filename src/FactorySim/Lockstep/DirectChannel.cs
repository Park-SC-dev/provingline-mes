using System.Text.Json;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Lockstep;

/// <summary>The rules did not decide: the database was away, or the request was malformed. Lockstep has no timeouts and no retry queue, so the run stops here with the request still up.</summary>
public sealed class LockstepHaltedException(string message) : Exception(message);

/// <summary>
/// Lockstep transport: no OPC UA, no Gateway. This plays the host on the same PLC memory, in the same map order, with the same record translation, and calls the MES rules directly.
/// One request at a time. An exchange returns after MES answered and the answer is in memory, which is why the virtual clock waits for a response.
/// A Track-out is acknowledged after MES answered, not before: there is no outage to ride out here, so nothing needs the Gateway's buffer.
/// The map says what each bit announces, as for the Gateway: a crane's request, pick and put are MoveRequest, MoveStart and MoveDone (J20), and a record with
/// ResultCode 4~8 on the Track-out bit is an equipment report (J22). DecodeParityTests holds this and the Gateway's HandshakeWorker to the same bytes.
/// </summary>
public sealed class DirectChannel : IEquipmentChannel
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly PlcMemory _memory;
    readonly PlcMap _map;
    readonly string _code;
    readonly IEquipmentMes _mes;
    readonly Action<string, string, string, string, object> _log;
    readonly PlcView _host;
    readonly int _inReq, _inAck, _inNg, _outReq, _outAck;
    int _inFlight;

    /// <param name="map">The machine's map with its tag scales (PlcMap.For(type).WithScales), the same one its PLC memory is written with.</param>
    /// <param name="log">kind, unit, txn_id, decision, payload: one event log line per decided call.</param>
    public DirectChannel(PlcMemory memory, PlcMap map, string equipmentCode, IEquipmentMes mes, Action<string, string, string, string, object> log)
    {
        _memory = memory; _map = map; _code = equipmentCode; _mes = mes; _log = log;
        _host = new PlcView(memory, PlcWriter.Host, map);
        _inReq = map.Bit("TrackInReq").Address; _inAck = map.Bit("TrackInAck").Address; _inNg = map.Bit("TrackInNg").Address;
        _outReq = map.Bit("TrackOutReq").Address; _outAck = map.Bit("TrackOutAck").Address;
    }

    public string Mode => ChannelModes.Locked;
    public int InFlight => Volatile.Read(ref _inFlight);

    public Task OpenAsync(CancellationToken ct = default) => Task.CompletedTask;

    bool Crane => _map.Kind == PlcMapKind.Crane;

    /// <summary>The same decisions in the same order as a pass of the Gateway's handshake worker: react to what the bits say now, one step at a time.</summary>
    public async ValueTask ExchangeAsync(CancellationToken ct = default)
    {
        bool Bit(int address) => _memory.GetBit(address);
        if (!Bit(_outReq) && Bit(_outAck)) _host.SetBit(_outAck, false);
        if (!Bit(_inReq) && (Bit(_inAck) || Bit(_inNg))) await TrackInEndedAsync(ct);
        else if (Bit(_outReq) && !Bit(_outAck)) await TrackOutAsync(ct);
        else if (Bit(_inReq) && !Bit(_inAck)) await TrackInAsync(ct);
    }

    EquipmentRecord Record()
    {
        if (!_map.IsEquipmentRecordConsistent(_memory)) throw new LockstepHaltedException("설비 기록의 체크섬이 맞지 않습니다. 잠금 모드에서는 반쯤 쓴 기록이 나올 수 없으니 시뮬레이터 결함입니다.");
        return EquipmentRecord.Decode(_map, _memory.GetWords(0, _map.WordCount));
    }

    async Task TrackInAsync(CancellationToken ct)
    {
        var record = Record();
        if (Crane)
        {
            var m = record.MoveRequest(_code);
            var json = await AskAsync(m.TxnId, () => _mes.MoveRequestAsync(m, ct));
            var move = JsonSerializer.Deserialize<MoveResponse>(json, Json)!;
            _log("move_request", m.CarrierCode ?? m.FromLocation ?? "", m.TxnId, move.Decision, new { Request = m, Reasons = move.Reasons.Select(x => x.Code), move.CarrierCode, move.ToLocation });
            HostAnswer.Write(_host, _map, m.Seq, TrackInAnswer.FromResponse(json));
            return;
        }
        var r = record.TrackIn(_code);
        var answerJson = await AskAsync(r.TxnId, () => _mes.TrackInAsync(r, ct));
        var answer = TrackInAnswer.FromResponse(answerJson);
        var response = JsonSerializer.Deserialize<TrackInResponse>(answerJson, Json)!;
        _log("track_in", r.LotCode, r.TxnId, response.Decision, new { Request = r, Reasons = response.Reasons.Select(x => x.Code), response.RecipeNo, response.Revoked });
        HostAnswer.Write(_host, _map, r.Seq, answer);
    }

    /// <summary>The request fell. A Start record means the equipment began (a crane: picked the tray up); anything else was a refusal and nothing started.</summary>
    async Task TrackInEndedAsync(CancellationToken ct)
    {
        var record = Record();
        if (record.ResultCode == PlcMap.ResultStarted)
        {
            if (Crane)
            {
                var m = record.MoveStart(_code);
                var moved = Decision(await AskAsync(m.TxnId, () => _mes.MoveStartAsync(m, ct)));
                _log("move_start", m.CarrierCode, m.TxnId, moved.Decision, new { Request = m, Reasons = moved.Reasons.Select(x => x.Code) });
            }
            else
            {
                var r = record.Start(_code);
                var response = Decision(await AskAsync(r.TxnId, () => _mes.StartAsync(r, ct)));
                _log("start_report", r.LotCode, r.TxnId, response.Decision, new { Request = r, Reasons = response.Reasons.Select(x => x.Code) });
            }
        }
        HostAnswer.Lower(_host, _map);
    }

    async Task TrackOutAsync(CancellationToken ct)
    {
        var record = Record();
        if (!_map.IsResultRecord(record.ResultCode))
            throw new LockstepHaltedException($"{_code}: TrackOutReq 기록의 결과 코드 {record.ResultCode} 는 결과도 보고도 아닙니다. 시뮬레이터 결함입니다.");
        if (record.IsReport)
        {
            var p = record.Report(_code);
            var reported = Decision(await AskAsync(p.TxnId, () => _mes.ReportAsync(p, ct)));
            _log("equipment_report", p.Code ?? p.Kind, p.TxnId, reported.Decision, new { Request = p, Reasons = reported.Reasons.Select(x => x.Code) });
        }
        else if (Crane)
        {
            var m = record.MoveDone(_code);
            var done = Decision(await AskAsync(m.TxnId, () => _mes.MoveDoneAsync(m, ct)));
            _log("move_done", m.CarrierCode, m.TxnId, done.Decision, new { Request = m, Reasons = done.Reasons.Select(x => x.Code) });
        }
        else
        {
            var r = record.TrackOut(_code);
            var response = Decision(await AskAsync(r.TxnId, () => _mes.TrackOutAsync(r, ct)));
            _log("track_out", r.LotCode, r.TxnId, response.Decision, new { Request = r, Reasons = response.Reasons.Select(x => x.Code) });
        }
        _host.SetBit(_outAck, true);
    }

    /// <summary>A refused Start or Track-out goes no further, as with the Gateway: the equipment has already acted. The event log keeps the decision.</summary>
    static TxnResponse Decision(string json) => JsonSerializer.Deserialize<TxnResponse>(json, Json)!;

    /// <summary>In flight from before the call until the answer is back, so a save that looks in between sees it and refuses.</summary>
    async Task<string> AskAsync(string txnId, Func<Task<TxnOutcome>> call)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            return await call() switch
            {
                TxnOutcome.Decided d when Reused(d.Json) => throw new LockstepHaltedException(
                    $"{txnId}: MES가 이 번호를 다른 내용으로 이미 받았습니다({ReasonCodes.TxnConflict}). 잠금 모드에서는 설비가 번호를 두 번 쓸 수 없으니 상태가 깨졌습니다(seq를 잃은 복원 등). 체크포인트를 다시 만드세요."),
                TxnOutcome.Decided d => d.Json,
                TxnOutcome.Invalid i => throw new LockstepHaltedException($"{txnId}: MES가 요청을 받지 않았습니다. {i.Message}"),
                TxnOutcome.Unavailable u => throw new LockstepHaltedException($"{txnId}: MES가 결정하지 못했습니다. {u.Message}"),
                var other => throw new LockstepHaltedException($"{txnId}: 모르는 결과입니다: {other}"),
            };
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    /// <summary>
    /// TXN_CONFLICT: the txn_id is MES's already, with other content. One thread and no network: only a broken state reuses a number in lockstep mode, so it
    /// stops the factory instead of being refused and asked again forever (refused requests retry).
    /// </summary>
    static bool Reused(string json)
    {
        using var d = JsonDocument.Parse(json);
        return d.RootElement.TryGetProperty("reasons", out var reasons) && reasons.ValueKind == JsonValueKind.Array
            && reasons.EnumerateArray().Any(r => r.TryGetProperty("code", out var c) && c.GetString() == ReasonCodes.TxnConflict);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
