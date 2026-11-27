using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Plant.Api.Ops;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>GET /api/v1/floor/equipment/{code}/check (설비 경보 설명): one machine's state stretches, alarms, refusals, Holds and PM, counted from rows these tests insert.</summary>
public class EquipmentCheckTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// As of 100,000. COAT-A1 (anode): productive at 1,000, breakdown at 5,000, standby at 6,000, breakdown again at 90,000 (now). Alarms WEB_BREAK 5,000–6,000 and
    /// TENSION_LOW raised at 90,010, still open. A PM_DUE refusal at 80,000, an equipment Hold at 95,000, PM done at 3,000 and due at 200,000. COAT-A2 is the
    /// other anode coater, standing by; COAT-C1 (cathode) does not count.
    /// </summary>
    const string Seed = """
        UPDATE mdm.equipment SET pole = CASE WHEN equipment_code = 'COAT-C1' THEN 'C' ELSE 'A' END WHERE equipment_code LIKE 'COAT-%';
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
        SELECT 'SYS-EQC-' || at, 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', at FROM unnest(ARRAY[80000, 95000, 100000]) at;
        INSERT INTO eqp.state_events (equipment_id, at, status, reason_code)
        SELECT e.equipment_id, x.at, x.status, x.reason FROM mdm.equipment e,
               (VALUES (1000, 'productive', NULL), (5000, 'unscheduled_down', 'DOWN-BRK'), (6000, 'standby', NULL), (90000, 'unscheduled_down', 'DOWN-BRK')) x (at, status, reason)
        WHERE e.equipment_code = 'COAT-A1';
        UPDATE eqp.equipment_states SET status = 'unscheduled_down', since_at = 90000 WHERE equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'COAT-A1');
        INSERT INTO eqp.alarms (equipment_id, alarm_code, priority, raised_at, cleared_at)
        SELECT equipment_id, x.code, x.p, x.raised, x.cleared FROM mdm.equipment, (VALUES ('WEB_BREAK', 1::smallint, 5000, 6000), ('TENSION_LOW', 2::smallint, 90010, NULL)) x (code, p, raised, cleared)
        WHERE equipment_code = 'COAT-A1';
        INSERT INTO audit.track_in_decisions (decision_code, txn_no, equipment_id, op_id, factory_at, result, primary_code, failed_mask, rule_version, inputs_json)
        SELECT 'D-E80000', t.txn_no, e.equipment_id, 3, 80000, 'REJECT', 'PM_DUE', 0, 'test', '{}' FROM mdm.equipment e, audit.txn_log t
        WHERE e.equipment_code = 'COAT-A1' AND t.txn_id = 'SYS-EQC-80000';
        INSERT INTO qual.holds (hold_kind, scope_kind, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'equipment', 'equipment', e.equipment_id, 'EQ-FAULT', 'test', 95000, t.txn_no FROM mdm.equipment e, audit.txn_log t
        WHERE e.equipment_code = 'COAT-A1' AND t.txn_id = 'SYS-EQC-95000';
        INSERT INTO eqp.pm_schedules (equipment_id, due_at, done_at)
        SELECT equipment_id, x.due, x.done FROM mdm.equipment, (VALUES (2000, 3000), (200000, NULL)) x (due, done) WHERE equipment_code = 'COAT-A1';
        """;

    [Fact]
    public async Task Gathers_state_alarms_rejects_holds_and_pm_with_exact_counts()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            foreach (var m in new[] { "COAT-A1", "COAT-A2", "COAT-C1" }) await TiLine.Machine(c, m, "roll", 1, 3);
            await c.ExecuteAsync(Seed);
        });
        using var client = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly"))).CreateClient();
        var e = (await client.GetFromJsonAsync<EquipmentCheck>("/api/v1/floor/equipment/COAT-A1/check", Ct))!;

        Assert.Equal((100000L, "P03", "A", "unscheduled_down", 90000L, 10000L, "DOWN-BRK"), (e.AsOf, e.OpCode, e.Pole, e.Status, e.Since, e.StateSeconds, e.StateReason));
        Assert.Equal((2L, 11000L), (e.DownCount, e.DownSeconds)); // 1,000 s at 5,000 and the 10,000 s since 90,000
        Assert.Equal(["unscheduled_down:90000:-:10000", "standby:6000:90000:84000", "unscheduled_down:5000:6000:1000", "productive:1000:5000:4000"],
            e.States.Select(s => $"{s.Status}:{s.From}:{(s.To is { } t ? t.ToString() : "-")}:{s.Seconds}"));
        Assert.Equal((1L, 2L), (e.OpenAlarms, e.AlarmsInWindow));
        var open = e.Alarms[0];
        Assert.Equal(("TENSION_LOW", "장력 낮음", true, (long?)null), (open.Code, open.LabelKo, open.WithStop, open.ClearedAt));
        Assert.False(e.Alarms[1].WithStop);
        Assert.Equal((1L, "PM_DUE", "정비 시기 지남"), (e.RejectsInWindow, Assert.Single(e.Rejects).Reason, e.Rejects[0].ReasonKo));
        var hold = Assert.Single(e.Holds);
        Assert.Equal((1L, "COAT-A1", "설비 이상"), (e.ActiveHolds, hold.Target, hold.ReasonKo));
        Assert.Equal((200000L, 3000L, false), (e.NextPmDueAt!.Value, e.LastPmDoneAt!.Value, e.PmOverdue));
        Assert.Equal((1, 1, 0L), (e.SameOpEquipment, e.SameOpAvailable, e.OpWaitingLots));

        Assert.Contains("COAT-A1(P03 코팅·건조)은(는) 공장 2일차 01:00부터 고장 정지 상태이며 지금 2시간 46분째입니다.", e.Summary);
        Assert.Contains("고장 정지가 2번 시작됐고", e.Summary);
        Assert.Contains("TENSION_LOW(장력 낮음, 지금 상태가 시작될 때 함께 올라옴)", e.Summary);
        Assert.Contains("Hold가 1건", e.Summary);
        Assert.Contains("다른 설비 1대 중 1대는 멈춰 있지 않고", e.Summary);
        Assert.StartsWith("-- @id = ", e.Sql);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/floor/equipment/NOPE-1/check", Ct)).StatusCode);
    }

    [Fact]
    public void A_running_machine_with_nothing_on_record_says_so()
    {
        var e = EquipmentCheckEndpoints.Build(100000, "STK-1", "P08", null, "productive", "online", 99000, null, "LOT-1",
            [new("productive", null, 99000)], 0, 0, 0, 0, [], 0, [], 0, [], null, null, 3, 3, 4, "");
        Assert.Equal(1000L, Assert.Single(e.States).Seconds);
        Assert.Contains("시작된 고장 정지는 없습니다", e.Summary);
        Assert.Contains("열린 알람은 없습니다", e.Summary);
        Assert.Contains("눈에 띄는 것이 없습니다", e.Summary);
    }
}
