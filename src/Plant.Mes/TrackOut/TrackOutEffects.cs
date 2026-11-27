using Dapper;
using Npgsql;
using Plant.Mes.Equipment;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Plant.Mes.TrackOut;

/// <summary>A unit bound to the tray now (open carrier_bindings row).</summary>
public sealed record BoundUnit(long BindingId, int Position, long UnitId, string UnitCode, int UnitRank, long FromAt);

/// <summary>A unit the run's Track-in declared (wip.run_inputs): its material when it is a material lot, its pole when it is a notched coil.</summary>
public sealed record DeclaredInput(long UnitId, string UnitCode, int UnitRank, string? MaterialCode, string? CoilPole);

/// <summary>The tray's open placement.</summary>
public sealed record OpenPlacement(long PlacementId, string LocationCode, long FromAt);

/// <summary>
/// What the Track-out of one run is judged and written with, read once after the lot lock, inside the Track-out transaction, each value in its own statement.
/// Bound/Placement are the tray's (empty without a tray). Limits are the spec rows valid at the run's Track-in time, one per judged cell slot, slot order (J19);
/// Characteristics what the operation measures (mdm.op_characteristics: slot → name, rule, scrap cause). Bom is material code → qty_per of the
/// lot's product at the run's operation, valid at the run's Track-in time (the BOM the Track-in checked). TakenCodes are the unit or lot codes this Track-out would
/// create that already exist. TankQualified answers for P01's ToEquipmentCode.
/// </summary>
public sealed record TrackOutFacts(
    string EquipmentType, string? EquipmentPole, long? LotUnitId, int? CarrierId, short ProductId, short? NextStep, string? RunToolCode, int? RunToolId,
    IReadOnlyList<BoundUnit> Bound, IReadOnlyList<DeclaredInput> Inputs, IReadOnlyList<SpecLimit> Limits, IReadOnlyDictionary<string, decimal> Bom,
    OpenPlacement? Placement, IReadOnlyList<string> TakenCodes, bool TankQualified)
{
    /// <summary>The operation's mdm.op_characteristics rows (CellJudge.CharacteristicsAsync). Empty where it measures nothing.</summary>
    public IReadOnlyList<OpCharacteristic> Characteristics { get; init; } = [];

    /// <summary>
    /// The spec rows MES judges this run's Summary values with (SummaryJudge.LimitsAsync, valid at the run's Track-in; P2 Task 1). Empty where the Track-out
    /// carries no summary and the operation requires none (0024), or the operation judges none.
    /// </summary>
    public IReadOnlyList<SpecLimit> SummaryLimits { get; init; } = [];

    /// <summary>The required summaries (0024) this Track-out should carry and does not (SummaryJudge.Missing): each holds the lot SUMMARY_MISSING. Empty elsewhere.</summary>
    public IReadOnlyList<string> SummaryMissing { get; init; } = [];

    /// <summary>
    /// Open lots whose unit was made from the run's lot unit before this Track-out (wip.material_edges, any depth). Read only when the Track-out carries a summary
    /// or misses a required one.
    /// A summary NG with any of them is refused (carry note C1): by the routing order there are none, and a Hold on them would lock lot rows out of order.
    /// </summary>
    public long OlderDescendantLots { get; init; }

    /// <summary>The characteristics this operation reports in its Summary slots (area summary), slot order. A summary value under any other name is refused.</summary>
    public IReadOnlyList<string> SummaryNames => [.. Characteristics.Where(x => x.Area == OpCharacteristic.Summary).OrderBy(x => x.Slot).Select(x => x.Characteristic)];

    /// <summary>The characteristic each cell slot carries at this operation (area cell), by slot.</summary>
    public IReadOnlyDictionary<int, string> SlotNames => Characteristics.Where(x => x.Area == OpCharacteristic.Cell && x.Slot is not null)
        .ToDictionary(x => x.Slot!.Value, x => x.Characteristic);

    /// <summary>
    /// P22: MES's judgment of each reported position with an OCV2 (OcvJudge, on its unit's latest P20 reading as OCV1 and the ocv_drop_v row valid at the run's
    /// Track-in). Empty elsewhere.
    /// </summary>
    public IReadOnlyDictionary<int, OcvVerdict> Ocv { get; init; } = new Dictionary<int, OcvVerdict>();

    /// <summary>P22: the scrap cause of a cell only MES made NG (the ng_reason of the MES-judged characteristic, OCV_NG). Null elsewhere.</summary>
    public string? OcvNgReason { get; init; }

    /// <summary>P22: days from the lot's latest P20 readings to this Track-out (K's denominator). Null elsewhere or without a P20 reading.</summary>
    public double? OcvDtDays { get; init; }

    /// <summary>P23: the grade bins valid at the run's Track-in (GradeRule.BinsAsync). Empty elsewhere, and on a database seeded before 0014 (no grade is written).</summary>
    public IReadOnlyList<GradeBin> GradeBins { get; init; } = [];

    /// <summary>P23: each bound position's grade inputs, as stored: its unit's latest P18 discharge (Ah) and the acir_mohm and k_value (mV/day) of its latest P22 reading. Empty elsewhere.</summary>
    public IReadOnlyDictionary<int, GradeInputs> Grading { get; init; } = new Dictionary<int, GradeInputs>();
}

/// <summary>What GradeRule grades one cell with; null where the cell has no such stored value.</summary>
public sealed record GradeInputs(double? DischargeAh, double? AcirMohm, double? KValue);

/// <summary>
/// The per-operation effect of an accepted Track-out (process-units chapter 3, J18), and the checks that must hold before it can be written.
/// One function per kind of operation; ApplyAsync calls them in the lock order of data-model 10장: the run's lot (taken by the skeleton) → input lots → the die (P07)
/// → the equipment state row last. Location rows are never locked here: closing a placement frees a location, it never takes one (J34).
/// Tray effects apply to tray lots, which on line 1 are the only lots at P08..P24; the M0 test line's unit lots at ops 10 and 20 get the lot progress alone.
/// </summary>
public static class TrackOutEffects
{
    /// <summary>The next move of a tray after these single-machine operations is a conveyor (J20): the Track-out frees the port. After P12, P17, P20, P23 a crane
    /// picks the tray up and its MoveDone closes the port placement (J34).</summary>
    static readonly int[] ConveyorNext = [8, 9, 10, 11, 22];

    /// <summary>Ranks a declared input may have at an operation that turns inputs into lineage edges (mdm.edge_rules into the operation's output).</summary>
    static readonly Dictionary<int, int[]> InputRanks = new() { [1] = [1], [3] = [1, 2], [7] = [4], [8] = [1, 5] };

    static readonly string[] Poles = ["C", "A"];

    // ───────────── facts ─────────────

    public static async Task<TrackOutFacts> LoadAsync(NpgsqlConnection c, NpgsqlTransaction tx, LotRef lot, RunRef run, TrackOutRequest r, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
        var head = await c.QuerySingleAsync<(string Type, string? Pole, long? UnitId, int? CarrierId, short ProductId, string? ToolCode, int? ToolId)>(Q("""
            SELECT e.equipment_type, e.pole, l.unit_id, l.carrier_id, l.product_id, t.tool_code, t.tool_id
            FROM wip.step_results s JOIN mdm.equipment e USING (equipment_id) JOIN wip.lots l ON l.lot_id = @lot LEFT JOIN eqp.tools t ON t.tool_id = s.tool_id
            WHERE s.run_id = @run
            """, new { lot = lot.LotId, run = run.RunId }));
        var next = await LotProgress.NextStepAsync(c, tx, lot, ct);

        List<BoundUnit> bound = head.CarrierId is null ? [] : (await c.QueryAsync<BoundUnit>(Q("""
            SELECT b.binding_id AS BindingId, b.position::int AS Position, b.unit_id AS UnitId, u.unit_code AS UnitCode, u.unit_rank::int AS UnitRank, b.from_at AS FromAt
            FROM wip.carrier_bindings b JOIN wip.units u USING (unit_id) WHERE b.carrier_id = @carrier AND b.to_at IS NULL ORDER BY b.position
            """, new { carrier = head.CarrierId }))).ToList();
        // A coil's pole is the pole of the notcher that made it (its lot's P07 run), the rule INV-G4 uses (J32): there is no notched_coils table in M1.
        var inputs = (await c.QueryAsync<DeclaredInput>(Q("""
            SELECT u.unit_id AS UnitId, u.unit_code AS UnitCode, u.unit_rank::int AS UnitRank, m.material_code AS MaterialCode,
                   CASE WHEN u.unit_rank = 5 THEN (SELECT e.pole FROM wip.lots cl JOIN wip.step_results cr ON cr.lot_id = cl.lot_id AND cr.op_id = 7
                                                   JOIN mdm.equipment e ON e.equipment_id = cr.equipment_id WHERE cl.unit_id = u.unit_id ORDER BY cr.run_id LIMIT 1) END AS CoilPole
            FROM wip.run_inputs i JOIN wip.units u ON u.unit_id = i.input_unit_id
            LEFT JOIN wip.material_lots ml ON ml.unit_id = u.unit_id LEFT JOIN mdm.materials m ON m.material_id = ml.material_id
            WHERE i.run_id = @run ORDER BY u.unit_id
            """, new { run = run.RunId }))).ToList();
        var limits = await CellJudge.LimitsAsync(c, tx, run.OpId, run.TrackInAt, ct);
        var characteristics = await CellJudge.CharacteristicsAsync(c, tx, run.OpId, ct);
        var summaryLimits = r.Summary is { Count: > 0 } || characteristics.Any(x => x.Required is not null)
            ? await SummaryJudge.LimitsAsync(c, tx, run.OpId, run.TrackInAt, ct) : [];
        // P06 (0024 group_first): the summaries another run of the same dry batch (run_group_id on the same equipment and operation) already stored
        IReadOnlySet<string> groupStored = characteristics.Any(x => x.Required == "group_first") ? (await c.QueryAsync<string>(Q("""
            SELECT DISTINCT m.characteristic FROM wip.step_results me
            JOIN wip.step_results o ON o.run_group_id = me.run_group_id AND o.equipment_id = me.equipment_id AND o.op_id = me.op_id AND o.run_id <> me.run_id
            JOIN qual.run_measurements m ON m.run_id = o.run_id
            WHERE me.run_id = @run
            """, new { run = run.RunId }))).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
        var summaryMissing = SummaryJudge.Missing(r.Summary, summaryLimits, characteristics, head.Pole, groupStored);
        var olderDescendants = (r.Summary is { Count: > 0 } || summaryMissing.Count > 0) && head.UnitId is { } lotUnit ? await c.ExecuteScalarAsync<long>(Q("""
            WITH RECURSIVE down(id) AS (
                SELECT child_id FROM wip.material_edges WHERE parent_id = @unit
                UNION SELECT e.child_id FROM wip.material_edges e JOIN down ON e.parent_id = down.id)
            SELECT count(*) FROM wip.lots l JOIN down ON l.unit_id = down.id WHERE l.closed_at IS NULL
            """, new { unit = lotUnit })) : 0;
        var bom = (await c.QueryAsync<(string Material, decimal QtyPer)>(Q("""
            SELECT m.material_code, b.qty_per FROM mdm.boms b JOIN mdm.materials m USING (material_id)
            WHERE b.product_id = @product AND b.op_id = @op AND b.valid @> @at::bigint
            """, new { product = head.ProductId, op = (short)run.OpId, at = run.TrackInAt }))).ToDictionary(x => x.Material, x => x.QtyPer);
        var placement = head.CarrierId is null ? null : await c.QuerySingleOrDefaultAsync<OpenPlacement>(Q("""
            SELECT p.placement_id AS PlacementId, l.location_code AS LocationCode, p.from_at AS FromAt
            FROM mcs.carrier_placements p JOIN mcs.locations l USING (location_id) WHERE p.carrier_id = @carrier AND p.to_at IS NULL
            """, new { carrier = head.CarrierId }));

        var (units, lots) = NewCodes(r, run, head.Pole, bound);
        var taken = units.Count + lots.Count == 0 ? [] : (await c.QueryAsync<string>(Q("""
            SELECT unit_code FROM wip.units WHERE unit_code = ANY (@units) UNION ALL SELECT lot_code FROM wip.lots WHERE lot_code = ANY (@lots) ORDER BY 1
            """, new { units = units.ToArray(), lots = lots.ToArray() }))).ToList();
        var tank = run.OpId == Op.Mixing && r.ToEquipmentCode is { } to && await c.ExecuteScalarAsync<bool>(Q("""
            SELECT EXISTS (SELECT 1 FROM mdm.equipment e JOIN mdm.equipment_capabilities k USING (equipment_id)
                           WHERE e.equipment_code = @to AND k.op_id = 2 AND k.valid @> @at::bigint)
            """, new { to, at = r.FactoryTs }));

        // P22: MES judges the drop OCV1 − OCV2 with the tray rule (OcvJudge → OcvDropRule) on the P20 reading of each bound cell, as stored, and the spec row of the
        // MES-judged characteristic (ocv_drop_v) valid at the run's Track-in; the tester judged only the OCV2 range (CellJudge.Check). A bound position with no
        // OCV2 value (possible only when the range has no spec row) is MES NG, not skipped (fails closed, carry note N13).
        var mesDrop = characteristics.FirstOrDefault(x => x.JudgedBy == "mes" && x.Rule == "ocv_drop");
        IReadOnlyDictionary<int, OcvVerdict> ocv = new Dictionary<int, OcvVerdict>();
        double? dtDays = null;
        if (mesDrop is not null && bound.Count > 0)
        {
            var ocv1 = (await c.QueryAsync<(long UnitId, double Value)>(Q("""
                SELECT DISTINCT ON (unit_id) unit_id, value_num FROM wip.cell_results
                WHERE op_id = 20 AND unit_id = ANY (@units) AND value_num IS NOT NULL ORDER BY unit_id, measured_at DESC, run_id DESC
                """, new { units = bound.Select(b => b.UnitId).ToArray() }))).ToDictionary(x => x.UnitId, x => x.Value);
            var p20At = await c.ExecuteScalarAsync<long?>(Q("""
                SELECT max(r.measured_at) FROM wip.step_results s JOIN wip.cell_results r ON r.run_id = s.run_id AND r.op_id = 20 WHERE s.lot_id = @lot AND s.op_id = 20
                """, new { lot = lot.LotId }));
            var usl = await c.ExecuteScalarAsync<double?>(Q(
                "SELECT usl FROM mdm.spec_limits WHERE op_id = @op AND characteristic = @ch AND valid @> @at::bigint",
                new { op = (short)run.OpId, ch = mesDrop.Characteristic, at = run.TrackInAt }));
            dtDays = p20At is { } at20 ? (r.FactoryTs - at20) / 86_400.0 : null;
            var unitAt = bound.ToDictionary(b => b.Position, b => b.UnitId);
            var valued = (r.Cells ?? []).Where(x => x.ValueNum is not null && unitAt.ContainsKey(x.Pos)).ToList();
            ocv = OcvJudge.Judge(
                [.. valued.Where(x => ocv1.ContainsKey(unitAt[x.Pos])).Select(x => new OcvPair(x.Pos, ocv1[unitAt[x.Pos]], x.ValueNum!.Value))],
                [.. valued.Where(x => !ocv1.ContainsKey(unitAt[x.Pos])).Select(x => x.Pos)], usl, dtDays ?? 0,
                [.. unitAt.Keys.Except(valued.Select(x => x.Pos))]);
        }
        // P23 grades its OK cells (report item 3, GradeRule) with the bins valid at the run's Track-in and what earlier operations stored on each unit
        var bins = run.OpId == Op.FinalInspection && bound.Count > 0 ? await GradeRule.BinsAsync(c, tx, run.TrackInAt, ct) : [];
        var grading = bins.Count == 0 ? new Dictionary<long, GradeInputs>() : (await c.QueryAsync<(long UnitId, double? Discharge, double? Acir, double? K)>(Q("""
            SELECT u.unit_id,
                   (SELECT r.value_num FROM wip.cell_results r WHERE r.unit_id = u.unit_id AND r.op_id = 18 AND r.value_num IS NOT NULL
                    ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1),
                   (p22.values_extra ->> 'acir_mohm')::float8, (p22.values_extra ->> 'k_value')::float8
            FROM unnest(@units::bigint[]) AS u(unit_id)
            LEFT JOIN LATERAL (SELECT r.values_extra FROM wip.cell_results r WHERE r.unit_id = u.unit_id AND r.op_id = 22
                               ORDER BY r.measured_at DESC, r.run_id DESC LIMIT 1) p22 ON true
            """, new { units = bound.Select(b => b.UnitId).ToArray() }))).ToDictionary(x => x.UnitId, x => new GradeInputs(x.Discharge, x.Acir, x.K));
        return new TrackOutFacts(head.Type, head.Pole, head.UnitId, head.CarrierId, head.ProductId, next, head.ToolCode, head.ToolId,
            bound, inputs, limits, bom, placement, taken, tank)
        {
            Characteristics = characteristics,
            SummaryLimits = summaryLimits,
            SummaryMissing = summaryMissing,
            OlderDescendantLots = olderDescendants,
            Ocv = ocv,
            OcvNgReason = mesDrop?.NgReason,
            OcvDtDays = dtDays,
            GradeBins = bins,
            Grading = bound.Where(b => grading.ContainsKey(b.UnitId)).ToDictionary(b => b.Position, b => grading[b.UnitId]),
        };
    }

    /// <summary>
    /// The units this Track-out creates: four slit rolls (P05, codes by lane, and their lots), 24 stacks (P08, by tray position) or one cell per bound stack (P11, by position).
    /// TryValidate requires FirstUnitNo at all three; a quantity-only stacking Track-out is not accepted.
    /// </summary>
    static (List<string> Units, List<string> Lots) NewCodes(TrackOutRequest r, RunRef run, string? pole, IReadOnlyList<BoundUnit> bound)
    {
        if (r.FirstUnitNo is not { } first) return ([], []);
        switch (run.OpId)
        {
            case 5 when pole is not null && r.QtyGood > 0:
                var slits = Enumerable.Range(0, TrackOutUnits.SlitLanes).Select(lane => TrackOutUnits.SlitRoll(pole, first + lane)).ToList();
                return (slits, slits.Select(TrackOutUnits.LotOf).ToList());
            case 8:
                return (Enumerable.Range(1, run.QtyIn).Select(pos => TrackOutUnits.Stack(first + pos - 1)).ToList(), []);
            case 11:
                return (bound.Select(b => TrackOutUnits.Cell(first + b.Position - 1)).ToList(), []);
            default:
                return ([], []);
        }
    }

    /// <summary>
    /// The tray positions whose units this Track-out accounts for: 1..qty_in at P08 when it makes stacks, the bound positions at P09..P24. Null: no tray units.
    /// P24 carries no readings (TryValidate keeps cells off it), so there CellJudge only lets qty_bad = 0 through: an NG count must name its positions.
    /// </summary>
    static IReadOnlyCollection<int>? JudgedPositions(TrackOutRequest r, RunRef run, TrackOutFacts f)
    {
        if (f.CarrierId is null) return null;
        if (run.OpId == Op.Stacking) return Enumerable.Range(1, run.QtyIn).ToHashSet();
        return run.OpId is > Op.Stacking and <= Op.TrayLast ? f.Bound.Select(b => b.Position).ToHashSet() : null;
    }

    // ───────────── checks ─────────────

    /// <summary>
    /// What must hold for the effect to be written, beyond the M0 checks (TrackOutService.Evaluate). Every failure is reported; a refusal is stored and changes nothing.
    /// Readings and judgment (QTY_MISMATCH, JUDGE_MISMATCH: CellJudge). Declared inputs that cannot become the lineage the operation needs (BOM_MISMATCH: an undeclared
    /// or unreported input at P01/P03, a rank the edge grammar refuses, no batch at P03, not exactly one slit roll at P07, not one coil per pole, two at a coil switch, at P08).
    /// Facts MES cannot reconcile (CHECK_FAILED, as at Track-in): another die than the run's (P07), a tank that is not one, a slitter without a pole, unit codes already taken,
    /// a P11 tray holding anything but stacks, no route step for the slit rolls. Closing a binding or placement in the second it began (TIME_ORDER): the DB refuses
    /// to_at = from_at (ck_carrier_bindings_range, ck_carrier_placements_range, J34), so it is a decision here instead of a 500.
    /// </summary>
    public static List<Reason> Check(TrackOutRequest r, RunRef run, TrackOutFacts f)
    {
        var target = $"lot:{r.LotCode}";
        var reasons = new List<Reason>();
        var op = run.OpId;

        if (JudgedPositions(r, run, f) is { } positions)
        {
            reasons.AddRange(CellJudge.Check(target, positions, r.Cells, f.Limits, r.QtyGood, r.QtyBad));
            // an extra has a place in values_extra only under the name of the characteristic its slot carries: one on an unnamed slot is refused, not dropped
            var named = f.SlotNames;
            foreach (var x in r.Cells ?? [])
                if (Enumerable.Range(1, PlcMap.MaxCellExtras).FirstOrDefault(slot => x.Slot(slot) is not null && !named.ContainsKey(slot)) is var k and > 0)
                    reasons.Add(new(ReasonCodes.CheckFailed, target, $"pos={x.Pos};slot={k};characteristic=none", $"slots={(named.Count == 0 ? "none" : string.Join(',', named.Keys.Order()))}"));
        }

        // a summary value has a place in qual.run_measurements only under a characteristic the operation reports in a Summary slot (an unnamed PLC slot decodes
        // as "summary.k"): refused, not dropped
        if (r.Summary is { Count: > 0 } summary)
        {
            var summaryNames = f.SummaryNames;
            foreach (var x in summary.Where(x => !summaryNames.Contains(x.Characteristic)))
                reasons.Add(new(ReasonCodes.CheckFailed, target, $"summary={x.Characteristic};characteristic=none", $"summary={(summaryNames.Count == 0 ? "none" : string.Join(',', summaryNames))}"));
            // carry note C1: a summary NG would hold lots made from this lot; only lots this Track-out itself creates may be among them (routing order)
            if (f.OlderDescendantLots > 0 && f.SummaryMissing.Count == 0 && SummaryJudge.Judge(summary, f.SummaryLimits).Any(x => x.Result == CellJudge.Ng))
                reasons.Add(new(ReasonCodes.CheckFailed, target, $"summary_ng_descendant_lots={f.OlderDescendantLots}", "summary_ng_descendant_lots=0"));
        }
        // a missing required summary holds like an NG (0024), so the same routing-order check applies
        if (f.OlderDescendantLots > 0 && f.SummaryMissing.Count > 0)
            reasons.Add(new(ReasonCodes.CheckFailed, target, $"summary_ng_descendant_lots={f.OlderDescendantLots}", "summary_ng_descendant_lots=0"));

        if (InputRanks.TryGetValue(op, out var ranks))
        {
            foreach (var x in f.Inputs.Where(x => !ranks.Contains(x.UnitRank)))
                reasons.Add(new(ReasonCodes.BomMismatch, target, $"input={x.UnitCode};unit_rank={x.UnitRank}", $"unit_rank={string.Join('|', ranks)}"));
            switch (op)
            {
                case 1 or 3:
                    var declared = f.Inputs.Select(x => x.UnitCode).Order().ToList();
                    var used = (r.Inputs ?? []).Select(x => x.UnitCode).Order().ToList();
                    if (!declared.SequenceEqual(used))
                        reasons.Add(new(ReasonCodes.BomMismatch, target, $"used={string.Join(',', used)}", $"used=declared;declared={string.Join(',', declared)}"));
                    if (op == Op.Coating && !f.Inputs.Any(x => x.UnitRank == 2))
                        reasons.Add(new(ReasonCodes.BomMismatch, target, "slurry_batches=0", "slurry_batches>=1"));
                    break;
                case 7 when f.Inputs.Count(x => x.UnitRank == 4) is var slits && slits != 1:
                    reasons.Add(new(ReasonCodes.BomMismatch, target, $"slit_rolls={slits}", "slit_rolls=1"));
                    break;
                case 8:
                    // A switch past the last stack would give the second coil nothing (TryValidate bounds Pos by the tray, the lot may hold fewer stacks).
                    foreach (var s in (r.CoilSwitches ?? []).Where(s => s.Pos > run.QtyIn))
                        reasons.Add(new(ReasonCodes.QtyMismatch, target, $"coil_switch_pos={s.Pos};pole={s.Pole}", $"coil_switch_pos<={run.QtyIn}"));
                    foreach (var x in f.Inputs.Where(x => x.UnitRank == 5 && x.CoilPole is null))
                        reasons.Add(new(ReasonCodes.BomMismatch, target, $"input={x.UnitCode};pole=none", "pole=C|A"));
                    foreach (var pole in Poles)
                    {
                        var coils = f.Inputs.Count(x => x.UnitRank == 5 && x.CoilPole == pole);
                        var need = r.CoilSwitches?.Any(s => s.Pole == pole) == true ? 2 : 1;
                        if (coils != need) reasons.Add(new(ReasonCodes.BomMismatch, target, $"pole={pole};coils={coils}", $"pole={pole};coils={need}"));
                    }
                    break;
            }
        }

        if (op is Op.Mixing or Op.Coating or Op.Slitting or Op.Notching && f.LotUnitId is null)
            reasons.Add(new(ReasonCodes.CheckFailed, target, "lot_unit=none", "lot_unit=owned"));
        if (op == Op.Notching && r.ToolCode != f.RunToolCode)
            reasons.Add(new(ReasonCodes.CheckFailed, $"tool:{r.ToolCode}", $"tool_code={r.ToolCode}", $"tool_code={f.RunToolCode ?? "none"}"));
        if (op == Op.Mixing && !f.TankQualified)
            reasons.Add(new(ReasonCodes.CheckFailed, $"equipment:{r.ToEquipmentCode}", $"to_equipment={r.ToEquipmentCode}", "to_equipment=qualified_op_2"));
        if (op == Op.Slitting && f.EquipmentPole is null)
            reasons.Add(new(ReasonCodes.CheckFailed, $"equipment:{r.EquipmentCode}", "pole=none", "pole=C|A"));
        if (op == Op.Slitting && f.NextStep is null && r.QtyGood > 0)
            reasons.Add(new(ReasonCodes.CheckFailed, target, "next_step=none", "next_step=route_step"));
        if (op == Op.Packaging && f.Bound.FirstOrDefault(b => b.UnitRank != 6) is { } notStack)
            reasons.Add(new(ReasonCodes.CheckFailed, target, $"pos={notStack.Position};unit_rank={notStack.UnitRank}", "unit_rank=6"));
        if (f.TakenCodes.Count > 0)
            reasons.Add(new(ReasonCodes.CheckFailed, target, $"first_unit_no={r.FirstUnitNo};taken={f.TakenCodes[0]};count={f.TakenCodes.Count}", "codes=unused"));

        if (r.FactoryTs >= run.TrackInAt && ClosingStarts(r, run, f).DefaultIfEmpty(long.MinValue).Max() is var began && began >= r.FactoryTs)
            reasons.Add(new(ReasonCodes.TimeOrder, target, $"factory_ts={r.FactoryTs}", $"factory_ts>{began}"));
        return reasons;
    }

    /// <summary>When each binding and placement this Track-out would close began.</summary>
    static IEnumerable<long> ClosingStarts(TrackOutRequest r, RunRef run, TrackOutFacts f)
    {
        if (f.CarrierId is null) yield break;
        var ng = NgPositions(r, f);
        foreach (var b in f.Bound.Where(b => run.OpId == Op.Packaging || (run.OpId is > Op.Stacking and <= Op.TrayLast - 1 && ng.Contains(b.Position))))
            yield return b.FromAt;
        if (PlacementToClose(r, run, f, Good(r, f) == 0) is { } p) yield return p.FromAt;
    }

    /// <summary>The positions the equipment called NG.</summary>
    static HashSet<int> NgPositions(TrackOutRequest r) => (r.Cells ?? []).Where(c => c.Result == CellJudge.Ng).Select(c => c.Pos).ToHashSet();

    /// <summary>The positions that leave the tray: the equipment's NG and, at P22, MES's NG (OcvJudge), the union.</summary>
    static HashSet<int> NgPositions(TrackOutRequest r, TrackOutFacts f)
    {
        var ng = NgPositions(r);
        ng.UnionWith(f.Ocv.Where(x => x.Value.Result == CellJudge.Ng).Select(x => x.Key));
        return ng;
    }

    /// <summary>Positions only MES made NG (the equipment said OK): step_results keeps the equipment's quantities, the lot loses these too.</summary>
    static HashSet<int> MesOnlyNg(TrackOutRequest r, TrackOutFacts f)
    {
        var equipmentNg = NgPositions(r);
        return f.Ocv.Where(x => x.Value.Result == CellJudge.Ng && !equipmentNg.Contains(x.Key)).Select(x => x.Key).ToHashSet();
    }

    /// <summary>What stays good after the Track-out: the equipment's qty_good less the cells only MES made NG.</summary>
    static int Good(TrackOutRequest r, TrackOutFacts f) => r.QtyGood - MesOnlyNg(r, f).Count;

    /// <summary>
    /// A single machine whose tray moves on by conveyor frees its port at Track-out (J20); a tray a crane picks up keeps it until MoveDone (J34).
    /// A tray lot that closes empty leaves the line whatever its place: an empty tray carries no placement (P08 opens one when it fills it again, J35) [가정].
    /// </summary>
    static OpenPlacement? PlacementToClose(TrackOutRequest r, RunRef run, TrackOutFacts f, bool lotCloses)
    {
        if (f.Placement is not { } p) return null;
        if (lotCloses) return p;
        return f.EquipmentType == "single" && ConveyorNext.Contains(run.OpId) && p.LocationCode == TrackIn.TrackInInputCollector.PortCode(r.EquipmentCode) ? p : null;
    }

    // ───────────── effects ─────────────

    /// <summary>The effect of an accepted Track-out, reading its facts first (TrackOutService passes the facts it judged with).</summary>
    public static async Task ApplyAsync(NpgsqlConnection c, NpgsqlTransaction tx, LotRef lot, RunRef run, TrackOutRequest r, long txnNo, CancellationToken ct) =>
        await ApplyAsync(c, tx, lot, run, r, txnNo, await LoadAsync(c, tx, lot, run, r, ct), ct);

    /// <summary>
    /// A run still in A lost its Start event (recovery-matrix A×F, the crash case): start and Track-out are applied in order, here in one transaction,
    /// because the state trigger allows A→R and R→D but not A→D. started_at and start_txn_no stay empty: the time is unknown, not invented.
    /// </summary>
    public static async Task ApplyAsync(NpgsqlConnection c, NpgsqlTransaction tx, LotRef lot, RunRef run, TrackOutRequest r, long txnNo, TrackOutFacts f, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
#if PL_NO_STORED_RESPONSE
        if (run.State != RunState.Done) // negative control: a repeat finds its run already finished, so only the effects below run a second time
        {
#endif
        if (run.State == RunState.Granted)
            await c.ExecuteAsync(Q("UPDATE wip.step_results SET run_state = 'R' WHERE run_id = @id", new { id = run.RunId }));
        await c.ExecuteAsync(Q("""
            UPDATE wip.step_results SET run_state = 'D', track_out_at = @ts, qty_good = @good, qty_ng = @bad, qty_abort = @abort, out_txn_no = @txnNo WHERE run_id = @id
            """, new { ts = r.FactoryTs, good = r.QtyGood, bad = r.QtyBad, abort = r.QtyAbort, txnNo, id = run.RunId }));
#if PL_NO_STORED_RESPONSE
        }
#endif
        var w = new Writer(c, tx, run, r, txnNo, f, ct);
        switch (run.OpId)
        {
            case 1: await w.MixAsync(); break;
            case 3: await w.CoatAsync(); break;
            case 5: await w.SlitAsync(lot); break;
            case 7: await w.NotchAsync(); break;
            case 8 when f.CarrierId is not null: await w.StackAsync(); break;
            case 11 when f.CarrierId is not null: await w.PackAsync(); break;
            case >= 9 and <= 23 when f.CarrierId is not null: await w.TrayCellsAsync(); break;
        }
        await w.SummaryAsync(lot);
        var closed = await LotProgress.AdvanceAsync(c, tx, lot, run, r, f.NextStep, Good(r, f), ct);
        if (PlacementToClose(r, run, f, closed) is { } placement)
            await c.ExecuteAsync(Q("UPDATE mcs.carrier_placements SET to_at = @ts WHERE placement_id = @id", new { ts = r.FactoryTs, id = placement.PlacementId }));
        await EquipmentStatus.AfterTrackOutAsync(c, tx, r.EquipmentCode, r.FactoryTs, txnNo, ct);
    }

    /// <summary>The writes of one Track-out, sharing the transaction and the facts. Lists go in as arrays (unnest) so one statement writes a tray.</summary>
    sealed class Writer(NpgsqlConnection c, NpgsqlTransaction tx, RunRef run, TrackOutRequest r, long txnNo, TrackOutFacts f, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object args) => new(sql, args, tx, cancellationToken: ct);
        long Ts => r.FactoryTs;

        /// <summary>P01: material lots → batch in the quantities the mixer reports, and the batch's move into the tank (P02 has no Track-in; the transfer starts the P03 clock).</summary>
        public async Task MixAsync()
        {
            await EdgesFromReportedInputsAsync(2);
            if (r.QtyGood > 0)
                await c.ExecuteAsync(Q("""
                    INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no)
                    SELECT @batch, s.equipment_id, t.equipment_id, @ts, @qty, @txnNo FROM wip.step_results s, mdm.equipment t WHERE s.run_id = @run AND t.equipment_code = @to
                    """, new { batch = f.LotUnitId, ts = Ts, qty = (decimal)r.QtyGood, txnNo, run = run.RunId, to = r.ToEquipmentCode }));
        }

        /// <summary>P03: batch and current collector → mother roll in the reported quantities; the batch lot is used up.</summary>
        public async Task CoatAsync()
        {
            await EdgesFromReportedInputsAsync(3);
            await LotProgress.FinishInputLotsAsync(c, tx, f.Inputs.Where(x => x.UnitRank == 2).Select(x => x.UnitId).ToList(), Ts, ct);
        }

        /// <summary>P05: four slit rolls by lane from FirstUnitNo, each with the mother roll's good metres and its own roll lot waiting at the next step.</summary>
        public async Task SlitAsync(LotRef lot)
        {
            if (r.QtyGood == 0) return;
            var codes = Enumerable.Range(0, TrackOutUnits.SlitLanes).Select(lane => TrackOutUnits.SlitRoll(f.EquipmentPole!, r.FirstUnitNo!.Value + lane)).ToArray();
            var id = await NewUnitsAsync(codes, 4);
            var slits = codes.Select(code => id[code]).ToArray();
            await EdgesAsync(slits.Select(s => (f.LotUnitId!.Value, 3, s, 4, (decimal)r.QtyGood)));
            await c.ExecuteAsync(Q("""
                INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
                SELECT x.lot, 'roll', @product, @route, @step, @qty, @qty, @ts, x.unit FROM unnest(@lots::text[], @slits::bigint[]) AS x(lot, unit)
                """, new { lots = codes.Select(TrackOutUnits.LotOf).ToArray(), slits, product = f.ProductId, route = lot.RouteId, step = f.NextStep, qty = r.QtyGood, ts = Ts }));
        }

        /// <summary>P07: slit roll → coil (the coil's sheets), the slit roll lot is used up, and the die's strokes grow by the sheets under its row lock (lock order 3).</summary>
        public async Task NotchAsync()
        {
            var slit = f.Inputs.Single(x => x.UnitRank == 4);
            await EdgesAsync([(slit.UnitId, 4, f.LotUnitId!.Value, 5, (decimal)run.QtyIn)]);
            await LotProgress.FinishInputLotsAsync(c, tx, [slit.UnitId], Ts, ct);
            await c.ExecuteAsync(Q("SELECT 1 FROM eqp.tools WHERE tool_id = @tool FOR NO KEY UPDATE", new { tool = f.RunToolId }));
            await c.ExecuteAsync(Q("UPDATE eqp.tools SET strokes_used = strokes_used + @n WHERE tool_id = @tool", new { n = (long)run.QtyIn, tool = f.RunToolId }));
        }

        /// <summary>
        /// P08: 24 stacks by tray position. Each takes 40 sheets of each pole [계산: 30,000/750] from the pole's first declared coil, at a coil switch the first coil's
        /// SheetsFromFirst and the rest from the second, after it the second (first = the earlier-made coil, lower unit id: a stacker uses coils in the order they were made
        /// [가정, process-units 3장 "코일을 순서대로 소비"]). SheetsFromFirst 0 is a switch on the stack boundary: that stack is wholly the second coil's, and no
        /// zero-sheet edge is written (ck_material_edges_qty). BOM materials per stack. OK stacks are bound, NG ones scrapped; every reading is stored.
        /// </summary>
        public async Task StackAsync()
        {
            var positions = Enumerable.Range(1, run.QtyIn).ToList();
            var codeAt = positions.ToDictionary(pos => pos, pos => TrackOutUnits.Stack(r.FirstUnitNo!.Value + pos - 1));
            var id = await NewUnitsAsync([.. codeAt.Values], 6);
            var unitAt = codeAt.ToDictionary(x => x.Key, x => id[x.Value]);

            var edges = new List<(long, int, long, int, decimal)>();
            foreach (var pole in Poles)
            {
                var coils = f.Inputs.Where(x => x.UnitRank == 5 && x.CoilPole == pole).OrderBy(x => x.UnitId).Select(x => x.UnitId).ToList();
                var sw = r.CoilSwitches?.SingleOrDefault(s => s.Pole == pole);
                foreach (var pos in positions)
                {
                    if (sw is null || pos < sw.Pos) edges.Add((coils[0], 5, unitAt[pos], 6, TrackOutUnits.SheetsPerStack));
                    else if (pos > sw.Pos) edges.Add((coils[1], 5, unitAt[pos], 6, TrackOutUnits.SheetsPerStack));
                    else
                    {
                        if (sw.SheetsFromFirst > 0) edges.Add((coils[0], 5, unitAt[pos], 6, sw.SheetsFromFirst));
                        edges.Add((coils[1], 5, unitAt[pos], 6, TrackOutUnits.SheetsPerStack - sw.SheetsFromFirst));
                    }
                }
            }
            edges.AddRange(BomEdges(positions.Select(p => (unitAt[p], 6))));
            await EdgesAsync(edges);

            var ng = NgPositions(r);
            await BindAsync(positions.Where(p => !ng.Contains(p)).Select(p => (p, unitAt[p])));
            await ScrapAsync(positions.Where(ng.Contains).Select(p => (p, unitAt[p])));
            await ResultsAsync(unitAt);
        }

        /// <summary>
        /// P11: one cell per bound stack, numbered by position from FirstUnitNo, tied to its stack (wip.cells), stack → cell and BOM (pouch film) → cell.
        /// The stack bindings end now and the cells take the same positions from the same second; an NG cell is scrapped instead of bound.
        /// </summary>
        public async Task PackAsync()
        {
            var codeAt = f.Bound.ToDictionary(b => b.Position, b => TrackOutUnits.Cell(r.FirstUnitNo!.Value + b.Position - 1));
            var id = await NewUnitsAsync([.. codeAt.Values], 7);
            var cellAt = codeAt.ToDictionary(x => x.Key, x => id[x.Value]);
            await c.ExecuteAsync(Q("INSERT INTO wip.cells (cell_id, stack_id) SELECT * FROM unnest(@cells::bigint[], @stacks::bigint[])",
                new { cells = f.Bound.Select(b => cellAt[b.Position]).ToArray(), stacks = f.Bound.Select(b => b.UnitId).ToArray() }));
            await EdgesAsync(f.Bound.Select(b => (b.UnitId, 6, cellAt[b.Position], 7, 1m)).Concat(BomEdges(cellAt.Values.Select(cell => (cell, 7)))));
            await UnbindAsync(f.Bound.Select(b => b.BindingId));
            var ng = NgPositions(r);
            await BindAsync(f.Bound.Where(b => !ng.Contains(b.Position)).Select(b => (b.Position, cellAt[b.Position])));
            await ScrapAsync(f.Bound.Where(b => ng.Contains(b.Position)).Select(b => (b.Position, cellAt[b.Position])));
            await ResultsAsync(cellAt);
        }

        /// <summary>
        /// P09, P10, P12..P23: every reading stored; NG units leave the tray (binding ends) and are scrapped with the operation's cause. At P22 NG is the equipment's
        /// NG and MES's (OcvJudge) together. BOM materials (P10 tab, P12 electrolyte) → every unit the tray held.
        /// </summary>
        public async Task TrayCellsAsync()
        {
            var unitAt = f.Bound.ToDictionary(b => b.Position, b => b.UnitId);
            await EdgesAsync(BomEdges(f.Bound.Select(b => (b.UnitId, b.UnitRank))));
            await ResultsAsync(unitAt);
            var ng = NgPositions(r, f);
            var leaving = f.Bound.Where(b => ng.Contains(b.Position)).ToList();
            await UnbindAsync(leaving.Select(b => b.BindingId));
            await ScrapAsync(leaving.Select(b => (b.Position, b.UnitId)));
        }

        /// <summary>
        /// The run's Summary values: every value stored in qual.run_measurements under its characteristic, measured at the Track-out time, with MES's
        /// result and the spec row that judged it (SummaryJudge; recorded values OK with no row). An NG scraps nothing: it places a quality Hold, with the
        /// characteristic's ng_reason (a Hold reason, ck_op_characteristics_summary_reason), on the run's lot and on every open lot whose unit was made from the
        /// lot's unit (wip.material_edges, any depth: P05's slit rolls written above in this same transaction), so the next Track-in of any of them is refused HOLD
        /// (INV-H1). One Hold per lot and reason, placed by MES under this Track-out's ledger row. Tray lots own no unit, so only the lot itself is held. A run of a
        /// group (P06's dry batch, run_group_id) holds every lot of the group too (the moisture is the batch's). A required summary the Track-out does
        /// not carry (f.SummaryMissing, 0024) places the same Holds with SUMMARY_MISSING, so no MES judgment passes for want of a value (fails closed).
        /// </summary>
        public async Task SummaryAsync(LotRef lot)
        {
            var summary = r.Summary ?? [];
            if (summary.Count == 0 && f.SummaryMissing.Count == 0) return;
            var judged = SummaryJudge.Judge(summary, f.SummaryLimits);
            if (judged.Count > 0)
                await c.ExecuteAsync(Q("""
                INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result, spec_limit_id)
                SELECT @ts, @run, @op, ch, v, res, spec FROM unnest(@chs::text[], @values::float8[], @results::text[], @specs::int[]) AS x(ch, v, res, spec)
                """, new
            {
                ts = Ts, run = run.RunId, op = (short)run.OpId, chs = judged.Select(x => x.Reading.Characteristic).ToArray(), values = judged.Select(x => x.Reading.Value).ToArray(),
                results = judged.Select(x => x.Result).ToArray(), specs = judged.Select(x => x.Limit?.SpecLimitId).ToArray(),
            }));
            var reasons = judged.Where(x => x.Result == CellJudge.Ng)
                .Select(x => f.Characteristics.Single(oc => oc.Area == OpCharacteristic.Summary && oc.Characteristic == x.Reading.Characteristic).NgReason
                    ?? throw new InvalidOperationException($"P{run.OpId:D2} {x.Reading.Characteristic}: 요약 판정 행에 Hold 사유가 없습니다(ck_op_characteristics_summary_reason)."))
                .Concat(f.SummaryMissing.Count > 0 ? [SummaryJudge.MissingReason] : [])
                .Distinct().Order(StringComparer.Ordinal).ToArray();
            if (reasons.Length == 0) return;
            // A grouped run's summary at an operation whose summary is the group's value (GroupValueOps, P06: one Karl Fischer moisture per dry batch, sent with
            // the batch's first Track-out) holds every lot of the batch (same run_group_id on the same equipment and operation), whether its run is still in the dryer or already out.
            // Routing order (carry note C1): a lot made from this run's unit can only be one this Track-out itself created (P05's slit lots), because every
            // later child is made by a later operation, which a held lot never reaches. The Holds below lock those lot rows (FK KEY SHARE); were a descendant
            // lot older than this transaction, that would be a lock outside the documented order. Refused rather than taken silently.
            var older = await c.ExecuteScalarAsync<long>(Q("""
                WITH RECURSIVE down(id) AS (
                    SELECT child_id FROM wip.material_edges WHERE parent_id = @unit::bigint
                    UNION SELECT e.child_id FROM wip.material_edges e JOIN down ON e.parent_id = down.id)
                SELECT count(*) FROM wip.lots l JOIN down ON l.unit_id = down.id JOIN wip.units u ON u.unit_id = l.unit_id
                WHERE l.closed_at IS NULL AND u.born_txn_no IS DISTINCT FROM @txnNo
                """, new { unit = f.LotUnitId, txnNo }));
            if (older > 0)
                throw new InvalidOperationException($"P{run.OpId:D2} 요약 NG: 이 lot 에서 나온 열린 lot {older}개가 이 Track-out 전에 만들어졌습니다. 공정 순서상 있을 수 없는 상태라 Hold 를 걸지 않고 거부합니다.");
            await c.ExecuteAsync(Q("""
                WITH RECURSIVE down(id) AS (
                    SELECT child_id FROM wip.material_edges WHERE parent_id = @unit::bigint
                    UNION SELECT e.child_id FROM wip.material_edges e JOIN down ON e.parent_id = down.id),
                batch AS (
                    SELECT o.lot_id FROM wip.step_results me
                    JOIN wip.step_results o ON o.run_group_id = me.run_group_id AND o.equipment_id = me.equipment_id AND o.op_id = me.op_id
                    WHERE me.run_id = @run AND me.run_group_id IS NOT NULL AND @groupValue),
                targets AS (SELECT @lot::bigint AS lot_id UNION SELECT l.lot_id FROM wip.lots l JOIN down ON l.unit_id = down.id WHERE l.closed_at IS NULL
                            UNION SELECT lot_id FROM batch)
                INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
                SELECT 'quality', 'lot', t.lot_id, x.reason, 'MES', @ts, @txnNo FROM targets t CROSS JOIN unnest(@reasons::text[]) AS x(reason) ORDER BY t.lot_id, x.reason
                """, new { unit = f.LotUnitId, lot = lot.LotId, run = run.RunId, groupValue = GroupValueOps.Contains(run.OpId), reasons, ts = Ts, txnNo }));
            // A P01 batch is not tracked in as a lot again: P03 declares its unit as an input and checks unit-scope Holds only (TrackInInputCollector,
            // qual.active_holds). So the batch's own unit is held too, or SLURRY_QC would block nothing. Released by hand like the lot Hold.
            if (run.OpId == Op.Mixing && f.LotUnitId is { } batchUnit)
                await c.ExecuteAsync(Q("""
                    INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
                    SELECT 'quality', 'unit', @unit, x.reason, 'MES', @ts, @txnNo FROM unnest(@reasons::text[]) AS x(reason) ORDER BY x.reason
                    """, new { unit = batchUnit, reasons, ts = Ts, txnNo }));
        }

        /// <summary>
        /// Operations whose summary is the value of the whole run group (P06: one Karl Fischer moisture per dry batch): its NG holds every lot of the group.
        /// Elsewhere a run_group_id (e.g. a future aging rack) does not make a summary the group's.
        /// </summary>
        static readonly HashSet<int> GroupValueOps = [Op.VacuumDrying];

        // ── shared writes ──

        /// <summary>P01, P03: one edge per declared input, in the quantity the Track-out reports for it (checked: reported = declared).</summary>
        Task EdgesFromReportedInputsAsync(int childRank)
        {
            var byCode = f.Inputs.ToDictionary(x => x.UnitCode);
            return EdgesAsync((r.Inputs ?? []).Select(i => (byCode[i.UnitCode].UnitId, byCode[i.UnitCode].UnitRank, f.LotUnitId!.Value, childRank, (decimal)i.Qty)));
        }

        /// <summary>The BOM materials of the operation to each child: the declared lots of a material share its qty_per equally [가정: M1 messages carry no lot change point].</summary>
        IEnumerable<(long, int, long, int, decimal)> BomEdges(IEnumerable<(long Id, int Rank)> children)
        {
            var units = children.ToList();
            foreach (var (material, qtyPer) in f.Bom)
            {
                var lots = f.Inputs.Where(x => x.UnitRank == 1 && x.MaterialCode == material).ToList();
                foreach (var lot in lots)
                    foreach (var child in units)
                        yield return (lot.UnitId, 1, child.Id, child.Rank, qtyPer / lots.Count);
            }
        }

        /// <summary>New units born with this Track-out, in code order (so their ids follow the codes); returns code → unit_id.</summary>
        async Task<Dictionary<string, long>> NewUnitsAsync(string[] codes, int rank) =>
            (await c.QueryAsync<(string Code, long Id)>(Q("""
                INSERT INTO wip.units (unit_code, unit_rank, born_at, born_txn_no) SELECT code, @rank, @ts, @txnNo FROM unnest(@codes::text[]) AS x(code) ORDER BY code
                RETURNING unit_code, unit_id
                """, new { codes, rank = (short)rank, ts = Ts, txnNo }))).ToDictionary(x => x.Code, x => x.Id);

        Task EdgesAsync(IEnumerable<(long Parent, int ParentRank, long Child, int ChildRank, decimal Qty)> edges)
        {
            var e = edges.ToList();
            return e.Count == 0 ? Task.CompletedTask : c.ExecuteAsync(Q("""
                INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, txn_no, qty, occurred_at)
                SELECT p, ch, pr, cr, @txnNo, q, @ts FROM unnest(@p::bigint[], @ch::bigint[], @pr::smallint[], @cr::smallint[], @q::numeric[]) AS x(p, ch, pr, cr, q)
                """, new
            {
                p = e.Select(x => x.Parent).ToArray(), ch = e.Select(x => x.Child).ToArray(), pr = e.Select(x => (short)x.ParentRank).ToArray(),
                cr = e.Select(x => (short)x.ChildRank).ToArray(), q = e.Select(x => x.Qty).ToArray(), txnNo, ts = Ts,
            }));
        }

        Task BindAsync(IEnumerable<(int Position, long Unit)> units)
        {
            var u = units.ToList();
            return u.Count == 0 ? Task.CompletedTask : c.ExecuteAsync(Q("""
                INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) SELECT @carrier, pos, unit, @ts FROM unnest(@pos::smallint[], @units::bigint[]) AS x(pos, unit)
                """, new { carrier = f.CarrierId, pos = u.Select(x => (short)x.Position).ToArray(), units = u.Select(x => x.Unit).ToArray(), ts = Ts }));
        }

        Task UnbindAsync(IEnumerable<long> bindings)
        {
            var ids = bindings.ToArray();
            return ids.Length == 0 ? Task.CompletedTask : c.ExecuteAsync(Q("UPDATE wip.carrier_bindings SET to_at = @ts WHERE binding_id = ANY (@ids)", new { ts = Ts, ids }));
        }

        /// <summary>
        /// NG units of the operation, each scrapped with the cause of the characteristic that made its cell NG (CellJudge.NgReason); a cell only MES made NG (P22)
        /// with the cause of MES's characteristic (OCV_NG); the generic process-NG code where the operation names none. positions: the tray position each unit sat
        /// at, for its reading.
        /// </summary>
        Task ScrapAsync(IEnumerable<(int Position, long Unit)> units)
        {
            var u = units.ToList();
            if (u.Count == 0) return Task.CompletedTask;
            var readings = (r.Cells ?? []).ToDictionary(x => x.Pos);
            var mesOnly = MesOnlyNg(r, f);
            string Cause(int pos) => (mesOnly.Contains(pos) ? f.OcvNgReason : null)
                ?? (readings.TryGetValue(pos, out var cell) ? CellJudge.NgReason(f.Characteristics, f.Limits, cell) : null)
                ?? f.Characteristics.Where(x => x.Area != OpCharacteristic.Summary).Select(x => x.NgReason).FirstOrDefault(x => x is not null) ?? LotProgress.ScrapReason; // a summary's cause is a Hold reason, never a scrap one (C2)
            return c.ExecuteAsync(Q("""
                INSERT INTO wip.unit_scraps (unit_id, scrapped_at, reason_code, txn_no) SELECT u, @ts, reason, @txnNo FROM unnest(@ids::bigint[], @reasons::text[]) AS x(u, reason)
                """, new { ids = u.Select(x => x.Unit).ToArray(), reasons = u.Select(x => Cause(x.Position)).ToArray(), ts = Ts, txnNo }));
        }

        /// <summary>
        /// The equipment wrote a charge curve file for every reading it sent: its Summary says curve_count (P15 slot 1) and the count is the number
        /// of readings in the Track-out. Anything else (no Summary: curves off; 0: a write failed; another count) links none, so a curve_uri always names a file
        /// the equipment said it wrote. The file's name comes from this Track-out's equipment, seq and the reading's position alone (CurveFiles).
        /// </summary>
        static bool CurvesWritten(TrackOutRequest r) =>
            r.Summary?.FirstOrDefault(x => x.Characteristic == CurveCount) is { } n && r.Cells is { Count: > 0 } sent && n.Value == sent.Count;

        const string CurveCount = "curve_count";

        /// <summary>
        /// The readings as sent, on the unit at each position, measured at the Track-out time. Slot 0 is value_num; extras go to values_extra under the name of the
        /// characteristic their slot carries (mdm.op_characteristics), only when there are any (Check refused an extra on an unnamed slot). At P23 an OK cell also
        /// gets its MES grade under "grade" and the bin row under "grade_bin_id" (GradeRule; no characteristic, no PLC word), or "grade_withheld" with the reason
        /// when its inputs are missing; an NG cell none. At P22 the result is OK only when the equipment and MES (OcvJudge) both say OK, and the reading also gets
        /// MES's ocv_drop_v (V), median_drop_v (V), k_value and k_limit_mv_per_day (mV/day), dt_days, mes_ng (true when MES alone made it NG) and, for a unit
        /// without a P20 reading, no_ocv1 true, for a position without an OCV2 value no_ocv2 true (a missing value is a JSON null). A bound position the tester
        /// sent no reading for gets a row too when MES made it NG for that: value null, result NG, no_ocv2 true (carry note N13). curve_uri: the reading's charge
        /// curve file when CurvesWritten, else null; a row MES added for a position without a reading has none, and neither has a reading whose
        /// equipment code or seq the curve naming rule refuses (CurveFiles.TryUri: curves never fail a Track-out, carry note C10).
        /// </summary>
        Task ResultsAsync(IReadOnlyDictionary<int, long> unitAt)
        {
            var cells = (r.Cells ?? []).Where(x => unitAt.ContainsKey(x.Pos)).ToList();
            // a bound position the tester sent no reading for, which MES made NG for that (no_ocv2): a row with no value, so the unit's trace shows why it left
            var sent = cells.Select(x => x.Pos).ToHashSet();
            cells.AddRange(f.Ocv.Where(x => x.Value.NoOcv2 && unitAt.ContainsKey(x.Key) && !sent.Contains(x.Key)).OrderBy(x => x.Key)
                .Select(x => new CellReading(x.Key, CellJudge.Ok, null, null, null)));
            var names = f.SlotNames;
            string Result(CellReading x) => f.Ocv.TryGetValue(x.Pos, out var v) && v.Result == CellJudge.Ng ? CellJudge.Ng : x.Result;
            string? Extras(CellReading x)
            {
                var o = new System.Text.Json.Nodes.JsonObject();
                for (var k = 1; k <= PlcMap.MaxCellExtras; k++)
                    if (x.Slot(k) is { } v) o[names[k]] = v;
                if (f.Ocv.TryGetValue(x.Pos, out var ocv))
                {
                    o["ocv_drop_v"] = ocv.DropV;
                    o["median_drop_v"] = ocv.MedianDropV;
                    o["k_value"] = ocv.KValue;
                    o["k_limit_mv_per_day"] = ocv.KLimitMvPerDay;
                    o["dt_days"] = f.OcvDtDays;
                    o["mes_ng"] = ocv.Result == CellJudge.Ng && x.Result == CellJudge.Ok;
                    if (ocv.NoOcv1) o["no_ocv1"] = true;
                    if (ocv.NoOcv2) o["no_ocv2"] = true;
                }
                if (f.GradeBins.Count > 0 && x.Result == CellJudge.Ok)
                {
                    // fails closed: a cell with an input missing gets no grade but the reason (GradeRule: no_discharge, no_acir, no_k)
                    var g = f.Grading.GetValueOrDefault(x.Pos);
                    var outcome = GradeRule.Evaluate(f.GradeBins, g?.DischargeAh, g?.AcirMohm, g?.KValue);
                    if (outcome.Withheld is { } why) o["grade_withheld"] = why;
                    else { o["grade"] = outcome.Grade; o["grade_bin_id"] = outcome.GradeBinId; }
                }
                return o.Count == 0 ? null : o.ToJsonString();
            }
            var curves = CurvesWritten(r);
            return cells.Count == 0 ? Task.CompletedTask : c.ExecuteAsync(Q("""
                INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num, values_extra, curve_uri)
                SELECT @ts, @run, u, @op, res, v, e::jsonb, cu FROM unnest(@units::bigint[], @results::text[], @values::float8[], @extras::text[], @curves::text[]) AS x(u, res, v, e, cu)
                """, new
            {
                ts = Ts, run = run.RunId, op = (short)run.OpId, units = cells.Select(x => unitAt[x.Pos]).ToArray(), results = cells.Select(Result).ToArray(),
                values = cells.Select(x => x.ValueNum).ToArray(), extras = cells.Select(Extras).ToArray(),
                curves = cells.Select(x => curves && sent.Contains(x.Pos) && CurveFiles.TryUri(r.EquipmentCode, r.Seq, x.Pos, out var uri) ? uri : null).ToArray(),
            }));
        }
    }
}
