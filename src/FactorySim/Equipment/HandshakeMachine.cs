using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Equipment;

public enum EquipmentState { Idle, TrackInRequested, Running, TrackOutRequested, Blocked }

/// <summary>ProcessTime is factory time. TrackInTimeout is real time, recovery-matrix section 5 T_TRACKIN_RSP = 10 s [가정]; docs/plc-map.md section 6 leaves the value to config.</summary>
public sealed record HandshakeOptions(TimeSpan ProcessTime, TimeSpan TrackInTimeout, TimeSpan? TrackOutTimeout = null)
{
    /// <summary>Real time to wait for TrackOutAck. recovery-matrix section 5 T_TRACKOUT_RSP = 10 s [가정].</summary>
    public TimeSpan TrackOutLimit => TrackOutTimeout ?? TimeSpan.FromSeconds(10);
    public static HandshakeOptions Default { get; } = new(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10));
}

/// <summary>
/// What one handshake does (M1). Full: Track-in, process, Track-out, the M0 cycle. Request: Track-in and Start only, the process runs outside the handshake
/// (a long machine's slot, a dryer's batch). Result: a Track-out only, of a run a Request phase started. Report: an equipment report on the Track-out bit (J22).
/// </summary>
public static class Phases
{
    public const string Full = "full", Request = "request", Result = "result", Report = "report";
}

/// <summary>
/// The host's answer as the equipment read it from the host words (HostAnswer.Read), kept with the unit so the Track-out can be judged with it (J19): the spec rows
/// of the operation's cell slots, slot order, and the positions P23 takes out of the tray.
/// </summary>
public sealed record Answered(bool Allow, int RecipeNo, int RejectCode, IReadOnlyList<SpecLimit>? Limits, long? RetryAfterS, string? DestLocation, string? DestCarrier,
    IReadOnlyList<int>? SortOut = null)
{
    public static Answered Of(TrackInAnswer a) => new(a.Allow, a.RecipeNo, a.RejectCode, a.Limits, a.RetryAfterS, a.DestLocation, a.DestCarrierCode, a.SortOut);
}

/// <summary>
/// ProcessSeconds: how long this unit takes, in factory seconds. Null takes the machine's default.
/// The M1 fields belong to an owner that writes the records (IHandshakeOwner): Phase, the slot, the operation, the item the unit stands for, and the answer once read.
/// A Report-phase unit carries its report: Qty the result code (4~8), Item the report code, Tool the new die, Value the first-article burr.
/// </summary>
public sealed record WorkUnit(string Carrier, string Lot, string Step, string Tool, bool WillBeNg, ushort Qty = 10, int? ProcessSeconds = null,
    string Phase = Phases.Full, int Slot = 1, int Op = 0, string? Item = null, Answered? Answer = null, double? Value = null)
{
    /// <summary>The nth tray of the demo line. The feed and the kernel name units the same way, and the seed lots carry these names.</summary>
    public static WorkUnit Numbered(long n, bool ng, int? processSeconds = null) => new($"T-{n:D5}", $"LOT-DEMO-{n:D5}", "P08", "LAM-01", ng, ProcessSeconds: processSeconds);
}

/// <summary>
/// An M1 machine that writes its own records on its own map (Roll, Batch, Tray, Crane) and hears how each handshake ended. The handshake rules stay here:
/// the owner says what is in a record, never when bits move. Every callback runs inside Step, on the simulator thread.
/// </summary>
public interface IHandshakeOwner
{
    /// <summary>The Track-in (a crane: move request) record. Seq, ResultCode and FactoryTs are the machine's.</summary>
    EquipmentRecord Request(WorkUnit unit);
    /// <summary>The Start (a crane: pick) record, written after an allow; unit.Answer holds the answer.</summary>
    EquipmentRecord Started(WorkUnit unit);
    /// <summary>The Track-out (crane: put; report) record. Asked once per unit; unit.Answer holds the Track-in answer (Result phase: the one the owner kept).</summary>
    EquipmentRecord Result(WorkUnit unit);
    /// <summary>The Start record is out. A Request-phase unit leaves the handshake here.</summary>
    void Allowed(WorkUnit unit);
    /// <summary>A complete answer said no and the request bit fell. Nothing started.</summary>
    void Refused(WorkUnit unit);
    /// <summary>The host acknowledged the Track-out record and the bit fell: the unit is out of the machine.</summary>
    void Ejected(WorkUnit unit, EquipmentRecord result);
}

/// <summary>A machine as a checkpoint stores it. StartedAt is factory seconds; the other times are TimeSpan ticks. All integers, so a value comes back exact.</summary>
public sealed record MachineState(EquipmentState State, string Blocked, string? Alarm, WorkUnit? Unit, IReadOnlyList<WorkUnit> Queue, long StartedAt,
    long Waited, long ProcessLeft, long SinceBeat, long FactoryNow, long RealNow, long RequestedAt, int DropNext, long Seq, CounterState Counters);

public sealed record CounterState(long Gaps, long LostBeforeWire, long Issued, long Last);

/// <summary>What survives a restart of the equipment: a real PLC keeps these in retained memory. Each value is kept before it is used, so a kill can waste a number but never reuse one.</summary>
public interface IRetainedNumbers
{
    long Seq { get; }
    void KeepSeq(long seq);
    /// <summary>How many trays have been fed, so the next tray and its lot get a new number.</summary>
    void KeepFed(long fed);
    /// <summary>The trays fed before this start (a fresh live line goes on numbering after them).</summary>
    long Fed => 0;
}

/// <summary>Numbers that die with the process: unit tests, and lockstep runs, where the checkpoint holds them.</summary>
public sealed class NoRetained : IRetainedNumbers
{
    public static readonly NoRetained Instance = new();
    public long Seq => 0;
    public void KeepSeq(long seq) { }
    public void KeepFed(long fed) { }
}

/// <summary>Event counters. Gaps: seq numbers skipped between issued requests. RequestsLostBeforeWire: requests the equipment used a seq for but never wrote (the Gateway's "dropped" is something else: answers nobody consumed).</summary>
public sealed class EventCounters
{
    long _gaps, _lostBeforeWire, _issued, _last;
    public long Gaps => Interlocked.Read(ref _gaps);
    public long RequestsLostBeforeWire => Interlocked.Read(ref _lostBeforeWire);
    public long Issued => Interlocked.Read(ref _issued);

    internal void Issue(long seq)
    {
        if (seq > _last + 1) Interlocked.Add(ref _gaps, seq - _last - 1);
        _last = seq;
        Interlocked.Increment(ref _issued);
    }
    internal void LoseBeforeWire() => Interlocked.Increment(ref _lostBeforeWire);

    /// <summary>After a restart the numbering goes on, so the numbers before it are not a gap.</summary>
    internal void ResumeAfter(long seq) => _last = seq;

    internal CounterState Capture() => new(Gaps, RequestsLostBeforeWire, Issued, _last);
    internal void Restore(CounterState s) => (_gaps, _lostBeforeWire, _issued, _last) = (s.Gaps, s.LostBeforeWire, s.Issued, s.Last);
}

/// <summary>
/// One stacker. Writes only through its own PlcView (Equipment). Order for every request follows docs/plc-map.md section 5:
/// payload words, checksum word, request bit last. The start decision is PlcMap.CanStart.
/// Seq is issued per request: Track-in, Start and Track-out each take a new seq. A retry of one request keeps its seq.
/// Not thread safe: call Step from one loop.
/// </summary>
public sealed class HandshakeMachine
{
    readonly PlcView _plc;
    readonly PlcMap _map;
    readonly HandshakeOptions _opt;
    readonly Queue<WorkUnit> _queue = new();
    readonly IEquipmentLedger _ledger;
    readonly IRetainedNumbers _retained;
    readonly IHandshakeOwner? _owner;
    readonly string? _code;
    EquipmentRecord? _result;
    WorkUnit? _unit;
    TimeSpan _waited, _processLeft, _sinceBeat, _factoryNow, _realNow, _requestedAt;
    int _dropNext;
    long _seq, _startedAt;
    BlockedOn _blocked;

    enum BlockedOn { None, TrackInAnswer, TrackOutAck, TrackOutStaleAck }

    /// <param name="owner">M1: writes the records and hears the outcomes. Null is the M0 stacker on StackerV1, its records written here from the WorkUnit.</param>
    /// <param name="code">The equipment code the ledger lines carry. Null: the ledger file's own code (M0, one machine per file).</param>
    public HandshakeMachine(PlcView equipmentView, HandshakeOptions? options = null, PlcMap? map = null, IEquipmentLedger? ledger = null, IRetainedNumbers? retained = null,
        IHandshakeOwner? owner = null, string? code = null)
    {
        _owner = owner;
        _code = code;
        if (equipmentView.Writer != PlcWriter.Equipment) throw new ArgumentException("machine needs the Equipment view", nameof(equipmentView));
        _plc = equipmentView;
        _map = map ?? PlcMap.StackerV1;
        _opt = options ?? HandshakeOptions.Default;
        _ledger = ledger ?? NoLedger.Instance;
        _retained = retained ?? NoRetained.Instance;
        _seq = _retained.Seq;
        Counters.ResumeAfter(_seq);
    }

    public EquipmentState State { get; private set; } = EquipmentState.Idle;
    public long Seq => _seq;
    public string? AlarmCode { get; private set; }
    public EventCounters Counters { get; } = new();
    public int QueueLength => _queue.Count;
    public WorkUnit? Unit => _unit;
    public TimeSpan FactoryNow => _factoryNow;
    public TimeSpan ProcessLeft => _processLeft;

    public void Enqueue(WorkUnit unit) => _queue.Enqueue(unit);

    public MachineState Capture() => new(State, _blocked.ToString(), AlarmCode, _unit, [.. _queue], _startedAt,
        _waited.Ticks, _processLeft.Ticks, _sinceBeat.Ticks, _factoryNow.Ticks, _realNow.Ticks, _requestedAt.Ticks, _dropNext, _seq, Counters.Capture());

    /// <summary>Puts a stored machine back, on a machine nothing has run on. Its PLC memory comes back separately.</summary>
    public void Restore(MachineState s)
    {
        State = s.State;
        _blocked = Enum.Parse<BlockedOn>(s.Blocked);
        AlarmCode = s.Alarm;
        _unit = s.Unit;
        _startedAt = s.StartedAt;
        _queue.Clear();
        foreach (var u in s.Queue) _queue.Enqueue(u);
        (_waited, _processLeft, _sinceBeat) = (TimeSpan.FromTicks(s.Waited), TimeSpan.FromTicks(s.ProcessLeft), TimeSpan.FromTicks(s.SinceBeat));
        (_factoryNow, _realNow, _requestedAt) = (TimeSpan.FromTicks(s.FactoryNow), TimeSpan.FromTicks(s.RealNow), TimeSpan.FromTicks(s.RequestedAt));
        _dropNext = s.DropNext;
        _seq = s.Seq;
        Counters.Restore(s.Counters);
        _retained.KeepSeq(_seq);
    }

    /// <summary>Fault injection: the next n requests use up a seq but are never written (RequestsLostBeforeWire). The following request shows a gap.</summary>
    public void DropNextRequests(int n) => _dropNext += n;

    public void Step(TimeSpan factoryElapsed, TimeSpan realElapsed)
    {
        _factoryNow += factoryElapsed;
        _realNow += realElapsed;
        Heartbeat(realElapsed);
        switch (State)
        {
            case EquipmentState.Idle: StepIdle(); break;
            case EquipmentState.TrackInRequested:
            case EquipmentState.Blocked when _blocked == BlockedOn.TrackInAnswer: StepWaitingForAnswer(realElapsed); break;
            case EquipmentState.Running: StepRunning(factoryElapsed, realElapsed); break;
            case EquipmentState.TrackOutRequested:
            case EquipmentState.Blocked: StepTrackOut(realElapsed); break;
        }
    }

    void Heartbeat(TimeSpan real)
    {
        _sinceBeat += real;
        if (_sinceBeat < TimeSpan.FromSeconds(1)) return;
        _sinceBeat = TimeSpan.Zero;
        var a = _map.Bit("Heartbeat").Address;
        _plc.SetBit(a, !_plc.GetBit(a));
    }

    void StepIdle()
    {
        // While TrackInAck is up the record area may still hold something the host has not read. Same rule as before a Track-out.
        if (_plc.GetBit(_map.Bit("TrackInAck").Address)) return;
        if (_queue.TryPeek(out var next) && next.Phase is Phases.Result or Phases.Report)
        {
            // A Track-out of a run started earlier, or a report: no Track-in, the record goes out on the Track-out bit as soon as the host has let go of the last one.
            if (HostHoldsTheRecord) return;
            _queue.Dequeue();
            _unit = next;
            RaiseTrackOut();
            return;
        }
        if (!_queue.TryDequeue(out var unit)) return;
        if (DropIfRequested())
            return; // seq consumed, nothing on the wire, unit lost
        IssueSeq();
        _unit = unit;
        WriteRecord(resultCode: PlcMap.ResultRequest, good: 0, bad: 0);
        _plc.SetBit(_map.Bit("TrackInReq").Address, true); // request bit last
        _waited = TimeSpan.Zero;
        _requestedAt = _realNow;
        Log(LedgerKinds.Request);
        State = EquipmentState.TrackInRequested;
    }

    /// <summary>What just happened, from this machine's own numbers. The time is the one the last record carried.</summary>
    void Log(string kind, int good = 0, int bad = 0, bool roundTrip = false) =>
        _ledger.Record(new LedgerEntry(kind, _seq, _unit!.Lot, FactorySeconds, good, bad, roundTrip ? (_realNow - _requestedAt).TotalMilliseconds : null, _code));

    uint FactorySeconds => (uint)_factoryNow.TotalSeconds;

    void IssueSeq()
    {
        _retained.KeepSeq(_seq + 1); // kept before it can reach the wire
        _seq++;
        Counters.Issue(_seq);
    }

    /// <summary>Fault injection. Consumes a seq without writing anything. Returns true if a request was dropped.</summary>
    bool DropIfRequested()
    {
        if (_dropNext <= 0) return false;
        _dropNext--;
        _retained.KeepSeq(_seq + 1);
        _seq++;
        Counters.LoseBeforeWire();
        return true;
    }

    void StepWaitingForAnswer(TimeSpan real)
    {
        if (_map.CanStart(_plc.Memory, (ulong)_seq))
        {
            ClearAlarm();
            _blocked = BlockedOn.None;
            if (_owner is not null) _unit = _unit! with { Answer = ReadAnswer() };
            _processLeft = _unit!.ProcessSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : _opt.ProcessTime;
            _waited = TimeSpan.Zero;
            RaiseStart();
            _startedAt = FactorySeconds;
            Log(LedgerKinds.Start, roundTrip: true);
            if (_unit.Phase == Phases.Request)
            {
                // The run goes on outside the handshake (a slot, a batch); the owner raises its Track-out later as a Result-phase unit.
                var handed = _unit;
                _unit = null;
                State = EquipmentState.Idle;
                _owner!.Allowed(handed);
                return;
            }
            State = EquipmentState.Running;
            _owner?.Allowed(_unit);
            return;
        }
        if (AnswerRejects())
        {
            ClearAlarm();
            _blocked = BlockedOn.None;
            if (_owner is not null) _unit = _unit! with { Answer = ReadAnswer() };
            _plc.SetBit(_map.Bit("TrackInReq").Address, false);
            Log(LedgerKinds.Refused, roundTrip: true);
            var refused = _unit!;
            _unit = null;
            State = EquipmentState.Idle;
            _owner?.Refused(refused);
            return;
        }
        _waited += real;
        if (State == EquipmentState.TrackInRequested && _waited >= _opt.TrackInTimeout)
        {
            AlarmCode = "TI_TIMEOUT";
            _plc.SetBit(_map.Bit("Alarm").Address, true);
            _blocked = BlockedOn.TrackInAnswer;
            State = EquipmentState.Blocked; // request bit stays up so a late Gateway can still answer
        }
    }

    /// <summary>
    /// Start event, recovery-matrix section 3 step 5: a new seq, the record, and only then TrackInReq falls. There is no bit of its own:
    /// the falling request bit announces it, so the host finds a finished record, and it stays readable until the host lowers TrackInAck.
    /// </summary>
    void RaiseStart()
    {
        while (DropIfRequested()) { } // lost requests burn seqs, the real one follows with a later seq
        IssueSeq();
        WriteRecord(resultCode: PlcMap.ResultStarted, good: 0, bad: 0);
        _plc.SetBit(_map.Bit("TrackInReq").Address, false); // lowered only after the answer was consumed
    }

    /// <summary>The answer words as the equipment reads them, the limits in the canonical unit of what this operation measures.</summary>
    Answered ReadAnswer() => Answered.Of(HostAnswer.Read(_map, _plc.GetWords(0, _map.WordCount), _unit!.Op));

    /// <summary>A complete, current answer that says no. Half-written or stale answers are not rejections, we keep waiting.</summary>
    bool AnswerRejects()
    {
        if (!_plc.GetBit(_map.Bit("TrackInAck").Address)) return false;
        if (!_map.IsHostRecordConsistent(_plc.Memory)) return false;
        if (_map.ReadHostSeq(_plc.Memory) != _seq) return false;
        return _plc.GetBit(_map.Bit("TrackInNg").Address)
               || _plc.GetWord(_map.Word("HostResultCode").Address) != PlcMap.HostResultAllow;
    }

    void StepRunning(TimeSpan factory, TimeSpan real)
    {
        _processLeft -= factory;
        if (_processLeft > TimeSpan.Zero) return;
        // Process is done. The host must be finished with what is in the record area before we overwrite it.
        if (HostHoldsTheRecord)
        {
            _waited += real;
            if (_waited >= _opt.TrackOutLimit) Block("TO_TIMEOUT", BlockedOn.TrackOutStaleAck);
            return;
        }
        RaiseTrackOut();
    }

    /// <summary>TrackOutAck left from the previous cycle, or TrackInAck still up because the host has not taken the Start record.</summary>
    bool HostHoldsTheRecord => _plc.GetBit(_map.Bit("TrackOutAck").Address) || _plc.GetBit(_map.Bit("TrackInAck").Address);

    void RaiseTrackOut()
    {
        while (DropIfRequested()) { } // lost requests burn seqs, the real one follows with a later seq
        IssueSeq();
        ushort good, bad;
        if (_owner is not null)
        {
            var rec = _result = _owner.Result(_unit!);
            (good, bad) = (rec.QtyGood, rec.QtyBad);
            Write(rec, rec.ResultCode);
        }
        else
        {
            var ng = _unit!.WillBeNg;
            (good, bad) = ng ? ((ushort)0, _unit.Qty) : (_unit.Qty, (ushort)0);
            WriteRecord(resultCode: ng ? PlcMap.ResultNg : PlcMap.ResultOk, good: good, bad: bad, reject: ng ? (ushort)1 : (ushort)0);
        }
        _plc.SetBit(_map.Bit("TrackOutReq").Address, true);
        _waited = TimeSpan.Zero;
        _requestedAt = _realNow;
        Log(LedgerKinds.Finish, good, bad);
        State = EquipmentState.TrackOutRequested;
    }

    void Block(string alarm, BlockedOn on)
    {
        AlarmCode = alarm;
        _plc.SetBit(_map.Bit("Alarm").Address, true);
        _blocked = on;
        State = EquipmentState.Blocked;
    }

    void StepTrackOut(TimeSpan real)
    {
        if (State == EquipmentState.Blocked && _blocked == BlockedOn.TrackOutStaleAck)
        {
            // Held until the host lets go of the record, then the request goes out.
            if (HostHoldsTheRecord) return;
            ClearAlarm();
            _blocked = BlockedOn.None;
            RaiseTrackOut();
            return;
        }
        if (_plc.GetBit(_map.Bit("TrackOutAck").Address))
        {
            ClearAlarm();
            _blocked = BlockedOn.None;
            _plc.SetBit(_map.Bit("TrackOutReq").Address, false); // then eject
            Log(LedgerKinds.Eject, roundTrip: true);
            var ejected = _unit!;
            var result = _result;
            if (_owner is not null && result is null)
                throw new FactorySim.Kernel.StateFormatException($"{_code}: Track-out 기록 없이 배출하려 합니다(seq {_seq}, {ejected.Lot}). 기록은 저장된 설비 상태에 없으니 TrackOutReq가 올라간 채 저장된 상태입니다. 조용한 지점에서 체크포인트를 다시 만드세요.");
            _unit = null;
            _result = null;
            State = EquipmentState.Idle;
            if (_owner is not null) _owner.Ejected(ejected, result!);
            return;
        }
        if (State != EquipmentState.TrackOutRequested) return;
        _waited += real;
        if (_waited >= _opt.TrackOutLimit) Block("TO_TIMEOUT", BlockedOn.TrackOutAck); // bit and result stay
    }

    void ClearAlarm()
    {
        if (AlarmCode is null) return;
        AlarmCode = null;
        _plc.SetBit(_map.Bit("Alarm").Address, false);
    }

    /// <summary>An M1 record on this machine's map: the owner's fields with this machine's seq, the record kind and the time. Payload, then checksum.</summary>
    void Write(EquipmentRecord rec, ushort resultCode) =>
        EquipmentRecord.Write(_plc, _map, rec with { Seq = _seq, ResultCode = resultCode, FactoryTs = FactorySeconds });

    /// <summary>Payload words, then checksum word. Never touches a request bit.</summary>
    void WriteRecord(ushort resultCode, ushort good, ushort bad, ushort reject = 0)
    {
        if (_owner is not null)
        {
            Write(resultCode == PlcMap.ResultStarted ? _owner.Started(_unit!) : _owner.Request(_unit!), resultCode);
            return;
        }
        var u = _unit!;
        var p = new ushort[_map.EquipmentPayloadLength];
        void Put(string name, ReadOnlySpan<ushort> v) => v.CopyTo(p.AsSpan(_map.Word(name).Address - _map.EquipmentWords.Start));
        Put("Seq", new ushort[] { (ushort)(_seq >> 16), (ushort)_seq });
        Put("CarrierCode", AsciiWords.Encode(u.Carrier, _map.Word("CarrierCode").Length));
        Put("LotCode", AsciiWords.Encode(u.Lot, _map.Word("LotCode").Length));
        Put("StepCode", AsciiWords.Encode(u.Step, _map.Word("StepCode").Length));
        Put("ResultCode", new[] { resultCode });
        Put("RejectCode", new[] { reject });
        Put("QtyGood", new[] { good });
        Put("QtyBad", new[] { bad });
        Put("ToolCode", AsciiWords.Encode(u.Tool, _map.Word("ToolCode").Length));
        var now = FactorySeconds;
        Put("FactoryTs", new[] { (ushort)(now >> 16), (ushort)now });
        _plc.SetWords(_map.EquipmentWords.Start, p);
        _plc.SetWords(_map.EquipmentChecksumAddress, new[] { PlcMap.Checksum(p) });
    }
}
