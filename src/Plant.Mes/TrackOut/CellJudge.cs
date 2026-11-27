using System.Globalization;
using Dapper;
using Npgsql;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackOut;

/// <summary>
/// One mdm.op_characteristics row (0011): a characteristic an operation measures, where it sits (area cell with its slot 0~4, summary, derived with no slot),
/// who judges it (equipment, mes, record), by what rule (limit, ocv_drop; null when recorded) and the scrap cause of a cell it makes NG. Required (0024): whether a
/// MES-judged summary must be in the Track-out (every_run, cathode, group_first; null: may be absent), SummaryJudge.Missing.
/// </summary>
public sealed record OpCharacteristic(string Characteristic, string Area, int? Slot, string JudgedBy, string? Rule, string? NgReason, string? Required = null)
{
    public const string Cell = "cell";
    public const string Summary = "summary";
}

/// <summary>
/// MES's own OK/NG of each tray position (J19). The equipment judged the cells with the spec rows the Track-in answer carried, one per judged cell slot; MES judges
/// them again with the same rows at Track-out and refuses the record (JUDGE_MISMATCH, quarantined by the Gateway) when the two disagree. The rule's only source is
/// mdm.spec_limits (J4), found through mdm.op_characteristics on (op_id, characteristic).
/// </summary>
public static class CellJudge
{
    public const string Ok = CellResult.Ok;
    public const string Ng = CellResult.Ng;

    /// <summary>
    /// NG when the value is below lsl or above usl; a value on a limit is OK. INV-M7 re-judges stored readings with the same rule. P22's drop over the tray median
    /// (ocv_drop_v) is no equipment row: MES judges it after this check (OcvJudge).
    /// </summary>
    public static string Judge(SpecLimit limit, double value) =>
        (limit.Lsl is { } lsl && value < lsl) || (limit.Usl is { } usl && value > usl) ? Ng : Ok;

    /// <summary>
    /// What op measures (mdm.op_characteristics), slot order: cell slots 0~4 first, then summary, then derived. Read once per Track-out, inside its transaction
    /// (tx may be null outside one). Empty where the operation reports nothing.
    /// </summary>
    public static async Task<IReadOnlyList<OpCharacteristic>> CharacteristicsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, int op, CancellationToken ct) =>
        (await c.QueryAsync<OpCharacteristic>(new CommandDefinition("""
            SELECT characteristic AS Characteristic, area AS Area, slot::int AS Slot, judged_by AS JudgedBy, rule AS Rule, ng_reason AS NgReason, required AS Required
            FROM mdm.op_characteristics WHERE op_id = @op ORDER BY CASE area WHEN 'cell' THEN 0 WHEN 'summary' THEN 1 ELSE 2 END, slot, characteristic
            """, new { op = (short)op }, tx, cancellationToken: ct))).ToList();

    /// <summary>
    /// The spec rows an operation judges with at a factory time, one per judged cell slot, slot order (J19): the characteristics the equipment judges
    /// (mdm.op_characteristics judged_by 'equipment', area cell) joined to their spec row on (op_id, characteristic), never the die stroke limit, each on its
    /// slot. A characteristic MES judges (P22's derived drop, OcvJudge) is never in the answer. A judged characteristic with no row in force gives no row
    /// (nothing can make a cell NG on it). Track-in puts the rows in the answer (at the Track-in time) and Track-out judges with the rows valid at the run's
    /// Track-in time, so both read the same rows.
    /// </summary>
    public static async Task<IReadOnlyList<SpecLimit>> LimitsAsync(NpgsqlConnection c, NpgsqlTransaction tx, int op, long at, CancellationToken ct) =>
        (await c.QueryAsync<SpecLimit>(new CommandDefinition("""
            SELECT s.spec_limit_id AS SpecLimitId, s.characteristic AS Characteristic, s.lsl AS Lsl, s.usl AS Usl, oc.slot::int AS Slot
            FROM mdm.op_characteristics oc
            JOIN mdm.spec_limits s ON s.op_id = oc.op_id AND s.characteristic = oc.characteristic AND s.valid @> @at::bigint
            WHERE oc.op_id = @op AND oc.judged_by = 'equipment' AND oc.area = 'cell' AND s.characteristic <> @strokes
            ORDER BY oc.slot, s.spec_limit_id
            """, new { op = (short)op, at, strokes = TrackInEvaluator.ToolStrokes }, tx, cancellationToken: ct))).ToList();

    /// <summary>
    /// The scrap cause of a cell the equipment made NG: the ng_reason of the first spec row, slot order, that makes the cell NG (a value outside its limits, or no
    /// value on the slot it judges); when no row did, the first row with a cause names it. Null when nothing is judged; the caller then uses the generic process NG
    /// (LotProgress.ScrapReason). characteristics are the operation's rows (CharacteristicsAsync), the dictionary MES reads in the Track-out transaction. A cell
    /// only MES made NG (the P22 drop) takes the cause of MES's characteristic instead (TrackOutEffects).
    /// </summary>
    public static string? NgReason(IReadOnlyList<OpCharacteristic> characteristics, IReadOnlyList<SpecLimit> limits, CellReading cell)
    {
        string? Reason(SpecLimit l) => characteristics.FirstOrDefault(x => x.Characteristic == l.Characteristic)?.NgReason;
        var rows = limits.OrderBy(l => l.Slot).ToList();
        foreach (var l in rows)
            if (SlotValue(cell, l.Slot) is not { } v || Judge(l, v) == Ng) return Reason(l);
        return rows.Select(Reason).FirstOrDefault(r => r is not null);
    }

    /// <summary>
    /// The readings of one tray Track-out against the units it holds (positions) and the reported quantities. Every failure is reported:
    /// QTY_MISMATCH when the readings name other positions than the tray holds or do not add up to qty_good and qty_bad; JUDGE_MISMATCH when a reading's result
    /// differs from MES's judgment, has no value on a slot a row judges, or a judged operation sent no readings. Each spec row judges the slot it names
    /// (SpecLimit.Slot) and one NG row makes the cell NG, the rule of the equipment (FactorySim LineMachine.Judge). With no spec row (record-only) nothing can make
    /// a cell NG. An empty list is no readings, as an absent one (a PLC record with nothing in its cell area). P22 is judged here like any operation, on its OCV2
    /// range: a tester that calls an in-range cell NG (for its drop) is a JUDGE_MISMATCH. MES judges the drop afterwards (OcvJudge) and never refuses for it.
    /// </summary>
    public static List<Reason> Check(string target, IReadOnlyCollection<int> positions, IReadOnlyList<CellReading>? cells, IReadOnlyList<SpecLimit> limits,
        int qtyGood, int qtyBad)
    {
        var reasons = new List<Reason>();
        var rows = limits.OrderBy(l => l.Slot).ToList();
        if (cells is null or { Count: 0 })
        {
            if (rows.Count > 0) reasons.Add(new(ReasonCodes.JudgeMismatch, target, "cells=none", $"cells={positions.Count};spec_limit_id={Ids(rows)}"));
            if (qtyBad != 0) reasons.Add(new(ReasonCodes.QtyMismatch, target, $"cells=none;qty_bad={qtyBad}", "qty_bad=0"));
            return reasons;
        }

        var sent = cells.Select(c => c.Pos).ToHashSet();
        var missing = positions.Where(p => !sent.Contains(p)).Order().ToList();
        var extra = sent.Where(p => !positions.Contains(p)).Order().ToList();
        if (missing.Count > 0 || extra.Count > 0)
            reasons.Add(new(ReasonCodes.QtyMismatch, target, $"missing_pos={List(missing)};extra_pos={List(extra)}", $"pos=bound;count={positions.Count}"));

        int ok = cells.Count(c => c.Result == Ok), ng = cells.Count(c => c.Result == Ng);
        if (ok != qtyGood || ng != qtyBad)
            reasons.Add(new(ReasonCodes.QtyMismatch, target, $"cells_ok={ok};cells_ng={ng}", $"qty_good={qtyGood};qty_bad={qtyBad}"));

        var inTray = cells.Where(c => positions.Contains(c.Pos)).OrderBy(c => c.Pos).ToList();
        foreach (var c in inTray)
        {
            var observed = $"pos={c.Pos};result={c.Result};value={Num(c.ValueNum)}";
            if (rows.Count == 0)
            {
                if (c.Result != Ok) reasons.Add(new(ReasonCodes.JudgeMismatch, target, observed, "result=OK;spec=none"));
                continue;
            }
            // a judged slot with no value cannot be judged: reported before any comparison, on the first such row
            if (rows.FirstOrDefault(l => SlotValue(c, l.Slot) is null) is { } unvalued)
            {
                reasons.Add(new(ReasonCodes.JudgeMismatch, target, observed, $"value=given;spec_limit_id={unvalued.SpecLimitId};characteristic={unvalued.Characteristic}"));
                continue;
            }
            // the row that decides: the first NG row in slot order, else the first row (every row OK)
            var decides = rows.FirstOrDefault(l => Judge(l, SlotValue(c, l.Slot)!.Value) == Ng) ?? rows[0];
            var judged = Judge(decides, SlotValue(c, decides.Slot)!.Value);
            if (judged != c.Result)
                reasons.Add(new(ReasonCodes.JudgeMismatch, target, observed + (decides.Slot == 0 ? "" : $";slot={decides.Slot};slot_value={Num(SlotValue(c, decides.Slot))}"),
                    $"result={judged};spec_limit_id={decides.SpecLimitId};characteristic={decides.Characteristic};lsl={Num(decides.Lsl)};usl={Num(decides.Usl)}"));
        }
        return reasons;
    }

    /// <summary>The value of a cell slot; a slot outside 0~4 holds none (a row on it judges an empty slot, NG, as the equipment does).</summary>
    static double? SlotValue(CellReading c, int slot) => slot is >= 0 and <= ProvingLine.Contracts.Plc.PlcMap.MaxCellExtras ? c.Slot(slot) : null;

    static string Ids(IEnumerable<SpecLimit> rows) => string.Join(',', rows.Select(l => l.SpecLimitId));

    static string List(List<int> positions) => positions.Count == 0 ? "none" : string.Join(',', positions);

    static string Num(double? v) => v is { } d ? d.ToString(CultureInfo.InvariantCulture) : "none";
}
