using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Plant.Api;
using Plant.Api.Wms;
using Plant.Mes.Quality;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// WMS MVP, Task 3, live mode: the dock service tells WMS the supplier's ASNs, truck lots and lab verdicts at factory time from the same schedule functions the sim uses
/// (Contracts Supply), idempotently, and a line file without a supply block does nothing. The line1-ci test plant has no trucks of its own, so this test gives its
/// config a supply block (line 1's) with the plant's own seed lot counts.
/// </summary>
public class DockTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string ConfigWithSupply(bool supply)
    {
        var root = JsonNode.Parse(File.ReadAllText(ProvingLine.Contracts.ConfigFiles.Find("line1-ci.json")!))!;
        if (supply) root["supply"] = JsonNode.Parse(JsonNode.Parse(File.ReadAllText(ProvingLine.Contracts.ConfigFiles.Find("line1.json")!))!["supply"]!.ToJsonString());
        var path = Path.Combine(Path.GetTempPath(), $"vgf-dock-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, root.ToJsonString());
        return path;
    }

    static DockService Dock(Line1 p, string config, bool enabled = true) => new(p.Wms, new QTimeWatch(p.App, NullLogger<QTimeWatch>.Instance),
        Options.Create(new DockSettings { Enabled = enabled, IntervalSeconds = 10 }), Options.Create(new LineOptions { Config = config }), new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<DockService>.Instance);

    [Fact]
    public async Task The_dock_tells_WMS_truck_by_truck_and_a_second_run_writes_nothing_more()
    {
        var path = ConfigWithSupply(true);
        try
        {
            await using var p = await Line1.CreateAsync();
            var dock = Dock(p, path);
            var plan = dock.Supply!;

            // before the first truck: the ASN only (it goes out at second 0)
            var first = await dock.RunAtAsync(100, Ct);
            Assert.Equal(new DockRun(Supply.Notices(plan, 1).Count(), 0, 0, false), first);
            Assert.Equal(first!.Notices, await p.Sql<long>("SELECT count(*) FROM inv.inbound_notices"));

            // truck 1 has come and the lab is done: every lot received and inspected as IqcResult says
            var at = Supply.IqcAt(plan, 1);
            var second = await dock.RunAtAsync(at, Ct);
            var receipts = Supply.Receipts(plan, 1).ToList();
            Assert.Equal(receipts.Count, second!.Receipts);
            Assert.Equal(receipts.Count, second.Inspections);
            Assert.Equal(Supply.Notices(plan, 2).Count(), second.Notices); // ASN 2 goes out with truck 1
            Assert.True(second.Reconciled);
            foreach (var r in Supply.Reports(plan, 1))
            {
                var status = await p.Sql<string>("SELECT i.stock_status || '|' || coalesce(i.close_reason, 'open') FROM wip.units u JOIN inv.inventory_units i ON i.unit_id = u.unit_id WHERE u.unit_code = @c", new { c = r.LotCode });
                Assert.Equal(r.Passed ? "available|open" : "blocked|returned", status);
            }
            Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.inbound_notices WHERE notice_code LIKE 'ASN-001-%' AND status <> 'received'"));

            // the same factory second again: nothing new
            var rowsBefore = await p.Sql<long>("SELECT (SELECT count(*) FROM audit.txn_log) + (SELECT count(*) FROM inv.stock_ledger)");
            var again = await dock.RunAtAsync(at, Ct);
            Assert.Equal(new DockRun(0, 0, 0, false), again);
            // a fresh service (a restarted Plant.Api) catches up from day 1 and the idempotent txn ids write nothing twice
            var restarted = await Dock(p, path).RunAtAsync(at, Ct);
            Assert.Equal(first.Notices + second.Notices, restarted!.Notices);
            Assert.Equal(rowsBefore, await p.Sql<long>("SELECT (SELECT count(*) FROM audit.txn_log) + (SELECT count(*) FROM inv.stock_ledger)"));

            // two days later: trucks 2 and 3, in order
            var later = await dock.RunAtAsync(Supply.IqcAt(plan, 3), Ct);
            Assert.Equal(Supply.Receipts(plan, 2).Count() + Supply.Receipts(plan, 3).Count(), later!.Receipts);
            Assert.Equal(later.Receipts, later.Inspections);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task A_line_file_without_supply_does_nothing()
    {
        var path = ConfigWithSupply(false);
        try
        {
            await using var p = await Line1.CreateAsync();
            var dock = Dock(p, path);
            Assert.Null(dock.Supply);
            Assert.Null(await dock.RunAtAsync(10_000_000, Ct));
            Assert.Equal(0, await p.Sql<long>("SELECT count(*) FROM inv.inbound_notices"));
        }
        finally { File.Delete(path); }
    }

    /// <summary>Review M6: the dock says out loud when the line file it reads is not the scenario the simulator runs.</summary>
    [Fact]
    public async Task The_dock_names_a_line_file_that_is_not_the_simulators_scenario()
    {
        var path = ConfigWithSupply(true);
        try
        {
            await using var p = await Line1.CreateAsync();
            var other = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FactorySim:Scenario"] = "line1-ci" }).Build();
            var dock = new DockService(p.Wms, new QTimeWatch(p.App, NullLogger<QTimeWatch>.Instance), Options.Create(new DockSettings()), Options.Create(new LineOptions { Config = path }), other, TimeProvider.System, NullLogger<DockService>.Instance);
            var said = dock.ScenarioMismatch();
            Assert.NotNull(said);
            Assert.Contains("line1-ci", said);
            Assert.Contains("다릅니다", said);
            // the same name (the default file next to the default scenario) is fine
            var same = new DockService(p.Wms, new QTimeWatch(p.App, NullLogger<QTimeWatch>.Instance), Options.Create(new DockSettings()), Options.Create(new LineOptions()), new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<DockService>.Instance);
            Assert.Null(same.ScenarioMismatch());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_warehouse_screen_flags_missing_truck_information_after_thirty_silent_factory_hours()
    {
        var plan = Supply.Load(Plant.Mes.LineConfig.DefaultPath())!;
        const long h = 3600;
        Assert.False(WarehouseEndpoints.TruckInfoMissing(plan, 20 * h, -1));        // too early to say
        Assert.False(WarehouseEndpoints.TruckInfoMissing(plan, 100 * h, 80 * h));   // a notice 20 hours ago
        Assert.True(WarehouseEndpoints.TruckInfoMissing(plan, 100 * h, 60 * h));    // none for 40 hours
        Assert.True(WarehouseEndpoints.TruckInfoMissing(plan, 100 * h, -1));        // none at all
        Assert.False(WarehouseEndpoints.TruckInfoMissing(null, 100 * h, -1));       // a line without a supply block has no trucks to miss
    }
}
