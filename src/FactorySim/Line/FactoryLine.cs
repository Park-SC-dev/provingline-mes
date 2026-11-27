using System.Text.Json;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line.Machines;
using FactorySim.Measure;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line;

/// <summary>
/// The whole factory of one scenario (line 1, its small test variant, or the M0 one-stacker path): the machines of config equipment[] with their PLC memories,
/// the event queue, the random streams, the numbers, and where every tray and electrode item is. Both time modes run this object: lockstep moves it from event
/// to event and settles every handshake at each one (LockstepFactory), live moves it by elapsed time (Advance). It holds no transport and reads no real time.
/// Events at one tick run in (tick, seq) order (checkpoint.md section 1); machines are asked in code order, so a tick always plays out the same way.
/// </summary>
public sealed class FactoryLine
{
    public const string Arrive = "arrive", Batch = "batch", ProcessDone = "process_done", SlotDone = "slot_done", Wake = "wake", MesTick = "mes_tick";
    /// <summary>The supplier side: the advance ship notice a day before a truck, the truck at the dock, the incoming-inspection lab's verdict. Line 1 only (config supply).</summary>
    public const string Asn = "asn", Truck = "truck", Iqc = "iqc";
    /// <summary>The event log's name for the supplier and its lab.</summary>
    public const string SupplierCode = "WMS";
    /// <summary>The event log's name for things the line does that no machine does (releases, wakes, the MES clock).</summary>
    public const string LineCode = "LINE";

    readonly IEventSink _events;
    readonly IRetainedNumbers _retained;
    readonly List<LineMachine> _machines = [];
    readonly Dictionary<string, LineMachine> _byCode = new(StringComparer.Ordinal);
    TimeSpan _liveNow;

    FactoryLine(ScenarioConfig scenario, LineConfig config, Scheduler scheduler, RngStreams rng, LineState state, IEventSink events, IRetainedNumbers retained)
    {
        var physics = config.PhysicsTimeScale is null ? null : scenario.PhysicsOverride ?? FactorySim.Physics.PhysicsConfig.For(config.PhysicsFile!);
        Scenario = scenario with { ConfigHash = config.Hash, PhysicsConfigHash = physics?.Hash };
        Config = config;
        Scheduler = scheduler;
        Rng = rng;
        State = state;
        _events = events;
        _retained = retained;
        Ids = new IdIssuer(state.Ids);
        var simple = new SimpleDistributionModel(config.Measure);
        if (physics is not null)
        {
            Physics = new LinePhysics(this, physics, config.PhysicsTimeScale!.Value);
            Model = new PhysicsMeasurementModel(Physics, simple, () => Now);
        }
        else Model = simple;
        Cranes = new CraneQueue(state);
    }

    public ScenarioConfig Scenario { get; }
    public LineConfig Config { get; }
    public Scheduler Scheduler { get; }
    public RngStreams Rng { get; }
    public LineState State { get; }
    public IdIssuer Ids { get; }
    public IMeasurementModel Model { get; }
    /// <summary>The cell physics of this line, null on a line without it (stacker-only).</summary>
    public LinePhysics? Physics { get; }
    public CraneQueue Cranes { get; }

    /// <summary>
    /// Where P15 writes its charge curves, set by the host from FactorySim:Curves:Root; null (the default) writes none. Not part of the line's
    /// state: a checkpoint neither stores nor needs it, and curves on or off changes no drawn value (each curve takes its cell's own Fresh stream).
    /// </summary>
    public CurveStore? Curves { get; set; }

    /// <summary>The handshake machines, in code order.</summary>
    public IReadOnlyList<LineMachine> Machines => _machines;

    public LineMachine MachineOf(string code) => _byCode.TryGetValue(code, out var m) ? m : throw new InvalidOperationException($"설비 {code} 는 이 라인에 없습니다.");

    /// <summary>The one machine of a one-machine line (the M0 stacker path, stacker-only). A line of many has none: ask MachineOf.</summary>
    public LineMachine Only => _machines.Count == 1 ? _machines[0]
        : throw new InvalidOperationException($"설비가 {_machines.Count}대인 라인입니다. MachineOf(코드)로 고르세요.");

    /// <summary>The handshake, PLC memory and map of the one machine (the M0 StackerLine's Machine, Memory and Map).</summary>
    public HandshakeMachine Machine => Only.Handshake;
    public ProvingLine.Contracts.Plc.PlcMemory Memory => Only.Memory;
    public ProvingLine.Contracts.Plc.PlcMap Map => Only.Map;

    /// <summary>The factory second now: the event being handled (lockstep), or the live clock when it is ahead.</summary>
    public long Now => Math.Max(Scheduler.Tick, (long)_liveNow.TotalSeconds);

    /// <summary>Trays released so far (the M0 stacker's "Trays").</summary>
    public long Trays => State.Released;

    // ───────────── construction ─────────────

    public static FactoryLine Create(ScenarioConfig scenario, Scheduler scheduler, IEquipmentLedger ledger, IEventSink events, IRetainedNumbers? retained = null)
    {
        var config = LineConfig.Load(string.IsNullOrEmpty(scenario.LinePath) ? LineConfig.PathFor(scenario.Name) : scenario.LinePath);
        var state = new LineState();
        var r = retained ?? NoRetained.Instance;
        var line = new FactoryLine(scenario, config, scheduler, new RngStreams(scenario.Seed), state, events, r);
        line.Seed(r.Fed);
        line.Build(ledger, null);
        foreach (var m in line._machines) Events.Breakdowns.Plan(m); // a restored line has its planned breakdowns in its scheduler already
        return line;
    }

    /// <summary>A line exactly where a checkpoint left it. The configuration is found by the scenario's name and must be the one the state was made with.</summary>
    public static FactoryLine FromState(FactoryState state, Scheduler scheduler, IEquipmentLedger ledger, IEventSink events, IRetainedNumbers? retained = null)
    {
        var path = string.IsNullOrEmpty(state.Scenario.LinePath) ? LineConfig.PathFor(state.Scenario.Name) : state.Scenario.LinePath;
        var config = LineConfig.Load(path);
        if (state.Scenario.ConfigHash != config.Hash)
            throw new StateFormatException($"라인 설정 {path} 이 체크포인트를 만들 때와 다릅니다(저장 {state.Scenario.ConfigHash}, 지금 {config.Hash}). 같은 설정으로 복원하거나 체크포인트를 다시 만드세요.");
        if (state.Line is not { } saved) throw new StateFormatException("상태에 라인 내용이 없습니다. 이전 형식입니다. 체크포인트를 다시 만드세요.");
        if (config.PhysicsTimeScale is not null && FactorySim.Physics.PhysicsConfig.For(config.PhysicsFile!).Hash is var physicsHash && state.Scenario.PhysicsConfigHash != physicsHash)
            throw new StateFormatException($"물리 계수 {config.PhysicsFile} 가 체크포인트를 만들 때와 다릅니다(저장 {state.Scenario.PhysicsConfigHash ?? "없음"}, 지금 {physicsHash}). 같은 계수로 복원하거나 체크포인트를 다시 만드세요.");
        var line = new FactoryLine(state.Scenario with { LinePath = path }, config, scheduler, RngStreams.Restore(state.Scenario.Seed, state.Rng), Copy(saved), events,
            retained ?? NoRetained.Instance);
        var snapshots = state.Equipment.ToDictionary(e => e.Code, StringComparer.Ordinal);
        line.Build(ledger, snapshots);
        var missing = config.Equipment.Where(e => e.Handshake && !snapshots.ContainsKey(e.Code)).Select(e => e.Code).ToList();
        if (missing.Count > 0) throw new StateFormatException($"상태에 설비 {string.Join(", ", missing)} 가 없습니다. 체크포인트를 다시 만드세요.");
        return line;
    }

    static LineState Copy(LineState s) => JsonSerializer.Deserialize<LineState>(Canonical.Bytes(s), Canonical.Options)!;

    void Build(IEquipmentLedger ledger, IReadOnlyDictionary<string, EquipmentSnapshot>? saved)
    {
        foreach (var e in Config.Equipment.Where(e => e.Handshake))
        {
            EquipmentSnapshot? s = null;
            if (saved is not null && !saved.TryGetValue(e.Code, out s)) continue;
            LineMachine m = e.Type switch
            {
                "roll" => new RollMachine(this, e, ledger, _retained, s),
                "batch" => new BatchMachine(this, e, ledger, _retained, s),
                "single" => new TrayMachine(this, e, ledger, _retained, s),
                "long" => new LongMachine(this, e, ledger, _retained, s),
                "logistics" => new CraneMachine(this, e, ledger, _retained, s),
                _ => throw new InvalidOperationException($"설비 유형 '{e.Type}' ({e.Code}) 을 모릅니다. roll, batch, single, long, logistics 중 하나입니다."),
            };
            _machines.Add(m);
            _byCode[e.Code] = m;
        }
    }

    /// <summary>The start of a fresh line: empty trays, material lots, coils already made, tanks, the first releases and the MES clock.</summary>
    void Seed(long fed)
    {
        var rel = Config.Release;
        if (!rel.SeededLots)
            for (var n = 1; n <= rel.TrayCount; n++) State.EmptyTrays.Add(rel.Tray(n));
        foreach (var m in Config.Materials) State.MaterialLeft[m.Code] = [.. Enumerable.Repeat(m.LotQty, m.Lots)];
        foreach (var (pole, coils) in Config.CoilStock) State.CoilStock[pole] = [.. coils];
        foreach (var t in Config.Equipment.Where(e => !e.Handshake)) State.Tanks[t.Code] = null;
        foreach (var k in IdIssuer.Kinds.Keys) State.Ids[k] = 1;
        State.Released = fed;
        if (fed > 0)
        {
            Ids.ResumeAfterTrays(fed);
            SaveIds();
        }

        if (rel.TrayCount > 0 && Scenario.Trays is not 0) ScheduleArrive();
        if (rel.BatchIntervalS is not null)
            foreach (var pole in Config.Equipment.Where(e => e.Ops.Contains(1) && e.Pole is not null).Select(e => e.Pole!).Distinct().Order(StringComparer.Ordinal))
            {
                State.PendingBatches[pole] = 0;
                Scheduler.Schedule(Now, Batch, "MIX-" + pole, Canonical.Json(new { pole }));
            }
        if (Config.MesTickS > 0) Scheduler.Schedule(Now + Config.MesTickS, MesTick, "MES");
        if (Config.Supply is { } supply) Scheduler.Schedule(Math.Max(Now, ProvingLine.Contracts.Supply.AsnAt(supply, 1)), Asn, SupplierCode, Canonical.Json(new { day = 1 }));
    }

    void ScheduleArrive()
    {
        var rel = Config.Release;
        var gap = rel.TrayIntervalS ?? rel.TrayGapMinS!.Value + Rng.Get("release:tray").NextInt(rel.TrayGapMaxS!.Value - rel.TrayGapMinS.Value + 1);
        Scheduler.Schedule(Now + gap, Arrive, LineCode);
    }

    // ───────────── events ─────────────

    /// <summary>One line in the event log, stamped now.</summary>
    public void Log(string equipment, string kind, string unit, string txnId, string decision, object payload) => _events.Append(equipment, kind, unit, txnId, decision, payload);

    /// <summary>What a taken event does. The clock already stands at its tick; the machines are stepped and asked for work right after.</summary>
    public void Handle(ScheduledEvent e)
    {
        switch (e.Kind)
        {
            case Arrive: Release(); break;
            case Batch:
                var pole = Field(e, "pole");
                State.PendingBatches[pole] = State.PendingBatches.GetValueOrDefault(pole) + 1;
                Log(e.Equipment, Batch, pole, "", "", new { e.Tick, Pole = pole });
                Scheduler.Schedule(Now + Config.Release.BatchIntervalS!.Value, Batch, e.Equipment, e.Payload);
                break;
            case ProcessDone:
                // The lot comes from the event, never from the machine: when other events on the same tick ran first, the machine may already hold the next unit.
                var lot = Field(e, "lot");
                Log(e.Equipment, ProcessDone, lot, "", "", new { e.Tick, Lot = lot }); // the machine itself raises the Track-out when it is stepped
                break;
            case SlotDone:
                Log(e.Equipment, SlotDone, Field(e, "item"), "", "", new { e.Tick, Payload = e.Payload });
                MachineOf(e.Equipment).OnEvent(e);
                break;
            case Wake:
                State.Wakes.Remove(e.Tick);
                Log(LineCode, Wake, "", "", "", new { e.Tick });
                break;
            case MesTick:
                Log("MES", MesTick, "", "", "", new { e.Tick });
                Scheduler.Schedule(Now + Config.MesTickS, MesTick, "MES");
                break;
            case Asn:
                var asnDay = Day(e);
                var asn = Config.Supply ?? throw NoSupply(e);
                Log(SupplierCode, Asn, "", "", "", new { e.Tick, Day = asnDay, Eta = ProvingLine.Contracts.Supply.TruckAt(asn, asnDay) });
                Scheduler.Schedule(ProvingLine.Contracts.Supply.TruckAt(asn, asnDay), Truck, SupplierCode, e.Payload);
                Scheduler.Schedule(ProvingLine.Contracts.Supply.AsnAt(asn, asnDay + 1), Asn, SupplierCode, Canonical.Json(new { day = asnDay + 1 }));
                break;
            case Truck:
                var truckDay = Day(e);
                var truck = Config.Supply ?? throw NoSupply(e);
                // The lots are on the dock and in the lab; they enter the line's stock only when the lab passes them (Iqc). The count is a pure function of the day.
                Log(SupplierCode, Truck, "", "", "", new { e.Tick, Day = truckDay, Lots = truck.Materials.Sum(m => ProvingLine.Contracts.Supply.LotsForDay(truck, m, truckDay)) });
                Scheduler.Schedule(ProvingLine.Contracts.Supply.IqcAt(truck, truckDay), Iqc, SupplierCode, e.Payload);
                break;
            case Iqc:
                Inspect(e);
                break;
            // Realism events (Line/Events): the machine acts on them when it is next asked (LineMachine.StepEvents), which is right after this.
            case Events.Breakdowns.Due:
                Log(e.Equipment, e.Kind, "", "", "", new { e.Tick });
                MachineOf(e.Equipment).Model.FailDue = true;
                break;
            case Events.Breakdowns.Repaired or Events.Maintenance.Done or Events.ToolChanges.Done:
                Log(e.Equipment, e.Kind, "", "", "", new { e.Tick });
                MachineOf(e.Equipment).Model.EndDue = true;
                break;
            default:
                throw new InvalidOperationException($"모르는 사건 종류입니다: '{e.Kind}'. 체크포인트와 코드가 맞는지 확인하세요.");
        }
    }

    static int Day(ScheduledEvent e)
    {
        using var payload = JsonDocument.Parse(e.Payload);
        return payload.RootElement.TryGetProperty("day", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() is > 0 and var d
            ? d
            : throw new StateFormatException($"{e.Kind} 사건(tick {e.Tick}, seq {e.Seq})에 'day' 가 적혀 있지 않습니다. 이전 형식의 상태입니다. 체크포인트를 다시 만드세요.");
    }

    InvalidOperationException NoSupply(ScheduledEvent e) => new($"{e.Kind} 사건이 있지만 라인 설정 {Config.Path} 에 supply 가 없습니다. 체크포인트와 설정이 맞는지 확인하세요.");

    /// <summary>
    /// The lab's verdict on truck k (D3): every lot enters the stock in lot-number order, a passed lot with its whole quantity, a failed lot as an empty place so the lot
    /// numbers stay the list index (the sim never draws it, and WMS returns it to the supplier). The verdict is IqcResult.Of(lot code), the function WMS is told too.
    /// </summary>
    void Inspect(ScheduledEvent e)
    {
        var day = Day(e);
        var supply = Config.Supply ?? throw NoSupply(e);
        var failed = new List<string>();
        var passed = 0;
        foreach (var m in supply.Materials)
        {
            var first = ProvingLine.Contracts.Supply.FirstLot(supply, m, day);
            var left = State.MaterialLeft[m.Code];
            if (left.Count != first - 1)
                throw new InvalidOperationException($"{m.Code}: 트럭 {day} 의 첫 lot 은 {first}번인데 라인 재고 칸은 {left.Count}개입니다. 상태와 설정이 맞지 않습니다.");
            for (var i = 0; i < ProvingLine.Contracts.Supply.LotsForDay(supply, m, day); i++)
            {
                var code = ProvingLine.Contracts.Supply.LotCode(m.Code, first + i);
                if (IqcResult.Of(code, supply.IqcFailPerMille).Passed) { left.Add(m.LotQty); passed++; }
                else { left.Add(0); failed.Add(code); }
            }
        }
        Log(SupplierCode, Iqc, "", "", "", new { e.Tick, Day = day, Passed = passed, Failed = failed });
    }

    static string Field(ScheduledEvent e, string name)
    {
        using var payload = JsonDocument.Parse(e.Payload);
        return payload.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text
            ? text
            : throw new StateFormatException($"{e.Kind} 사건(tick {e.Tick}, seq {e.Seq})에 '{name}' 가 적혀 있지 않습니다. 이전 형식의 상태입니다. 체크포인트를 다시 만드세요.");
    }

    /// <summary>An empty tray goes to the stackers (P08 input), and the next release is planned. A line with no empty tray left skips this release [가정].</summary>
    void Release()
    {
        var rel = Config.Release;
        if (Scenario.Trays is { } cap && State.Released >= cap) return;
        string tray, lot;
        if (rel.SeededLots)
        {
            var n = State.Released + 1;
            if (n > rel.TrayCount) return;
            (tray, lot) = (rel.Tray(n), $"LOT-DEMO-{n:D5}");
        }
        else if (State.EmptyTrays.Count > 0)
        {
            tray = State.EmptyTrays[0];
            State.EmptyTrays.RemoveAt(0);
            lot = "";
        }
        else
        {
            Log(LineCode, "arrive_skipped", "", "", "", new { Now, Reason = "no_empty_tray" });
            ScheduleArrive();
            return;
        }
        State.Released++;
        _retained.KeepFed(State.Released);
        var first = Config.Route.FirstOrDefault(op => op == Op.Stacking);
        State.Trays[tray] = new TrayState { Code = tray, Lot = lot.Length > 0 ? lot : null, Op = first == 0 ? Config.Route[0] : first };
        Enqueue(State.Trays[tray].Op.ToString(), tray, Now);
        Log(LineCode, Arrive, lot.Length > 0 ? lot : tray, "", "", new { Tray = tray, Lot = lot, n = State.Released });
        if (Scenario.Trays is not { } max || State.Released < max) ScheduleArrive();
    }

    // ───────────── queues, wakes ─────────────

    public List<string> Queue(string key) => State.Queues.TryGetValue(key, out var q) ? q : State.Queues[key] = [];

    /// <summary>Puts a tray or item at the back of a queue. A future readyAt plans a wake, so a machine is asked then.</summary>
    public void Enqueue(string key, string code, long readyAt, bool front = false)
    {
        var q = Queue(key);
        if (front) q.Insert(0, code); else q.Add(code);
        WakeAt(readyAt);
    }

    public void WakeAt(long at)
    {
        if (at <= Now || !State.Wakes.Add(at)) return;
        Scheduler.Schedule(at, Wake, LineCode);
    }

    public TrayState Tray(string code) => State.Trays.TryGetValue(code, out var t) ? t : throw new InvalidOperationException($"트레이 {code} 를 라인이 모릅니다.");

    public ItemState Item(string code) => State.Items.TryGetValue(code, out var i) ? i : throw new InvalidOperationException($"물건 {code} 를 라인이 모릅니다.");

    public void SaveIds()
    {
        foreach (var (k, v) in Ids.Capture()) State.Ids[k] = v;
    }

    // ───────────── materials ─────────────

    /// <summary>
    /// Draws what cells units of the operation's materials need (perCell × cells, exact, oldest lot first, a lot may run out in the middle) for one pole or for any.
    /// Null when some material is not enough: nothing is drawn. Draws under 0.001 are left in the lot (the PLC carries quantities ×1000, J36).
    /// </summary>
    public List<MaterialUse>? Use(int op, string? pole, int cells)
    {
        var uses = new List<MaterialUse>();
        foreach (var m in Config.Materials)
        {
            if (!LineConfig.MaterialUse.TryGetValue(m.Code, out var use) || use.Op != op || (use.Pole is not null && use.Pole != pole)) continue;
            var left = State.MaterialLeft[m.Code];
            var need = Math.Round(m.PerCell * cells, 3);
            if (left.Sum() + 1e-9 < need) { GiveBack(uses); return null; }
            for (var i = 0; i < left.Count && need >= 0.001; i++)
            {
                if (left[i] < 0.001) continue;
                var take = Math.Round(Math.Min(left[i], need), 3);
                if (take < 0.001) continue;
                left[i] = Math.Round(left[i] - take, 3);
                need = Math.Round(need - take, 3);
                uses.Add(new MaterialUse(m.Code, i, m.LotCode(i + 1), take));
            }
        }
        return uses;
    }

    public void GiveBack(IEnumerable<MaterialUse> uses)
    {
        foreach (var u in uses) State.MaterialLeft[u.Material][u.LotIndex] = Math.Round(State.MaterialLeft[u.Material][u.LotIndex] + u.Qty, 3);
    }

    // ───────────── where trays go ─────────────

    /// <summary>What a Track-out left for the tray: closed (every cell NG, the tray is empty again), gone (end of the route), the same machine's next step, or a move.</summary>
    public enum After { Closed, Gone, SameMachine, Conveyor, Crane }

    /// <summary>
    /// A tray's run at op on machine from is over (its Track-out was acknowledged). NG positions leave the tray. Then: nothing good left, the lot closed and the
    /// tray is empty again; the route ends here, the tray leaves; the next step on the same long machine (P14 → P15), it stays; a single machine to a single
    /// machine no crane serves, the conveyor (FactorySim's queue, no MES location, J20); anything else, a crane move, through a REST place before P20.
    /// </summary>
    public After TrayOut(TrayState t, LineMachine from, int op, EquipmentRecord r)
    {
        var ng = (r.Cells ?? []).Where(c => c.Result == CellResult.Ng).Select(c => c.Pos).ToList();
        Physics?.Left(t, ng);
        foreach (var pos in ng) t.Positions.Remove(pos);
        if (op == Op.Stacking && r.Cells is { } cells) t.Positions = [.. cells.Where(c => c.Result == CellResult.Ok).Select(c => c.Pos).Order()];
        t.LastOutAt = Now;
        if (Physics is not null) RecordPhysics(t, op);
        t.Plan = null;
        if (r.QtyGood == 0)
        {
            EmptyAgain(t);
            State.Emptied++;
            return After.Closed;
        }
        if (Config.NextOp(op) is not { } next)
        {
            Physics?.Left(t, t.Positions);
            State.Trays.Remove(t.Code);
            return After.Gone;
        }
        t.Op = next;
        if (from.Config.Ops.Contains(next)) return After.SameMachine;
        var fromZone = from.Code;
        var rest = Routing.RestsBefore(Config, next);
        var crane = Routing.CraneFor(Config, fromZone, next, rest);
        if (crane is null && from.Config.Type == "single" && Config.MachinesFor(next).All(m => m.Type == "single"))
        {
            t.Location = null;
            Enqueue(next.ToString(), t.Code, Now);
            return After.Conveyor;
        }
        if (crane is null) throw new InvalidOperationException($"{t.Code}: {from.Code} 에서 P{next:00} 로 가는 크레인이 config cranes 에 없습니다.");
        t.Location ??= from.Config.Type == "single" ? Routing.PortOf(from.Code) : null;
        if (Routing.IsShipping(Config, next)) Cranes.Add(crane, new MoveTask(null, WarehouseZone(from), next, false));
        else Cranes.Add(crane, new MoveTask(t.Code, t.Location ?? throw new InvalidOperationException($"{t.Code}: 위치를 모릅니다."), next, rest));
        return After.Crane;
    }

    /// <summary>What the physics needs to remember of this Track-out: the electrolyte lot (P12), when formation (P15) and Shipping SoC (P19) ended.</summary>
    void RecordPhysics(TrayState t, int op)
    {
        t.Phys ??= new TrayPhysics();
        switch (op)
        {
            case 12:
                t.Phys.Electrolyte = t.Plan?.Uses.FirstOrDefault(u => u.Material == "ELECTROLYTE")?.LotCode;
                break;
            case 15:
                t.Phys.FormEndAt = Now;
                break;
            case 19:
                t.Phys.SocEndAt = Now;
                break;
        }
    }

    /// <summary>The zone a FIFO outbound request names: the warehouse bundle the tray stands in (J21: one entry of the crane's serves).</summary>
    static string WarehouseZone(LineMachine from) => from.Code;

    /// <summary>
    /// An operator took the tray off the line (carry note N15: MES refused a Track-in with LOT_CLOSED, a lot it closed at P22). Its cells leave as an NG cell does, the place is
    /// free, and it is an empty tray again, counted with the trays that left empty.
    /// </summary>
    public void Pulled(TrayState t)
    {
        EmptyAgain(t);
        t.Positions = [];
        t.Plan = null;
        t.Location = null;
        State.Emptied++;
    }

    /// <summary>A tray with nothing in it: back to the empty trays (line 1), out of the line (the seeded path).</summary>
    void EmptyAgain(TrayState t)
    {
        Physics?.Left(t, t.Positions);
        State.Trays.Remove(t.Code);
        if (!Config.Release.SeededLots) State.EmptyTrays.Add(t.Code);
    }

    /// <summary>
    /// A crane put the tray down at to (its MoveDone was acknowledged). The place it came from is free; at the dock it shipped and is an empty tray again;
    /// on a REST place it waits out the window and is moved on after it; on a port or position the machine there takes it in.
    /// </summary>
    public void TrayPut(string crane, MoveTask task, string tray, string to)
    {
        var t = Tray(tray);
        if (t.Location is { } from)
        {
            var src = Routing.Parse(from);
            if (src.Equipment is { } owner && _byCode.TryGetValue(owner, out var m)) m.Released(t.Code, src.Slot);
        }
        var place = Routing.Parse(to);
        if (place.Dock)
        {
            State.Shipped++;
            EmptyAgain(t);
            return;
        }
        t.Location = to;
        if (place.Rest)
        {
            var wait = Config.WaitFor(t.Op) ?? throw new InvalidOperationException($"P{t.Op:00} 앞 정치 시간이 routeWaits 에 없습니다.");
            t.ReadyAt = t.LastOutAt + wait.MinS; // REST → OCV only after the rest minimum
            Cranes.Add(crane, new MoveTask(t.Code, to, t.Op, false, t.ReadyAt));
            WakeAt(t.ReadyAt);
            return;
        }
        var machine = MachineOf(place.Equipment!);
        machine.Placed(t.Code, place.Slot);
    }

    // ───────────── modes ─────────────

    /// <summary>Asks every machine, in code order, whether it starts something now: its realism events first (a machine that is down starts nothing).</summary>
    public void Poll()
    {
        foreach (var m in _machines)
            if (!m.StepEvents()) m.Poll();
    }

    /// <summary>Nothing planned and nothing in any machine or queue: a line that reaches this has done all its work. A line with an end time is finished there.</summary>
    public bool Finished =>
        (Scenario.UntilFactoryTs is { } until && (Scheduler.Peek()?.Tick ?? long.MaxValue) > until)
        || (Scheduler.Peek() is null && _machines.All(m => m.Idle && m.HandshakeFree) && State.Queues.Values.All(q => q.Count == 0) && Cranes.Total == 0);

    /// <summary>
    /// Live mode: runs the events that came due in this much factory time, each at its own tick, with the machines stepped there and asked for work, then the rest
    /// of the time. Real time goes to the first step only, as the M0 stacker did.
    /// </summary>
    public void Advance(TimeSpan factory, TimeSpan real)
    {
        var target = (_liveNow > TimeSpan.FromSeconds(Scheduler.Tick) ? _liveNow : TimeSpan.FromSeconds(Scheduler.Tick)) + factory;
        while (Scheduler.Peek() is { } next && TimeSpan.FromSeconds(next.Tick) <= target)
        {
            var e = Scheduler.Take()!;
            _liveNow = TimeSpan.FromSeconds(e.Tick);
            Handle(e);
            StepAll(_liveNow, real);
            real = TimeSpan.Zero;
        }
        _liveNow = target;
        StepAll(target, real);
    }

    void StepAll(TimeSpan to, TimeSpan real)
    {
        Poll();
        foreach (var m in _machines) m.Handshake.Step(to > m.Handshake.FactoryNow ? to - m.Handshake.FactoryNow : TimeSpan.Zero, real);
        Poll();
    }

    public FactoryState Capture(LedgerPosition ledger, EventPosition events)
    {
        SaveIds();
        return new(StateSerializer.Format, Scenario, Scheduler.Capture(), [.. _machines.Select(m => m.Capture())],
            new IdPositions(State.Released, Issued(IdIssuer.Coil), Issued(IdIssuer.Stack), Issued(IdIssuer.Cell)), Rng.Capture(), ledger, events, Absent(), Copy(State));
    }

    long? Issued(string kind) => State.Ids.TryGetValue(kind, out var next) && next > 1 ? next : null;

    SortedDictionary<string, string> Absent()
    {
        var absent = new SortedDictionary<string, string>(NotYet, StringComparer.Ordinal);
        if (Physics is null) absent["hidden_state"] = "이 라인 설정에는 physics 가 없어 셀 숨은 상태를 만들지 않습니다(SimpleDistributionModel)";
        return absent;
    }

    /// <summary>What checkpoint.md section 2 lists and M1 does not have. Written out, so a reader of the file sees it was left out and why.</summary>
    static readonly SortedDictionary<string, string> NotYet = new(StringComparer.Ordinal)
    {
        ["customer_events"] = "출하 고객 사건 모듈이 M2 전에는 없습니다",
        ["physics_state"] = "랙 채널 상태는 라인 상태에 없습니다. 셀 숨은 상태와 금형 마모는 line_state.physics 에 있습니다",
    };
}
