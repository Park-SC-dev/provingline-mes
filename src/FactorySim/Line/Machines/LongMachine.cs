using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Measure;
using FactorySim.Physics;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Machines;

/// <summary>
/// A long machine (process-units chapter 8: tray Track-in, a long time, results kept locally, Track-out): pre-aging, the charge racks (P14, P15, P18, P19 on one
/// position), HT and RT aging, the warehouse (P24). Its slots run in parallel; its handshake is one at a time and carries the slot number. A tray arrives by crane
/// on a position MES chose (PRE-0007 is slot 7) and leaves by crane, or stays for the next step of the same rack. Finished slots go out before new ones go in.
/// A slot is never asked for twice and never past the slot count (Load).
/// </summary>
public sealed class LongMachine(FactoryLine line, EquipmentConfig config, IEquipmentLedger ledger, IRetainedNumbers retained, EquipmentSnapshot? saved)
    : LineMachine(line, config, ledger, retained, saved)
{
    public override bool Idle => Model.Slots.Count == 0;

    /// <summary>Takes a tray into slot; false when the slot does not exist or is taken, and then no request is ever made for it.</summary>
    public bool Load(string tray, int slot)
    {
        if (slot < 1 || slot > Config.Slots || Model.Slots.ContainsKey(slot)) return false;
        Model.Slots[slot] = new SlotModel { Item = tray, Op = Line.Tray(tray).Op, State = "load" };
        Model.Loads.Add(slot);
        return true;
    }

    public override void Placed(string tray, int slot)
    {
        if (!Load(tray, slot))
            throw new InvalidOperationException($"{Code}: 자리 {slot} 에 {tray} 를 받을 수 없습니다(자리 수 {Config.Slots}, 이미 있음 {Model.Slots.ContainsKey(slot)}). MES 배정과 맞지 않습니다.");
    }

    public override void Poll()
    {
        if (!HandshakeFree) return;
        if (Model.Slots.FirstOrDefault(s => s.Value.State == "done") is { Value: not null } done)
        {
            var t = Line.Tray(done.Value.Item);
            Handshake.Enqueue(new WorkUnit(t.Code, t.Lot!, $"P{done.Value.Op:00}", "", false, Phase: Phases.Result, Slot: done.Key, Op: done.Value.Op, Item: t.Code,
                Answer: done.Value.Answer));
            return;
        }
        if (Paused) return; // a machine-side refusal stops new Track-ins; finished slots above still go out
        foreach (var slot in Model.Loads)
        {
            var s = Model.Slots[slot];
            if (s.RetryAt > Now) continue;
            var t = Line.Tray(s.Item);
            Handshake.Enqueue(new WorkUnit(t.Code, t.Lot!, $"P{s.Op:00}", "", false, Phase: Phases.Request, Slot: slot, Op: s.Op, Item: t.Code));
            return;
        }
    }

    public override EquipmentRecord Request(WorkUnit u) => Head(u);

    protected override EquipmentRecord Outcome(WorkUnit u)
    {
        var t = Line.Tray(u.Item!);
        var cells = t.Positions.Select(p => Read(u.Op, p, u.Answer, t, u.Slot)).OfType<CellReading>().ToList(); // a rack's charger channel: this rack, the slot, the position
        var ng = cells.Count(c => c.Result == CellResult.Ng);
        return Head(u) with { QtyGood = (ushort)(t.Positions.Count - ng), QtyBad = (ushort)ng, Cells = cells.Count > 0 ? cells : null };
    }

    /// <summary>
    /// P13, P16 and P21 (P2 Task 8, physics on): the tray's temperature summary and stay in Summary slots 1~4.
    /// P15 with curves on (Line.Curves): each reading's charge curve, ending on the values this Track-out reports for it (FormationModel.Curve, from
    /// the cell's own stream phys:curve:{stack}), written under this machine's code and this Track-out's seq; Summary slot 1 says how many were written
    /// (curve_count: every reading's, or 0 when building or writing any of them failed, for whatever reason: curves never stop the Track-out). Curves off,
    /// or any other operation: no Summary.
    /// </summary>
    protected override IReadOnlyList<SummaryReading>? Summary(WorkUnit u, EquipmentRecord outcome)
    {
        // an aging Track-out (P13, P16, P21) on a line with physics reports the tray's temperature average, minimum, maximum (LinePhysics.ChamberTemps)
        // and its stay, the factory seconds from the Track-in this machine was allowed to the Track-out
        if (u.Op is 13 or 16 or 21)
            return Line.Physics is { } aging ? SummaryOf(u.Op, aging.AgingSummary(Line.Tray(u.Item!), u.Op, Now - Model.Slots[u.Slot].StartedAt)) : null;
        if (u.Op != 15 || Line.Curves is not { } store || Line.Physics is not { } physics || outcome.Cells is not { Count: > 0 } cells) return null;
        var written = store.WriteTrackOut(Code, Handshake.Seq, () =>
        {
            var first = Line.Tray(u.Item!).Phys?.FirstStack ?? throw new InvalidOperationException($"{u.Item}: 스택 번호가 없는 트레이입니다(P08 전).");
            return cells.Select(c => (c.Pos, FormationModel.Curve(physics.Config, Reported(c), Line.Rng.Fresh($"phys:curve:{LinePhysics.StackCode(first, c.Pos)}")))).ToList();
        });
        return SummaryOf(15, [("curve_count", written)]);
    }

    /// <summary>The step summary as this machine reports it for one cell (the PLC values, J36): the curve ends on what MES stores.</summary>
    static FormationStep Reported(CellReading c) =>
        new(c.Extra1 ?? throw Missing(c, "end_v"), c.ValueNum ?? throw Missing(c, "charge_ah"), c.Extra2 ?? throw Missing(c, "max_temp_c"), c.Extra3 ?? throw Missing(c, "coulombic_eff"));

    static InvalidOperationException Missing(CellReading c, string characteristic) => new($"P15 자리 {c.Pos} 에 {characteristic} 값이 없어 곡선을 만들 수 없습니다.");

    public override void Allowed(WorkUnit u)
    {
        var s = Model.Slots[u.Slot];
        s.State = "run";
        s.Answer = u.Answer;
        s.StartedAt = Now; // the stay an aging Track-out reports starts here
        Model.Loads.Remove(u.Slot);
        Line.Scheduler.Schedule(Now + ProcessSeconds(u.Op), FactoryLine.SlotDone, Code, Canonical.Json(new { item = u.Item, slot = u.Slot }));
    }

    public override void Refused(WorkUnit u)
    {
        var s = Model.Slots[u.Slot];
        s.RetryAt = Now + RetryDelay(u.Answer);
        Line.WakeAt(s.RetryAt);
        PauseFor(u.Answer, RetryDelay(u.Answer));
    }

    public override void OnEvent(ScheduledEvent e)
    {
        using var p = System.Text.Json.JsonDocument.Parse(e.Payload);
        var slot = p.RootElement.GetProperty("slot").GetInt32();
        Model.Slots[slot].State = "done";
    }

    protected override void Done(WorkUnit u, EquipmentRecord r)
    {
        var t = Line.Tray(u.Item!);
        var s = Model.Slots[u.Slot];
        switch (Line.TrayOut(t, this, u.Op, r))
        {
            case FactoryLine.After.SameMachine:
                // The next step on this rack position (P14 → P15, P18 → P19): no move, a new Track-in on the same slot.
                s.Op = t.Op;
                s.State = "load";
                s.Answer = null;
                s.RetryAt = 0;
                Model.Loads.Add(u.Slot);
                break;
            case FactoryLine.After.Crane:
                s.State = "pick";
                break;
            default:
                Model.Slots.Remove(u.Slot);
                break;
        }
    }

    public override void Released(string tray, int slot)
    {
        if (Model.Slots.TryGetValue(slot, out var s) && s.Item == tray) Model.Slots.Remove(slot);
    }
}
