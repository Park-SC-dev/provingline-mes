using FactorySim.Kernel;
using Plant.Checkpoint;
using ProvingLine.Contracts;

// The data half of ./demo checkpoint. ops/checkpoint.sh stops and starts processes; this checks, writes and replaces bundles, with the same classes the tests run.
// Usage: Plant.Checkpoint <save|verify|restore|crosscheck|replay> --name N --root DIR --migrations DIR [options]
try
{
    return await Cli.RunAsync(args);
}
catch (Exception e) when (e is CheckpointRefusedException or StateFormatException or FactorySim.Lockstep.LockstepHaltedException or Npgsql.NpgsqlException or HttpRequestException
    or IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine($"[오류] {e.Message}");
    return 1;
}

static class Cli
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0) return Usage();
        var o = CliOptions.Parse(args[1..]);
        string Need(string name) => o.TryGetValue(name, out var v) ? v : throw new CheckpointRefusedException($"--{name} 값이 없습니다.");
        long Number(string name, long fallback) => o.TryGetValue(name, out var v) ? (long.TryParse(v, out var n) ? n : throw new CheckpointRefusedException($"--{name} 값 '{v}' 은 숫자가 아닙니다.")) : fallback;

        var pg = PgServer.Default;
        if (args[0] == "busy") return await BusyAsync(pg, Need("db"), o.TryGetValue("scenario", out var sc) ? sc : "line1", Number("seed", 20261107), Number("days", 5));
        var name = Need("name");
        CheckpointName.Check(name);
        var dir = CheckpointName.Directory(Need("root"), name);
        CheckpointIdentity Identity(string scenarioName) => CheckpointIdentity.Current(Need("migrations"), HealthEndpoint.EntryBuildHash(), scenarioName);
        // verify and restore compare against the physics file the bundle's own scenario selects
        CheckpointIdentity BundleIdentity() => Identity(File.Exists(Path.Combine(dir, BundleFiles.Config))
            ? BundleJson.Read<ConfigFile>(Path.Combine(dir, BundleFiles.Config)).Scenario : "stacker-only"); // a bundle without config.json is refused by Verify before the hash matters

        switch (args[0])
        {
            case "save":
            {
                var work = Need("db");
                var ledger = Path.Combine(Path.GetTempPath(), $"vgf-ckpt-{Guid.NewGuid():N}.jsonl");
                try
                {
                    var scenarioName = o.TryGetValue("scenario", out var named) ? named : "stacker-only";
                    var scenario = ScenarioConfig.Named(scenarioName, Number("seed", 20261107), trays: Number("units", 200));
                    await using var host = LockstepHost.Start(pg.Connection(work, "vgf_app"), scenario, ledger);
                    var until = Number("until", 3600);
                    await host.Factory.RunAsync(f => f.Line.Scheduler.Peek() is not { } next || next.Tick > until);
                    var saved = await new CheckpointSaver(pg, Identity(scenarioName)).SaveAsync(host.Factory, new SaveRequest(Need("root"), name, work, ledger), host.CloseConnectionsAsync);
                    Console.WriteLine($"저장: {saved.Directory}, 공장 시각 {saved.Manifest.FactoryTs}초, 거래 {saved.Manifest.Counts.Txn}건, 사건 {saved.Manifest.Counts.Events}줄");
                    Console.WriteLine($"event_hash {saved.Manifest.EventHash}");
                    Console.WriteLine(saved.TemplateCopy is { } t ? $"템플릿 복제 {t.TotalSeconds:F3}초 (file_copy_method=clone)" : "템플릿 복제 없음. 복원은 pg_restore 입니다");
                }
                finally { File.Delete(ledger); }
                return 0;
            }
            case "verify":
                CheckpointVerifier.Verify(dir, BundleIdentity());
                Console.WriteLine($"검증 통과: {dir}");
                return 0;
            case "restore":
            {
                var bundle = CheckpointVerifier.Verify(dir, BundleIdentity());
                var restorer = new CheckpointRestorer(pg);
                var db = await restorer.ReplaceDatabaseAsync(bundle, Need("db"));
                restorer.PlaceLiveFiles(bundle, Need("home"));
                Console.WriteLine(db.Copy is { } t ? $"DB 교체: 템플릿 복제 {t.TotalSeconds:F3}초" : "DB 교체: pg_restore");
                return 0;
            }
            case "crosscheck":
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var c = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(Need("sim-url") + "/counters")).RootElement;
                var sim = new SimView(c.GetProperty("seq").GetInt64(), c.GetProperty("plcSeq").GetInt64(), c.GetProperty("state").GetString()!, c.GetProperty("unit").GetString());
                var gateway = await CrossCheck.ReadGatewayAsync(Path.Combine(Need("home"), "gateway", "spool.db"), o.TryGetValue("equipment", out var eq) ? eq : FactorySim.Lockstep.EventLedger.DefaultEquipment);
                var mes = await CrossCheck.ReadMesAsync(pg.Connection(Need("db")), o.TryGetValue("equipment", out var eq2) ? eq2 : FactorySim.Lockstep.EventLedger.DefaultEquipment);
                var home = Need("home");
                RestoreDrop.ClearPass(home); // whatever passed before, this check decides now
                var stateSha = BundleJson.Read<Manifest>(Path.Combine(dir, BundleFiles.Manifest)).Files[BundleFiles.State].Sha256;
                var bad = CrossCheck.Compare(sim, gateway, mes).ToList();
                if (!c.GetProperty("paused").GetBoolean()) bad.Add("시뮬레이터가 이미 돌고 있습니다. 교차 검사는 시작 전, 저장된 시각에서만 합니다");
                if (LedgerCount.Mismatch(Path.Combine(home, "factorysim", "ledger.jsonl"), BundleJson.ReadState(dir).Ledger.Lines) is { } ledgerWrong) bad.Add(ledgerWrong);
                foreach (var line in bad) Console.Error.WriteLine($"[오류] 교차 검사: {line}");
                if (bad.Count > 0)
                {
                    Console.Error.WriteLine("[오류] 복원 실패로 처리합니다. 시뮬레이터는 멈춘 채로 두고 시작을 막습니다. 손으로 고치지 말고 체크포인트를 다시 만드세요. 끄려면 './demo stop'.");
                    return 1;
                }
                RestoreDrop.Pass(home, stateSha); // only here: the start button opens for exactly this state
                Console.WriteLine($"교차 검사 통과: 설비 번호 {sim.Seq} 세 곳 일치, 재공 {mes.ActiveRuns.Count}");
                return 0;
            }
            case "replay":
            {
                var bundle = CheckpointVerifier.Verify(dir, BundleIdentity());
                var restorer = new CheckpointRestorer(pg);
                var work = Need("db");
                var ledger = Path.Combine(Path.GetTempPath(), $"vgf-ckpt-{Guid.NewGuid():N}.jsonl");
                try
                {
                    await restorer.ReplaceDatabaseAsync(bundle, work);
                    restorer.ReplaceLedger(bundle, ledger);
                    await using var host = LockstepHost.Resume(restorer.ReadState(bundle), restorer.ReadLines(bundle), pg.Connection(work, "vgf_app"), ledger);
                    var from = host.Factory.Events.Lines.Count;
                    var until = Number("until", long.MaxValue);
                    await host.Factory.RunAsync(f => f.Line.Scheduler.Peek() is not { } next || next.Tick > until);
                    var tail = host.Factory.Events.Lines.Skip(from).ToList();
                    Console.WriteLine($"재실행: {from}줄 뒤로 {tail.Count}줄");
                    if (o.TryGetValue("lines", out var linesFile)) await File.WriteAllLinesAsync(linesFile, host.Factory.Events.Lines); // to find the first line that differs (checkpoint.md section 6)
                    Console.WriteLine($"tail_hash {EventHash.Of(tail)}");
                    Console.WriteLine($"event_hash {host.Factory.Events.Hash}");
                }
                finally
                {
                    await pg.DropAsync(work);
                    File.Delete(ledger);
                }
                return 0;
            }
            default:
                return Usage();
        }
    }

    /// <summary>
    /// scripts/demo-busy.sh: the same lockstep host as save and replay, on the database the demo uses (the line1 seed already in it), for N factory days. Nothing else writes to it meanwhile.
    /// The ledger is a throw-away file: no simulator or Gateway is started afterwards, so nothing needs it.
    /// </summary>
    static async Task<int> BusyAsync(PgServer pg, string db, string scenario, long seed, long days)
    {
        var ledger = Path.Combine(Path.GetTempPath(), $"vgf-busy-{Guid.NewGuid():N}.jsonl");
        try
        {
            var until = days * 86400;
            await using var host = LockstepHost.Start(pg.Connection(db, "vgf_app"), ScenarioConfig.Named(scenario, seed), ledger);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            await host.Factory.RunAsync(f => f.Line.Scheduler.Peek() is not { } next || next.Tick > until);
            Console.WriteLine($"lockstep: {scenario} 공장 {days}일({until}초), 사건 {host.Factory.Events.Lines.Count}줄, 실제 {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F0}초");
        }
        finally { File.Delete(ledger); }
        return 0;
    }

    static int Usage()
    {
        Console.Error.WriteLine("사용법: Plant.Checkpoint save|verify|restore|crosscheck|replay --name <이름> --root <폴더> --migrations <폴더> 형태로 실행하세요. 평소에는 './demo checkpoint' 를 쓰세요.");
        return 2;
    }
}
