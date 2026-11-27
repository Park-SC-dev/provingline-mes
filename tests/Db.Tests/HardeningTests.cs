using Dapper;
using Npgsql;
using Plant.Migrator;

namespace Db.Tests;

public class HardeningTests
{
    const string Hash = "decode(repeat('00', 32), 'hex')";
    static PostgresException Pg(Exception e) => Assert.IsType<PostgresException>(e);
    static async Task<PostgresException> Fails(NpgsqlConnection c, string sql, object? args = null)
        => Pg(await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync(sql, args)));

    static Task<long> Sys(NpgsqlConnection c, string id) => c.ExecuteScalarAsync<long>(
        $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) VALUES (@id,'MasterChange','SYS',{Hash},'{{}}','t','system',0) RETURNING txn_no", new { id });

    static Task<int> Eqp(NpgsqlConnection c, short eq, string id, long seq) => c.ExecuteAsync(
        $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, equipment_id, seq, request_hash, response_json, actor, actor_role, factory_at) VALUES (@id,'TrackIn','EQP',@eq,@seq,{Hash},'{{}}','e','eap',0)", new { id, eq, seq });

    const string Recipe = "(SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-08')";

    /// <summary>The shared test seed (tests/fixtures/mini-line.sql) plus equipment E1, one route step (op 8) and a tray lot L1.</summary>
    static async Task<(short eq, long lot)> Plant_(NpgsqlConnection c)
    {
        await MiniLine.LoadAsync(c);
        var eq = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E1','single') RETURNING equipment_id");
        await c.ExecuteAsync("INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 8)"); // as admin: apps cannot write master data
        var lot = await c.ExecuteScalarAsync<long>($"INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id) VALUES ('L1','tray',1,1,1,10,10,0,{MiniLine.CarrierOf("1")}) RETURNING lot_id");
        return (eq, lot);
    }

    [Fact]
    public async Task Equipment_txn_id_needs_equipment_colon_six_or_more_digits()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var eq = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E1','single') RETURNING equipment_id");
        Assert.Equal(1, await Eqp(c, eq, "E1:000001", 1));
        Assert.Equal(1, await Eqp(c, eq, "E1:1234567", 2)); // seven digits: six is a minimum width, not a cap
        foreach (var (id, seq) in new[] { ("E1:1", 3L), ("E1:12345", 4L), ("E1000003", 5L), ("E1:00000a", 6L) })
        {
            var e = await Fails(c, $"INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, equipment_id, seq, request_hash, response_json, actor, actor_role, factory_at) VALUES (@id,'TrackIn','EQP',@eq,@seq,{Hash},'{{}}','e','eap',0)", new { id, eq, seq });
            Assert.Equal("ck_txn_log_txn_id_format", e.ConstraintName);
        }
        Assert.Equal(1, await Sys(c, "anything goes") > 0 ? 1 : 0); // non-EQP sources are not constrained
    }

    [Fact]
    public async Task A_run_records_three_transactions_and_app_can_set_start_txn()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var (eq, lot) = await Plant_(c);
        var tIn = await Sys(c, "SYS:1"); var tStart = await Sys(c, "SYS:2");
        var run = await c.ExecuteScalarAsync<long>($"INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at) VALUES (@lot,8,@eq,{Recipe},10,@tIn,1) RETURNING run_id", new { lot, eq, tIn });
        await c.ExecuteAsync("SET ROLE vgf_app");
        await c.ExecuteAsync("UPDATE wip.step_results SET run_state='R', started_at=2, start_txn_no=@tStart WHERE run_id=@run", new { tStart, run });
        Assert.Equal(tStart, await c.ExecuteScalarAsync<long>("SELECT start_txn_no FROM wip.step_results WHERE run_id=@run", new { run }));
        var e = await Fails(c, "UPDATE wip.step_results SET start_txn_no = 999999 WHERE run_id=@run", new { run });
        Assert.Equal("fk_step_results_start_txn", e.ConstraintName);
    }

    [Fact]
    public async Task App_cannot_write_master_data()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("SET ROLE vgf_app");
        Assert.Equal("42501", (await Fails(c, "INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1,1,7)")).SqlState);
        Assert.Equal("42501", (await Fails(c, "INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E9','roll')")).SqlState);
    }

    [Fact]
    public async Task Hold_blocks_run_creation_at_the_database_by_equipment_and_by_lot()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var (eq, lot) = await Plant_(c);
        var t1 = await Sys(c, "SYS:1"); var t2 = await Sys(c, "SYS:2"); var t3 = await Sys(c, "SYS:3");
        var Insert = $"INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at) VALUES (@lot,8,@eq,{Recipe},10,@t,1)";

        var hold = await c.ExecuteScalarAsync<long>("INSERT INTO qual.holds (hold_kind, scope_kind, equipment_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('equipment','equipment',@eq,'EQ-FAULT','t',1,@t1) RETURNING hold_id", new { eq, t1 });
        var e = await Fails(c, Insert, new { lot, eq, t = t2 });
        Assert.Equal("VG001", e.SqlState);

        await c.ExecuteAsync("UPDATE qual.holds SET status='released', released_by='q', released_role='quality', released_at=2, released_txn_no=@t2 WHERE hold_id=@hold", new { t2, hold });
        await c.ExecuteAsync("INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality','lot',@lot,'Q-BURR','t',3,@t1)", new { lot, t1 });
        Assert.Equal("VG001", (await Fails(c, Insert, new { lot, eq, t = t3 })).SqlState);
    }

    [Fact]
    public async Task Step_run_is_allowed_when_no_hold_is_active()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var (eq, lot) = await Plant_(c);
        var t = await Sys(c, "SYS:1");
        Assert.Equal(1, await c.ExecuteAsync($"INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at) VALUES (@lot,8,@eq,{Recipe},10,@t,1)", new { lot, eq, t }));
    }

    [Fact]
    public async Task State_triggers_reject_transitions_not_in_the_table()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var (eq, lot) = await Plant_(c);
        var t = await Sys(c, "SYS:1");
        // lot: closed -> running is not a transition
        await c.ExecuteAsync("UPDATE wip.lots SET status='closed', closed_at=1 WHERE lot_id=@lot", new { lot });
        Assert.Equal("VG002", (await Fails(c, "UPDATE wip.lots SET status='running', closed_at=NULL WHERE lot_id=@lot", new { lot })).SqlState);
        // run: first state must be A
        Assert.Equal("VG002", (await Fails(c, $"INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at, run_state) VALUES (@lot,8,@eq,{Recipe},1,@t,1,'R')", new { lot, eq, t })).SqlState);
        // hold: released -> active is not a transition
        var h = await c.ExecuteScalarAsync<long>("INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality','unit',5,'Q-BURR','t',1,@t) RETURNING hold_id", new { t });
        await c.ExecuteAsync("UPDATE qual.holds SET status='released', released_by='q', released_role='quality', released_at=2, released_txn_no=@t WHERE hold_id=@h", new { t, h });
        Assert.Equal("VG002", (await Fails(c, "UPDATE qual.holds SET status='active', released_by=NULL, released_role=NULL, released_at=NULL, released_txn_no=NULL WHERE hold_id=@h", new { h })).SqlState);
    }

    [Fact]
    public async Task Only_allowed_roles_can_release_a_hold()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await MiniLine.LoadAsync(c); // unit 5 is a row of the shared test seed
        var t = await Sys(c, "SYS:1");
        var h = await c.ExecuteScalarAsync<long>("INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no) VALUES ('quality','unit',5,'Q-BURR','t',1,@t) RETURNING hold_id", new { t });
        var e = await Fails(c, "UPDATE qual.holds SET status='released', released_by='x', released_role='operator', released_at=2, released_txn_no=@t WHERE hold_id=@h", new { t, h });
        Assert.Equal("fk_holds_release_role", e.ConstraintName);
    }

    [Fact]
    public async Task Equipment_state_has_one_row_per_equipment_and_checks_values()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var eq = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E1','single') RETURNING equipment_id");
        await c.ExecuteAsync("INSERT INTO eqp.equipment_states (equipment_id, since_at) VALUES (@eq, 0)", new { eq });
        Assert.Equal("23505", (await Fails(c, "INSERT INTO eqp.equipment_states (equipment_id, since_at) VALUES (@eq, 0)", new { eq })).SqlState);
        Assert.Equal("ck_equipment_states_status", (await Fails(c, "UPDATE eqp.equipment_states SET status='sleeping'")).ConstraintName);
        await c.ExecuteAsync("SET ROLE vgf_app");
        Assert.Equal(1, await c.ExecuteAsync("UPDATE eqp.equipment_states SET status='productive', since_at=5, last_seq=3 WHERE equipment_id=@eq", new { eq }));
        Assert.Equal("42501", (await Fails(c, "UPDATE eqp.equipment_states SET equipment_id = 99")).SqlState);
    }

    [Fact]
    public async Task Real_logins_get_the_role_settings()
    {
        await using var db = await TestDb.CreateAsync();
        async Task<Dictionary<string, string>> Settings(string user)
        {
            await using var c = new NpgsqlConnection($"{TestDb.AdminHost.Replace("Username=provingline", "Username=" + user)};Database={db.Name};Pooling=false");
            await c.OpenAsync();
            Assert.Equal(user, await c.ExecuteScalarAsync<string>("SELECT current_user"));
            var d = new Dictionary<string, string>();
            foreach (var k in new[] { "statement_timeout", "lock_timeout", "idle_in_transaction_session_timeout", "default_transaction_read_only" })
                d[k] = (await c.ExecuteScalarAsync<string>($"SHOW {k}"))!;
            return d;
        }
        var app = await Settings("vgf_app");
        Assert.Equal("5s", app["statement_timeout"]);
        Assert.Equal("2s", app["lock_timeout"]);
        Assert.Equal("10s", app["idle_in_transaction_session_timeout"]);
        Assert.Equal("off", app["default_transaction_read_only"]);
        var ro = await Settings("vgf_readonly");
        Assert.Equal("1min", ro["statement_timeout"]);
        Assert.Equal("on", ro["default_transaction_read_only"]);

        await using var admin = await db.OpenAsync();
        Assert.False(await admin.ExecuteScalarAsync<bool>("SELECT rolinherit FROM pg_roles WHERE rolname='vgf_app'"));
        // readonly login: write refused even before privileges (read-only transaction, 25006)
        await using var r = new NpgsqlConnection($"{TestDb.AdminHost.Replace("Username=provingline", "Username=vgf_readonly")};Database={db.Name};Pooling=false");
        await r.OpenAsync(TestContext.Current.CancellationToken);
        Assert.Equal("25006", (await Fails(r, "INSERT INTO eqp.equipment_states (equipment_id, since_at) VALUES (1, 0)")).SqlState);
    }

    [Fact]
    public async Task Concurrent_role_bootstrap_from_many_connections_does_not_race()
    {
        await using var db = await TestDb.CreateAsync();
        var admin = TestDb.AdminHost + ";Database=postgres;Pooling=false";
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => MigrationRunner.BootstrapRolesAsync(admin, TestDb.RolesSql, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));
        await using var c = await db.OpenAsync();
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_roles WHERE rolname IN ('vgf_app','vgf_readonly')"));
    }
}
