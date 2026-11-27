using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Plant.Api.Ops;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// GET /api/v1/ops/rejects (작업 거부 설명): Track-in refusals per machine and reason with the machine's PM and die now. Every number is a count or a time these
/// tests insert, so each assertion is exact.
/// </summary>
public class RejectSummaryTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The newest ledger second is 100,000 (as of). FILL-1: PM_DUE at 1,000 and 2,000, PM done at 2,500, next PM due at 110,000 (2.8 h away: soon).
    /// NOTCH-C1: TOOL_LIMIT at 90,000 and no die change since (blocked); its die DIE-C1-A has used 1,990,000 of 2,000,000 strokes. STK-3: HOLD at 95,000, then a
    /// Track-in allowed at 96,000 (cleared).
    /// </summary>
    const string Seed = """
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
        SELECT 'SYS-REJ-' || at, 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', at FROM unnest(ARRAY[1000, 2000, 90000, 95000, 96000, 100000]) at;
        INSERT INTO audit.track_in_decisions (decision_code, txn_no, equipment_id, op_id, factory_at, result, primary_code, failed_mask, rule_version, inputs_json)
        SELECT 'D-' || lpad(x.at::text, 6, '0'), t.txn_no, e.equipment_id, x.op, x.at, x.result, x.code, 0, 'test', '{}'
        FROM (VALUES ('FILL-1', 12::smallint, 1000, 'REJECT', 'PM_DUE'), ('FILL-1', 12::smallint, 2000, 'REJECT', 'PM_DUE'), ('NOTCH-C1', 7::smallint, 90000, 'REJECT', 'TOOL_LIMIT'),
                     ('STK-3', 10::smallint, 95000, 'REJECT', 'HOLD'), ('STK-3', 10::smallint, 96000, 'OK', NULL)) x (eq, op, at, result, code)
        JOIN mdm.equipment e ON e.equipment_code = x.eq JOIN audit.txn_log t ON t.txn_id = 'SYS-REJ-' || x.at;
        INSERT INTO eqp.pm_schedules (equipment_id, due_at, done_at)
        SELECT equipment_id, x.due, x.done FROM mdm.equipment, (VALUES (500, 2500), (110000, NULL)) x (due, done) WHERE equipment_code = 'FILL-1';
        INSERT INTO eqp.tools (tool_code, tool_type, strokes_used) VALUES ('DIE-C1-A', 'notching_die', 1990000);
        UPDATE eqp.tools SET status = 'mounted';
        INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code)
        SELECT e.equipment_id, t.tool_id, 0, 'seed', 'TOOL-PM' FROM mdm.equipment e, eqp.tools t WHERE e.equipment_code = 'NOTCH-C1' AND t.tool_code = 'DIE-C1-A';
        INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
        SELECT 7, 'tool_strokes', 1, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
        INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id)
        SELECT 7, 'tool_strokes', 2000000, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
        INSERT INTO mdm.control_plan_links (plan_id, equipment_id, tool_id, valid_from, change_request_id)
        SELECT p.plan_id, e.equipment_id, t.tool_id, s.effective_at, s.change_request_id
        FROM mdm.control_plans p, mdm.master_change_requests s, mdm.equipment e, eqp.tools t
        WHERE s.object_type = 'seed' AND e.equipment_code = 'NOTCH-C1' AND t.tool_code = 'DIE-C1-A';
        """;

    [Fact]
    public async Task Counts_rejects_per_machine_and_reason_with_pm_and_die_state()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Machine(c, "FILL-1", "single", 1, 12);
            await TiLine.Machine(c, "NOTCH-C1", "roll", 1, 7);
            await c.ExecuteAsync(Seed);
        });
        using var client = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly"))).CreateClient();
        var a = (await client.GetFromJsonAsync<RejectSummary>("/api/v1/ops/rejects", Ct))!;

        Assert.Equal((100000L, 4L, 2L, 3), (a.AsOf, a.Total, a.Recent, a.Equipment));
        Assert.Equal(["PM_DUE:정비 시기 지남:2:0", "HOLD:lot Hold:1:1", "TOOL_LIMIT:금형 수명 한도:1:1"], a.Reasons.Select(r => $"{r.Code}:{r.LabelKo}:{r.Count}:{r.Recent}"));
        Assert.Equal(["NOTCH-C1", "FILL-1", "STK-3"], a.Rows.Select(r => r.Equipment));
        Assert.Equal([1, 2, 3], a.Rows.Select(r => r.Rank));

        var notch = a.Rows[0];
        Assert.Equal(("TOOL_LIMIT", "blocked", false, 1L, 1L, 90000L), (notch.Reason, notch.Attention, notch.Cleared, notch.Count, notch.Recent, notch.LastAt));
        Assert.Equal(("DIE-C1-A", 1990000L, 2000000L, 10000L, 99.5), (notch.Tool, notch.ToolStrokes!.Value, notch.ToolLimit!.Value, notch.ToolRemaining!.Value, notch.ToolUsedPercent!.Value));

        var fill = a.Rows[1];
        Assert.Equal(("PM_DUE", "soon", true, 2L, 0L, 1000L, 2000L), (fill.Reason, fill.Attention, fill.Cleared, fill.Count, fill.Recent, fill.FirstAt, fill.LastAt));
        Assert.Equal((110000L, 2.8, 2500L), (fill.NextPmDueAt!.Value, fill.HoursToPm!.Value, fill.LastPmDoneAt!.Value));
        Assert.Null(fill.Tool);

        var stk = a.Rows[2];
        Assert.Equal(("HOLD", "cleared", true), (stk.Reason, stk.Attention, stk.Cleared));

        Assert.Contains("설비 3대에서 4건", a.Summary);
        Assert.Contains("NOTCH-C1(금형 수명 한도)", a.Summary);
        Assert.Contains("FILL-1(2.8시간 뒤)", a.Summary);
        Assert.Contains("DIE-C1-A(한도의 99.5%, 남은 타수 10,000)", a.Summary);
        Assert.StartsWith("-- @since = 13600", a.Sql);
    }

    [Fact]
    public void Says_plainly_when_nothing_is_blocked_or_there_are_no_rejects()
    {
        Assert.Contains("Track-in 거부가 없습니다", RejectEndpoints.Build(100, [], "").Summary);
        RejectEndpoints.Row[] rows = [new("FILL-1", "P12", "PM_DUE", 2, 0, 2, 1000, 2000, "productive", 0, 300000, 2500, null, 2100, null, null, null)];
        var a = RejectEndpoints.Build(100000, rows, "");
        Assert.Equal("cleared", Assert.Single(a.Rows).Attention);
        Assert.Contains("지금 이 사유로 막혀 있는 설비는 없습니다", a.Summary);
        Assert.Contains("최근 24시간에는 거부가 없습니다", a.Summary);
        Assert.Contains("FILL-1(55.6시간 뒤)", a.Summary);
    }
}
