using Dapper;
using Npgsql;

namespace Db.Tests;

/// <summary>
/// Migration 0003: the wip, eqp, mcs, qual, audit and inv tables. Every refusal is asserted by SQLSTATE and by the name of the constraint
/// that stopped it, so a rule that is renamed or dropped fails here. Each refusal has a matching case that is let through.
/// </summary>
public class WipSchemaTests
{
    const string Hash = "decode(repeat('00', 32), 'hex')";
    static int _n;
    static int Next() => Interlocked.Increment(ref _n);

    static PostgresException Pg(Exception e) => Assert.IsType<PostgresException>(e);

    static async Task<PostgresException> Fails(NpgsqlConnection c, string sql, object? args = null)
        => Pg(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync(sql, args)));

    static async Task Refused(NpgsqlConnection c, string sql, object? args, string sqlState, string constraint)
    {
        var e = await Fails(c, sql, args);
        Assert.Equal(sqlState, e.SqlState);
        Assert.Equal(constraint, e.ConstraintName);
    }

    /// <summary>A migrated database with the shared test seed loaded and one two-step route, as admin.</summary>
    static async Task<(TestDb db, NpgsqlConnection c)> Open()
    {
        var db = await TestDb.CreateAsync();
        var c = await db.OpenAsync();
        await MiniLine.LoadAsync(c);
        await c.ExecuteAsync("INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 8), (1, 2, 9)");
        return (db, c);
    }

    static Task<long> Txn(NpgsqlConnection c, string kind = "MasterChange", string? reason = null) => c.ExecuteScalarAsync<long>(
        $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) VALUES (@id, @kind, 'SYS', {Hash}, '{{}}', 't', 'system', @reason, 0) RETURNING txn_no",
        new { id = "SYS:" + Next(), kind, reason });

    static Task<long> Unit(NpgsqlConnection c, int rank) => c.ExecuteScalarAsync<long>(
        "INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES (@code, @rank, 0) RETURNING unit_id", new { code = $"U-{rank}-{Next()}", rank });

    static Task<short> Equipment(NpgsqlConnection c, string code) => c.ExecuteScalarAsync<short>("SELECT equipment_id FROM mdm.equipment WHERE equipment_code = @code", new { code });
    static Task<int> Carrier(NpgsqlConnection c, int n) => c.ExecuteScalarAsync<int>("SELECT carrier_id FROM wip.carriers WHERE carrier_code = @code", new { code = $"T-{n:D4}" });
    static Task<int> Recipe(NpgsqlConnection c) => c.ExecuteScalarAsync<int>("SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-08'");

    static Task<int> Location(NpgsqlConnection c, string kind = "rack_position") => c.ExecuteScalarAsync<int>(
        "INSERT INTO mcs.locations (location_code, location_kind) VALUES (@code, @kind) RETURNING location_id", new { code = $"LOC-{Next()}", kind });

    static Task<int> Tool(NpgsqlConnection c) => c.ExecuteScalarAsync<int>(
        "INSERT INTO eqp.tools (tool_code, tool_type) VALUES (@code, 'die') RETURNING tool_id", new { code = $"DIE-{Next()}" });

    /// <summary>A tray lot that owns carrier T-000n.</summary>
    static Task<long> TrayLot(NpgsqlConnection c, int n, int qty = 10) => c.ExecuteScalarAsync<long>("""
        INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
        VALUES (@code, 'tray', 1, 1, 1, @qty, @qty, 0, (SELECT carrier_id FROM wip.carriers WHERE carrier_code = @carrier)) RETURNING lot_id
        """, new { code = $"LOT-{Next()}", qty, carrier = $"T-{n:D4}" });

    static async Task<long> Run(NpgsqlConnection c, long lot, string equipment = "STK-3", int op = 8)
    {
        var eq = await Equipment(c, equipment);
        var recipe = await Recipe(c);
        var txn = await Txn(c, "TrackIn");
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
            VALUES (@lot, @op, @eq, @recipe, 10, @txn, 1) RETURNING run_id
            """, new { lot, op, eq, recipe, txn });
    }

    static async Task<long> Hold(NpgsqlConnection c, string scope, long? unit = null, long? lot = null, short? equipment = null)
    {
        var txn = await Txn(c, "Hold", "Q-BURR");
        return await c.ExecuteScalarAsync<long>(
            "INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, lot_id, equipment_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality', @scope, @unit, @lot, @equipment, 'Q-BURR', 't', 1, @txn) RETURNING hold_id",
            new { scope, unit, lot, equipment, txn });
    }

    static async Task<long> Cell(NpgsqlConnection c)
    {
        var stack = await Unit(c, 6);
        var cell = await Unit(c, 7);
        await c.ExecuteAsync("INSERT INTO wip.cells (cell_id, stack_id) VALUES (@cell, @stack)", new { cell, stack });
        return cell;
    }

    // ───────────── the tables exist and are described ─────────────

    [Fact]
    public async Task The_22_new_tables_are_in_the_catalog_and_pass_the_lint()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var expected = new[]
        {
            "wip.units", "wip.material_lots", "wip.cells", "wip.material_edges", "wip.carriers", "wip.carrier_bindings", "wip.cell_results", "wip.run_inputs", "wip.unit_scraps", "wip.vessel_transfers",
            "eqp.tool_changes", "eqp.state_events", "eqp.alarms", "eqp.pm_schedules",
            "mcs.locations", "mcs.carrier_placements", "mcs.transport_jobs",
            "qual.first_article_results", "audit.track_in_decisions",
            "inv.outbound_orders", "inv.shipments", "inv.shipment_items",
        };
        Assert.Equal(22, expected.Length);
        var inCatalog = (await c.QueryAsync<string>("SELECT table_name FROM ops.table_catalog")).ToHashSet();
        Assert.Empty(expected.Except(inCatalog));
        foreach (var t in expected) Assert.NotNull(await c.ExecuteScalarAsync<string?>("SELECT to_regclass(@t)::text", new { t }));
        Assert.Equal(["wip.cell_results_default", "wip.cell_results_p00000", "wip.cell_results_p00007", "wip.cell_results_p00014", "wip.cell_results_p00021", "wip.cell_results_p00028"],
            (await c.QueryAsync<string>("SELECT inhrelid::regclass::text FROM pg_inherits WHERE inhparent = 'wip.cell_results'::regclass ORDER BY 1")).ToArray());
        Assert.Empty(await Plant.Migrator.SchemaLint.RunAsync(c));
    }

    // ───────────── caller 1: carriers and bindings ─────────────

    [Fact]
    public async Task Unit_in_two_bindings_at_once()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var unit = await Unit(c, 7);
        var a = await Carrier(c, 1); var b = await Carrier(c, 2);
        const string Bind = "INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at, to_at) VALUES (@carrier, @pos, @unit, @from, @to)";
        await c.ExecuteAsync(Bind, new { carrier = a, pos = 1, unit, from = 0, to = (long?)null });
        await Refused(c, Bind, new { carrier = b, pos = 1, unit, from = 5, to = (long?)null }, "23P01", "ex_carrier_bindings_unit");
        // Let through: the unit leaves the first tray at 10 and goes into the second at 10.
        await c.ExecuteAsync("UPDATE wip.carrier_bindings SET to_at = 10 WHERE carrier_id = @a", new { a });
        Assert.Equal(1, await c.ExecuteAsync(Bind, new { carrier = b, pos = 1, unit, from = 10, to = (long?)null }));
    }

    [Fact]
    public async Task Two_units_in_one_slot()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var u1 = await Unit(c, 7); var u2 = await Unit(c, 7); var carrier = await Carrier(c, 1);
        const string Bind = "INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) VALUES (@carrier, @pos, @unit, 0)";
        await c.ExecuteAsync(Bind, new { carrier, pos = 1, unit = u1 });
        await Refused(c, Bind, new { carrier, pos = 1, unit = u2 }, "23P01", "ex_carrier_bindings_slot");
        Assert.Equal(1, await c.ExecuteAsync(Bind, new { carrier, pos = 2, unit = u2 })); // another slot of the same tray is fine
        Assert.Equal("ck_carrier_bindings_position", (await Fails(c, Bind, new { carrier, pos = 25, unit = await Unit(c, 7) })).ConstraintName);
    }

    [Fact]
    public async Task Tray_in_two_places()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var carrier = await Carrier(c, 1);
        var l1 = await Location(c); var l2 = await Location(c);
        const string Place = "INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at, to_at) VALUES (@carrier, @loc, @from, @to)";
        await c.ExecuteAsync(Place, new { carrier, loc = l1, from = 0, to = (long?)null });
        await Refused(c, Place, new { carrier, loc = l2, from = 5, to = (long?)null }, "23P01", "ex_carrier_placements_carrier");
        await c.ExecuteAsync("UPDATE mcs.carrier_placements SET to_at = 10", new { });
        Assert.Equal(1, await c.ExecuteAsync(Place, new { carrier, loc = l2, from = 10, to = (long?)null }));
        Assert.Equal("ck_carrier_placements_range", (await Fails(c, Place, new { carrier = await Carrier(c, 2), loc = l1, from = 20, to = (long?)20 })).ConstraintName);
    }

    [Fact]
    public async Task Two_trays_one_location()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var t1 = await Carrier(c, 1); var t2 = await Carrier(c, 2);
        var loc = await Location(c);
        const string Place = "INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at) VALUES (@carrier, @loc, @from)";
        await c.ExecuteAsync(Place, new { carrier = t1, loc, from = 0 });
        await Refused(c, Place, new { carrier = t2, loc, from = 5 }, "23P01", "ex_carrier_placements_location");
        await c.ExecuteAsync("UPDATE mcs.carrier_placements SET to_at = 10");
        Assert.Equal(1, await c.ExecuteAsync(Place, new { carrier = t2, loc, from = 10 }));
    }

    [Fact]
    public async Task Location_zone_belongs_to_warehouse_slots_only()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO mcs.locations (location_code, location_kind, wms_zone) VALUES ('WH-1', 'warehouse_slot', 'finished')"));
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO mcs.locations (location_code, location_kind) VALUES ('RACK-1', 'rack_position')"));
        await Refused(c, "INSERT INTO mcs.locations (location_code, location_kind) VALUES ('WH-2', 'warehouse_slot')", null, "23514", "ck_locations_zone_kind");
        await Refused(c, "INSERT INTO mcs.locations (location_code, location_kind, wms_zone) VALUES ('RACK-2', 'rack_position', 'raw')", null, "23514", "ck_locations_zone_kind");
        await Refused(c, "INSERT INTO mcs.locations (location_code, location_kind) VALUES ('RACK-1', 'rack_position')", null, "23505", "uq_locations_code");
    }

    // ───────────── equipment history ─────────────

    [Fact]
    public async Task Tool_on_two_machines()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var a = await Equipment(c, "STK-3"); var b = await Equipment(c, "STK-01");
        var die1 = await Tool(c); var die2 = await Tool(c);
        const string Mount = "INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, removed_at, actor, reason_code) VALUES (@eq, @tool, @at, @removed, 't', 'TOOL-PM')";
        await c.ExecuteAsync(Mount, new { eq = a, tool = die1, at = 0, removed = (long?)null });
        await Refused(c, Mount, new { eq = b, tool = die1, at = 5, removed = (long?)null }, "23P01", "ex_tool_changes_tool");          // the same die on a second machine
        await Refused(c, Mount, new { eq = a, tool = die2, at = 5, removed = (long?)null }, "23P01", "ex_tool_changes_equipment");     // a second die on the same machine
        Assert.Equal("ck_tool_changes_range", (await Fails(c, Mount, new { eq = b, tool = die2, at = 9, removed = (long?)9 })).ConstraintName);
        // Let through: the die comes off at 10 and a different die goes on the machine at 10.
        await c.ExecuteAsync("UPDATE eqp.tool_changes SET removed_at = 10");
        Assert.Equal(1, await c.ExecuteAsync(Mount, new { eq = a, tool = die2, at = 10, removed = (long?)null }));
    }

    [Fact]
    public async Task Current_tools_lists_only_dies_that_are_still_mounted()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var a = await Equipment(c, "STK-3");
        var die = await Tool(c);
        await c.ExecuteAsync("INSERT INTO eqp.tool_changes (equipment_id, tool_id, changed_at, actor, reason_code) VALUES (@a, @die, 0, 't', 'TOOL-PM')", new { a, die });
        Assert.Equal([(a, die)], (await c.QueryAsync<(short, int)>("SELECT equipment_id, tool_id FROM eqp.current_tools")).ToArray());
        await c.ExecuteAsync("UPDATE eqp.tool_changes SET removed_at = 10");
        Assert.Empty(await c.QueryAsync("SELECT * FROM eqp.current_tools"));
    }

    [Fact]
    public async Task Alarms_and_pm_schedules_keep_their_order_and_uniqueness()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var eq = await Equipment(c, "STK-3");
        const string Alarm = "INSERT INTO eqp.alarms (equipment_id, alarm_code, priority, raised_at, acked_at) VALUES (@eq, 'TI_TIMEOUT', @priority, 100, @acked)";
        Assert.Equal(1, await c.ExecuteAsync(Alarm, new { eq, priority = 2, acked = (long?)150 }));
        await Refused(c, Alarm, new { eq, priority = 5, acked = (long?)150 }, "23514", "ck_alarms_priority");
        await Refused(c, Alarm, new { eq, priority = 2, acked = (long?)50 }, "23514", "ck_alarms_order");
        const string Pm = "INSERT INTO eqp.pm_schedules (equipment_id, due_at) VALUES (@eq, @due)";
        await c.ExecuteAsync(Pm, new { eq, due = 1000 });
        await Refused(c, Pm, new { eq, due = 1000 }, "23505", "uq_pm_schedules");
        Assert.Equal(1, await c.ExecuteAsync(Pm, new { eq, due = 2000 }));
    }

    // ───────────── genealogy ─────────────

    [Fact]
    public async Task Edge_backwards_or_off_grammar()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var coil = await Unit(c, 5); var stack = await Unit(c, 6); var cell = await Unit(c, 7); var roll = await Unit(c, 3);
        const string Edge = "INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at) VALUES (@parent, @child, @pr, @cr, 1, 0)";
        // backwards: a stack cannot be the parent of a coil
        await Refused(c, Edge, new { parent = stack, child = coil, pr = 6, cr = 5 }, "23514", "ck_material_edges_forward");
        // forward but not in the grammar: a coil goes into a stack, never straight into a cell
        await Refused(c, Edge, new { parent = coil, child = cell, pr = 5, cr = 7 }, "23503", "fk_material_edges_grammar");
        // the ranks written on the edge must be the real ranks of the two units
        await Refused(c, Edge, new { parent = roll, child = stack, pr = 5, cr = 6 }, "23503", "fk_material_edges_parent_rank");
        Assert.Equal(1, await c.ExecuteAsync(Edge, new { parent = coil, child = stack, pr = 5, cr = 6 }));
        Assert.Equal("ck_material_edges_qty", (await Fails(c, "INSERT INTO wip.material_edges (parent_id, child_id, parent_rank, child_rank, qty, occurred_at) VALUES (@p, @s, 6, 7, 0, 0)", new { p = stack, s = cell })).ConstraintName);
    }

    [Fact]
    public async Task Cell_two_stacks()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var stack = await Unit(c, 6); var c1 = await Unit(c, 7); var c2 = await Unit(c, 7);
        const string Make = "INSERT INTO wip.cells (cell_id, stack_id) VALUES (@cell, @stack)";
        await c.ExecuteAsync(Make, new { cell = c1, stack });
        await Refused(c, Make, new { cell = c2, stack }, "23505", "uq_cells_stack");
        Assert.Equal(1, await c.ExecuteAsync(Make, new { cell = c2, stack = await Unit(c, 6) }));
    }

    [Fact]
    public async Task Unit_codes_are_unique_and_rank_must_exist()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        await c.ExecuteAsync("INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('CELL-1', 7, 0)");
        await Refused(c, "INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('CELL-1', 7, 0)", null, "23505", "uq_units_code");
        await Refused(c, "INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('X-1', 8, 0)", null, "23503", "fk_units_rank");
    }

    [Fact]
    public async Task Scrap_is_once_per_unit_and_vessel_transfer_must_move()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var unit = await Unit(c, 7); var batch = await Unit(c, 2);
        var a = await Equipment(c, "STK-3"); var b = await Equipment(c, "STK-01");
        var txn = await Txn(c);
        const string Scrap = "INSERT INTO wip.unit_scraps (unit_id, scrapped_at, reason_code) VALUES (@unit, 5, 'SCR-NG')";
        await c.ExecuteAsync(Scrap, new { unit });
        Assert.Equal("23505", (await Fails(c, Scrap, new { unit })).SqlState); // the primary key: a unit is scrapped once
        await Refused(c, "INSERT INTO wip.unit_scraps (unit_id, scrapped_at, reason_code) VALUES (@unit, 5, 'NOPE')", new { unit = await Unit(c, 7) }, "23503", "fk_unit_scraps_reason");
        const string Move = "INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no) VALUES (@batch, @from, @to, 5, @qty, @txn)";
        Assert.Equal(1, await c.ExecuteAsync(Move, new { batch, from = a, to = b, qty = 10.5m, txn }));
        await Refused(c, Move, new { batch, from = a, to = a, qty = 10.5m, txn }, "23514", "ck_vessel_transfers_diff");
        await Refused(c, Move, new { batch, from = a, to = b, qty = 0m, txn }, "23514", "ck_vessel_transfers_qty");
    }

    // ───────────── lots and runs ─────────────

    [Fact]
    public async Task Lot_with_both_or_no_owner()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var unit = await Unit(c, 5);
        var carrier = await Carrier(c, 1);
        const string Lot = "INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id, carrier_id) VALUES (@code, 'coil', 1, 1, 1, 10, 10, 0, @unit, @carrier)";
        await Refused(c, Lot, new { code = "BOTH", unit, carrier }, "23514", "ck_lots_one_owner");
        await Refused(c, Lot, new { code = "NONE", unit = (long?)null, carrier = (int?)null }, "23514", "ck_lots_one_owner");
        Assert.Equal(1, await c.ExecuteAsync(Lot, new { code = "UNIT", unit, carrier = (int?)null }));
        Assert.Equal(1, await c.ExecuteAsync(Lot, new { code = "TRAY", unit = (long?)null, carrier }));
    }

    [Fact]
    public async Task A_carrier_or_unit_has_at_most_one_open_lot()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var unit = await Unit(c, 5);
        await TrayLot(c, 1);
        const string TrayAgain = "INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id) VALUES (@code, 'tray', 1, 1, 1, 10, 10, 0, @carrier)";
        var carrier = await Carrier(c, 1);
        await Refused(c, TrayAgain, new { code = "AGAIN", carrier }, "23505", "uq_lots_open_carrier");
        // Let through: once the first lot is closed the tray is reused by a new lot. Lots are not deleted, the closed one stays.
        await c.ExecuteAsync("UPDATE wip.lots SET status = 'closed', closed_at = 50");
        Assert.Equal(1, await c.ExecuteAsync(TrayAgain, new { code = "AGAIN", carrier }));

        const string CoilLot = "INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id) VALUES (@code, 'coil', 1, 1, 1, 10, 10, 0, @unit)";
        await c.ExecuteAsync(CoilLot, new { code = "COIL-A", unit });
        await Refused(c, CoilLot, new { code = "COIL-B", unit }, "23505", "uq_lots_open_unit");
    }

    [Fact]
    public async Task Lot_needs_a_real_product_and_a_real_route_step()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var carrier = await Carrier(c, 1);
        const string Lot = "INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id) VALUES ('X', 'tray', @product, 1, @step, 10, 10, 0, @carrier)";
        await Refused(c, Lot, new { product = 99, step = 1, carrier }, "23503", "fk_lots_product");
        await Refused(c, Lot, new { product = 1, step = 9, carrier }, "23503", "fk_lots_route_step");
        Assert.Equal(1, await c.ExecuteAsync(Lot, new { product = 1, step = 1, carrier }));
    }

    [Fact]
    public async Task Notching_run_without_tool()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var coil = await Unit(c, 5);
        var lot = await c.ExecuteScalarAsync<long>("INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id) VALUES ('COIL-1', 'coil', 1, 1, 1, 10, 10, 0, @coil) RETURNING lot_id", new { coil });
        var eq = await Equipment(c, "STK-3"); var recipe = await Recipe(c); var die = await Tool(c);
        const string Insert = "INSERT INTO wip.step_results (lot_id, op_id, equipment_id, tool_id, recipe_id, qty_in, in_txn_no, track_in_at) VALUES (@lot, @op, @eq, @tool, @recipe, 10, @txn, 1)";
        await Refused(c, Insert, new { lot, op = 7, eq, tool = (int?)null, recipe, txn = await Txn(c) }, "23514", "ck_step_results_notching_tool");
        Assert.Equal(1, await c.ExecuteAsync(Insert, new { lot, op = 7, eq, tool = (int?)die, recipe, txn = await Txn(c) }));
        // Other operations do not need a die.
        await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'X', track_out_at = 2, qty_good = 0, qty_ng = 0, qty_abort = 10");
        Assert.Equal(1, await c.ExecuteAsync(Insert, new { lot, op = 8, eq, tool = (int?)null, recipe, txn = await Txn(c) }));
    }

    [Fact]
    public async Task A_run_needs_a_recipe_and_a_known_operation()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var lot = await TrayLot(c, 1);
        var eq = await Equipment(c, "STK-3"); var recipe = await Recipe(c);
        const string Insert = "INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at) VALUES (@lot, @op, @eq, @recipe, 10, @txn, 1)";
        Assert.Equal("23502", (await Fails(c, Insert, new { lot, op = 8, eq, recipe = (int?)null, txn = await Txn(c) })).SqlState); // NOT NULL has no name to check
        await Refused(c, Insert, new { lot, op = 8, eq, recipe = (int?)999, txn = await Txn(c) }, "23503", "fk_step_results_recipe");
        await Refused(c, Insert, new { lot, op = 99, eq, recipe = (int?)recipe, txn = await Txn(c) }, "23503", "fk_step_results_operation");
        Assert.Equal(1, await c.ExecuteAsync(Insert, new { lot, op = 8, eq, recipe = (int?)recipe, txn = await Txn(c) }));
    }

    [Fact]
    public async Task Route_steps_hold_and_ledger_reasons_must_be_known()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        await Refused(c, "INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (2, 1, 99)", null, "23503", "fk_route_steps_operation");
        await Refused(c, "INSERT INTO mdm.route_steps (route_id, step_no, op_id, wait_from_op_id, min_wait_s, max_wait_s) VALUES (2, 1, 8, 99, 0, 60)", null, "23503", "fk_route_steps_wait_from");
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO mdm.route_steps (route_id, step_no, op_id, wait_from_op_id, min_wait_s, max_wait_s) VALUES (2, 1, 8, 7, 0, 60)"));

        var e = await Fails(c, $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at) VALUES ('SYS:r', 'Hold', 'SYS', {Hash}, '{{}}', 't', 'r', 'NOPE', 0)");
        Assert.Equal("fk_txn_log_reason", e.ConstraintName);
        var txn = await Txn(c, "Hold", "Q-BURR");
        const string Hold = "INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality', 'unit', @unit, @reason, 't', 1, @txn)";
        await Refused(c, Hold, new { unit = await Unit(c, 7), reason = "NOPE", txn }, "23503", "fk_holds_reason");
        await Refused(c, Hold, new { unit = 987654321L, reason = "Q-BURR", txn }, "23503", "fk_holds_unit");
        Assert.Equal(1, await c.ExecuteAsync(Hold, new { unit = await Unit(c, 7), reason = "Q-BURR", txn }));
    }

    [Fact]
    public async Task The_ledger_accepts_the_four_new_kinds_and_still_refuses_unknown_ones()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        foreach (var kind in new[] { "MoveRequest", "MoveStart", "MoveDone", "EquipmentReport", "TrackIn", "ToolChange" })
            Assert.True(await Txn(c, kind) > 0, kind);
        var e = await Fails(c, $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) VALUES ('SYS:bad', 'MoveSideways', 'SYS', {Hash}, '{{}}', 't', 'r', 0)");
        Assert.Equal("23514", e.SqlState);
        Assert.Equal("ck_txn_log_kind", e.ConstraintName);
    }

    // ───────────── holds ─────────────

    [Fact]
    public async Task Held_input_is_rejected()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var run = await Run(c, await TrayLot(c, 1));
        var held = await Unit(c, 5); var free = await Unit(c, 5);
        await Hold(c, "unit", unit: held);
        const string Input = "INSERT INTO wip.run_inputs (run_id, input_unit_id) VALUES (@run, @unit)";
        var e = await Fails(c, Input, new { run, unit = held });
        Assert.Equal("VG001", e.SqlState);
        Assert.Equal("active_hold", e.ConstraintName);
        Assert.Equal(1, await c.ExecuteAsync(Input, new { run, unit = free }));
        Assert.Equal("23505", (await Fails(c, Input, new { run, unit = free })).SqlState); // the same input twice
    }

    [Fact]
    public async Task A_tray_run_is_stopped_by_a_hold_on_any_cell_in_the_open_binding()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var lot = await TrayLot(c, 1);
        var carrier = await Carrier(c, 1);
        var u1 = await Unit(c, 6); var u2 = await Unit(c, 6);
        await c.ExecuteAsync("INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at) VALUES (@carrier, 1, @u1, 0), (@carrier, 2, @u2, 0)", new { carrier, u1, u2 });
        var hold = await Hold(c, "unit", unit: u2);
        var e = await Fails(c, "INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at) SELECT @lot, 8, e.equipment_id, r.recipe_id, 10, @txn, 1 FROM mdm.equipment e, mdm.recipes r WHERE e.equipment_code = 'STK-3' AND r.recipe_code = 'R-08'",
            new { lot, txn = await Txn(c, "TrackIn") });
        Assert.Equal("VG001", e.SqlState);
        // Let through: a unit that already left the tray no longer counts, and a released hold does not block.
        await c.ExecuteAsync("UPDATE wip.carrier_bindings SET to_at = 5 WHERE unit_id = @u2", new { u2 });
        Assert.True(await Run(c, lot) > 0);
        Assert.True(hold > 0);
    }

    [Fact]
    public async Task Held_cell_cannot_ship()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var held = await Cell(c); var free = await Cell(c);
        await Hold(c, "unit", unit: held);
        var order = await c.ExecuteScalarAsync<long>("INSERT INTO inv.outbound_orders (customer_id, product_id, qty_required, created_at) VALUES (1, 1, 2, 0) RETURNING order_id");
        var shipment = await c.ExecuteScalarAsync<long>("INSERT INTO inv.shipments (shipment_code, order_id, customer_id, shipped_at, soc_pct) VALUES ('SH-1', @order, 1, 10, 30.0) RETURNING shipment_id", new { order });
        const string Item = "INSERT INTO inv.shipment_items (shipment_id, cell_id) VALUES (@shipment, @cell)";
        Assert.Equal("VG001", (await Fails(c, Item, new { shipment, cell = held })).SqlState);
        Assert.Equal(1, await c.ExecuteAsync(Item, new { shipment, cell = free }));
        // The whole statement is checked together: one held cell among several stops the lot of them.
        var other = await Cell(c);
        Assert.Equal("VG001", (await Fails(c, "INSERT INTO inv.shipment_items (shipment_id, cell_id) VALUES (@shipment, @a), (@shipment, @b)", new { shipment, a = other, b = held })).SqlState);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM inv.shipment_items"));
    }

    [Fact]
    public async Task Cell_ships_once()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var cell = await Cell(c);
        var order = await c.ExecuteScalarAsync<long>("INSERT INTO inv.outbound_orders (customer_id, product_id, qty_required, created_at) VALUES (1, 1, 2, 0) RETURNING order_id");
        const string Ship = "INSERT INTO inv.shipments (shipment_code, order_id, customer_id, shipped_at, soc_pct) VALUES (@code, @order, 1, 10, @soc) RETURNING shipment_id";
        var s1 = await c.ExecuteScalarAsync<long>(Ship, new { code = "SH-1", order, soc = 30.0m });
        var s2 = await c.ExecuteScalarAsync<long>(Ship, new { code = "SH-2", order, soc = 30.0m });
        const string Item = "INSERT INTO inv.shipment_items (shipment_id, cell_id) VALUES (@shipment, @cell)";
        await c.ExecuteAsync(Item, new { shipment = s1, cell });
        await Refused(c, Item, new { shipment = s2, cell }, "23505", "uq_shipment_items_cell");
        await Refused(c, Ship, new { code = "SH-3", order, soc = 130.0m }, "23514", "ck_shipments_soc");
        await Refused(c, Ship, new { code = "SH-1", order, soc = 30.0m }, "23505", "uq_shipments_code");
    }

    // ───────────── append only, state, decisions ─────────────

    [Fact]
    public async Task Append_only_tables_refuse_update()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var lot = await TrayLot(c, 1);
        var run = await Run(c, lot);
        var unit = await Unit(c, 7);
        var eq = await Equipment(c, "STK-3"); var other = await Equipment(c, "STK-01");
        var txn = await Txn(c);
        await c.ExecuteAsync("INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result, value_num) VALUES (100, @run, @unit, 8, 'OK', 1.5)", new { run, unit });
        await c.ExecuteAsync("INSERT INTO wip.run_inputs (run_id, input_unit_id) VALUES (@run, @unit)", new { run, unit });
        await c.ExecuteAsync("INSERT INTO eqp.state_events (equipment_id, at, status) VALUES (@eq, 5, 'productive')", new { eq });
        await c.ExecuteAsync("INSERT INTO wip.vessel_transfers (batch_unit_id, from_equipment_id, to_equipment_id, transferred_at, qty_kg, txn_no) VALUES (@unit, @eq, @other, 5, 1, @txn)", new { unit, eq, other, txn });
        await c.ExecuteAsync("INSERT INTO audit.track_in_decisions (decision_code, txn_no, equipment_id, op_id, factory_at, result, failed_mask, rule_version, inputs_json) VALUES ('D-A1B2C3', @txn, @eq, 8, 5, 'OK', 0, 'TI-1', '{}')", new { txn, eq });

        foreach (var (table, set) in new[]
        {
            ("wip.cell_results", "result = 'NG'"), ("wip.run_inputs", "run_id = run_id"), ("eqp.state_events", "status = 'standby'"),
            ("wip.vessel_transfers", "qty_kg = 2"), ("audit.track_in_decisions", "result = 'REJECT'"),
        })
        {
            Assert.Equal("VG003", (await Fails(c, $"UPDATE {table} SET {set}")).SqlState);
            Assert.Equal("VG003", (await Fails(c, $"DELETE FROM {table}")).SqlState);
        }
        Assert.Equal("OK", await c.ExecuteScalarAsync<string>("SELECT result FROM audit.track_in_decisions"));
    }

    [Fact]
    public async Task Cell_results_land_in_the_seven_day_partition_and_late_ones_in_the_default()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var run = await Run(c, await TrayLot(c, 1));
        var unit = await Unit(c, 7);
        const string Put = "INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result) VALUES (@at, @run, @unit, 8, 'OK')";
        foreach (var at in new long[] { 0, 604799, 604800, 3 * 604800 + 5 }) await c.ExecuteAsync(Put, new { at, run, unit = await Unit(c, 7) });
        await c.ExecuteAsync(Put, new { at = 36L * 86400, run, unit });
        string Where(long at) => c.ExecuteScalar<string>("SELECT tableoid::regclass::text FROM wip.cell_results WHERE measured_at = @at", new { at })!;
        Assert.Equal("wip.cell_results_p00000", Where(0));
        Assert.Equal("wip.cell_results_p00000", Where(604799));
        Assert.Equal("wip.cell_results_p00007", Where(604800));
        Assert.Equal("wip.cell_results_p00021", Where(3 * 604800 + 5));
        Assert.Equal("wip.cell_results_default", Where(36L * 86400));
        await Refused(c, "INSERT INTO wip.cell_results (measured_at, run_id, unit_id, op_id, result) VALUES (1, @run, @unit, 8, 'XX')", new { run, unit = await Unit(c, 7) }, "23514", "ck_cell_results_result");
    }

    [Fact]
    public async Task The_partition_helper_makes_a_new_week_and_can_be_called_again()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        await c.ExecuteAsync("SELECT wip.ensure_cell_results_partition(@from, @to)", new { from = 35L * 86400, to = 42L * 86400 });
        await c.ExecuteAsync("SELECT wip.ensure_cell_results_partition(@from, @to)", new { from = 35L * 86400, to = 42L * 86400 });
        Assert.Equal("wip.cell_results_p00035", await c.ExecuteScalarAsync<string>("SELECT 'wip.' || relname FROM pg_class WHERE relname = 'cell_results_p00035'"));
    }

    [Fact]
    public async Task Transport_job_skips_are_rejected()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var carrier = await Carrier(c, 1);
        var l1 = await Location(c); var l2 = await Location(c);
        var job = await c.ExecuteScalarAsync<long>("INSERT INTO mcs.transport_jobs (carrier_id, from_location_id, to_location_id, requested_by, requested_at) VALUES (@carrier, @l1, @l2, 'MES', 0) RETURNING job_id", new { carrier, l1, l2 });
        var e = await Fails(c, "UPDATE mcs.transport_jobs SET status = 'done', finished_at = 5 WHERE job_id = @job", new { job });
        Assert.Equal("VG002", e.SqlState);
        Assert.Equal("state_transition", e.ConstraintName);
        // Let through: the whole path in order, and one active job per tray.
        foreach (var next in new[] { "assigned", "moving" }) await c.ExecuteAsync("UPDATE mcs.transport_jobs SET status = @next WHERE job_id = @job", new { next, job });
        await Refused(c, "INSERT INTO mcs.transport_jobs (carrier_id, from_location_id, to_location_id, requested_by, requested_at) VALUES (@carrier, @l1, @l2, 'MES', 1)", new { carrier, l1, l2 }, "23505", "uq_transport_jobs_active");
        await c.ExecuteAsync("UPDATE mcs.transport_jobs SET status = 'done', finished_at = 5 WHERE job_id = @job", new { job });
        Assert.Equal("VG002", (await Fails(c, "UPDATE mcs.transport_jobs SET status = 'moving' WHERE job_id = @job", new { job })).SqlState); // done does not go back
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO mcs.transport_jobs (carrier_id, from_location_id, to_location_id, requested_by, requested_at) VALUES (@carrier, @l2, @l1, 'WMS', 6)", new { carrier, l1, l2 }));
    }

    [Fact]
    public async Task Decision_result_values()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var eq = await Equipment(c, "STK-3");
        const string Decide = "INSERT INTO audit.track_in_decisions (decision_code, txn_no, equipment_id, op_id, factory_at, result, failed_mask, rule_version, inputs_json) VALUES (@code, @txn, @eq, 8, 5, @result, @mask, 'TI-1', '{}')";
        var i = 0;
        foreach (var result in new[] { "OK", "OK_BYPASS", "REJECT" })
            Assert.Equal(1, await c.ExecuteAsync(Decide, new { code = $"D-00000{++i}", txn = await Txn(c, "TrackIn"), eq, result, mask = 0 }));
        await Refused(c, Decide, new { code = "D-000009", txn = await Txn(c, "TrackIn"), eq, result = "MAYBE", mask = 0 }, "23514", "ck_track_in_decisions_result");
        await Refused(c, Decide, new { code = "D-000008", txn = await Txn(c, "TrackIn"), eq, result = "OK", mask = 4096 }, "23514", "ck_track_in_decisions_mask");
        await Refused(c, Decide, new { code = "D-0412-7Q", txn = await Txn(c, "TrackIn"), eq, result = "OK", mask = 0 }, "23514", "ck_track_in_decisions_code_format"); // 9 characters is too long [가정]
        await Refused(c, Decide, new { code = "D-000001", txn = await Txn(c, "TrackIn"), eq, result = "OK", mask = 0 }, "23505", "uq_track_in_decisions_code");
        // One decision per transaction; the lot is optional (a refused new lot has none).
        var txn = await Txn(c, "TrackIn");
        await c.ExecuteAsync(Decide, new { code = "D-00000A", txn, eq, result = "REJECT", mask = 8 });
        await Refused(c, Decide, new { code = "D-00000B", txn, eq, result = "REJECT", mask = 8 }, "23505", "uq_track_in_decisions_txn");
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(lot_id) FROM audit.track_in_decisions"));
    }

    // ───────────── permissions ─────────────

    [Fact]
    public async Task The_app_role_writes_only_what_the_catalog_allows()
    {
        var (db, c) = await Open();
        await using var _ = db; await using var __ = c;
        var unit = await Unit(c, 7);
        await c.ExecuteAsync("SET ROLE vgf_app");
        // append: insert yes, update no
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('APP-1', 7, 0)"));
        Assert.Equal("42501", (await Fails(c, "UPDATE wip.units SET unit_code = 'x'")).SqlState);
        // update with a column list: the listed column yes, a key column no
        Assert.Equal(1, await c.ExecuteAsync("UPDATE wip.carriers SET is_usable = false WHERE carrier_code = 'T-0001'"));
        Assert.Equal("42501", (await Fails(c, "UPDATE wip.carriers SET carrier_code = 'x'")).SqlState);
        // nobody deletes
        Assert.Equal("42501", (await Fails(c, "DELETE FROM wip.units")).SqlState);
        // locations are written only by the migration
        Assert.Equal("42501", (await Fails(c, "INSERT INTO mcs.locations (location_code, location_kind) VALUES ('X', 'port')")).SqlState);
        // a new identity column needs its sequence: the insert above worked, so USAGE was granted
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO eqp.alarms (equipment_id, alarm_code, priority, raised_at) VALUES (1, 'A', 1, 0)"));
        Assert.True(unit > 0);
    }
}
