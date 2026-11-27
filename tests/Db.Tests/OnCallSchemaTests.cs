using Dapper;
using Npgsql;
using Plant.Migrator;

namespace Db.Tests;

public class OnCallSchemaTests
{
    static string SeedPath { get; } = Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "oncall.sql");

    static async Task<NpgsqlConnection> OpenAs(TestDb db, string role)
    {
        var c = await db.OpenAsync();
        await c.ExecuteAsync($"SET ROLE {role}");
        return c;
    }

    static async Task<string> SqlStateOf(NpgsqlConnection c, string sql)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(sql));
        return e.SqlState;
    }

    [Fact]
    public async Task Schema_lint_passes_with_oncall()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        Assert.Contains("oncall", SchemaLint.ProductSchemas);
        Assert.Empty(await SchemaLint.RunAsync(c));
        Assert.Equal(9, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.table_catalog WHERE table_name LIKE 'oncall.%'")); // 0007 six, 0008 the roster two, 0010 the AI usage
    }

    [Fact]
    public async Task Oncall_role_writes_only_oncall()
    {
        await using var db = await TestDb.CreateAsync();
        await using (var admin = await db.OpenAsync())
            await admin.ExecuteAsync("INSERT INTO oncall.pages (equipment_code, op_code, down_at, status) VALUES ('COAT-A1', 'P03', 100, 'notifying')");
        await using var c = await OpenAs(db, "vgf_oncall");
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO oncall.page_events (page_id, kind, detail) SELECT page_id, 'messenger_sent', '첫 알림' FROM oncall.pages"));
        Assert.Equal("42501", await SqlStateOf(c, "INSERT INTO wip.lots (lot_code) VALUES ('X')"));
        Assert.Equal("42501", await SqlStateOf(c, "SELECT count(*) FROM wip.lots"));
        // The grant is append only for events and column level for pages; nothing deletes.
        Assert.Equal("42501", await SqlStateOf(c, "UPDATE oncall.page_events SET detail = 'x'"));
        Assert.Equal("42501", await SqlStateOf(c, "DELETE FROM oncall.pages"));
        Assert.Equal("42501", await SqlStateOf(c, "UPDATE oncall.pages SET equipment_code = 'X'"));
        Assert.Equal(1, await c.ExecuteAsync("UPDATE oncall.pages SET status = 'calling'"));
    }

    [Fact]
    public async Task App_role_cannot_write_oncall()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await OpenAs(db, "vgf_app");
        Assert.Equal("42501", await SqlStateOf(c, "INSERT INTO oncall.pages (equipment_code, op_code, down_at, status) VALUES ('COAT-A1', 'P03', 100, 'notifying')"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM oncall.pages"));
    }

    [Fact]
    public async Task Same_alert_pages_once()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        const string insert = "INSERT INTO oncall.pages (equipment_code, op_code, down_at, status) VALUES ('COAT-A1', 'P03', 100, 'notifying')";
        await c.ExecuteAsync(insert);
        var e = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(insert));
        Assert.Equal("uq_pages_alert", e.ConstraintName);
    }

    [Fact]
    public async Task Seed_covers_every_op()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(SeedPath));
        await c.ExecuteAsync(File.ReadAllText(SeedPath)); // running it again changes nothing
        Assert.Equal(14, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM oncall.people"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>(@"SELECT count(*) FROM oncall.people WHERE phone !~ '^\+00-0000-00\d\d$' OR phone <> '+00-0000-' || lpad(person_id::text, 4, '0')"));
        var uncovered = await c.QueryAsync<string>("""
            SELECT 'P' || lpad(n::text, 2, '0') FROM generate_series(1, 25) n
            WHERE NOT EXISTS (SELECT 1 FROM oncall.coverage WHERE scope_kind = 'op' AND scope_code = 'P' || lpad(n::text, 2, '0') AND rank = 1)
            """);
        Assert.Empty(uncovered);
        Assert.Equal(25 * 2, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM oncall.coverage WHERE scope_kind = 'op'"));
        Assert.Equal(6, await c.ExecuteScalarAsync<int>("SELECT person_id FROM oncall.coverage WHERE scope_kind = 'line' AND scope_code = '*' AND rank = 3"));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT person_id FROM oncall.coverage WHERE scope_kind = 'equipment' AND scope_code = 'COAT-A1' AND rank = 1"));
        Assert.Equal(4, await c.ExecuteScalarAsync<int>("SELECT person_id FROM oncall.coverage WHERE scope_kind = 'op' AND scope_code = 'P07' AND rank = 1"));

        // Spec D10: three owners per zone (two shifts and one off), two MES managers; the owners speak ko 6, hu 3, en 3.
        Assert.Equal(["assembly:3", "electrode:3", "formation:3", "line:2", "shipping:3"],
            await c.QueryAsync<string>("SELECT zone || ':' || count(*) FROM oncall.people GROUP BY zone ORDER BY zone"));
        Assert.Equal(["en:3", "hu:3", "ko:6"],
            await c.QueryAsync<string>("SELECT language || ':' || count(*) FROM oncall.people WHERE role = 'equipment_owner' GROUP BY language ORDER BY language"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM oncall.people WHERE (role = 'mes_manager') <> (zone = 'line')"));
        // An owner is never the deputy of the same scope: rank 2 comes from another person.
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM oncall.coverage a JOIN oncall.coverage b ON b.scope_kind = a.scope_kind AND b.scope_code = a.scope_code AND b.rank = 2
            WHERE a.rank = 1 AND a.person_id = b.person_id
            """));
    }

    [Fact]
    public async Task Seed_updates_an_older_seed()
    {
        // A demo database seeded before 0008 keeps its rows; running the seed again brings people and coverage to the new roster.
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync("""
            INSERT INTO oncall.people (person_id, name, role, language, phone, messenger_handle) VALUES (3, 'Kovács Bence', 'equipment_owner', 'hu', '+00-0000-0003', '@kovacs.bence');
            INSERT INTO oncall.coverage (scope_kind, scope_code, person_id, rank, shift) VALUES ('op', 'P07', 3, 1, 'all');
            """);
        await c.ExecuteAsync(File.ReadAllText(SeedPath));
        Assert.Equal("electrode", await c.ExecuteScalarAsync<string>("SELECT zone FROM oncall.people WHERE person_id = 3"));
        Assert.Equal(4, await c.ExecuteScalarAsync<int>("SELECT person_id FROM oncall.coverage WHERE scope_kind = 'op' AND scope_code = 'P07' AND rank = 1"));
    }

    [Fact]
    public async Task Roster_shift_is_one_per_person_and_start()
    {
        await using var db = await TestDb.CreateAsync();
        await using var c = await db.OpenAsync();
        await c.ExecuteAsync(File.ReadAllText(SeedPath));
        await c.ExecuteAsync("SET ROLE vgf_oncall");
        const string insert = """
            INSERT INTO oncall.roster_shifts (person_id, shift_kind, start_wall, end_wall, source_ref, seen_wall)
            VALUES (1, 'day', '2026-11-17 07:00+09', '2026-11-17 19:00+09', 'WFM-1', '2026-11-17 06:00+09')
            """;
        await c.ExecuteAsync(insert);
        Assert.Equal("uq_roster_person_start", (await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(insert))).ConstraintName);
        Assert.Equal("ck_roster_shifts_kind", (await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(insert.Replace("'day'", "'evening'").Replace("07:00", "08:00")))).ConstraintName);
        Assert.Equal("ck_roster_shifts_span", (await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(insert.Replace("19:00+09", "06:00+09")))).ConstraintName);
        Assert.Equal(1, await c.ExecuteAsync("UPDATE oncall.roster_shifts SET shift_kind = 'night', end_wall = end_wall + interval '1 hour', source_ref = 'WFM-2', seen_wall = now()"));
        Assert.Equal("42501", await SqlStateOf(c, "UPDATE oncall.roster_shifts SET person_id = 2"));
        Assert.Equal("42501", await SqlStateOf(c, "DELETE FROM oncall.roster_shifts"));
        Assert.Equal(1, await c.ExecuteAsync("INSERT INTO oncall.roster_sync (sync_id, synced_wall, source_file, shift_count) VALUES (1, now(), 'config/oncall-roster.json', 1)"));
        Assert.Equal("ck_roster_sync_one", (await Assert.ThrowsAsync<PostgresException>(() =>
            c.ExecuteAsync("INSERT INTO oncall.roster_sync (sync_id, synced_wall, source_file, shift_count) VALUES (2, now(), 'x', 0)"))).ConstraintName);
    }
}
