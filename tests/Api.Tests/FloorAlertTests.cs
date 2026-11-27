using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Plant.Api.Ops;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>The overview's alert list: what a person must look at, in the order they handle it.</summary>
public class FloorAlertTests
{
    static FloorOp Op(int id, long waiting = 0, int equipment = 4, long held = 0) =>
        new(id, $"P{id:D2}", "x", FloorEndpoints.Zone(id), waiting, waiting * 24, 0, waiting, held, equipment, 0, 0, waiting > 0 ? 100 : null);

    [Fact]
    public void Stopped_equipment_comes_first_and_breakdowns_are_critical()
    {
        var ops = new[] { Op(3), Op(12, waiting: 85) };
        var alerts = FloorEndpoints.Alerts(ops, [(3, "COAT-A1", "unscheduled_down", 50L)]);
        Assert.Equal("equipment_down", alerts[0].Kind);
        Assert.Equal("critical", alerts[0].Severity);
        Assert.Equal("COAT-A1", alerts[0].Subject);
        Assert.Equal("queue", alerts[1].Kind);
    }

    [Fact]
    public void A_planned_stop_is_a_warning_not_a_critical()
    {
        var alerts = FloorEndpoints.Alerts([Op(7)], [(7, "NOTCH-C2", "scheduled_down", 10L)]);
        Assert.Equal("warning", Assert.Single(alerts).Severity);
    }

    [Theory]
    [InlineData(20, 4, false)] // 4 machines × 5 rounds = 20: not yet a queue
    [InlineData(21, 4, true)]
    [InlineData(10, 1, false)] // small operations: at least 10 waiting before it counts
    [InlineData(11, 1, true)]
    public void A_queue_is_more_lots_than_the_machines_take_in_five_rounds(long waiting, int equipment, bool alert)
    {
        var alerts = FloorEndpoints.Alerts([Op(12, waiting, equipment)], []);
        Assert.Equal(alert, alerts.Any(a => a.Kind == "queue"));
    }

    [Fact]
    public void An_operation_without_equipment_never_raises_a_queue()
    {
        Assert.Empty(FloorEndpoints.Alerts([Op(24, waiting: 336, equipment: 0)], []));
    }

    [Theory]
    [InlineData(1, "electrode")]
    [InlineData(6, "electrode")]
    [InlineData(7, "assembly")]
    [InlineData(12, "assembly")]
    [InlineData(13, "formation")]
    [InlineData(21, "formation")]
    [InlineData(22, "shipping")]
    [InlineData(25, "shipping")]
    public void Zones_follow_the_process_spec(int op, string zone) => Assert.Equal(zone, FloorEndpoints.Zone(op));
}

/// <summary>The floor read models against a real database: a lot taken in by Track-in shows as running on its machine; the other waits.</summary>
public class FloorEndpointTests
{
    [Fact]
    public async Task Overview_operation_and_lot_agree_after_a_track_in()
    {
        await using var h = await ApiHarness.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(System.Net.HttpStatusCode.OK, (await h.PostAsync(ApiHarness.Body())).StatusCode);

        var readOnly = h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        using var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", readOnly));
        var client = factory.CreateClient();
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var overview = await client.GetFromJsonAsync<FloorOverview>("/api/v1/floor/overview", json, ct);
        var op10 = Assert.Single(overview!.Ops, o => o.OpId == 10);
        Assert.Equal((2, 1, 1), (op10.Lots, op10.Running, op10.Waiting));

        var detail = await client.GetFromJsonAsync<FloorOpDetail>("/api/v1/floor/ops/10", json, ct);
        Assert.Equal("STK-3", Assert.Single(detail!.Equipment).Code);
        Assert.Equal("L-001", detail.Equipment[0].CurrentLot);
        Assert.Equal(["L-001", "L-002"], detail.Lots.Select(l => l.LotCode));
        Assert.Equal(["running", "waiting"], detail.Lots.Select(l => l.Status));

        var lot = await client.GetFromJsonAsync<FloorLotDetail>("/api/v1/floor/lots/L-001", json, ct);
        Assert.Equal("A", Assert.Single(lot!.Runs).RunState);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/floor/lots/NOPE", ct)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/floor/ops/26", ct)).StatusCode);
    }
}
