using FactorySim.Equipment;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// A single machine (process-units chapter 8: tray Track-in, cell by cell, tray Track-out): P08 to P12, P17, P20, P22, P23 (which first takes out the cells the
/// permission's SortOut names). One tray at a time on its one port
/// (J20). A tray a crane put on the port is taken first and stays there when refused (J34: it holds the port); a tray off the conveyor comes from the operation's
/// queue and, refused, waits in FactorySim's waiting place (not a DB location) while the next one goes in. After P12, P17, P20 and P23 the tray stays on the port
/// until its crane picks it up; after the others it goes on by conveyor.
/// The stacker (P08) declares one coil per pole, two where a coil runs out inside the tray (the old coil, made earlier, first), and the separator lots;
/// it issues the 24 stack numbers at the Track-out, judges every stack with the Track-in's spec row on the value it wrote (J19, J36), and reports where the coils
/// switched (on a stack boundary: 30,000 sheets = 750 stacks of 40).
/// </summary>
public sealed class TrayMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    : LineMachine(line, config, ledger, retained, saved)
{
    static readonly string[] Poles = ["C", "A"];
    const int StacksPerCoil = TrackOutUnits.CellsPerCoil;

    string Port => Routing.PortOf(Code);

    public override bool Idle => Model.Current is null && Model.Port is null && !Model.Holding;

    /// <summary>A tray between its Track-in and its Track-out. One on the port before its Track-in, or after it waiting for its crane (Holding), is not in process.</summary>
    public override bool InProcess => Model.Current is not null && !Model.Holding;

    public override void Poll()
    {
        if (!HandshakeFree || Model.Current is not null || Model.Holding || Paused) return;
        if (Model.Port is { } onPort)
        {
            var t = Line.Tray(onPort);
            if (!Plan(t)) return;
            Model.Port = null;
            Start(t);
            return;
        }
        foreach (var op in Config.Ops)
        {
            var q = Line.Queue(op.ToString());
            for (var i = 0; i < q.Count; i++)
            {
                var t = Line.Tray(q[i]);
                if (t.ReadyAt > Now) continue;
                if (!Plan(t)) return; // what this tray needs is not there (a coil, a material lot): the trays behind it wait too, first in first out
                q.RemoveAt(i);
                Start(t);
                return;
            }
        }
    }

    void Start(TrayState t)
    {
        Model.Current = t.Code;
        Handshake.Enqueue(new WorkUnit(t.Code, t.Lot!, $"P{t.Op:00}", "", false, ProcessSeconds: ProcessSeconds(t.Op), Op: t.Op, Item: t.Code));
    }

    /// <summary>What the tray's Track-in declares, reserved now: the new tray lot and the coils and separator at P08, the BOM material at P10, P11, P12.</summary>
    bool Plan(TrayState t)
    {
        var plan = new TrayPlan();
        if (t.Op == Op.Stacking)
        {
            if (!PlanCoils(plan)) return false;
            if (Line.Use(8, null, NewLots.TrayCells) is not { } separator) { Undo(plan); return false; }
            plan.Uses = separator;
            if (t.Lot is null)
            {
                t.Lot = IdIssuer.TrayLotCode(t.Code, Line.Ids.Next(IdIssuer.TrayLot));
                Line.SaveIds();
            }
        }
        else if (t.Op is 10 or 11 or 12)
        {
            if (Line.Use(t.Op, null, t.Positions.Count) is not { } bom) return false;
            plan.Uses = bom;
        }
        plan.Inputs.AddRange(plan.Uses.Select(u => u.LotCode));
        t.Plan = plan;
        return true;
    }

    bool PlanCoils(TrayPlan plan)
    {
        foreach (var pole in Poles)
        {
            var stock = Line.State.CoilStock.TryGetValue(pole, out var s) ? s : Line.State.CoilStock[pole] = [];
            var hold = Model.Coils.GetValueOrDefault(pole);
            plan.HeldBefore[pole] = hold;
            if (hold is null || hold.StacksLeft == 0)
            {
                if (stock.Count == 0) { Undo(plan); return false; }
                hold = new CoilHold(stock[0], StacksPerCoil);
                plan.TakenFromStock[pole] = stock[0];
                stock.RemoveAt(0);
            }
            // Which coil and which of its stacks each position gets (the physics' burr): the held coil's next ones, past a switch the next coil from its first.
            void Cathode(CoilHold held, string? after)
            {
                if (pole != "C") return;
                for (var p = 1; p <= NewLots.TrayCells; p++)
                    plan.Cathode.Add(p <= held.StacksLeft ? new CoilStack(held.Coil, StacksPerCoil - held.StacksLeft + p) : new CoilStack(after!, p - held.StacksLeft));
            }
            if (hold.StacksLeft >= NewLots.TrayCells)
            {
                Cathode(hold, null);
                plan.Inputs.Add(hold.Coil);
                Model.Coils[pole] = hold with { StacksLeft = hold.StacksLeft - NewLots.TrayCells };
                continue;
            }
            // The coil runs out inside this tray: the stack after its last one is the first from the next coil, a switch on the stack boundary (sheets from first 0).
            if (stock.Count == 0) { Undo(plan); return false; }
            var next = stock[0];
            stock.RemoveAt(0);
            Cathode(hold, next);
            plan.TakenFromStock[pole + "+"] = next;
            plan.Inputs.Add(hold.Coil);
            plan.Inputs.Add(next);
            plan.Switches.Add(new CoilSwitch(pole, hold.StacksLeft + 1, 0));
            Model.Coils[pole] = new CoilHold(next, StacksPerCoil - (NewLots.TrayCells - hold.StacksLeft));
        }
        return true;
    }

    /// <summary>Puts back what a plan took: the coil holders as they were, the coils into stock in their order, the material drawn.</summary>
    void Undo(TrayPlan plan)
    {
        foreach (var (pole, hold) in plan.HeldBefore) Model.Coils[pole] = hold;
        foreach (var (key, coil) in plan.TakenFromStock.OrderByDescending(x => x.Key, StringComparer.Ordinal))
            Line.State.CoilStock[key.TrimEnd('+')].Insert(0, coil);
        Line.GiveBack(plan.Uses);
        plan.Cathode.Clear();
        plan.HeldBefore.Clear();
        plan.TakenFromStock.Clear();
        plan.Uses = [];
    }

    TrayState TrayOf(WorkUnit u) => Line.Tray(u.Item!);

    public override EquipmentRecord Request(WorkUnit u) =>
        Head(u) with { InputCodes = TrayOf(u).Plan is { Inputs.Count: > 0 } p ? p.Inputs : null };

    public override EquipmentRecord Started(WorkUnit u) => Head(u);

    protected override EquipmentRecord Outcome(WorkUnit u)
    {
        var t = TrayOf(u);
        var positions = u.Op == Op.Stacking ? Enumerable.Range(1, NewLots.TrayCells).ToList() : t.Positions;
        long? first = u.Op switch
        {
            8 => Line.Ids.Take(IdIssuer.Stack, NewLots.TrayCells),
            11 => Line.Ids.Take(IdIssuer.Cell, NewLots.TrayCells),
            _ => null,
        };
        Line.SaveIds();
        // StackCreated (spec 9장): the stacks' hidden state exists before anything is measured on them, P08's stack error included.
        if (u.Op == Op.Stacking && Line.Physics is { } physics) physics.Stacked(t, first!.Value, t.Plan?.Cathode ?? [], Now);
        var cells = positions.Select(p => Read(u.Op, p, u.Answer, Line.Physics is null ? null : t)).OfType<CellReading>().ToList();
        // OCV1 and when it was read stay on the tray: the physics' OCV2 reading needs the time (P20 → P22 self-discharge). The values are no longer judged with:
        // the OCV2 tester judges only its range (the Track-in answer's ocv2_v row) and MES judges the drop (Plant.Mes OcvJudge); the map keeps the state's shape.
        if (u.Op == Op.Ocv1 && Line.Physics is not null)
        {
            t.Phys ??= new TrayPhysics();
            t.Phys.Ocv1At = Now;
            t.Phys.Ocv1 = new SortedDictionary<int, double>(cells.ToDictionary(c => c.Pos, c => c.ValueNum!.Value));
        }
        var ng = cells.Count(c => c.Result == CellResult.Ng);
        return Head(u) with
        {
            QtyGood = (ushort)(positions.Count - ng), QtyBad = (ushort)ng, Cells = cells.Count > 0 ? cells : null, FirstUnitNo = first,
            CoilSwitches = u.Op == Op.Stacking && t.Plan is { Switches.Count: > 0 } p ? p.Switches : null,
        };
    }

    /// <summary>
    /// P08 (P2 Task 8, physics on): the dry room's dew point in Summary slot 1.
    /// P11's peel strength sample (P2 Task 1, config measure[] area "summary"): one tray in every (10) gets one value in its Summary slot, chosen by the tray's first
    /// cell number: the k-th tray of cells (k = (first − 1) / 24) is sampled when k is a multiple of every [가정]. The value is drawn from a stream named after the
    /// sampled cell (sample:{characteristic}:{CELL-…}, Fresh: no other stream moves and a replay draws the same value). The sample is virtual: the destructive
    /// peel test takes no cell out of the tray [가정]; taking the sample cell out is outside this plan.
    /// </summary>
    protected override IReadOnlyList<SummaryReading>? Summary(WorkUnit u, EquipmentRecord outcome)
    {
        // the stacker reports the dry room's dew point of the hour it tracks out in (Summary slot 1, LinePhysics.DewPointC), on a line with physics
        if (u.Op == Op.Stacking) return Line.Physics is { } physics ? SummaryOf(u.Op, [("dew_point_c", physics.DewPointC(Now))]) : null;
        if (u.Op != Op.Packaging || outcome.FirstUnitNo is not { } first) return null;
        var specs = Line.Config.Measure.Where(m => m.Op == u.Op && m.Area == Measure.MeasureSpec.Summary).OrderBy(m => m.Slot).ToList();
        var tray = (first - 1) / NewLots.TrayCells;
        var values = specs.Where(m => tray % m.Every == 0)
            .Select(m => SummaryValue(u.Op, m, Line.Rng.Fresh($"sample:{m.Characteristic}:{TrackOutUnits.Cell(first)}"))).ToList();
        return values.Count == 0 ? null : values;
    }

    public override void Allowed(WorkUnit u)
    {
        var t = TrayOf(u);
        t.Location = Port; // MES put it on the port with the permission (J20)
        // P23: MES names the cells it alone made NG at P22 (SortOutMask); they leave the tray before the inspection, as an NG cell leaves at its Track-out
        if (u.Op == Op.FinalInspection && u.Answer?.SortOut is { Count: > 0 } sortOut)
        {
            var removed = sortOut.Where(t.Positions.Contains).ToList();
            Line.Physics?.Left(t, removed);
            foreach (var pos in removed) t.Positions.Remove(pos);
        }
        PlanProcessDone(u);
    }

    static readonly int LotClosedNumber = HostAnswer.RejectNumber(ReasonCodes.LotClosed);

    public override void Refused(WorkUnit u)
    {
        var t = TrayOf(u);
        if (t.Plan is { } plan) Undo(plan);
        t.Plan = null;
        if (u.Answer?.RejectCode == LotClosedNumber)
        {
            // Carry note N15: MES closed the lot (at P22 it made every cell NG, though the tester called them OK and the tray came on). LOT_CLOSED is the
            // only refusal that is never lifted, so the operator pulls the tray, its cells leave, and it is an empty tray again. Any other refusal (STEP_MISMATCH
            // included) waits and asks again.
            Model.Current = null;
            Line.Pulled(t);
            return;
        }
        var delay = RetryDelay(u.Answer);
        Model.Current = null;
        PauseFor(u.Answer, delay);
        if (t.Location == Port)
        {
            // A crane put it here: it stays and holds the port (J34) until it is let in.
            Model.Port = t.Code;
            Model.RetryAt = Now + delay;
            Line.WakeAt(Model.RetryAt);
            return;
        }
        t.ReadyAt = Now + delay;
        Line.Enqueue(t.Op.ToString(), t.Code, t.ReadyAt, front: true);
    }

    protected override void Done(WorkUnit u, EquipmentRecord r)
    {
        var t = TrayOf(u);
        switch (Line.TrayOut(t, this, u.Op, r))
        {
            case FactoryLine.After.Crane:
                Model.Holding = true; // on the port until the crane has it
                break;
            default:
                Model.Current = null;
                Model.Holding = false;
                break;
        }
    }

    public override void Placed(string tray, int slot)
    {
        if (Model.Port is not null || Model.Current is not null)
            throw new InvalidOperationException($"{Code}: 포트에 {Model.Port ?? Model.Current} 가 있는데 크레인이 {tray} 를 내려놓았습니다. MES 배정과 맞지 않습니다.");
        Model.Port = tray;
        Model.RetryAt = 0;
    }

    public override void Released(string tray, int slot)
    {
        if (Model.Current != tray) return;
        Model.Current = null;
        Model.Holding = false;
    }
}
