using Dapper;
using Eap.Gateway;
using FactorySim.Kernel;
using FactorySim.Lockstep;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Checkpoint;

/// <param name="SourceDb">The database the lockstep run used.</param>
/// <param name="LedgerPath">The independent ledger file of the run.</param>
/// <param name="QuietLimit">checkpoint.md section 3: not quiet after this long means the save stops. 3 seconds [가정].</param>
/// <param name="MakeTemplate">Also keeps a sealed clone for fast restores. It needs the source free of connections.</param>
public sealed record SaveRequest(string Root, string Name, string SourceDb, string LedgerPath, TimeSpan? QuietLimit = null, bool MakeTemplate = true);

/// <param name="TemplateCopy">How long the template clone took, null when none was made.</param>
public sealed record SaveResult(string Directory, Manifest Manifest, TimeSpan? TemplateCopy);

/// <summary>
/// checkpoint.md sections 3 to 5, what exists at M0. Lockstep only: the factory is stopped between two events, the bundle goes into a side folder, the manifest goes in last, and only then does the folder
/// take its name. A refused save leaves no bundle behind.
/// </summary>
public sealed class CheckpointSaver(PgServer pg, CheckpointIdentity identity)
{
    static readonly TimeSpan DefaultQuietLimit = TimeSpan.FromSeconds(3);

    static readonly SortedDictionary<string, string> Absent = new(StringComparer.Ordinal)
    {
        [BundleFiles.Truth] = "셀 정답을 만드는 모듈이 M2 전에는 없습니다",
    };

    /// <param name="closeConnections">Called before the template clone: the source of a clone may have no connections.</param>
    public async Task<SaveResult> SaveAsync(LockstepFactory factory, SaveRequest request, Func<Task>? closeConnections = null, CancellationToken ct = default)
    {
        CheckpointName.Check(request.Name);
        if (factory.Mode != ChannelModes.Locked)
            throw new CheckpointRefusedException("라이브 모드는 체크포인트를 저장하지 않습니다. 저장은 잠금 모드에서만 합니다(checkpoint.md 1장).");
        if (identity.GitCommit is "" or "unknown")
            throw new CheckpointRefusedException("코드 커밋을 알 수 없어 저장하지 않습니다. 복원 때 비교할 값이 없습니다. './demo checkpoint save' 로 실행하세요.");
        var dir = CheckpointName.Directory(request.Root, request.Name);
        if (Directory.Exists(dir)) throw new CheckpointRefusedException($"체크포인트 '{request.Name}' 이 이미 있습니다({dir}). 다른 이름을 쓰거나 폴더를 지운 뒤 다시 실행하세요.");
        Directory.CreateDirectory(request.Root);

        var quiet = await factory.HoldAtQuietPointAsync(request.QuietLimit ?? DefaultQuietLimit, ct);
        if (!quiet.IsQuiet)
        {
            var reason = string.Join("; ", quiet.Blocking);
            await File.AppendAllTextAsync(Path.Combine(request.Root, "save-aborted.log"), $"{request.Name}: {reason}\n", ct);
            throw new CheckpointRefusedException($"조용한 지점에 닿지 못해 저장을 중단했습니다: {reason}. 아무것도 쓰지 않았습니다. 처리가 끝난 뒤 다시 저장하세요.");
        }
        var partial = dir + ".partial";
        try { return await WriteAsync(factory, request, dir, partial, closeConnections, ct); }
        catch
        {
            if (Directory.Exists(partial)) Directory.Delete(partial, true); // a save that failed leaves nothing that looks like one
            throw;
        }
        finally { factory.Release(); }
    }

    async Task<SaveResult> WriteAsync(LockstepFactory factory, SaveRequest request, string dir, string partial, Func<Task>? closeConnections, CancellationToken ct)
    {
        if (Directory.Exists(partial)) Directory.Delete(partial, true);
        Directory.CreateDirectory(partial);
        string In(string file) => Path.Combine(partial, file);

        var state = factory.Capture();
        await File.WriteAllBytesAsync(In(BundleFiles.State), StateSerializer.Pack(state), ct);
        await File.WriteAllBytesAsync(In(BundleFiles.Ledger), StateSerializer.Gzip(await File.ReadAllBytesAsync(request.LedgerPath, ct)), ct);
        await File.WriteAllBytesAsync(In(BundleFiles.Lines), StateSerializer.Gzip(System.Text.Encoding.UTF8.GetBytes(string.Concat(factory.Events.Lines.Select(l => l + "\n")))), ct);
        // Lockstep has no Gateway, so its file is made now: an empty outbox and the last seq the simulator gives (checkpoint.md section 3).
        await Spool.WriteForCheckpointAsync(In(BundleFiles.Spool), state.Equipment.ToDictionary(e => e.Code, e => e.Machine.Seq));
        await File.WriteAllBytesAsync(In(BundleFiles.Config), BundleJson.Write(new ConfigFile(identity.GitCommit, identity.SchemaVersion, null, state.Scenario.Name, state.Scenario.Hash, state.Scenario.Seed,
            identity.EquipmentConfigHash, state.Scenario.PhysicsHash, null, identity.DotnetVersion)), ct);
        await pg.DumpAsync(request.SourceDb, In(BundleFiles.Dump), ct);

        long txn;
        await using (var c = new NpgsqlConnection(pg.Connection(request.SourceDb)))
            txn = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT count(*) FROM audit.txn_log", cancellationToken: ct));

        var files = new SortedDictionary<string, FileEntry>(StringComparer.Ordinal);
        foreach (var f in BundleFiles.Required) files[f] = BundleJson.Entry(In(f));

        var manifest = new Manifest(CheckpointVerifier.Format, request.Name, state.Clock.Tick, ChannelModes.Locked, files, Absent, new Counts(null, txn, state.Events.Lines), state.Events.Hash);
        await File.WriteAllBytesAsync(In(BundleFiles.Manifest), BundleJson.Write(manifest), ct); // last: its presence means the rest is complete
        Directory.Move(partial, dir);

        // The cache comes after the bundle is complete, with the factory still held, so it is the same moment as the dump. Nothing can fail after it,
        // so a failed save never leaves a template behind, and a template that fails leaves a good bundle that restores from the dump.
        TimeSpan? copy = null;
        if (request.MakeTemplate)
        {
            if (closeConnections is not null) await closeConnections();
            copy = await MakeTemplateAsync(request.SourceDb, CheckpointName.Template(request.Name, files[BundleFiles.Dump].Sha256), ct);
        }
        return new SaveResult(dir, manifest, copy);
    }

    /// <summary>A cache of the database. Failing here costs speed, not the checkpoint: the dump is the stored form and a restore falls back to it. A half-made cache is dropped.</summary>
    async Task<TimeSpan?> MakeTemplateAsync(string source, string template, CancellationToken ct)
    {
        try
        {
            await pg.DropTemplateAsync(template, ct);
            var copy = await pg.CloneAsync(source, template, ct: ct);
            await pg.SealTemplateAsync(template, ct);
            return copy;
        }
        catch (NpgsqlException e)
        {
            Console.Error.WriteLine($"[주의] 템플릿 복제본을 만들지 못했습니다({(e as PostgresException)?.SqlState}: {e.Message}). 복원은 pg_restore 로 합니다.");
            try { await pg.DropTemplateAsync(template, ct); } catch (NpgsqlException) { } // the clone may have made it before the seal failed
            return null;
        }
    }
}
