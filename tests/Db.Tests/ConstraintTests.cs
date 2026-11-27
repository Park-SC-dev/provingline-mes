using Dapper;
using Npgsql;
using Plant.Migrator;

namespace Db.Tests;

public class ConstraintTests
{
    const string InsertTxn = """
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
        VALUES (@id, 'MasterChange', 'SYS', decode(repeat('00', 32), 'hex'), '{"ok":true}', 'tester', 'system', 0)
        RETURNING txn_no
        """;

    static async Task<NpgsqlException> Fails(NpgsqlConnection c, string sql, object? args = null)
        => await Assert.ThrowsAnyAsync<NpgsqlException>(() => c.ExecuteAsync(sql, args));

    static PostgresException Pg(Exception e) => Assert.IsType<PostgresException>(e);

    [Fact]
    public async Task Same_txn_id_twice_is_rejected()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(InsertTxn, new { id = "SYS:1" });
        var e = Pg(await Fails(c, InsertTxn, new { id = "SYS:1" }));
        Assert.Equal("23505", e.SqlState);
        Assert.Equal("uq_txn_log_txn_id", e.ConstraintName);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM audit.txn_log"));
    }

    [Fact]
    public async Task Txn_log_update_delete_and_truncate_are_rejected_even_for_the_owner()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(InsertTxn, new { id = "SYS:1" });
        foreach (var sql in new[] { "UPDATE audit.txn_log SET actor = 'x'", "DELETE FROM audit.txn_log", "TRUNCATE audit.txn_log CASCADE" })
        {
            var e = Pg(await Fails(c, sql));
            Assert.Equal("VG003", e.SqlState);
        }
        Assert.Equal("tester", await c.ExecuteScalarAsync<string>("SELECT actor FROM audit.txn_log"));
    }

    [Fact]
    public async Task App_role_can_append_but_not_change_the_ledger()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("SET ROLE vgf_app");
        await c.ExecuteAsync(InsertTxn, new { id = "SYS:1" });
        Assert.Equal("42501", Pg(await Fails(c, "UPDATE audit.txn_log SET actor = 'x'")).SqlState);
        Assert.Equal("42501", Pg(await Fails(c, "DELETE FROM audit.txn_log")).SqlState);
        Assert.Equal("42501", Pg(await Fails(c, "TRUNCATE audit.txn_log")).SqlState);
    }

    [Fact]
    public async Task Readonly_role_can_read_but_not_write()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(InsertTxn, new { id = "SYS:1" });
        await c.ExecuteAsync("SET ROLE vgf_readonly");
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM audit.txn_log"));
        Assert.Equal("42501", Pg(await Fails(c, InsertTxn, new { id = "SYS:2" })).SqlState);
        Assert.Equal("42501", Pg(await Fails(c, "INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E1','roll')")).SqlState);
        Assert.Equal("42501", Pg(await Fails(c, "UPDATE wip.lots SET qty = 0")).SqlState);
        Assert.Equal("42501", Pg(await Fails(c, "DELETE FROM qual.holds")).SqlState);
    }

    [Fact]
    public async Task Factory_time_domain_rejects_wall_clock_seconds()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        var e = Pg(await Fails(c, "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) VALUES ('SYS:9','MasterChange','SYS',decode(repeat('00',32),'hex'),'{}','a','r', 1790000000)"));
        Assert.Equal("23514", e.SqlState);
    }

    [Fact]
    public async Task Active_holds_is_the_single_judgement()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await MiniLine.LoadAsync(c); // units 5 and 77 are rows of the shared test seed now
        var eq = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E1','single') RETURNING equipment_id");
        var other = await c.ExecuteScalarAsync<short>("INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('E2','single') RETURNING equipment_id");
        var t1 = await c.ExecuteScalarAsync<long>(InsertTxn, new { id = "SYS:1" });
        var t2 = await c.ExecuteScalarAsync<long>(InsertTxn, new { id = "SYS:2" });
        var holdId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO qual.holds (hold_kind, scope_kind, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
            VALUES ('equipment', 'equipment', @eq, 'EQ-FAULT', 'tester', 10, @t1) RETURNING hold_id
            """, new { eq, t1 });
        await c.ExecuteAsync("""
            INSERT INTO qual.holds (hold_kind, scope_kind, unit_id, reason_code, placed_by, placed_at, placed_txn_no)
            VALUES ('quality', 'unit', 77, 'Q-BURR', 'tester', 11, @t1)
            """, new { t1 });

        const string Q = "SELECT hold_id, scope_kind FROM qual.active_holds(@units, @lot, @eq)";
        var hit = (await c.QueryAsync<(long, string)>(Q, new { units = Array.Empty<long>(), lot = (long?)null, eq })).ToList();
        Assert.Equal([(holdId, "equipment")], hit);
        Assert.Empty(await c.QueryAsync(Q, new { units = Array.Empty<long>(), lot = (long?)null, eq = other }));
        Assert.Single(await c.QueryAsync(Q, new { units = new long[] { 5, 77 }, lot = (long?)null, eq = other }));
        Assert.Equal(2, (await c.QueryAsync(Q, new { units = new long[] { 77 }, lot = (long?)null, eq })).Count());

        await c.ExecuteAsync("UPDATE qual.holds SET status='released', released_by='t', released_role='process', released_at=20, released_txn_no=@t2 WHERE hold_id=@holdId", new { t2, holdId });
        Assert.Empty(await c.QueryAsync(Q, new { units = Array.Empty<long>(), lot = (long?)null, eq }));
    }

    [Fact]
    public async Task Migrator_is_idempotent_and_records_hashes()
    {
        await using var db = await TestDb.CreateAsync(migrated: false);
        var first = await MigrationRunner.ApplyAsync(db.ConnectionString, TestDb.MigrationsDir, TestContext.Current.CancellationToken);
        Assert.Contains("0001_foundation.sql", first);
        Assert.Empty(await MigrationRunner.ApplyAsync(db.ConnectionString, TestDb.MigrationsDir, TestContext.Current.CancellationToken));
        await using var c = await db.OpenAsync();
        var rows = (await c.QueryAsync<(string, string)>("SELECT version, sha256 FROM ops.schema_migrations")).ToList();
        Assert.Equal(first.Count, rows.Count);
        Assert.All(rows, r => Assert.Matches("^[0-9a-f]{64}$", r.Item2));
    }

    [Fact]
    public async Task Migrator_fails_when_an_applied_file_is_deleted_or_a_lower_numbered_file_appears()
    {
        await using var db = await TestDb.CreateAsync(migrated: false);
        var dir = Directory.CreateTempSubdirectory("vgf-mig-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "0002_b.sql"), "CREATE SCHEMA IF NOT EXISTS ops;");
            await MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken);
            File.WriteAllText(Path.Combine(dir, "0001_a.sql"), "SELECT 1;");
            var late = await Assert.ThrowsAsync<MigrationOrderException>(() => MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken));
            Assert.Contains("0001_a.sql", late.Message);
            File.Delete(Path.Combine(dir, "0001_a.sql"));
            File.Delete(Path.Combine(dir, "0002_b.sql"));
            File.WriteAllText(Path.Combine(dir, "0003_c.sql"), "SELECT 1;");
            var gone = await Assert.ThrowsAsync<MigrationOrderException>(() => MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken));
            Assert.Contains("0002_b.sql", gone.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Migrator_fails_when_an_applied_file_changes()
    {
        await using var db = await TestDb.CreateAsync(migrated: false);
        var dir = Directory.CreateTempSubdirectory("vgf-mig-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "0001_a.sql"), "CREATE SCHEMA IF NOT EXISTS ops; CREATE TABLE ops.a (x int);");
            await MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken);
            File.WriteAllText(Path.Combine(dir, "0001_a.sql"), "CREATE SCHEMA IF NOT EXISTS ops; CREATE TABLE ops.a (x int, y int);");
            var ex = await Assert.ThrowsAsync<MigrationHashMismatchException>(() => MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken));
            Assert.Equal("0001_a.sql", ex.File);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_failing_migration_leaves_no_partial_state()
    {
        await using var db = await TestDb.CreateAsync(migrated: false);
        var dir = Directory.CreateTempSubdirectory("vgf-mig-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "0001_bad.sql"), "CREATE SCHEMA IF NOT EXISTS ops; CREATE TABLE ops.half (x int); SELECT 1/0;");
            await Assert.ThrowsAnyAsync<PostgresException>(() => MigrationRunner.ApplyAsync(db.ConnectionString, dir, TestContext.Current.CancellationToken));
            await using var c = await db.OpenAsync();
            Assert.Null(await c.ExecuteScalarAsync<string>("SELECT to_regclass('ops.half')::text"));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.schema_migrations"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
