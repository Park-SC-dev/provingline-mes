using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Api.Tests;

/// <summary>/health and /api/v1/health keep the { service, buildHash, status } shape the scripts read, and say "failed" when PostgreSQL is out of reach.</summary>
public class HealthTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/health")]
    [InlineData("/api/v1/health")]
    public async Task Ok_while_the_database_answers(string path)
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.Client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(["service", "buildHash", "status"], body.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("Plant.Api", body.GetProperty("service").GetString());
        Assert.Equal("ok", body.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/api/v1/health")]
    public async Task Failed_with_503_when_the_database_is_unreachable(string path)
    {
        await using var dead = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Plant", "Host=127.0.0.1;Port=1;Username=vgf_app;Database=x;Timeout=1"));
        var r = await dead.CreateClient().GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var body = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("Plant.Api", body.GetProperty("service").GetString());
        Assert.Equal("failed", body.GetProperty("status").GetString());
        Assert.Contains("PostgreSQL", body.GetProperty("error").GetString());
    }
}
