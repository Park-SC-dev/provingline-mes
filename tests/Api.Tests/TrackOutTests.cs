using System.Net;
using System.Text.Json;
using Dapper;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>Track-out: stored-response idempotency, run-state transition, quantity rule, and the recovery-matrix rows that end in a refusal.</summary>
public class TrackOutTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(HttpStatusCode code, TxnResponse? body, byte[] bytes)> Out(ApiHarness h, string json)
    {
        var r = await h.PostOutAsync(json);
        var bytes = await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return (r.StatusCode, r.StatusCode == HttpStatusCode.OK ? JsonSerializer.Deserialize<TxnResponse>(bytes, Json) : null, bytes);
    }

    static async Task TrackIn(ApiHarness h, string lot = "L-001", long seq = 1, int op = 10)
    {
        var r = await h.PostAsync(ApiHarness.Body(lot: lot, seq: seq, op: op));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    static async Task Sql(ApiHarness h, string sql)
    {
        await using var c = await h.Db.OpenAsync();
        await c.ExecuteAsync(sql);
    }

    [Fact]
    public async Task Accepts_finishes_the_run_and_moves_the_lot_to_the_next_step()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Sql(h, "UPDATE wip.step_results SET run_state = 'R', started_at = 150");
        var (code, body, _) = await Out(h, ApiHarness.OutBody());
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("ACCEPT", body!.Decision);
        Assert.Empty(body.Reasons);
        Assert.Equal("STK-3:000002", body.TxnId);
        Assert.Equal("D", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(100, await h.Scalar<int>("SELECT qty_good FROM wip.step_results"));
        Assert.Equal(0, await h.Scalar<int>("SELECT qty_ng FROM wip.step_results"));
        Assert.Equal(200L, await h.Scalar<long>("SELECT track_out_at FROM wip.step_results"));
        Assert.Equal(1, await h.Scalar<int>("""
            SELECT count(*) FROM wip.step_results s JOIN audit.txn_log t ON t.txn_no = s.out_txn_no
            WHERE t.txn_id = 'STK-3:000002' AND t.txn_kind = 'TrackOut' AND t.seq = 2 AND t.actor_role = 'system' AND t.unit_ref = 'L-001'
            """));
        Assert.Equal("wait", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(2, await h.Scalar<int>("SELECT step_no FROM wip.lots WHERE lot_code = 'L-001'"));
    }

    [Fact]
    public async Task Rec_A_F_run_in_A_goes_through_R_to_D_and_leaves_the_unknown_start_empty()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        Assert.Equal("ACCEPT", (await Out(h, ApiHarness.OutBody())).body!.Decision);
        Assert.Equal("D", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        // No start event exists on the wire yet, so the column stays empty rather than holding an invented time.
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results WHERE started_at IS NULL AND start_txn_no IS NULL"));
    }

    [Fact]
    public async Task Partial_ng_carries_the_good_quantity_forward()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        Assert.Equal("ACCEPT", (await Out(h, ApiHarness.OutBody(good: 90, bad: 10))).body!.Decision);
        Assert.Equal(90, await h.Scalar<int>("SELECT qty FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(10, await h.Scalar<int>("SELECT qty_ng FROM wip.step_results"));
    }

    [Fact]
    public async Task All_ng_closes_the_lot_instead_of_waiting_with_nothing()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        Assert.Equal("ACCEPT", (await Out(h, ApiHarness.OutBody(good: 0, bad: 100))).body!.Decision);
        Assert.Equal("closed", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(200L, await h.Scalar<long>("SELECT closed_at FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(0, await h.Scalar<int>("SELECT qty FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT step_no FROM wip.lots WHERE lot_code = 'L-001'"));
    }

    [Fact]
    public async Task Last_route_step_finishes_the_lot()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync("UPDATE wip.lots SET step_no = 2 WHERE lot_code = 'L-001'"));
        await TrackIn(h, op: 20);
        Assert.Equal("ACCEPT", (await Out(h, ApiHarness.OutBody(op: 20))).body!.Decision);
        Assert.Equal("done", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(200L, await h.Scalar<long>("SELECT closed_at FROM wip.lots WHERE lot_code = 'L-001'"));
    }

    [Fact]
    public async Task Track_out_frees_the_slot_for_the_next_lot()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Out(h, ApiHarness.OutBody());
        await TrackIn(h, lot: "L-002", seq: 3);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results s JOIN wip.lots l USING (lot_id) WHERE l.lot_code = 'L-002' AND s.run_state = 'A'"));
    }

    [Theory]
    [InlineData(99, 0)]
    [InlineData(100, 1)]
    [InlineData(0, 0)]
    public async Task Quantity_rule_input_is_good_plus_bad_or_the_transaction_is_refused(int good, int bad)
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var first = await Out(h, ApiHarness.OutBody(good: good, bad: bad));
        Assert.Equal(HttpStatusCode.OK, first.code);
        Assert.Equal("REJECT", first.body!.Decision);
        var reason = Assert.Single(first.body.Reasons);
        Assert.Equal("QTY_MISMATCH", reason.Code);
        Assert.Equal("lot:L-001", reason.Target);
        Assert.Equal($"qty_good={good};qty_bad={bad}", reason.Observed);
        Assert.Equal("qty_in=100", reason.Expected);
        // Nothing moved, and the refusal is stored like an ALLOW or REJECT of Track-in.
        Assert.Equal("A", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal("running", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002' AND txn_kind = 'TrackOut'"));
        var replay = await Out(h, ApiHarness.OutBody(good: good, bad: bad));
        Assert.Equal(first.bytes, replay.bytes);
    }

    [Fact]
    public async Task Same_txn_returns_identical_bytes_even_after_the_lot_moved_on()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var first = await Out(h, ApiHarness.OutBody());
        var again = await Out(h, ApiHarness.OutBody());
        Assert.Equal(first.bytes, again.bytes);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
        Assert.Equal(2, await h.Scalar<int>("SELECT step_no FROM wip.lots WHERE lot_code = 'L-001'")); // not advanced twice
    }

    [Fact]
    public async Task Same_txn_32_parallel_has_one_effect()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Out(h, ApiHarness.OutBody())));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.code));
        Assert.Single(results.Select(r => Convert.ToHexString(r.bytes)).Distinct());
        Assert.Equal("ACCEPT", results[0].body!.Decision);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results WHERE run_state = 'D'"));
        Assert.Equal(2, await h.Scalar<int>("SELECT step_no FROM wip.lots WHERE lot_code = 'L-001'"));
    }

    [Fact]
    public async Task Same_txn_with_different_content_is_TXN_CONFLICT_and_changes_nothing()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Out(h, ApiHarness.OutBody());
        var (code, body, _) = await Out(h, ApiHarness.OutBody(good: 90, bad: 10));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("REJECT", body!.Decision);
        Assert.Equal("TXN_CONFLICT", Assert.Single(body.Reasons).Code);
        Assert.Equal(100, await h.Scalar<int>("SELECT qty_good FROM wip.step_results"));
    }

    [Fact]
    public async Task A_track_in_number_reused_for_a_track_out_is_TXN_CONFLICT()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h, seq: 1);
        var body = (await Out(h, ApiHarness.OutBody(seq: 1))).body!;
        Assert.Equal("TXN_CONFLICT", Assert.Single(body.Reasons).Code);
        Assert.Equal("A", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task Rec_W_F_no_run_is_refused_and_stored()
    {
        await using var h = await ApiHarness.CreateAsync();
        var body = (await Out(h, ApiHarness.OutBody())).body!;
        Assert.Equal("REJECT", body.Decision);
        var reason = Assert.Single(body.Reasons);
        Assert.Equal("NO_ACTIVE_RUN", reason.Code);
        Assert.Equal("run_state=none", reason.Observed);
        Assert.Equal("run_state=A|R", reason.Expected);
        Assert.Equal("wait", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
    }

    [Fact]
    public async Task Rec_X_F_track_out_after_abort_is_refused()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Sql(h, "UPDATE wip.step_results SET run_state = 'X', track_out_at = 150, qty_good = 0, qty_ng = 0, qty_abort = 100");
        await Sql(h, "UPDATE wip.lots SET status = 'wait'");
        var reason = Assert.Single((await Out(h, ApiHarness.OutBody())).body!.Reasons);
        Assert.Equal("NO_ACTIVE_RUN", reason.Code);
        Assert.Equal("run_state=X", reason.Observed);
    }

    [Fact]
    public async Task A_second_track_out_with_a_new_number_is_refused()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Out(h, ApiHarness.OutBody());
        var reason = Assert.Single((await Out(h, ApiHarness.OutBody(seq: 3))).body!.Reasons);
        Assert.Equal("NO_ACTIVE_RUN", reason.Code);
        Assert.Equal("run_state=D", reason.Observed);
    }

    [Fact]
    public async Task Unknown_lot_is_NO_LOT_and_is_stored()
    {
        await using var h = await ApiHarness.CreateAsync();
        var body = (await Out(h, ApiHarness.OutBody(lot: "NOPE"))).body!;
        Assert.Equal("NO_LOT", Assert.Single(body.Reasons).Code);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
    }

    [Fact]
    public async Task A_run_on_other_equipment_is_not_finished_by_this_equipment()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync("""
            INSERT INTO mdm.equipment (equipment_code, equipment_type) VALUES ('STK-9', 'single');
            INSERT INTO eqp.equipment_states (equipment_id, status, since_at) SELECT equipment_id, 'standby', 0 FROM mdm.equipment WHERE equipment_code = 'STK-9';
            """));
        await TrackIn(h);
        var reason = Assert.Single((await Out(h, ApiHarness.OutBody(eq: "STK-9", seq: 1))).body!.Reasons);
        Assert.Equal("NO_ACTIVE_RUN", reason.Code);
        Assert.Equal("A", await h.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task All_independent_failures_are_reported_together()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        var body = (await Out(h, ApiHarness.OutBody(op: 20, good: 1, ts: 50))).body!;
        Assert.Equal(new[] { "QTY_MISMATCH", "STEP_MISMATCH", "TIME_ORDER" }, body.Reasons.Select(r => r.Code).Order().ToArray());
        Assert.All(body.Reasons, r => { Assert.NotEmpty(r.Target); Assert.NotEmpty(r.Observed); Assert.NotEmpty(r.Expected); });
        Assert.All(body.Reasons, r => Assert.DoesNotMatch("[가-힣]", r.Observed + r.Expected));
    }

    [Fact]
    public async Task Track_in_replay_after_track_out_is_revoked_by_the_track_out_number()
    {
        await using var h = await ApiHarness.CreateAsync();
        await TrackIn(h);
        await Out(h, ApiHarness.OutBody());
        var r = await h.PostAsync(ApiHarness.Body());
        var body = JsonSerializer.Deserialize<TrackInResponse>(await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken), Json)!;
        Assert.True(body.Revoked);
        Assert.Equal("STK-3:000002", body.RevokedBy);
    }

    [Theory]
    [InlineData("{ not json", "JSON")]
    [InlineData("""{"txnId":"STK-3:2","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"qtyGood":1,"qtyBad":0,"factoryTs":100}""", "STK-3:000002")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"","opId":10,"qtyGood":1,"qtyBad":0,"factoryTs":100}""", "lotCode")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-0\u0000","opId":10,"qtyGood":1,"qtyBad":0,"factoryTs":100}""", "lotCode")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"qtyGood":-1,"qtyBad":0,"factoryTs":100}""", "qtyGood")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"qtyGood":1,"qtyBad":-1,"factoryTs":100}""", "qtyBad")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":0,"qtyGood":1,"qtyBad":0,"factoryTs":100}""", "opId")]
    [InlineData("""{"txnId":"STK-3:000002","equipmentCode":"STK-3","seq":2,"lotCode":"L-001","opId":10,"qtyGood":1,"qtyBad":0,"factoryTs":1700000000}""", "factoryTs")]
    [InlineData("""{"txnId":"NOPE-1:000002","equipmentCode":"NOPE-1","seq":2,"lotCode":"L-001","opId":10,"qtyGood":1,"qtyBad":0,"factoryTs":100}""", "NOPE-1")]
    public async Task Malformed_request_is_400_with_a_Korean_message_naming_the_fix(string body, string mention)
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostOutAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(mention, text);
        Assert.Matches("[가-힣]", text);
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log"));
    }

    [Fact]
    public async Task Unreachable_database_is_503_so_the_gateway_retries()
    {
        await using var dead = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Plant", "Host=127.0.0.1;Port=1;Username=vgf_app;Database=x;Timeout=1"));
        var r = await dead.CreateClient().PostAsync("/api/v1/track-out", new StringContent(ApiHarness.OutBody(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.True(r.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Lock_timeout_exhausts_the_retries_and_answers_503_then_succeeds_once_free()
    {
        await using var h = await ApiHarness.CreateAsync(connectionExtra: ";Options=-c lock_timeout=200");
        await TrackIn(h);
        await using var blocker = await h.Db.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.ExecuteAsync("SELECT 1 FROM wip.lots WHERE lot_code = 'L-001' FOR UPDATE", transaction: tx);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Out(h, ApiHarness.OutBody())).code);
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000002'"));
        await tx.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ACCEPT", (await Out(h, ApiHarness.OutBody())).body!.Decision);
    }
}
