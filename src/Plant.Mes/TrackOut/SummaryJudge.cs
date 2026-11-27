using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Mes.TrackOut;

/// <summary>
/// MES's judgment of a run's Summary values (P2 Task 1, process-units chapter 4). A summary value is one per run (a roll's loading, a tray's peel sample), so the
/// equipment does not judge it in its cycle: MES does at Track-out, with the spec rows of the characteristics mdm.op_characteristics names judged_by 'mes' with
/// rule 'limit' (area 'summary'), valid at the run's Track-in (LimitsAsync). The rule is CellJudge.Judge's: NG below lsl or above usl, a value on a limit OK. A
/// value with no such row is recorded, OK. TrackOutEffects stores every value in qual.run_measurements and, for an NG, holds the lot and its descendants. A
/// required summary the Track-out does not carry (Missing, 0024) holds them too, SUMMARY_MISSING: no MES judgment passes for want of a value.
/// </summary>
public static class SummaryJudge
{
    /// <summary>Each reading with its result and the row that judged it (null: recorded). mesLimits: one row per MES-judged summary characteristic.</summary>
    public static IReadOnlyList<(SummaryReading Reading, string Result, SpecLimit? Limit)> Judge(IReadOnlyList<SummaryReading> readings, IReadOnlyList<SpecLimit> mesLimits) =>
        [.. readings.Select(r => mesLimits.FirstOrDefault(l => l.Characteristic == r.Characteristic) is { } limit
            ? (r, CellJudge.Judge(limit, r.Value), (SpecLimit?)limit)
            : (r, CellJudge.Ok, null))];

    /// <summary>The Hold reason of a required summary the Track-out did not carry (0024, category 'hold').</summary>
    public const string MissingReason = "SUMMARY_MISSING";

    /// <summary>
    /// The required MES-judged summaries (mdm.op_characteristics.required, 0024) this Track-out should have carried and did not: a characteristic with a spec row
    /// in force (mesLimits; without one MES judges nothing, so nothing is missing), absent from readings, and required here: every_run always, cathode on cathode
    /// equipment (equipmentPole 'C'), group_first unless another run of the run's group already stored it (groupStored, P06's one moisture per dry batch).
    /// P11's peel sample (one tray in ten) has no required value and is never missing. TrackOutEffects holds the lot SUMMARY_MISSING for any of them.
    /// </summary>
    public static IReadOnlyList<string> Missing(IReadOnlyList<SummaryReading>? readings, IReadOnlyList<SpecLimit> mesLimits, IReadOnlyList<OpCharacteristic> characteristics,
        string? equipmentPole, IReadOnlySet<string> groupStored) =>
        [.. characteristics
            .Where(oc => oc.Area == OpCharacteristic.Summary && oc.Required is { } required && required switch
            {
                "every_run" => true,
                "cathode" => equipmentPole == "C",
                "group_first" => !groupStored.Contains(oc.Characteristic),
                _ => throw new InvalidOperationException($"{oc.Characteristic}: 알 수 없는 required 값 '{required}'(ck_op_characteristics_required)."),
            })
            .Where(oc => mesLimits.Any(l => l.Characteristic == oc.Characteristic) && !(readings ?? []).Any(r => r.Characteristic == oc.Characteristic))
            .Select(oc => oc.Characteristic)];

    /// <summary>
    /// The spec rows MES judges op's summaries with at a factory time: area 'summary', judged_by 'mes', rule 'limit', joined to the spec row in force on
    /// (op_id, characteristic). Slot is the Summary slot. A judged characteristic with no row in force gives no row (its value is recorded, OK).
    /// </summary>
    public static async Task<IReadOnlyList<SpecLimit>> LimitsAsync(NpgsqlConnection c, NpgsqlTransaction tx, int op, long at, CancellationToken ct) =>
        (await c.QueryAsync<SpecLimit>(new CommandDefinition("""
            SELECT s.spec_limit_id AS SpecLimitId, s.characteristic AS Characteristic, s.lsl AS Lsl, s.usl AS Usl, oc.slot::int AS Slot
            FROM mdm.op_characteristics oc
            JOIN mdm.spec_limits s ON s.op_id = oc.op_id AND s.characteristic = oc.characteristic AND s.valid @> @at::bigint
            WHERE oc.op_id = @op AND oc.area = 'summary' AND oc.judged_by = 'mes' AND oc.rule = 'limit'
            ORDER BY oc.slot, s.spec_limit_id
            """, new { op = (short)op, at }, tx, cancellationToken: ct))).ToList();
}
