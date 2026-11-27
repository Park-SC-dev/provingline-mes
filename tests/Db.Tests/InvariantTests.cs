using Dapper;
using Npgsql;

namespace Db.Tests;

/// <summary>
/// A small line that is clean for every invariant and is not empty for most of them (J15: a check that passes on nothing proves nothing).
/// It is mini-line plus two notchers with tools, the tool_strokes plan and links (S11), coils notched on both poles, a tray lot that went
/// through P08 and P10 with two bound stacks, their genealogy and measurements, and a second tray lot that is still running P08 before
/// any stack is bound (J18). Stacks and cells end to end are covered again by Task 7's One_tray_through_every_step test.
/// </summary>
public sealed record M1LineIds(long LotA, long LotB, long CoilC, long CoilA, long Stack1, long Stack2, long RunA08, long RunA10, long RunB08);

public static class M1Line
{
    static int _n;
    static string Next() => Interlocked.Increment(ref _n).ToString();

    public static Task<long> Txn(NpgsqlConnection c, string kind, string? reason = null) => c.ExecuteScalarAsync<long>(
        "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) " +
        "VALUES (@id, @kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', @reason, 0) RETURNING txn_no",
        new { id = $"SYS-T-{kind}-{Next()}", kind, reason });

    public static Task<long> Unit(NpgsqlConnection c, string code, int rank) => c.ExecuteScalarAsync<long>(
        "INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (@code, @rank, 0) RETURNING unit_id", new { code, rank });

    public static Task<long> Id(NpgsqlConnection c, string unitCode) => c.ExecuteScalarAsync<long>("SELECT unit_id FROM wip.units WHERE unit_code = @unitCode", new { unitCode });

    /// <summary>A run that walks the transition table: A, then R and D when it has finished.</summary>
    public static async Task<long> Run(NpgsqlConnection c, long lot, int op, string equipment, string? tool, long trackIn, long? trackOut, int qty, int good)
    {
        var run = await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.step_results (lot_id, op_id, equipment_id, tool_id, recipe_id, qty_in, in_txn_no, track_in_at)
            VALUES (@lot, @op, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @equipment),
                    (SELECT tool_id FROM eqp.tools WHERE tool_code = @tool),
                    (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-' || lpad(@op::text, 2, '0')), @qty, @txn, @trackIn)
            RETURNING run_id
            """, new { lot, op, equipment, tool, qty, txn = await Txn(c, "TrackIn"), trackIn });
        if (trackOut is { } outAt)
        {
            await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @s, start_txn_no = @t WHERE run_id = @run",
                new { run, s = trackIn + 10, t = await Txn(c, "Start") });
            await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @outAt, qty_good = @good, qty_ng = @ng, out_txn_no = @t WHERE run_id = @run",
                new { run, outAt, good, ng = qty - good, t = await Txn(c, "TrackOut") });
        }
        return run;
    }

    public static Task Edge(NpgsqlConnection c, long parent, int parentRank, long child, int childRank, decimal qty, long at) => c.ExecuteAsync(
        "INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at) VALUES (@parent, @child, @parentRank, @childRank, @qty, @at)",
        new { parent, child, parentRank, childRank, qty, at });

    public static async Task<M1LineIds> BuildAsync(NpgsqlConnection c)
    {
        await MiniLine.LoadAsync(c);
        // Master data. NOT-C2 carries a mounted tool without a link: the F1 path (S11) for the why_blocked tests.
        await c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type, pole, slot_count) VALUES ('NOT-C1','roll','C',1), ('NOT-A1','roll','A',1), ('NOT-C2','roll','C',1);
            INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at)
              SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment WHERE equipment_code LIKE 'NOT-%';
            INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
              SELECT e.equipment_id, 7, s.effective_at, s.change_request_id FROM mdm.equipment e, mdm.master_change_requests s
              WHERE e.equipment_code LIKE 'NOT-%' AND s.object_type = 'seed';
            INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
              SELECT 'R-07', 1, 7, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
            INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 7), (1, 2, 8), (1, 3, 10), (1, 4, 20);
            INSERT INTO eqp.tools (tool_code, tool_type) VALUES ('DIE-C1','notch_die'), ('DIE-A1','notch_die'), ('DIE-C2','notch_die');
            UPDATE eqp.tools SET status = 'mounted', strokes_used = 30000;
            INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code)
              SELECT e.equipment_id, t.tool_id, 0, 'seed', 'TOOL-PM' FROM mdm.equipment e JOIN eqp.tools t ON substr(t.tool_code, 5) = substr(e.equipment_code, 5);
            INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
              SELECT 7, 'tool_strokes', 1, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
            INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
              SELECT v.op, v.ch, NULL, v.usl, s.effective_at, s.change_request_id
              FROM (VALUES (7::smallint, 'tool_strokes', 2000000::float8), (10::smallint, 'weld_time_ms', 2.0::float8)) v(op, ch, usl), mdm.master_change_requests s WHERE s.object_type = 'seed';
            INSERT INTO mdm.control_plan_links (plan_id, equipment_id, tool_id, valid_from, change_request_id)
              SELECT p.plan_id, e.equipment_id, t.tool_id, s.effective_at, s.change_request_id
              FROM mdm.control_plans p, mdm.equipment e JOIN eqp.tools t ON substr(t.tool_code, 5) = substr(e.equipment_code, 5), mdm.master_change_requests s
              WHERE p.characteristic = 'tool_strokes' AND e.equipment_code IN ('NOT-C1','NOT-A1') AND s.object_type = 'seed';
            """);

        // P07: one coil per pole, 30,000 sheets each.
        var coilC = await Unit(c, "COIL-C-0001", 5);
        var coilA = await Unit(c, "COIL-A-0001", 5);
        const string CoilLot = """
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
            VALUES (@code, 'coil', 1, 1, 2, 30000, 30000, 100, @unit) RETURNING lot_id
            """;
        var lotC = await c.ExecuteScalarAsync<long>(CoilLot, new { code = "LOT-COIL-C-0001", unit = coilC });
        var lotCoilA = await c.ExecuteScalarAsync<long>(CoilLot, new { code = "LOT-COIL-A-0001", unit = coilA });
        await Run(c, lotC, 7, "NOT-C1", "DIE-C1", 100, 200, 30000, 30000);
        await Run(c, lotCoilA, 7, "NOT-A1", "DIE-A1", 100, 200, 30000, 30000);

        // Tray lot A: P08 made two stacks from both coils, P10 measured them, and it now waits for P20.
        var lotA = await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
            VALUES ('LOT-A', 'tray', 1, 1, 4, 2, 2, 1000, (SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-0001')) RETURNING lot_id
            """);
        var runA08 = await Run(c, lotA, 8, "STK-3", null, 1000, 1100, 2, 2);
        await c.ExecuteAsync("INSERT INTO wip.run_inputs (run_id, input_unit_id) VALUES (@runA08, @coilC), (@runA08, @coilA)", new { runA08, coilC, coilA });
        var s1 = await Unit(c, "STACK-0000001", 6);
        var s2 = await Unit(c, "STACK-0000002", 6);
        foreach (var (stack, pos) in new[] { (s1, 1), (s2, 2) })
        {
            await Edge(c, coilC, 5, stack, 6, 40, 1100);
            await Edge(c, coilA, 5, stack, 6, 40, 1100);
            await c.ExecuteAsync("INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) VALUES ((SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-0001'), @pos, @stack, 1100)",
                new { pos, stack });
        }
        var runA10 = await Run(c, lotA, 10, "STK-3", null, 3000, 3100, 2, 2);
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (3050, @runA10, @s1, 10, 'OK', 1.2), (3050, @runA10, @s2, 10, 'OK', 1.4)",
            new { runA10, s1, s2 });

        // Tray lot B: P08 Track-in allowed (J18 made the lot with 24), nothing bound yet. INV-Q3 must not count it.
        var lotB = await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
            VALUES ('LOT-B', 'tray', 1, 1, 2, 24, 24, 4000, (SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-0002')) RETURNING lot_id
            """);
        var runB08 = await Run(c, lotB, 8, "STK-01", null, 4000, null, 24, 0);
        await c.ExecuteAsync("UPDATE wip.lots SET status = 'running' WHERE lot_id = @lotB", new { lotB });
        return new M1LineIds(lotA, lotB, coilC, coilA, s1, s2, runA08, runA10, runB08);
    }

    /// <summary>TT-2 setup: an approved change request closes the P10 weld spec at <paramref name="at"/> and opens a tighter version there.</summary>
    public static async Task TightenWeldSpecAsync(NpgsqlConnection c, long at, double usl)
    {
        var cr = await c.ExecuteScalarAsync<long>("INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'P10/weld_time_ms', 'qe', 0) RETURNING change_request_id");
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'qm', approved_at = 0, effective_at = @at WHERE change_request_id = @cr", new { cr, at });
        await c.ExecuteAsync("UPDATE mdm.spec_limits SET valid_to = @at, closed_change_request_id = @cr WHERE op_id = 10 AND characteristic = 'weld_time_ms' AND valid_to IS NULL", new { cr, at });
        await c.ExecuteAsync("INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id) VALUES (10, 'weld_time_ms', @usl, @at, @cr)", new { cr, at, usl });
    }

    /// <summary>How many rows the registered check_sql of one invariant returns right now.</summary>
    public static async Task<long> Violations(NpgsqlConnection c, string id)
    {
        var sql = await c.ExecuteScalarAsync<string>("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id = @id", new { id });
        Assert.False(string.IsNullOrWhiteSpace(sql), id + " has no check_sql");
        return await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM ({sql}) x");
    }
}

/// <summary>
/// Migration 0004: the 37 invariants of M1 (45 since 0026, WmsSchemaTests covers the eight WMS ones) in ops.invariant_checks and ops.run_invariants (B1). Each periodic check is shown to fire on a
/// planted row and each survival check on a disabled and on a dropped trigger (J15), starting from a line where the same check returns 0.
/// </summary>
public class InvariantTests
{
    static readonly string[] Expected =
    [
        "INV-A1", "INV-A2", "INV-A3", "INV-A4",
        "INV-G1", "INV-G2", "INV-G3", "INV-G4",
        "INV-H1", "INV-H2", "INV-H3", "INV-H7",
        "INV-L1", "INV-L2", "INV-L3", "INV-L4", "INV-L5", "INV-L6", "INV-L7",
        "INV-M1", "INV-M2", "INV-M3", "INV-M4", "INV-M5", "INV-M6", "INV-M7",
        "INV-O1",
        "INV-Q1", "INV-Q3", "INV-Q4", "INV-Q5", "INV-Q6",
        "INV-R1", "INV-R2", "INV-R3", "INV-R4", "INV-R5", "INV-R6",
        "INV-W1", "INV-W2",
        "INV-X1", "INV-X2", "INV-X3", "INV-X4", "INV-X5",
    ];

    static async Task<(TestDb db, NpgsqlConnection c, M1LineIds ids)> Line()
    {
        var db = await TestDb.CreateAsync();
        var c = await db.OpenAsync();
        return (db, c, await M1Line.BuildAsync(c));
    }

    [Fact]
    public async Task Clean_line_has_no_violations()
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        Assert.Equal(45, Expected.Length);
        Assert.Equal(Expected, (await c.QueryAsync<string>("SELECT invariant_id FROM ops.invariant_checks ORDER BY 1")).ToArray());

        // The line is not empty where it matters: a tray lot before its stacks are bound, notched coils on both poles, stacks with measurements.
        Assert.Equal((24, 0), await c.QuerySingleAsync<(int, int)>(
            "SELECT l.qty, (SELECT count(*)::int FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL) FROM wip.lots l WHERE l.lot_id = @lot", new { lot = ids.LotB }));
        Assert.Equal(4, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM wip.material_edges WHERE parent_rank = 5"));
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM wip.cell_results"));

        var results = (await c.QueryAsync<(string Id, long? Violations, decimal ElapsedMs)>("SELECT invariant_id, violations, elapsed_ms FROM ops.run_invariants()")).ToList();
        Assert.Equal(Expected, results.Select(r => r.Id).ToArray());
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "검사 못 함"}"));
        Assert.All(results, r => Assert.True(r.ElapsedMs >= 0));
        // Every result is kept for the board.
        Assert.Equal(45, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.invariant_results WHERE violations = 0"));
    }

    [Fact]
    public async Task Registry_kinds_follow_the_M1_rewrites()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var kinds = (await c.QueryAsync<(string Id, string Kind)>("SELECT invariant_id, enforced_by FROM ops.invariant_checks")).ToDictionary(x => x.Id, x => x.Kind);
        foreach (var id in new[] { "INV-Q3", "INV-Q4", "INV-Q5", "INV-Q6", "INV-R6", "INV-M7", "INV-G4", "INV-O1" }) Assert.Equal("periodic", kinds[id]);
        foreach (var id in new[] { "INV-X3", "INV-H1", "INV-H2", "INV-H3", "INV-M2", "INV-M4", "INV-R3" }) Assert.Equal("trigger", kinds[id]);
        // M2 and M4 are the same survival check under two numbers (J32), and the registry says so.
        var m = (await c.QueryAsync<string>("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id IN ('INV-M2','INV-M4')")).ToList();
        Assert.Single(m.Distinct());
        Assert.Contains("같은 생존 확인", m[0]);
        // Gone from the copy: the allocation trigger (R3), the notched_coils table (G4), the OCV2-only filter (M7), the old stroke_limit column (Q6).
        var all = string.Join("\n", await c.QueryAsync<string>("SELECT check_sql FROM ops.invariant_checks"));
        foreach (var gone in new[] { "tg_allocations_status", "notched_coils", "stroke_limit", "wip.cell_results_default LIMIT", "ocv2_v" }) Assert.DoesNotContain(gone, all);
    }

    [Theory]
    [InlineData("INV-Q3")]
    [InlineData("INV-Q4")]
    [InlineData("INV-Q5")]
    [InlineData("INV-Q6")]
    [InlineData("INV-R6")]
    [InlineData("INV-M7")]
    [InlineData("INV-G4")]
    [InlineData("INV-O1")]
    public async Task Each_periodic_invariant_catches_a_planted_row(string id)
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        Assert.Equal(0, await M1Line.Violations(c, id));
        switch (id)
        {
            case "INV-Q3": // the tray says 1, two stacks are bound
                await c.ExecuteAsync("UPDATE wip.lots SET qty = 1 WHERE lot_id = @lot", new { lot = ids.LotA });
                break;
            case "INV-Q4": // the C coil gave 30,000 sheets; stacks now consume 30,001
                await c.ExecuteAsync("UPDATE wip.material_edges SET qty = 29961 WHERE parent_id = @coil AND child_id = @stack", new { coil = ids.CoilC, stack = ids.Stack1 });
                break;
            case "INV-Q5": // a cell that is nowhere: not in a tray, not shipped, not scrapped
                var stack = await M1Line.Unit(c, "STACK-0000009", 6);
                var cell = await M1Line.Unit(c, "CELL-00000009", 7);
                await c.ExecuteAsync("INSERT INTO wip.cells (cell_id, stack_id) VALUES (@cell, @stack)", new { cell, stack });
                break;
            case "INV-Q6": // past the usl of the tool_strokes spec reached through the link (S11)
                await c.ExecuteAsync("UPDATE eqp.tools SET strokes_used = 2000001 WHERE tool_code = 'DIE-C1'");
                break;
            case "INV-R6": // a finished P08 run after P10 on the same lot; the owner turns the transition trigger off to plant it
                await c.ExecuteAsync("ALTER TABLE wip.step_results DISABLE TRIGGER tg_step_results_state");
                await c.ExecuteAsync("""
                    INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, run_state, qty_in, qty_good, qty_ng, in_txn_no, track_in_at, started_at, track_out_at)
                    VALUES (@lot, 8, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'STK-3'), (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-08'),
                            'D', 2, 2, 0, @txn, 5000, 5010, 5100)
                    """, new { lot = ids.LotA, txn = await M1Line.Txn(c, "TrackIn") });
                await c.ExecuteAsync("ALTER TABLE wip.step_results ENABLE TRIGGER tg_step_results_state");
                break;
            case "INV-M7": // stored OK although the value is over the P10 usl in force at that time
                await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (3060, @run, @s, 10, 'OK', 2.5)",
                    new { run = ids.RunA10, s = ids.Stack1 });
                break;
            case "INV-G4": // a stack with a cathode coil only
                var oneSided = await M1Line.Unit(c, "STACK-0000008", 6);
                await M1Line.Edge(c, ids.CoilC, 5, oneSided, 6, 40, 1200);
                break;
            case "INV-O1": // day 46 has no weekly partition, so the row lands in the default one
                await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (4000000, @run, @s, 10, 'OK', 1.0)",
                    new { run = ids.RunA10, s = ids.Stack2 });
                break;
        }
        Assert.True(await M1Line.Violations(c, id) >= 1, id);
        Assert.True(await c.ExecuteScalarAsync<long?>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = @id", new { id }) >= 1, id + " through run_invariants");
    }

    [Fact]
    public async Task Q3_exempts_only_a_lot_with_an_active_stacking_run()
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        Assert.Equal(0, await M1Line.Violations(c, "INV-Q3"));
        // The P08 run of lot B ends without binding anything: the exemption goes with it.
        await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'X', qty_good = 0, qty_ng = 0, qty_abort = 24, track_out_at = 4500 WHERE run_id = @run", new { run = ids.RunB08 });
        Assert.Equal(1, await M1Line.Violations(c, "INV-Q3"));
    }

    [Fact]
    public async Task M7_rejudges_with_the_spec_in_force_at_the_measurement()
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        await M1Line.TightenWeldSpecAsync(c, at: 3500, usl: 1.5);
        // 1.8 was inside the old usl 2.0 and is outside the new 1.5: only the reading taken after the change is a mismatch.
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (3499, @run, @s, 10, 'OK', 1.8)", new { run = ids.RunA10, s = ids.Stack1 });
        Assert.Equal(0, await M1Line.Violations(c, "INV-M7"));
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (3500, @run, @s, 10, 'OK', 1.8)", new { run = ids.RunA10, s = ids.Stack2 });
        Assert.Equal(1, await M1Line.Violations(c, "INV-M7"));
    }

    /// <summary>
    /// INV-M7 joins on (op_id, characteristic): an extra cell slot (values_extra under its characteristic's name) is re-judged with its own spec row. The slot is
    /// a test-only characteristic at P10 slot 4, the one extra P10 leaves free since 0021 (slots 1~3: energy, amplitude, height); 2.0 is over its usl 1.0, 0.5 is not.
    /// </summary>
    [Theory]
    [InlineData(2.0, 1)]
    [InlineData(0.5, 0)]
    [InlineData(null, 1)] // OK with no value on a judged slot: nothing proves it in spec
    public async Task Inv_m7_rejudges_an_extra_slot(double? extra, int violations)
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        // the extra's spec row takes effect at 3055, after the two stored P10 readings (3050, no extra), which it therefore does not judge
        var cr = await c.ExecuteScalarAsync<long>("INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'P10/weld_extra_x', 'qe', 0) RETURNING change_request_id");
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'qm', approved_at = 0, effective_at = 3055 WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("""
            INSERT INTO mdm.characteristics VALUES ('weld_extra_x', 'mOhm', '시험용 보조 특성');
            INSERT INTO mdm.op_characteristics (op_id, characteristic, area, slot, judged_by, rule, ng_reason) VALUES (10, 'weld_extra_x', 'cell', 4, 'equipment', 'limit', NULL);
            INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id) VALUES (10, 'weld_extra_x', 1.0, 3055, @cr);
            """, new { cr });
        Assert.Equal(0, await M1Line.Violations(c, "INV-M7"));
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num, values_extra) VALUES (3060, @run, @s, 10, 'OK', 1.2, @extra::jsonb)",
            new { run = ids.RunA10, s = ids.Stack1, extra = extra is { } x ? $"{{\"weld_extra_x\": {x.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}" : null });
        Assert.Equal(violations, await M1Line.Violations(c, "INV-M7"));
    }

    /// <summary>
    /// INV-M7 re-judges stored summaries too (qual.run_measurements, area 'summary' rows judged by MES with a limit): a summary stored OK that the spec
    /// row valid at its measurement makes NG is a violation, one stored NG or in spec is not, and a recorded summary (no rule) is never one. The spec row is
    /// P11's peel lower limit 40 N/15mm (0016's MES row), opened at 3055 on this small line.
    /// </summary>
    [Theory]
    [InlineData("OK", 30.0, 1)]
    [InlineData("OK", 95.0, 0)]
    [InlineData("NG", 30.0, 0)]
    public async Task Inv_m7_rejudges_summaries(string result, double value, int violations)
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        var cr = await c.ExecuteScalarAsync<long>("INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'P11/peel_n_15mm', 'qe', 0) RETURNING change_request_id");
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'qm', approved_at = 0, effective_at = 3055 WHERE change_request_id = @cr", new { cr });
        var spec = await c.ExecuteScalarAsync<int>("INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, valid_from, change_request_id) VALUES (11, 'peel_n_15mm', 40, 3055, @cr) RETURNING spec_limit_id", new { cr });
        await c.ExecuteAsync("""
            INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
            SELECT 'R-' || op, 1, op, effective_at, change_request_id FROM mdm.master_change_requests, (VALUES (11), (13)) AS o(op) WHERE object_type = 'seed'
            """);
        var run = await M1Line.Run(c, ids.LotA, 11, "STK-3", null, 3200, 3300, 2, 2);
        // a recorded summary (P13 temperature, no rule) on a P13 run of its own (run_measurements.op_id is the run's operation, 0017) and a peel measured before
        // the row opened: never violations
        var aging = await M1Line.Run(c, ids.LotA, 13, "STK-3", null, 3400, 3500, 2, 2);
        await c.ExecuteAsync("INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result) VALUES (3500, @aging, 13, 'temp_avg_c', 999, 'OK')", new { aging });
        var early = await M1Line.Run(c, ids.LotA, 11, "STK-3", null, 3000, 3050, 2, 2);
        await c.ExecuteAsync("INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result) VALUES (3050, @early, 11, 'peel_n_15mm', 1, 'OK')", new { early });
        Assert.Equal(0, await M1Line.Violations(c, "INV-M7"));
        await c.ExecuteAsync("INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result, spec_limit_id) VALUES (3300, @run, 11, 'peel_n_15mm', @value, @result, @spec)",
            new { run, value, result, spec });
        Assert.Equal(violations, await M1Line.Violations(c, "INV-M7"));
        // a summary row names the run only (unit_id NULL), so a cell row and a summary row of one run never merge
        if (violations > 0) Assert.Null(await c.ExecuteScalarAsync<long?>($"SELECT unit_id FROM ({await c.ExecuteScalarAsync<string>("SELECT check_sql FROM ops.invariant_checks WHERE invariant_id = 'INV-M7'")}) x"));
    }

    /// <summary>
    /// The P22 tray rule MES applies (0015, OcvJudge) on this small line: the ocv_drop_v spec row (usl 2.4 mV) opens at 3055, a P20 run measures OCV1 3.500 V on
    /// every cell, and each tray is one P22 run. Returns the P22 run. A drop of NaN means the cell has no OCV1 (no drop to judge).
    /// </summary>
    static async Task<long> OcvTray(NpgsqlConnection c, M1LineIds ids, double[] dropsMv, string lastResult, long at)
    {
        var cells = (await c.QueryAsync<long>("INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'CELL-O' || @at || '-' || g, 7, 0 FROM generate_series(1, @n) g RETURNING unit_id",
            new { at, n = dropsMv.Length })).ToArray();
        var ocv1 = await M1Line.Run(c, ids.LotA, 20, "STK-3", null, at, at + 50, cells.Length, cells.Length);
        var ocv2 = await M1Line.Run(c, ids.LotA, 22, "STK-3", null, at + 100, at + 150, cells.Length, cells.Length);
        for (var i = 0; i < cells.Length; i++)
        {
            var noOcv1 = double.IsNaN(dropsMv[i]);
            if (!noOcv1)
                await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (@t, @run, @cell, 20, 'OK', 3.5)", new { t = at + 50, run = ocv1, cell = cells[i] });
            // every cell but the last is stored as MES judges it here (no OCV1: NG); the last one carries the result under test
            var result = i == cells.Length - 1 ? lastResult : noOcv1 ? "NG" : "OK";
            await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (@t, @run, @cell, 22, @result, @v)",
                new { t = at + 150, run = ocv2, cell = cells[i], result, v = 3.5 - (noOcv1 ? 0.003 : dropsMv[i] / 1000) });
        }
        return ocv2;
    }

    static async Task OpenOcvDropSpecAsync(NpgsqlConnection c)
    {
        var cr = await c.ExecuteScalarAsync<long>("INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('spec', 'P22/ocv_drop_v', 'qe', 0) RETURNING change_request_id");
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'qm', approved_at = 0, effective_at = 3055 WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id) VALUES (22, 'ocv_drop_v', 0.0024, 3055, @cr)", new { cr });
        await c.ExecuteAsync("""
            INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
            SELECT 'R-' || op, 1, op, effective_at, change_request_id FROM mdm.master_change_requests, (VALUES (20), (22)) AS o(op) WHERE object_type = 'seed'
              AND NOT EXISTS (SELECT 1 FROM mdm.recipes r WHERE r.recipe_code = 'R-' || op)
            """);
    }

    static readonly double[] Six1Five3 = [1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 3.0, 3.0, 3.0, 3.0, 3.0];

    /// <summary>
    /// INV-M7 re-judges the tray rule a P22 cell stored OK must pass: its drop (latest OCV1 minus OCV2) under 5.4 mV while the tray has fewer than 12 judged drops,
    /// from 12 on its drop minus the tray median at most the usl 2.4 mV, and a cell with no drop is never OK. The median is percentile_disc, the lower middle of an
    /// even tray: six drops of 1.0 mV, five of 3.0 and the last cell have median 1.0, so 3.6 is 2.6 over it where the mean of the middle pair (2.0) would pass it.
    /// A cell with no OCV1 is not a judged drop, so with it the same tray counts 11 and the fixed limit applies.
    /// </summary>
    [Theory]
    [InlineData("small", 6.0, "OK", 1)]
    [InlineData("small", 5.0, "OK", 0)]
    [InlineData("small", 6.0, "NG", 0)]
    [InlineData("small", double.NaN, "OK", 1)]
    [InlineData("even12", 3.6, "OK", 1)]
    [InlineData("even12", 3.3, "OK", 0)]
    [InlineData("odd13", 4.5, "OK", 1)]
    [InlineData("odd13", 4.3, "OK", 0)]
    [InlineData("eleven", 3.6, "OK", 0)]
    public async Task Inv_m7_rejudges_the_tray_ocv_drop(string shape, double lastMv, string lastResult, int violations)
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        await OpenOcvDropSpecAsync(c);
        Assert.Equal(0, await M1Line.Violations(c, "INV-M7"));
        // small: two 1.0 mV cells and the one under test. even12: Six1Five3 and it. odd13: Six1Five3, a 2.0 (position 7 of 13 is 2.0) and it.
        // eleven: 12 cells, one with no OCV1 (stored NG, as MES stores it), six 1.0, four 3.0 and it: 11 judged drops, so the fixed 5.4 mV applies, where
        // counting the 12 cells would judge 3.6 against the median 1.0 and flag it
        double[] tray = shape switch
        {
            "small" => [1.0, 1.0, lastMv],
            "even12" => [.. Six1Five3, lastMv],
            "odd13" => [.. Six1Five3, 2.0, lastMv],
            "eleven" => [double.NaN, .. Six1Five3[..10], lastMv],
            _ => throw new ArgumentException(shape),
        };
        await OcvTray(c, ids, tray, lastResult, 5000);
        Assert.Equal(violations, await M1Line.Violations(c, "INV-M7"));
    }

    /// <summary>
    /// INV-M7 stays inside the run_invariants limit (5 s) on a line as long as 20 days of line1 (about 54,000 judged drops): it re-judged the tray median by joining
    /// every drop to an aggregate of all of them, and with the planner's one-row estimate of its CTEs that join became a nested loop that aggregated the whole set
    /// again for every drop, 280 s on the demo line and NULL (not checked) on the board. 600 trays of 24 cells here; one planted cell still counts.
    /// </summary>
    [Fact]
    public async Task Inv_m7_judges_many_trays_within_the_limit()
    {
        var (db, c, ids) = await Line();
        await using var _ = db; await using var __ = c;
        await OpenOcvDropSpecAsync(c);
        const int Trays = 600, PerTray = 24;
        var cells = (await c.QueryAsync<long>("INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'CELL-B' || g, 7, 0 FROM generate_series(1, @n) g RETURNING unit_id",
            new { n = Trays * PerTray })).ToArray();
        var ocv1 = await M1Line.Run(c, ids.LotA, 20, "STK-3", null, 5000, 5050, cells.Length, cells.Length);
        var trays = new long[Trays];
        for (var t = 0; t < Trays; t++) trays[t] = await M1Line.Run(c, ids.LotA, 22, "STK-3", null, 5100 + 10 * t, 5105 + 10 * t, PerTray, PerTray);
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) SELECT 5050, @ocv1, u, 20, 'OK', 3.5 FROM unnest(@cells) u",
            new { ocv1, cells });
        // drops 3.0 ~ 3.6 mV inside each tray: never 2.4 over the median
        await c.ExecuteAsync("""
            INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num)
            SELECT 5105 + 10 * ((i - 1) / @per), (@trays)[(i - 1) / @per + 1], (@cells)[i], 22, 'OK', 3.5 - (0.0030 + 0.0001 * (i % 7)) FROM generate_series(1, @n) i
            """, new { trays, cells, per = PerTray, n = cells.Length });
        Assert.Equal(0, await c.ExecuteScalarAsync<long?>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
        await OcvTray(c, ids, [.. Six1Five3, 3.6], "OK", 20000);
        Assert.Equal(1, await c.ExecuteScalarAsync<long?>("SELECT violations FROM ops.run_invariants() WHERE invariant_id = 'INV-M7'"));
    }

    [Theory]
    [InlineData("INV-X3", "audit.txn_log", "tg_txn_log_immutable")]
    [InlineData("INV-H1", "wip.step_results", "tg_step_results_hold")]
    [InlineData("INV-H2", "wip.run_inputs", "tg_run_inputs_hold")]
    [InlineData("INV-H3", "inv.shipment_items", "tg_shipment_items_hold")]
    [InlineData("INV-M2", "mdm.spec_limits", "tg_spec_limits_versioned")]
    [InlineData("INV-M2", "mdm.grade_bins", "tg_grade_bins_versioned")]
    [InlineData("INV-R3", "wip.lots", "tg_lots_status")]
    public async Task Survival_checks_fire_when_a_guard_is_disabled(string id, string table, string trigger)
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var also = id == "INV-M2" ? "INV-M4" : id; // the same survival check under two numbers
        Assert.Equal(0, await M1Line.Violations(c, id));

        await c.ExecuteAsync($"ALTER TABLE {table} DISABLE TRIGGER {trigger}");
        Assert.True(await M1Line.Violations(c, id) >= 1, id + " disabled");
        Assert.True(await M1Line.Violations(c, also) >= 1, also + " disabled");

        await c.ExecuteAsync($"ALTER TABLE {table} ENABLE TRIGGER {trigger}");
        Assert.Equal(0, await M1Line.Violations(c, id));

        await c.ExecuteAsync($"DROP TRIGGER {trigger} ON {table}");
        Assert.True(await M1Line.Violations(c, id) >= 1, id + " dropped");
        Assert.True(await M1Line.Violations(c, also) >= 1, also + " dropped");
    }

    /// <summary>
    /// mdm.grade_bins (0014, report item 3) is versioned master data like spec_limits: a row is only closed, never changed or deleted (mdm.guard_versioned), one grade
    /// has one bin at a time (EXCLUDE), and INV-M1, M2 and M4 count it among the versioned tables. The 37 invariants stay 37 and clean.
    /// </summary>
    [Fact]
    public async Task Grade_bins_are_versioned_master_data()
    {
        var (db, c, _) = await Line();
        await using var _db = db; await using var _c = c;
        const string Seed = "SELECT change_request_id, effective_at FROM mdm.master_change_requests WHERE object_type = 'seed'";
        await c.ExecuteAsync($"INSERT INTO mdm.grade_bins (grade, rank, min_discharge_ah, max_acir_mohm, max_k_value, valid_from, change_request_id) SELECT 'A', 1, 80, 0.55, 0.60, effective_at, change_request_id FROM ({Seed}) s");
        var update = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("UPDATE mdm.grade_bins SET min_discharge_ah = 1"));
        Assert.Equal(("VG004", "master_immutable"), (update.SqlState, update.ConstraintName));
        var delete = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync("DELETE FROM mdm.grade_bins"));
        Assert.Equal("master_immutable", delete.ConstraintName);
        var overlap = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(
            $"INSERT INTO mdm.grade_bins (grade, rank, min_discharge_ah, valid_from, change_request_id) SELECT 'A', 4, 81, effective_at, change_request_id FROM ({Seed}) s"));
        Assert.Equal("ex_grade_bins_no_overlap", overlap.ConstraintName);
        // one bin per rank at a time too: two bins on one rank would leave the order to chance
        var rank = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(
            $"INSERT INTO mdm.grade_bins (grade, rank, min_discharge_ah, valid_from, change_request_id) SELECT 'B', 1, 79, effective_at, change_request_id FROM ({Seed}) s"));
        Assert.Equal("ex_grade_bins_rank_no_overlap", rank.ConstraintName);

        var results = (await c.QueryAsync<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants()")).ToList();
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "검사 못 함"}"));
        // INV-M1 counts the exclusion constraints of the versioned tables (eight: grade_bins has two): one gone is a violation
        await c.ExecuteAsync("ALTER TABLE mdm.grade_bins DROP CONSTRAINT ex_grade_bins_no_overlap");
        Assert.Equal(1, await M1Line.Violations(c, "INV-M1"));
    }

    [Fact]
    public async Task Timeout_is_recorded_as_not_checked()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        // A check that finds one row but takes 400 ms.
        await c.ExecuteAsync("INSERT INTO ops.invariant_checks (invariant_id, name_ko, enforced_by, cadence, check_sql) VALUES ('INV-T1', '느린 시험 점검', 'periodic', '시험', 'SELECT 1 FROM pg_sleep(0.4)')");

        // Control: with room it counts its row.
        Assert.Equal(1, await c.ExecuteScalarAsync<long?>("SELECT violations FROM ops.run_invariants(5000) WHERE invariant_id = 'INV-T1'"));

        // Past the limit it is "검사 못 함", not a pass, and the time spent is kept.
        var slow = await c.QuerySingleAsync<(long? Violations, decimal ElapsedMs)>("SELECT violations, elapsed_ms FROM ops.run_invariants(150) WHERE invariant_id = 'INV-T1'");
        Assert.Null(slow.Violations);
        Assert.True(slow.ElapsedMs >= 150, slow.ElapsedMs.ToString());
        Assert.Equal((long?)null, await c.ExecuteScalarAsync<long?>("SELECT violations FROM ui.v_invariant_board WHERE invariant_id = 'INV-T1'"));

        // A check stuck behind a lock is cut at the limit instead of hanging the whole run; the others still report.
        await using var holder = await db.OpenAsync();
        await using var tx = await holder.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await holder.ExecuteAsync("LOCK TABLE wip.carrier_bindings IN ACCESS EXCLUSIVE MODE", transaction: tx);
        var started = System.Diagnostics.Stopwatch.StartNew();
        // 1 s is far above what an unblocked check takes on an empty database even in a loaded parallel run, so only the blocked ones miss it.
        var rows = (await c.QueryAsync<(string Id, long? Violations, decimal ElapsedMs)>("SELECT invariant_id, violations, elapsed_ms FROM ops.run_invariants(1000)")).ToDictionary(r => r.Id);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30));
        foreach (var blocked in new[] { "INV-Q3", "INV-Q5" })
        {
            Assert.Null(rows[blocked].Violations);
            Assert.True(rows[blocked].ElapsedMs >= 1000, blocked + " " + rows[blocked].ElapsedMs);
        }
        Assert.Equal(0, rows["INV-X1"].Violations);
        await tx.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, await c.ExecuteScalarAsync<long?>("SELECT violations FROM ops.run_invariants(5000) WHERE invariant_id = 'INV-Q3'"));
    }

    [Fact]
    public async Task Run_invariants_refuses_a_limit_that_is_not_positive()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var e = Assert.IsType<PostgresException>(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync("SELECT * FROM ops.run_invariants(0)")));
        Assert.Equal("22023", e.SqlState);
    }

    [Fact]
    public async Task App_role_runs_the_checks_and_readonly_cannot()
    {
        var (db, c, _) = await Line();
        await using var __ = db; await using var ___ = c;
        await c.ExecuteAsync("SET ROLE vgf_app");
        var results = (await c.QueryAsync<long?>("SELECT violations FROM ops.run_invariants()")).ToList();
        Assert.Equal(45, results.Count);
        Assert.All(results, v => Assert.Equal(0, v)); // O1 reads the parent table, so the app role needs no grant on a partition
        await c.ExecuteAsync("RESET ROLE; SET ROLE vgf_readonly");
        var e = Assert.IsType<PostgresException>(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync("SELECT * FROM ops.run_invariants()")));
        Assert.Equal("42501", e.SqlState);
    }
}
