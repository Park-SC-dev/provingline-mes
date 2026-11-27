using System.Text;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Eap.Gateway;
using FactorySim.Equipment;
using FactorySim.Kernel;
using Microsoft.Data.Sqlite;
using Plant.Checkpoint;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>checkpoint.md sections 2 to 5 and 7: what a bundle holds, when a save is refused, and everything a restore refuses before it touches anything.</summary>
public class CheckpointTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(LockstepRig Rig, SaveResult Saved)> SavedMidRunAsync()
    {
        var rig = await LockstepRig.StartAsync();
        await rig.RunUntilAsync(LockstepRig.MidRun);
        return (rig, await rig.SaveAsync());
    }

    [Fact]
    public async Task A_save_writes_the_bundle_of_the_spec_and_says_what_is_not_there()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        string In(string f) => Path.Combine(saved.Directory, f);

        foreach (var f in new[] { "manifest.json", "postgres.dump", "factorysim.state.json.gz", "ledger.jsonl.gz", "gateway.sqlite", "config.json", "events.lines.gz" })
            Assert.True(File.Exists(In(f)), f);
        Assert.False(File.Exists(In("truth.jsonl.gz"))); // no empty stand-in for something that does not exist

        var manifest = JsonDocument.Parse(File.ReadAllBytes(In("manifest.json"))).RootElement;
        Assert.Equal(1, manifest.GetProperty("format").GetInt32());
        Assert.Equal("mid", manifest.GetProperty("name").GetString());
        Assert.Equal("locked", manifest.GetProperty("created_in_mode").GetString());
        Assert.Equal(rig.Factory.Line.Scheduler.Tick, manifest.GetProperty("factory_ts").GetInt64());
        Assert.Equal(rig.Hash, manifest.GetProperty("event_hash").GetString());
        Assert.Equal(rig.Lines.Count, manifest.GetProperty("counts").GetProperty("events").GetInt64());
        Assert.True(manifest.GetProperty("counts").GetProperty("txn").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, manifest.GetProperty("counts").GetProperty("cells").ValueKind);
        Assert.Contains("M2", manifest.GetProperty("absent").GetProperty("truth.jsonl.gz").GetString());
        foreach (var file in manifest.GetProperty("files").EnumerateObject())
        {
            Assert.Equal(new FileInfo(In(file.Name)).Length, file.Value.GetProperty("bytes").GetInt64());
            Assert.Equal(BundleJson.Entry(In(file.Name)).Sha256, file.Value.GetProperty("sha256").GetString());
        }

        var config = JsonDocument.Parse(File.ReadAllBytes(In("config.json"))).RootElement;
        Assert.Equal("test-commit", config.GetProperty("git_commit").GetString());
        Assert.Equal(LockstepRig.Identity.SchemaVersion, config.GetProperty("schema_version").GetString());
        Assert.Equal(LockstepRig.Seed, config.GetProperty("seed").GetInt64());
        Assert.Equal(ScenarioConfig.CodePhysicsHashFor("stacker-only"), config.GetProperty("physics_hash").GetString());
        Assert.Equal(JsonValueKind.Null, config.GetProperty("master_data_version").ValueKind); // no version table yet, and no invented number
        Assert.Equal(JsonValueKind.Null, config.GetProperty("cost_profile_hash").ValueKind);

        var state = new CheckpointRestorer(LockstepRig.Pg).ReadState(CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));
        Assert.Equal(new[] { "customer_events", "hidden_state", "physics_state" }, state.Absent.Keys.Order(StringComparer.Ordinal));
        Assert.Null(state.Ids.Cell);
    }

    [Fact]
    public async Task The_state_on_disk_is_the_same_bytes_whichever_run_wrote_it()
    {
        var (one, a) = await SavedMidRunAsync();
        var (two, b) = await SavedMidRunAsync();
        await using var _ = one;
        await using var __ = two;
        Assert.Equal(File.ReadAllBytes(Path.Combine(a.Directory, BundleFiles.State)), File.ReadAllBytes(Path.Combine(b.Directory, BundleFiles.State)));
        Assert.Equal(File.ReadAllBytes(Path.Combine(a.Directory, BundleFiles.Lines)), File.ReadAllBytes(Path.Combine(b.Directory, BundleFiles.Lines)));
    }

    [Fact]
    public async Task A_save_while_a_request_is_in_flight_is_refused_and_the_request_is_not_lost()
    {
        var gate = new HeldMes();
        await using var rig = await LockstepRig.StartAsync(units: 2, wrap: gate.Around);
        var run = rig.RunToEndAsync();
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var e = await Assert.ThrowsAsync<CheckpointRefusedException>(() => rig.SaveAsync(quiet: TimeSpan.FromMilliseconds(100)));

        Assert.Contains("응답을 기다리는 MES 호출 1건", e.Message);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "mid")));
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "mid.partial")));
        Assert.Contains("MES 호출 1건", File.ReadAllText(Path.Combine(rig.Root, "save-aborted.log"))); // the reason is kept

        gate.Open();
        await run;
        Assert.Equal(2, rig.Lines.Count(l => l.Split('|')[3] == "eject")); // the held request went through, nothing dropped
        await using (var c = await rig.Db.OpenAsync())
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-01:000001'", cancellationToken: Ct)));
        Assert.True((await rig.SaveAsync()).Manifest.Counts.Txn > 0); // and the same save works once it is quiet
    }

    [Fact]
    public async Task A_save_that_fails_while_writing_leaves_nothing_that_looks_like_one()
    {
        await using var rig = await LockstepRig.StartAsync(units: 1);
        var request = new SaveRequest(rig.Root, "mid", "vgf_no_such_database", rig.LedgerPath, MakeTemplate: false);
        await File.WriteAllTextAsync(rig.LedgerPath, "", Ct);

        await Assert.ThrowsAsync<CheckpointRefusedException>(() => new CheckpointSaver(LockstepRig.Pg, LockstepRig.Identity).SaveAsync(rig.Factory, request, ct: Ct));

        Assert.Empty(Directory.GetDirectories(rig.Root));
        await rig.RunToEndAsync(); // the factory was let go again
        Assert.Contains(rig.Lines, l => l.Contains("|eject|"));
    }

    [Fact]
    public async Task A_save_with_a_handshake_open_is_refused()
    {
        await using var rig = await LockstepRig.StartAsync(units: 1);
        var line = rig.Factory.Line;
        line.Handle(line.Scheduler.Take()!); // the first tray arrives (M1: through the line, the machine pulls it)
        line.Poll();
        line.Machine.Step(TimeSpan.FromSeconds(line.Scheduler.Tick), TimeSpan.Zero); // the request bit goes up and nobody answers it

        var e = await Assert.ThrowsAsync<CheckpointRefusedException>(() => rig.SaveAsync());

        Assert.Contains("TrackInReq", e.Message);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "mid")));
    }

    [Fact]
    public async Task Live_mode_does_not_save()
    {
        await using var rig = await LockstepRig.StartAsync(units: 1, channel: _ => new LiveLikeChannel());
        var e = await Assert.ThrowsAsync<CheckpointRefusedException>(() => rig.SaveAsync());
        Assert.Contains("라이브 모드", e.Message);
    }

    [Fact]
    public async Task A_save_without_a_known_commit_is_refused()
    {
        await using var rig = await LockstepRig.StartAsync(units: 1);
        var saver = new CheckpointSaver(LockstepRig.Pg, LockstepRig.Identity with { GitCommit = "unknown" });
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => saver.SaveAsync(rig.Factory, new SaveRequest(rig.Root, "mid", rig.Db.Name, rig.LedgerPath), ct: Ct));
    }

    [Fact]
    public async Task A_name_that_exists_is_not_overwritten()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var before = File.ReadAllBytes(Path.Combine(saved.Directory, BundleFiles.Manifest));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => rig.SaveAsync());
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(saved.Directory, BundleFiles.Manifest)));
    }

    [Theory]
    [InlineData("../up")]
    [InlineData("With Space")]
    [InlineData("")]
    public void A_name_that_could_leave_the_folder_is_refused(string name) =>
        Assert.Throws<CheckpointRefusedException>(() => CheckpointName.Check(name));

    [Theory]
    [InlineData("x\";DROP DATABASE y;--")]
    [InlineData("a b")]
    [InlineData("Upper")]
    [InlineData("1starts_with_digit")]
    [InlineData("has-dash")]
    [InlineData("")]
    [InlineData("a;Host=evil")]
    public async Task A_database_name_that_is_not_an_identifier_is_refused_before_any_SQL_or_connection_text_is_built(string name)
    {
        var pg = LockstepRig.Pg;
        var scratch = Path.Combine(Path.GetTempPath(), "vgf-name-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<CheckpointRefusedException>(() => PgServer.CheckName(name));
        Assert.Throws<CheckpointRefusedException>(() => pg.Connection(name));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.DropAsync(name, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.CreateEmptyAsync(name, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.RenameAsync("vgf_never_exists", name, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.CloneAsync("vgf_never_exists", name, ct: Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.SealTemplateAsync(name, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.DropTemplateAsync(name, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.DumpAsync(name, scratch, Ct));
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => pg.RestoreAsync(scratch, name, Ct));
        Assert.False(File.Exists(scratch));
    }

    [Theory]
    [InlineData("provingline")]
    [InlineData("postgres")]
    [InlineData("vgf_ckpt_work")]
    [InlineData("_x")]
    public void The_names_the_project_uses_pass(string name) => Assert.Equal(name, PgServer.CheckName(name));

    [Theory]
    [InlineData("postgres.dump")]
    [InlineData("factorysim.state.json.gz")]
    [InlineData("ledger.jsonl.gz")]
    [InlineData("gateway.sqlite")]
    [InlineData("config.json")]
    [InlineData("events.lines.gz")]
    public async Task Ckpt_Bundle_Missing_refuses_the_restore(string file)
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        File.Delete(Path.Combine(saved.Directory, file));
        var e = Assert.Throws<CheckpointRefusedException>(() => CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));
        Assert.Contains(file, e.Message);
    }

    [Theory]
    [InlineData("postgres.dump")]
    [InlineData("factorysim.state.json.gz")]
    [InlineData("ledger.jsonl.gz")]
    [InlineData("gateway.sqlite")]
    [InlineData("config.json")]
    [InlineData("events.lines.gz")]
    public async Task One_changed_byte_refuses_the_restore(string file)
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var path = Path.Combine(saved.Directory, file);
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        var e = Assert.Throws<CheckpointRefusedException>(() => CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));
        Assert.Contains(file, e.Message);
    }

    [Fact]
    public async Task A_folder_with_no_manifest_is_not_a_checkpoint()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        File.Delete(Path.Combine(saved.Directory, BundleFiles.Manifest));
        var e = Assert.Throws<CheckpointRefusedException>(() => CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));
        Assert.Contains("manifest.json", e.Message);
    }

    public static TheoryData<string, Func<CheckpointIdentity, CheckpointIdentity>> OtherCode => new()
    {
        { "코드 커밋", i => i with { GitCommit = "other" } },
        { "스키마 버전", i => i with { SchemaVersion = "other" } },
        { "물리 계수", i => i with { PhysicsHash = "other" } },
        { "설비 구성", i => i with { EquipmentConfigHash = "other" } },
    };

    [Theory]
    [MemberData(nameof(OtherCode))]
    public async Task Other_code_refuses_the_restore(string what, Func<CheckpointIdentity, CheckpointIdentity> change)
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var e = Assert.Throws<CheckpointRefusedException>(() => CheckpointVerifier.Verify(saved.Directory, change(LockstepRig.Identity)));
        Assert.Contains(what, e.Message);
        Assert.Contains("다시 만드세요", e.Message);
    }

    [Theory]
    [InlineData("format", "2")]
    [InlineData("created_in_mode", "\"live\"")]
    public async Task A_manifest_of_another_kind_refuses_the_restore(string field, string value)
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var path = Path.Combine(saved.Directory, BundleFiles.Manifest);
        var text = File.ReadAllText(path);
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        node[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        File.WriteAllText(path, node.ToJsonString());
        Assert.Throws<CheckpointRefusedException>(() => CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));
    }

    /// <summary>Replaces one bundle file and fixes its manifest entry, so the size and hash checks pass and only the check under test can refuse.</summary>
    static void Rewrite(string dir, string file, byte[] bytes)
    {
        File.WriteAllBytes(Path.Combine(dir, file), bytes);
        var path = Path.Combine(dir, BundleFiles.Manifest);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        var entry = BundleJson.Entry(Path.Combine(dir, file));
        node["files"]![file]!["sha256"] = entry.Sha256;
        node["files"]![file]!["bytes"] = entry.Bytes;
        File.WriteAllText(path, node.ToJsonString());
    }

    /// <summary>Format, lines and ledger are refused by Verify, before the database, the spool or the ledger is replaced (review Minor 2 and 3).</summary>
    [Theory]
    [InlineData("format")]
    [InlineData("lines")]
    [InlineData("ledger")]
    public async Task A_bundle_whose_parts_disagree_is_refused_before_anything_is_replaced(string part)
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var state = BundleJson.ReadState(saved.Directory);
        string Text(string file) => System.Text.Encoding.UTF8.GetString(StateSerializer.Gunzip(File.ReadAllBytes(Path.Combine(saved.Directory, file))));
        switch (part)
        {
            case "format": Rewrite(saved.Directory, BundleFiles.State, StateSerializer.Pack(state with { Format = StateSerializer.Format + 1 })); break;
            case "lines": Rewrite(saved.Directory, BundleFiles.Lines, StateSerializer.Gzip(System.Text.Encoding.UTF8.GetBytes(string.Join("", Text(BundleFiles.Lines).Split('\n').Skip(1).Select(l => l.Length > 0 ? l + "\n" : ""))))); break;
            case "ledger": Rewrite(saved.Directory, BundleFiles.Ledger, StateSerializer.Gzip(System.Text.Encoding.UTF8.GetBytes(Text(BundleFiles.Ledger) + Text(BundleFiles.Ledger).Split('\n')[0] + "\n"))); break;
        }
        await using var target = await TestDb.CreateAsync();
        var home = Path.Combine(rig.Dir, "home");

        var refused = Record.Exception(() => CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity));

        Assert.True(refused is CheckpointRefusedException or StateFormatException, refused?.ToString());
        Assert.False(Directory.Exists(home)); // the verifier is the only way to a VerifiedBundle, so nothing was replaced
    }

    /// <summary>The ledger file at a restore has to be the state's: one line more, from a run after the checkpoint, stops the resume.</summary>
    [Fact]
    public async Task A_ledger_with_lines_the_state_did_not_count_stops_the_resume()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var bundle = CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity);
        var ledger = Path.Combine(rig.Dir, "later.jsonl");
        new CheckpointRestorer(LockstepRig.Pg).ReplaceLedger(bundle, ledger);
        File.AppendAllText(ledger, File.ReadLines(ledger).First() + "\n");
        await using var db = await TestDb.CreateAsync();
        var e = Assert.Throws<CheckpointRefusedException>(() => LockstepHost.Resume(bundle.State, bundle.Lines, LockstepRig.App(db), ledger));
        Assert.Contains("독립 원장", e.Message);
    }

    /// <summary>A restored run saved again must count its ledger right, or its own bundle is refused. This is what catches a resume that forgot the count.</summary>
    [Fact]
    public async Task A_restored_run_saved_again_gives_a_bundle_that_verifies()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        await using var restored = await LockstepRig.ResumeAsync(saved.Directory);
        await restored.RunUntilAsync(f => f.Line.Trays >= 16);
        var again = await restored.SaveAsync("again");
        var bundle = CheckpointVerifier.Verify(again.Directory, LockstepRig.Identity);
        Assert.Equal(LedgerCount.Of(restored.LedgerPath), bundle.State.Ledger.Lines);
    }

    [Fact]
    public async Task Lines_that_do_not_belong_to_the_state_stop_the_load()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var bundle = CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity);
        var restorer = new CheckpointRestorer(LockstepRig.Pg);
        var ledger = rig.LedgerPath + ".2";
        restorer.ReplaceLedger(bundle, ledger);
        await using var db = await TestDb.CreateAsync();
        var e = Assert.Throws<StateFormatException>(() => LockstepHost.Resume(bundle.State, bundle.Lines.Skip(1).ToList(), LockstepRig.App(db), ledger));
        Assert.Contains("줄 파일", e.Message);
    }

    /// <summary>Minor 7: the template comes after the bundle is complete, so a save that fails cannot leave one, and a template that cannot be made leaves a good bundle.</summary>
    [Fact]
    public async Task A_failed_save_leaves_no_template_and_a_failed_template_leaves_a_good_bundle()
    {
        await using var rig = await LockstepRig.StartAsync();
        await rig.RunUntilAsync(LockstepRig.MidRun);
        await using (var c = await rig.Db.OpenAsync())
        {
            // A connection that stays open makes the clone fail: the source of a clone may have none.
            var saved = await new CheckpointSaver(LockstepRig.Pg, LockstepRig.Identity).SaveAsync(rig.Factory, new SaveRequest(rig.Root, "held", rig.Db.Name, rig.LedgerPath, MakeTemplate: true), () => rig.Host.CloseConnectionsAsync(), Ct);
            Assert.Null(saved.TemplateCopy);
            Assert.False(await LockstepRig.Pg.ExistsAsync(CheckpointName.Template("held", saved.Manifest.Files[BundleFiles.Dump].Sha256), Ct));
            CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity);
        }

        var request = new SaveRequest(rig.Root, "broken", "vgf_no_such_database", rig.LedgerPath, MakeTemplate: true);
        await Assert.ThrowsAsync<CheckpointRefusedException>(() => new CheckpointSaver(LockstepRig.Pg, LockstepRig.Identity).SaveAsync(rig.Factory, request, ct: Ct));
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "broken")));
        await using var admin = new Npgsql.NpgsqlConnection(LockstepRig.Pg.Connection("postgres"));
        Assert.Equal(0, await admin.ExecuteScalarAsync<int>(new CommandDefinition("SELECT count(*) FROM pg_database WHERE datname LIKE 'vgf\\_ckpt\\_broken\\_%'", cancellationToken: Ct)));
    }

    /// <summary>checkpoint.md section 4, T34: the fast path and the stored path must give the same database, wall-clock columns included.</summary>
    [Fact]
    public async Task Template_and_dump_restore_the_same_database()
    {
        await using var rig = await LockstepRig.StartAsync();
        await rig.RunUntilAsync(LockstepRig.MidRun);
        var saved = await rig.SaveAsync(template: true);
        Assert.NotNull(saved.TemplateCopy);
        var bundle = CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity);
        var template = CheckpointName.Template("mid", bundle.Manifest.Files[BundleFiles.Dump].Sha256);
        var restorer = new CheckpointRestorer(LockstepRig.Pg);
        await using var byClone = await TestDb.CreateAsync();
        await using var byDump = await TestDb.CreateAsync();
        try
        {
            var clone = await restorer.ReplaceDatabaseAsync(bundle, byClone.Name, Ct);
            Assert.Equal("clone", clone.Method);
            Assert.NotNull(clone.Copy);
            await LockstepRig.Pg.DropTemplateAsync(template, Ct);
            var dump = await restorer.ReplaceDatabaseAsync(bundle, byDump.Name, Ct);
            Assert.Equal("pg_restore", dump.Method);

            Assert.Equal(await EverythingAsync(byClone), await EverythingAsync(byDump));
            Assert.Equal(await EverythingAsync(rig.Db), await EverythingAsync(byDump)); // and the saved database itself
        }
        finally { await LockstepRig.Pg.DropTemplateAsync(template, Ct); }
    }

    static async Task<string> EverythingAsync(TestDb db)
    {
        await using var c = await db.OpenAsync();
        var parts = new List<string>();
        foreach (var table in new[] { "audit.txn_log", "wip.step_results", "wip.lots", "eqp.equipment_states", "mdm.equipment", "mdm.route_steps", "ops.schema_migrations" })
            parts.Add(await c.ExecuteScalarAsync<string>($"SELECT '{table} ' || count(*) || ' ' || coalesce(md5(string_agg(t::text, E'\\n' ORDER BY t::text)), '') FROM {table} t") ?? "");
        return string.Join("\n", parts);
    }

    [Fact]
    public async Task A_restore_stops_while_anything_is_connected_to_the_database()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var bundle = CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity);
        await using var db = await TestDb.CreateAsync();
        await using var stillThere = await db.OpenAsync();
        await stillThere.ExecuteAsync(new CommandDefinition("CREATE TABLE ops.marker (a int)", cancellationToken: Ct));

        await Assert.ThrowsAsync<CheckpointRefusedException>(() => new CheckpointRestorer(LockstepRig.Pg).ReplaceDatabaseAsync(bundle, db.Name, Ct));

        Assert.Equal(0, await stillThere.ExecuteScalarAsync<int>("SELECT count(*) FROM ops.marker")); // nothing was replaced
    }

    [Fact]
    public async Task A_checkpoint_spool_opens_in_the_gateway_with_an_empty_outbox_and_the_last_seq()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        Assert.False(File.Exists(Path.Combine(saved.Directory, BundleFiles.Spool + "-wal"))); // one file holds all of it
        var copy = Path.Combine(rig.Dir, "spool.db");
        File.Copy(Path.Combine(saved.Directory, BundleFiles.Spool), copy);

        await using var spool = Spool.Open(copy);
        var s = await spool.SnapshotAsync(Ct);
        Assert.Equal(0, s.SpoolDepth);
        var progress = Assert.Single(s.Progress);
        Assert.Equal(("STK-01", rig.Factory.Line.Machine.Seq, 0L, 0L), (progress.Equipment, progress.LastSeq, progress.Gaps, progress.SeqResets));
    }

    /// <summary>A killed Gateway leaves its last rows in the -wal file. Copying only the main file over it would bring an old answer back to life.</summary>
    [Fact]
    public async Task A_restore_leaves_no_answer_from_before_the_restore_in_the_gateway()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var path = Path.Combine(rig.Dir, "gateway", "spool.db");
        var old = Spool.Open(path);
        var row = await old.AppendAsync(new NewEntry("STK-01", 999, SpoolKind.TrackIn, [1], "{}"u8.ToArray(), SpoolStatus.Pending));
        await old.ResolveAsync(row.Id, SpoolStatus.Answered, 200, """{"decision":"ALLOW"}""");
        foreach (var suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Copy(path + suffix, path + suffix + ".kept");
        await old.DisposeAsync();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix + ".kept")) File.Move(path + suffix + ".kept", path + suffix, true); // as a kill leaves them
        Assert.True(File.Exists(path + "-wal"));

        new CheckpointRestorer(LockstepRig.Pg).ReplaceGatewaySpool(CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity), path);

        Assert.False(File.Exists(path + "-wal"));
        await using var spool = Spool.Open(path);
        Assert.Null(await spool.FindAnsweredAsync("STK-01", 999, Ct));
        Assert.Equal(0, (await spool.SnapshotAsync(Ct)).SpoolDepth);
        await using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync(Ct);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM spool"));
    }

    [Fact]
    public async Task Live_files_replace_what_was_there_and_the_state_is_loaded_once()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        var home = Path.Combine(rig.Dir, "home");
        var sim = Path.Combine(home, "factorysim");
        Directory.CreateDirectory(sim);
        File.WriteAllText(Path.Combine(sim, "ledger.jsonl"), """{"from":"after the checkpoint"}""" + "\n");
        using (var stale = new RetainedFile(Path.Combine(sim, "retained.bin"))) stale.KeepSeq(5000);

        new CheckpointRestorer(LockstepRig.Pg).PlaceLiveFiles(CheckpointVerifier.Verify(saved.Directory, LockstepRig.Identity), home);

        Assert.Equal(await File.ReadAllLinesAsync(rig.LedgerPath, Ct), await File.ReadAllLinesAsync(Path.Combine(sim, "ledger.jsonl"), Ct));
        using (var retained = new RetainedFile(Path.Combine(sim, "retained.bin")))
        {
            Assert.Equal(rig.Factory.Line.Machine.Seq, retained.Seq);
            Assert.Equal(rig.Factory.Line.Trays, retained.Fed);
        }
        Assert.True(File.Exists(RestoreDrop.ActivePath(home))); // the restored line has work until it says it is done
        Assert.False(File.Exists(RestoreDrop.PassPath(home)));  // and it cannot start before a cross-check passes
        var dropped = RestoreDrop.Take(home);
        Assert.NotNull(dropped);
        Assert.Equal(rig.Factory.Line.Machine.Seq, dropped.State.Equipment[0].Machine.Seq);
        Assert.Equal(BundleJson.Entry(Path.Combine(saved.Directory, BundleFiles.State)).Sha256, dropped.Sha256); // the same name the cross-check passes
        Assert.Null(RestoreDrop.Take(home));
    }

    /// <summary>Important 2: only a passed cross-check of exactly the loaded state lets the line start.</summary>
    [Fact]
    public void The_start_needs_a_pass_for_the_state_that_was_loaded()
    {
        var home = Path.Combine(Path.GetTempPath(), "vgf-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "factorysim"));
        try
        {
            Assert.Contains("교차 검사", RestoreDrop.WhyNotStart(home, "abc"));
            RestoreDrop.Pass(home, "other");
            Assert.Contains("교차 검사", RestoreDrop.WhyNotStart(home, "abc"));
            RestoreDrop.Pass(home, "abc");
            Assert.Null(RestoreDrop.WhyNotStart(home, "abc"));
            RestoreDrop.Put(home, [1, 2, 3]); // a new restore
            Assert.NotNull(RestoreDrop.WhyNotStart(home, "abc")); // a pass from before never opens it
        }
        finally { Directory.Delete(home, true); }
    }

    /// <summary>
    /// A database filled by lockstep (scripts/demo-busy.sh) refuses a fresh live line: it would start at factory second 0 and reuse every transaction
    /// number and lot code of the history. Found 2026-11-18: such a line ran two days on the demo data and left COAT-A1 "down for 106 days".
    /// A restore replaces the history, so it clears the mark.
    /// </summary>
    [Fact]
    public void A_fresh_line_on_a_lockstep_history_refuses_until_reset_or_restore()
    {
        var home = Path.Combine(Path.GetTempPath(), "vgf-gate-" + Guid.NewGuid().ToString("N"));
        try
        {
            RestoreDrop.MarkLockstepHistory(home);
            Assert.Contains("--no-line", RestoreDrop.WhyNotFreshStart(home));
            RestoreDrop.Put(home, [1, 2, 3]);   // a restore brings its own consistent history
            Assert.False(File.Exists(RestoreDrop.LockstepPath(home)));
            RestoreDrop.Done(home);
            Assert.Null(RestoreDrop.WhyNotFreshStart(home));
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    /// <summary>Minor 4: a restored line that restarts before it is done refuses; one that finished goes on as a fresh line.</summary>
    [Fact]
    public void A_restart_before_the_restored_line_is_done_refuses_and_after_it_does_not()
    {
        var home = Path.Combine(Path.GetTempPath(), "vgf-gate-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(RestoreDrop.WhyNotFreshStart(home)); // a home that never restored anything starts fresh, as before
            RestoreDrop.Put(home, [1, 2, 3]);                // the restore marks the line as having work
            File.Delete(RestoreDrop.PathIn(home));            // as after FactorySim took the drop and then died
            Assert.Contains("시작하지 않습니다", RestoreDrop.WhyNotFreshStart(home));
            RestoreDrop.Done(home);                           // the line finished what it brought
            Assert.Null(RestoreDrop.WhyNotFreshStart(home));
        }
        finally { if (Directory.Exists(home)) Directory.Delete(home, true); }
    }

    [Fact]
    public void A_restored_line_is_finished_only_when_nothing_is_planned_running_or_waiting()
    {
        var line = FactorySim.Line.FactoryLine.Create(LockstepRig.Scenario(units: 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        Assert.False(line.Finished); // the first arrival is planned
        line.Advance(TimeSpan.FromSeconds(LockstepRig.StackerConfig.Release.TrayGapMaxS!.Value), TimeSpan.Zero);
        Assert.False(line.Finished); // the unit is on the machine
    }

    [Fact]
    public async Task Ckpt_Restore_CrossCheck_passes_after_a_good_restore()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        await using var restored = await LockstepRig.ResumeAsync(saved.Directory);
        var bad = CrossCheck.Compare(CrossCheck.OfMachine(restored.Factory.Line.Only),
            await CrossCheck.ReadGatewayAsync(Path.Combine(saved.Directory, BundleFiles.Spool), "STK-01", Ct),
            await CrossCheck.ReadMesAsync(restored.Db.ConnectionString, "STK-01", Ct));
        Assert.Empty(bad);
    }

    [Fact]
    public async Task Cross_check_sees_a_database_from_another_moment()
    {
        var (rig, saved) = await SavedMidRunAsync();
        await using var _ = rig;
        await using var empty = await LockstepRig.SeededDbAsync();
        var bad = CrossCheck.Compare(CrossCheck.OfMachine(rig.Factory.Line.Only),
            await CrossCheck.ReadGatewayAsync(Path.Combine(saved.Directory, BundleFiles.Spool), "STK-01", Ct),
            await CrossCheck.ReadMesAsync(empty.ConnectionString, "STK-01", Ct));
        Assert.Contains(bad, b => b.Contains("MES"));
        Assert.Contains(bad, b => b.Contains("재공 수"));
    }

    public static TheoryData<SimView, long, MesView, string> Disagreements => new()
    {
        { new SimView(9, 8, "Running", "L"), 9, Mes(9, ("L", "R")), "PLC 메모리" },
        { new SimView(9, 9, "Running", "L"), 7, Mes(9, ("L", "R")), "Gateway" },
        { new SimView(9, 9, "Running", "L"), 9, Mes(8, ("L", "R")), "MES 8" },
        { new SimView(9, 9, "Idle", null), 9, Mes(9, ("L", "R")), "재공 수" },
        { new SimView(9, 9, "Running", "L"), 9, Mes(9), "재공 수" },
        { new SimView(9, 9, "Running", "L"), 9, Mes(9, ("M", "R")), "진행 작업" },
        { new SimView(9, 9, "Running", "L"), 9, Mes(9, ("L", "A")), "진행 작업" },
        { new SimView(9, 9, "TrackOutRequested", "L"), 9, Mes(9, ("L", "R")), "조용한 지점" },
        { new SimView(9, 9, "Running", "L"), 9, new MesView(9, [new MesRun("L", "R")], 2), "running lot" },
    };

    static MesView Mes(long seq, params (string Lot, string State)[] runs) => new(seq, runs.Select(r => new MesRun(r.Lot, r.State)).ToList(), runs.Length);

    [Theory]
    [MemberData(nameof(Disagreements))]
    public void Cross_check_names_each_disagreement(SimView sim, long gateway, MesView mes, string expected) =>
        Assert.Contains(CrossCheck.Compare(sim, gateway, mes), line => line.Contains(expected));

    [Fact]
    public void Cross_check_is_silent_when_all_agree()
    {
        Assert.Empty(CrossCheck.Compare(new SimView(9, 9, "Running", "L"), 9, Mes(9, ("L", "R"))));
        Assert.Empty(CrossCheck.Compare(new SimView(9, 9, "Idle", null), 9, Mes(9)));
    }

    /// <summary>Stands between the factory and the rules, holding the first Track-in until the test lets go.</summary>
    sealed class HeldMes
    {
        readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() => _open.TrySetResult();
        public IEquipmentMes Around(IEquipmentMes mes) => new Wrapper(this, mes);

        sealed class Wrapper(HeldMes held, IEquipmentMes mes) : IEquipmentMes
        {
            public async Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct)
            {
                held.Reached.TrySetResult();
                await held._open.Task.WaitAsync(ct);
                return await mes.TrackInAsync(r, ct);
            }
            public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) => mes.StartAsync(r, ct);
            public Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct) => mes.TrackOutAsync(r, ct);
            public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) => mes.MoveRequestAsync(r, ct);
            public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) => mes.MoveStartAsync(r, ct);
            public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) => mes.MoveDoneAsync(r, ct);
            public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) => mes.ReportAsync(r, ct);
        }
    }

    /// <summary>
    /// a machine's uses since its last PM (MachineModel.Uses, the horn wear of P10's weld time) are part of the state: packed, unpacked and restored, the
    /// welder has the same count, and the same next weld time from the same streams.
    /// </summary>
    [Fact]
    public void Machine_uses_survive_a_checkpoint()
    {
        var line = FactorySim.Line.FactoryLine.Create(ScenarioConfig.Named("line1", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        line.MachineOf("TAB-1").Model.Uses = 12_345;
        var packed = StateSerializer.Pack(line.Capture(new LedgerPosition(0), new EventPosition(0, "")));
        Assert.Contains("\"uses\":12345", Encoding.UTF8.GetString(StateSerializer.Gunzip(packed)));
        var restored = FactorySim.Line.FactoryLine.FromState(StateSerializer.Unpack(packed), Scheduler.Restore(line.Scheduler.Capture()), NoLedger.Instance, NoEvents.Instance);
        Assert.Equal(12_345, restored.MachineOf("TAB-1").Model.Uses);
        double Next(FactorySim.Line.FactoryLine l) => FactorySim.Line.Machines.LineMachine.DrawSlots(l.Model, 10, ProvingLine.Contracts.Plc.PlcUnits.CellSlots[10],
            l.Rng.Equipment("TAB-1"), l.Rng.EquipmentAux("TAB-1"), null, l.MachineOf("TAB-1").Model.Uses)[0];
        Assert.Equal(Next(line), Next(restored));
        Assert.Equal(6, StateSerializer.Format);
    }

    /// <summary>
    /// a long machine's slot keeps the second its Track-in was allowed (SlotModel.StartedAt), so an aging Track-out after a restore reports the same
    /// stay as the run that never stopped. Packed, unpacked and restored, the slot has it.
    /// </summary>
    [Fact]
    public void Slot_start_survives_a_checkpoint()
    {
        var line = FactorySim.Line.FactoryLine.Create(ScenarioConfig.Named("line1", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        line.MachineOf("AGE-PRE").Model.Slots[7] = new FactorySim.Line.SlotModel { Item = "T-00001", Op = 13, State = "run", StartedAt = 123_456 };
        var packed = StateSerializer.Pack(line.Capture(new LedgerPosition(0), new EventPosition(0, "")));
        Assert.Contains("\"started_at\":123456", Encoding.UTF8.GetString(StateSerializer.Gunzip(packed)));
        var restored = FactorySim.Line.FactoryLine.FromState(StateSerializer.Unpack(packed), Scheduler.Restore(line.Scheduler.Capture()), NoLedger.Instance, NoEvents.Instance);
        Assert.Equal(123_456, restored.MachineOf("AGE-PRE").Model.Slots[7].StartedAt);
    }

    sealed class LiveLikeChannel : IEquipmentChannel
    {
        public string Mode => ChannelModes.Live;
        public int InFlight => 0;
        public Task OpenAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask ExchangeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
