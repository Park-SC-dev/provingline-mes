using System.Net;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>Replay by run state (recovery-matrix 4), concurrency shapes, retry paths, and the negative control.</summary>
public class TrackInReplayTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(HttpStatusCode code, TrackInResponse? body, byte[] bytes)> Call(ApiHarness h, string json)
    {
        var r = await h.PostAsync(json);
        var bytes = await r.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        return (r.StatusCode, r.StatusCode == HttpStatusCode.OK ? JsonSerializer.Deserialize<TrackInResponse>(bytes, Json) : null, bytes);
    }

    static Task Sql(ApiHarness h, string sql) => h.Db.OpenAsync().ContinueWith(async t => { await using var c = t.Result; await c.ExecuteAsync(sql); }).Unwrap();

    const string StartRun = "UPDATE wip.step_results SET run_state = 'R', started_at = 100";
    const string FinishRun = "UPDATE wip.step_results SET run_state = 'D', track_out_at = 200, qty_good = 100, qty_ng = 0";
    const string AbortRun = "UPDATE wip.step_results SET run_state = 'X', track_out_at = 200, qty_good = 0, qty_ng = 0, qty_abort = 100";
    const string LedgerOut = "INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at) VALUES ('SYS:out1', 'TrackOut', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'sim', 'system', 0)";
    const string LinkOut = "UPDATE wip.step_results SET out_txn_no = (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:out1')";
    const string PlaceHold = """
        INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
        VALUES ('SYS:hold1', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'Q1', 0);
        """;

    // ---- replay rows ----

    [Fact]
    public async Task Rec_A_Q_replay_returns_stored_bytes()
    {
        await using var h = await ApiHarness.CreateAsync();
        var first = await Call(h, ApiHarness.Body());
        var again = await Call(h, ApiHarness.Body());
        Assert.Equal(first.bytes, again.bytes);
        Assert.Null(again.body!.Revoked);
    }

    [Fact]
    public async Task Rec_R_Q_replay_is_ALREADY_RUNNING_not_the_stored_ALLOW()
    {
        await using var h = await ApiHarness.CreateAsync();
        Assert.Equal("ALLOW", (await Call(h, ApiHarness.Body())).body!.Decision);
        await Sql(h, StartRun);
        var again = await Call(h, ApiHarness.Body());
        Assert.Equal("REJECT", again.body!.Decision);
        Assert.Equal("ALREADY_RUNNING", Assert.Single(again.body.Reasons).Code);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackIn'"));
    }

    [Fact]
    public async Task Rec_D_Q_same_number_is_revoked_and_new_number_is_STEP_MISMATCH()
    {
        await using var h = await ApiHarness.CreateAsync();
        var first = await Call(h, ApiHarness.Body());
        await Sql(h, StartRun);
        await Sql(h, LedgerOut);
        await Sql(h, FinishRun + ", out_txn_no = (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:out1')");
        await Sql(h, "UPDATE wip.lots SET status = 'wait', step_no = 2"); // Track-out moves the lot on
        var same = await Call(h, ApiHarness.Body());
        Assert.True(same.body!.Revoked);
        Assert.Equal("SYS:out1", same.body.RevokedBy);
        Assert.Equal("ALLOW", same.body.Decision); // stored answer plus revoked, per recovery-matrix 3
        var fresh = await Call(h, ApiHarness.Body(seq: 2));
        Assert.Equal("REJECT", fresh.body!.Decision);
        Assert.Contains(fresh.body.Reasons, r => r.Code == "STEP_MISMATCH");
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        _ = first;
    }

    [Fact]
    public async Task Rec_X_Q_same_number_is_revoked()
    {
        await using var h = await ApiHarness.CreateAsync();
        await Call(h, ApiHarness.Body());
        await Sql(h, AbortRun);
        await Sql(h, "UPDATE wip.lots SET status = 'wait'");
        var same = await Call(h, ApiHarness.Body());
        Assert.True(same.body!.Revoked);
        Assert.Null(same.body.RevokedBy);
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
    }

    [Fact]
    public async Task Refusal_replay_after_the_hold_is_released_is_still_the_same_refusal()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync(PlaceHold + """
            INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'lot', lot_id, 'Q1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM wip.lots WHERE lot_code = 'L-001';
            """));
        var first = await Call(h, ApiHarness.Body());
        Assert.Equal("HOLD", Assert.Single(first.body!.Reasons).Code);
        await Sql(h, "UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = 10, released_txn_no = placed_txn_no");
        var replay = await Call(h, ApiHarness.Body());
        Assert.Equal(first.bytes, replay.bytes);
        Assert.Equal("ALLOW", (await Call(h, ApiHarness.Body(seq: 2))).body!.Decision); // a new number is judged fresh
    }

    // ---- reasons ----

    [Fact]
    public async Task Equipment_hold_names_the_equipment_as_target()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync(PlaceHold + """
            INSERT INTO qual.holds (hold_kind, scope_kind, equipment_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'equipment', 'equipment', equipment_id, 'E1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM mdm.equipment;
            """));
        var reason = Assert.Single((await Call(h, ApiHarness.Body())).body!.Reasons);
        Assert.Equal("EQP_HOLD", reason.Code);
        Assert.Equal("equipment:STK-3", reason.Target);
        Assert.Contains("scope=equipment", reason.Observed);
    }

    [Fact]
    public async Task Unknown_lot_is_NO_LOT_and_conditions_still_report_independently()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync("UPDATE eqp.equipment_states SET status = 'scheduled_down'"));
        var body = (await Call(h, ApiHarness.Body(lot: "NOPE"))).body!;
        Assert.Equal(new[] { "EQUIPMENT_STATE", "NO_LOT" }, body.Reasons.Select(r => r.Code).Order().ToArray());
    }

    [Fact]
    public async Task One_condition_reports_every_independent_failure()
    {
        // Running lot at a different op, on equipment that is down and whose only slot is busy by another lot.
        await using var h = await ApiHarness.CreateAsync(beforeStart: async c =>
        {
            await c.ExecuteAsync("""
                INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, factory_at)
                VALUES ('SYS:seed', 'LotStart', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'sim', 'system', 0);
                INSERT INTO wip.step_results (lot_id, op_id, equipment_id, recipe_id, track_in_at, qty_in, in_txn_no)
                  SELECT l.lot_id, 10, e.equipment_id, (SELECT recipe_id FROM mdm.recipes WHERE recipe_code = 'R-10'), 0, 50, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:seed') FROM wip.lots l, mdm.equipment e WHERE l.lot_code = 'L-002';
                UPDATE wip.lots SET status = 'running' WHERE lot_code = 'L-001';
                UPDATE eqp.equipment_states SET status = 'unscheduled_down';
                """);
        });
        var body = (await Call(h, ApiHarness.Body(op: 20))).body!;
        Assert.Equal(new[] { "ALREADY_RUNNING", "EQUIPMENT_STATE", "EQUIPMENT_STATE", "STEP_MISMATCH" }, body.Reasons.Select(r => r.Code).Order().ToArray());
        Assert.All(body.Reasons, r => Assert.DoesNotMatch("[가-힣]", r.Observed + r.Expected));
    }

    [Fact]
    public async Task Ledger_row_is_written_as_system_role()
    {
        await using var h = await ApiHarness.CreateAsync();
        await Call(h, ApiHarness.Body());
        Assert.Equal("system", await h.Scalar<string>("SELECT actor_role FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
    }

    // ---- concurrency ----

    [Fact]
    public async Task Different_numbers_for_one_lot_start_it_once()
    {
        await using var h = await ApiHarness.CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(1, 16).Select(i => Call(h, ApiHarness.Body(seq: i))));
        Assert.Equal(1, results.Count(r => r.body!.Decision == "ALLOW"));
        Assert.All(results.Where(r => r.body!.Decision == "REJECT"), r => Assert.Contains(r.body!.Reasons, x => x.Code == "ALREADY_RUNNING"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        Assert.Equal(16, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackIn'"));
    }

    [Fact]
    public async Task Slot_race_across_lots_lets_one_in_and_rejects_the_rest_by_EQUIPMENT_STATE()
    {
        await using var h = await ApiHarness.CreateAsync(beforeStart: c => c.ExecuteAsync("""
            INSERT INTO wip.units (unit_code, unit_rank, born_at) SELECT 'U-M-' || g, 2, 0 FROM generate_series(1, 10) g;
            INSERT INTO wip.lots (lot_code, lot_kind, product_id, route_id, step_no, initial_qty, qty, opened_at, unit_id)
            SELECT 'M-' || g, 'batch', 1, 1, 1, 10, 10, 0, (SELECT unit_id FROM wip.units WHERE unit_code = 'U-M-' || g) FROM generate_series(1, 10) g
            """));
        var lots = new[] { "L-001", "L-002" }.Concat(Enumerable.Range(1, 10).Select(g => $"M-{g}")).ToArray();
        var results = await Task.WhenAll(lots.Select((l, i) => Call(h, ApiHarness.Body(lot: l, seq: i + 1))));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.code));
        Assert.Equal(1, results.Count(r => r.body!.Decision == "ALLOW"));
        Assert.All(results.Where(r => r.body!.Decision == "REJECT"), r => Assert.Contains(r.body!.Reasons, x => x.Code == "EQUIPMENT_STATE"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM wip.lots WHERE status = 'running'"));
    }

    /// <summary>Injected after the inputs are gathered: they show no Hold, but a Hold commits from another connection first.
    /// The step_results insert then hits the DB trigger (VG001); the service must roll back and re-decide.</summary>
    sealed class HoldSneaksInAfterEvaluation(string connection) : ITrackInProbe
    {
        int fired;
        public async Task AfterCollectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                await using var c = new NpgsqlConnection(connection);
                await c.OpenAsync(ct);
                await c.ExecuteAsync(PlaceHold + """
                    INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
                    SELECT 'quality', 'lot', lot_id, 'Q1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM wip.lots WHERE lot_code = 'L-001';
                    """);
            }
        }
    }

    [Fact]
    public async Task VG001_from_the_hold_trigger_rolls_back_and_the_retry_rejects_with_HOLD()
    {
        await using var db = await TestDb.CreateAsync();
        await using var h = await ApiHarness.CreateAsync(db, services: s => s.AddSingleton<ITrackInProbe>(new HoldSneaksInAfterEvaluation(db.ConnectionString)));
        var r = await Call(h, ApiHarness.Body());
        Assert.Equal("REJECT", r.body!.Decision);
        Assert.Equal("HOLD", Assert.Single(r.body.Reasons).Code);
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM wip.step_results"));
        Assert.Equal("wait", await h.Scalar<string>("SELECT status FROM wip.lots WHERE lot_code = 'L-001'"));
        Assert.Equal(1, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'")); // the rolled-back attempt left no row
    }

    [Fact]
    public async Task Lock_timeout_exhausts_the_retries_and_answers_503_then_succeeds_once_free()
    {
        await using var h = await ApiHarness.CreateAsync(connectionExtra: ";Options=-c lock_timeout=200");
        await using var blocker = await h.Db.OpenAsync();
        await using var tx = await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.ExecuteAsync("SELECT 1 FROM wip.lots WHERE lot_code = 'L-001' FOR UPDATE", transaction: tx);
        var started = DateTime.UtcNow;
        var blocked = await Call(h, ApiHarness.Body());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.code);
        Assert.True(DateTime.UtcNow - started > TimeSpan.FromMilliseconds(4 * 200 - 50), "재시도 4번(처음 + 3번)을 모두 시도해야 합니다");
        Assert.Equal(0, await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'"));
        await tx.RollbackAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ALLOW", (await Call(h, ApiHarness.Body())).body!.Decision);
    }

    sealed class BrokenSql : ITrackInProbe
    {
        public async Task AfterCollectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct) =>
            await conn.ExecuteAsync(new CommandDefinition("SELECT 1/0", transaction: tx, cancellationToken: ct));
    }

    [Fact]
    public async Task Unexpected_SQL_error_is_500_not_a_retryable_503()
    {
        await using var h = await ApiHarness.CreateAsync(services: s => s.AddSingleton<ITrackInProbe>(new BrokenSql()));
        var r = await h.PostAsync(ApiHarness.Body());
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
    }

    // ---- negative control ----

    /// <summary>Makes two requests overlap on purpose: each waits (once) until the other has also finished evaluating, before either writes.</summary>
    sealed class Rendezvous : ITrackInProbe
    {
        readonly Barrier barrier = new(2);
        int arrivals;
        public Task AfterCollectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct)
        {
            if (Interlocked.Increment(ref arrivals) <= 2) barrier.SignalAndWait(TimeSpan.FromSeconds(5));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Without_unique_index_parallel_creates_duplicates()
    {
        // The lot lock plus the ledger re-read serialize requests for one lot, so UNIQUE is the last line of defence
        // for the race no lot lock covers: one txn_id arriving for two different lots at the same moment.
        // With the constraint exactly one ledger row survives; drop it on a temporary DB and the very same overlap writes two.
        static async Task<int> Rows(bool dropConstraint)
        {
            await using var db = await TestDb.CreateAsync();
            if (dropConstraint)
                await using (var c = await db.OpenAsync())
                    await c.ExecuteAsync("ALTER TABLE audit.txn_log DROP CONSTRAINT uq_txn_log_txn_id; DROP INDEX audit.uq_txn_log_equipment_seq;");
            await using var h = await ApiHarness.CreateAsync(db,
                beforeStart: c => c.ExecuteAsync("UPDATE wip.lots SET step_no = 2 WHERE lot_code = 'L-002'"), // L-002 gets refused, so only the ledger races, not the one slot
                services: s => s.AddSingleton<ITrackInProbe>(new Rendezvous()));
            await Task.WhenAll(h.PostAsync(ApiHarness.Body(lot: "L-001")), h.PostAsync(ApiHarness.Body(lot: "L-002")));
            return await h.Scalar<int>("SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-3:000001'");
        }
        Assert.Equal(1, await Rows(dropConstraint: false));
        Assert.True(await Rows(dropConstraint: true) > 1, "제약을 뺐는데도 중복이 생기지 않았습니다. 병렬 시험이 제약을 검증하지 못합니다");
    }
}
