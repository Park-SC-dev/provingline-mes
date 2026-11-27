using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>The rows behind a number: the SQL runs with parameters, and the text the screens show names their values on its first line.</summary>
public class OpsRowsTests
{
    [Fact]
    public async Task Rows_and_as_of_run_parameterised_and_say_their_values()
    {
        await using var h = await ApiHarness.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var readOnly = h.Db.ConnectionString.Replace("Username=provingline", "Username=vgf_readonly");
        using var factory = h.Factory.WithWebHostBuilder(b => b.UseSetting("ConnectionStrings:Readonly", readOnly));
        var client = factory.CreateClient();

        var wip = await client.GetFromJsonAsync<RowsAnswer>("/api/v1/ops/rows?view=wip&op=10", ct);
        Assert.Equal(2, wip!.Rows.Count); // the harness's L-001 and L-002 wait at op 10
        Assert.StartsWith("-- @op = 10, @limit = 201", wip.Sql);
        Assert.Contains("r.op_id = @op", wip.Sql);
        Assert.DoesNotContain("op_id = 10", wip.Sql);

        foreach (var view in new[] { "blocked", "equipment" })
        {
            var r = await client.GetFromJsonAsync<RowsAnswer>($"/api/v1/ops/rows?view={view}&op=10", ct);
            Assert.Contains("@op", r!.Sql);
        }
        var equipment = await client.GetFromJsonAsync<RowsAnswer>("/api/v1/ops/rows?view=equipment&op=10", ct);
        Assert.Equal("STK-3", equipment!.Rows.Single()[0]?.ToString());

        var asOf = await client.GetFromJsonAsync<AsOfAnswer>("/api/v1/ops/as-of?t=100", ct);
        Assert.StartsWith("-- @t = 100", asOf!.WipSql);
        Assert.Contains("ui.wip_as_of(@t)", asOf.WipSql);
        Assert.Contains("@t::bigint", asOf.SpecSql);

        Assert.Equal(400, (int)(await client.GetAsync("/api/v1/ops/rows?view=nope&op=10", ct)).StatusCode);
    }
}
