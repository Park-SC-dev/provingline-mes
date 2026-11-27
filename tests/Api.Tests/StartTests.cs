using System.Net;
using System.Text.Json;
using Dapper;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>Start event: recovery-matrix section 3 step 5-7. The equipment's own number, stored-response idempotency, run A to R.</summary>
public class StartTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(HttpStatusCode code, TxnResponse? body, byte[] bytes)> Start(ApiHarness h, string json)
    {
        var r = await h.PostStartAsync(json);
        var bytes = await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return (r.StatusCode, r.StatusCode == HttpStatusCode.OK ? JsonSerializer.Deserialize<TxnResponse>(bytes, Json) : null, bytes);
    }

    static async Task TrackIn(ApiHarness h, string lot = "L-001", long seq = 1)
    {
        var r = await h.PostAsync(ApiHarness.Body(lot: lot, seq: seq));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    static async Task Sql(ApiHarness h, string sql)
    {
        await using var c = await h.Db.OpenAsync();
        await c.ExecuteAsync(sql);
    }

    [Fact]
    public async Task Moves_the_run_from_A_to_R_with_the_equipment_time_and_its_own_ledger_row()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var (code, body, _) = await Start(h, ApiHarness.StartBody(ts: 150));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("ACCEPT", body!.Decision);
        Assert.Empty(body.Reasons);
        Assert.Equal("STK-3:000002", body.TxnId);
        Assert.Equal("R", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(150L, await h.Scalar<long>("SELECT started_at FROM wip.step_results"));
        Assert.Equal(1, await h.Scalar<int>("""
            SELECT count(*) FROM wip.step_results s JOIN audit.txn_log t ON t.txn_no = s.start_txn_no
            WHERE t.txn_id = 'STK-3:000002' AND t.txn_kind = 'Start' AND t.seq = 2 AND t.factory_at = 150 AND t.actor_role = 'system' AND t.unit_ref = 'L-001'
            """));
        Assert.Equal("running", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
    }

    [Fact]
    public async Task Track_in_replay_after_start_is_ALREADY_RUNNING()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Start(h, ApiHarness.StartBody());
        var r = await h.PostAsync(ApiHarness.Body());
        var body = JsonSerializer.Deserialize<TrackInResponse>(await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken), Json)!;
        Assert.Equal("REJECT", body.Decision);
        Assert.Equal("ALREADY_RUNNING", Assert.Single(body.Reasons).Code);
    }

    [Fact]
    public async Task Track_out_after_start_keeps_the_start_time()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Start(h, ApiHarness.StartBody(ts: 150));
        var r = await h.PostOutAsync(ApiHarness.OutBody(seq: 3, ts: 300));
        Assert.Contains("ACCEPT", await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("D", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(150L, await h.Scalar<long>("SELECT started_at FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_txn_returns_identical_bytes_and_one_effect()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var first = await Start(h, ApiHarness.StartBody());
        var again = await Start(h, ApiHarness.StartBody());
        Assert.Equal(first.bytes, again.bytes);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Start'"));
    }

    [Fact]
    public async Task Replay_after_the_run_ended_is_still_the_stored_accept()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var first = await Start(h, ApiHarness.StartBody());
        await h.PostOutAsync(ApiHarness.OutBody(seq: 3));
        Assert.Equal(first.bytes, (await Start(h, ApiHarness.StartBody())).bytes);
    }

    [Fact]
    public async Task Same_txn_32_parallel_has_one_effect()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Start(h, ApiHarness.StartBody())));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.code));
        Assert.Single(results.Select(r => Convert.ToHexString(r.bytes)).Distinct());
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
        Assert.Equal("R", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_txn_with_different_content_is_TXN_CONFLICT_and_changes_nothing()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Start(h, ApiHarness.StartBody(ts: 150));
        var body = (await Start(h, ApiHarness.StartBody(ts: 160))).body!;
        Assert.Equal("REJECT", body.Decision);
        Assert.Equal("TXN_CONFLICT", Assert.Single(body.Reasons).Code);
        Assert.Equal(150L, await h.Scalar<long>("SELECT started_at FROM wip.step_results"));
    }

    [Fact]
    public async Task Rec_W_P_start_without_a_grant_is_refused_and_stored()
    {
        await using var h = await ApiHarness.CreateAsync();
        var body = (await Start(h, ApiHarness.StartBody())).body!;
        Assert.Equal("REJECT", body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal("NO_GRANTED_RUN", reason.Code);
        Assert.Equal("run_state=none", reason.Observed);
        Assert.Equal("run_state=A", reason.Expected);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
    }

    [Fact]
    public async Task A_second_start_with_a_new_number_is_refused_and_the_first_time_stays()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Start(h, ApiHarness.StartBody(ts: 150));
        var reason = Assert.Single((await Start(h, ApiHarness.StartBody(seq: 3, ts: 170))).body!.Reasons);
        Assert.Equal("NO_GRANTED_RUN", reason.Code);
        Assert.Equal("run_state=R", reason.Observed);
        Assert.Equal(150L, await h.Scalar<long>("SELECT started_at FROM wip.step_results"));
    }

    [Fact]
    public async Task Rec_X_P_start_after_abort_is_refused()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Sql(h, "UPDATE wip.step_results SET run_state = 'X', track_out_at = 150, qty_good = 0, qty_ng = 0, qty_abort = 100");
        await Sql(h, "UPDATE wip.lots SET status = 'wait'");
        Assert.Equal("run_state=X", Assert.Single((await Start(h, ApiHarness.StartBody())).body!.Reasons).Observed);
    }

    [Fact]
    public async Task Rec_D_P_start_after_track_out_is_refused()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await h.PostOutAsync(ApiHarness.OutBody(seq: 3));
        var reason = Assert.Single((await Start(h, ApiHarness.StartBody(seq: 4))).body!.Reasons);
        Assert.Equal("NO_GRANTED_RUN", reason.Code);
        Assert.Equal("run_state=D", reason.Observed);
    }

    [Fact]
    public async Task Unknown_lot_is_NO_LOT_and_is_stored()
    {
        await using var h = await ApiHarness.CreateAsync();
        Assert.Equal("NO_LOT", Assert.Single((await Start(h, ApiHarness.StartBody(lot: "NOPE"))).body!.Reasons).Code);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
    }

    [Fact]
    public async Task All_independent_failures_are_reported_together()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var body = (await Start(h, ApiHarness.StartBody(op: 20, ts: 50))).body!;
        Assert.Equal(new[] { "STEP_MISMATCH", "TIME_ORDER" }, body.Reasons.Select(r => r.Code).Order().ToArray());
        Assert.Equal("A", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Theory]
    [InlineData("{ not json", "JSON")]
    [InlineData("""{"txnId":"STK-3:2","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"factoryTs":100}""", "STK-3:000002")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"","opId":10,"factoryTs":100}""", "lotCode")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"factoryTs":1700000000}""", "factoryTs")]
    [InlineData("""{"txnId":"NOPE-1:000002","equipmentCode":"NOPE-1","seq":2,"lotCode":"L-001","opId":10,"factoryTs":100}""", "NOPE-1")]
    public async Task Malformed_request_is_400_with_a_Korean_message_naming_the_fix(string body, string mention)
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostStartAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(mention, text);
        Assert.Matches("[가-힣]", text);
    }

    [Fact]
    public async Task Lock_timeout_exhausts_the_retries_and_answers_503_then_succeeds_once_free()
    {
        await using var h = await ApiHarness.CreateAsync(connectionExtra: ";Options=-c lock_timeout=200");
        await TrackIn(h);
        await using var blocker = await h.Db.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.ExecuteAsync("SELECT 1 FROM wip.lots WHERE lot_code = 'L-001' FOR UPDATE", transaction: tx);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Start(h, ApiHarness.StartBody())).code);
        await tx.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ACCEPT", (await Start(h, ApiHarness.StartBody())).body!.Decision);
    }
}
