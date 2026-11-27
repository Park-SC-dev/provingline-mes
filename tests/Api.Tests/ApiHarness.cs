using Dapper;
using Db.Tests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Api.Tests;

/// <summary>A real Plant.Api in memory, connected as vgf_app to its own throw-away PostgreSQL database seeded with one line.</summary>
public sealed class ApiHarness : IAsyncDisposable
{
    public TestDb Db { get; }
    public WebApplicationFactory<Program> Factory { get; }
    public HttpClient Client { get; }

    ApiHarness(TestDb db, string appConnection, Action<IServiceCollection>? services, bool acceptUnreportedRecipe)
    {
        Db = db;
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Plant", appConnection);
            // The live Q-time watch (Task 8, J29) stays off here: a Hold placed by a background tick in the middle of an M0 test would change what it asserts.
            b.UseSetting("QTimeWatch:IntervalSeconds", "0");
            // The live WMS dock (supplier trucks at factory time) stays off here for the same reason: a background receipt in the middle of a test would change what it asserts.
            b.UseSetting("Wms:Dock:Enabled", "false");
            // The M0 bodies these tests post carry no recipe: this host serves them as an M0 host does. A test of the default passes false.
            b.UseSetting("Mes:TrackIn:AcceptUnreportedRecipe", acceptUnreportedRecipe ? "true" : "false");
            if (services != null) b.ConfigureTestServices(services);
        });
        Client = Factory.CreateClient();
    }

    /// <summary>Pool of 64 so that 32 parallel requests really run at the same time (TestDb's own pool is 4).</summary>
    public static string AppConnection(TestDb db, string extra = "") =>
        db.ConnectionString.Replace("Username=provingline", "Username=vgf_app").Replace("Maximum Pool Size=4", "Maximum Pool Size=64") + extra;

    /// <summary>route 1: step 1 = op 10, step 2 = op 20. Equipment STK-3 (1 slot, standby). Lot L-001 waits at step 1.</summary>
    public static async Task<ApiHarness> CreateAsync(TestDb? db = null, Func<NpgsqlConnection, Task>? beforeStart = null,
        Action<IServiceCollection>? services = null, string connectionExtra = "", bool acceptUnreportedRecipe = true)
    {
        db ??= await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync())
        {
            await MiniLine.LoadAsync(c, equipment: "STK-3"); // STK-3 with its standby state, capability and recipe v1, plus the tray pool
            // A batch lot owns its unit (slurry batch, rank 2), not a tray: with a tray the twelve conditions would also count the tray's bound cells (QTY_MISMATCH, J39 log).
            await c.ExecuteAsync("""
                INSERT INTO mdm.route_steps (route_id, step_no, op_id) VALUES (1, 1, 10), (1, 2, 20);
                INSERT INTO wip.units (unit_code, unit_rank, born_at) VALUES ('U-L-001', 2, 0), ('U-L-002', 2, 0);
                INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
                VALUES ('L-001', 'batch', 1, 1, 1, 100, 100, 0, (SELECT unit_id FROM wip.units WHERE unit_code = 'U-L-001')),
                       ('L-002', 'batch', 1, 1, 1, 50, 50, 0, (SELECT unit_id FROM wip.units WHERE unit_code = 'U-L-002'));
                """);
            if (beforeStart != null) await beforeStart(c);
        }
        return new ApiHarness(db, AppConnection(db, connectionExtra), services, acceptUnreportedRecipe);
    }

    public static string Body(string lot = "L-001", int op = 10, long seq = 1, long ts = 100, string eq = "STK-3", string? txn = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { txnId = txn ?? $"{eq}:{seq:D6}", equipmentCode = eq, seq, lotCode = lot, opId = op, factoryTs = ts });

    public static string OutBody(string lot = "L-001", int op = 10, long seq = 2, int good = 100, int bad = 0, long ts = 200, string eq = "STK-3", string? txn = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { txnId = txn ?? $"{eq}:{seq:D6}", equipmentCode = eq, seq, lotCode = lot, opId = op, qtyGood = good, qtyBad = bad, factoryTs = ts });

    public static string StartBody(string lot = "L-001", int op = 10, long seq = 2, long ts = 150, string eq = "STK-3", string? txn = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { txnId = txn ?? $"{eq}:{seq:D6}", equipmentCode = eq, seq, lotCode = lot, opId = op, factoryTs = ts });

    public Task<HttpResponseMessage> PostAsync(string json) =>
        Client.PostAsync("/api/v1/track-in", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    public Task<HttpResponseMessage> PostStartAsync(string json) =>
        Client.PostAsync("/api/v1/start", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    public Task<HttpResponseMessage> PostOutAsync(string json) =>
        Client.PostAsync("/api/v1/track-out", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    public async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args) ?? throw new InvalidOperationException("no row");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Db.DisposeAsync();
    }
}
