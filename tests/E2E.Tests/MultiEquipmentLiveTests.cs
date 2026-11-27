using System.Net;
using System.Net.Sockets;
using Dapper;
using Db.Tests;
using Eap.Gateway;
using FactorySim.Opc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Plant.Api;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace E2E.Tests;

/// <summary>Task 14: the Gateway over a real OPC UA server that serves several machines, each on the map of config/line1.json.</summary>
public class MultiEquipmentLiveTests
{
    static readonly string Pki = Path.Combine(Path.GetTempPath(), "vgf-multi-pki"); // certificates are slow to make, share them

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    static GatewayOptions Options(string dir, int opcPort, string apiUrl, IReadOnlyList<string> codes) =>
        new("http://127.0.0.1:0", apiUrl, $"opc.tcp://localhost:{opcPort}/factory-sim", codes, Path.Combine(dir, "spool.db"), Pki)
        {
            ReadPeriod = TimeSpan.FromMilliseconds(100), ReconnectDelay = TimeSpan.FromMilliseconds(100),
            Forwarding = new ForwarderOptions(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200)),
            Maps = GatewayOptions.MapsFromConfig("line1", codes),
        };

    static PlcOpcServer Serve(int port, IEnumerable<string> codes, out Dictionary<string, PlcMemory> memories)
    {
        var maps = GatewayOptions.HandshakeEquipmentFromConfig("line1")!;
        memories = codes.ToDictionary(c => c, c => new PlcMemory(maps[c].BitCount, maps[c].WordCount));
        var machines = memories.Select(m => new OpcMachine(m.Key, m.Value, maps[m.Key])).ToList();
        return new PlcOpcServer(machines[0].Memory, new OpcServerOptions(port, Pki, machines[0].Code) { Machines = machines });
    }

    [Fact]
    public async Task Gateway_refuses_to_start_when_node_missing()
    {
        // the configuration names every handshake machine of line 1; the server serves all of them but the last one
        var all = GatewayOptions.HandshakeEquipmentFromConfig("line1")!.Keys.ToList();
        // the Gateway's list is the simulator's list: the tanks have no handshake on either side (a mismatch once made the live Gateway refuse to start)
        Assert.Equal(FactorySim.Line.LineConfig.Load(FactorySim.Kernel.ScenarioConfig.Named("line1", 1).LinePath).Equipment.Count(e => e.Handshake), all.Count);
        Assert.DoesNotContain("TANK-1", all);
        var missing = all[^1];
        var dir = Path.Combine(Path.GetTempPath(), "vgf-multi-" + Guid.NewGuid().ToString("N"));
        var port = FreePort();
        await using var server = Serve(port, all.Take(all.Count - 1), out _);
        await server.StartAsync();
        var app = GatewayHost.Build(Options(dir, port, "http://127.0.0.1:1", all));
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            var runtime = app.Services.GetRequiredService<GatewayRuntime>();
            await Line.Until(() => runtime.Failure is not null, "Gateway가 시작을 거부함", 60);
            Assert.Contains(missing, runtime.Failure);
            Assert.DoesNotContain(all[0], runtime.Failure!); // only the missing code is named
            Assert.Equal(1, runtime.ExitCode);
            await Line.Until(() => app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested, "Gateway가 멈추기 시작함");
            Assert.False(runtime.Connected); // nothing was started behind the refusal
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        // the control: the same Gateway against a server that has all of them starts, connects every machine, and reports each on /status
        var dir2 = Path.Combine(Path.GetTempPath(), "vgf-multi-" + Guid.NewGuid().ToString("N"));
        var few = all.Take(3).ToList();
        var port2 = FreePort();
        await using var server2 = Serve(port2, few, out _);
        await server2.StartAsync();
        var ok = GatewayHost.Build(Options(dir2, port2, "http://127.0.0.1:1", few));
        try
        {
            await ok.StartAsync(TestContext.Current.CancellationToken);
            var runtime = ok.Services.GetRequiredService<GatewayRuntime>();
            await Line.Until(() => runtime.Connected, "세 설비가 모두 연결됨", 60);
            Assert.Null(runtime.Failure);
            Assert.Equal(0, runtime.ExitCode);
            using var http = new HttpClient();
            var status = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(ok.Urls.First() + "/status", TestContext.Current.CancellationToken)).RootElement;
            Assert.Equal(3, status.GetProperty("equipmentCount").GetInt32());
            Assert.Equal(3, status.GetProperty("connectedCount").GetInt32());
            Assert.Equal(few.Order(), status.GetProperty("equipment").EnumerateObject().Select(p => p.Name).Order());
        }
        finally
        {
            await ok.StopAsync(TestContext.Current.CancellationToken);
            await ok.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir2, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Crane_move_round_trip_live()
    {
        // A tray waits at pre-aging for its next step. CRN-A01 asks where to take it, picks it up and puts it down: three requests on three routes, one placement moved.
        const string Crane = "CRN-A01", Tray = "T-00001", From = "PRE-0001";
        await using var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync())
        {
            await c.ExecuteAsync(File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "line1-ci.sql")));
            await c.ExecuteAsync("""
                INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, carrier_id)
                SELECT 'LOT-A', 'tray', (SELECT product_id FROM mdm.products), 1, 14, 24, 24, 0, carrier_id FROM wip.carriers WHERE carrier_code = @tray;
                WITH u AS (INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'LOT-A-C' || g, 7, 0 FROM generate_series(1, 24) g RETURNING unit_id, unit_code)
                INSERT INTO wip.carrier_bindings (carrier_id, position, unit_id, from_at)
                SELECT (SELECT carrier_id FROM wip.carriers WHERE carrier_code = @tray), substr(u.unit_code, length('LOT-A') + 3)::smallint, u.unit_id, 0 FROM u;
                INSERT INTO mcs.carrier_placements (carrier_id, location_id, from_at)
                SELECT c.carrier_id, l.location_id, 0 FROM wip.carriers c, mcs.locations l WHERE c.carrier_code = @tray AND l.location_code = @from
                """, new { tray = Tray, from = From });
        }

        var dir = Path.Combine(Path.GetTempPath(), "vgf-multi-" + Guid.NewGuid().ToString("N"));
        int opcPort = FreePort(), apiPort = FreePort();
        var api = await StartApiAsync(db, apiPort);
        await using var server = Serve(opcPort, [Crane], out var memories);
        await server.StartAsync();
        var map = GatewayOptions.HandshakeEquipmentFromConfig("line1")![Crane];
        var memory = memories[Crane];
        var eq = new PlcView(memory, PlcWriter.Equipment, map);
        var gateway = GatewayHost.Build(Options(dir, opcPort, $"http://127.0.0.1:{apiPort}", [Crane]));
        bool Bit(string name) => memory.GetBit(map.Bit(name).Address);
        void Write(EquipmentRecord r) => EquipmentRecord.Write(eq, map, r);
        EquipmentRecord Rec(long seq, ushort result) => EquipmentRecord.New(seq, "", 0, result, 3000);
        try
        {
            await gateway.StartAsync(TestContext.Current.CancellationToken);
            await Line.Until(() => gateway.Services.GetRequiredService<GatewayRuntime>().Connected, "크레인이 Gateway에 연결됨", 60);

            // 1. the move request: the answer carries the tray and where to put it
            Write(Rec(1, PlcMap.ResultRequest) with { CarrierCode = Tray, FromLocation = From });
            eq.SetBit(map.Bit("TrackInReq").Address, true);
            await Line.Until(() => Bit("TrackInAck"), "MES의 답이 올라옴");
            Assert.False(Bit("TrackInNg"));
            var answer = HostAnswer.Read(map, memory.GetWords(0, map.WordCount), 0); // a crane: no operation, no limit slots
            Assert.True(answer.Allow);
            Assert.Equal(Tray, answer.DestCarrierCode);
            var to = answer.DestLocation;
            Assert.False(string.IsNullOrEmpty(to));
            Assert.NotEqual(From, to);

            // 2. the pick: the Start record, then the request falls
            Write(Rec(2, PlcMap.ResultStarted) with { CarrierCode = Tray });
            eq.SetBit(map.Bit("TrackInReq").Address, false);
            await Line.Until(() => !Bit("TrackInAck"), "Gateway가 답을 내림");

            // 3. the put: the result record, then TrackOutReq; the Ack means "kept", MES gets it behind it
            Write(Rec(3, PlcMap.ResultOk) with { CarrierCode = Tray, ToLocation = to });
            eq.SetBit(map.Bit("TrackOutReq").Address, true);
            await Line.Until(() => Bit("TrackOutAck"), "Gateway가 내려놓음을 보관함");
            eq.SetBit(map.Bit("TrackOutReq").Address, false);
            await Line.Until(() => !Bit("TrackOutAck"), "Ack가 내려감");

            await using var c = await db.OpenAsync();
            await Line.Until(async () => await c.ExecuteScalarAsync<long>("SELECT count(*) FROM mcs.transport_jobs WHERE status = 'done'") == 1, "이동 작업이 done", 30);
            Assert.Equal(new[] { $"{Crane}:000001|MoveRequest", $"{Crane}:000002|MoveStart", $"{Crane}:000003|MoveDone" },
                (await c.QueryAsync<string>($"SELECT txn_id || '|' || txn_kind FROM audit.txn_log WHERE txn_id LIKE '{Crane}:%' ORDER BY txn_no")).ToArray());
            // the placement moved to where MES said, in the same second the old one ended (J2)
            Assert.Equal(new[] { $"{From}|0|3000", $"{to}|3000|open" }, (await c.QueryAsync<string>("""
                SELECT l.location_code || '|' || x.from_at || '|' || coalesce(x.to_at::text, 'open') FROM mcs.carrier_placements x JOIN mcs.locations l USING (location_id)
                JOIN wip.carriers c USING (carrier_id) WHERE c.carrier_code = @tray ORDER BY x.from_at, x.placement_id
                """, new { tray = Tray })).ToArray());
            // each request took its own route and was decided, none was poison
            using var http = new HttpClient();
            var status = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(gateway.Urls.First() + "/status", TestContext.Current.CancellationToken)).RootElement;
            Assert.Equal(0, status.GetProperty("deadLetters").GetInt64());
            Assert.Equal(0, status.GetProperty("quarantined").GetInt64());
            var mine = status.GetProperty("equipment").GetProperty(Crane);
            Assert.Equal((1, 1, 1), (mine.GetProperty("trackIn").GetInt32(), mine.GetProperty("start").GetInt32(), mine.GetProperty("trackOut").GetInt32()));
        }
        finally
        {
            await gateway.StopAsync(TestContext.Current.CancellationToken);
            await gateway.DisposeAsync();
            await api.StopAsync(TestContext.Current.CancellationToken);
            await api.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    static async Task<WebApplication> StartApiAsync(TestDb db, int port)
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        b.Logging.ClearProviders();
        b.Configuration["ConnectionStrings:Plant"] = db.ConnectionString.Replace("Username=provingline", "Username=vgf_app");
        b.Configuration["ConnectionStrings:Readonly"] = db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        b.Configuration["QTimeWatch:IntervalSeconds"] = "10";
        b.Configuration["Wms:Dock:Enabled"] = "false"; // no supplier trucks writing WMS transactions under a test that counts them (the live dock has its own tests)
        b.Configuration["InvariantWatch:IntervalSeconds"] = "0"; // in-process hosts have no appsettings.json; the invariant watch stays off as in the process runs
        b.Services.AddPlantApi();
        var app = b.Build();
        app.UsePlantApi();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
