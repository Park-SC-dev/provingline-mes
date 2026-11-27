using Dapper;
using Npgsql;

namespace Db.Tests;

/// <summary>
/// Migration 0026 (WMS MVP, Task 1): stock units, allocations, the stock ledger, reconciliation and the eight new invariants.
/// Every constraint and trigger is shown to refuse a planted bad row; every periodic check is shown to fire on a planted row and to be 0 on the clean line.
/// The clean line is M1Line (two tray lots on trays T-0001 and T-0002) plus a few raw warehouse and quality locations that this test file creates itself,
/// because the product locations come from the seed files and the migrated template has none.
/// </summary>
public class WmsSchemaTests
{
    static readonly string[] NewInvariants = ["INV-A1", "INV-A2", "INV-A3", "INV-H7", "INV-L5", "INV-L7", "INV-W1", "INV-W2"];

    sealed record Ctx(TestDb Db, NpgsqlConnection C, M1LineIds Ids) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await C.DisposeAsync(); await Db.DisposeAsync(); }
    }

    static async Task<Ctx> Line()
    {
        var db = await TestDb.CreateAsync();
        var c = await db.OpenAsync();
        var ids = await M1Line.BuildAsync(c);
        await c.ExecuteAsync("""
            INSERT INTO mcs.locations (location_code, location_kind, wms_zone) VALUES
              ('RM-01','raw_slot','raw'), ('RM-02','raw_slot','raw'), ('QC-01','qc_slot','quality_wait'), ('QUAR-01','quarantine_slot','quarantine'),
              ('WH-0001','warehouse_slot','finished'), ('WH-0002','warehouse_slot','finished');
            INSERT INTO mcs.locations (location_code, location_kind) VALUES ('LINE-SIDE-E','line_side'), ('LINE-SIDE-A','line_side');
            INSERT INTO mdm.materials (material_code, material_kind, shelf_life_days, uom) VALUES ('SEPARATOR','separator',365,'m');
            """);
        return new Ctx(db, c, ids);
    }

    static async Task<PostgresException> Fails(NpgsqlConnection c, string sql, object? p = null)
        => await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(sql, p));

    static Task<int> Loc(NpgsqlConnection c, string code) => c.ExecuteScalarAsync<int>("SELECT location_id FROM mcs.locations WHERE location_code = @code", new { code });

    /// <summary>A raw material lot as WMS sees it after receipt and inspection: unit, material lot, stock row (quality, then available) and the receipt and qc_pass ledger rows.</summary>
    static async Task<(long Unit, long Inv)> Raw(NpgsqlConnection c, string code, long expiresAt, long receivedAt = 0, bool release = true)
    {
        var unit = await M1Line.Unit(c, code, 1);
        await c.ExecuteAsync("INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at, expires_at) SELECT @unit, material_id, 'SUP-' || @code, @receivedAt, @expiresAt FROM mdm.materials WHERE material_code = 'SEPARATOR'",
            new { unit, code, receivedAt, expiresAt });
        var inv = await c.ExecuteScalarAsync<long>("""
            INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at)
            SELECT 'raw', @unit, material_id, 10000, 'm', 'quality', (SELECT location_id FROM mcs.locations WHERE location_code = 'QC-01'), @receivedAt FROM mdm.materials WHERE material_code = 'SEPARATOR'
            RETURNING inv_unit_id
            """, new { unit, receivedAt });
        await Ledger(c, inv, "receipt", 10000, null, "quality", receivedAt);
        if (release)
        {
            await c.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'available', available_since = @receivedAt, location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'RM-01') WHERE inv_unit_id = @inv", new { inv, receivedAt });
            await Ledger(c, inv, "qc_pass", 0, "quality", "available", receivedAt);
        }
        return (unit, inv);
    }

    static Task Ledger(NpgsqlConnection c, long inv, string kind, decimal delta, string? from, string? to, long at) => c.ExecuteAsync(
        "INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, from_status, to_status, occurred_at) VALUES (@inv, @kind, @delta, @from, @to, @at)", new { inv, kind, delta, from, to, at });

    static async Task Issue(NpgsqlConnection c, long inv, long at)
    {
        await c.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'issued', location_id = (SELECT location_id FROM mcs.locations WHERE location_code = 'LINE-SIDE-E') WHERE inv_unit_id = @inv", new { inv });
        await Ledger(c, inv, "issue", 0, "available", "issued", at);
    }

    /// <summary>A finished tray in a warehouse slot: placement by MCS and the stock row, quality then available.</summary>
    static async Task<long> Fg(NpgsqlConnection c, long lot, string carrier, string slot)
    {
        await c.ExecuteAsync("INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at) SELECT carrier_id, @loc, 5000 FROM wip.carriers WHERE carrier_code = @carrier", new { loc = await Loc(c, slot), carrier });
        var inv = await c.ExecuteScalarAsync<long>("""
            INSERT INTO inv.inventory_units (unit_kind, lot_id, qty, uom, stock_status, location_id, opened_at) VALUES ('fg', @lot, 2, 'ea', 'quality', @loc, 5000) RETURNING inv_unit_id
            """, new { lot, loc = await Loc(c, slot) });
        await c.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'available', available_since = 5000 WHERE inv_unit_id = @inv", new { inv });
        await Ledger(c, inv, "putaway", 2, null, "available", 5000);
        return inv;
    }

    static Task<long> Order(NpgsqlConnection c) => c.ExecuteScalarAsync<long>("INSERT INTO inv.outbound_orders (customer_id, product_id, qty_required, created_at) VALUES (1, 1, 10, 0) RETURNING order_id");

    // ───────────── tables, locations, reason codes ─────────────

    [Fact]
    public async Task Tables_exist_and_are_described_for_the_app_role()
    {
        await using var x = await Line();
        var tables = (await x.C.QueryAsync<string>("SELECT table_name FROM ops.table_catalog WHERE table_name LIKE 'inv.%' ORDER BY 1")).ToArray();
        Assert.Equal(["inv.allocations", "inv.inbound_notices", "inv.inventory_units", "inv.outbound_orders", "inv.reconciliation_diffs", "inv.reconciliation_runs",
                      "inv.shipment_items", "inv.shipments", "inv.stock_ledger"], tables);
        Assert.Equal(9, await x.C.ExecuteScalarAsync<int>("SELECT count(*)::int FROM ops.table_catalog WHERE table_name LIKE 'inv.%' AND owner_module = 'WMS' AND writers = 'wms'"));
        // the app role writes the stock tables, the ledger is insert-only for everyone, and nobody deletes
        await x.C.ExecuteAsync("SET ROLE vgf_app");
        Assert.True(await x.C.ExecuteScalarAsync<bool>("SELECT has_table_privilege('inv.inventory_units', 'INSERT') AND has_table_privilege('inv.allocations', 'INSERT') AND has_table_privilege('inv.stock_ledger', 'INSERT')"));
        Assert.False(await x.C.ExecuteScalarAsync<bool>("SELECT has_table_privilege('inv.stock_ledger', 'UPDATE') OR has_table_privilege('inv.inventory_units', 'DELETE') OR has_table_privilege('inv.allocations', 'DELETE')"));
        await x.C.ExecuteAsync("RESET ROLE; SET ROLE vgf_readonly");
        Assert.False(await x.C.ExecuteScalarAsync<bool>("SELECT has_table_privilege('inv.inventory_units', 'INSERT')"));
    }

    [Fact]
    public async Task Location_kinds_follow_their_zone()
    {
        await using var x = await Line();
        // the four new kinds exist: raw, quality wait and quarantine slots carry their zone, a line-side place carries none
        Assert.Equal(6, await x.C.ExecuteScalarAsync<int>("SELECT count(*)::int FROM mcs.locations WHERE location_kind IN ('raw_slot','qc_slot','quarantine_slot','line_side')"));
        const string Ins = "INSERT INTO mcs.locations (location_code, location_kind, wms_zone) VALUES (@code, @kind, @zone)";
        Assert.Equal("23514", (await Fails(x.C, Ins, new { code = "X1", kind = "raw_slot", zone = (string?)null })).SqlState);          // slot without zone
        Assert.Equal("23514", (await Fails(x.C, Ins, new { code = "X2", kind = "raw_slot", zone = "quarantine" })).SqlState);          // wrong zone for the kind
        Assert.Equal("23514", (await Fails(x.C, Ins, new { code = "X3", kind = "qc_slot", zone = "raw" })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Ins, new { code = "X4", kind = "line_side", zone = "raw" })).SqlState);                // line side owns no zone
        Assert.Equal("23514", (await Fails(x.C, Ins, new { code = "X5", kind = "shelf", zone = (string?)null })).SqlState);             // unknown kind
        Assert.Equal(1, await x.C.ExecuteAsync(Ins, new { code = "X6", kind = "quarantine_slot", zone = "quarantine" }));
    }

    [Fact]
    public async Task New_refusal_reasons_are_in_the_reason_table_in_korean()
    {
        await using var x = await Line();
        var rows = (await x.C.QueryAsync<(string Code, string Label)>("SELECT reason_code, label_ko FROM mdm.reason_codes WHERE reason_code IN ('MATERIAL_NOT_RELEASED','MATERIAL_EXPIRED','FEFO_VIOLATION') ORDER BY 1")).ToArray();
        Assert.Equal([("FEFO_VIOLATION", "먼저 써야 할 자재가 있음"), ("MATERIAL_EXPIRED", "유효기간 지난 자재"), ("MATERIAL_NOT_RELEASED", "입고 검사 전 자재")], rows);
    }

    // ───────────── inventory units ─────────────

    [Fact]
    public async Task A_unit_is_raw_or_finished_never_both_and_one_open_row_per_lot()
    {
        await using var x = await Line();
        var (unit, inv) = await Raw(x.C, "ML-SEPARATOR-01", 999999);
        const string Ins = "INSERT INTO inv.inventory_units (unit_kind, unit_id, lot_id, material_id, qty, uom, stock_status, location_id, opened_at) VALUES (@kind, @unit, @lot, @mat, 1, 'ea', 'quality', @loc, 0)";
        var loc = await Loc(x.C, "QC-01");
        var mat = await x.C.ExecuteScalarAsync<short>("SELECT material_id FROM mdm.materials LIMIT 1");
        // exactly the columns of the kind: a raw row has a unit and a material and no lot, a finished row has a lot and nothing else
        Assert.Equal("23514", (await Fails(x.C, Ins, new { kind = "raw", unit = (long?)unit + 0, lot = (long?)x.Ids.LotA, mat = (short?)mat, loc })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Ins, new { kind = "raw", unit = (long?)null, lot = (long?)null, mat = (short?)mat, loc })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Ins, new { kind = "fg", unit = (long?)null, lot = (long?)x.Ids.LotA, mat = (short?)mat, loc })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Ins, new { kind = "fg", unit = (long?)null, lot = (long?)null, mat = (short?)null, loc })).SqlState);
        // INV-L5: one open row per material lot and per tray lot; a closed row does not count
        var dupRaw = await Fails(x.C, Ins, new { kind = "raw", unit = (long?)unit, lot = (long?)null, mat = (short?)mat, loc });
        Assert.Equal(("23505", "uq_inventory_units_open_unit"), (dupRaw.SqlState, dupRaw.ConstraintName));
        await x.C.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'blocked' WHERE inv_unit_id = @inv; UPDATE inv.inventory_units SET closed_at = 10, close_reason = 'returned' WHERE inv_unit_id = @inv", new { inv });
        Assert.Equal(1, await x.C.ExecuteAsync(Ins, new { kind = "raw", unit = (long?)unit, lot = (long?)null, mat = (short?)mat, loc }));
        await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var dupFg = await Fails(x.C, Ins, new { kind = "fg", unit = (long?)null, lot = (long?)x.Ids.LotA, mat = (short?)null, loc });
        Assert.Equal(("23505", "uq_inventory_units_open_lot"), (dupFg.SqlState, dupFg.ConstraintName));
        // closing needs a reason and a reason needs a close
        Assert.Equal("23514", (await Fails(x.C, "UPDATE inv.inventory_units SET closed_at = 20 WHERE unit_kind = 'fg'")).SqlState);
        Assert.Equal("23514", (await Fails(x.C, "UPDATE inv.inventory_units SET close_reason = 'shipped' WHERE unit_kind = 'fg'")).SqlState);
        Assert.Equal("23514", (await Fails(x.C, "UPDATE inv.inventory_units SET close_reason = 'lost', closed_at = 20 WHERE unit_kind = 'fg'")).SqlState);
        // a stock row away from the line side must have a place
        Assert.Equal("23514", (await Fails(x.C, "UPDATE inv.inventory_units SET location_id = NULL WHERE unit_kind = 'fg'")).SqlState);
    }

    [Fact]
    public async Task Stock_status_follows_the_transition_table()
    {
        await using var x = await Line();
        var loc = await Loc(x.C, "QC-01");
        var mat = await x.C.ExecuteScalarAsync<short>("SELECT material_id FROM mdm.materials LIMIT 1");
        var unit = await M1Line.Unit(x.C, "ML-SEPARATOR-09", 1);
        await x.C.ExecuteAsync("INSERT INTO wip.material_lots (unit_id, material_id, supplier_lot, received_at) VALUES (@unit, @mat, 'S', 0)", new { unit, mat });
        // a stock row is born in quality, whatever it will become
        var born = await Fails(x.C, "INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at) VALUES ('raw', @unit, @mat, 1, 'm', 'available', @loc, 0)", new { unit, mat, loc });
        Assert.Equal(("VG002", "state_transition"), (born.SqlState, born.ConstraintName));
        var inv = await x.C.ExecuteScalarAsync<long>("INSERT INTO inv.inventory_units (unit_kind, unit_id, material_id, qty, uom, stock_status, location_id, opened_at) VALUES ('raw', @unit, @mat, 1, 'm', 'quality', @loc, 0) RETURNING inv_unit_id", new { unit, mat, loc });
        async Task<string?> Go(string to) { try { await x.C.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = @to WHERE inv_unit_id = @inv", new { to, inv }); return null; } catch (PostgresException e) { return e.SqlState; } }
        Assert.Equal("VG002", await Go("issued"));      // quality -> issued: not inspected yet
        Assert.Null(await Go("blocked"));               // quality -> blocked
        Assert.Null(await Go("quality"));               // blocked -> quality
        Assert.Null(await Go("available"));             // quality -> available
        Assert.Null(await Go("blocked"));               // available -> blocked
        Assert.Null(await Go("available"));             // blocked -> available
        Assert.Equal("VG002", await Go("quality"));     // available -> quality: not allowed
        Assert.Null(await Go("issued"));                // available -> issued
        Assert.Equal("VG002", await Go("available"));   // issued is the end
        Assert.Equal("VG002", await Go("blocked"));
        Assert.Equal("VG002", (await Fails(x.C, "UPDATE inv.inventory_units SET stock_status = 'lost' WHERE inv_unit_id = @inv", new { inv })).SqlState); // the transition trigger answers before the CHECK
    }

    // ───────────── allocations ─────────────

    [Fact]
    public async Task Allocation_is_refused_unless_the_stock_is_available_INV_A2()
    {
        await using var x = await Line();
        var inv = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var order = await Order(x.C);
        const string Alloc = "INSERT INTO inv.allocations (inv_unit_id, order_id, status, created_at, updated_at) VALUES (@inv, @order, 'active', 6000, 6000)";
        await x.C.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'blocked' WHERE inv_unit_id = @inv", new { inv });
        var e = await Fails(x.C, Alloc, new { inv, order });
        Assert.Equal(("VG005", "allocation_needs_available"), (e.SqlState, e.ConstraintName));
        await x.C.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'available' WHERE inv_unit_id = @inv", new { inv });
        Assert.Equal(1, await x.C.ExecuteAsync(Alloc, new { inv, order }));
        // a closed unit is not available either, and an unknown unit fails on the key
        await x.C.ExecuteAsync("UPDATE inv.allocations SET status = 'cancelled'; UPDATE inv.inventory_units SET closed_at = 7000, close_reason = 'adjusted' WHERE inv_unit_id = @inv", new { inv });
        Assert.Equal("VG005", (await Fails(x.C, Alloc, new { inv, order })).SqlState);
        Assert.Equal("23503", (await Fails(x.C, Alloc, new { inv = 999999L, order })).SqlState);
    }

    [Fact]
    public async Task One_active_allocation_per_unit_INV_A1_and_the_status_table()
    {
        await using var x = await Line();
        var inv = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var order = await Order(x.C);
        const string Alloc = "INSERT INTO inv.allocations (inv_unit_id, order_id, status, created_at, updated_at) VALUES (@inv, @order, 'active', 6000, 6000) RETURNING allocation_id";
        var a1 = await x.C.ExecuteScalarAsync<long>(Alloc, new { inv, order });
        var dup = await Fails(x.C, Alloc, new { inv, order });
        Assert.Equal(("23505", "uq_allocations_one_active"), (dup.SqlState, dup.ConstraintName));
        async Task<string?> Go(long id, string to) { try { await x.C.ExecuteAsync("UPDATE inv.allocations SET status = @to, updated_at = 6100 WHERE allocation_id = @id", new { to, id }); return null; } catch (PostgresException e) { return e.SqlState; } }
        Assert.Equal("VG002", await Go(a1, "shipped"));     // active -> shipped skips picking
        Assert.Null(await Go(a1, "picked"));
        // a picked allocation still holds the unit
        Assert.Equal("23505", (await Fails(x.C, Alloc, new { inv, order })).SqlState);
        Assert.Equal("VG002", await Go(a1, "active"));
        Assert.Null(await Go(a1, "cancelled"));            // picked -> cancelled frees the unit
        var a2 = await x.C.ExecuteScalarAsync<long>(Alloc, new { inv, order });
        Assert.Null(await Go(a2, "picked"));
        Assert.Null(await Go(a2, "shipped"));
        Assert.Equal("VG002", await Go(a2, "cancelled")); // shipped is the end
        Assert.Equal("VG002", (await Fails(x.C, "UPDATE inv.allocations SET status = 'lost' WHERE allocation_id = @a2", new { a2 })).SqlState);
        // shipped keeps the unit's row out of the unique index, so a unit that comes back (closed rows are never reused, but the index allows it) is not blocked by history
        Assert.Equal(1, await x.C.ExecuteScalarAsync<int>("SELECT count(*)::int FROM inv.allocations WHERE status = 'shipped'"));
    }

    [Fact]
    public async Task Racing_allocations_for_one_unit_leave_exactly_one_winner()
    {
        await using var x = await Line();
        var inv = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var order = await Order(x.C);
        // the index is the last guard: whoever the application lets through, only one active row can exist
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ =>
        {
            await using var c = await x.Db.OpenAsync();
            try { return await c.ExecuteAsync("INSERT INTO inv.allocations (inv_unit_id, order_id, status, created_at, updated_at) VALUES (@inv, @order, 'active', 6000, 6000)", new { inv, order }); }
            catch (PostgresException e) { Assert.Equal("23505", e.SqlState); return 0; }
        }));
        Assert.Equal(1, results.Sum());
    }

    // ───────────── ledger, notices, reconciliation ─────────────

    [Fact]
    public async Task Ledger_is_append_only_and_knows_its_kinds()
    {
        await using var x = await Line();
        var inv = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var upd = await Fails(x.C, "UPDATE inv.stock_ledger SET qty_delta = 99");
        Assert.Equal(("VG003", "append_only"), (upd.SqlState, upd.ConstraintName));
        Assert.Equal("VG003", (await Fails(x.C, "DELETE FROM inv.stock_ledger")).SqlState);
        Assert.Equal("VG003", (await Fails(x.C, "TRUNCATE inv.stock_ledger")).SqlState);
        foreach (var kind in new[] { "receipt", "qc_pass", "qc_fail", "issue", "putaway", "block", "unblock", "allocate", "ship", "adjust" })
            Assert.Equal(1, await x.C.ExecuteAsync("INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, occurred_at) VALUES (@inv, @kind, 0, 1)", new { inv, kind }));
        Assert.Equal("23514", (await Fails(x.C, "INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, occurred_at) VALUES (@inv, 'lost', 0, 1)", new { inv })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, "INSERT INTO inv.stock_ledger (inv_unit_id, kind, qty_delta, to_status, occurred_at) VALUES (@inv, 'adjust', 0, 'lost', 1)", new { inv })).SqlState);
    }

    [Fact]
    public async Task Inbound_notices_and_reconciliation_rows_take_their_values()
    {
        await using var x = await Line();
        const string Notice = "INSERT INTO inv.inbound_notices (notice_code, material_id, lot_count, qty_per_lot, eta, created_at, status) SELECT @code, material_id, @n, 10000, 100, 50, @status FROM mdm.materials";
        Assert.Equal(1, await x.C.ExecuteAsync(Notice, new { code = "ASN-1", n = 3, status = "open" }));
        Assert.Equal("23505", (await Fails(x.C, Notice, new { code = "ASN-1", n = 3, status = "open" })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Notice, new { code = "ASN-2", n = 0, status = "open" })).SqlState);
        Assert.Equal("23514", (await Fails(x.C, Notice, new { code = "ASN-3", n = 1, status = "lost" })).SqlState);
        var inv = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var run = await x.C.ExecuteScalarAsync<long>("INSERT INTO inv.reconciliation_runs (run_at, trigger_kind, checked, diffs) VALUES (8000, 'periodic', 1, 1) RETURNING run_id");
        Assert.Equal(1, await x.C.ExecuteAsync("INSERT INTO inv.reconciliation_diffs (run_id, inv_unit_id, kind, wms_location_id, mcs_location_id, note) VALUES (@run, @inv, 'location_mismatch', @a, @b, '두 위치가 다릅니다')",
            new { run, inv, a = await Loc(x.C, "WH-0001"), b = await Loc(x.C, "WH-0002") }));
        Assert.Equal("23514", (await Fails(x.C, "INSERT INTO inv.reconciliation_runs (run_at, trigger_kind, checked, diffs) VALUES (8000, 'weekly', 0, 0)")).SqlState);
        Assert.Equal("23514", (await Fails(x.C, "INSERT INTO inv.reconciliation_diffs (run_id, inv_unit_id, kind, note) VALUES (@run, @inv, 'other_kind', 'x')", new { run, inv })).SqlState);
    }

    // ───────────── the eight invariants ─────────────

    [Fact]
    public async Task Registry_has_45_with_the_eight_new_and_the_clean_line_is_zero()
    {
        await using var x = await Line();
        var kinds = (await x.C.QueryAsync<(string Id, string Kind, string Cadence)>("SELECT invariant_id, enforced_by, cadence FROM ops.invariant_checks WHERE invariant_id = ANY(@ids)", new { ids = NewInvariants })).ToDictionary(r => r.Id, r => (r.Kind, r.Cadence));
        Assert.Equal(8, kinds.Count);
        Assert.Equal("constraint", kinds["INV-L5"].Kind); Assert.Equal("constraint", kinds["INV-A1"].Kind); Assert.Equal("trigger", kinds["INV-A2"].Kind);
        foreach (var id in new[] { "INV-L7", "INV-A3", "INV-H7", "INV-W1", "INV-W2" }) Assert.Equal("periodic", kinds[id].Kind);
        Assert.Equal("8시간", kinds["INV-L7"].Cadence);
        Assert.Equal(45, await x.C.ExecuteScalarAsync<int>("SELECT count(*)::int FROM ops.invariant_checks"));
        // the existing R1 and R2 keep their meaning: the new raw-material checks are W1 and W2
        Assert.Contains("lot당 활성 실행", await x.C.ExecuteScalarAsync<string>("SELECT name_ko FROM ops.invariant_checks WHERE invariant_id = 'INV-R1'"));
        // with stock in every state the checks are not looking at nothing, and all of them are still 0
        var (_, a) = await Raw(x.C, "ML-SEPARATOR-01", 500, 0); await Issue(x.C, a, 10);
        var (_, b) = await Raw(x.C, "ML-SEPARATOR-02", 600, 0); await Issue(x.C, b, 20);
        await Raw(x.C, "ML-SEPARATOR-03", 700, 30, release: false);
        await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        foreach (var id in NewInvariants) Assert.Equal(0, await M1Line.Violations(x.C, id));
        var results = (await x.C.QueryAsync<(string Id, long? V)>("SELECT invariant_id, violations FROM ops.run_invariants()")).ToList();
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.V == 0, $"{r.Id}: {r.V?.ToString() ?? "검사 못 함"}"));
        await x.C.ExecuteAsync("SET ROLE vgf_app");
        Assert.Equal(45, (await x.C.QueryAsync<long?>("SELECT violations FROM ops.run_invariants()")).Count());
    }

    [Theory]
    [InlineData("INV-L7")]
    [InlineData("INV-A3")]
    [InlineData("INV-H7")]
    [InlineData("INV-W1")]
    [InlineData("INV-W2")]
    public async Task Each_periodic_wms_invariant_catches_a_planted_row(string id)
    {
        await using var x = await Line();
        var c = x.C;
        // a clean base that is not empty for any of them: a tray in a slot with an allocation, and two raw lots issued oldest-expiry first and used on a run
        var fg = await Fg(c, x.Ids.LotA, "T-0001", "WH-0001");
        await c.ExecuteAsync("INSERT INTO inv.allocations (inv_unit_id, order_id, status, created_at, updated_at) VALUES (@fg, @order, 'active', 6000, 6000)", new { fg, order = await Order(c) });
        var (u1, i1) = await Raw(c, "ML-SEPARATOR-01", 500, 0); await Issue(c, i1, 10);
        var (u2, i2) = await Raw(c, "ML-SEPARATOR-02", 600, 0); await Issue(c, i2, 20);
        await c.ExecuteAsync("INSERT INTO wip.run_inputs (run_id, input_unit_id) VALUES (@run, @u1), (@run, @u2)", new { run = x.Ids.RunA08, u1, u2 });
        Assert.Equal(0, await M1Line.Violations(c, id));
        switch (id)
        {
            case "INV-L7": // WMS says WH-0002, MCS still has the tray in WH-0001 (a lost completion signal, F-W2)
                await c.ExecuteAsync("UPDATE inv.inventory_units SET location_id = @loc WHERE inv_unit_id = @fg", new { fg, loc = await Loc(c, "WH-0002") });
                break;
            case "INV-A3": // a hold blocked the stock but the allocation stayed
                await c.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'blocked' WHERE inv_unit_id = @fg", new { fg });
                break;
            case "INV-H7": // an active hold on the tray lot, the stock row still available (the sync trigger of 0027 is off: that is the failure the check is for)
                await c.ExecuteAsync("ALTER TABLE qual.holds DISABLE TRIGGER tg_holds_sync_stock");
                await c.ExecuteAsync("""
                    INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality', 'lot', @lot, 'Q1', 'tester', 6000, @txn)
                    """, new { lot = x.Ids.LotA, txn = await M1Line.Txn(c, "Hold", "Q1") });
                break;
            case "INV-W1": // a lot that never passed inspection ended up on a run
                var (u3, _) = await Raw(c, "ML-SEPARATOR-03", 700, 30, release: false);
                await c.ExecuteAsync("INSERT INTO wip.run_inputs (run_id, input_unit_id) VALUES (@run, @u3)", new { run = x.Ids.RunA08, u3 });
                break;
            case "INV-W2": // a lot with an earlier expiry sat available while a later one was issued
                await Raw(c, "ML-SEPARATOR-03", 100, 0);
                break;
        }
        Assert.True(await M1Line.Violations(c, id) >= 1, id);
    }

    [Fact]
    public async Task H7_also_sees_a_hold_on_a_cell_bound_to_the_tray()
    {
        await using var x = await Line();
        await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        Assert.Equal(0, await M1Line.Violations(x.C, "INV-H7"));
        await x.C.ExecuteAsync("ALTER TABLE qual.holds DISABLE TRIGGER tg_holds_sync_stock"); // the 0027 trigger would block the stock itself
        await x.C.ExecuteAsync("INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality', 'unit', @unit, 'Q1', 'tester', 6000, @txn)",
            new { unit = x.Ids.Stack1, txn = await M1Line.Txn(x.C, "Hold", "Q1") });
        Assert.Equal(1, await M1Line.Violations(x.C, "INV-H7"));
        await x.C.ExecuteAsync("UPDATE inv.inventory_units SET stock_status = 'blocked'");
        Assert.Equal(0, await M1Line.Violations(x.C, "INV-H7"));
    }

    [Theory]
    [InlineData("INV-L5", "DROP INDEX inv.uq_inventory_units_open_lot")]
    [InlineData("INV-A1", "DROP INDEX inv.uq_allocations_one_active")]
    [InlineData("INV-A2", "DROP TRIGGER tg_allocations_available ON inv.allocations")]
    [InlineData("INV-A2", "ALTER TABLE inv.allocations DISABLE TRIGGER tg_allocations_available")]
    public async Task Constraint_and_trigger_invariants_notice_when_their_guard_is_gone(string id, string sabotage)
    {
        await using var x = await Line();
        Assert.Equal(0, await M1Line.Violations(x.C, id));
        await x.C.ExecuteAsync(sabotage);
        Assert.True(await M1Line.Violations(x.C, id) >= 1, id);
    }

    [Fact]
    public async Task L5_and_A1_also_report_duplicate_rows_that_a_dropped_index_let_in()
    {
        await using var x = await Line();
        var fg = await Fg(x.C, x.Ids.LotA, "T-0001", "WH-0001");
        var order = await Order(x.C);
        await x.C.ExecuteAsync("DROP INDEX inv.uq_inventory_units_open_lot; DROP INDEX inv.uq_allocations_one_active");
        await x.C.ExecuteAsync("INSERT INTO inv.allocations (inv_unit_id, order_id, status, created_at, updated_at) VALUES (@fg, @order, 'active', 1, 1), (@fg, @order, 'active', 1, 1)", new { fg, order });
        Assert.True(await M1Line.Violations(x.C, "INV-A1") >= 2);
        await x.C.ExecuteAsync("INSERT INTO inv.inventory_units (unit_kind, lot_id, qty, uom, stock_status, location_id, opened_at) VALUES ('fg', @lot, 2, 'ea', 'quality', @loc, 1)", new { lot = x.Ids.LotA, loc = await Loc(x.C, "WH-0001") });
        Assert.True(await M1Line.Violations(x.C, "INV-L5") >= 2);
    }
}
