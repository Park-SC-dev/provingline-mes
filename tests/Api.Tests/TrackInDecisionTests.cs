using System.Net;
using System.Text.Json;
using Dapper;
using Npgsql;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// Master data the M1 Track-in tests add to the M0 harness (mini-line + route 1 with L-001, L-002): route 2 with every operation and the line1 wait windows,
/// machines for the lot-making operations, units, runs. Every version row starts at the seed change request, as in mini-line.sql. All values are made up.
/// </summary>
static class TiLine
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    static int _n;

    /// <summary>Route 2: step = operation for P01..P23, with the wait windows of db/seed/line1.sql. It is the only route with P01, P03, P07 and P08.</summary>
    public static Task Route2(NpgsqlConnection c) => c.ExecuteAsync("""
        INSERT INTO mdm.route_steps (route_id, step_no, op_id, wait_from_op_id, min_wait_s, max_wait_s)
        SELECT 2, o.op_id, o.op_id, w.f, w.mn, w.mx FROM mdm.operations o
        LEFT JOIN (VALUES (3, 2, 7200, 43200), (14, 12, 86400, 259200), (17, 15, 86400, 259200), (20, 19, 14400, 86400), (22, 20, 604800, 691200))
          AS w(op, f, mn, mx) ON w.op = o.op_id
        WHERE o.op_id <= 23
        """);

    /// <summary>A machine standing by, qualified for the operations, each with a recipe v1 (R-nn) unless one exists.</summary>
    public static async Task Machine(NpgsqlConnection c, string code, string type, int slots, params int[] ops)
    {
        await c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type, slot_count) VALUES (@code, @type, @slots);
            INSERT INTO eqp.equipment_states (equipment_id, status, comm_status, since_at) SELECT equipment_id, 'standby', 'online', 0 FROM mdm.equipment WHERE equipment_code = @code;
            """, new { code, type, slots });
        foreach (var op in ops)
        {
            await c.ExecuteAsync("""
                INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
                SELECT e.equipment_id, @op, s.effective_at, s.change_request_id FROM mdm.equipment e, mdm.master_change_requests s
                WHERE e.equipment_code = @code AND s.object_type = 'seed';
                INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
                SELECT 'R-' || lpad(@op::text, 2, '0'), 1, @op, effective_at, change_request_id FROM mdm.master_change_requests
                WHERE object_type = 'seed' AND NOT EXISTS (SELECT 1 FROM mdm.recipes WHERE op_id = @op);
                """, new { code, op = (short)op });
        }
    }

    public static Task Recipe(NpgsqlConnection c, int op) => c.ExecuteAsync("""
        INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
        SELECT 'R-' || lpad(@op::text, 2, '0'), 1, @op, effective_at, change_request_id FROM mdm.master_change_requests
        WHERE object_type = 'seed' AND NOT EXISTS (SELECT 1 FROM mdm.recipes WHERE op_id = @op)
        """, new { op = (short)op });

    public static Task<long> Txn(NpgsqlConnection c, string kind, string? reason = null) => c.ExecuteScalarAsync<long>(
        "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) " +
        "VALUES (@id, @kind, 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', @reason, 0) RETURNING txn_no",
        new { id = $"SYS-T-{kind}-{Interlocked.Increment(ref _n)}", kind, reason });

    public static Task<long> Unit(NpgsqlConnection c, string code, int rank) => c.ExecuteScalarAsync<long>(
        "INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (@code, @rank, 0) RETURNING unit_id", new { code, rank });

    /// <summary>A material lot unit of the material (created if missing).</summary>
    public static async Task<long> MaterialLot(NpgsqlConnection c, string code, string material)
    {
        await c.ExecuteAsync("INSERT INTO mdm.materials (material_code, material_kind, uom) VALUES (@material, 'test', 'ea') ON CONFLICT (material_code) DO NOTHING", new { material });
        var unit = await Unit(c, code, 1);
        await c.ExecuteAsync("INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at) SELECT @unit, material_id, 'SUP', 0 FROM mdm.materials WHERE material_code = @material",
            new { unit, material });
        // WMS released it (TI-4): an open stock row, available, with the receipt and the qc_pass of its inspection. These tests are about other rules.
        await c.ExecuteAsync("INSERT INTO mcs.locations (location_code, location_kind, wms_zone) VALUES ('RM-T', 'raw_slot', 'raw'), ('QC-T', 'qc_slot', 'quality_wait') ON CONFLICT (location_code) DO NOTHING");
        var inv = await c.ExecuteScalarAsync<long>("""
            INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at)
            SELECT 'raw', @unit, material_id, 1, 'ea', 'quality', (SELECT location_id FROM mcs.locations WHERE location_code = 'QC-T'), 0 FROM mdm.materials WHERE material_code = @material
            RETURNING inv_unit_id
            """, new { unit, material });
        await c.ExecuteAsync("INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at) VALUES (@inv, 'receipt', 1, NULL, 'quality', 0)", new { inv });
        await c.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'available', available_since = 0, location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'RM-T') WHERE inv_unit_id = @inv", new { inv });
        await c.ExecuteAsync("INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at) VALUES (@inv, 'qc_pass', 0, 'quality', 'available', 0)", new { inv });
        return unit;
    }

    public static Task Bom(NpgsqlConnection c, int op, string material) => c.ExecuteAsync("""
        INSERT INTO mdm.boms (product_id, op_id, material_id, qty_per, valid_from, change_request_id)
        SELECT 1, @op, m.material_id, 1, s.effective_at, s.change_request_id FROM mdm.materials m, mdm.master_change_requests s
        WHERE m.material_code = @material AND s.object_type = 'seed'
        """, new { op = (short)op, material });

    /// <summary>A tray lot of route 2 waiting at the step of <paramref name="op"/>, with qty cells bound to positions 1..qty.</summary>
    public static async Task<long> TrayLot(NpgsqlConnection c, string code, string tray, int op, int qty)
    {
        var lot = await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
            VALUES (@code, 'tray', 1, 2, @op, @qty, @qty, 0, (SELECT carrier_id FROM wip.carriers WHERE carrier_code = @tray)) RETURNING lot_id
            """, new { code, tray, op = (short)op, qty });
        for (var pos = 1; pos <= qty; pos++)
        {
            var cell = await Unit(c, $"CELL-{code}-{pos}", 7);
            await c.ExecuteAsync("INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) SELECT carrier_id, @pos, @cell, 0 FROM wip.carriers WHERE carrier_code = @tray",
                new { tray, pos = (short)pos, cell });
        }
        return lot;
    }

    /// <summary>A finished run (A, R, D through the transition table) of the lot at the operation, ending at <paramref name="outAt"/>.</summary>
    public static async Task DoneRun(NpgsqlConnection c, long lot, int op, string equipment, long outAt, int qty)
    {
        await Recipe(c, op);
        var run = await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
            VALUES (@lot, @op, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @equipment), (SELECT recipe_id FROM mdm.recipes WHERE op_id = @op LIMIT 1), @qty, @txn, @outAt - 100)
            RETURNING run_id
            """, new { lot, op = (short)op, equipment, qty, outAt, txn = await Txn(c, "TrackIn") });
        await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @s WHERE run_id = @run", new { run, s = outAt - 50 });
        await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @outAt, qty_good = @qty, qty_ng = 0, out_txn_no = @t WHERE run_id = @run",
            new { run, outAt, qty, t = await Txn(c, "TrackOut") });
    }

    public static async Task HoldUnit(NpgsqlConnection c, string unitCode) => await c.ExecuteAsync("""
        INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'quality', 'unit', unit_id, 'Q1', 'qa', 0, @t FROM wip.units WHERE unit_code = @unitCode
        """, new { unitCode, t = await Txn(c, "Hold", "Q1") });

    public static string Req(string eq, long seq, string lot, int op, long ts, string? carrier = null, string? tool = null, string[]? inputs = null, string? newUnit = null, int slot = 1) =>
        JsonSerializer.Serialize(new TrackInRequest($"{eq}:{seq:D6}", eq, seq, lot, op, ts, slot, carrier, tool, inputs, newUnit), Web);

    public static async Task<(HttpStatusCode Code, TrackInResponse? Body, byte[] Bytes)> Call(ApiHarness h, string json)
    {
        var r = await h.PostAsync(json);
        var bytes = await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return (r.StatusCode, r.StatusCode == HttpStatusCode.OK ? JsonSerializer.Deserialize<TrackInResponse>(bytes, Web) : null, bytes);
    }

    public static async Task<T> Sql<T>(ApiHarness h, string sql, object? args = null)
    {
        await using var c = await h.Db.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args) ?? throw new InvalidOperationException("no row: " + sql);
    }

    public static async Task Exec(ApiHarness h, string sql, object? args = null)
    {
        await using var c = await h.Db.OpenAsync();
        await c.ExecuteAsync(sql, args);
    }

    public static int Bit(string code) => 1 << TrackInEvaluator.Ranked.ToList().IndexOf(code);
}

/// <summary>The decision record (audit.track_in_decisions), lots made by Track-in (J18), the Q-TIME Hold (J29, J37) and the inputs the collector reads.</summary>
public class TrackInDecisionTests
{
    sealed record DecisionRow(string DecisionCode, long TxnNo, long? LotId, short OpId, long FactoryAt, string Result, string? PrimaryCode, int FailedMask,
        string RuleVersion, short? ReasonVersion, string InputsJson, long? BypassId);

    static async Task<List<DecisionRow>> Decisions(ApiHarness h)
    {
        await using var c = await h.Db.OpenAsync();
        return (await c.QueryAsync<DecisionRow>("""
            SELECT decision_code AS DecisionCode, txn_no AS TxnNo, lot_id AS LotId, op_id AS OpId, factory_at AS FactoryAt, result AS Result, primary_code AS PrimaryCode,
                   failed_mask AS FailedMask, rule_version AS RuleVersion, reason_version AS ReasonVersion, inputs_json::text AS InputsJson, bypass_id AS BypassId
            FROM audit.track_in_decisions ORDER BY decision_id
            """)).ToList();
    }

    [Fact]
    public void Decision_code_is_deterministic_and_fits_the_check()
    {
        var codes = Enumerable.Range(1, 50_000).Select(n => DecisionLog.CodeFor(n)).ToList();
        Assert.All(codes, code => Assert.Matches("^D-[0-9A-Z]{6}$", code)); // ck_track_in_decisions_code_format
        Assert.Equal(codes.Count, codes.Distinct().Count());                // uq_track_in_decisions_code
        Assert.Equal(DecisionLog.CodeFor(41_234), DecisionLog.CodeFor(41_234)); // same number, same code: lockstep runs stay reproducible
        Assert.NotEqual(DecisionLog.CodeFor(2)[..5], DecisionLog.CodeFor(1)[..5]); // neighbours do not read alike on the phone
    }

    [Fact]
    public async Task Ti_DecisionInSameTxn()
    {
        // The decision row cannot be written: the whole Track-in fails. No ledger row, no run, no lot change, no new lot: there is no permission without its record.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            await TiLine.Machine(c, "STK-1", "single", 1, 8);
            await c.ExecuteAsync("""
                CREATE FUNCTION audit.test_fail_decision() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected decision failure'; END $$;
                CREATE TRIGGER tg_test_fail_decision BEFORE INSERT ON audit.track_in_decisions FOR EACH ROW EXECUTE FUNCTION audit.test_fail_decision();
                """);
        });
        var existing = ApiHarness.Body();
        var newTray = TiLine.Req("STK-1", 1, "LOT-T-0100", 8, 100, carrier: "T-0100");
        Assert.Equal(HttpStatusCode.InternalServerError, (await TiLine.Call(h, existing)).Code);
        Assert.Equal(HttpStatusCode.InternalServerError, (await TiLine.Call(h, newTray)).Code);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.txn_log"));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.track_in_decisions"));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.step_results"));
        Assert.Equal("wait", await TiLine.Sql<string>(h, "SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.lots WHERE lot_code = 'LOT-T-0100'"));

        // Same requests once the fault is gone: the numbers were never used, both are decided now, each with its decision row.
        await TiLine.Exec(h, "DROP TRIGGER tg_test_fail_decision ON audit.track_in_decisions");
        Assert.Equal("ALLOW", (await TiLine.Call(h, existing)).Body!.Decision);
        Assert.Equal("ALLOW", (await TiLine.Call(h, newTray)).Body!.Decision);
        Assert.Equal(2, (await Decisions(h)).Count);
        Assert.Equal(1L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.lots WHERE lot_code = 'LOT-T-0100'"));
    }

    [Fact]
    public async Task Ti_ReplayKeepsDecision()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
            VALUES ('SYS:hold1', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'Q1', 0);
            INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'lot', lot_id, 'Q1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM wip.lots WHERE lot_code = 'L-002';
            """));
        var allow1 = await TiLine.Call(h, ApiHarness.Body());
        var allow2 = await TiLine.Call(h, ApiHarness.Body());
        Assert.Equal("ALLOW", allow1.Body!.Decision);
        Assert.Equal(allow1.Bytes, allow2.Bytes);
        var reject1 = await TiLine.Call(h, ApiHarness.Body(lot: "L-002", seq: 2));
        var reject2 = await TiLine.Call(h, ApiHarness.Body(lot: "L-002", seq: 2));
        Assert.Equal("REJECT", reject1.Body!.Decision);
        Assert.Equal(reject1.Bytes, reject2.Bytes);

        var d = await Decisions(h);
        Assert.Equal(2, d.Count); // one per ledger row, none for the replays
        var ledger = await TiLine.Sql<long>(h, "SELECT txn_no FROM audit.txn_log WHERE txn_id = 'STK-3:000001'");
        Assert.Equal(ledger, d[0].TxnNo);
        Assert.Equal(("OK", (string?)null, 0), (d[0].Result, d[0].PrimaryCode, d[0].FailedMask));
        Assert.Equal(await TiLine.Sql<long>(h, "SELECT lot_id FROM wip.lots WHERE lot_code = 'L-001'"), d[0].LotId);
        Assert.Equal((short)10, d[0].OpId);
        Assert.Equal(100, d[0].FactoryAt);
        Assert.Equal("TI-4", d[0].RuleVersion);
        Assert.Null(d[0].ReasonVersion);
        Assert.Null(d[0].BypassId);
        Assert.Matches("^D-[0-9A-Z]{6}$", d[0].DecisionCode);
        Assert.Equal(DecisionLog.CodeFor(d[0].TxnNo), d[0].DecisionCode);
        // L-002: Hold and the busy slot. The equipment code is outside the twelve, so it leads but sets no bit.
        Assert.Equal(("REJECT", "EQUIPMENT_STATE", TiLine.Bit("HOLD")), (d[1].Result, d[1].PrimaryCode, d[1].FailedMask));
        using var inputs = JsonDocument.Parse(d[1].InputsJson);
        Assert.Equal("L-002", inputs.RootElement.GetProperty("lot_code").GetString());
        Assert.Equal(1, inputs.RootElement.GetProperty("holds").GetArrayLength());
    }

    // ───────────── recipe parameters and the held recipe ─────────────

    /// <summary>R-10 v1 of the mini line with two parameters (the P10 values of db/seed/line1.sql).</summary>
    static readonly (string, double)[] V1 = [("weld_energy_j", 600), ("amplitude_um", 45)];

    /// <summary>The v2 a change brings in: more energy [가정, test only].</summary>
    static readonly (string, double)[] V2 = [("weld_energy_j", 620), ("amplitude_um", 45)];

    static Task Parameters(NpgsqlConnection c, int op, int version, (string, double)[] values) => c.ExecuteAsync("""
        INSERT INTO mdm.recipe_parameters (recipe_id, parameter, target, uom)
        SELECT r.recipe_id, v.p, v.t, 'x' FROM mdm.recipes r, unnest(@names, @targets) AS v(p, t) WHERE r.op_id = @op AND r.version = @version
        """, new { op = (short)op, version, names = values.Select(x => x.Item1).ToArray(), targets = values.Select(x => x.Item2).ToArray() });

    /// <summary>An approved recipe change effective at <paramref name="at"/>: the op's open version closes and version + 1 opens with <paramref name="values"/>.</summary>
    static async Task NewVersion(ApiHarness h, int op, long at, (string, double)[] values)
    {
        await using var c = await h.Db.OpenAsync();
        var cr = await c.ExecuteScalarAsync<long>(
            "INSERT INTO mdm.master_change_requests (object_type, object_ref, requested_by, requested_at) VALUES ('recipe', @r, 'requester', @at) RETURNING change_request_id",
            new { r = $"P{op:00}", at });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'submitted' WHERE change_request_id = @cr", new { cr });
        await c.ExecuteAsync("UPDATE mdm.master_change_requests SET status = 'approved', approved_by = 'approver', approved_at = @at, effective_at = @at WHERE change_request_id = @cr", new { cr, at });
        var version = await c.ExecuteScalarAsync<int>("""
            UPDATE mdm.recipes SET valid_to = @at, closed_change_request_id = @cr WHERE op_id = @op AND valid_to IS NULL RETURNING version
            """, new { op = (short)op, at, cr });
        await c.ExecuteAsync("""
            INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
            SELECT recipe_code, version + 1, op_id, @at, @cr FROM mdm.recipes WHERE op_id = @op AND version = @version
            """, new { op = (short)op, at, cr, version });
        await Parameters(c, op, version + 1, values);
    }

    /// <summary>A Track-in of L-001 on STK-3 that reports the recipe the equipment holds.</summary>
    static string Held(long seq, long ts, int version, (string, double)[] values, string lot = "L-001", int op = 10) =>
        JsonSerializer.Serialize(new TrackInRequest($"STK-3:{seq:D6}", "STK-3", seq, lot, op, ts, RecipeHeld: version, RecipeChecksum: RecipeChecksum.Of(values)), Web);

    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Review Focus 4: a machine still holding v1 after v2 is in force is refused with RECIPE_MISMATCH (PLC 23), fail closed: no run, no lot change, a decision row
    /// with no failed_mask bit under TI-3 that records what was held and what MES expected. The same machine with v2 loaded is allowed and its run is on v2.
    /// </summary>
    [Fact]
    public async Task Stale_recipe_is_refused_at_track_in()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => Parameters(c, 10, 1, V1));
        await NewVersion(h, 10, 50, V2);
        var stale = await TiLine.Call(h, Held(1, 100, 1, V1));
        Assert.Equal("REJECT", stale.Body!.Decision);
        var reason = Assert.Single(stale.Body.Reasons);
        Assert.Equal(("RECIPE_MISMATCH", "equipment:STK-3"), (reason.Code, reason.Target));
        Assert.Equal($"recipe_version=1;checksum=0x{RecipeChecksum.Of(V1):X4}", reason.Observed);
        Assert.Equal($"recipe_version=2;checksum=0x{RecipeChecksum.Of(V2):X4}", reason.Expected);
        Assert.Equal(23, ProvingLine.Contracts.Plc.HostAnswer.RejectNumber(reason.Code));
        Assert.Equal(23, ProvingLine.Contracts.Plc.TrackInAnswer.FromResponse(System.Text.Encoding.UTF8.GetString(stale.Bytes)).RejectCode);
        Assert.Null(stale.Body.RecipeNo);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.step_results"));
        Assert.Equal("wait", await TiLine.Sql<string>(h, "SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        var d = Assert.Single(await Decisions(h));
        Assert.Equal(("REJECT", "RECIPE_MISMATCH", 0, "TI-4"), (d.Result, d.PrimaryCode, d.FailedMask, d.RuleVersion));
        using (var inputs = JsonDocument.Parse(d.InputsJson))
        {
            var o = inputs.RootElement;
            Assert.Equal((1, (int)RecipeChecksum.Of(V1), 2, (int)RecipeChecksum.Of(V2)),
                (o.GetProperty("recipe_held").GetInt32(), o.GetProperty("recipe_checksum_held").GetInt32(), o.GetProperty("recipe_version").GetInt32(), o.GetProperty("recipe_checksum").GetInt32()));
        }

        var loaded = await TiLine.Call(h, Held(2, 110, 2, V2));
        Assert.Equal("ALLOW", loaded.Body!.Decision);
        Assert.Equal(2, loaded.Body.RecipeNo);
        Assert.Equal(2, await TiLine.Sql<int>(h, "SELECT r.version FROM wip.step_results s JOIN mdm.recipes r USING (recipe_id)"));
    }

    /// <summary>
    /// The right version with other parameters (a setpoint changed on the machine, not in MES) is refused too, and so is 0/0 at an operation with a recipe
    /// (ruling G13, fail closed). A recipe without parameters has the checksum of the empty set, 0xFFFF.
    /// </summary>
    [Fact]
    public async Task Wrong_checksum_is_refused_at_track_in()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => Parameters(c, 10, 1, V1));
        var edited = await TiLine.Call(h, Held(1, 100, 1, [("weld_energy_j", 601), ("amplitude_um", 45)]));
        Assert.Equal("RECIPE_MISMATCH", Assert.Single(edited.Body!.Reasons).Code);
        var zeros = await TiLine.Call(h, JsonSerializer.Serialize(new TrackInRequest("STK-3:000002", "STK-3", 2, "L-001", 10, 100, RecipeHeld: 0, RecipeChecksum: 0), Web));
        Assert.Equal(("RECIPE_MISMATCH", "recipe_version=0;checksum=0x0000"), (Assert.Single(zeros.Body!.Reasons).Code, zeros.Body.Reasons[0].Observed));
        Assert.Equal("ALLOW", (await TiLine.Call(h, Held(3, 100, 1, V1))).Body!.Decision);

        // P20 of the mini line has no parameters: the empty set
        Assert.Equal((ushort)0xFFFF, RecipeChecksum.Of([]));
    }

    /// <summary>
    /// A request in the M0 contract (no recipe fields: the StackerV1 map has no recipe words). By default (Mes:TrackIn:AcceptUnreportedRecipe off, ruling G13,
    /// fix round 1) it is refused at an operation with a recipe, version and checksum "none". The Api test host turns the option on, as a host serving M0
    /// equipment does: then it is allowed and its decision says the comparison was skipped for that reason. Its request hash is the one it had before Task 7,
    /// so a stored M0 Track-in replays as the same request. Half a report (one field without the other) or a value past a word is a malformed request (400).
    /// </summary>
    [Fact]
    public async Task Track_in_without_a_recipe_report_is_refused_unless_the_host_accepts_it()
    {
        await using (var strict = await ApiHarness.CreateAsync(beforeStart: c => Parameters(c, 10, 1, V1), acceptUnreportedRecipe: false))
        {
            var refused = await TiLine.Call(strict, ApiHarness.Body());
            var reason = Assert.Single(refused.Body!.Reasons);
            Assert.Equal(("RECIPE_MISMATCH", "recipe_version=none;checksum=none"), (reason.Code, reason.Observed));
            Assert.Equal(0L, await TiLine.Sql<long>(strict, "SELECT count(*) FROM wip.step_results"));
            using var inputs = JsonDocument.Parse(Assert.Single(await Decisions(strict)).InputsJson);
            Assert.False(inputs.RootElement.TryGetProperty("recipe_unreported_accepted", out _));
        }

        await using var h = await ApiHarness.CreateAsync(beforeStart: c => Parameters(c, 10, 1, V1));
        Assert.Equal("ALLOW", (await TiLine.Call(h, ApiHarness.Body())).Body!.Decision);
        using (var accepted = JsonDocument.Parse((await Decisions(h))[0].InputsJson))
            Assert.True(accepted.RootElement.GetProperty("recipe_unreported_accepted").GetBoolean());
        var half = await TiLine.Call(h, JsonSerializer.Serialize(new TrackInRequest("STK-3:000002", "STK-3", 2, "L-002", 10, 100, RecipeHeld: 1), Web));
        Assert.Equal(HttpStatusCode.BadRequest, half.Code);
        var wide = await TiLine.Call(h, JsonSerializer.Serialize(new TrackInRequest("STK-3:000003", "STK-3", 3, "L-002", 10, 100, RecipeHeld: 1, RecipeChecksum: 70_000), Web));
        Assert.Equal(HttpStatusCode.BadRequest, wide.Code);

        var m0 = new TrackInRequest("STK-3:000009", "STK-3", 9, "L-001", 10, 100);
        Assert.Equal("2665C1A6", Convert.ToHexString(TrackInService.RequestHash(m0))[..8]);     // the hash before Task 7, fixed here
        Assert.NotEqual(TrackInService.RequestHash(m0), TrackInService.RequestHash(m0 with { RecipeHeld = 0, RecipeChecksum = 0 }));
    }

    /// <summary>
    /// A recipe change while a lot is in the middle of its route (decided rule, fail closed): the run already granted keeps the version it was granted with
    /// (its step_results.recipe_id) and its Track-out is accepted under v2; the change touches only Track-ins from its effective time on. At the lot's next
    /// operation a machine still on the old version is refused, and the run of a machine with the new one is on the new version.
    /// </summary>
    [Fact]
    public async Task Running_lot_is_not_affected_by_a_new_recipe()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c => { await Parameters(c, 10, 1, V1); await Parameters(c, 20, 1, [("charge_end_v", 4.2)]); });
        Assert.Equal("ALLOW", (await TiLine.Call(h, Held(1, 100, 1, V1))).Body!.Decision);
        Assert.Equal(HttpStatusCode.OK, (await h.PostStartAsync(ApiHarness.StartBody(seq: 2, ts: 150))).StatusCode);
        await NewVersion(h, 10, 160, V2);
        await NewVersion(h, 20, 160, [("charge_end_v", 4.19)]);
        var outcome = await h.PostOutAsync(ApiHarness.OutBody(seq: 3, ts: 200));
        Assert.Equal(HttpStatusCode.OK, outcome.StatusCode);
        Assert.Equal("ACCEPT", JsonDocument.Parse(await outcome.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("decision").GetString());
        Assert.Equal("D|1", await TiLine.Sql<string>(h, "SELECT s.run_state::text || '|' || r.version FROM wip.step_results s JOIN mdm.recipes r USING (recipe_id) WHERE s.op_id = 10"));

        // the next operation (P20): the machine still on P20 v1 is refused, with v2 it runs on v2
        Assert.Equal("RECIPE_MISMATCH", (await TiLine.Call(h, Held(4, 300, 1, [("charge_end_v", 4.2)], op: 20))).Body!.Reasons[0].Code);
        Assert.Equal("ALLOW", (await TiLine.Call(h, Held(5, 310, 2, [("charge_end_v", 4.19)], op: 20))).Body!.Decision);
        Assert.Equal(2, await TiLine.Sql<int>(h, "SELECT r.version FROM wip.step_results s JOIN mdm.recipes r USING (recipe_id) WHERE s.op_id = 20"));
    }

    /// <summary>P08 stacking: separator by BOM, two coils declared (J18, S10).</summary>
    static async Task StackingLine(NpgsqlConnection c)
    {
        await TiLine.Route2(c);
        await TiLine.Machine(c, "STK-1", "single", 1, 8);
        await TiLine.MaterialLot(c, "ML-SEPARATOR-01", "SEPARATOR");
        await TiLine.Bom(c, 8, "SEPARATOR");
        await TiLine.Unit(c, "COIL-C-000001", 5);
        await TiLine.Unit(c, "COIL-A-000001", 5);
    }

    [Fact]
    public async Task New_lot_created_only_on_allow()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await StackingLine(c);
            await TiLine.Machine(c, "COAT-C1", "roll", 1, 3);
            await TiLine.Machine(c, "TANK-1", "batch", 1);
            await TiLine.Machine(c, "TANK-2", "batch", 1);
            var batch = await TiLine.Unit(c, "BATCH-C-000001", 2);
            await c.ExecuteAsync("""
                INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no)
                SELECT @batch, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'TANK-1'), (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'TANK-2'), 10000, 2500, @t
                """, new { batch, t = await TiLine.Txn(c, "TrackOut") });
        });

        // P08, separator missing: refused, nothing is made, the decision has no lot.
        var refused = await TiLine.Call(h, TiLine.Req("STK-1", 1, "LOT-T-0100", 8, 500, carrier: "T-0100", inputs: ["COIL-C-000001", "COIL-A-000001"]));
        Assert.Equal("BOM_MISMATCH", Assert.Single(refused.Body!.Reasons).Code);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.lots WHERE lot_code = 'LOT-T-0100'"));
        var d = await Decisions(h);
        Assert.Null(Assert.Single(d).LotId);
        Assert.Equal((short)8, d[0].OpId);
        Assert.Equal(("REJECT", "BOM_MISMATCH", TiLine.Bit("BOM_MISMATCH")), (d[0].Result, d[0].PrimaryCode, d[0].FailedMask));

        // With the separator: allowed, and only now the tray lot exists, 24 cells on T-0100, running at P08 with its declared inputs.
        var allowed = await TiLine.Call(h, TiLine.Req("STK-1", 2, "LOT-T-0100", 8, 600, carrier: "T-0100", inputs: ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"]));
        Assert.Equal("ALLOW", allowed.Body!.Decision);
        Assert.Equal(1, allowed.Body.RecipeNo);
        var lot = await TiLine.Sql<long>(h, "SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-T-0100'");
        Assert.Equal("tray|24|24|running|2|8|1|600|T-0100", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', l.lot_kind, l.initial_qty, l.qty, l.status, l.route_id, l.step_no, l.product_id, l.opened_at, c.carrier_code)
            FROM wip.lots l JOIN wip.carriers c USING (carrier_id) WHERE l.lot_id = @lot
            """, new { lot }));
        Assert.Equal("8|24|1|A|R-08", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', s.op_id, s.qty_in, s.slot_no, s.run_state, r.recipe_code) FROM wip.step_results s JOIN mdm.recipes r USING (recipe_id) WHERE s.lot_id = @lot
            """, new { lot }));
        Assert.Equal(3L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.run_inputs i JOIN wip.step_results s USING (run_id) WHERE s.lot_id = @lot", new { lot }));
        Assert.Equal(lot, (await Decisions(h))[1].LotId);
        Assert.Equal(await TiLine.Sql<long>(h, "SELECT txn_no FROM audit.txn_log WHERE txn_id = 'STK-1:000002'"),
            await TiLine.Sql<long>(h, "SELECT in_txn_no FROM wip.step_results WHERE lot_id = @lot", new { lot }));

        // P03 makes a mother roll unit and its lot. Too early (tank transfer + 7,199 s): refused with the seconds left, and no unit is made.
        var early = await TiLine.Call(h, TiLine.Req("COAT-C1", 1, "LOT-ROLL-C-000001", 3, 17_199, newUnit: "ROLL-C-000001", inputs: ["BATCH-C-000001"]));
        Assert.Equal("MIN_TIME", Assert.Single(early.Body!.Reasons).Code);
        Assert.Equal(1L, early.Body.RetryAfterS);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.units WHERE unit_code = 'ROLL-C-000001'"));
        var roll = await TiLine.Call(h, TiLine.Req("COAT-C1", 2, "LOT-ROLL-C-000001", 3, 17_200, newUnit: "ROLL-C-000001", inputs: ["BATCH-C-000001"]));
        Assert.Equal("ALLOW", roll.Body!.Decision);
        Assert.Equal("3|17200|roll|3000|running|3", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', u.unit_rank, u.born_at, l.lot_kind, l.initial_qty, l.status, l.step_no)
            FROM wip.lots l JOIN wip.units u USING (unit_id) WHERE l.lot_code = 'LOT-ROLL-C-000001'
            """));
        Assert.Equal(await TiLine.Sql<long>(h, "SELECT txn_no FROM audit.txn_log WHERE txn_id = 'COAT-C1:000002'"),
            await TiLine.Sql<long>(h, "SELECT born_txn_no FROM wip.units WHERE unit_code = 'ROLL-C-000001'"));
        Assert.Equal("BATCH-C-000001", await TiLine.Sql<string>(h, """
            SELECT u.unit_code FROM wip.run_inputs i JOIN wip.units u ON u.unit_id = i.input_unit_id JOIN wip.step_results s USING (run_id) JOIN wip.lots l USING (lot_id)
            WHERE l.lot_code = 'LOT-ROLL-C-000001'
            """));
    }

    [Fact]
    public async Task Held_input_coil_rejects_HOLD()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await StackingLine(c);
            await TiLine.HoldUnit(c, "COIL-C-000001");
        });
        var r = await TiLine.Call(h, TiLine.Req("STK-1", 1, "LOT-T-0100", 8, 500, carrier: "T-0100", inputs: ["COIL-C-000001", "COIL-A-000001", "ML-SEPARATOR-01"]));
        var reason = Assert.Single(r.Body!.Reasons);
        Assert.Equal("HOLD", reason.Code);
        Assert.Contains("scope=unit", reason.Observed);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.lots WHERE lot_code = 'LOT-T-0100'"));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.run_inputs"));
        var d = Assert.Single(await Decisions(h));
        Assert.Equal(("REJECT", "HOLD", TiLine.Bit("HOLD")), (d.Result, d.PrimaryCode, d.FailedMask));
    }

    [Fact]
    public async Task Equipment_hold_rejects_EQP_HOLD()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c => await c.ExecuteAsync("""
            INSERT INTO qual.holds (hold_kind, scope_kind, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'equipment', 'equipment', equipment_id, 'E1', 'qa', 0, @t FROM mdm.equipment WHERE equipment_code = 'STK-3'
            """, new { t = await TiLine.Txn(c, "Hold", "E1") }));
        var r = await TiLine.Call(h, ApiHarness.Body());
        var reason = Assert.Single(r.Body!.Reasons);
        Assert.Equal("EQP_HOLD", reason.Code);
        Assert.Equal("equipment:STK-3", reason.Target);
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.step_results"));
        var d = Assert.Single(await Decisions(h));
        Assert.Equal(("REJECT", "EQP_HOLD", TiLine.Bit("EQP_HOLD")), (d.Result, d.PrimaryCode, d.FailedMask));
    }

    [Fact]
    public async Task Max_time_reject_places_qtime_hold()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            await TiLine.Machine(c, "RACK-01", "long", 28, 14);
            await TiLine.Machine(c, "DEG-1", "single", 1, 17);
            await TiLine.Machine(c, "COAT-C1", "roll", 1, 3);
            await TiLine.Machine(c, "TANK-1", "batch", 1);
            await TiLine.Machine(c, "TANK-2", "batch", 1);
            var lot = await TiLine.TrayLot(c, "LOT-T-0200", "T-0200", 14, 2);
            await TiLine.DoneRun(c, lot, 12, "STK-3", 1_000, 2);
            var batch = await TiLine.Unit(c, "BATCH-C-000009", 2);
            await c.ExecuteAsync("""
                INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no)
                SELECT @batch, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'TANK-1'), (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'TANK-2'), 5000, 2500, @t
                """, new { batch, t = await TiLine.Txn(c, "TrackOut") });
        });
        const string Holds = "SELECT count(*) FROM qual.holds WHERE reason_code = 'Q-TIME'";
        const string HoldTxns = "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Hold' AND source_kind = 'SYS' AND reason_code = 'Q-TIME'";

        // P14, 259,201 s after the P12 Track-out: refused, and the same transaction holds the lot (lot scope, J29) under its own number (J37).
        var first = await TiLine.Call(h, TiLine.Req("RACK-01", 1, "LOT-T-0200", 14, 260_201, slot: 3));
        Assert.Equal("MAX_TIME", Assert.Single(first.Body!.Reasons).Code);
        Assert.Equal(1L, await TiLine.Sql<long>(h, Holds));
        Assert.Equal("quality|lot|LOT-T-0200|active|260201", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', h.hold_kind, h.scope_kind, l.lot_code, h.status, h.placed_at) FROM qual.holds h JOIN wip.lots l USING (lot_id) WHERE h.reason_code = 'Q-TIME'
            """));
        Assert.Equal("SYS-Hold-LOT-T-0200-14-260201|LOT-T-0200|system", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', t.txn_id, t.unit_ref, t.actor_role) FROM qual.holds h JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no WHERE h.reason_code = 'Q-TIME'
            """));
        Assert.Equal(1L, await TiLine.Sql<long>(h, HoldTxns));

        // Refused again: now also by the Hold, but no second Hold for the same reason.
        var second = await TiLine.Call(h, TiLine.Req("RACK-01", 2, "LOT-T-0200", 14, 260_301, slot: 3));
        Assert.Equal(new[] { "HOLD", "MAX_TIME" }, second.Body!.Reasons.Select(r => r.Code));
        Assert.Equal(1L, await TiLine.Sql<long>(h, Holds));
        Assert.Equal(1L, await TiLine.Sql<long>(h, HoldTxns));

        // Quality releases it, the tray goes on to P17 and overstays P15 -> P17 too: a second Q-TIME Hold under another number.
        await using (var c = await h.Db.OpenAsync())
        {
            var rel = await TiLine.Txn(c, "Release", "REL-OK");
            await c.ExecuteAsync("UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = 260400, released_txn_no = @rel", new { rel });
            var lot = await c.ExecuteScalarAsync<long>("SELECT lot_id FROM wip.lots WHERE lot_code = 'LOT-T-0200'");
            await TiLine.DoneRun(c, lot, 15, "RACK-01", 300_000, 2);
            await c.ExecuteAsync("UPDATE wip.lots SET step_no = 17 WHERE lot_id = @lot", new { lot });
        }
        var third = await TiLine.Call(h, TiLine.Req("DEG-1", 1, "LOT-T-0200", 17, 559_201));
        Assert.Equal("MAX_TIME", Assert.Single(third.Body!.Reasons).Code);
        Assert.Equal(2L, await TiLine.Sql<long>(h, Holds));
        Assert.Equal(1L, await TiLine.Sql<long>(h, Holds + " AND status = 'active'"));
        Assert.Equal(1L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.txn_log WHERE txn_id = 'SYS-Hold-LOT-T-0200-17-559201'"));

        // P03 has no lot yet: the Hold goes on the declared slurry batch unit, 43,201 s after its tank transfer.
        var p03 = await TiLine.Call(h, TiLine.Req("COAT-C1", 1, "LOT-ROLL-C-000009", 3, 48_201, newUnit: "ROLL-C-000009", inputs: ["BATCH-C-000009"]));
        Assert.Equal("MAX_TIME", Assert.Single(p03.Body!.Reasons).Code);
        Assert.Equal("quality|unit|BATCH-C-000009|SYS-Hold-BATCH-C-000009-3-48201", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', h.hold_kind, h.scope_kind, u.unit_code, t.txn_id)
            FROM qual.holds h JOIN wip.units u USING (unit_id) JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no WHERE h.reason_code = 'Q-TIME'
            """));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM wip.lots WHERE lot_code = 'LOT-ROLL-C-000009'"));
        var p03again = await TiLine.Call(h, TiLine.Req("COAT-C1", 2, "LOT-ROLL-C-000009", 3, 48_301, newUnit: "ROLL-C-000009", inputs: ["BATCH-C-000009"]));
        Assert.Equal(new[] { "HOLD", "MAX_TIME" }, p03again.Body!.Reasons.Select(r => r.Code));
        Assert.Equal(3L, await TiLine.Sql<long>(h, Holds));
    }

    [Fact]
    public async Task Max_time_on_a_running_lot_places_no_hold()
    {
        // The lot started inside its window. A second Track-in with a new number long after (a stray resend) is refused, MAX_TIME included,
        // but it must not hold a lot that is already being worked.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            await TiLine.Machine(c, "RACK-01", "long", 28, 14);
            var lot = await TiLine.TrayLot(c, "LOT-T-0201", "T-0201", 14, 1);
            await TiLine.DoneRun(c, lot, 12, "STK-3", 1_000, 1);
        });
        Assert.Equal("ALLOW", (await TiLine.Call(h, TiLine.Req("RACK-01", 1, "LOT-T-0201", 14, 101_000, slot: 3))).Body!.Decision);
        var stray = await TiLine.Call(h, TiLine.Req("RACK-01", 2, "LOT-T-0201", 14, 301_000, slot: 4));
        Assert.Equal(new[] { "ALREADY_RUNNING", "STEP_MISMATCH", "MAX_TIME" }, stray.Body!.Reasons.Select(r => r.Code));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM qual.holds"));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Hold'"));
    }

    [Fact]
    public async Task Unknown_operation_is_400_and_stores_nothing()
    {
        // The decision row points at mdm.operations, so an operation number that is not there is a malformed request, answered before anything is written.
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostAsync(ApiHarness.Body(op: 99));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("opId 99", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.txn_log"));
    }

    [Fact]
    public async Task Dry_batch_group_lands_on_the_run()
    {
        // P06: every slit roll of one vacuum dryer load names the same dry batch; the number ends the code (run_group_id is set only here, 0003 grants no UPDATE of it).
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            await TiLine.Machine(c, "VD-1", "batch", 16, 6);
            var roll = await TiLine.Unit(c, "SLIT-C-000007", 4);
            await c.ExecuteAsync("INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id) VALUES ('LOT-SLIT-C-000007', 'roll', 1, 2, 6, 750, 750, 0, @roll)",
                new { roll });
        });
        var json = JsonSerializer.Serialize(new TrackInRequest("VD-1:000001", "VD-1", 1, "LOT-SLIT-C-000007", 6, 500, SlotNo: 5, GroupCode: "DRY-000012"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("ALLOW", (await TiLine.Call(h, json)).Body!.Decision);
        Assert.Equal("12|5", await TiLine.Sql<string>(h, "SELECT concat_ws('|', run_group_id, slot_no) FROM wip.step_results"));
    }

    [Fact]
    public async Task Notching_trackin_judges_the_mounted_die_by_its_own_link()
    {
        // NOTCH-C1: DIE-C1-A mounted and linked to the tool_strokes plan for this machine and this die (S11).
        // NOTCH-C2: DIE-C2-A mounted; links exist, but one is for DIE-C2-A on NOTCH-C1 and one for DIE-C1-A on NOTCH-C2: neither matches both, so no limit (F1 path).
        // NOTCH-A1: no die mounted.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            foreach (var n in new[] { "NOTCH-C1", "NOTCH-C2", "NOTCH-A1" }) await TiLine.Machine(c, n, "roll", 1, 7);
            await TiLine.Unit(c, "SLIT-C-000001", 4);
            await c.ExecuteAsync("""
                INSERT INTO eqp.tools (tool_code, tool_type, strokes_used) VALUES ('DIE-C1-A', 'notching_die', 1970001), ('DIE-C2-A', 'notching_die', 9000000);
                UPDATE eqp.tools SET status = 'mounted';
                INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code)
                SELECT e.equipment_id, t.tool_id, 0, 'seed', 'TOOL-PM' FROM mdm.equipment e JOIN eqp.tools t ON t.tool_code = 'DIE-' || substr(e.equipment_code, 7) || '-A';
                INSERT INTO mdm.control_plans (op_id, characteristic, version, valid_from, change_request_id)
                SELECT 7, 'tool_strokes', 1, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                INSERT INTO mdm.spec_limits (op_id, characteristic, usl, valid_from, change_request_id)
                SELECT 7, 'tool_strokes', 2000000, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                INSERT INTO mdm.control_plan_links (plan_id, equipment_id, tool_id, valid_from, change_request_id)
                SELECT p.plan_id, e.equipment_id, t.tool_id, s.effective_at, s.change_request_id
                FROM mdm.control_plans p, mdm.master_change_requests s, (VALUES ('NOTCH-C1', 'DIE-C1-A'), ('NOTCH-C1', 'DIE-C2-A'), ('NOTCH-C2', 'DIE-C1-A')) v(eq, tool)
                JOIN mdm.equipment e ON e.equipment_code = v.eq JOIN eqp.tools t ON t.tool_code = v.tool
                WHERE s.object_type = 'seed';
                """);
        });
        static string Coil(string eq, long seq, string n, string? tool) =>
            TiLine.Req(eq, seq, $"LOT-COIL-C-00000{n}", 7, 1000 + seq, tool: tool, newUnit: $"COIL-C-00000{n}", inputs: ["SLIT-C-000001"]);

        // 1,970,001 + 30,000 > 2,000,000.
        Assert.Equal("TOOL_LIMIT", Assert.Single((await TiLine.Call(h, Coil("NOTCH-C1", 1, "1", "DIE-C1-A"))).Body!.Reasons).Code);
        // One stroke fewer and it fits exactly; the run carries the die, the new coil lot 30,000 sheets.
        await TiLine.Exec(h, "UPDATE eqp.tools SET strokes_used = 1970000 WHERE tool_code = 'DIE-C1-A'");
        Assert.Equal("ALLOW", (await TiLine.Call(h, Coil("NOTCH-C1", 2, "1", "DIE-C1-A"))).Body!.Decision);
        Assert.Equal("DIE-C1-A|coil|30000|5", await TiLine.Sql<string>(h, """
            SELECT concat_ws('|', t.tool_code, l.lot_kind, l.initial_qty, u.unit_rank)
            FROM wip.step_results s JOIN eqp.tools t USING (tool_id) JOIN wip.lots l USING (lot_id) JOIN wip.units u ON u.unit_id = l.unit_id WHERE l.lot_code = 'LOT-COIL-C-000001'
            """));

        // The request names a die that is not the mounted one: cannot judge, refused.
        Assert.Equal("CHECK_FAILED", Assert.Single((await TiLine.Call(h, Coil("NOTCH-C2", 1, "2", "DIE-C1-A"))).Body!.Reasons).Code);
        // No link for this machine and this die: 9,000,000 strokes and still allowed, with the missing limit on record.
        Assert.Equal("ALLOW", (await TiLine.Call(h, Coil("NOTCH-C2", 2, "2", "DIE-C2-A"))).Body!.Decision);
        // No die mounted at all.
        var bare = await TiLine.Call(h, Coil("NOTCH-A1", 1, "3", null));
        Assert.Equal("CHECK_FAILED", Assert.Single(bare.Body!.Reasons).Code);
        Assert.Contains("mounted_tool=none", bare.Body.Reasons[0].Observed);

        var d = await Decisions(h);
        Assert.Equal(new[] { "TOOL_LIMIT", null, "CHECK_FAILED", null, "CHECK_FAILED" }, d.Select(x => x.PrimaryCode));
        Assert.Equal(new[] { TiLine.Bit("TOOL_LIMIT"), 0, 0, 0, 0 }, d.Select(x => x.FailedMask));
        Assert.Equal(2_000_000d, JsonDocument.Parse(d[1].InputsJson).RootElement.GetProperty("tool_limit").GetDouble());
        Assert.Equal("none", JsonDocument.Parse(d[3].InputsJson).RootElement.GetProperty("tool_limit").GetString());
    }

    [Fact]
    public async Task Missing_recipe_is_NO_RECIPE_not_500()
    {
        // Until Task 5 a missing recipe threw (500). It is a condition: decided, stored, refused.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await c.ExecuteAsync("""
                INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 3, 9);
                INSERT INTO mdm.equipment_capabilities (equipment_id, op_id, valid_from, change_request_id)
                SELECT e.equipment_id, 9, s.effective_at, s.change_request_id FROM mdm.equipment e, mdm.master_change_requests s WHERE e.equipment_code = 'STK-3' AND s.object_type = 'seed';
                """);
            var unit = await TiLine.Unit(c, "U-L-009", 2);
            await c.ExecuteAsync("INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id) VALUES ('L-009', 'batch', 1, 1, 3, 10, 10, 0, @unit)",
                new { unit });
        });
        var r = await TiLine.Call(h, ApiHarness.Body(lot: "L-009", op: 9));
        Assert.Equal(HttpStatusCode.OK, r.Code);
        Assert.Equal("NO_RECIPE", Assert.Single(r.Body!.Reasons).Code);
        Assert.Equal(1L, await TiLine.Sql<long>(h, "SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
    }

    [Fact]
    public async Task Single_machine_trackin_puts_the_tray_on_its_port()
    {
        // J20, J34: a tray a crane already put on the port stays as it is; a tray elsewhere (or nowhere: off a conveyor) is moved onto the port.
        // A port another tray still holds refuses the Track-in; it is the machine that cannot take work.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await TiLine.Route2(c);
            foreach (var m in new[] { "TAB-1", "TAB-2", "TAB-3" }) await TiLine.Machine(c, m, "single", 1, 10);
            await TiLine.Machine(c, "STK-1", "single", 1, 8);
            await c.ExecuteAsync("""
                INSERT INTO mcs.locations (location_code, location_kind, equipment_id)
                SELECT equipment_code || '-PORT', 'equipment_port', equipment_id FROM mdm.equipment WHERE equipment_code IN ('TAB-1', 'TAB-2', 'TAB-3', 'STK-1');
                INSERT INTO mcs.locations (location_code, location_kind) VALUES ('RACK-01-P01', 'rack_position');
                """);
            await TiLine.TrayLot(c, "LOT-T-0301", "T-0301", 10, 1);
            await TiLine.TrayLot(c, "LOT-T-0302", "T-0302", 10, 1);
            await TiLine.TrayLot(c, "LOT-T-0303", "T-0303", 10, 1);
            await c.ExecuteAsync("""
                INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at)
                SELECT c.carrier_id, l.location_id, 50 FROM (VALUES ('T-0301', 'TAB-1-PORT'), ('T-0302', 'RACK-01-P01'), ('T-0399', 'TAB-3-PORT')) v(tray, loc)
                JOIN wip.carriers c ON c.carrier_code = v.tray JOIN mcs.locations l ON l.location_code = v.loc;
                """);
        });
        const string Open = """
            SELECT string_agg(c.carrier_code || '@' || l.location_code || ':' || p.from_at, ',' ORDER BY c.carrier_code)
            FROM mcs.carrier_placements p JOIN wip.carriers c USING (carrier_id) JOIN mcs.locations l USING (location_id) WHERE p.to_at IS NULL
            """;
        Assert.Equal("ALLOW", (await TiLine.Call(h, TiLine.Req("TAB-1", 1, "LOT-T-0301", 10, 200))).Body!.Decision);
        Assert.Equal("ALLOW", (await TiLine.Call(h, TiLine.Req("TAB-2", 1, "LOT-T-0302", 10, 200))).Body!.Decision);
        Assert.Equal("ALLOW", (await TiLine.Call(h, TiLine.Req("STK-1", 1, "LOT-T-0100", 8, 300, carrier: "T-0100"))).Body!.Decision);
        var held = await TiLine.Call(h, TiLine.Req("TAB-3", 1, "LOT-T-0303", 10, 200));
        Assert.Equal("EQUIPMENT_STATE", Assert.Single(held.Body!.Reasons).Code);
        Assert.Contains("T-0399", held.Body.Reasons[0].Observed);
        Assert.Equal("T-0100@STK-1-PORT:300,T-0301@TAB-1-PORT:50,T-0302@TAB-2-PORT:200,T-0399@TAB-3-PORT:50", await TiLine.Sql<string>(h, Open));
        Assert.Equal(200L, await TiLine.Sql<long>(h, """
            SELECT p.to_at FROM mcs.carrier_placements p JOIN mcs.locations l USING (location_id) WHERE l.location_code = 'RACK-01-P01'
            """));
    }
}
