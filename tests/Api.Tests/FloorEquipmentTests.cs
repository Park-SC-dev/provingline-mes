using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>One machine's read for the on-call agent: its state, the operation it serves and the lot on it.</summary>
public class FloorEquipmentTests
{
    static HttpClient ReadOnlyClient(ApiHarness h, out WebApplicationFactory<Program> factory)
    {
        var readOnly = h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", readOnly));
        return factory.CreateClient();
    }

    [Fact]
    public async Task Equipment_detail_returns_state_and_op()
    {
        await using var h = await ApiHarness.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var client = ReadOnlyClient(h, out var factory);
        using var _ = factory;

        var res = await client.GetAsync("/api/v1/floor/equipment/STK-3", ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var d = await res.Content.ReadFromJsonAsync<FloorEquipmentDetail>(ct);
        Assert.Equal("STK-3", d!.Code);
        Assert.Equal(10, d.OpId);
        Assert.Equal("standby", d.Status);
    }

    [Fact]
    public async Task Unknown_equipment_is_404_in_korean()
    {
        await using var h = await ApiHarness.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var client = ReadOnlyClient(h, out var factory);
        using var _ = factory;

        var res = await client.GetAsync("/api/v1/floor/equipment/NOPE", ct);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("찾지 못했습니다", await res.Content.ReadAsStringAsync(ct));
    }
}
