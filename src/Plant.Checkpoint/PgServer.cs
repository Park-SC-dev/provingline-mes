using System.Diagnostics;
using Dapper;
using System.Text.RegularExpressions;
using Npgsql;

namespace Plant.Checkpoint;

/// <summary>The PostgreSQL cluster: pg_dump and pg_restore as the stored form, a template clone as the fast one (checkpoint.md section 4). LC_ALL is set for the tools as for the server.</summary>
public sealed partial record PgServer(string Bin, string Host = "127.0.0.1", int Port = 55440, string User = "provingline")
{
    public static PgServer Default => new(Environment.GetEnvironmentVariable("PGBIN") is { Length: > 0 } bin ? bin : "/opt/homebrew/opt/postgresql@18/bin");

    /// <summary>Pooling is off: a pooled admin connection left open would block the DROP or the clone that follows.</summary>
    public string Connection(string database, string? user = null) => $"Host={Host};Port={Port};Username={CheckName(user ?? User)};Database={CheckName(database)};Pooling=false;Timeout=5;Command Timeout=300";

    /// <summary>
    /// A database or role name goes into DDL text (DROP, CREATE, ALTER cannot take parameters), into a connection string and into tool arguments, so only this shape gets in.
    /// Anything else is refused before any text is built. Quoting alone is not the guard.
    /// </summary>
    public static string CheckName(string name)
    {
        if (!Identifier().IsMatch(name))
            throw new CheckpointRefusedException($"데이터베이스 이름 '{name}' 을 쓸 수 없습니다. 영문 소문자, 숫자, '_' 로 63자 안, 숫자로 시작하지 않게 지으세요.");
        return name;
    }

    static string CheckMethod(string method) => method is "clone" or "copy" ? method : throw new CheckpointRefusedException($"file_copy_method '{method}' 은 clone, copy 만 쓸 수 있습니다.");

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Identifier();

    async Task<NpgsqlConnection> AdminAsync(CancellationToken ct)
    {
        var c = new NpgsqlConnection(Connection("postgres"));
        await c.OpenAsync(ct);
        return c;
    }

    public async Task<bool> ExistsAsync(string database, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @database)", new { database }, cancellationToken: ct));
    }

    /// <summary>Everyone connected to a database right now, this one excluded. Anything here at restore time would be left holding answers from before the restore.</summary>
    public async Task<long> ClientsAsync(string database, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM pg_stat_activity WHERE datname = @database AND pid <> pg_backend_pid()", new { database }, cancellationToken: ct));
    }

    public async Task DropAsync(string database, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"DROP DATABASE IF EXISTS \"{CheckName(database)}\"", cancellationToken: ct));
    }

    public async Task CreateEmptyAsync(string database, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"CREATE DATABASE \"{CheckName(database)}\" TEMPLATE template0", cancellationToken: ct));
    }

    public async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"ALTER DATABASE \"{CheckName(from)}\" RENAME TO \"{CheckName(to)}\"", cancellationToken: ct));
    }

    /// <summary>
    /// CREATE DATABASE from a source nobody is connected to, by file clone. Returns how long the command took. Only this copy is timed: it is the number the spec asks for.
    /// The setting is per session, so nothing else on the server changes. On a file system without clones the command fails, and the caller goes to pg_restore.
    /// </summary>
    public async Task<TimeSpan> CloneAsync(string source, string target, string method = "clone", CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"SET file_copy_method = {CheckMethod(method)}", cancellationToken: ct));
        var started = Stopwatch.GetTimestamp();
        await c.ExecuteAsync(new CommandDefinition($"CREATE DATABASE \"{CheckName(target)}\" TEMPLATE \"{CheckName(source)}\" STRATEGY FILE_COPY", cancellationToken: ct));
        return Stopwatch.GetElapsedTime(started);
    }

    /// <summary>A template nobody can connect to, which is what lets it be cloned at any time.</summary>
    public async Task SealTemplateAsync(string database, CancellationToken ct = default)
    {
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"ALTER DATABASE \"{CheckName(database)}\" WITH ALLOW_CONNECTIONS false IS_TEMPLATE true", cancellationToken: ct));
    }

    /// <summary>A sealed template refuses DROP until it is unsealed. For a cache that is being replaced.</summary>
    public async Task DropTemplateAsync(string database, CancellationToken ct = default)
    {
        CheckName(database);
        if (!await ExistsAsync(database, ct)) return;
        await using var c = await AdminAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"ALTER DATABASE \"{CheckName(database)}\" WITH ALLOW_CONNECTIONS true IS_TEMPLATE false", cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition($"DROP DATABASE \"{CheckName(database)}\"", cancellationToken: ct));
    }

    /// <summary>The stored form of the DB bundle. sim table rows stay out, so a dump can never carry the answer key (checkpoint.md section 2). No sim schema exists at M0.</summary>
    public Task DumpAsync(string database, string file, CancellationToken ct = default) =>
        RunAsync("pg_dump", ["-h", Host, "-p", Port.ToString(), "-U", User, "-d", CheckName(database), "-Fc", "--exclude-table-data=sim.*", "-f", file], ct);

    public Task RestoreAsync(string file, string database, CancellationToken ct = default) =>
        RunAsync("pg_restore", ["-h", Host, "-p", Port.ToString(), "-U", User, "-d", CheckName(database), "--exit-on-error", "-j4", file], ct);

    async Task RunAsync(string tool, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(Bin, tool)) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["LC_ALL"] = "en_US.UTF-8";
        using var p = Process.Start(start) ?? throw new InvalidOperationException($"{tool} 를 시작하지 못했습니다.");
        var output = p.StandardOutput.ReadToEndAsync(ct);
        var error = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        await output;
        if (p.ExitCode != 0) throw new CheckpointRefusedException($"{tool} 가 실패했습니다(종료 코드 {p.ExitCode}). {(await error).Trim()}");
    }
}
