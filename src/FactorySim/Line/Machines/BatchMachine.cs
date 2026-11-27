using FactorySim.Equipment;
using FactorySim.Kernel;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// A batch machine (process-units chapter 8: put in together, time passes, take out). P01 mixing: one released batch at a time makes slurry SLY-{pole}-n from the
/// pole's material lots into a free tank (P02 has no Track-in, J30; the transfer starts the P03 window). P06 vacuum drying: sixteen slit rolls of one pole
/// (process-units chapter 2, never two poles in one batch) go in one by one under one dry batch code, dry together, and come out one by one.
/// [가정] A roll refused on its way in goes back to the queue and the batch goes on without it, so a dry batch after a refusal can hold fewer than sixteen.
/// </summary>
public sealed class BatchMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    : LineMachine(line, config, ledger, retained, saved)
{
    bool Dryer => Config.Ops.Contains(6);
    string Pole => Config.Pole ?? throw new InvalidOperationException($"{Code} 에 극이 없습니다.");

    public override bool Idle => Dryer ? Model.Group is null && Model.Slots.Count == 0 : Model.Current is null;

    public override void Poll()
    {
        if (!HandshakeFree || Paused) return;
        if (Dryer) PollDryer(); else PollMixer();
    }

    // ───────────── P01 ─────────────

    void PollMixer()
    {
        if (Model.Current is not null || Model.RetryAt > Now || Line.State.PendingBatches.GetValueOrDefault(Pole) <= 0) return;
        // A tank of this pole's side [가정: cathode TANK-1, TANK-2, anode TANK-3, TANK-4, by code order], first free one.
        var tanks = Line.State.Tanks.Keys.Order(StringComparer.Ordinal).ToList();
        var mine = Pole == "C" ? tanks.Take(tanks.Count / 2) : tanks.Skip(tanks.Count / 2);
        var tank = mine.FirstOrDefault(t => Line.State.Tanks[t] is null);
        if (tank is null) return;
        if (Line.Use(1, Pole, LineConfig.CellsPerBatch) is not { } uses) return; // a material ran out: no batch
        var code = IdIssuer.BatchCode(Pole, Line.Ids.Next(IdIssuer.Batch));
        Line.SaveIds();
        Line.State.Tanks[tank] = code;
        Line.State.Items[code] = new ItemState { Code = code, Kind = "batch", Pole = Pole, Lot = TrackOutUnits.LotOf(code), Op = 1, Tank = tank, NewCode = code, Uses = uses };
        Model.Current = code;
        Handshake.Enqueue(new WorkUnit("", TrackOutUnits.LotOf(code), "P01", "", false, ProcessSeconds: ProcessSeconds(1), Op: 1, Item: code));
    }

    // ───────────── P06 ─────────────

    void PollDryer()
    {
        // Out first: a finished batch empties before anything else.
        if (Model.Slots.FirstOrDefault(s => s.Value.State == "done") is { Value: not null } done)
        {
            Handshake.Enqueue(new WorkUnit("", Line.Item(done.Value.Item).Lot, "P06", "", false, Phase: Phases.Result, Slot: done.Key, Op: 6, Item: done.Value.Item,
                Answer: done.Value.Answer));
            return;
        }
        if (Model.Group is not null)
        {
            if (Model.GroupNext < Model.GroupRolls.Count)
            {
                var roll = Line.Item(Model.GroupRolls[Model.GroupNext]);
                Handshake.Enqueue(new WorkUnit("", roll.Lot, "P06", "", false, Phase: Phases.Request, Slot: Model.GroupNext + 1, Op: 6, Item: roll.Code));
            }
            return;
        }
        // A new batch: the pole whose sixteenth ready roll came first [가정: C before A on a tie].
        string? pole = null;
        var best = long.MaxValue;
        foreach (var p in new[] { "C", "A" })
        {
            var ready = Line.Queue($"6:{p}").Select(Line.Item).Where(x => x.ReadyAt <= Now).ToList();
            if (ready.Count < LineConfig.DryBatchRolls) continue;
            var at = ready[LineConfig.DryBatchRolls - 1].LastOutAt;
            if (at < best) (best, pole) = (at, p);
        }
        if (pole is null) return;
        var q = Line.Queue($"6:{pole}");
        var rolls = q.Where(code => Line.Item(code).ReadyAt <= Now).Take(LineConfig.DryBatchRolls).ToList();
        foreach (var r in rolls) q.Remove(r);
        Model.Group = IdIssuer.DryCode(Line.Ids.Next(IdIssuer.Dry));
        Line.SaveIds();
        Model.GroupPole = pole;
        Model.GroupRolls = rolls;
        Model.GroupNext = 0;
        var first = Line.Item(rolls[0]);
        Handshake.Enqueue(new WorkUnit("", first.Lot, "P06", "", false, Phase: Phases.Request, Slot: 1, Op: 6, Item: first.Code));
    }

    /// <summary>The batch has gone in as far as it goes: dry for the operation's time, or, when nothing went in, give up the batch.</summary>
    void Loaded()
    {
        if (Model.GroupNext < Model.GroupRolls.Count) return;
        if (Model.Slots.Count == 0)
        {
            Model.Group = null;
            Model.GroupRolls = [];
            return;
        }
        Line.Scheduler.Schedule(Now + ProcessSeconds(6), FactoryLine.SlotDone, Code, Canonical.Json(new { item = Model.Group, group = Model.Group }));
    }

    public override void OnEvent(ScheduledEvent e)
    {
        foreach (var s in Model.Slots.Values.Where(s => s.State == "run")) s.State = "done";
    }

    // ───────────── records ─────────────

    public override EquipmentRecord Request(WorkUnit u)
    {
        if (Dryer) return Head(u) with { GroupCode = Model.Group };
        var item = Line.Item(u.Item!);
        return Head(u) with { NewUnitCode = item.NewCode, InputCodes = [.. item.Uses.Select(x => x.LotCode)] };
    }

    protected override EquipmentRecord Outcome(WorkUnit u)
    {
        if (Dryer) return Head(u) with { QtyGood = NewLots.MotherRollM };
        var item = Line.Item(u.Item!);
        // the whole batch went to the tank; every declared lot is reported with what was drawn from it
        return Head(u) with
        {
            QtyGood = NewLots.SlurryBatchKg, InputCodes = [.. item.Uses.Select(x => x.LotCode)], InputQty = [.. item.Uses.Select(x => x.Qty)], ToEquipmentCode = item.Tank,
        };
    }

    /// <summary>
    /// The batch's Summary: P01 the slurry's solids and viscosity (cathode only); P06 the dry batch's one Karl Fischer moisture, on its first roll's Track-out only
    /// (ruling G7b; the other slots send none). A line without physics reports none.
    /// </summary>
    protected override IReadOnlyList<SummaryReading>? Summary(WorkUnit u, EquipmentRecord outcome)
    {
        if (Line.Physics is not { } physics) return null;
        if (!Dryer) return SummaryOf(1, physics.MixingSummary(u.Item!, Pole));
        return FirstOut(u.Slot) ? SummaryOf(6, physics.DryingSummary(Model.Group!)) : null;
    }

    /// <summary>
    /// The dry batch's first Track-out: slot k holds GroupRolls[k − 1], the batch empties in slot order, and a roll that went out has left step 6 (Op 7, or gone
    /// after P07), while one refused on its way in is back in the queue at 6. So slot k is first when every roll before it in the batch is still at 6 and in no slot.
    /// Worked out from what the batch holds, so no state is added to the checkpoint.
    /// </summary>
    bool FirstOut(int slot) => Model.GroupRolls.Take(slot - 1).All(code =>
        Line.State.Items.TryGetValue(code, out var roll) && roll.Op == 6 && !Model.Slots.Values.Any(s => s.Item == code));

    public override void Allowed(WorkUnit u)
    {
        if (!Dryer)
        {
            Line.State.PendingBatches[Pole]--;
            PlanProcessDone(u);
            return;
        }
        Model.Slots[u.Slot] = new SlotModel { Item = u.Item!, Op = 6, State = "run", Answer = u.Answer };
        Model.GroupNext++;
        Loaded();
    }

    public override void Refused(WorkUnit u)
    {
        var delay = RetryDelay(u.Answer);
        if (!Dryer)
        {
            var item = Line.Item(u.Item!);
            Line.GiveBack(item.Uses);
            Line.State.Tanks[item.Tank!] = null;
            Line.State.Items.Remove(item.Code); // its number is not used again: a gap, never a repeat
            Model.Current = null;
            PauseFor(u.Answer, delay); // on a line with events, PM_DUE marks a PM due (Line/Events/Maintenance), which then decides when the mixer asks again
            if (Model.PmDue) return;
            Model.RetryAt = Now + delay;
            Line.WakeAt(Model.RetryAt);
            return;
        }
        var roll = Line.Item(u.Item!);
        PauseFor(u.Answer, delay);
        roll.ReadyAt = Now + delay;
        Line.Enqueue($"6:{roll.Pole}", roll.Code, roll.ReadyAt, front: true);
        if (Model.PmDue)
        {
            // [가정] A PM is due: the rolls of the batch not yet asked for go back behind the refused one, and the batch dries with what is in (none: no batch),
            // so the dryer empties and the PM can start (J22).
            Line.Queue($"6:{roll.Pole}").InsertRange(1, Model.GroupRolls.Skip(Model.GroupNext + 1));
            Model.GroupRolls = [.. Model.GroupRolls.Take(Model.GroupNext + 1)];
        }
        Model.GroupNext++;
        Loaded();
    }

    protected override void Done(WorkUnit u, EquipmentRecord r)
    {
        var item = Line.Item(u.Item!);
        item.LastOutAt = Now;
        item.Uses = [];
        item.NewCode = null;
        if (!Dryer)
        {
            // In the tank now. The coater may take it after the P03 minimum, counted from this transfer (process-units chapter 5).
            Model.Current = null;
            item.Op = 3;
            item.ReadyAt = Now + (Line.Config.WaitFor(3)?.MinS ?? 0);
            Line.Enqueue($"3:{Pole}", item.Code, item.ReadyAt);
            return;
        }
        Model.Slots.Remove(u.Slot);
        item.Op = 7;
        item.ReadyAt = Now;
        Line.Enqueue($"7:{item.Pole}", item.Code, Now);
        if (Model.Slots.Count == 0 && Model.GroupNext >= Model.GroupRolls.Count)
        {
            Model.Group = null;
            Model.GroupRolls = [];
        }
    }
}
