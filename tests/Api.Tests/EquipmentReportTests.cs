using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// Task 8: equipment events that are not runs (J9, J22). Alarms go to eqp.alarms and move the state to unscheduled_down and back to standby; a PM is
/// scheduled_down and closes the earliest open schedule; a die change retires the old die, mounts the new one and records its first article (burr ≤ 8 µm PASS).
/// Every state change writes one eqp.state_events row with the report's transaction.
/// </summary>
public class EquipmentReportTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    const string State = "SELECT s.status || '|' || s.since_at FROM eqp.equipment_states s JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = @eq";
    const string Events = """
        SELECT s.status || '|' || s.at || '|' || coalesce(s.reason_code, 'none') || '|' || t.txn_id
        FROM eqp.state_events s JOIN mdm.equipment e USING (equipment_id) JOIN audit.txn_log t ON t.txn_no = s.txn_no WHERE e.equipment_code = @eq ORDER BY s.event_id
        """;

    [Fact]
    public async Task Alarm_raise_and_clear_write_alarm_and_state_events()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-H", "T-00001", 9, 24);
        const string Eq = "HIPOT-1";

        var (raised, json) = await p.ReportAsync(Eq, ReportKinds.AlarmRaised, "TRAY_JAM", 500);
        Assert.Equal(TxnDecision.Accept, raised.Decision);
        // the alarm with the table's priority for a single machine (config/line1.json alarms), open; the machine is down from that second
        Assert.Equal("TRAY_JAM|2|500|none|none", await p.Sql<string>("""
            SELECT a.alarm_code || '|' || a.priority || '|' || a.raised_at || '|' || coalesce(a.acked_at::text, 'none') || '|' || coalesce(a.cleared_at::text, 'none')
            FROM eqp.alarms a JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'HIPOT-1'
            """));
        Assert.Equal("unscheduled_down|500", await p.Sql<string>(State, new { eq = Eq }));
        Assert.Equal(new[] { "unscheduled_down|500|DOWN-BRK|HIPOT-1:000001" }, await p.Rows<string>(Events, new { eq = Eq }));
        Assert.Equal("EquipmentReport|EQP|HIPOT-1", await p.Sql<string>("SELECT txn_kind || '|' || source_kind || '|' || unit_ref FROM audit.txn_log WHERE txn_id = 'HIPOT-1:000001'"));
        // the same number again: the stored bytes, nothing written twice
        var again = new EquipmentReport("HIPOT-1:000001", Eq, 1, ReportKinds.AlarmRaised, "TRAY_JAM", 500);
        Assert.Equal(json, Line1.Decided(await p.Mes.ReportAsync(again, Ct)));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM eqp.alarms"));

        // a Track-in now meets a machine that is down
        Assert.Contains(ReasonCodes.EquipmentState, (await p.InAsync(Eq, "LOT-H", 9, 510)).Reasons.Select(r => r.Code));
        // a second alarm while down: a second alarm row, no state change
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.AlarmRaised, "VISION_FAIL", 520)).Body.Decision);
        Assert.Single(await p.Rows<string>(Events, new { eq = Eq }));

        // clearing one of two open alarms keeps the machine down; clearing the last returns it to standby
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.AlarmCleared, "TRAY_JAM", 600)).Body.Decision);
        Assert.Equal("unscheduled_down|500", await p.Sql<string>(State, new { eq = Eq }));
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.AlarmCleared, "VISION_FAIL", 700)).Body.Decision);
        Assert.Equal(new[] { "TRAY_JAM|600", "VISION_FAIL|700" }, await p.Rows<string>("SELECT alarm_code || '|' || cleared_at FROM eqp.alarms ORDER BY alarm_id"));
        Assert.Equal("standby|700", await p.Sql<string>(State, new { eq = Eq }));
        Assert.Equal(new[] { "unscheduled_down|500|DOWN-BRK|HIPOT-1:000001", "standby|700|none|HIPOT-1:000005" }, await p.Rows<string>(Events, new { eq = Eq }));

        // a clear with nothing open, and a clear before the alarm began, are refused and change nothing
        Assert.Equal(ReasonCodes.NothingOpen, Assert.Single((await p.ReportAsync(Eq, ReportKinds.AlarmCleared, "TRAY_JAM", 800)).Body.Reasons).Code);
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.AlarmRaised, "TRAY_JAM", 900)).Body.Decision);
        Assert.Equal(ReasonCodes.TimeOrder, Assert.Single((await p.ReportAsync(Eq, ReportKinds.AlarmCleared, "TRAY_JAM", 899)).Body.Reasons).Code);
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.AlarmCleared, "TRAY_JAM", 950)).Body.Decision);
        // an alarm code the table does not list for this type of machine is malformed (400 over HTTP), and a crane has its own table
        Assert.IsType<TxnOutcome.Invalid>(await p.Mes.ReportAsync(new EquipmentReport("HIPOT-1:000099", Eq, 99, ReportKinds.AlarmRaised, "WEB_BREAK", 960), Ct));
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Logistics.A01, ReportKinds.AlarmRaised, "FORK_JAM", 960)).Body.Decision);
        Assert.Equal("unscheduled_down|960", await p.Sql<string>(State, new { eq = Logistics.A01 }));

        // the machine is back: the Track-in is allowed
        Assert.Equal(HandshakeDecision.Allow, (await p.InAsync(Eq, "LOT-H", 9, 1000)).Decision);
    }

    [Fact]
    public async Task Pm_done_closes_earliest_due()
    {
        await using var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-H", "T-00001", 9, 24);
        const string Eq = "HIPOT-1";
        // line 1 plans HIPOT-1's PMs at 345,600, 1,209,600 and 2,073,600 s; one more is overdue from 300,000
        await p.Exec("INSERT INTO eqp.pm_schedules (equipment_id, due_at) SELECT equipment_id, 300000 FROM mdm.equipment WHERE equipment_code = 'HIPOT-1'");
        const string Schedules = "SELECT p.due_at || '|' || coalesce(p.done_at::text, 'open') FROM eqp.pm_schedules p JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = 'HIPOT-1' ORDER BY p.due_at";

        Assert.Contains(ReasonCodes.PmDue, (await p.InAsync(Eq, "LOT-H", 9, 345_600)).Reasons.Select(r => r.Code));
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.PmStarted, null, 345_700)).Body.Decision);
        Assert.Equal("scheduled_down|345700", await p.Sql<string>(State, new { eq = Eq }));
        Assert.Contains(ReasonCodes.EquipmentState, (await p.InAsync(Eq, "LOT-H", 9, 345_800)).Reasons.Select(r => r.Code));
        Assert.Equal(TxnDecision.Accept, (await p.ReportAsync(Eq, ReportKinds.PmDone, null, 352_900)).Body.Decision);

        // the earliest open schedule is the one done; the next one is still open and already due, so the Track-in is still refused for PM
        Assert.Equal(new[] { "300000|352900", "345600|open", "1209600|open", "2073600|open" }, await p.Rows<string>(Schedules));
        Assert.Equal("standby|352900", await p.Sql<string>(State, new { eq = Eq }));
        Assert.Contains(ReasonCodes.PmDue, (await p.InAsync(Eq, "LOT-H", 9, 353_000)).Reasons.Select(r => r.Code));

        // a second PM closes that one, and the Track-in passes
        await p.ReportAsync(Eq, ReportKinds.PmStarted, null, 353_100);
        await p.ReportAsync(Eq, ReportKinds.PmDone, null, 360_300);
        Assert.Equal(new[] { "300000|352900", "345600|360300", "1209600|open", "2073600|open" }, await p.Rows<string>(Schedules));
        Assert.Equal(HandshakeDecision.Allow, (await p.InAsync(Eq, "LOT-H", 9, 360_400)).Decision);
        Assert.Equal(new[]
        {
            "scheduled_down|345700|DOWN-PM|HIPOT-1:000002", "standby|352900|none|HIPOT-1:000004",
            "scheduled_down|353100|DOWN-PM|HIPOT-1:000006", "standby|360300|none|HIPOT-1:000007",
        }, await p.Rows<string>(Events, new { eq = Eq }));

        // a PM done with no open schedule left is refused
        await p.Exec("UPDATE eqp.pm_schedules SET done_at = 400000 WHERE done_at IS NULL AND equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'HIPOT-1')");
        Assert.Equal(ReasonCodes.NothingOpen, Assert.Single((await p.ReportAsync(Eq, ReportKinds.PmDone, null, 400_100)).Body.Reasons).Code);
    }

    [Fact]
    public async Task Tool_change_mounts_new_tool_with_first_article()
    {
        await using var p = await Line1.CreateAsync();
        const string Eq = "NOTCH-C1";
        const string Changes = """
            SELECT t.tool_code || '|' || t.status || '|' || c.changed_at || '|' || coalesce(c.removed_at::text, 'open') || '|' || c.reason_code || '|' || c.actor
            FROM eqp.tool_changes c JOIN eqp.tools t USING (tool_id) JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code = @eq ORDER BY c.changed_at
            """;

        var (changed, _) = await p.ReportAsync(Eq, ReportKinds.ToolChanged, null, 1000, tool: "DIE-C1-B", burr: 5.5);
        Assert.Equal(TxnDecision.Accept, changed.Decision);
        // the old die comes off and is retired, the new one is mounted from that second; its first article passes (5.5 µm ≤ 8 µm)
        Assert.Equal(new[] { "DIE-C1-A|retired|-1800000|1000|TOOL-PM|seed-author", "DIE-C1-B|mounted|1000|open|TOOL-PM|NOTCH-C1" }, await p.Rows<string>(Changes, new { eq = Eq }));
        Assert.Equal("NOTCH-C1|DIE-C1-B|1000|5.5|PASS|NOTCH-C1", await p.Sql<string>("""
            SELECT e.equipment_code || '|' || t.tool_code || '|' || f.measured_at || '|' || f.burr_um || '|' || f.result || '|' || f.actor
            FROM qual.first_article_results f JOIN mdm.equipment e USING (equipment_id) JOIN eqp.tools t USING (tool_id)
            """));
        Assert.Equal("NOTCH-C1", await p.Sql<string>("SELECT unit_ref FROM audit.txn_log WHERE txn_id = 'NOTCH-C1:000001'"));

        // notching goes on with the new die; the old one is refused (it is no longer mounted)
        await p.RollLotAt("SLIT-C-000001", 4, 7, 3000);
        Assert.Equal(HandshakeDecision.Reject, (await p.InAsync(Eq, "LOT-COIL-C-000001", 7, 1100, tool: "DIE-C1-A", inputs: ["SLIT-C-000001"], newUnit: "COIL-C-000001")).Decision);
        Assert.Equal(HandshakeDecision.Allow, (await p.InAsync(Eq, "LOT-COIL-C-000001", 7, 1200, tool: "DIE-C1-B", inputs: ["SLIT-C-000001"], newUnit: "COIL-C-000001")).Decision);

        // on the limit is a pass, above it a fail (recorded; M1 does not stop the machine for it)
        await p.ReportAsync("NOTCH-C2", ReportKinds.ToolChanged, "TOOL-BRK", 1000, tool: "DIE-C2-B", burr: 8.0);
        await p.ReportAsync("NOTCH-A1", ReportKinds.ToolChanged, null, 1000, tool: "DIE-A1-B", burr: 8.01);
        Assert.Equal(new[] { "DIE-C1-B|PASS", "DIE-C2-B|PASS", "DIE-A1-B|FAIL" }, await p.Rows<string>(
            "SELECT t.tool_code || '|' || f.result FROM qual.first_article_results f JOIN eqp.tools t USING (tool_id) ORDER BY f.fa_id"));
        Assert.Equal("TOOL-BRK", await p.Sql<string>("SELECT c.reason_code FROM eqp.tool_changes c JOIN eqp.tools t USING (tool_id) WHERE t.tool_code = 'DIE-C2-B'"));

        // a retired die, a die mounted on another notcher and an unknown die cannot be mounted; nothing changes
        foreach (var die in new[] { "DIE-C1-A", "DIE-A2-A", "DIE-X9-Z" })
            Assert.Equal(ReasonCodes.ToolInvalid, Assert.Single((await p.ReportAsync(Eq, ReportKinds.ToolChanged, null, 2000, tool: die, burr: 5)).Body.Reasons).Code);
        // a change in the second the current die was mounted would end its mount where it began
        Assert.Equal(ReasonCodes.TimeOrder, Assert.Single((await p.ReportAsync(Eq, ReportKinds.ToolChanged, null, 1000, tool: "DIE-C1-C", burr: 5)).Body.Reasons).Code);
        Assert.Equal(2, (await p.Rows<string>(Changes, new { eq = Eq })).Count);
        // a die change without the die or its first article is malformed
        Assert.IsType<TxnOutcome.Invalid>(await p.Mes.ReportAsync(new EquipmentReport("NOTCH-C1:000099", Eq, 99, ReportKinds.ToolChanged, null, 3000, "DIE-C1-C", null), Ct));
        Assert.IsType<TxnOutcome.Invalid>(await p.Mes.ReportAsync(new EquipmentReport("NOTCH-C1:000098", Eq, 98, ReportKinds.ToolChanged, null, 3000, null, 5), Ct));
    }
}
