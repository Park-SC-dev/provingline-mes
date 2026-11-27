using Dapper;
using Npgsql;

namespace Db.Tests;

/// <summary>
/// Migration 0004: the ui views and functions, mdm.spec_as_of and ops.shift_of. ui.why_blocked is the SQL side of the twelve Track-in
/// conditions of the Track-in rule set; a later test compares it with the C# evaluator, so here the order, the codes and the M1 rewrites
/// (Hold through qual.active_holds, TOOL_LIMIT through the control plan link, new-lot Track-ins) are pinned.
/// </summary>
public class ViewTests
{
    static readonly string[] Codes =
        ["STEP_MISMATCH", "HOLD", "EQP_HOLD", "MAX_TIME", "NOT_QUALIFIED", "NO_RECIPE", "BOM_MISMATCH", "CARRIER_INVALID", "QTY_MISMATCH", "TOOL_LIMIT", "PM_DUE", "MIN_TIME"];

    sealed record Row(short RankNo, string Code, string ConditionKo, bool? Ok, string? Detail);

    static async Task<(TestDb db, NpgsqlConnection c, M1LineIds ids)> Line()
    {
        var db = await TestDb.CreateAsync();
        var c = await db.OpenAsync();
        return (db, c, await M1Line.BuildAsync(c));
    }

    static async Task<Dictionary<string, Row>> WhyBlocked(NpgsqlConnection c, string? lot, string equipment, long at = 5000, long[]? inputs = null, short? op = null, string? carrier = null, NpgsqlTransaction? tx = null)
    {
        var rows = (await c.QueryAsync<Row>(
            "SELECT rank_no AS RankNo, code AS Code, condition_ko AS ConditionKo, ok AS Ok, detail AS Detail FROM ui.why_blocked(@lot, @at, @equipment, @inputs, @op, @carrier)",
            new { lot, at, equipment, inputs, op, carrier }, tx)).ToList();
        Assert.Equal(Enumerable.Range(1, 12).Select(i => (short)i), rows.Select(r => r.RankNo));
        Assert.Equal(Codes, rows.Select(r => r.Code));
        return rows.ToDictionary(r => r.Code);
    }

    /// <summary>Only the named conditions block; every other row passes or does not apply.</summary>
    static void OnlyBlocked(Dictionary<string, Row> rows, params string[] blocked)
    {
        foreach (var r in rows.Values)
            Assert.True(blocked.Contains(r.Code) ? r.Ok == false : r.Ok != false, $"{r.Code} ok={r.Ok?.ToString() ?? "null"} detail={r.Detail}");
    }

    static async Task Hold(NpgsqlConnection c, NpgsqlTransaction tx, string scope, long? unit = null, long? lot = null, string? equipment = null)
    {
        var txn = await c.ExecuteScalarAsync<long>(
            "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) VALUES ('SYS-Hold-' || gen_random_uuid(), 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 't', 'system', 'Q1', 0) RETURNING txn_no",
            transaction: tx);
        await c.ExecuteAsync("""
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, lot_id, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
            VALUES ('quality', @scope, @unit, @lot, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @equipment), 'Q1', 't', 1, @txn)
            """, new { scope, unit, lot, equipment, txn }, tx);
    }

    // ───────────── ui.why_blocked ─────────────

    [Fact]
    public async Task Why_blocked_returns_twelve_ranked_rows()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        // LOT-A waits for P20 on STK-3: qualified, recipe in force, two stacks bound and two counted, no tool, no PM, no time window.
        var rows = await WhyBlocked(c, "LOT-A", "STK-3");
        Assert.Equal(["공정 순서", "제품 Hold", "설비 Hold", "최대 시간", "설비 자격", "레시피 버전", "투입 자재", "캐리어 유효성", "수량 일치", "금형 타수", "PM 도래", "최소 시간"],
            rows.Values.OrderBy(r => r.RankNo).Select(r => r.ConditionKo));
        OnlyBlocked(rows);
        Assert.Null(rows["BOM_MISMATCH"].Ok);  // no BOM for P20
        Assert.Null(rows["TOOL_LIMIT"].Ok);    // not notching
        Assert.Equal(true, rows["QTY_MISMATCH"].Ok);

        // Every row is evaluated, none stops the others: four problems at once give four false rows.
        await using var tx = await c.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await c.ExecuteAsync("UPDATE wip.lots SET qty = 3 WHERE lot_code = 'LOT-A'", transaction: tx);
        await c.ExecuteAsync("UPDATE wip.carriers SET is_usable = false WHERE carrier_code = 'T-0001'", transaction: tx);
        await c.ExecuteAsync("INSERT INTO eqp.pm_schedules (equipment_id, due_at) SELECT equipment_id, 4000 FROM mdm.equipment WHERE equipment_code = 'STK-3'", transaction: tx);
        OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-01", tx: tx), "QTY_MISMATCH", "CARRIER_INVALID");
        OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-3", tx: tx), "QTY_MISMATCH", "CARRIER_INVALID", "PM_DUE");
        OnlyBlocked(await WhyBlocked(c, "LOT-A", "NOT-C1", tx: tx), "QTY_MISMATCH", "CARRIER_INVALID", "NOT_QUALIFIED"); // a notcher has no P20 capability
        await tx.RollbackAsync(TestContext.Current.CancellationToken);

        // The request's operation, when given, must be the lot's next one.
        OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-3", op: 10), "STEP_MISMATCH");
        OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-3", op: 20));

        // A running lot is not waiting for this step: ALREADY_RUNNING is the evaluator's lead code, and the step condition fails as well (Task 3 review).
        var running = await WhyBlocked(c, "LOT-B", "STK-01");
        Assert.False(running["STEP_MISMATCH"].Ok);
        Assert.Contains("running", running["STEP_MISMATCH"].Detail);

        // A lot code that does not exist is the out-of-condition answer NO_LOT, one row.
        var none = (await c.QueryAsync<Row>("SELECT rank_no AS RankNo, code AS Code, condition_ko AS ConditionKo, ok AS Ok, detail AS Detail FROM ui.why_blocked('LOT-NONE', 5000, 'STK-3')")).ToList();
        Assert.Equal("NO_LOT", Assert.Single(none).Code);
    }

    [Fact]
    public async Task Why_blocked_hold_rows_come_from_active_holds()
    {
        var (db, c, ids) = await Line();
        await using var __ = db; await using var ___ = c;
        var material = await M1Line.Id(c, "MAT-0005");
        foreach (var (scope, unit, lot, equipment, blocked) in new (string, long?, long?, string?, string)[]
                 {
                     ("unit", ids.Stack2, null, null, "HOLD"),       // one stack bound in the tray
                     ("lot", null, ids.LotA, null, "HOLD"),          // the tray lot
                     ("unit", material, null, null, "HOLD"),         // a declared input
                     ("equipment", null, null, "STK-3", "EQP_HOLD"), // the equipment
                 })
        {
            await using var tx = await c.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await Hold(c, tx, scope, unit, lot, equipment);
            OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-3", inputs: [material], tx: tx), blocked);
            await tx.RollbackAsync(TestContext.Current.CancellationToken);
        }
        // A hold on something else, or a released one, blocks nothing.
        await using (var tx = await c.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await Hold(c, tx, "unit", ids.Stack1);
            await c.ExecuteAsync("UPDATE qual.holds SET status = 'released', released_by = 'q', released_role = 'quality', released_at = 2, released_txn_no = placed_txn_no", transaction: tx);
            await Hold(c, tx, "equipment", equipment: "STK-01");
            OnlyBlocked(await WhyBlocked(c, "LOT-A", "STK-3", inputs: [material], tx: tx));
            await tx.RollbackAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Why_blocked_evaluates_new_lot_trackins()
    {
        var (db, c, ids) = await Line();
        await using var __ = db; await using var ___ = c;

        // P07 makes a new coil lot (J18): no lot yet, the operation and inputs come from the request. The mounted tool's limit is the
        // usl of the tool_strokes spec reached through the link (S11), and a coil adds 30,000 strokes.
        var slitRoll = await M1Line.Unit(c, "SLIT-0001", 4);
        await c.ExecuteAsync("UPDATE eqp.tools SET strokes_used = 1970001 WHERE tool_code = 'DIE-C1'");
        var p07 = await WhyBlocked(c, null, "NOT-C1", inputs: [slitRoll], op: 7);
        OnlyBlocked(p07, "TOOL_LIMIT");
        Assert.Null(p07["CARRIER_INVALID"].Ok);
        Assert.Null(p07["QTY_MISMATCH"].Ok);
        await c.ExecuteAsync("UPDATE eqp.tools SET strokes_used = 1970000 WHERE tool_code = 'DIE-C1'");
        Assert.Equal(true, (await WhyBlocked(c, null, "NOT-C1", inputs: [slitRoll], op: 7))["TOOL_LIMIT"].Ok); // 1,970,000 + 30,000 = 2,000,000 is allowed

        // NOT-C2's tool has no link, so there is no limit to compare with: the condition is skipped and does not block (the F1 path, A1).
        await c.ExecuteAsync("UPDATE eqp.tools SET strokes_used = 3260000 WHERE tool_code = 'DIE-C2'");
        var noLink = await WhyBlocked(c, null, "NOT-C2", inputs: [slitRoll], op: 7);
        OnlyBlocked(noLink);
        Assert.Equal(true, noLink["TOOL_LIMIT"].Ok);
        Assert.Contains("연결 없음", noLink["TOOL_LIMIT"].Detail);

        // No tool mounted: TOOL_LIMIT does not apply here (the evaluator answers CHECK_FAILED, Task 5).
        await c.ExecuteAsync("UPDATE eqp.tool_changes SET removed_at = 4000 WHERE tool_id = (SELECT tool_id FROM eqp.tools WHERE tool_code = 'DIE-C2')");
        Assert.Null((await WhyBlocked(c, null, "NOT-C2", inputs: [slitRoll], op: 7))["TOOL_LIMIT"].Ok);

        // P08 makes a new tray lot on an empty tray. Its BOM needs a separator lot among the declared inputs.
        await c.ExecuteAsync("""
            INSERT INTO mdm.materials (material_code, material_kind, uom) VALUES ('SEP-01', 'separator', 'm');
            INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at) SELECT u.unit_id, m.material_id, 'SUP-1', 0 FROM wip.units u, mdm.materials m WHERE u.unit_code = 'MAT-0001' AND m.material_code = 'SEP-01';
            INSERT INTO mdm.boms (product_id, op_id, material_id, qty_per, valid_from, change_request_id)
              SELECT 1, 8, m.material_id, 1, s.effective_at, s.change_request_id FROM mdm.materials m, mdm.master_change_requests s WHERE m.material_code = 'SEP-01' AND s.object_type = 'seed';
            """);
        var separator = await M1Line.Id(c, "MAT-0001");
        var p08 = await WhyBlocked(c, null, "STK-3", inputs: [ids.CoilC, ids.CoilA], op: 8, carrier: "T-0003");
        OnlyBlocked(p08, "BOM_MISMATCH");
        Assert.Equal(true, p08["CARRIER_INVALID"].Ok);
        OnlyBlocked(await WhyBlocked(c, null, "STK-3", inputs: [ids.CoilC, ids.CoilA, separator], op: 8, carrier: "T-0003"));
        Assert.Null((await WhyBlocked(c, null, "STK-3", inputs: null, op: 8, carrier: "T-0003"))["BOM_MISMATCH"].Ok); // inputs not scanned yet

        // The new tray: an unusable or unknown tray is refused; a held input coil is a product Hold.
        await using (var tx = await c.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await c.ExecuteAsync("UPDATE wip.carriers SET is_usable = false WHERE carrier_code = 'T-0003'", transaction: tx);
            await Hold(c, tx, "unit", ids.CoilA);
            OnlyBlocked(await WhyBlocked(c, null, "STK-3", inputs: [ids.CoilC, ids.CoilA, separator], op: 8, carrier: "T-0003", tx: tx), "HOLD", "CARRIER_INVALID");
            await tx.RollbackAsync(TestContext.Current.CancellationToken);
        }
        OnlyBlocked(await WhyBlocked(c, null, "STK-3", inputs: [ids.CoilC, ids.CoilA, separator], op: 8, carrier: "T-9999"), "CARRIER_INVALID");

        // Only P01, P03, P07 and P08 make a lot at Track-in (J18). Any other operation without a lot is out of step.
        OnlyBlocked(await WhyBlocked(c, null, "STK-3", op: 10), "STEP_MISMATCH");
        var e = Assert.IsType<PostgresException>(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync("SELECT * FROM ui.why_blocked(NULL, 5000, 'STK-3')")));
        Assert.Equal("22023", e.SqlState);
    }

    [Fact]
    public async Task Why_blocked_measures_p03_time_from_the_tank_transfer()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        // P03 waits 2 to 12 hours after the slurry left for the tank (process-units 5장). P02 has no Track-out, so the clock is the vessel transfer.
        await c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type, pole) VALUES ('MIX-C1','batch','C'), ('TANK-C1','batch','C'), ('COAT-C1','roll','C');
            INSERT INTO eqp.equipment_states (equipment_id, since_at) SELECT equipment_id, 0 FROM mdm.equipment WHERE equipment_code IN ('MIX-C1','TANK-C1','COAT-C1');
            INSERT INTO mdm.route_steps (route_id, step_no, op_id, wait_from_op_id, min_wait_s, max_wait_s) VALUES (2, 3, 3, 2, 7200, 43200);
            """);
        var batch = await M1Line.Unit(c, "BATCH-C-0001", 2);
        var txn = await M1Line.Txn(c, "TrackOut");
        await c.ExecuteAsync("""
            INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no)
            SELECT @batch, f.equipment_id, t.equipment_id, 10000, 3000, @txn FROM mdm.equipment f, mdm.equipment t WHERE f.equipment_code = 'MIX-C1' AND t.equipment_code = 'TANK-C1'
            """, new { batch, txn });
        Task<Dictionary<string, Row>> At(long at) => WhyBlocked(c, null, "COAT-C1", at, [batch], 3);
        Assert.False((await At(17199))["MIN_TIME"].Ok);
        Assert.True((await At(17200))["MIN_TIME"].Ok);
        Assert.True((await At(53200))["MAX_TIME"].Ok);
        Assert.False((await At(53201))["MAX_TIME"].Ok);
    }

    // ───────────── time functions ─────────────

    [Theory]
    [InlineData(0L, "A")]
    [InlineData(43_199L, "A")]
    [InlineData(43_200L, "B")]
    [InlineData(86_399L, "B")]
    [InlineData(86_400L, "A")]
    [InlineData(-1L, "B")]
    public async Task Shift_boundaries(long at, string shift)
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        Assert.Equal(shift, await c.ExecuteScalarAsync<string>("SELECT ops.shift_of(@at)", new { at }));
    }

    [Fact]
    public async Task Spec_as_of_returns_old_value_before_new_version()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        var v1 = await c.ExecuteScalarAsync<int>("SELECT spec_limit_id FROM mdm.spec_limits WHERE op_id = 10 AND characteristic = 'weld_time_ms'");
        await M1Line.TightenWeldSpecAsync(c, at: 1000, usl: 1.5);
        const string AsOf = "SELECT spec_limit_id AS Id, usl AS Usl FROM mdm.spec_as_of(10::smallint, 'weld_time_ms', @at)";
        var before = await c.QuerySingleAsync<(int Id, double Usl)>(AsOf, new { at = 999L });
        var after = await c.QuerySingleAsync<(int Id, double Usl)>(AsOf, new { at = 1000L });
        Assert.Equal((v1, 2.0), before);
        Assert.NotEqual(v1, after.Id);
        Assert.Equal(1.5, after.Usl);
        Assert.Empty(await c.QueryAsync<int>("SELECT spec_limit_id FROM mdm.spec_as_of(10::smallint, 'weld_time_ms', -1800001)")); // before the seed version
    }

    [Fact]
    public async Task Wip_as_of_counts_runs_open_at_that_time()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        const string Sql = "SELECT op_code AS Op, runs AS Runs, qty AS Qty FROM ui.wip_as_of(@at)";
        Assert.Equal([("P07", 2L, 60000L)], (await c.QueryAsync<(string Op, long Runs, long Qty)>(Sql, new { at = 150L })).ToArray());
        Assert.Equal([("P08", 1L, 2L)], (await c.QueryAsync<(string Op, long Runs, long Qty)>(Sql, new { at = 1050L })).ToArray());
        Assert.Empty(await c.QueryAsync<(string, long, long)>(Sql, new { at = 2000L }));
        Assert.Equal([("P08", 1L, 24L)], (await c.QueryAsync<(string Op, long Runs, long Qty)>(Sql, new { at = 4000L })).ToArray());
    }

    // ───────────── views ─────────────

    [Fact]
    public async Task Wip_by_step_counts_open_lots_per_operation()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        var rows = (await c.QueryAsync<(string Op, long Lots, long Qty, long Running)>("SELECT op_code, open_lots, qty, running_lots FROM ui.v_wip_by_step")).ToArray();
        Assert.Equal([("P08", 3L, 60024L, 1L), ("P20", 1L, 2L, 0L)], rows); // two coil lots and LOT-B wait or run at P08; LOT-A waits at P20
    }

    [Fact]
    public async Task Equipment_board_labels_status_and_counts_holds_through_active_holds()
    {
        var (db, c, ids) = await Line();
        await using var __ = db; await using var ___ = c;
        const string Sql = "SELECT status AS Status, status_code AS Code, active_runs AS Runs, open_alarms AS Alarms, holds AS Holds FROM ui.v_equipment_board WHERE equipment_code = @code";
        Assert.Equal(("대기", "standby", 1L, 0L, 0L), await c.QuerySingleAsync<(string, string, long, long, long)>(Sql, new { code = "STK-01" }));

        await using var tx = await c.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await c.ExecuteAsync("UPDATE eqp.equipment_states SET status = 'unscheduled_down' WHERE equipment_id = (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'STK-01')", transaction: tx);
        await c.ExecuteAsync("INSERT INTO eqp.alarms (equipment_id, alarm_code, priority, raised_at) SELECT equipment_id, 'TI_TIMEOUT', 2, 10 FROM mdm.equipment WHERE equipment_code = 'STK-01'", transaction: tx);
        await Hold(c, tx, "equipment", equipment: "STK-01");
        await Hold(c, tx, "lot", lot: ids.LotB); // a lot Hold is not an equipment Hold
        Assert.Equal(("고장 정지", "unscheduled_down", 1L, 1L, 1L), await c.QuerySingleAsync<(string, string, long, long, long)>(Sql, new { code = "STK-01" }, tx));
        await tx.RollbackAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Txn_recent_reads_decision_and_first_reason_code()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) VALUES
              ('SYS-T-1', 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{"txnId":"SYS-T-1","decision":"REJECT","reasons":[{"code":"HOLD"},{"code":"MIN_TIME"}]}', 't', 'system', NULL, 5),
              ('SYS-T-2', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 't', 'system', 'Q-TIME', 6)
            """);
        var rows = (await c.QueryAsync<(string Id, string? Decision, string? Code, string? Reason)>("SELECT txn_id, decision, code, reason FROM ui.v_txn_recent ORDER BY txn_no")).ToArray();
        Assert.Equal([("SYS-T-1", "REJECT", "HOLD", null), ("SYS-T-2", null, null, "Q-time 초과")], rows);
    }

    [Fact]
    public async Task Data_dictionary_carries_owner_writers_and_retention()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var row = await c.QuerySingleAsync<(string Why, string Owner, string Writers, string Retention)>(
            "SELECT why, owner_module, writers, retention FROM ui.v_data_dictionary WHERE schema_name = 'wip' AND table_name = 'lots' AND column_name = 'qty'");
        Assert.Equal(("MES", "mes", "데모 전체 보존"), (row.Owner, row.Writers, row.Retention));
        Assert.Contains("현재 수량", row.Why);
        // Every table of the catalog appears (51 in M1, J16; 57 with the six oncall tables of 0007, 59 with the roster tables of 0008, 60 with the AI usage of 0010, 61 with mdm.op_characteristics of 0011, 62 with mdm.grade_bins of 0014, 63 with qual.run_measurements of 0016, 64 with mdm.recipe_parameters of 0022, 70 with the six WMS tables of 0026), partitions do not.
        Assert.Equal(await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.table_catalog"),
            await c.ExecuteScalarAsync<int>("SELECT count(DISTINCT schema_name || '.' || table_name) FROM ui.v_data_dictionary"));
        Assert.Equal(70, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.table_catalog"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ui.v_data_dictionary WHERE owner_module IS NULL"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ui.v_data_dictionary WHERE table_name LIKE 'cell_results_%'"));
    }

    [Fact]
    public async Task Invariant_board_shows_the_latest_result()
    {
        var (db, c, ids) = await Line();
        await using var __ = db; await using var ___ = c;
        await c.ExecuteAsync("SELECT * FROM ops.run_invariants()");
        await c.ExecuteAsync("UPDATE wip.lots SET qty = 1 WHERE lot_id = @lot", new { lot = ids.LotA });
        await c.ExecuteAsync("SELECT * FROM ops.run_invariants()");
        var board = (await c.QueryAsync<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ui.v_invariant_board")).ToDictionary(x => x.Id, x => x.Violations);
        Assert.Equal(45, board.Count);
        Assert.Equal(1, board["INV-Q3"]);
        Assert.Equal(44, board.Values.Count(v => v == 0));
    }

    [Fact]
    public async Task Readonly_role_reads_every_ui_object()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        await c.ExecuteAsync("SET ROLE vgf_readonly");
        foreach (var view in new[] { "ui.v_wip_by_step", "ui.v_equipment_board", "ui.v_invariant_board", "ui.v_txn_recent", "ui.v_data_dictionary" })
            await c.ExecuteAsync($"SELECT * FROM {view} LIMIT 1");
        Assert.Equal(12, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ui.why_blocked('LOT-A', 5000, 'STK-3')"));
        await c.ExecuteAsync("SELECT * FROM ui.wip_as_of(5000)");
        await c.ExecuteAsync("SELECT * FROM mdm.spec_as_of(10::smallint, 'weld_time_ms', 5000)");
        Assert.Equal("A", await c.ExecuteScalarAsync<string>("SELECT ops.shift_of(5000)"));
        // Every ui view and function is granted, not left to the PUBLIC default.
        await c.ExecuteAsync("RESET ROLE");
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM pg_class k JOIN pg_namespace n ON n.oid = k.relnamespace
            WHERE n.nspname = 'ui' AND NOT has_table_privilege('vgf_readonly', k.oid, 'SELECT') AND k.relkind = 'v'
            """));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'ui' AND NOT EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee = 'vgf_readonly'::regrole AND a.privilege_type = 'EXECUTE')
            """));
        Assert.Equal(5, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_class k JOIN pg_namespace n ON n.oid = k.relnamespace WHERE n.nspname = 'ui' AND k.relkind = 'v'"));
    }
}
