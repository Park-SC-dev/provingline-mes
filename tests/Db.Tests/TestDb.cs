using Dapper;
using Npgsql;
using Plant.Migrator;

namespace Db.Tests;

/// <summary>
/// Real PostgreSQL, no mocks. The demo server (./demo start, 127.0.0.1:55440) must be running.
/// The migrated schema is built once into a template database whose name carries the hash of db/migrations,
/// and every test gets its own cheap clone of it.
/// </summary>
public sealed class TestDb : IAsyncDisposable
{
    const string Host = "Host=127.0.0.1;Port=55440;Username=provingline;Maximum Pool Size=4;Timeout=5";
    static readonly Lazy<Task<string>> Template = new(BuildTemplate);

    public static string MigrationsDir { get; } = FindDb("migrations");
    public static string RolesSql { get; } = Path.Combine(FindDb("bootstrap"), "roles.sql");
    public static string AdminHost => Host;
    public string Name { get; }
    public string ConnectionString => $"{Host};Database={Name}";

    TestDb(string name) => Name = name;

    public static async Task<TestDb> CreateAsync(bool migrated = true)
    {
        var name = "vgf_t_" + Guid.NewGuid().ToString("N")[..16];
        var tpl = migrated ? await Template.Value : "template1";
        await using var admin = await Admin();
        await admin.ExecuteAsync($"CREATE DATABASE {name} TEMPLATE {tpl}");
        return new TestDb(name);
    }

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var c = new NpgsqlConnection(ConnectionString);
        await c.OpenAsync();
        return c;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = await Admin();
        await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)");
    }

    // Every test in a process creates and drops its database through this one pool of four. CREATE and DROP DATABASE queue on the template
    // and on each other, so in a full parallel run a test can wait more than the 5 s that is right for an ordinary connection. The admin pool
    // waits up to 60 s for a free connection instead; a server that is really down still fails at once (connection refused).
    static readonly string AdminConnection = new NpgsqlConnectionStringBuilder(Host) { Database = "postgres", Timeout = 60 }.ConnectionString;

    static async Task<NpgsqlConnection> Admin()
    {
        var c = new NpgsqlConnection(AdminConnection);
        try { await c.OpenAsync(); }
        catch (NpgsqlException e)
        {
            throw new InvalidOperationException("PostgreSQL(127.0.0.1:55440)에 연결하지 못했습니다. 먼저 ./demo start 로 데모를 켜세요.", e);
        }
        return c;
    }

    static async Task<string> BuildTemplate()
    {
        var name = "vgf_tpl_" + MigrationRunner.DirectoryHash(MigrationsDir)[..16];
        await using var admin = await Admin();
        await admin.ExecuteAsync("SELECT pg_advisory_lock(7770001)");
        try
        {
            await MigrationRunner.BootstrapRolesAsync($"{Host};Database=postgres", RolesSql);
            if (await admin.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", new { name })) return name;
            foreach (var stale in await admin.QueryAsync<string>("SELECT datname FROM pg_database WHERE datname LIKE 'vgf\\_tpl\\_%'"))
                await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {stale} WITH (FORCE)");
            var building = name + "_b";
            await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {building} WITH (FORCE)");
            await admin.ExecuteAsync($"CREATE DATABASE {building}");
            await MigrationRunner.ApplyAsync($"{Host};Database={building}", MigrationsDir);
            NpgsqlConnection.ClearAllPools();
            await admin.ExecuteAsync($"ALTER DATABASE {building} RENAME TO {name}");
            return name;
        }
        finally { await admin.ExecuteAsync("SELECT pg_advisory_unlock(7770001)"); }
    }

    static string FindDb(string sub)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "db", sub);
            if (Directory.Exists(p)) return p;
        }
        throw new DirectoryNotFoundException($"db/{sub} 폴더를 찾지 못했습니다.");
    }
}

/// <summary>
/// The one shared test seed, tests/fixtures/mini-line.sql (J17): equipment, capabilities, recipe v1, trays, material units and the test-only reasons Q1 and E1.
/// Every test helper that needs a line loads it through here instead of inserting master data inline.
/// </summary>
public static class MiniLine
{
    public static string Path { get; } = Find();

    /// <param name="equipment">Codes to create, comma separated. The default is both M0 test machines; "-" creates none.</param>
    /// <param name="carriers">How many trays T-0001.. to create.</param>
    public static async Task LoadAsync(NpgsqlConnection c, string equipment = "STK-3,STK-01", int carriers = 400)
    {
        // The settings are session level, so the file must run on this same connection.
        await c.ExecuteAsync("SELECT set_config('vgf.mini_equipment', @equipment, false), set_config('vgf.mini_carriers', @carriers, false)",
            new { equipment, carriers = carriers.ToString() });
        await c.ExecuteAsync(File.ReadAllText(Path));
    }

    public static async Task LoadAsync(this TestDb db, string equipment = "STK-3,STK-01", int carriers = 400)
    {
        await using var c = await db.OpenAsync();
        await LoadAsync(c, equipment, carriers);
    }

    /// <summary>carrier_id of the tray the n-th test lot sits in; tests use it where they insert a lot inline.</summary>
    public static string CarrierOf(string numberExpression) =>
        $"(SELECT carrier_id FROM wip.carriers WHERE carrier_code = 'T-' || lpad(({numberExpression})::text, 4, '0'))";

    static string Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = System.IO.Path.Combine(d.FullName, "tests", "fixtures", "mini-line.sql");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("tests/fixtures/mini-line.sql 을 찾지 못했습니다.");
    }
}
