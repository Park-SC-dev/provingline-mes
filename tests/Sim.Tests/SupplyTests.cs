using System.Text.Json.Nodes;
using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>
/// WMS plan Task 3 (D1-D3, D5, D10): the supplier's trucks and the incoming-inspection lab as the sim does them. The schedule is a pure function of the config
/// (Contracts Supply), shared with the live dock service; the sim's own stock gets a lot only when the lab passes it; and on the real MES rules with WMS a
/// lockstep run of line 1 receives, inspects and issues without one material refusal.
/// </summary>
public class SupplyTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly SupplyConfig Plan = Supply.Load(LineConfig.PathFor("line1")) ?? throw new InvalidOperationException("config/line1.json has no supply block");

    [Fact]
    public void Only_line1_has_a_supply_block()
    {
        Assert.NotNull(Supply.Load(LineConfig.PathFor("line1")));
        Assert.Null(Supply.Load(LineConfig.PathFor("line1-ci")));
        Assert.Null(Supply.Load(LineConfig.PathFor("stacker-only")));
        Assert.Equal((6, 7, 1.05, 340.0, 14_400, 10), (Plan.DeliveryHourOfDay, Plan.CoverDays, Plan.Margin, Plan.PlanCellsPerHour, Plan.IqcS, Plan.IqcFailPerMille));
    }

    /// <summary>The truck is at 06:00 on the factory clock: factory second 0 is 07:00, so the first truck is 23 h in.</summary>
    [Fact]
    public void Trucks_come_daily_at_six_and_the_asn_a_day_before()
    {
        Assert.Equal(82_800, Supply.TruckAt(Plan, 1));
        Assert.Equal(82_800 + 86_400, Supply.TruckAt(Plan, 2));
        Assert.Equal(0, Supply.AsnAt(Plan, 1));
        Assert.Equal(Supply.TruckAt(Plan, 1), Supply.AsnAt(Plan, 2));
        Assert.Equal(Supply.TruckAt(Plan, 3) + 14_400, Supply.IqcAt(Plan, 3));
    }

    /// <summary>
    /// D1 over 30 days for every material: whole lots received so far (the seed's too) always cover what the plan rate has used, just before the next truck as well,
    /// and right after a truck the stock is never above the cover plus two days.
    /// </summary>
    [Fact]
    public void Deliveries_cover_the_plan_need_for_30_days_and_never_overstock()
    {
        foreach (var m in Plan.Materials)
        {
            var perDay = Plan.PlanCellsPerHour * 24 * m.PerCell;
            double Used(long ts) => Plan.PlanCellsPerHour * (ts / 3600.0) * m.PerCell;
            var cumulative = m.SeedLots;
            for (var day = 1; day <= 30; day++)
            {
                var lots = Supply.LotsForDay(Plan, m, day);
                Assert.True(lots >= 0, $"{m.Code} day {day}: {lots} lots");
                Assert.Equal(cumulative, Supply.TotalLots(Plan, m, day - 1));
                // just before this truck the lots already received cover the need up to it
                Assert.True(cumulative * m.LotQty >= Used(Supply.TruckAt(Plan, day)), $"{m.Code}: lots {cumulative} do not reach truck {day}");
                cumulative += lots;
                var stock = cumulative * m.LotQty - Used(Supply.TruckAt(Plan, day));
                Assert.True(stock >= 0);
                Assert.True(stock / perDay <= Plan.CoverDays + 2, $"{m.Code} day {day}: {stock / perDay:0.00} days in stock after the truck");
                Assert.True(cumulative * m.LotQty >= Used(Supply.TruckAt(Plan, day + 1)), $"{m.Code}: lots {cumulative} do not reach truck {day + 1}");
            }
        }
    }

    /// <summary>The ASN, the receipts and the lab verdicts of one truck describe the same lots, numbered on from the seed and the earlier trucks, each lot once.</summary>
    [Fact]
    public void Notices_receipts_and_reports_agree_and_the_lot_numbers_continue()
    {
        var seen = new HashSet<string>();
        foreach (var m in Plan.Materials) for (var n = 1; n <= m.SeedLots; n++) seen.Add(Supply.LotCode(m.Code, n));
        for (var day = 1; day <= 30; day++)
        {
            var notices = Supply.Notices(Plan, day).ToList();
            var receipts = Supply.Receipts(Plan, day).ToList();
            var reports = Supply.Reports(Plan, day).ToList();
            Assert.Equal(notices.Sum(n => n.LotCount), receipts.Count);
            Assert.Equal(receipts.Select(r => r.LotCode), reports.Select(r => r.LotCode));
            Assert.All(notices, n => Assert.Equal(Supply.AsnAt(Plan, day), n.FactoryTs));
            Assert.All(receipts, r => Assert.Equal(Supply.TruckAt(Plan, day), r.FactoryTs));
            Assert.All(reports, r => Assert.Equal(Supply.IqcAt(Plan, day), r.FactoryTs));
            foreach (var r in receipts)
            {
                Assert.True(seen.Add(r.LotCode), $"{r.LotCode} is numbered twice");
                var m = Plan.Materials.Single(x => x.Code == r.Material);
                Assert.Equal((decimal)m.LotQty, r.Qty);
                Assert.Contains(notices, n => n.NoticeCode == r.NoticeCode && n.Material == r.Material && n.QtyPerLot == r.Qty);
            }
            foreach (var m in Plan.Materials.Where(m => Supply.LotsForDay(Plan, m, day) > 0))
                Assert.Equal(Supply.LotCode(m.Code, Supply.TotalLots(Plan, m, day)), receipts.Last(r => r.Material == m.Code).LotCode);
        }
    }

    /// <summary>The five uses of P01 cathode: each of PVDF, CB, NMP is one lot of a batch, NCM two or three, so the six PLC input slots are enough (D5).</summary>
    [Fact]
    public void P01_cathode_batches_declare_at_most_six_lots_for_a_month()
    {
        var line = NewLine(Plan);
        var worst = 0;
        for (var batch = 0; batch < 100; batch++) // 100 batches is about 37 days of one pole
        {
            var uses = line.Use(1, "C", LineConfig.CellsPerBatch) ?? throw new InvalidOperationException("stock ran out");
            Assert.Equal(["CB", "NCM", "NMP", "PVDF"], uses.Select(u => u.Material).Distinct().Order(StringComparer.Ordinal));
            worst = Math.Max(worst, uses.Count);
            Assert.True(uses.Count <= 6, $"batch {batch}: {uses.Count} lots");
            foreach (var one in new[] { "CB", "NMP", "PVDF" }) Assert.Single(uses, u => u.Material == one);
            // a month of batches is more than the seed holds: let trucks bring the rest, all of it at once
            if (batch % 20 == 19) Deliver(line, Plan, 30);
        }
        Assert.True(worst >= 5);
    }

    /// <summary>D3 in the sim: trucks and lab events only. A truck's lots are not in the line's stock until the lab's event; a failed lot never is drawn; draws go oldest lot first.</summary>
    [Fact]
    public void Truck_lots_enter_stock_only_after_the_lab_and_failed_lots_are_never_drawn()
    {
        // a high fail rate so that a few days show failures; the verdict is still IqcResult.Of(lot code)
        var config = Plan with { IqcFailPerMille = 300 };
        var line = NewLine(config);
        var failedLots = new HashSet<string>();
        var drawn = new Dictionary<string, List<int>>();
        for (var day = 1; day <= 6; day++)
        {
            RunTo(line, Supply.TruckAt(config, day));
            foreach (var m in config.Materials) Assert.Equal(Supply.TotalLots(config, m, day - 1), line.State.MaterialLeft[m.Code].Count); // on the dock, in the lab, not in stock
            RunTo(line, Supply.IqcAt(config, day));
            foreach (var m in config.Materials)
            {
                var left = line.State.MaterialLeft[m.Code];
                Assert.Equal(Supply.TotalLots(config, m, day), left.Count);
                for (var i = Supply.FirstLot(config, m, day); i <= Supply.TotalLots(config, m, day); i++)
                {
                    var code = Supply.LotCode(m.Code, i);
                    var passed = IqcResult.Of(code, config.IqcFailPerMille).Passed;
                    Assert.Equal(passed ? m.LotQty : 0, left[i - 1]);
                    if (!passed) failedLots.Add(code);
                }
            }
            // the line works for a day, harder than the plan: draw 12,000 cells of every material, oldest lot first
            foreach (var (op, pole) in LineConfig.MaterialUse.Values.Distinct())
                foreach (var u in line.Use(op, pole, 12_000) ?? [])
                {
                    Assert.DoesNotContain(u.LotCode, failedLots);
                    (drawn.TryGetValue(u.Material, out var l) ? l : drawn[u.Material] = []).Add(u.LotIndex);
                }
        }
        Assert.NotEmpty(failedLots);
        // the draws really went on into the trucks' lots (past the seed), so the test is not about the seed alone
        Assert.True(drawn["NCM"].Max() >= config.Materials.Single(m => m.Code == "NCM").SeedLots, "no truck lot was ever drawn");
        Assert.All(drawn.Values, indices => Assert.Equal(indices.Order(), indices)); // never an older lot after a newer one
    }

    /// <summary>The trucks and the lab are events with their own lines in the log and are part of a checkpoint: a restored line plans them again exactly where they were.</summary>
    [Fact]
    public void A_checkpoint_between_a_truck_and_its_lab_restores_the_trucks()
    {
        var scheduler = new Scheduler();
        var line = FactoryLine.Create(ScenarioConfig.Named("line1", 1), scheduler, NoLedger.Instance, NoEvents.Instance);
        RunTo(line, Supply.TruckAt(Plan, 2) + 100); // truck 2 is in the lab
        Assert.Contains(scheduler.Pending, e => e.Kind == FactoryLine.Iqc && e.Tick == Supply.IqcAt(Plan, 2));
        Assert.Contains(scheduler.Pending, e => e.Kind == FactoryLine.Asn && e.Tick == Supply.AsnAt(Plan, 4)); // ASN 3 went out with truck 2
        Assert.Contains(scheduler.Pending, e => e.Kind == FactoryLine.Truck && e.Tick == Supply.TruckAt(Plan, 3));
        var state = line.Capture(new LedgerPosition(0), new EventPosition(0, ""));
        var restored = FactoryLine.FromState(StateSerializer.Unpack(StateSerializer.Pack(state)), Scheduler.Restore(state.Clock), NoLedger.Instance, NoEvents.Instance);
        RunTo(restored, Supply.IqcAt(Plan, 2));
        foreach (var m in Plan.Materials) Assert.Equal(Supply.TotalLots(Plan, m, 2), restored.State.MaterialLeft[m.Code].Count);
    }

    // ───────────── the lockstep run with WMS ─────────────

    const string NotReleased = "MATERIAL_NOT_RELEASED|MATERIAL_EXPIRED|FEFO_VIOLATION";

    static async Task<(long Receipts, long Inspections, long Notices, long Refused, long P01Runs, long Rejects, long LotsReceived)> NumbersAsync(LockstepRig rig)
    {
        await using var c = await rig.Db.OpenAsync();
        return (
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Receive'"),
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Inspect'"),
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.inbound_notices"),
            await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM audit.txn_log WHERE response_json::text ~ '{NotReleased}'"),
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.step_results WHERE op_id = 1 AND run_state = 'D'"),
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE response_json->>'decision' = 'REJECT'"),
            await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_ledger WHERE kind = 'receipt' AND occurred_at > 0"));
    }

    /// <summary>
    /// Line 1 on the real MES rules and WMS for three factory days: the ASNs, the truck lots and the lab verdicts reach WMS in lockstep, every lot of a truck gets the
    /// verdict IqcResult gives it, no material refusal happens (the sim declares its input lots, so FEFO never refuses), and the invariants (45) stay at zero.
    /// </summary>
    [Fact]
    public async Task Lockstep_line1_three_days_receives_inspects_and_never_refuses_material()
    {
        const long until = 3 * 86_400;
        await using var rig = await LockstepRig.StartLineAsync(1, until, "line1");
        await rig.Factory.RunAsync(ct: Ct);

        var n = await NumbersAsync(rig);
        var trucks = Enumerable.Range(1, 3).Where(d => Supply.TruckAt(Plan, d) <= until).ToList();
        var labs = trucks.Where(d => Supply.IqcAt(Plan, d) <= until).ToList();
        Assert.Equal(3, trucks.Count);
        Assert.Equal(2, labs.Count);
        Assert.Equal(trucks.Sum(d => Supply.Receipts(Plan, d).Count()), n.Receipts);
        Assert.Equal(labs.Sum(d => Supply.Reports(Plan, d).Count()), n.Inspections);
        Assert.Equal(Enumerable.Range(1, 4).Sum(d => Supply.Notices(Plan, d).Count()), n.Notices); // ASN 4 goes out with truck 3
        Assert.Equal(n.Receipts, n.LotsReceived);
        Assert.Equal(0, n.Refused);

        await using var c = await rig.Db.OpenAsync();
        // each inspected lot is where its verdict says: passed → available or issued, failed → returned (closed)
        foreach (var r in labs.SelectMany(d => Supply.Reports(Plan, d)))
        {
            var row = await c.QuerySingleAsync<(string Status, string? Close)>("""
                SELECT i.stock_status, i.close_reason FROM inv.inventory_units i JOIN wip.units u ON u.unit_id = i.unit_id WHERE u.unit_code = @lot
                """, new { lot = r.LotCode });
            if (r.Passed) { Assert.Contains(row.Status, new[] { "available", "issued" }); Assert.Null(row.Close); }
            else Assert.Equal("returned", row.Close);
        }
        // a failed lot never reaches a run; a lot of a truck is used only after it passed
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM wip.run_inputs ri JOIN inv.inventory_units i ON i.unit_id = ri.input_unit_id WHERE i.close_reason = 'returned'
            """));
        Assert.True(n.P01Runs > 0, "no P01 run in 3 days");

        // line-side lots close when the line moves on: each material has only a few open issued lots (the one in use, maybe the next), the rest are closed as consumed
        var lineSide = (await c.QueryAsync<(string Material, long Open, long Consumed)>("""
            SELECT m.material_code, count(*) FILTER (WHERE i.stock_status = 'issued' AND i.closed_at IS NULL), count(*) FILTER (WHERE i.close_reason = 'consumed')
            FROM inv.inventory_units i JOIN mdm.materials m ON m.material_id = i.material_id WHERE i.unit_kind = 'raw' GROUP BY m.material_code ORDER BY m.material_code
            """)).ToList();
        if (Environment.GetEnvironmentVariable("VGF_SUPPLY_REPORT") is { Length: > 0 } rep)
            File.AppendAllText(rep, "line-side open/consumed after 3 days: " + string.Join(", ", lineSide.Select(x => $"{x.Material} {x.Open}/{x.Consumed}")) + "\n");
        Assert.All(lineSide, x => Assert.True(x.Open <= 3, $"{x.Material}: {x.Open} open issued lots"));
        Assert.Contains(lineSide, x => x.Consumed > 0);

        var results = (await c.QueryAsync<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) ORDER BY invariant_id")).ToList();
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "not checked"} violations"));
        // reconciliation ran at the 8-hour boundaries (24 h → at 8, 16, 24, ... ) on the first mes_tick after each
        Assert.Equal(until / Supply.ReconcileEveryS, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.reconciliation_runs"));
    }

    /// <summary>
    /// Nine factory days, longer than the 7 days the seed holds: the trucks keep every material coming, no refusal (MATERIAL_NOT_RELEASED, MATERIAL_EXPIRED,
    /// FEFO_VIOLATION or any other), the line still starts P01 batches after day 7, truck lots really are used, and the 45 invariants stay at zero.
    /// VGF_SUPPLY_REPORT=file appends the numbers (the report of WMS Task 3). About 8 minutes, so PL_LONG=1 only (like the other long runs).
    /// </summary>
    [Fact]
    public async Task Lockstep_line1_nine_days_never_runs_out_of_material()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PL_LONG") == "1", "공장 9일(약 8분)은 PL_LONG=1 에서만 돌립니다.");
        const long until = 9 * 86_400;
        await using var rig = await LockstepRig.StartLineAsync(1, until, "line1");
        await rig.Factory.RunAsync(ct: Ct);
        var n = await NumbersAsync(rig);
        await using var c = await rig.Db.OpenAsync();
        var p01After7 = await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.step_results WHERE op_id = 1 AND track_in_at > @t", new { t = 7L * 86_400 });
        var ncm = Plan.Materials.Single(m => m.Code == "NCM");
        var truckLotsUsed = await c.ExecuteScalarAsync<long>($"""
            SELECT count(DISTINCT u.unit_code) FROM wip.run_inputs ri JOIN wip.units u ON u.unit_id = ri.input_unit_id
            WHERE u.unit_code ~ '^ML-NCM-[0-9]+$' AND substring(u.unit_code from '[0-9]+$')::int > {ncm.SeedLots}
            """);
        var rejects = (await c.QueryAsync<(string? Reason, long N)>("SELECT r->>'code', count(*) FROM audit.txn_log t, jsonb_array_elements(t.response_json->'reasons') r WHERE t.response_json->>'decision' = 'REJECT' GROUP BY 1 ORDER BY 2 DESC")).ToList();
        var stock = (await c.QueryAsync<(string Material, long Lots, decimal Qty)>("""
            SELECT m.material_code, count(*), sum(i.qty) FROM inv.inventory_units i JOIN mdm.materials m USING (material_id)
            WHERE i.unit_kind = 'raw' AND i.closed_at IS NULL AND i.stock_status IN ('available', 'quality') GROUP BY 1 ORDER BY 1
            """)).ToList();
        var report = $"9d: receipts={n.Receipts} inspections={n.Inspections} notices={n.Notices} P01 runs={n.P01Runs} (after day 7: {p01After7}) truckNcmLotsUsed={truckLotsUsed} " +
                     $"rejects={string.Join(",", rejects.Select(r => $"{r.Reason ?? "-"}:{r.N}"))} stock={string.Join(" ", stock.Select(s => $"{s.Material}={s.Lots}"))}";
        if (Environment.GetEnvironmentVariable("VGF_SUPPLY_REPORT") is { Length: > 0 } file) File.AppendAllText(file, report + "\n");

        Assert.Equal(0, n.Refused);
        Assert.True(p01After7 > 0, "no P01 run after day 7: " + report);
        Assert.True(truckLotsUsed > 0, "no truck lot of NCM was ever used: " + report);
        Assert.DoesNotContain(rejects, r => r.Reason is "MATERIAL_NOT_RELEASED" or "MATERIAL_EXPIRED" or "FEFO_VIOLATION");
        var results = (await c.QueryAsync<(string Id, long? Violations)>("SELECT invariant_id, violations FROM ops.run_invariants(60000) ORDER BY invariant_id")).ToList();
        Assert.Equal(45, results.Count);
        Assert.All(results, r => Assert.True(r.Violations == 0, $"{r.Id}: {r.Violations?.ToString() ?? "not checked"} violations"));
    }

    // ───────────── helpers ─────────────

    /// <summary>A sim line on config/line1.json whose supply block is the given one (a test changes the fail rate).</summary>
    static FactoryLine NewLine(SupplyConfig supply)
    {
        var path = Path.Combine(Path.GetTempPath(), $"vgf-supply-{Guid.NewGuid():N}.json");
        var root = JsonNode.Parse(File.ReadAllText(LineConfig.PathFor("line1")))!;
        root["supply"]!["iqcFailPerMille"] = supply.IqcFailPerMille;
        File.WriteAllText(path, root.ToJsonString());
        try { return FactoryLine.Create(ScenarioConfig.Named("line1", 1) with { LinePath = path }, new Scheduler(), NoLedger.Instance, NoEvents.Instance); }
        finally { File.Delete(path); }
    }

    /// <summary>Runs only the supplier-side events up to a factory second (everything else on the line stays asleep); the clock stands at the last one.</summary>
    static void RunTo(FactoryLine line, long ts)
    {
        while (line.Scheduler.Peek() is { } next && next.Tick <= ts)
        {
            var e = line.Scheduler.Take()!;
            if (e.Kind is FactoryLine.Asn or FactoryLine.Truck or FactoryLine.Iqc) line.Handle(e);
        }
    }

    static void Deliver(FactoryLine line, SupplyConfig supply, int days)
    {
        for (var d = 1; d <= days; d++) { RunTo(line, Supply.IqcAt(supply, d)); }
    }
}
