using Dapper;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>
/// GET /api/v1/floor/equipment/{code}/check (설비 경보 설명): one machine's records gathered for a person deciding what to check first. MES counts and measures
/// every number from its own tables (eqp.state_events, eqp.alarms, audit.track_in_decisions, qual.holds, eqp.pm_schedules); the screen and Gemini only read them.
/// The window is the last WindowSeconds of factory time.
/// </summary>
public static class EquipmentCheckEndpoints
{
    public const long WindowSeconds = 72 * 3600;
    const int StateLimit = 12, AlarmLimit = 10, RejectLimit = 10, HoldLimit = 20;

    const string AsOfSql = "SELECT coalesce(max(factory_at)::bigint, 0) FROM audit.txn_log";

    const string MachineSql = "SELECT equipment_id AS Id, pole AS Pole FROM mdm.equipment WHERE equipment_code = @code";

    /// <summary>The newest state events, newest first (one more than shown, so the oldest shown stretch has its end).</summary>
    const string StatesSql = """
        SELECT status AS Status, reason_code AS Reason, at::bigint AS At FROM eqp.state_events WHERE equipment_id = @id ORDER BY at DESC, event_id DESC LIMIT @limit
        """;

    /// <summary>Breakdown stops that started in the window, and the breakdown time inside the window (each stretch ends at the next event, or now).</summary>
    const string DownSql = """
        SELECT count(*) FILTER (WHERE status = 'unscheduled_down' AND at > @from) AS DownCount,
               coalesce(sum(least(coalesce(nx, @asOf), @asOf) - greatest(at, @from)) FILTER (WHERE status = 'unscheduled_down' AND coalesce(nx, @asOf) > @from), 0)::bigint AS DownSeconds
        FROM (SELECT at::bigint AS at, status, lead(at::bigint) OVER (ORDER BY at, event_id) AS nx FROM eqp.state_events WHERE equipment_id = @id) z
        """;

    const string AlarmCountSql = """
        SELECT count(*) FILTER (WHERE cleared_at IS NULL) AS Open, count(*) FILTER (WHERE raised_at > @from) AS InWindow FROM eqp.alarms WHERE equipment_id = @id
        """;

    /// <summary>The open alarms first, then the newest others raised in the window.</summary>
    const string AlarmsSql = """
        SELECT alarm_code AS Code, priority AS Priority, raised_at::bigint AS RaisedAt, acked_at::bigint AS AckedAt, cleared_at::bigint AS ClearedAt
        FROM eqp.alarms WHERE equipment_id = @id AND (cleared_at IS NULL OR raised_at > @from)
        ORDER BY (cleared_at IS NULL) DESC, raised_at DESC LIMIT @limit
        """;

    const string RejectsSql = """
        SELECT coalesce(d.primary_code, '?') AS Reason, d.factory_at::bigint AS At, l.lot_code AS LotCode, count(*) OVER () AS Total
        FROM audit.track_in_decisions d LEFT JOIN wip.lots l ON l.lot_id = d.lot_id
        WHERE d.equipment_id = @id AND d.result = 'REJECT' AND d.factory_at > @from ORDER BY d.factory_at DESC LIMIT @limit
        """;

    /// <summary>Active Holds on the machine itself or on a lot that ran on it.</summary>
    const string HoldsSql = """
        SELECT h.hold_kind AS Kind, h.scope_kind AS Scope, coalesce(l.lot_code, e.equipment_code, u.unit_code) AS Target, h.reason_code AS Reason, h.placed_at::bigint AS PlacedAt,
               count(*) OVER () AS Total
        FROM qual.holds h
        LEFT JOIN wip.lots l ON l.lot_id = h.lot_id LEFT JOIN mdm.equipment e ON e.equipment_id = h.equipment_id LEFT JOIN wip.units u ON u.unit_id = h.unit_id
        WHERE h.status = 'active' AND (h.equipment_id = @id OR h.lot_id IN (SELECT s.lot_id FROM wip.step_results s WHERE s.equipment_id = @id))
        ORDER BY h.placed_at DESC LIMIT @limit
        """;

    const string PmSql = """
        SELECT (SELECT min(due_at)::bigint FROM eqp.pm_schedules WHERE equipment_id = @id AND done_at IS NULL) AS NextDue,
               (SELECT max(done_at)::bigint FROM eqp.pm_schedules WHERE equipment_id = @id) AS LastDone
        """;

    /// <summary>The other machines of the operation with the same pole (none for machines without one), and how many of them are not stopped; lots waiting at the operation.</summary>
    const string SameOpSql = """
        SELECT (SELECT count(*) FROM mdm.equipment_capabilities c JOIN mdm.equipment e USING (equipment_id)
                WHERE c.op_id = @op AND c.valid_to IS NULL AND e.equipment_id <> @id AND coalesce(e.pole, '') = coalesce(@pole, ''))::int AS Others,
               (SELECT count(*) FROM mdm.equipment_capabilities c JOIN mdm.equipment e USING (equipment_id) JOIN eqp.equipment_states s USING (equipment_id)
                WHERE c.op_id = @op AND c.valid_to IS NULL AND e.equipment_id <> @id AND coalesce(e.pole, '') = coalesce(@pole, '')
                  AND s.status NOT IN ('scheduled_down', 'unscheduled_down'))::int AS Available,
               (SELECT count(*) FROM wip.lots l JOIN mdm.route_steps r USING (route_id, step_no)
                WHERE l.closed_at IS NULL AND r.op_id = @op
                  AND NOT EXISTS (SELECT 1 FROM wip.step_results x WHERE x.lot_id = l.lot_id AND x.run_state IN ('A', 'R'))
                  AND NOT EXISTS (SELECT 1 FROM qual.holds h WHERE h.lot_id = l.lot_id AND h.status = 'active')) AS Waiting
        """;

    public static string Sql => string.Join("\n\n", StatesSql, DownSql, AlarmCountSql, AlarmsSql, RejectsSql, HoldsSql, PmSql, SameOpSql);

    sealed record Machine(short Id, string? Pole);
    public sealed record StateRow(string Status, string? Reason, long At);
    sealed record DownRow(long DownCount, long DownSeconds);
    sealed record AlarmCount(long Open, long InWindow);
    sealed record AlarmRow(string Code, short Priority, long RaisedAt, long? AckedAt, long? ClearedAt);
    sealed record RejectRow(string Reason, long At, string? LotCode, long Total);
    sealed record HoldRow(string Kind, string Scope, string Target, string Reason, long PlacedAt, long Total);
    sealed record PmRow(long? NextDue, long? LastDone);
    sealed record SameOpRow(int Others, int Available, long Waiting);

    public static void Map(RouteGroupBuilder g) => g.MapGet("/equipment/{code}/check", async (string code, OpsData data, CancellationToken ct) =>
    {
        if (code.Length is 0 or > 32) return Results.BadRequest("설비 코드를 넣으세요. 예: /api/v1/floor/equipment/COAT-A1/check");
        await using var c = await data.ReadOnly.OpenConnectionAsync(ct);
        var one = await c.QuerySingleOrDefaultAsync<FloorEndpoints.EquipmentOneRow>(new CommandDefinition(FloorEndpoints.EquipmentOneSql, new { code }, cancellationToken: ct));
        var m = await c.QuerySingleOrDefaultAsync<Machine>(new CommandDefinition(MachineSql, new { code }, cancellationToken: ct));
        if (one is null || m is null) return Results.NotFound($"설비 {code}를 찾지 못했습니다.");
        var asOf = await c.ExecuteScalarAsync<long>(new CommandDefinition(AsOfSql, cancellationToken: ct));
        var from = Math.Max(0, asOf - WindowSeconds);
        var id = m.Id;
        CommandDefinition Q(string sql, object args) => new(sql, args, cancellationToken: ct);
        var states = (await c.QueryAsync<StateRow>(Q(StatesSql, new { id, limit = StateLimit + 1 }))).ToList();
        var down = await c.QuerySingleAsync<DownRow>(Q(DownSql, new { id, from, asOf }));
        var alarmCount = await c.QuerySingleAsync<AlarmCount>(Q(AlarmCountSql, new { id, from }));
        var alarms = (await c.QueryAsync<AlarmRow>(Q(AlarmsSql, new { id, from, limit = AlarmLimit }))).ToList();
        var rejects = (await c.QueryAsync<RejectRow>(Q(RejectsSql, new { id, from, limit = RejectLimit }))).ToList();
        var holds = (await c.QueryAsync<HoldRow>(Q(HoldsSql, new { id, limit = HoldLimit }))).ToList();
        var pm = await c.QuerySingleAsync<PmRow>(Q(PmSql, new { id }));
        var same = await c.QuerySingleAsync<SameOpRow>(Q(SameOpSql, new { id, op = one.OpId, pole = m.Pole }));

        var stateReason = states.Count > 0 && states[0].At == one.Since ? states[0].Reason : null;
        var answer = Build(asOf, one.Code, one.OpCode, m.Pole, one.Status, one.CommStatus, one.Since, stateReason, one.CurrentLot, states, down.DownCount, down.DownSeconds,
            alarmCount.Open, alarmCount.InWindow,
            [.. alarms.Select(a => new EquipmentAlarm(a.Code, AlarmNames.Label(a.Code), a.Priority, a.RaisedAt, a.AckedAt, a.ClearedAt, Math.Abs(a.RaisedAt - one.Since) <= 60))],
            rejects.FirstOrDefault()?.Total ?? 0, [.. rejects.Select(r => new EquipmentReject(r.Reason, ReasonNames.Label(r.Reason), r.At, r.LotCode))],
            holds.FirstOrDefault()?.Total ?? 0, [.. holds.Select(h => new EquipmentHold(h.Kind, h.Scope, h.Target, h.Reason, ReasonNames.Label(h.Reason), h.PlacedAt))],
            pm.NextDue, pm.LastDone, same.Others, same.Available, same.Waiting,
            OpsEndpoints.Header(("id", id), ("from", from), ("asOf", asOf), ("op", one.OpId), ("pole", m.Pole ?? "NULL")) + Sql);
        return Results.Ok(answer);
    });

    /// <summary>The state stretches and the sentence, apart from SQL so a test can feed rows directly. States are newest first, one more than shown.</summary>
    public static EquipmentCheck Build(long asOf, string code, string opCode, string? pole, string status, string comm, long since, string? stateReason, string? currentLot,
        IReadOnlyList<StateRow> states, long downCount, long downSeconds, long openAlarms, long alarmsInWindow, IReadOnlyList<EquipmentAlarm> alarms,
        long rejectsInWindow, IReadOnlyList<EquipmentReject> rejects, long activeHolds, IReadOnlyList<EquipmentHold> holds,
        long? nextPm, long? lastPm, int others, int available, long waiting, string sql)
    {
        var spans = states.Take(StateLimit).Select((s, i) =>
        {
            long? to = i == 0 ? null : states[i - 1].At;
            return new EquipmentStateSpan(s.Status, s.Reason, s.At, to, (to ?? asOf) - s.At);
        }).ToList();
        var check = new EquipmentCheck(asOf, code, opCode, pole, status, comm, since, Math.Max(0, asOf - since), stateReason, currentLot, WindowSeconds, downCount, downSeconds, spans,
            openAlarms, alarmsInWindow, alarms, rejectsInWindow, rejects, activeHolds, holds, nextPm, lastPm, nextPm is { } d && d <= asOf, others, available, waiting, "", sql);
        return check with { Summary = Summary(check) };
    }

    static readonly Dictionary<string, string> Status = new()
    {
        ["productive"] = "가동", ["standby"] = "대기", ["engineering"] = "엔지니어링", ["scheduled_down"] = "계획 정지", ["unscheduled_down"] = "고장 정지", ["nonscheduled"] = "비가동",
    };

    static string StatusKo(string s) => Status.TryGetValue(s, out var k) ? k : s;

    static string Duration(long seconds) => FactoryDay.Duration(seconds);

    static string Summary(EquipmentCheck e)
    {
        var stopped = e.Status is "unscheduled_down" or "scheduled_down";
        var hours = e.WindowSeconds / 3600;
        var parts = new List<string>
        {
            $"{e.Code}({OpNames.Label(e.OpCode)})은(는) {FactoryDay.Format(e.Since)}부터 {StatusKo(e.Status)} 상태이며 지금 {Duration(e.StateSeconds)}째입니다."
                + (e.CommStatus != "online" ? " 통신이 끊겨 있습니다." : ""),
            e.DownCount == 0 ? $"최근 {hours}시간에 시작된 고장 정지는 없습니다."
                : $"최근 {hours}시간에 고장 정지가 {e.DownCount}번 시작됐고, 그 시간 안의 고장 정지 시간은 합계 {Duration(e.DownSeconds)}입니다.",
        };
        var open = e.Alarms.Where(a => a.ClearedAt is null).ToList();
        parts.Add(open.Count == 0 ? "열린 알람은 없습니다."
            : $"열린 알람은 {e.OpenAlarms}건이고 {string.Join(", ", open.Take(3).Select(a => $"{a.Code}({a.LabelKo}{(a.WithStop ? ", 지금 상태가 시작될 때 함께 올라옴" : "")})"))}입니다.");
        parts.Add((e.RejectsInWindow == 0 ? $"최근 {hours}시간 Track-in 거부는 없고, " : $"최근 {hours}시간 Track-in 거부는 {e.RejectsInWindow}건이고, ")
            + (e.ActiveHolds == 0 ? "이 설비나 이 설비를 거친 lot에 걸린 Hold도 없습니다." : $"이 설비나 이 설비를 거친 lot에 걸린 Hold가 {e.ActiveHolds}건 있습니다."));
        if (e.NextPmDueAt is { } due)
            parts.Add(e.PmOverdue ? $"정비 예정 시각({FactoryDay.Format(due)})이 {Duration(e.AsOf - due)} 지났습니다." : $"다음 정비는 {FactoryDay.Format(due)}({Duration(due - e.AsOf)} 뒤)입니다.");
        if (stopped)
            parts.Add(e.SameOpEquipment == 0 ? $"같은 공정{(e.Pole is null ? "" : "·같은 극")}에 대신 쓸 다른 설비가 없고, 이 공정에서 기다리는 lot은 {e.OpWaitingLots}개입니다."
                : $"같은 공정{(e.Pole is null ? "" : "·같은 극")}의 다른 설비 {e.SameOpEquipment}대 중 {e.SameOpAvailable}대는 멈춰 있지 않고, 이 공정에서 기다리는 lot은 {e.OpWaitingLots}개입니다.");
        else if (open.Count == 0 && e.DownCount == 0 && e.RejectsInWindow == 0 && e.ActiveHolds == 0)
            parts.Add("지금 이 설비 기록에는 눈에 띄는 것이 없습니다.");
        return string.Join(" ", parts);
    }
}
