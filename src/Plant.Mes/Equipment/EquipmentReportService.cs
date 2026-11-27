using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Mes.Equipment;

/// <summary>
/// Equipment events that are not runs (J9, J22), one equipment transaction each in the shared skeleton (stored answer, replay by txn_id; no lot to lock):
/// AlarmRaised writes eqp.alarms (priority from the alarm table of the equipment's type, config/line1.json) and makes the machine unscheduled_down;
/// AlarmCleared closes the earliest open alarm of that code and, when none is left open, returns the machine to work; PmStarted makes it scheduled_down;
/// PmDone closes the earliest open eqp.pm_schedules row and returns it to work; ToolChanged takes the mounted notching die off (retired), mounts the new one and
/// records its first article (PASS when burr ≤ the burr limit). Every state change writes one eqp.state_events row with the report's transaction.
/// "Return to work" is productive while a run of the machine is unfinished, else standby (EquipmentStatus's rule). A ToolChanged changes no state [가정].
/// Lock order: die rows (ascending id, data-model 10장 layer 3) before the equipment state row, as Track-out takes them after its lot.
/// </summary>
public sealed class EquipmentReportService(NpgsqlDataSource dataSource, LineConfig line, ILogger<EquipmentReportService> log, ITxnFeed live)
{
    public const string UnscheduledDown = "unscheduled_down";
    public const string ScheduledDown = "scheduled_down";
    /// <summary>mdm.reason_codes for the down states: breakdown, planned maintenance.</summary>
    public const string DownBreak = "DOWN-BRK";
    public const string DownPm = "DOWN-PM";
    /// <summary>mdm.reason_codes for a die change: planned (the TOOL_LIMIT refusal, the default) or broken.</summary>
    public const string ToolPm = "TOOL-PM";
    public const string ToolBreak = "TOOL-BRK";

    /// <summary>
    /// First-article burr limit in µm, inclusive [추정: first-article burr spec of 8 µm or less]. It is not read from mdm.spec_limits: the line 1 seed has no burr_um
    /// row. Since 0011 a spec row reaches the Track-in answer only through an mdm.op_characteristics row judged by the equipment (CellJudge.LimitsAsync), and P07 has none;
    /// M2 burr sampling moves the limit there.
    /// </summary>
    public const double BurrUslUm = 8.0;

    public static bool TryValidate([NotNullWhen(true)] EquipmentReport? r, [NotNullWhen(false)] out string? error) => TxnChecks.TryValidate(r, Check, out error);

    static string? Check(EquipmentReport r)
    {
        if (TxnChecks.Header(r.TxnId, r.EquipmentCode, r.Seq, r.FactoryTs, ("kind", r.Kind), ("code", r.Code), ("toolCode", r.ToolCode)) is { } bad) return bad;
        if (r.Kind is null || !ReportKinds.All.Contains(r.Kind)) return $"kind 는 {string.Join(", ", ReportKinds.All)} 중 하나여야 합니다. 받은 값: '{r.Kind}'";
        var tool = r.Kind == ReportKinds.ToolChanged;
        if (!tool && (r.ToolCode is not null || r.FirstArticleBurrUm is not null)) return "toolCode, firstArticleBurrUm 은 ToolChanged 보고에만 넣습니다.";
        switch (r.Kind)
        {
            case ReportKinds.AlarmRaised or ReportKinds.AlarmCleared when r.Code is null:
                return "code 가 비어 있습니다. 경보 코드(config/line1.json alarms 의 설비 유형별 코드)를 넣으세요.";
            case ReportKinds.PmStarted or ReportKinds.PmDone when r.Code is not null:
                return "PmStarted, PmDone 보고에는 code 를 넣지 않습니다.";
            case ReportKinds.ToolChanged:
                if (r.ToolCode is null) return "toolCode 가 비어 있습니다. 새로 장착한 금형 코드를 넣으세요.";
                if (r.FirstArticleBurrUm is not { } burr || !double.IsFinite(burr) || burr < 0) return "firstArticleBurrUm 에 초품 burr(µm, 0 이상)를 넣으세요.";
                if (r.Code is not null and not (ToolPm or ToolBreak)) return $"ToolChanged 의 code 는 비우거나 {ToolPm}, {ToolBreak} 중 하나를 넣습니다. 받은 값: '{r.Code}'";
                break;
        }
        return null;
    }

    /// <summary>Every field, one per line; an absent field is a NUL. The burr in its round-trip form, so 8 and 8.0000001 never hash alike.</summary>
    public static byte[] RequestHash(EquipmentReport r)
    {
        static string F(string? v) => v ?? "\0";
        var burr = r.FirstArticleBurrUm is { } b ? b.ToString("R", CultureInfo.InvariantCulture) : "\0";
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"EquipmentReport\n{r.TxnId}\n{r.EquipmentCode}\n{r.Seq}\n{r.Kind}\n{F(r.Code)}\n{r.FactoryTs}\n{F(r.ToolCode)}\n{burr}")));
    }

    public Task<TxnOutcome> ExecuteAsync(EquipmentReport? report, CancellationToken ct)
    {
        if (!TryValidate(report, out var bad)) return Task.FromResult<TxnOutcome>(new TxnOutcome.Invalid(bad));
        var r = report;
        var hash = RequestHash(r);
        var work = new LotTxn(TxnKinds.EquipmentReport, r.TxnId, r.EquipmentCode, r.Seq, r.EquipmentCode, r.FactoryTs, hash,
            (_, _, stored) => Task.FromResult(TxnAnswers.ReplayReport(stored, hash, r.TxnId)),
            (conn, tx, equipmentId, _) => DecideAsync(conn, tx, equipmentId, r, ct),
            LockLot: false);
        return TxnRetry.RunAsync<TxnOutcome>("equipment-report", r.TxnId, log, () => EquipmentTxn.RunOnceAsync(dataSource, live, work, ct), m => new TxnOutcome.Unavailable(m), ct);
    }

    async Task<TxnVerdict> DecideAsync(NpgsqlConnection c, NpgsqlTransaction tx, short equipmentId, EquipmentReport r, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
        var target = $"equipment:{r.EquipmentCode}";
        var at = r.FactoryTs;
        if (r.Kind == ReportKinds.ToolChanged) return await ToolChangedAsync(c, tx, equipmentId, r, ct);

        var type = await c.ExecuteScalarAsync<string>(Q("SELECT equipment_type FROM mdm.equipment WHERE equipment_id = @equipmentId", new { equipmentId })) ?? "";
        // The state row first: two reports of one machine meet here, and the second sees what the first committed.
        var state = await EquipmentStatus.LockAsync(c, tx, r.EquipmentCode, ct);
        Task Set(string status, long txnNo, string? reason = null) =>
            state is { } s && s.Status != status ? EquipmentStatus.SetAsync(c, tx, s.Id, status, at, txnNo, ct, reason) : Task.CompletedTask;
        async Task BackToWork(string from, long txnNo)
        {
            if (state is not { } s || s.Status != from) return;
            var unfinished = await c.ExecuteScalarAsync<bool>(Q(
                "SELECT EXISTS (SELECT 1 FROM wip.step_results WHERE equipment_id = @equipmentId AND run_state IN ('A','R'))", new { equipmentId }));
            await EquipmentStatus.SetAsync(c, tx, s.Id, unfinished ? EquipmentStatus.Productive : EquipmentStatus.Standby, at, txnNo, ct);
        }

        switch (r.Kind)
        {
            case ReportKinds.AlarmRaised:
            {
                if (line.AlarmPriority(type, r.Code!) is not { } priority)
                    return TxnVerdict.Refuse(new TxnOutcome.Invalid($"경보 코드 '{r.Code}' 는 {type} 설비의 경보표(config/line1.json alarms)에 없습니다. 이 설비 유형의 경보 코드를 보내세요."));
                return Accept(r, async txnNo =>
                {
                    await c.ExecuteAsync(Q("INSERT INTO eqp.alarms (equipment_id, alarm_code, priority, raised_at) VALUES (@equipmentId, @code, @priority, @at)",
                        new { equipmentId, code = r.Code, priority, at }));
                    await Set(UnscheduledDown, txnNo, DownBreak);
                });
            }
            case ReportKinds.AlarmCleared:
            {
                var open = await c.QuerySingleOrDefaultAsync<(long Id, long RaisedAt)?>(Q("""
                    SELECT alarm_id, raised_at FROM eqp.alarms WHERE equipment_id = @equipmentId AND alarm_code = @code AND cleared_at IS NULL ORDER BY raised_at, alarm_id LIMIT 1
                    """, new { equipmentId, code = r.Code }));
                if (open is not { } alarm) return Reject(r, ReasonCodes.NothingOpen, target, $"open_alarm=none;code={r.Code}", $"open_alarm={r.Code}");
                if (at < alarm.RaisedAt) return Reject(r, ReasonCodes.TimeOrder, target, $"factory_ts={at}", $"factory_ts>={alarm.RaisedAt}");
                return Accept(r, async txnNo =>
                {
                    await c.ExecuteAsync(Q("UPDATE eqp.alarms SET cleared_at = @at WHERE alarm_id = @id", new { at, id = alarm.Id }));
                    if (!await c.ExecuteScalarAsync<bool>(Q("SELECT EXISTS (SELECT 1 FROM eqp.alarms WHERE equipment_id = @equipmentId AND cleared_at IS NULL)", new { equipmentId })))
                        await BackToWork(UnscheduledDown, txnNo);
                });
            }
            case ReportKinds.PmStarted:
                return Accept(r, txnNo => Set(ScheduledDown, txnNo, DownPm));
            case ReportKinds.PmDone:
            {
                var pm = await c.ExecuteScalarAsync<long?>(Q(
                    "SELECT pm_id FROM eqp.pm_schedules WHERE equipment_id = @equipmentId AND done_at IS NULL ORDER BY due_at LIMIT 1", new { equipmentId }));
                if (pm is not { } pmId) return Reject(r, ReasonCodes.NothingOpen, target, "open_pm=none", "open_pm>=1");
                return Accept(r, async txnNo =>
                {
                    await c.ExecuteAsync(Q("UPDATE eqp.pm_schedules SET done_at = @at WHERE pm_id = @pmId", new { at, pmId }));
                    await BackToWork(ScheduledDown, txnNo);
                });
            }
            default:
                throw new InvalidOperationException($"TryValidate admits only ReportKinds.All; got '{r.Kind}'.");
        }
    }

    async Task<TxnVerdict> ToolChangedAsync(NpgsqlConnection c, NpgsqlTransaction tx, short equipmentId, EquipmentReport r, CancellationToken ct)
    {
        CommandDefinition Q(string sql, object? args = null) => new(sql, args, tx, cancellationToken: ct);
        var at = r.FactoryTs;
        var target = $"tool:{r.ToolCode}";
        if (!await c.ExecuteScalarAsync<bool>(Q(
                "SELECT EXISTS (SELECT 1 FROM mdm.equipment_capabilities WHERE equipment_id = @equipmentId AND op_id = 7 AND valid @> @at::bigint)", new { equipmentId, at })))
            return Reject(r, ReasonCodes.ToolInvalid, $"equipment:{r.EquipmentCode}", "notching=not_qualified", "notching=qualified");
        var newTool = await c.ExecuteScalarAsync<int?>(Q("SELECT tool_id FROM eqp.tools WHERE tool_code = @code", new { code = r.ToolCode }));
        if (newTool is not { } toolId) return Reject(r, ReasonCodes.ToolInvalid, target, "tool=unknown", "tool=registered");
        var mounted = await c.QuerySingleOrDefaultAsync<(long ChangeId, int ToolId, long ChangedAt)?>(Q(
            "SELECT change_id, tool_id, changed_at FROM eqp.tool_changes WHERE equipment_id = @equipmentId AND removed_at IS NULL", new { equipmentId }));
        // Both dies, ascending id, in one statement; their states are read again afterwards, in a new statement.
        var ids = new[] { toolId }.Concat(mounted is { } m0 ? [m0.ToolId] : []).Distinct().Order().ToArray();
        await c.ExecuteAsync(Q("SELECT 1 FROM eqp.tools WHERE tool_id = ANY (@ids) ORDER BY tool_id FOR NO KEY UPDATE", new { ids }));
        var status = await c.ExecuteScalarAsync<string>(Q("SELECT status FROM eqp.tools WHERE tool_id = @toolId", new { toolId }));
        if (status != "stock") return Reject(r, ReasonCodes.ToolInvalid, target, $"status={status}", "status=stock");
        // Taking a die off in the second it went on would end its mount where it began (ck_tool_changes_range): a decision, not a 500.
        if (mounted is { } old && old.ChangedAt >= at) return Reject(r, ReasonCodes.TimeOrder, target, $"factory_ts={at};mounted_at={old.ChangedAt}", $"factory_ts>{old.ChangedAt}");

        var burr = r.FirstArticleBurrUm!.Value;
        return Accept(r, async _ =>
        {
            if (mounted is { } off)
            {
                await c.ExecuteAsync(Q("UPDATE eqp.tool_changes SET removed_at = @at WHERE change_id = @id", new { at, id = off.ChangeId }));
                await c.ExecuteAsync(Q("UPDATE eqp.tools SET status = 'retired' WHERE tool_id = @id", new { id = off.ToolId }));
            }
            await c.ExecuteAsync(Q("UPDATE eqp.tools SET status = 'mounted' WHERE tool_id = @toolId", new { toolId }));
            await c.ExecuteAsync(Q("""
                INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code) VALUES (@equipmentId, @toolId, @at, @actor, @reason);
                INSERT INTO qual.first_article_results (equipment_id, tool_id, measured_at, burr_um, result, actor) VALUES (@equipmentId, @toolId, @at, @burr, @result, @actor);
                """, new { equipmentId, toolId, at, actor = r.EquipmentCode, reason = r.Code ?? ToolPm, burr, result = burr <= BurrUslUm ? "PASS" : "FAIL" }));
        });
    }

    static TxnVerdict Accept(EquipmentReport r, Func<long, Task> write) => new(TxnAnswers.Report(r.TxnId, []), TxnDecision.Accept, write);

    static TxnVerdict Reject(EquipmentReport r, string code, string target, string observed, string expected) =>
        new(TxnAnswers.Report(r.TxnId, [new Reason(code, target, observed, expected)]), TxnDecision.Reject, _ => Task.CompletedTask);
}
