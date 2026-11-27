using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Eap.Gateway;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Opc;
using FactorySim.Secs;
using FactorySim.Slmp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Plant.Api;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace E2E.Tests;

/// <summary>
/// One whole line with nothing faked at the boundaries: a stacker on real PlcMemory, a real OPC UA server, the real Gateway with a real SQLite file,
/// a real Plant.Api over TCP, real PostgreSQL. Each part can be stopped and started on its own port. Hosts run in-process; forced kills belong to Task 9.
/// The M0 handshake tests drive the M0 machine on the M0 compatibility map (J39) through P10 on batch lots, the shape Api.Tests uses: since Task 10 a P08
/// Track-out must name its stacks (FirstUnitNo), which the M0 map cannot carry. A restored line is the M1 kernel (stacker-only) on its own map.
/// </summary>
public sealed class Line : IAsyncDisposable
{
    public const string Equipment = "STK-01";
    public static readonly PlcMap Map = PlcMap.StackerV1;
    static readonly string Pki = Path.Combine(Path.GetTempPath(), "vgf-e2e-pki-" + Guid.NewGuid().ToString("N")); // certificates are slow to make, share them

    readonly string _dir = Path.Combine(Path.GetTempPath(), "vgf-e2e-" + Guid.NewGuid().ToString("N"));
    readonly int _opcPort = FreePort(), _apiPort = FreePort();
    readonly object _simGate = new();
    readonly CancellationTokenSource _stop = new();
    readonly HttpClient _http = new();
    readonly TimeSpan _readPeriod;
    readonly FactoryLine? _restored;
    PlcOpcServer? _opc;
    SlmpServer? _slmp;
    HsmsEquipmentServer? _hsms;
    /// <summary>"opcua" (the demo's transport), "slmp" or "hsms": which server sits on the memory and which transport the Gateway uses.</summary>
    readonly string _transport = "opcua";
    readonly Func<SlmpRequest, bool>? _slmpCut;
    readonly Func<HsmsMessage, bool>? _hsmsCut;
    int _slmpPort, _hsmsPort;
    WebApplication? _api, _gateway;
    Process? _apiProcess;
    Task? _sim;
    string _statusUrl = "";

    public TestDb Db { get; }
    public PlcMemory Memory { get; }
    /// <summary>The map the line's memory is written with: the M0 compatibility map, or a restored machine's own (OPC UA and the Gateway use the same one).</summary>
    public PlcMap MapInUse => _restored?.Map ?? Map;
    public PlcView EquipmentView { get; }
    public HandshakeMachine Machine { get; }
    public string SpoolPath => Path.Combine(_dir, "gateway", "spool.db");
    public WebApplication? Gateway => _gateway;
    public string ApiUrl => $"http://127.0.0.1:{_apiPort}";
    public string GatewayUrl => _statusUrl;

    Line(TestDb db, HandshakeOptions machine, TimeSpan readPeriod, IEquipmentLedger? ledger, Func<string, FactoryLine>? restored = null,
        string transport = "opcua", Func<SlmpRequest, bool>? slmpCut = null, Func<HsmsMessage, bool>? hsmsCut = null)
    {
        Db = db;
        _transport = transport is "opcua" or "slmp" or "hsms" ? transport : throw new ArgumentOutOfRangeException(nameof(transport), transport, "opcua, slmp 또는 hsms");
        _slmpCut = slmpCut;
        _hsmsCut = hsmsCut;
        _readPeriod = readPeriod;
        _restored = restored?.Invoke(_dir);
        Memory = _restored?.Memory ?? new(Map.BitCount, Map.WordCount);
        EquipmentView = new PlcView(Memory, PlcWriter.Equipment, Map);
        Machine = _restored?.Machine ?? new HandshakeMachine(EquipmentView, machine, Map, ledger);
    }

    /// <summary>A line whose stacker comes back from a checkpoint and runs from its own queue, as a restored FactorySim does. place puts the spool in the folder given before anything opens it.</summary>
    public static async Task<Line> CreateRestoredAsync(TestDb db, FactoryState state, IEquipmentLedger ledger, Action<string> place)
    {
        var line = new Line(db, new HandshakeOptions(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)), TimeSpan.FromMilliseconds(100), ledger,
            dir => { place(dir); return FactoryLine.FromState(state, Scheduler.Restore(state.Clock), ledger, NoEvents.Instance); });
        await line.StartOpcAsync();
        await line.StartApiAsync();
        await line.StartGatewayAsync();
        return line;
    }

    /// <param name="register">false leaves STK-01 out of mdm.equipment, which makes every request a 400.</param>
    /// <param name="processSeconds">Factory seconds; the simulated clock runs at 60x.</param>
    /// <param name="transport">"opcua" or "slmp": with slmp an SlmpServer (station 1) replaces the OPC UA server and the Gateway talks SLMP.</param>
    /// <param name="slmpCut">SlmpServer.CutAfterApply: true closes the connection after a request landed, before its answer.</param>
    /// <param name="hsmsCut">HsmsEquipmentServer.CutAfterApply: the same for an S2F41 and its S2F42 (transport "hsms", device 1).</param>
    public static async Task<Line> CreateAsync(int lotQty = 10, bool register = true, int processSeconds = 6, TimeSpan? readPeriod = null, bool startGateway = true, int lots = 5, bool startApi = true, IEquipmentLedger? ledger = null,
        string transport = "opcua", Func<SlmpRequest, bool>? slmpCut = null, Func<HsmsMessage, bool>? hsmsCut = null)
    {
        var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync())
        {
            // register: false loads the seed without any equipment ("-"), so every request is a 400.
            await MiniLine.LoadAsync(c, equipment: register ? "STK-01" : "-", carriers: Math.Max(lots, 1));
            // Task 10 (J39): P10 on batch lots (a lot owns a unit, not a tray), as ApiHarness: P08 now needs FirstUnitNo, and a tray lot after P08 would count bound cells.
            await c.ExecuteAsync("""
                INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 10), (1, 2, 20);
                INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'U-LOT-' || g, 2, 0 FROM generate_series(1, @lots) g;
                INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
                SELECT 'LOT-' || g, 'batch', 1, 1, 1, @qty, @qty, 0, u.unit_id FROM generate_series(1, @lots) g JOIN wip.units u ON u.unit_code = 'U-LOT-' || g;
                """, new { qty = lotQty, lots });
        }
        var line = new Line(db, new HandshakeOptions(TimeSpan.FromSeconds(processSeconds), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)), readPeriod ?? TimeSpan.FromMilliseconds(100), ledger,
            transport: transport, slmpCut: slmpCut, hsmsCut: hsmsCut);
        if (transport == "slmp") await line.StartSlmpAsync();
        else if (transport == "hsms") await line.StartHsmsAsync();
        else await line.StartOpcAsync();
        if (startApi) await line.StartApiAsync();
        if (startGateway) await line.StartGatewayAsync();
        return line;
    }

    /// <summary>The operation of step 1 of the seed above (M0 had P08, Task 10 moved it to P10, see the class summary).</summary>
    public const string Step = "P10";

    /// <summary>What the seed above gives a unit at step 1.</summary>
    public static readonly RouteAfter Route = new(1, 2);

    public async Task StartOpcAsync()
    {
        _opc = new PlcOpcServer(Memory, new OpcServerOptions(_opcPort, Pki, Equipment) { Map = MapInUse });
        await _opc.StartAsync();
    }

    public async Task StopOpcAsync()
    {
        if (_opc is { } s) await s.DisposeAsync();
        _opc = null;
    }

    /// <summary>The SLMP server on this line's memory as station 1. The first start takes a free port; a restart takes the same one, so the Gateway finds it again.</summary>
    public async Task StartSlmpAsync()
    {
        _slmp = new SlmpServer(new Dictionary<byte, (PlcMemory, PlcMap)> { [1] = (Memory, MapInUse) }, _slmpPort) { CutAfterApply = _slmpCut };
        await _slmp.StartAsync();
        _slmpPort = _slmp.Port;
    }

    public async Task StopSlmpAsync()
    {
        if (_slmp is { } s) await s.DisposeAsync();
        _slmp = null;
    }

    public int SlmpPort => _slmpPort;

    /// <summary>The HSMS server on this line's memory as device 1. The first start takes a free port; a restart takes the same one, so the Gateway finds it again.</summary>
    public async Task StartHsmsAsync()
    {
        _hsms = new HsmsEquipmentServer(new Dictionary<ushort, (PlcMemory, PlcMap)> { [1] = (Memory, MapInUse) }, _hsmsPort) { CutAfterApply = _hsmsCut };
        await _hsms.StartAsync();
        _hsmsPort = _hsms.Port;
    }

    public async Task StopHsmsAsync()
    {
        if (_hsms is { } s) await s.DisposeAsync();
        _hsms = null;
    }

    public int HsmsPort => _hsmsPort;

    public async Task StartApiAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{_apiPort}");
        b.Logging.ClearProviders();
        b.Configuration["ConnectionStrings:Plant"] = Db.ConnectionString.Replace("Username=provingline", "Username=vgf_app");
        b.Configuration["ConnectionStrings:Readonly"] = Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        b.Configuration["QTimeWatch:IntervalSeconds"] = "10";
        b.Configuration["Wms:Dock:Enabled"] = "false"; // no supplier trucks writing WMS transactions under a test that counts them (the live dock has its own tests)
        b.Configuration["InvariantWatch:IntervalSeconds"] = "0"; // in-process hosts have no appsettings.json; the invariant watch stays off as in the process runs
        b.Configuration["Mes:TrackIn:AcceptUnreportedRecipe"] = "true"; // the M0 line: StackerV1 has no recipe words
        b.Services.AddPlantApi();
        var app = b.Build();
        app.UsePlantApi();
        await app.StartAsync();
        _api = app;
    }

    /// <summary>
    /// Plant.Api as its own operating-system process, from the build output next to this test's, so that a kill is a real kill (no graceful shutdown, no goodbye to the hub).
    /// Waits until /health answers.
    /// </summary>
    public async Task StartApiProcessAsync()
    {
        var start = new ProcessStartInfo("dotnet", $"\"{BuiltDll("Plant.Api")}\"") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PLANT_API_URL"] = ApiUrl;
        start.Environment["ConnectionStrings__Plant"] = Db.ConnectionString.Replace("Username=provingline", "Username=vgf_app");
        start.Environment["ConnectionStrings__Readonly"] = Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly"); // the operations screens' reads
        start.Environment["Mes__TrackIn__AcceptUnreportedRecipe"] = "true"; // the M0 line: StackerV1 has no recipe words
        start.Environment["INVARIANT_WATCH_S"] = "0"; // the invariant watch stays off in these runs, so it takes no connection and writes no row
        start.Environment["Wms__Dock__Enabled"] = "false"; // as StartApiAsync: line1.json has supplier trucks, and 10 s after start the dock would write an ASN under a test that counts txn_log rows (CI is slow enough)
        var p = Process.Start(start) ?? throw new InvalidOperationException("Plant.Api 프로세스를 시작하지 못했습니다.");
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _apiProcess = p;
        await Until(async () =>
        {
            if (p.HasExited) throw new InvalidOperationException($"Plant.Api 프로세스가 바로 끝났습니다(종료 코드 {p.ExitCode}).");
            try { return (await _http.GetAsync(ApiUrl + "/health")).IsSuccessStatusCode; } catch (HttpRequestException) { return false; }
        }, "Plant.Api 프로세스가 /health 에 답함");
    }

    /// <summary>SIGKILL. The process gets no chance to close its connections.</summary>
    public async Task KillApiProcessAsync()
    {
        if (_apiProcess is not { } p) return;
        p.Kill(entireProcessTree: true);
        await p.WaitForExitAsync();
        p.Dispose();
        _apiProcess = null;
    }

    /// <summary>The dll that building the referenced project left in its own bin folder, in the configuration this test was built with.</summary>
    public static string BuiltDll(string project)
    {
        var bin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = bin.Parent!.Name;
        var root = bin;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ProvingLine.slnx"))) root = root.Parent;
        return Path.Combine(root?.FullName ?? throw new InvalidOperationException("ProvingLine.slnx 를 찾지 못했습니다."), "src", project, "bin", configuration, bin.Name, project + ".dll");
    }

    public async Task StopApiAsync()
    {
        if (_api is { } a) { await a.StopAsync(); await a.DisposeAsync(); }
        _api = null;
    }

    public async Task StartGatewayAsync()
    {
        var options = new GatewayOptions("http://127.0.0.1:0", $"http://127.0.0.1:{_apiPort}", $"opc.tcp://localhost:{_opcPort}/factory-sim", [Equipment], SpoolPath, Pki)
        {
            ReadPeriod = _readPeriod, ReconnectDelay = TimeSpan.FromMilliseconds(100), Forwarding = new ForwarderOptions(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)),
            Maps = new Dictionary<string, PlcMap> { [Equipment] = MapInUse },
            Transport = _transport switch { "slmp" => PlcTransportKind.Slmp, "hsms" => PlcTransportKind.Hsms, _ => PlcTransportKind.OpcUa },
            SlmpEndpoint = $"127.0.0.1:{_slmpPort}",
            SlmpStations = new Dictionary<string, byte> { [Equipment] = 1 },
            HsmsEndpoint = $"127.0.0.1:{_hsmsPort}",
            HsmsDeviceIds = new Dictionary<string, ushort> { [Equipment] = 1 },
        };
        var app = GatewayHost.Build(options);
        await app.StartAsync();
        _statusUrl = app.Urls.First();
        _gateway = app;
    }

    public async Task StopGatewayAsync()
    {
        if (_gateway is { } g) { await g.StopAsync(); await g.DisposeAsync(); }
        _gateway = null;
    }

    /// <summary>Runs the stacker on its own clock, like FactorySim's ControlLoop.</summary>
    public void StartSim()
    {
        var clock = new FactoryClock();
        _sim = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    var (factory, real) = clock.Tick();
                    lock (_simGate)
                    {
                        if (_restored is { } line) line.Advance(factory, real);
                        else Machine.Step(factory, real);
                    }
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public void Feed(string lot, bool ng = false, ushort qty = 10)
    {
        lock (_simGate) Machine.Enqueue(new WorkUnit("T-00001", lot, Step, "LAM-01", ng, qty));
    }

    public void DropNextRequests(int n)
    {
        lock (_simGate) Machine.DropNextRequests(n);
    }

    public bool Bit(string name) => Memory.GetBit(Map.Bit(name).Address);

    /// <summary>Writes a record by hand, in the equipment's order, without raising a bit. badChecksum leaves the record half written.</summary>
    public void WriteRecord(long seq, string lot, ushort result = 0, ushort good = 0, ushort bad = 0, uint ts = 100, bool badChecksum = false)
    {
        var p = new ushort[Map.EquipmentPayloadLength];
        void Put(string name, ReadOnlySpan<ushort> v) => v.CopyTo(p.AsSpan(Map.Word(name).Address));
        Put("Seq", new[] { (ushort)(seq >> 16), (ushort)seq });
        Put("CarrierCode", AsciiWords.Encode("T-00001", 4));
        Put("LotCode", AsciiWords.Encode(lot, 10));
        Put("StepCode", AsciiWords.Encode(Step, 2));
        Put("ResultCode", new[] { result });
        Put("QtyGood", new[] { good });
        Put("QtyBad", new[] { bad });
        Put("ToolCode", AsciiWords.Encode("LAM-01", 3));
        Put("FactoryTs", new[] { (ushort)(ts >> 16), (ushort)ts });
        EquipmentView.SetWords(0, p);
        EquipmentView.SetWords(Map.EquipmentChecksumAddress, new[] { (ushort)(PlcMap.Checksum(p) + (badChecksum ? 1 : 0)) });
    }

    public void SetEquipmentBit(string name, bool value) => EquipmentView.SetBit(Map.Bit(name).Address, value);

    /// <summary>By hand, in the equipment's order: the Start record, then TrackInReq falls.</summary>
    public void ConsumeAnswer(long startSeq, string lot, uint ts = 150)
    {
        WriteRecord(startSeq, lot, result: PlcMap.ResultStarted, ts: ts);
        SetEquipmentBit("TrackInReq", false);
    }

    /// <summary>Something else answers on the API port. With stamped, it is a Plant.Api that answers this to everything.</summary>
    public async Task StartForeignServiceAsync(int status, string body, bool stamped = false)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{_apiPort}");
        b.Logging.ClearProviders();
        var app = b.Build();
        app.Run(http =>
        {
            http.Response.StatusCode = status;
            if (stamped) http.Response.Headers[ServiceStamp.Header] = ServiceStamp.PlantApi;
            return http.Response.WriteAsync(body);
        });
        await app.StartAsync();
        _api = app;
    }

    public async Task<JsonElement> StatusAsync()
    {
        var text = await _http.GetStringAsync(_statusUrl + "/status");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args) ?? throw new InvalidOperationException("no row");
    }

    /// <summary>Reads the spool file directly, as a person with sqlite3 would.</summary>
    public async Task<T?> Spool<T>(string sql)
    {
        if (!File.Exists(SpoolPath)) return default;
        await using var c = new SqliteConnection($"Data Source={SpoolPath};Mode=ReadOnly;Pooling=False");
        await c.OpenAsync();
        return await c.QueryFirstOrDefaultAsync<T>(sql);
    }

    public static async Task Until(Func<Task<bool>> condition, string what, double seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException($"{seconds}초 안에 일어나지 않았습니다: {what}");
            await Task.Delay(10);
        }
    }

    public static Task Until(Func<bool> condition, string what, double seconds = 15) => Until(() => Task.FromResult(condition()), what, seconds);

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
        await _stop.CancelAsync();
        if (_sim is { } s) await s;
        await StopGatewayAsync();
        await KillApiProcessAsync();
        await StopApiAsync();
        await StopOpcAsync();
        await StopSlmpAsync();
        await StopHsmsAsync();
        _http.Dispose();
        await Db.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
