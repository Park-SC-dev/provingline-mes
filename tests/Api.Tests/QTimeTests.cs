using Microsoft.Extensions.Logging.Abstractions;
using Plant.Api.Quality;
using Plant.Mes.Quality;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// Task 8: the Q-time watch (J8, J29, B3). A lot waiting past its step's max_wait_s gets one Q-TIME Hold, numbered SYS-Hold-{target}-{op}-{factory_ts} (J37):
/// lot scope for a lot that waits, unit scope for a slurry batch whose tank transfer started the P03 clock (controller ruling on the new-lot path).
/// The Hold rule is the one Track-in uses (QTimeHold); the same number twice is one Hold, never a 500.
/// </summary>
public class QTimeTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    const string Holds = """
        SELECT h.scope_kind || '|' || coalesce(l.lot_code, u.unit_code) || '|' || h.status || '|' || h.placed_at || '|' || t.txn_id || '|' || h.placed_by || '|' || h.reason_code
        FROM qual.holds h LEFT JOIN wip.lots l USING (lot_id) LEFT JOIN wip.units u ON u.unit_id = h.unit_id JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no
        ORDER BY h.hold_id
        """;

    static QTimeWatch Watch(Line1 p) => new(p.App, NullLogger<QTimeWatch>.Instance);

    /// <summary>
    /// A tray lot through P12 on FILL-1 (in 100, out 110) and P13 pre-aging (in 120, out 130): it waits for P14, which line1-ci allows 2,592 s after the
    /// P12 Track-out (J38).
    /// </summary>
    static async Task<Line1> FilledAsync()
    {
        var p = await Line1.CreateAsync();
        await p.TrayLotAt("LOT-Q", "T-00001", 12, 24);
        await p.RunAsync("FILL-1", "LOT-Q", 12, 100, 24, declare: ["ML-ELECTROLYTE-01"], cells: Line1.Cells(12, Line1.All()));
        await p.RunAsync("AGE-PRE", "LOT-Q", 13, 120, 24, slot: 1);
        return p;
    }

    static Task Release(Line1 p, long at) => p.Exec("""
        WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
                   VALUES ('SYS-T-Release-' || @at, 'Release', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'REL-OK', @at) RETURNING txn_no)
        UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = @at, released_txn_no = (SELECT txn_no FROM t)
        WHERE status = 'active'
        """, new { at });

    [Fact]
    public async Task QTime_watch_holds_overdue_once()
    {
        await using var p = await FilledAsync();
        var watch = Watch(p);

        // exactly max_wait_s after the P12 Track-out is still inside the window: no Hold
        Assert.Equal(0, await watch.RunAsync(110 + 2592, Ct));
        Assert.Empty(await p.Rows<string>(Holds));
        // one second more: one Hold on the lot, numbered by lot, operation and the watch's factory second
        Assert.Equal(1, await watch.RunAsync(110 + 2593, Ct));
        Assert.Equal("lot|LOT-Q|active|2703|SYS-Hold-LOT-Q-14-2703|MES|Q-TIME", Assert.Single(await p.Rows<string>(Holds)));
        Assert.Equal("Hold|SYS|LOT-Q|system", await p.Sql<string>("SELECT txn_kind || '|' || source_kind || '|' || unit_ref || '|' || actor_role FROM audit.txn_log WHERE txn_id = 'SYS-Hold-LOT-Q-14-2703'"));
        // run again, at the same second and later, and from the lockstep clock: still one
        Assert.Equal(0, await watch.RunAsync(110 + 2593, Ct));
        Assert.Equal(0, await watch.RunAsync(5000, Ct));
        await ((IMesClock)p.Mes).TickAsync(6000, Ct);
        Assert.Single(await p.Rows<string>(Holds));
        // the Track-in sees it, and MAX_TIME adds no second Hold
        Assert.Equal(new[] { ReasonCodes.Hold, ReasonCodes.MaxTime }, (await p.InAsync("RACK-01", "LOT-Q", 14, 6100, slot: 1)).Reasons.Select(r => r.Code));
        Assert.Single(await p.Rows<string>(Holds));
    }

    /// <summary>
    /// P2 Task 8 (report item 17): pre-aging is at least 36 h, the P14 Track-in's minimum wait after the P12 Track-out (line 1 129,600 s). On line1-ci, which
    /// divides every wait by 100 (J38, ruling G14), that is 1,296 s: one second short is MIN_TIME, on the second it is let in.
    /// </summary>
    [Fact]
    public async Task Pre_aging_minimum_is_36_hours()
    {
        await using var p = await FilledAsync();
        var early = await p.InAsync("RACK-01", "LOT-Q", 14, 110 + 1295, slot: 1);
        var r = Assert.Single(early.Reasons);
        Assert.Equal((ReasonCodes.MinTime, "elapsed_s=1295;from_op=12", "elapsed_s>=1296"), (r.Code, r.Observed, r.Expected));
        await p.InOkAsync("RACK-01", "LOT-Q", 14, 110 + 1296, slot: 1);
    }

    [Fact]
    public async Task QTime_watch_holds_slurry_batch_at_unit_scope()
    {
        await using var p = await Line1.CreateAsync();
        // P01 into TANK-2: the tank transfer at 110 starts the P03 clock (line1-ci: at most 432 s)
        await p.RunAsync("MIX-C1", "LOT-BATCH-C-000001", 1, 100, NewLots.SlurryBatchKg, declare: ["ML-NCM-01", "ML-PVDF-01", "ML-NMP-01"], newUnit: "BATCH-C-000001",
            inputs: [new("ML-NCM-01", 1400), new("ML-PVDF-01", 50), new("ML-NMP-01", 1050)], toEquipment: "TANK-2");
        var watch = Watch(p);
        Assert.Equal(0, await watch.RunAsync(110 + 432, Ct));
        Assert.Equal(1, await watch.RunAsync(110 + 433, Ct));
        // the coater asks with the batch as a declared input and no lot yet, so the Hold is on the batch unit, where that Track-in looks
        Assert.Equal("unit|BATCH-C-000001|active|543|SYS-Hold-BATCH-C-000001-3-543|MES|Q-TIME", Assert.Single(await p.Rows<string>(Holds)));
        Assert.Equal(new[] { ReasonCodes.Hold, ReasonCodes.MaxTime }, (await p.InAsync("COAT-C1", "LOT-MR-C-000001", 3, 600, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"],
            newUnit: "MR-C-000001")).Reasons.Select(r => r.Code));
        Assert.Equal(0, await watch.RunAsync(700, Ct));
        Assert.Single(await p.Rows<string>(Holds));
    }

    /// <summary>P01 on MIX-C1 into TANK-2, in at, out (and tank transfer) at at + 10: slurry batch BATCH-C-{n:D6} waits for the coater, 432 s at most (line1-ci).</summary>
    static Task MixedAsync(Line1 p, int n, long at) =>
        p.RunAsync("MIX-C1", $"LOT-BATCH-C-{n:D6}", 1, at, NewLots.SlurryBatchKg, declare: ["ML-NCM-01", "ML-PVDF-01", "ML-NMP-01"], newUnit: $"BATCH-C-{n:D6}",
            inputs: [new("ML-NCM-01", 1400), new("ML-PVDF-01", 50), new("ML-NMP-01", 1050)], toEquipment: "TANK-2");

    /// <summary>A released Q-TIME Hold on the lot under the given number, placed at placedAt: what an earlier window or another step would have left.</summary>
    static Task ReleasedLotHold(Line1 p, string lot, string txnId, long placedAt) => p.Exec("""
        WITH t AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
                   VALUES (@txnId, 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', @lot, 'MES', 'system', 'Q-TIME', @placedAt) RETURNING txn_no),
             r AS (INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
                   VALUES (@txnId || '-REL', 'Release', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'REL-OK', @placedAt) RETURNING txn_no)
        INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
        SELECT 'quality', 'lot', (SELECT lot_id FROM wip.lots WHERE lot_code = @lot), 'Q-TIME', 'MES', @placedAt, t.txn_no FROM t;
        UPDATE qual.holds SET status = 'released', released_by = 'qa', released_role = 'quality', released_at = @placedAt,
               released_txn_no = (SELECT txn_no FROM audit.txn_log WHERE txn_id = @txnId || '-REL')
        WHERE placed_txn_no = (SELECT txn_no FROM audit.txn_log WHERE txn_id = @txnId);
        """, new { lot, txnId, placedAt });

    [Fact]
    public async Task QTime_watch_and_track_in_in_the_same_second_place_one_hold()
    {
        await using var p = await FilledAsync();
        var watch = Watch(p);
        const long X = 110 + 2593;

        // A MAX_TIME refusal holds the lot under SYS-Hold-LOT-Q-14-X and quality releases it. The watch at that second, the next one and long after: nothing.
        // The overdue episode has had its Q-TIME Hold; a release is a person's decision, and the watch never holds the same wait again (controller ruling, fix 1).
        Assert.Contains(ReasonCodes.MaxTime, (await p.InAsync("RACK-01", "LOT-Q", 14, X, slot: 1)).Reasons.Select(r => r.Code));
        await Release(p, X);
        Assert.Equal(0, await watch.RunAsync(X, Ct));
        Assert.Equal(0, await watch.RunAsync(X + 1, Ct));
        Assert.Equal(0, await watch.RunAsync(X + 10_000, Ct));
        Assert.Equal(new[] { $"lot|LOT-Q|released|{X}|SYS-Hold-LOT-Q-14-{X}|MES|Q-TIME" }, await p.Rows<string>(Holds));
        Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id LIKE 'SYS-Hold-LOT-Q-%'"));
        // the Track-in itself still blocks the lot (MAX_TIME), as before
        Assert.Contains(ReasonCodes.MaxTime, (await p.InAsync("RACK-01", "LOT-Q", 14, X + 10_100, slot: 1)).Reasons.Select(r => r.Code));

        // The batch path, five batches one after another: each overstays alone, and the watch and a P03 refusal meet in that very second. One Hold, never a 500.
        for (var n = 1; n <= 5; n++) await MixedAsync(p, n, 20_000 + 1000 * (n - 1));
        for (var n = 1; n <= 5; n++)
        {
            var y = 20_010 + 1000 * (n - 1) + 433;
            var trackIn = p.InAsync("COAT-C1", $"LOT-MR-C-{n:D6}", 3, y, inputs: [$"BATCH-C-{n:D6}", "ML-AL-FOIL-01"], newUnit: $"MR-C-{n:D6}");
            var watched = watch.RunAsync(y, Ct);
            await Task.WhenAll(trackIn, watched);
            Assert.Contains(ReasonCodes.MaxTime, (await trackIn).Reasons.Select(r => r.Code));
            Assert.Equal(1, await p.Sql<long>("""
                SELECT count(*) FROM qual.holds h JOIN wip.units u USING (unit_id) WHERE h.status = 'active' AND h.reason_code = 'Q-TIME' AND u.unit_code = @code
                """, new { code = $"BATCH-C-{n:D6}" }));
            Assert.Equal(1, await p.Sql<long>("SELECT count(*) FROM audit.txn_log WHERE txn_id = @id", new { id = $"SYS-Hold-BATCH-C-{n:D6}-3-{y}" }));
        }

        // The number is in the ledger already but its Hold is not visible to the watch's check (another transaction committed it in between):
        // the insert does nothing, the watch places no Hold and raises no error.
        await MixedAsync(p, 6, 30_000);
        await p.Exec("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, unit_ref, actor, actor_role, reason_code, factory_at)
            VALUES ('SYS-Hold-BATCH-C-000006-3-30443', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'BATCH-C-000006', 'MES', 'system', 'Q-TIME', 30443)
            """);
        Assert.Equal(0, await watch.RunAsync(30_443, Ct));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.holds h JOIN wip.units u USING (unit_id) WHERE u.unit_code = 'BATCH-C-000006'"));
    }

    [Fact]
    public async Task QTime_watch_never_holds_again_after_a_release()
    {
        await using var p = await FilledAsync(); // P12 Track-out at 110 opens the P14 window
        var watch = Watch(p);
        // Two released Q-TIME Holds that are not this episode's: one of an earlier P14 window (placed before the P12 Track-out that opened this one, as a
        // rework would leave it) and one of another step (P17). Neither stops the watch.
        await ReleasedLotHold(p, "LOT-Q", "SYS-Hold-LOT-Q-14-100", 100);
        await ReleasedLotHold(p, "LOT-Q", "SYS-Hold-LOT-Q-17-2000", 2000);
        Assert.Equal(1, await watch.RunAsync(2703, Ct));
        Assert.Equal("active|SYS-Hold-LOT-Q-14-2703", await p.Sql<string>(
            "SELECT h.status || '|' || t.txn_id FROM qual.holds h JOIN audit.txn_log t ON t.txn_no = h.placed_txn_no WHERE h.status = 'active'"));

        // Quality releases it: the lot still waits past its window, and the watch leaves it alone from then on
        await Release(p, 2750);
        foreach (var at in new long[] { 2751, 5000, 50_000 }) Assert.Equal(0, await watch.RunAsync(at, Ct));
        Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM qual.holds WHERE status = 'active'"));
        Assert.Equal(3, await p.Sql<long>("SELECT count(*) FROM qual.holds"));
    }

    [Fact]
    public async Task QTime_watch_skips_a_batch_being_coated()
    {
        await using var p = await Line1.CreateAsync();
        await MixedAsync(p, 1, 100); // tank transfer at 110; the coater must take it by 542
        // the coater takes the batch inside its window and coats for 3,000 s: the batch lot still waits at P02 (it is done at the P03 Track-out),
        // but the batch is a declared input of a running run, so it is not waiting any more
        await p.InOkAsync("COAT-C1", "LOT-MR-C-000001", 3, 300, inputs: ["BATCH-C-000001", "ML-AL-FOIL-01"], newUnit: "MR-C-000001");
        await p.StartOkAsync("COAT-C1", "LOT-MR-C-000001", 3, 301);
        var watch = Watch(p);
        foreach (var at in new long[] { 543, 1000, 3000 }) Assert.Equal(0, await watch.RunAsync(at, Ct));
        Assert.Empty(await p.Rows<string>(Holds));
        // the coat ends: the batch is used up, still nothing to hold
        await p.OutOkAsync(p.Out("COAT-C1", "LOT-MR-C-000001", 3, 3301, NewLots.MotherRollM, inputs: [new("BATCH-C-000001", 2500), new("ML-AL-FOIL-01", 3000)]));
        Assert.Equal(0, await watch.RunAsync(4000, Ct));
        Assert.Empty(await p.Rows<string>(Holds));

        var results = await p.Rows<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) ORDER BY invariant_id");
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "not checked"} violations"));
    }

    [Fact]
    public async Task QTime_watch_skips_a_lot_that_is_not_waiting()
    {
        await using var p = await FilledAsync();
        // the lot started P14 inside its window (1,296~2,592 s after P12's Track-out at 110) and is still on the rack long after: it is being worked, not waiting
        await p.InOkAsync("RACK-01", "LOT-Q", 14, 1500, slot: 1);
        Assert.Equal(0, await Watch(p).RunAsync(10_000, Ct));
        Assert.Empty(await p.Rows<string>(Holds));
    }

    [Fact]
    public async Task Live_watch_runs_on_the_largest_received_factory_ts()
    {
        await using var p = await FilledAsync();
        var service = new QTimeWatchService(Watch(p), new QTimeWatchOptions(TimeSpan.FromSeconds(10)), TimeProvider.System, NullLogger<QTimeWatchService>.Instance);
        // the largest factory_ts MES has received is the P13 Track-out at 130: nothing is overdue yet
        Assert.Equal(0, await service.RunOnceAsync(Ct));
        // another machine reports at 2,703 s: the live watch now judges at that time (J29) and holds the lot
        await p.ReportAsync("HIPOT-1", ReportKinds.AlarmRaised, "TRAY_JAM", 110 + 2593);
        Assert.Equal(1, await service.RunOnceAsync(Ct));
        Assert.Equal("lot|LOT-Q|active|2703|SYS-Hold-LOT-Q-14-2703|MES|Q-TIME", Assert.Single(await p.Rows<string>(Holds)));
    }
}
