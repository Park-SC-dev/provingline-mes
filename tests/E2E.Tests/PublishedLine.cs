using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace E2E.Tests;

public sealed record SpoolView(string Kind, string Status, long Attempts, string? ResponseJson);
/// <param name="Bits">TrackInReq, TrackInAck, TrackOutReq, TrackOutAck as 0 or 1, in that order.</param>
public sealed record SimCounters(string State, long Seq, string? Alarm, long Gaps, long RequestsLostBeforeWire, long Issued, string Bits);
public sealed record GatewayStatus(bool Connected, long SpoolDepth, long Gaps, long Dropped, long DeadLetters, long Quarantined, long HeldRequests, long TornReads, long SeqResets);

/// <summary>
/// One whole line of published binaries, each its own operating-system process started with DOTNET_ROOT, as ./demo runs them: FactorySim, Eap.Gateway, Plant.Api, and real PostgreSQL.
/// Unlike Line, nothing runs inside the test: a kill is a real kill, and the test only starts processes, reads files and tables, and restarts what died.
/// It uses its own database clone, its own ports and its own home folder, so it leaves the demo alone. Only PostgreSQL on 55440 is shared.
/// </summary>
public sealed class PublishedLine : IAsyncDisposable
{
    public const string Equipment = "STK-01";
    static readonly string DotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } d ? d : "/opt/homebrew/opt/dotnet/libexec";

    readonly string _publish, _home = Path.Combine(Path.GetTempPath(), "vgf-crash-" + Guid.NewGuid().ToString("N")[..12]);
    readonly int _apiPort = FreePort(), _gatewayPort = FreePort(), _simPort = FreePort(), _opcPort = FreePort();
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly int _units;
    readonly string _reportName;
    Service? _api, _gateway, _sim;

    public TestDb Db { get; }
    public string LedgerPath => Path.Combine(_home, "factorysim", "ledger.jsonl");
    public string SpoolPath => Path.Combine(_home, "gateway", "spool.db");
    public string FailPointLog => Path.Combine(_home, "failpoint.log");
    public string ApiUrl => $"http://127.0.0.1:{_apiPort}";
    public string GatewayUrl => $"http://127.0.0.1:{_gatewayPort}";
    public string SimUrl => $"http://127.0.0.1:{_simPort}";
    public string LogFolder => Path.Combine(_home, "logs");

    /// <summary>
    /// The seed plus two later steps. With the demo's one-step route a Track-out applied twice leaves the same lot row as one applied once, so a double effect could not show.
    /// Here a good unit waits at step 2, and a second application moves it to step 3.
    /// </summary>
    public static readonly RouteAfter Route = new(1, 2);

    PublishedLine(string publish, TestDb db, int units, string reportName)
    {
        _publish = publish; Db = db; _units = units; _reportName = reportName;
        Directory.CreateDirectory(LogFolder);
    }

    /// <summary>A clean database with the demo seed. units: how many the stacker feeds before it stops, so a run has a known end.</summary>
    public static async Task<PublishedLine> CreateAsync(string publish, int units, string reportName)
    {
        var db = await TestDb.CreateAsync();
        var seed = Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "stacker-only.sql");
        await using (var c = await db.OpenAsync())
        {
            await c.ExecuteAsync(File.ReadAllText(seed));
            await c.ExecuteAsync("INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 2, 9), (1, 3, 10)");
        }
        return new PublishedLine(publish, db, units, reportName);
    }

    /// <summary>Starts the three programs. The API is armed as given; the rest never is.</summary>
    public async Task StartAsync(string? kind, int nthCommit = 1)
    {
        await StartApiAsync(kind, nthCommit, armed: true);
        await StartSimAsync();
        await StartGatewayAsync();
    }

    public Task StartApiAsync(string? kind, int nthCommit = 1, bool armed = true) =>
        StartApiWithAsync(armed ? $"after_commit_before_response:{nthCommit}" : "", kind ?? "");

    /// <summary>The two variables as given. A value the build refuses shows as a process that ends at once.</summary>
    public async Task StartApiWithAsync(string failpoint, string kind)
    {
        var env = new Dictionary<string, string>
        {
            ["PLANT_API_URL"] = ApiUrl,
            ["ConnectionStrings__Plant"] = Db.ConnectionString.Replace("Username=provingline", "Username=vgf_app"),
            ["PL_FAILPOINT_LOG"] = FailPointLog,
            ["PL_FAILPOINT_KIND"] = kind,
            ["PL_FAILPOINT"] = failpoint,
        };
        _api = Service.Start(Dll("Plant.Api"), env, Path.Combine(LogFolder, "plant-api.log"));
        await WaitHealthyAsync(_api, ApiUrl);
    }

    public async Task StartSimAsync()
    {
        var env = new Dictionary<string, string>
        {
            ["VGF_HOME"] = _home, ["FACTORYSIM_URL"] = SimUrl, ["FACTORYSIM_OPC_PORT"] = _opcPort.ToString(), ["FACTORYSIM_MAX_UNITS"] = _units.ToString(),
            ["VGF_SCENARIO"] = "stacker-only", // the M0 one-stacker path on the M1 kernel (J24); FactorySim's default is line1
        };
        _sim = Service.Start(Dll("FactorySim"), env, Path.Combine(LogFolder, "factory-sim.log"));
        await WaitHealthyAsync(_sim, SimUrl);
    }

    public async Task StartGatewayAsync()
    {
        var env = new Dictionary<string, string>
        {
            ["VGF_HOME"] = _home, ["GATEWAY_STATUS_URL"] = GatewayUrl, ["GATEWAY_API_URL"] = ApiUrl, ["GATEWAY_OPC_URL"] = $"opc.tcp://localhost:{_opcPort}/factory-sim", ["GATEWAY_EQUIPMENT"] = Equipment,
            ["VGF_SCENARIO"] = "stacker-only", // STK-01's map from config/stacker-only.json (carry item 1)
        };
        _gateway = Service.Start(Dll("Eap.Gateway"), env, Path.Combine(LogFolder, "eap-gateway.log"));
        await WaitHealthyAsync(_gateway, GatewayUrl);
    }

    string Dll(string name) => Path.Combine(_publish, name, name + ".dll");

    /// <summary>Null if the API is still alive after the wait. Otherwise its exit code: 137 is 128 + SIGKILL.</summary>
    public async Task<int?> WaitApiDiesAsync(TimeSpan limit)
    {
        var api = _api ?? throw new InvalidOperationException("API 가 켜져 있지 않습니다.");
        var code = await api.WaitExitAsync(limit);
        if (code is not null) _api = null;
        return code;
    }

    /// <summary>kill -9 from outside.</summary>
    public async Task<int> KillGatewayAsync()
    {
        var g = _gateway ?? throw new InvalidOperationException("Gateway 가 켜져 있지 않습니다.");
        g.Kill();
        var code = await g.WaitExitAsync(TimeSpan.FromSeconds(10)) ?? throw new TimeoutException("kill 뒤 Gateway 가 끝나지 않았습니다.");
        _gateway = null;
        return code;
    }

    /// <summary>kill -9 from outside.</summary>
    public async Task<int> KillSimAsync()
    {
        var s = _sim ?? throw new InvalidOperationException("시뮬레이터가 켜져 있지 않습니다.");
        s.Kill();
        var code = await s.WaitExitAsync(TimeSpan.FromSeconds(10)) ?? throw new TimeoutException("kill 뒤 시뮬레이터가 끝나지 않았습니다.");
        _sim = null;
        return code;
    }

    public (string Kind, string TxnId)[] FailPointHits() => !File.Exists(FailPointLog) ? [] :
        File.ReadAllLines(FailPointLog).Select(l => l.Split(' ')).Select(p => (p[0], p[1])).ToArray();

    public async Task<SpoolView?> SpoolRowAsync(long seq)
    {
        await using var c = new SqliteConnection($"Data Source={SpoolPath};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync();
        return await c.QueryFirstOrDefaultAsync<SpoolView>(
            "SELECT kind AS Kind, status AS Status, attempts AS Attempts, response_json AS ResponseJson FROM spool WHERE equipment = @eq AND seq = @seq", new { eq = Equipment, seq });
    }

    /// <summary>Rows that have not reached their final state.</summary>
    public async Task<long> SpoolOpenRowsAsync()
    {
        await using var c = new SqliteConnection($"Data Source={SpoolPath};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync();
        return await c.ExecuteScalarAsync<long>("SELECT count(*) FROM spool WHERE status <> 'done'");
    }

    /// <summary>
    /// The newest spool row as a dead Gateway left it, read from a copy: opening the real file would run the WAL recovery that the restart has to do by itself.
    /// Null when there is no row yet.
    /// </summary>
    public async Task<SpoolView?> NewestRowAfterKillAsync()
    {
        var copy = Path.Combine(_home, "spool-copy");
        Directory.CreateDirectory(copy);
        var target = Path.Combine(copy, "spool.db");
        foreach (var suffix in new[] { "", "-wal" })
        {
            File.Delete(target + suffix);
            if (File.Exists(SpoolPath + suffix)) File.Copy(SpoolPath + suffix, target + suffix);
        }
        if (!File.Exists(target)) return null;
        await using var c = new SqliteConnection($"Data Source={target};Pooling=False");
        await c.OpenAsync();
        return await c.QueryFirstOrDefaultAsync<SpoolView>(
            "SELECT kind AS Kind, status AS Status, attempts AS Attempts, response_json AS ResponseJson FROM spool ORDER BY id DESC LIMIT 1");
    }

    public async Task<GatewayStatus> GatewayStatusAsync()
    {
        var s = JsonDocument.Parse(await _http.GetStringAsync(GatewayUrl + "/status")).RootElement;
        long N(string name) => s.GetProperty(name).GetInt64();
        return new(s.GetProperty("connected").GetBoolean(), N("spoolDepth"), N("gaps"), N("dropped"), N("deadLetters"), N("quarantined"), N("heldRequests"), N("tornReads"), N("seqResets"));
    }

    public async Task<SimCounters> SimCountersAsync()
    {
        var s = JsonDocument.Parse(await _http.GetStringAsync(SimUrl + "/counters")).RootElement;
        return new(s.GetProperty("state").GetString()!, s.GetProperty("seq").GetInt64(), s.GetProperty("alarm").GetString(),
            s.GetProperty("gaps").GetInt64(), s.GetProperty("requestsLostBeforeWire").GetInt64(), s.GetProperty("issued").GetInt64(), s.GetProperty("bits").GetString()!);
    }

    public async Task<long> LedgerCountAsync(string kind)
    {
        if (!File.Exists(LedgerPath)) return 0;
        await using var f = new FileStream(LedgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(f);
        var count = 0L;
        while (await r.ReadLineAsync() is { } line) if (line.Contains($"\"kind\":\"{kind}\"")) count++;
        return count;
    }

    public async Task<Reconciliation> ReconcileAsync() => LedgerReconciler.Compare(LedgerReconciler.Read(LedgerPath), await MesRecords.TxnsAsync(Db), await MesRecords.RunsAsync(Db), await MesRecords.LotsAsync(Db), Route);

    /// <summary>A failed run is the one whose evidence matters most, so this runs on the way out whatever happened.</summary>
    void KeepEvidence()
    {
        if (Environment.GetEnvironmentVariable("PL_CRASH_REPORT_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        foreach (var (file, name) in new[] { (LedgerPath, "ledger.jsonl"), (FailPointLog, "failpoint.log") })
            if (File.Exists(file)) File.Copy(file, Path.Combine(dir, $"{_reportName}-{name}"), overwrite: true);
    }

    async Task WaitHealthyAsync(Service service, string url)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (service.Exited) throw new InvalidOperationException($"{Path.GetFileName(service.Dll)} 가 뜨자마자 끝났습니다. 로그: {service.LogPath}");
            try { if ((await _http.GetAsync(url + "/health")).IsSuccessStatusCode) return; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
            if (DateTime.UtcNow > end) throw new TimeoutException($"{url}/health 가 30초 안에 답하지 않았습니다. 로그: {service.LogPath}");
            await Task.Delay(20);
        }
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in new[] { _gateway, _sim, _api })
            if (s is not null) await s.DisposeAsync();
        KeepEvidence();
        _http.Dispose();
        await Db.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_home, true); } catch (IOException) { }
    }

    sealed class Service : IAsyncDisposable
    {
        readonly Process _process;
        readonly StreamWriter _log;
        public string Dll { get; }
        public string LogPath { get; }

        Service(Process process, StreamWriter log, string dll, string logPath)
        {
            _process = process; _log = log; Dll = dll; LogPath = logPath;
        }

        public bool Exited => _process.HasExited;

        public static Service Start(string dll, Dictionary<string, string> env, string logPath)
        {
            if (!File.Exists(dll)) throw new FileNotFoundException($"publish 결과가 없습니다: {dll}. scripts/crash-injection.sh 를 쓰세요.");
            var start = new ProcessStartInfo(Path.Combine(DotnetRoot, "dotnet"), $"\"{dll}\"") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(dll)! };
            start.Environment["DOTNET_ROOT"] = DotnetRoot;
            foreach (var (k, v) in env) start.Environment[k] = v;
            var log = new StreamWriter(logPath, append: true) { AutoFlush = true };
            var p = Process.Start(start) ?? throw new InvalidOperationException($"{dll} 를 시작하지 못했습니다.");
            void Write(string? line) { if (line is null) return; lock (log) log.WriteLine(line); }
            p.OutputDataReceived += (_, e) => Write(e.Data);
            p.ErrorDataReceived += (_, e) => Write(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return new Service(p, log, dll, logPath);
        }

        public void Kill() => _process.Kill(); // SIGKILL on Unix

        public async Task<int?> WaitExitAsync(TimeSpan limit)
        {
            using var wait = new CancellationTokenSource(limit);
            try { await _process.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { return null; }
            return _process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) { _process.Kill(); await _process.WaitForExitAsync(); }
            _process.Dispose();
            lock (_log) _log.Dispose();
        }
    }
}

/// <summary>What MES holds, read straight from its tables for the comparison.</summary>
public static class MesRecords
{
    public static async Task<List<MesTxn>> TxnsAsync(TestDb db)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<MesTxn>("""
            SELECT seq AS Seq, txn_kind AS Kind, unit_ref AS Lot, factory_at::bigint AS FactoryAt, response_json->>'decision' AS Decision
            FROM audit.txn_log WHERE source_kind = 'EQP' ORDER BY seq
            """)).ToList();
    }

    public static async Task<List<MesLot>> LotsAsync(TestDb db)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<MesLot>("""
            SELECT l.lot_code AS Lot, l.status AS Status, l.step_no::int AS StepNo, l.initial_qty AS InitialQty, l.qty AS Qty, l.closed_at::bigint AS ClosedAt FROM wip.lots l
            -- the lots a system transaction started are no equipment's: the stacker-only seed's coils (SYS LotStart, Task 10), as in RunsAsync and TxnsAsync
            WHERE NOT EXISTS (SELECT 1 FROM wip.step_results s JOIN audit.txn_log i ON i.txn_no = s.in_txn_no WHERE s.lot_id = l.lot_id AND i.source_kind = 'SYS')
            ORDER BY l.lot_id
            """)).ToList();
    }

    public static async Task<List<MesRun>> RunsAsync(TestDb db)
    {
        await using var c = await db.OpenAsync();
        return (await c.QueryAsync<MesRun>("""
            SELECT l.lot_code AS Lot, s.run_state::text AS State, s.started_at::bigint AS StartedAt, s.track_out_at::bigint AS TrackOutAt, s.qty_in AS QtyIn, s.qty_good AS QtyGood, s.qty_ng AS QtyNg, s.qty_abort AS QtyAbort,
                   i.seq AS InSeq, b.seq AS StartSeq, o.seq AS OutSeq
            FROM wip.step_results s JOIN wip.lots l USING (lot_id)
            JOIN audit.txn_log i ON i.txn_no = s.in_txn_no
            LEFT JOIN audit.txn_log b ON b.txn_no = s.start_txn_no
            LEFT JOIN audit.txn_log o ON o.txn_no = s.out_txn_no
            WHERE i.source_kind = 'EQP' -- the runs equipment asked for: the stacker-only seed's coil runs (SYS LotStart, Task 10) are no equipment's
            ORDER BY s.run_id
            """)).ToList();
    }
}
