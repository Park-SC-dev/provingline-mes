using FactorySim.Equipment;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// One machine of the line (process-units chapter 8: roll, batch, single, long, logistics). It owns a PLC memory on its own map with its tag scales
/// and a HandshakeMachine that moves the bits; this class decides what each record says and what happens to the item when a handshake ends. It reads nothing
/// from MES but the answers in its own PLC memory.
/// Poll is asked between handshakes: start the next piece of work if there is one. A machine never starts work in the middle of a handshake.
/// </summary>
public abstract class LineMachine : IHandshakeOwner
{
    /// <summary>
    /// The Track-in record the handshake writes: the machine's Request with the recipe it holds for the operation (P2 Task 7, head words 22 and 23, config
    /// recipes[]) on a map that has the words. An operation the file names no recipe for reports 0 and 0, which MES refuses wherever it has a recipe (fail closed).
    /// </summary>
    EquipmentRecord IHandshakeOwner.Request(WorkUnit unit)
    {
        var r = Request(unit);
        if (!Map.Has("RecipeHeld")) return r;
        return Line.Config.Recipes.TryGetValue(unit.Op, out var held) ? r with { RecipeHeld = (ushort)held.Version, RecipeChecksum = held.Checksum } : r;
    }

    protected LineMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    {
        Line = line;
        Config = config;
        Map = config.Map ?? throw new InvalidOperationException($"{config.Code} 는 PLC 맵이 없는 설비입니다.");
        Memory = new PlcMemory(Map.BitCount, Map.WordCount);
        if (saved is not null) Memory.Load(saved.Plc.Bits, saved.Plc.Words);
        Handshake = new HandshakeMachine(new PlcView(Memory, PlcWriter.Equipment, Map), HandshakeOptions.Default, Map, ledger, retained, this, config.Code);
        if (saved is not null) Handshake.Restore(saved.Machine);
        if (!line.State.Machines.TryGetValue(config.Code, out var model)) line.State.Machines[config.Code] = model = new MachineModel();
        Model = model;
    }

    public FactoryLine Line { get; }
    public EquipmentConfig Config { get; }
    public string Code => Config.Code;
    public PlcMap Map { get; }
    public PlcMemory Memory { get; }
    public HandshakeMachine Handshake { get; }
    public MachineModel Model { get; }

    protected long Now => Line.Now;

    /// <summary>The instrument: the equipment's own stream (checkpoint.md section 1). Process spread draws from it too.</summary>
    protected RngStream Instrument => Line.Rng.Equipment(Code);

    /// <summary>No handshake running and none waiting: the machine may start something.</summary>
    public bool HandshakeFree => Handshake.State == EquipmentState.Idle && Handshake.QueueLength == 0;

    /// <summary>Nothing in it and nothing waiting on it: a line whose machines are all idle and whose queues are empty has done its work.</summary>
    public abstract bool Idle { get; }

    /// <summary>
    /// A run is in the machine: tracked in and not yet tracked out (a tray, roll, batch, dryer batch or long-machine slot; a crane's move). J22: no alarm, PM or die
    /// change while this is so. A tray only waiting on a single machine's port, before its Track-in or after its Track-out, is not in process.
    /// </summary>
    public virtual bool InProcess => !Idle;

    /// <summary>J22: a report may go out now (nothing in process, no handshake running or waiting).</summary>
    public bool CanReport => !InProcess && HandshakeFree;

    /// <summary>Starts the next piece of work if the machine can take it now.</summary>
    public abstract void Poll();

    /// <summary>A planned event of this machine came due (a slot or batch finished, a retry).</summary>
    public virtual void OnEvent(ScheduledEvent e) { }

    /// <summary>A crane put a tray on this machine's port or position (its MoveDone was acknowledged).</summary>
    public virtual void Placed(string tray, int slot) =>
        throw new InvalidOperationException($"{Code} 에는 크레인이 트레이를 내려놓을 곳이 없습니다({tray}).");

    /// <summary>A crane took a tray off this machine's port or position.</summary>
    public virtual void Released(string tray, int slot) { }

    /// <summary>
    /// What MES decided on a call this machine's channel made (lockstep mode, where the answer is in before the equipment acts on its Ack). Only a crane listens:
    /// a refused put at the dock means the tray did not ship.
    /// </summary>
    public virtual void Decided(string kind, string decision) { }

    /// <summary>
    /// J22: an alarm, PM or die change, on the Track-out bit, only when no run is in the machine and no handshake is running. False when it
    /// is not, and nothing is written. Line/Events decides when; the kernel only makes sure it can never land in the middle of a run.
    /// </summary>
    public bool TryReport(ushort resultCode, string? reportCode, string? toolCode = null, double? burrUm = null)
    {
        if (!CanReport || PlcMap.ReportKindOf(resultCode) is null) return false;
        Handshake.Enqueue(new WorkUnit("", "", "", toolCode ?? "", false, resultCode, Phase: Phases.Report, Item: reportCode, Value: burrUm));
        return true;
    }

    // ───────────── realism events (Line/Events) ─────────────

    /// <summary>Why a machine is down (MachineModel.Down): an alarm, a PM, a die change, or no stored die left.</summary>
    public const string DownAlarm = "alarm", DownPm = "pm", DownTool = "tool", DownNoTool = "no_tool";

    /// <summary>
    /// The line's realism events for this machine, asked before Poll: true when the machine must not start work now. A machine that is down asks for nothing
    /// (FactorySim never sends a Track-in to a machine it reported down, so MES has no EQUIPMENT_STATE refusals to give it); when its time is over
    /// it reports the end at the first moment it can. A breakdown, PM or die change that is due starts as soon as nothing is in process (J22): breakdown first,
    /// then PM, then the die. While a run is still in, Poll goes on (a dryer finishes its batch; the others cannot start anything with a run in).
    /// A line without config events (the M0 stacker path) has none of this.
    /// </summary>
    public bool StepEvents()
    {
        if (Line.Config.Events is null) return false;
        var m = Model;
        if (m.Down is { } down)
        {
            if (m.EndDue)
                _ = down switch
                {
                    DownAlarm => Events.Breakdowns.TryClear(this),
                    DownPm => Events.Maintenance.TryFinish(this),
                    DownTool => Events.ToolChanges.TryFinish(this),
                    _ => false,
                };
            return m.Down is not null;
        }
        if (m.FailDue && Events.Breakdowns.TryRaise(this)) return true;
        if (m.PmDue && Events.Maintenance.TryStart(this)) return true;
        if (m.ToolDue && Events.ToolChanges.TryStart(this)) return true;
        return false;
    }

    /// <summary>A PM or die change is over: up again, and the refused request asks again now rather than when its hour is up.</summary>
    public void BackUp()
    {
        Model.Down = null;
        Model.EndDue = false;
        Model.RetryAt = 0;
    }

    // ───────────── records ─────────────

    /// <summary>A record of this unit's head: lot, operation, tray, slot. Seq, kind and time are the handshake's.</summary>
    protected EquipmentRecord Head(WorkUnit u) => EquipmentRecord.New(0, u.Lot, u.Op, PlcMap.ResultRequest, 0) with
    {
        CarrierCode = u.Carrier.Length > 0 ? u.Carrier : null,
        SlotNo = u.Slot,
    };

    public abstract EquipmentRecord Request(WorkUnit unit);

    public virtual EquipmentRecord Started(WorkUnit unit) => Request(unit);

    public EquipmentRecord Result(WorkUnit unit)
    {
        if (unit.Phase == Phases.Report)
            return EquipmentRecord.New(0, "", 0, unit.Qty, 0) with { ReportCode = unit.Item, ToolCode = unit.Tool.Length > 0 ? unit.Tool : null, FirstArticleBurrUm = unit.Value };
        var outcome = Outcome(unit);
        return outcome with { ResultCode = PlcMap.ResultOk, Summary = Summary(unit, outcome) ?? outcome.Summary };
    }

    /// <summary>The Track-out record of a run (a crane: the put).</summary>
    protected abstract EquipmentRecord Outcome(WorkUnit unit);

    /// <summary>
    /// The run's Summary values (P2 Task 1, PlcUnits.SummarySlots of unit.Op), asked once per Track-out after Outcome (outcome: its record, e.g. the first unit
    /// number it issued). Null: none, the Summary words stay empty (SummaryMask 0). Values come from the line's measurement model (Line.Model) and are written
    /// quantized to the slot's tag (SummaryValue). A machine type that reports one overrides this.
    /// </summary>
    protected virtual IReadOnlyList<SummaryReading>? Summary(WorkUnit unit, EquipmentRecord outcome) => null;

    /// <summary>One Summary value of op as this machine writes it: drawn by the measurement model from stream (two draws), quantized to the slot's tag (J36).</summary>
    protected SummaryReading SummaryValue(int op, Measure.MeasureSpec spec, RngStream stream) =>
        new(spec.Characteristic, PlcUnits.Quantize(Line.Model.Measure(op, spec.Characteristic, stream), Map.SummaryEntry(op, spec.Slot)));

    /// <summary>
    /// Values the cell physics made for op's Summary (LinePhysics), each in the slot op reports it in (PlcUnits.SummarySlots) and quantized to that
    /// slot's tag (J36). Null or empty: no Summary. A characteristic op has no slot for is a programming error, refused.
    /// </summary>
    protected IReadOnlyList<SummaryReading>? SummaryOf(int op, IReadOnlyList<(string Characteristic, double Value)>? values)
    {
        if (values is not { Count: > 0 }) return null;
        var slots = PlcUnits.SummarySlots.TryGetValue(op, out var s) ? s : [];
        int Slot(string ch) => slots.ToList().IndexOf(ch) is var i and >= 0 ? i + 1 : throw new InvalidOperationException($"P{op:00} 에는 {ch} 의 Summary 칸이 없습니다.");
        return [.. values.OrderBy(v => Slot(v.Characteristic)).Select(v => new SummaryReading(v.Characteristic, PlcUnits.Quantize(v.Value, Map.SummaryEntry(op, Slot(v.Characteristic)))))];
    }

    public abstract void Allowed(WorkUnit unit);
    public abstract void Refused(WorkUnit unit);

    public void Ejected(WorkUnit unit, EquipmentRecord result)
    {
        if (unit.Phase == Phases.Report) return;
        Done(unit, result);
    }

    /// <summary>The host acknowledged the Track-out: the run is over on this machine.</summary>
    protected abstract void Done(WorkUnit unit, EquipmentRecord result);

    // ───────────── shared ─────────────

    /// <summary>A Full-phase run's end, in factory time: the kernel's process_done line, and the second the clock must stop at in lockstep mode.</summary>
    protected void PlanProcessDone(WorkUnit u)
    {
        if (u.ProcessSeconds is { } s && s > 0) Line.Scheduler.Schedule(Now + s, FactoryLine.ProcessDone, Code, Canonical.Json(new { lot = u.Lot }));
    }

    /// <summary>The process time of op for one unit: the configured seconds, ± the configured spread drawn from the instrument stream when there is one.</summary>
    protected int ProcessSeconds(int op)
    {
        var s = Line.Config.Seconds(op);
        s = Line.Config.ProcessSpreadS.TryGetValue(op, out var spread) && spread > 0 ? s - spread + Instrument.NextInt(spread * 2 + 1) : s;
        // Shift changes (Line/Events/Shifts): a manned machine that starts a run within 30 minutes of a change runs at 90 % speed [가정]. No draw.
        return Line.Config.Events is { } ev && Config.Type is "roll" or "batch" or "single"
            ? Events.Shifts.Slowed(s, Events.Shifts.SpeedFactor(Now, Line.Config.ShiftStartClockS, ev.ShiftSlowFactor, ev.ShiftSlowWindowS))
            : s;
    }

    /// <summary>
    /// One tray position's reading, every slot op reports (PlcUnits.CellSlots): drawn by the measurement model (DrawSlots), each written as the PLC integer of this
    /// machine's tag for that slot (the value a reader gets back, J36), judged with the Track-in answer's spec rows by the same rule as MES CellJudge.
    /// No characteristic at op: no reading. rackSlot: a long machine's slot the tray sits in (its charger channel is this machine, the slot and pos); 0 elsewhere.
    /// Each reading is measured at the machine's uses so far (MachineModel.Uses) and adds one to them.
    /// </summary>
    protected CellReading? Read(int op, int pos, Answered? answer, TrayState? tray = null, int rackSlot = 0)
    {
        if (!PlcUnits.CellSlots.TryGetValue(op, out var slots)) return null;
        // the aux stream is asked for only by a machine that reports an extra: a stream asked for is kept, and a checkpoint stores it
        var subject = tray is null ? null : new Measure.CellSubject(tray, pos, rackSlot > 0 ? Code : null, rackSlot);
        var drawn = DrawSlots(Line.Model, op, slots, Instrument, slots.Count > 1 ? Line.Rng.EquipmentAux(Code) : null, subject, Model.Uses);
        Model.Uses++; // one more cell measured since the last PM (P10's horn wear reads it)
        double? Slot(int k) => k < drawn.Length ? PlcUnits.Quantize(drawn[k], k == 0 ? Map.CellValueEntry(op) : Map.CellExtraEntry(op, k)) : null;
        var reading = new CellReading(pos, "", Slot(0), Slot(1), Slot(2), Slot(3), Slot(4));
        return reading with { Result = Judge(answer?.Limits, reading) };
    }

    /// <summary>
    /// The unquantized values of one position, slot order: slot 0 from the instrument stream (equipment:{code}, two draws), every extra slot after it from the aux
    /// stream (equipment:{code}:aux), so an extra slot never moves a cell value (global constraint: determinism). uses: the machine's cells since its last PM, the
    /// same for every slot of the cell (a wearing value reads it).
    /// </summary>
    public static double[] DrawSlots(Measure.IMeasurementModel model, int op, IReadOnlyList<string> slots, RngStream instrument, RngStream? aux, Measure.CellSubject? cell = null, long uses = 0)
    {
        if (slots.Count is 0 or > PlcMap.MaxCellExtras + 1)
            throw new ArgumentException($"P{op:00} 의 셀 슬롯은 1~{PlcMap.MaxCellExtras + 1}개입니다. 받은 개수: {slots.Count}", nameof(slots));
        if (slots.Count > 1) ArgumentNullException.ThrowIfNull(aux);
        var values = new double[slots.Count];
        for (var k = 0; k < slots.Count; k++) values[k] = model.Measure(op, slots[k], k == 0 ? instrument : aux!, cell, new ArraySegment<double>(values, 0, k), uses);
        return values;
    }

    /// <summary>
    /// The rule of Plant.Mes CellJudge.Judge, row by row: each spec row judges the slot it names (SpecLimit.Slot); NG when below lsl or above usl (a value on a limit
    /// is OK) or when the slot it names has no value; one NG row makes the cell NG. No spec row, nothing is NG (record-only). A row on a slot outside 0..4 (a Slot
    /// word the PLC answer carried that names no cell slot) is a row on an empty slot: NG, never an exception inside the machine.
    /// </summary>
    public static string Judge(IReadOnlyList<SpecLimit>? limits, CellReading reading)
    {
        foreach (var limit in limits ?? [])
        {
            if (limit.Slot is < 0 or > PlcMap.MaxCellExtras || reading.Slot(limit.Slot) is not { } value) return CellResult.Ng;
            if ((limit.Lsl is { } lsl && value < lsl) || (limit.Usl is { } usl && value > usl)) return CellResult.Ng;
        }
        return CellResult.Ok;
    }

    /// <summary>How long a refused request waits before it asks again ([가정]): MIN_TIME the seconds MES gave, NO_DESTINATION 60 s, anything else 1 h.</summary>
    public static long RetryDelay(Answered? a) =>
        a is null ? 3600
        : a.RejectCode == HostAnswer.RejectNumber(ReasonCodes.MinTime) && a.RetryAfterS is > 0 ? a.RetryAfterS.Value
        : a.RejectCode == HostAnswer.RejectNumber(ReasonCodes.NoDestination) ? 60
        : 3600;

    /// <summary>
    /// Refusals about the machine, not the item (EQP_HOLD, NOT_QUALIFIED, NO_RECIPE, TOOL_LIMIT, PM_DUE, RECIPE_MISMATCH): the machine itself waits before it asks
    /// for anything again, instead of offering the next item to the same refusal. On a line with events, PM_DUE and TOOL_LIMIT become PM and die changes.
    /// EQUIPMENT_STATE is not one of them, although in MES it covers more than the request's slot: a slot past the count, a slot MES still has a run open on
    /// (the M0 crash case M3 recovery closes), the equipment status not standby or productive, and a port held by another tray (TrackInEvaluator). The PLC
    /// answer carries only the reject number, so FactorySim cannot tell them apart; only that request waits its hour and the next item is asked for at once,
    /// as M0 did. Cost [가정]: a machine MES holds down refuses every queued item once an hour, one refusal each.
    /// </summary>
    public static bool MachineSide(Answered? a) => a is not null && MachineCodes.Contains(a.RejectCode);

    static readonly HashSet<int> MachineCodes =
    [
        .. new[] { ReasonCodes.EqpHold, ReasonCodes.NotQualified, ReasonCodes.NoRecipe, ReasonCodes.ToolLimit, ReasonCodes.PmDue, ReasonCodes.RecipeMismatch }
            .Select(c => (int)HostAnswer.RejectNumber(c)),
    ];

    /// <summary>
    /// A machine-side refusal: the whole machine waits until then (Model.RetryAt), and a wake makes sure it is asked. On a line with events PM_DUE and
    /// TOOL_LIMIT are not waited out: they mark a PM or die change due (Line/Events), which stops the machine until it is done.
    /// </summary>
    protected void PauseFor(Answered? a, long delay)
    {
        if (!MachineSide(a)) return;
        if (Line.Config.Events is not null && a!.RejectCode == PmDueNumber) { Model.PmDue = true; return; }
        if (Line.Config.Events is not null && a!.RejectCode == ToolLimitNumber) { Model.ToolDue = true; return; }
        Model.RetryAt = Now + delay;
        Line.WakeAt(Model.RetryAt);
    }

    static readonly int PmDueNumber = HostAnswer.RejectNumber(ReasonCodes.PmDue), ToolLimitNumber = HostAnswer.RejectNumber(ReasonCodes.ToolLimit);

    /// <summary>The machine is waiting out a machine-side refusal.</summary>
    protected bool Paused => Model.RetryAt > Now;

    public EquipmentSnapshot Capture() => new(Code, Handshake.Capture(), new PlcImage(Memory.GetBits(), Memory.GetWords(0, Memory.WordCount)));

    /// <summary>The bits that are up, for a message.</summary>
    public IEnumerable<string> OpenBits() =>
        new[] { "TrackInReq", "TrackInAck", "TrackInNg", "TrackOutReq", "TrackOutAck" }.Where(name => Memory.GetBit(Map.Bit(name).Address));
}
