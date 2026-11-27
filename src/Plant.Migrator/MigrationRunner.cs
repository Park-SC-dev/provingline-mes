using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Plant.Migrator;

/// <summary>A migration file that was already applied now has different content.</summary>
public sealed class MigrationHashMismatchException(string file, string recorded, string actual)
    : Exception($"마이그레이션 {file} 의 내용이 적용 당시와 다릅니다 (기록 {recorded[..12]}, 현재 {actual[..12]}). 적용된 파일은 고치지 말고 새 번호 파일을 추가하세요.")
{
    public string File { get; } = file;
}

/// <summary>An applied file is gone, or a new file sorts before the newest applied one.</summary>
public sealed class MigrationOrderException(string message) : Exception(message);

/// <summary>Applies plain SQL files from a directory in name order, once each, and records a SHA-256 in ops.schema_migrations.</summary>
public static class MigrationRunner
{
    const long AdvisoryLockKey = 0x56474D49_47524154; // "VGMIGRAT": one migrator at a time per database.

    public static string HashOf(string sql) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql.ReplaceLineEndings("\n"))));

    /// <summary>Hash over all migration files; tests use it to name a template database that changes with the SQL.</summary>
    public static string DirectoryHash(string directory)
    {
        var parts = Files(directory).Select(f => Path.GetFileName(f) + ":" + HashOf(File.ReadAllText(f)));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
    }

    static string[] Files(string directory)
    {
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException($"마이그레이션 폴더가 없습니다: {directory}");
        return Directory.GetFiles(directory, "*.sql").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToArray();
    }

    /// <returns>file names applied by this call.</returns>
    public static async Task<IReadOnlyList<string>> ApplyAsync(string connectionString, string directory, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition($"SELECT pg_advisory_lock({AdvisoryLockKey})", cancellationToken: ct));
        try
        {
            await EnsureLedger(conn, ct);
            var recorded = (await conn.QueryAsync<(string version, string sha256)>(new CommandDefinition(
                "SELECT version, sha256 FROM ops.schema_migrations", cancellationToken: ct))).ToDictionary(r => r.version, r => r.sha256);
            var applied = new List<string>();
            var files = Files(directory);
            var present = files.Select(Path.GetFileName).ToHashSet();
            var missing = recorded.Keys.Where(k => !present.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
                throw new MigrationOrderException($"적용된 마이그레이션 파일이 폴더에서 사라졌습니다: {string.Join(", ", missing)}. 파일을 되돌리세요. 이미 적용된 이력은 지울 수 없습니다.");
            var newest = recorded.Keys.OrderBy(k => k, StringComparer.Ordinal).LastOrDefault();
            var late = files.Select(f => Path.GetFileName(f)!).Where(n => !recorded.ContainsKey(n) && newest != null && string.CompareOrdinal(n, newest) < 0).ToList();
            if (late.Count > 0)
                throw new MigrationOrderException($"이미 적용된 {newest} 보다 앞 번호의 새 파일이 있습니다: {string.Join(", ", late)}. 번호를 마지막 번호보다 크게 바꾸세요.");
            foreach (var path in files)
            {
                var name = Path.GetFileName(path);
                var sql = await File.ReadAllTextAsync(path, ct);
                var hash = HashOf(sql);
                if (recorded.TryGetValue(name, out var old))
                {
                    if (old != hash) throw new MigrationHashMismatchException(name, old, hash);
                    continue;
                }
                await using var tx = await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(new CommandDefinition(sql, transaction: tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition("INSERT INTO ops.schema_migrations (version, sha256) VALUES (@name, @hash)", new { name, hash }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                applied.Add(name);
            }
            return applied;
        }
        finally
        {
            // No token: the unlock must run even when the caller gave up.
            await conn.ExecuteAsync($"SELECT pg_advisory_unlock({AdvisoryLockKey})");
        }
    }

    const long BootstrapLockKey = 0x56474D52_4F4C4553; // "VGMROLES": roles are cluster-wide, so serialize every bootstrap on the cluster.

    /// <summary>Runs db/bootstrap/roles.sql once at a time. Roles belong to the cluster, not to a database, so concurrent CREATE ROLE from many databases races (tuple concurrently updated).</summary>
    public static async Task BootstrapRolesAsync(string connectionString, string rolesSqlPath, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition($"SELECT pg_advisory_lock({BootstrapLockKey})", cancellationToken: ct));
        try { await conn.ExecuteAsync(new CommandDefinition(await File.ReadAllTextAsync(rolesSqlPath, ct), cancellationToken: ct)); }
        finally { await conn.ExecuteAsync($"SELECT pg_advisory_unlock({BootstrapLockKey})"); }
    }

    // The ledger must exist before the first file runs, so it is created here rather than in 0001.
    static async Task EnsureLedger(NpgsqlConnection conn, CancellationToken ct) => await conn.ExecuteAsync(new CommandDefinition("""
        CREATE SCHEMA IF NOT EXISTS ops;
        CREATE TABLE IF NOT EXISTS ops.schema_migrations (
          version      text PRIMARY KEY,
          sha256       text NOT NULL CONSTRAINT ck_schema_migrations_sha CHECK (sha256 ~ '^[0-9a-f]{64}$'),
          applied_wall timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        COMMENT ON TABLE ops.schema_migrations IS '적용한 마이그레이션 파일과 해시. 적용된 파일이 몰래 바뀌면 다음 실행에서 잡으려고 둡니다.';
        COMMENT ON COLUMN ops.schema_migrations.version IS '마이그레이션 파일 이름. 이름 순서가 적용 순서이고 한 파일은 한 번만 적용됩니다';
        COMMENT ON COLUMN ops.schema_migrations.sha256 IS '적용 당시 파일 내용의 SHA-256. 달라지면 실행기가 실패해 이력이 바뀌는 일을 막습니다';
        COMMENT ON COLUMN ops.schema_migrations.applied_wall IS '적용한 실제 시각. 언제 스키마가 바뀌었는지 장애 분석에 씁니다';
        """, cancellationToken: ct));
}
