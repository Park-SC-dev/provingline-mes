using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Plant.Mes.TrackIn;
using Db.Tests;
using ProvingLine.Contracts;

namespace Api.Tests;

public class TrackInTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(HttpResponseMessage http, TrackInResponse body, byte[] bytes)> Call(ApiHarness h, string json)
    {
        var r = await h.PostAsync(json);
        var bytes = await r.Content.ReadAsByteArrayAsync();
        TrackInResponse body = default!;
        if (r.StatusCode == HttpStatusCode.OK) body = JsonSerializer.Deserialize<TrackInResponse>(bytes, Json)!;
        return (r, body, bytes);
    }

    static Task PlaceLotHold(Npgsql.NpgsqlConnection c) => c.ExecuteAsync("""
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
        VALUES ('SYS:hold1', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'Q1', 0);
        INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'quality', 'lot', lot_id, 'Q1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM wip.lots WHERE lot_code = 'L-001';
        """);

    [Fact]
    public async Task Allows_when_all_conditions_pass()
    {
        await using var h = await ApiHarness.CreateAsync();
        var (http, body, _) = await Call(h, ApiHarness.Body());
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        Assert.Equal("ALLOW", body.Decision);
        Assert.Empty(body.Reasons);
        Assert.Equal("STK-3:000001", body.TxnId);
        Assert.Equal("running", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal("A", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001' AND txn_kind = 'TrackIn'"));
    }

    [Fact]
    public async Task Rejects_when_hold_exists_with_code_HOLD()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: PlaceLotHold);
        var (http, body, _) = await Call(h, ApiHarness.Body());
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        Assert.Equal("REJECT", body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal("HOLD", reason.Code);
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        Assert.Equal("wait", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        // The rejection itself is stored: a retry must get the same refusal, not a fresh decision.
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
    }

    [Fact]
    public async Task Evaluates_all_conditions_not_first_failure()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await PlaceLotHold(c);
            await c.ExecuteAsync("UPDATE eqp.equipment_states SET status = 'unscheduled_down'");
        });
        var (_, body, _) = await Call(h, ApiHarness.Body(op: 20));
        Assert.Equal("REJECT", body.Decision);
        Assert.Equal(new[] { "EQUIPMENT_STATE", "HOLD", "STEP_MISMATCH" }, body.Reasons.Select(r => r.Code).Order().ToArray());
        Assert.All(body.Reasons, r => { Assert.NotEmpty(r.Target); Assert.NotEmpty(r.Observed); Assert.NotEmpty(r.Expected); });
    }

    [Fact]
    public async Task Same_txn_returns_identical_bytes()
    {
        await using var h = await ApiHarness.CreateAsync();
        var first = await Call(h, ApiHarness.Body());
        var second = await Call(h, ApiHarness.Body());
        Assert.Equal(first.bytes, second.bytes);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_txn_32_parallel_has_one_effect()
    {
        await using var h = await ApiHarness.CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Call(h, ApiHarness.Body())));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.http.StatusCode));
        Assert.Single(results.Select(r => Convert.ToHexString(r.bytes)).Distinct());
        Assert.Equal("ALLOW", results[0].body.Decision);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_txn_with_different_content_is_TXN_CONFLICT_and_changes_nothing()
    {
        await using var h = await ApiHarness.CreateAsync();
        await Call(h, ApiHarness.Body(lot: "L-001"));
        var (http, body, _) = await Call(h, ApiHarness.Body(lot: "L-002"));
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        Assert.Equal("REJECT", body.Decision);
        Assert.Equal("TXN_CONFLICT", Assert.Single(body.Reasons).Code);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
    }

    [Fact]
    public async Task Second_lot_on_a_busy_one_slot_equipment_is_rejected_by_EQUIPMENT_STATE()
    {
        await using var h = await ApiHarness.CreateAsync();
        await Call(h, ApiHarness.Body(lot: "L-001", seq: 1));
        var (_, body, _) = await Call(h, ApiHarness.Body(lot: "L-002", seq: 2));
        Assert.Equal("REJECT", body.Decision);
        Assert.Equal("EQUIPMENT_STATE", Assert.Single(body.Reasons).Code);
    }

    [Theory]
    [InlineData("""{"txnId":"STK-3:000001","equipmentCode":"STK-3","seq":1,"lotCode":"L-0\u0000","opId":10,"factoryTs":100}""", "lotCode")]
    [InlineData("{ not json", "JSON")]
    [InlineData("""{"txnId":"STK-3:1","equipmentCode":"STK-3","seq":1,"lotCode":"L-001","opId":10,"factoryTs":100}""", "STK-3:000001")]
    [InlineData("""{"txnId":"STK-3:000001","equipmentCode":"STK-3","seq":1,"lotCode":"","opId":10,"factoryTs":100}""", "lotCode")]
    [InlineData("""{"txnId":"STK-3:000001","equipmentCode":"STK-3","seq":1,"lotCode":"L-001","opId":10,"factoryTs":1700000000}""", "factoryTs")]
    [InlineData("""{"txnId":"NOPE-1:000001","equipmentCode":"NOPE-1","seq":1,"lotCode":"L-001","opId":10,"factoryTs":100}""", "NOPE-1")]
    public async Task Malformed_request_is_400_with_a_Korean_message_naming_the_fix(string body, string mention)
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(mention, text);
        Assert.Matches("[가-힣]", text);
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log"));
    }

    [Fact]
    public async Task Unreachable_database_is_503_so_the_gateway_retries()
    {
        await using var h = await ApiHarness.CreateAsync();
        await using var dead = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Plant", "Host=127.0.0.1;Port=1;Username=vgf_app;Database=x;Timeout=1"));
        var r = await dead.CreateClient().PostAsync("/api/v1/track-in", new StringContent(ApiHarness.Body(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
    }
}
