using FactorySim.Equipment;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// A roll machine (process-units chapter 8: start, run, end, Track-out at the end): P03 coating, P04 calendering, P05 slitting, P07 notching. One roll at a time,
/// of its own pole, taken from the queue of its operation and pole, oldest first.
/// P03 makes the mother roll MR-{pole}-n from a slurry batch and the foil (J18, inputs reported with their quantities); P05 cuts it into four slit
/// rolls from FirstUnitNo; P07 makes the coil COIL-{pole}-n of 30,000 sheets from one slit roll with the mounted die (INV-R5).
/// </summary>
public sealed class RollMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    : LineMachine(line, config, ledger, retained, saved)
{
    int Op => Config.Ops[0];
    string Pole => Config.Pole ?? throw new InvalidOperationException($"{Code} 에 극이 없습니다.");
    string Key => $"{Op}:{Pole}";

    public override bool Idle => Model.Current is null;

    public override void Poll()
    {
        if (!HandshakeFree || Model.Current is not null || Paused) return;
        var q = Line.Queue(Key);
        var i = q.FindIndex(code => Line.Item(code).ReadyAt <= Now);
        if (i < 0) return;
        var item = Line.Item(q[i]);
        switch (Op)
        {
            case 3:
                if (Line.Use(3, Pole, LineConfig.CellsPerBatch) is not { } foil) return; // no foil left: the batch waits
                item.Uses = foil;
                item.NewCode ??= IdIssuer.RollCode(Pole, Line.Ids.Next(IdIssuer.Roll));
                break;
            case 7:
                item.NewCode ??= IdIssuer.CoilCode(Pole, Line.Ids.Next(IdIssuer.Coil));
                break;
        }
        Line.SaveIds();
        q.RemoveAt(i);
        Model.Current = item.Code;
        var lot = Op is ProvingLine.Contracts.Op.Coating or ProvingLine.Contracts.Op.Notching ? TrackOutUnits.LotOf(item.NewCode!) : item.Lot;
        Handshake.Enqueue(new WorkUnit("", lot, $"P{Op:00}", "", false, ProcessSeconds: ProcessSeconds(Op), Op: Op, Item: item.Code));
    }

    ItemState ItemOf(WorkUnit u) => Line.Item(u.Item!);

    /// <summary>The notching die on the machine now: config's mounted one until a die change (Line/Events/ToolChanges) put on the next.</summary>
    string? Tool => Op == ProvingLine.Contracts.Op.Notching ? Events.ToolChanges.Mounted(this) : null;

    public override EquipmentRecord Request(WorkUnit u)
    {
        var item = ItemOf(u);
        return Op switch
        {
            3 => Head(u) with { NewUnitCode = item.NewCode, InputCodes = [item.Code, .. item.Uses.Select(x => x.LotCode)] },
            7 => Head(u) with { NewUnitCode = item.NewCode, ToolCode = Tool, InputCodes = [item.Code] },
            _ => Head(u),
        };
    }

    protected override EquipmentRecord Outcome(WorkUnit u)
    {
        var item = ItemOf(u);
        return Op switch
        {
            // the whole batch (its kg) and the foil drawn; every declared input is reported
            3 => Head(u) with
            {
                QtyGood = NewLots.MotherRollM, InputCodes = [item.Code, .. item.Uses.Select(x => x.LotCode)], InputQty = [NewLots.SlurryBatchKg, .. item.Uses.Select(x => x.Qty)],
            },
            5 => Head(u) with { QtyGood = NewLots.MotherRollM, FirstUnitNo = SlitBlock() },
            7 => Head(u) with { QtyGood = NewLots.CoilSheets, ToolCode = Tool },
            _ => Head(u) with { QtyGood = NewLots.MotherRollM },
        };
    }

    /// <summary>
    /// The roll's Summary: P03 the coating gauge's loading statistics and thickness, P04 thickness, porosity, density, P05 the width, P07 the tab CCD NG
    /// count (LinePhysics). A line without physics (stacker-only) reports none.
    /// </summary>
    protected override IReadOnlyList<SummaryReading>? Summary(WorkUnit u, EquipmentRecord outcome)
    {
        if (Line.Physics is not { } physics) return null;
        var item = ItemOf(u);
        return SummaryOf(Op, Op switch
        {
            3 => physics.CoatingSummary(item.Code, item.NewCode!, Pole),
            4 => physics.CalenderingSummary(item),
            5 => physics.SlittingSummary(item),
            7 => physics.NotchingSummary(item.NewCode!),
            _ => null,
        });
    }

    long SlitBlock()
    {
        var first = Line.Ids.Take(IdIssuer.Slit, TrackOutUnits.SlitLanes);
        Line.SaveIds();
        return first;
    }

    public override void Allowed(WorkUnit u) => PlanProcessDone(u);

    public override void Refused(WorkUnit u)
    {
        var item = ItemOf(u);
        Line.GiveBack(item.Uses);
        item.Uses = [];
        item.ReadyAt = Now + RetryDelay(u.Answer);
        Model.Current = null;
        PauseFor(u.Answer, RetryDelay(u.Answer));
        Line.Enqueue(Key, item.Code, item.ReadyAt, front: true);
    }

    protected override void Done(WorkUnit u, EquipmentRecord r)
    {
        var item = ItemOf(u);
        Model.Current = null;
        switch (Op)
        {
            case 3:
                if (item.Tank is { } tank) Line.State.Tanks[tank] = null;
                Line.State.Items.Remove(item.Code);
                var roll = new ItemState { Code = item.NewCode!, Kind = "roll", Pole = Pole, Lot = TrackOutUnits.LotOf(item.NewCode!) };
                Line.Physics?.MotherRoll(item.Code, roll);
                Next(roll, 4);
                break;
            case 5:
                Line.State.Items.Remove(item.Code);
                for (var lane = 0; lane < TrackOutUnits.SlitLanes; lane++)
                {
                    var code = TrackOutUnits.SlitRoll(Pole, r.FirstUnitNo!.Value + lane);
                    Next(new ItemState { Code = code, Kind = "slit", Pole = Pole, Lot = TrackOutUnits.LotOf(code), Loading = item.Loading }, 6);
                }
                break;
            case 7:
                Line.Physics?.Coil(item, item.NewCode!, Tool, NewLots.CoilSheets); // the die wears by the coil's sheets, as MES counts them (Track-out)
                Line.State.Items.Remove(item.Code);
                var stock = Line.State.CoilStock.TryGetValue(Pole, out var s) ? s : Line.State.CoilStock[Pole] = [];
                stock.Add(item.NewCode!);
                break;
            default:
                Next(item, Line.Config.NextOp(Op)!.Value);
                break;
        }
    }

    void Next(ItemState item, int op)
    {
        item.Op = op;
        item.LastOutAt = Now;
        item.ReadyAt = Now;
        item.Uses = [];
        item.NewCode = null;
        Line.State.Items[item.Code] = item;
        Line.Enqueue($"{op}:{item.Pole}", item.Code, Now);
    }
}
