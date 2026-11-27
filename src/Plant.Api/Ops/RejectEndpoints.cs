using System.Globalization;
using Dapper;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// GET /api/v1/ops/rejects (작업 거부 설명): MES's Track-in refusals (audit.track_in_decisions, result REJECT) counted per machine and reason, next to what that
/// machine looks like now: its open PM (eqp.pm_schedules) and, for a die limit, the die mounted now (eqp.tool_changes, eqp.tools) and its limit through the control
/// plan link, the same way the Track-in rule reads it. Every number is a count or a difference of recorded times; the screen and Gemini only read them.
/// </summary>
public static class RejectEndpoints
{
    /// <summary>"Recent" is the last factory day.</summary>
    public const long RecentSeconds = 24 * 3600;

    /// <summary>A cleared machine is "soon" again when its next PM is due within this many factory hours…</summary>
    public const int SoonHours = 24;

    /// <summary>…or its mounted die has used this share of its stroke limit.</summary>
    public const int ToolPercent = 90;

    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    public const string Sql = """
        WITH r AS (
          SELECT d.equipment_id, d.op_id, coalesce(d.primary_code, '?') AS reason, count(*) AS n, count(*) FILTER (WHERE d.factory_at > @since) AS recent,
                 count(DISTINCT d.lot_id) AS lots, min(d.factory_at)::bigint AS first_at, max(d.factory_at)::bigint AS last_at
          FROM audit.track_in_decisions d WHERE d.result = 'REJECT' GROUP BY 1, 2, 3
        )
        SELECT e.equipment_code AS Equipment, o.op_code AS OpCode, r.reason AS Reason, r.n AS Count, r.recent AS Recent, r.lots AS Lots, r.first_at AS FirstAt, r.last_at AS LastAt,
               coalesce(s.status, 'standby') AS Status, s.since_at::bigint AS StatusSince,
               (SELECT min(p.due_at)::bigint FROM eqp.pm_schedules p WHERE p.equipment_id = r.equipment_id AND p.done_at IS NULL) AS NextPmDueAt,
               (SELECT max(p.done_at)::bigint FROM eqp.pm_schedules p WHERE p.equipment_id = r.equipment_id) AS LastPmDoneAt,
               (SELECT max(tc.changed_at)::bigint FROM eqp.tool_changes tc WHERE tc.equipment_id = r.equipment_id) AS LastToolChangeAt,
               (SELECT max(d.factory_at)::bigint FROM audit.track_in_decisions d WHERE d.equipment_id = r.equipment_id AND d.op_id = r.op_id AND d.result <> 'REJECT') AS LastAllowedAt,
               t.tool_code AS Tool, t.strokes_used AS ToolStrokes, lim.usl AS ToolLimit
        FROM r
        JOIN mdm.equipment e ON e.equipment_id = r.equipment_id
        JOIN mdm.operations o ON o.op_id = r.op_id
        LEFT JOIN eqp.equipment_states s ON s.equipment_id = r.equipment_id
        LEFT JOIN LATERAL (SELECT tc.tool_id FROM eqp.tool_changes tc WHERE tc.equipment_id = r.equipment_id AND tc.removed_at IS NULL ORDER BY tc.changed_at DESC LIMIT 1) m ON true
        LEFT JOIN eqp.tools t ON t.tool_id = m.tool_id
        LEFT JOIN LATERAL (
          SELECT min(sl.usl)::bigint AS usl FROM mdm.control_plan_links k
          JOIN mdm.control_plans p ON p.plan_id = k.plan_id AND p.characteristic = @strokes AND p.valid @> @asOf::bigint
          JOIN mdm.spec_limits sl ON sl.op_id = p.op_id AND sl.characteristic = p.characteristic AND sl.valid @> @asOf::bigint
          WHERE k.tool_id = t.tool_id AND k.equipment_id = r.equipment_id AND k.valid @> @asOf::bigint) lim ON true
        ORDER BY e.equipment_code, r.reason
        LIMIT 500
        """;

    /// <summary>One row as the statement returns it.</summary>
    public sealed record Row(string Equipment, string OpCode, string Reason, long Count, long Recent, long Lots, long FirstAt, long LastAt, string Status, long? StatusSince,
        long? NextPmDueAt, long? LastPmDoneAt, long? LastToolChangeAt, long? LastAllowedAt, string? Tool, long? ToolStrokes, long? ToolLimit);

    public static void Map(RouteGroupBuilder g) => g.MapGet("/rejects", async (OpsData data, CancellationToken ct) =>
    {
        await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        var args = new { since = asOf - RecentSeconds, asOf, strokes = "tool_strokes" };
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(Sql, args, cancellationToken: ct))).ToList();
        return Results.Ok(Build(asOf, rows, OpsEndpoints.Header(("since", args.since), ("asOf", asOf), ("strokes", args.strokes)) + Sql));
    });

    static double Hours(long seconds) => Math.Round(seconds / 3600.0, 1, MidpointRounding.AwayFromZero);

    /// <summary>The rule and the ranking, apart from SQL so a test can feed rows directly.</summary>
    public static RejectSummary Build(long asOf, IReadOnlyList<Row> rows, string sql)
    {
        var list = rows.Select(r =>
        {
            var tool = r.Reason == ReasonCodes.ToolLimit;
            var cleared = r.Reason switch
            {
                ReasonCodes.PmDue => r.LastPmDoneAt >= r.LastAt,
                ReasonCodes.ToolLimit => r.LastToolChangeAt >= r.LastAt,
                _ => r.LastAllowedAt > r.LastAt,
            };
            double? hoursToPm = r.NextPmDueAt is { } due ? Hours(due - asOf) : null;
            long? remaining = tool && r.ToolLimit is { } lim && r.ToolStrokes is { } used ? lim - used : null;
            double? usedPct = tool && r.ToolLimit is > 0 && r.ToolStrokes is { } u ? Math.Round(100.0 * u / r.ToolLimit.Value, 1, MidpointRounding.AwayFromZero) : null;
            var attention = !cleared ? "blocked"
                : hoursToPm is { } h && h <= SoonHours || usedPct >= ToolPercent ? "soon" : "cleared";
            return new RejectRow(0, r.Equipment, r.OpCode, r.Reason, ReasonNames.Label(r.Reason), r.Count, r.Recent, r.Lots, r.FirstAt, r.LastAt, r.Status, r.StatusSince,
                r.NextPmDueAt, hoursToPm, r.LastPmDoneAt, tool ? r.Tool : null, tool ? r.ToolStrokes : null, tool ? r.ToolLimit : null, remaining, usedPct, cleared, attention);
        })
        .OrderBy(x => x.Attention switch { "blocked" => 0, "soon" => 1, _ => 2 })
        .ThenByDescending(x => x.Recent)
        .ThenBy(x => x.HoursToPm ?? double.MaxValue)
        .ThenByDescending(x => x.Count)
        .ThenBy(x => x.Equipment, StringComparer.Ordinal).ThenBy(x => x.Reason, StringComparer.Ordinal)
        .Select((x, i) => x with { Rank = i + 1 })
        .ToList();
        var reasons = list.GroupBy(x => x.Reason).Select(g => new RejectReasonCount(g.Key, ReasonNames.Label(g.Key), g.Sum(x => x.Count), g.Sum(x => x.Recent)))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Code, StringComparer.Ordinal).ToList();
        var total = list.Sum(x => x.Count);
        var recent = list.Sum(x => x.Recent);
        var machines = list.Select(x => x.Equipment).Distinct().Count();
        return new RejectSummary(asOf, RecentSeconds, total, recent, machines, SoonHours, ToolPercent, reasons, list, Summary(total, recent, machines, reasons, list), sql);
    }

    static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    static string Summary(long total, long recent, int machines, IReadOnlyList<RejectReasonCount> reasons, IReadOnlyList<RejectRow> rows)
    {
        if (total == 0) return "기록된 Track-in 거부가 없습니다. 정비 시기나 금형 수명으로 막힌 설비도 없습니다.";
        var parts = new List<string>
        {
            $"기록된 Track-in 거부는 설비 {machines}대에서 {total:N0}건이고, 사유는 {string.Join(", ", reasons.Select(r => $"{r.LabelKo} {r.Count:N0}건"))}입니다.",
            recent > 0 ? $"최근 24시간에는 {recent:N0}건입니다." : "최근 24시간에는 거부가 없습니다.",
        };
        var blocked = rows.Where(r => r.Attention == "blocked").ToList();
        parts.Add(blocked.Count == 0
            ? "모든 거부 뒤에 그 사유를 없애는 기록(정비 완료, 금형 교체, 같은 설비의 허가)이 있어 지금 이 사유로 막혀 있는 설비는 없습니다."
            : $"{string.Join(", ", blocked.Select(b => $"{b.Equipment}({b.ReasonKo})"))}은(는) 마지막 거부 뒤 그 사유를 없애는 기록이 아직 없어 지금도 막혀 있을 수 있습니다.");
        var withPm = rows.Where(r => r.HoursToPm is not null).GroupBy(r => r.Equipment).Select(g => g.First()).ToList();
        if (withPm.Count > 0)
        {
            var h = withPm.Min(r => r.HoursToPm!.Value);
            var nearest = string.Join(", ", withPm.Where(r => r.HoursToPm == h).Select(r => r.Equipment).Order(StringComparer.Ordinal));
            parts.Add(h <= 0 ? $"{nearest}은(는) 정비 예정 시각이 {N(-h)}시간 지났습니다."
                : $"거부가 있었던 설비 중 다음 정비가 가장 가까운 것은 {nearest}({N(h)}시간 뒤)입니다.");
        }
        var die = rows.Where(r => r.ToolUsedPercent is not null).OrderByDescending(r => r.ToolUsedPercent).FirstOrDefault();
        if (die is { Tool: { } t, ToolUsedPercent: { } pct, ToolRemaining: { } left })
            parts.Add($"지금 달린 금형 중 사용률이 가장 높은 것은 {die.Equipment}의 {t}(한도의 {N(pct)}%, 남은 타수 {left:N0})입니다.");
        return string.Join(" ", parts);
    }
}
