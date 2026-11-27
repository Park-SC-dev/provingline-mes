using System.Net.Http.Json;
using Npgsql;
using Plant.Api.Ops;
using Plant.Api.Wms;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// WMS MVP, Task 4: what the warehouse screen reads (GET /api/v1/warehouse/summary) and the material_low alert on the line overview. The numbers are checked on a small
/// built line (line1-ci seed, WMS called directly) through the read-only role the endpoint uses; days of cover are worked out here from the plan numbers in
/// config/line1.json (340 cells/hour x 24 x use per cell), independently of the endpoint's code.
/// </summary>
public class WarehouseEndpointTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static SupplyConfig Plan() => Supply.Load(ConfigFiles.Find("line1.json")!)!;

    static NpgsqlDataSource ReadOnly(Line1 p) => NpgsqlDataSource.Create(p.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly"));

    static async Task<WarehouseSummary> SummaryAsync(Line1 p, SupplyConfig? plan = null)
    {
        await using var ro = ReadOnly(p);
        await using var c = await ro.OpenConnectionAsync(Ct);
        return await WarehouseEndpoints.BuildAsync(c, plan ?? Plan(), 7 * 3600, Ct);
    }

    static double Need(string material) => 340 * 24 * Plan().Materials.Single(m => m.Code == material).PerCell;

    static Receipt Rcpt(string lot, long at, string notice) => new(WmsTxnIds.Receive(lot), notice, lot, "SUP-" + lot, "TAB", 10000, at);

    [Fact]
    public async Task Summary_counts_stock_by_status_and_works_out_days_of_cover_from_the_plan_rate()
    {
        await using var p = await Line1.CreateAsync();
        var before = (await SummaryAsync(p)).Materials.Single(m => m.Code == "TAB");
        Assert.True(before.AvailableLots > 0);
        Assert.Equal(await p.Sql<long>("SELECT count(*) FROM inv.inventory_units i JOIN mdm.materials m USING (material_id) WHERE m.material_code = 'TAB' AND i.stock_status = 'available' AND i.closed_at IS NULL"), before.AvailableLots);
        Assert.Equal((0, 0, 0), (before.QualityLots, before.BlockedLots, before.IssuedLots));
        Assert.Equal(Math.Floor((double)before.AvailableQty / Need("TAB") * 10) / 10, before.CoverDays);
        Assert.Equal((decimal)Need("TAB"), before.DailyNeed);

        // a truck's two lots arrive; one passes the lab, one is still in it. Lots in the lab count toward cover (they will be released within hours)
        Assert.True((await p.Wms.NoticeAsync(new InboundNotice(WmsTxnIds.Notice("ASN-9"), "ASN-9", "TAB", 5, 10000, 176_400, 3_600), Ct)).Accepted);
        foreach (var lot in new[] { "ML-TAB-90", "ML-TAB-91", "ML-TAB-92" }) Assert.True((await p.Wms.ReceiveAsync(Rcpt(lot, 90_000, "ASN-9"), Ct)).Accepted);
        Assert.True((await p.Wms.InspectAsync(new IqcReport(WmsTxnIds.Inspect("ML-TAB-90"), "ML-TAB-90", true, 90_000 + 14_400), Ct)).Accepted);
        Assert.True((await p.Wms.InspectAsync(new IqcReport(WmsTxnIds.Inspect("ML-TAB-91"), "ML-TAB-91", false, 90_000 + 14_400), Ct)).Accepted);
        var s = await SummaryAsync(p);
        var tab = s.Materials.Single(m => m.Code == "TAB");
        Assert.Equal((before.AvailableLots + 1, 1, 20_000m), (tab.AvailableLots, tab.QualityLots, tab.AvailableQty + tab.QualityQty - before.AvailableQty));
        Assert.Equal(0, tab.BlockedLots); // the failed lot went back to the supplier: it is closed, not stock
        Assert.Equal(Math.Floor((double)(before.AvailableQty + 20_000m) / Need("TAB") * 10) / 10, tab.CoverDays);

        Assert.Equal(Math.Floor((double)(before.AvailableQty + 10_000m) / Need("TAB") * 10) / 10, tab.ReadyDays);
        await p.Exec("UPDATE wip.material_lots SET expires_at = 104400 WHERE unit_id IN (SELECT unit_id FROM wip.units WHERE unit_code LIKE 'ML-TAB-%')");
        var expired = (await SummaryAsync(p)).Materials.Single(m => m.Code == "TAB");
        Assert.Equal(0d, expired.ReadyDays);
        Assert.Equal(tab.CoverDays, expired.CoverDays);
        Assert.Contains(await LowAsync(p), m => m.Material == "TAB" && m.Cover == 0);

        // the receipts, newest first, with the lab's word; the seed's own receipts (before factory second 0) are not trucks
        Assert.Equal(["ML-TAB-92|pending", "ML-TAB-91|fail", "ML-TAB-90|pass"], s.Receipts.Select(r => $"{r.LotCode}|{r.Iqc}"));
        Assert.Equal(90_000 + 14_400, s.Receipts[2].InspectedAt);
        Assert.Null(s.Receipts[0].InspectedAt);

        // the announced truck: factory second 176,400 on a 07:00 factory zero is 08:00 on the third factory day, one day after the newest ledger second (104,400)
        Assert.Equal((176_400, "08:00", 1, 1, 2), (s.NextTruck!.Eta, s.NextTruck.Clock, s.NextTruck.DayOffset, s.NextTruck.Materials, s.NextTruck.Lots));
        Assert.Equal(2, tab.NextNotice!.LotCount);
        Assert.Equal("ASN-9", tab.NextNotice.NoticeCode);
    }

    [Fact]
    public async Task Finished_goods_slots_allocations_and_the_last_reconciliation_are_counted()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);
        var s = await SummaryAsync(p);
        Assert.Equal((1, 24, 0, 0, 1, 0), (s.Finished.AvailableUnits, s.Finished.AvailableCells, s.Finished.BlockedUnits, s.Finished.BlockedCells, s.Finished.SlotsUsed, s.Finished.ActiveAllocations));
        Assert.Equal(await p.Sql<int>("SELECT count(*)::int FROM mcs.locations WHERE location_kind = 'warehouse_slot'"), s.Finished.SlotsTotal);
        Assert.True(s.Finished.SlotsTotal > 100);
        Assert.Empty(s.Finished.Shipments);
        Assert.Null(s.Reconciliation.Last);

        await ShipTests.HoldLot(p, "LOT-A", 1400);
        s = await SummaryAsync(p);
        Assert.Equal((0, 1, 24), (s.Finished.AvailableUnits, s.Finished.BlockedUnits, s.Finished.BlockedCells));
    }

    [Fact]
    public async Task A_shipped_tray_shows_in_the_shipments_and_the_reconciliation_run_in_its_list()
    {
        await using var p = await Line1.CreateAsync();
        var slot = await ShipTests.InspectedAndStoredAsync(p, "LOT-A", "T-00001", 100);
        await ShipTests.AgedAsync(p, "LOT-A", slot, 300, 1100);
        var (ask, _) = await p.AskAsync(Logistics.W1, null, "WH-1", 2000);
        Assert.Equal("DOCK-1", ask.ToLocation);
        Assert.Equal(1, (await SummaryAsync(p)).Finished.ActiveAllocations); // promised to an order, not yet gone
        await p.PickAsync(p.StartReq(Logistics.W1, "T-00001", 2000));
        Assert.Equal(TxnDecision.Accept, (await p.PutAsync(p.DoneReq(Logistics.W1, "T-00001", "DOCK-1", 2000))).Body.Decision);
        Assert.True((await p.Wms.ReconcileAsync(28_800, Ct)).Checked >= 0);

        var s = await SummaryAsync(p);
        var shipment = Assert.Single(s.Finished.Shipments);
        Assert.Equal((2000, 24), (shipment.ShippedAt, shipment.Cells));
        Assert.Equal((0, 0), (s.Finished.AvailableUnits, s.Finished.ActiveAllocations));
        Assert.Equal((1, 0), (s.Reconciliation.Runs, s.Reconciliation.Last!.Diffs));
        Assert.Equal(28_800, s.Reconciliation.Last.At);
        Assert.Empty(s.Reconciliation.Diffs);
    }

    [Fact]
    public async Task Cover_under_three_days_is_a_material_low_alert_and_three_days_is_not()
    {
        await using var p = await Line1.CreateAsync();
        // keep one TAB lot in the warehouse and give it 2.95 days of the plan rate: 2.9 shown, an alert
        await p.Exec("""
            UPDATE inv.inventory_units SET closed_at = 1, close_reason = 'adjusted'
            WHERE unit_kind = 'raw' AND closed_at IS NULL AND inv_unit_id <> (SELECT min(i.inv_unit_id) FROM inv.inventory_units i JOIN mdm.materials m USING (material_id) WHERE m.material_code = 'TAB' AND i.unit_kind = 'raw')
              AND material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'TAB')
            """);
        await p.Exec("UPDATE inv.inventory_units SET qty = @q WHERE closed_at IS NULL AND material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'TAB')", new { q = (decimal)(Need("TAB") * 2.95) });
        var low = await LowAsync(p);
        var tab = Assert.Single(low, m => m.Material == "TAB");
        Assert.Equal(2.9, tab.Cover);

        var alerts = FloorEndpoints.Alerts([], [], low);
        var a = Assert.Single(alerts, x => x.Kind == "material_low" && x.Subject == "TAB");
        Assert.Equal(("warning", 0, "재고 2.9일치 남음"), (a.Severity, a.OpId, a.Detail));

        // below one day it is critical, and it sorts after stopped equipment but before queues
        await p.Exec("UPDATE inv.inventory_units SET qty = @q WHERE closed_at IS NULL AND material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'TAB')", new { q = (decimal)(Need("TAB") * 0.5) });
        low = await LowAsync(p);
        Assert.Equal("critical", FloorEndpoints.Alerts([], [], low).Single(x => x.Subject == "TAB").Severity);
        var ops = new[] { new FloorOp(12, "P12", "x", "assembly", 90, 90, 0, 90, 0, 1, 0, 0, 100) };
        Assert.Equal(["equipment_down", "material_low", "queue"], FloorEndpoints.Alerts(ops, [(12, "FILL-1", "unscheduled_down", 50L)], low).Select(x => x.Kind));

        // 3.05 days: nothing to say
        await p.Exec("UPDATE inv.inventory_units SET qty = @q WHERE closed_at IS NULL AND material_id = (SELECT material_id FROM mdm.materials WHERE material_code = 'TAB')", new { q = (decimal)(Need("TAB") * 3.05) });
        Assert.DoesNotContain(await LowAsync(p), m => m.Material == "TAB");
    }

    static async Task<List<(string Material, double Cover)>> LowAsync(Line1 p)
    {
        await using var ro = ReadOnly(p);
        await using var c = await ro.OpenConnectionAsync(Ct);
        return await WarehouseEndpoints.LowMaterialsAsync(c, Plan(), Ct);
    }

    [Fact]
    public async Task Without_a_supply_plan_there_is_no_cover_and_no_alert()
    {
        await using var p = await Line1.CreateAsync();
        var s = await SummaryAsync(p, plan: null);
        // SummaryAsync falls back to the plan for null: call the builder directly
        await using var ro = ReadOnly(p);
        await using var c = await ro.OpenConnectionAsync(Ct);
        var none = await WarehouseEndpoints.BuildAsync(c, null, 7 * 3600, Ct);
        Assert.Null(none.PlanCellsPerHour);
        Assert.All(none.Materials, m => Assert.Null(m.CoverDays));
        Assert.NotEmpty(none.Materials);
        Assert.Empty(await WarehouseEndpoints.LowMaterialsAsync(c, null, Ct));
        Assert.Equal(340, s.PlanCellsPerHour);
    }

    [Fact]
    public async Task The_endpoint_answers_on_the_read_only_connection()
    {
        await using var h = await ApiHarness.CreateAsync();
        var readOnly = h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        using var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", readOnly));
        var summary = await factory.CreateClient().GetFromJsonAsync<WarehouseSummary>("/api/v1/warehouse/summary", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web), Ct);
        Assert.Equal(340, summary!.PlanCellsPerHour);
        Assert.Empty(summary.Receipts);
        Assert.Null(summary.NextTruck);
        Assert.Equal((0, 0), (summary.Finished.AvailableUnits, summary.Reconciliation.Runs));
    }
}
