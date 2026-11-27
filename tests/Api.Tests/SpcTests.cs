using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// the SPC chart of a stored summary (GET /api/v1/ops/spc, report items 7 and 19). The points are qual.run_measurements rows of one operation and
/// characteristic, oldest first; the center line and control limits are the mean ± 3 sample standard deviations of the first 25 points ever stored for that pair
/// [가정: 관리도 관행, Phase I], so they do not move with the window; fewer than 25 points give none. lsl/usl are the spec row valid at the newest point.
/// </summary>
public class SpcTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>n P03 runs on the harness lot, run i tracked out at 1000 + 100 i with loading value(i), judged result(i); a P03 spec row 19.6–20.4 from 0.</summary>
    static async Task<ApiHarness> WithPointsAsync(int n, Func<int, double> value, Func<int, string> result)
    {
        return await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await c.ExecuteAsync("""
                INSERT INTO mdm.recipes (recipe_code, version, op_id, valid_from, change_request_id)
                SELECT 'R-03', 1, 3, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                INSERT INTO mdm.spec_limits (op_id, characteristic, lsl, usl, valid_from, change_request_id)
                SELECT 3, 'loading_mg_cm2', 19.6, 20.4, effective_at, change_request_id FROM mdm.master_change_requests WHERE object_type = 'seed';
                """);
            var lot = await c.ExecuteScalarAsync<long>("SELECT lot_id FROM wip.lots WHERE lot_code = 'L-002'");
            // inserted newest first, so the order of the answer comes from measured_at, not from run ids
            for (var i = n; i >= 1; i--)
            {
                var at = 1000 + 100L * i;
                var run = await c.ExecuteScalarAsync<long>("""
                    INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, qty_in, in_txn_no, track_in_at)
                    VALUES (@lot, 3, (SELECT equipment_id FROM mdm.equipment WHERE equipment_code = 'STK-3'), (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-03'), 50, @txn, @at - 50)
                    RETURNING run_id
                    """, new { lot, txn = await Txn(c), at });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'R', started_at = @s, start_txn_no = @t WHERE run_id = @run", new { run, s = at - 40, t = await Txn(c) });
                await c.ExecuteAsync("UPDATE wip.step_results SET run_state = 'D', track_out_at = @at, qty_good = 50, qty_ng = 0, out_txn_no = @t WHERE run_id = @run", new { run, at, t = await Txn(c) });
                await c.ExecuteAsync("""
                    INSERT INTO qual.run_measurements (measured_at, run_id, op_id, characteristic, value_num, result, spec_limit_id)
                    VALUES (@at, @run, 3, 'loading_mg_cm2', @v, @r, (SELECT spec_limit_id FROM mdm.spec_limits WHERE op_id = 3 AND characteristic = 'loading_mg_cm2'))
                    """, new { at, run, v = value(i), r = result(i) });
            }
        });
    }

    static int _txn;
    static Task<long> Txn(NpgsqlConnection c) => c.ExecuteScalarAsync<long>(
        "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) " +
        "VALUES (@id, 'TrackIn', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'test', 'system', 0) RETURNING txn_no",
        new { id = $"SYS-SPC-{Interlocked.Increment(ref _txn)}" });

    static HttpClient ReadOnlyClient(ApiHarness h, out IDisposable owner)
    {
        var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly")));
        owner = factory;
        return factory.CreateClient();
    }

    static double Loading(int i) => 20.0 + 0.01 * (i % 7 - 3);

    [Fact]
    public async Task Spc_limits_come_from_the_first_25_points()
    {
        // 30 runs; run 28 is NG (20.6). The limits come from runs 1..25 only, also when the window shows the last ten.
        await using var h = await WithPointsAsync(30, i => i == 28 ? 20.6 : Loading(i), i => i == 28 ? "NG" : "OK");
        var client = ReadOnlyClient(h, out var owner);
        using var _ = owner;
        var first = Enumerable.Range(1, 25).Select(Loading).ToList();
        var mean = first.Average();
        var sd = Math.Sqrt(first.Sum(v => (v - mean) * (v - mean)) / (first.Count - 1));

        var all = await client.GetFromJsonAsync<SpcAnswer>("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=3", Ct);
        Assert.NotNull(all);
        Assert.Equal("loading_mg_cm2", all!.Characteristic);
        Assert.Equal(3, all.Op);
        Assert.Equal("mg/cm2", all.Uom);
        Assert.Equal(30, all.Points.Count);
        Assert.Equal(Enumerable.Range(1, 30).Select(i => 1000 + 100L * i), all.Points.Select(p => p.MeasuredAt));
        Assert.All(all.Points, p => { Assert.Equal("L-002", p.LotCode); Assert.Equal("STK-3", p.EquipmentCode); });
        Assert.Equal("NG", all.Points[27].Result);
        Assert.Equal(20.6, all.Points[27].Value);
        Assert.Equal(mean, all.CenterLine!.Value, 1e-9);
        Assert.Equal(mean + 3 * sd, all.Ucl!.Value, 1e-9);
        Assert.Equal(mean - 3 * sd, all.Lcl!.Value, 1e-9);
        Assert.Equal(25, all.BaselinePoints);
        Assert.Equal(19.6, all.Lsl);
        Assert.Equal(20.4, all.Usl);
        Assert.StartsWith("-- @op = 3, @characteristic = 'loading_mg_cm2', @limit = 200", all.Sql);
        Assert.Contains("@characteristic", all.Sql.Split('\n', 2)[1]);
        Assert.DoesNotContain("loading_mg_cm2", all.Sql.Split('\n', 2)[1]); // only the comment line names the value

        var last = await client.GetFromJsonAsync<SpcAnswer>("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=3&limit=10", Ct);
        Assert.Equal(Enumerable.Range(21, 10).Select(i => 1000 + 100L * i), last!.Points.Select(p => p.MeasuredAt));
        Assert.Equal(all.CenterLine, last.CenterLine);
        Assert.Equal(all.Ucl, last.Ucl);

        // a characteristic the operation does not report, and bad arguments: refused in words
        Assert.Equal(404, (int)(await client.GetAsync("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=4", Ct)).StatusCode);
        Assert.Equal(400, (int)(await client.GetAsync("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=0", Ct)).StatusCode);
        Assert.Equal(400, (int)(await client.GetAsync("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=3&limit=201", Ct)).StatusCode);
        Assert.Equal(400, (int)(await client.GetAsync("/api/v1/ops/spc?op=3", Ct)).StatusCode);
    }

    [Fact]
    public async Task Spc_has_no_limits_below_25_points()
    {
        await using var h = await WithPointsAsync(24, Loading, _ => "OK");
        var client = ReadOnlyClient(h, out var owner);
        using var _ = owner;
        var a = await client.GetFromJsonAsync<SpcAnswer>("/api/v1/ops/spc?characteristic=loading_mg_cm2&op=3", Ct);
        Assert.Equal(24, a!.Points.Count);
        Assert.Null(a.CenterLine);
        Assert.Null(a.Ucl);
        Assert.Null(a.Lcl);
        Assert.Equal(24, a.BaselinePoints);
        Assert.Equal(19.6, a.Lsl); // the spec lines do not need 25 points

        // a characteristic with no point at all: an empty chart, not an error (moisture is a P06 summary)
        var none = await client.GetFromJsonAsync<SpcAnswer>("/api/v1/ops/spc?characteristic=moisture_ppm&op=6", Ct);
        Assert.Empty(none!.Points);
        Assert.Null(none.CenterLine);
        Assert.Null(none.Lsl);
    }
}
