using System.Text;
using FactorySim.Equipment;
using FactorySim.Kernel;
using Npgsql;
using ProvingLine.Contracts;

namespace Plant.Checkpoint;

/// <summary>A bundle that passed every check, with its state and lines already read and checked. Only this can be restored.</summary>
public sealed record VerifiedBundle(string Directory, Manifest Manifest, ConfigFile Config, FactoryState State, IReadOnlyList<string> Lines)
{
    public string Path(string file) => System.IO.Path.Combine(Directory, file);
}

public static class CheckpointVerifier
{
    public const int Format = 1;

    /// <summary>
    /// checkpoint.md section 5 steps 2 and 3: a missing manifest or file, a size, a hash, a commit, a schema, physics or equipment config that differs all stop the restore here, before anything is touched.
    /// So do a state of another format, a line file that is not the state's, and a ledger whose line count is not the state's: everything that can refuse refuses before the database is replaced.
    /// There is no override and no repair: a checkpoint that does not match is made again.
    /// </summary>
    public static VerifiedBundle Verify(string dir, CheckpointIdentity current)
    {
        const string Again = "체크포인트를 다시 만드세요.";
        if (!File.Exists(Path.Combine(dir, BundleFiles.Manifest)))
            throw new CheckpointRefusedException($"{dir} 에 {BundleFiles.Manifest} 이 없습니다. 저장이 끝나지 않은 묶음은 복원하지 않습니다. {Again}");
        var manifest = BundleJson.Read<Manifest>(Path.Combine(dir, BundleFiles.Manifest));
        if (manifest.Format != Format) throw new CheckpointRefusedException($"묶음 형식이 {manifest.Format}판이고 이 코드는 {Format}판입니다. 변환하지 않습니다. {Again}");
        if (manifest.CreatedInMode != ChannelModes.Locked) throw new CheckpointRefusedException($"잠금 모드가 아닌 '{manifest.CreatedInMode}' 에서 만든 묶음입니다. {Again}");

        foreach (var file in BundleFiles.Required)
        {
            if (!manifest.Files.TryGetValue(file, out var want)) throw new CheckpointRefusedException($"묶음 파일 {file} 이 manifest 에 없습니다. {Again}");
            var path = Path.Combine(dir, file);
            if (!File.Exists(path)) throw new CheckpointRefusedException($"묶음 파일 {file} 이 없습니다. 하나라도 빠지면 복원하지 않습니다. {Again}");
            var have = BundleJson.Entry(path);
            if (have != want) throw new CheckpointRefusedException($"묶음 파일 {file} 의 해시나 크기가 manifest 와 다릅니다({have.Bytes}바이트, 기록 {want.Bytes}바이트). 파일이 바뀌었습니다. {Again}");
        }

        var config = BundleJson.Read<ConfigFile>(Path.Combine(dir, BundleFiles.Config));
        void Same(string what, string stored, string now)
        {
            if (stored != now) throw new CheckpointRefusedException($"{what} 이 다릅니다(묶음 {stored}, 현재 {now}). 다른 코드로 복원하면 조용히 틀립니다. {Again}");
        }
        Same("코드 커밋", config.GitCommit, current.GitCommit);
        Same("스키마 버전", config.SchemaVersion, current.SchemaVersion);
        Same("물리 계수", config.PhysicsHash, current.PhysicsHash);
        Same("설비 구성", config.EquipmentConfigHash, current.EquipmentConfigHash);

        var state = StateSerializer.Unpack(File.ReadAllBytes(Path.Combine(dir, BundleFiles.State))); // refuses another format
        Same("상태의 물리 계수", state.Scenario.PhysicsHash, config.PhysicsHash);
        var lines = Encoding.UTF8.GetString(StateSerializer.Gunzip(File.ReadAllBytes(Path.Combine(dir, BundleFiles.Lines)))).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != state.Events.Lines || EventHash.Of(lines) != state.Events.Hash || state.Events.Hash != manifest.EventHash)
            throw new CheckpointRefusedException($"줄 파일이 상태와 맞지 않습니다(줄 {lines.Length}, 상태 {state.Events.Lines}). {Again}");
        var ledgerLines = Encoding.UTF8.GetString(StateSerializer.Gunzip(File.ReadAllBytes(Path.Combine(dir, BundleFiles.Ledger)))).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        if (ledgerLines != state.Ledger.Lines)
            throw new CheckpointRefusedException($"독립 원장이 {ledgerLines}줄인데 상태는 {state.Ledger.Lines}줄을 기록했습니다. {Again}");
        return new VerifiedBundle(dir, manifest, config, state, lines);
    }
}

/// <param name="Method">"clone" or "pg_restore".</param>
/// <param name="Copy">How long the clone took. Null for pg_restore.</param>
public sealed record DbRestoreResult(string Method, TimeSpan? Copy);

/// <summary>
/// checkpoint.md section 5 steps 4 and 5, and the files FactorySim loads at step 6. The demo and the tests run this same code. Each step replaces what was there entirely, so nothing from before the restore
/// can be answered from: the old spool goes with its -wal and -shm, in which an old answer could otherwise survive.
/// </summary>
public sealed class CheckpointRestorer(PgServer pg)
{
    /// <summary>The new database is built under a side name, so a failure leaves the old one standing. One retry, then it stops.</summary>
    public async Task<DbRestoreResult> ReplaceDatabaseAsync(VerifiedBundle b, string target, CancellationToken ct = default)
    {
        if (await pg.ExistsAsync(target, ct) && await pg.ClientsAsync(target, ct) is var clients and > 0)
            throw new CheckpointRefusedException($"데이터베이스 {target} 에 아직 연결이 {clients}개 있습니다. 전 프로세스를 끈 뒤 복원합니다. 'pgrep -fl vgf' 로 남은 프로세스를 확인하세요.");
        var side = target + "_restoring";
        try { return await BuildAndSwapAsync(b, side, target, ct); }
        catch (Exception e) when (e is PostgresException or NpgsqlException or CheckpointRefusedException)
        {
            Console.Error.WriteLine($"[주의] 데이터베이스 교체에 실패해 한 번 더 합니다: {e.Message}");
            return await BuildAndSwapAsync(b, side, target, ct);
        }
    }

    async Task<DbRestoreResult> BuildAndSwapAsync(VerifiedBundle b, string side, string target, CancellationToken ct)
    {
        await pg.DropAsync(side, ct);
        var result = await BuildAsync(b, side, ct);
        await pg.DropAsync(target, ct);
        await pg.RenameAsync(side, target, ct);
        return result;
    }

    /// <summary>The template if this bundle's own is there, else the stored dump. A hash test keeps the two equal (checkpoint.md section 4, T34).</summary>
    async Task<DbRestoreResult> BuildAsync(VerifiedBundle b, string database, CancellationToken ct)
    {
        var template = CheckpointName.Template(b.Manifest.Name, b.Manifest.Files[BundleFiles.Dump].Sha256);
        if (await pg.ExistsAsync(template, ct))
        {
            try { return new DbRestoreResult("clone", await pg.CloneAsync(template, database, ct: ct)); }
            catch (PostgresException e)
            {
                Console.Error.WriteLine($"[주의] 템플릿 복제에 실패해 pg_restore 로 합니다({e.SqlState}: {e.MessageText}).");
                await pg.DropAsync(database, ct);
            }
        }
        await pg.CreateEmptyAsync(database, ct);
        await pg.RestoreAsync(b.Path(BundleFiles.Dump), database, ct);
        return new DbRestoreResult("pg_restore", null);
    }

    /// <summary>The whole spool is replaced: main file, write-ahead log and shared memory. Only the bundle's file remains, with an empty outbox and the last seq.</summary>
    public void ReplaceGatewaySpool(VerifiedBundle b, string spoolPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(spoolPath))!);
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(spoolPath + suffix);
        File.Copy(b.Path(BundleFiles.Spool), spoolPath);
    }

    /// <summary>The ledger as of the checkpoint. What the factory did after that point did not happen in the restored world. Checked after it is written, too.</summary>
    public void ReplaceLedger(VerifiedBundle b, string ledgerPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(ledgerPath))!);
        File.WriteAllBytes(ledgerPath, StateSerializer.Gunzip(File.ReadAllBytes(b.Path(BundleFiles.Ledger))));
        if (LedgerCount.Mismatch(ledgerPath, b.State.Ledger.Lines) is { } wrong) throw new CheckpointRefusedException(wrong);
    }

    public FactoryState ReadState(VerifiedBundle b) => b.State;

    public IReadOnlyList<string> ReadLines(VerifiedBundle b) => b.Lines;

    /// <summary>
    /// Everything a live start needs from the bundle: the spool, the ledger, retained numbers, and the state FactorySim loads once. retained.bin goes with them because FactorySim reads it at start,
    /// and a stale one must not outlive the restore, whatever FactorySim does next.
    /// </summary>
    public void PlaceLiveFiles(VerifiedBundle b, string home)
    {
        RestoreDrop.ClearPass(home); // a pass from an earlier restore must not open this one
        ReplaceGatewaySpool(b, Path.Combine(home, "gateway", "spool.db"));
        ReplaceLedger(b, Path.Combine(home, "factorysim", "ledger.jsonl"));
        var state = b.State;
        var retained = Path.Combine(home, "factorysim", "retained.bin");
        File.Delete(retained);
        using (var fresh = new RetainedFile(retained))
        {
            fresh.KeepSeq(state.Equipment.Single().Machine.Seq);
            fresh.KeepFed(state.Ids.Tray);
        }
        RestoreDrop.Put(home, File.ReadAllBytes(b.Path(BundleFiles.State)));
    }
}
