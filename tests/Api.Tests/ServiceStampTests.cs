using System.Net;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>The Gateway believes a verdict only if it carries this stamp, so every kind of answer has to carry it, the crash answer most of all.</summary>
public class ServiceStampTests
{
    static void AssertStamped(HttpResponseMessage r)
    {
        Assert.True(r.Headers.TryGetValues(ServiceStamp.Header, out var values), $"{(int)r.StatusCode} 응답에 {ServiceStamp.Header} 헤더가 없습니다");
        Assert.Equal(ServiceStamp.PlantApi, Assert.Single(values));
    }

    [Fact]
    public async Task Decided_answers_are_stamped()
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostAsync(ApiHarness.Body());
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        AssertStamped(r);
        var o = await h.PostOutAsync(ApiHarness.OutBody());
        Assert.Equal(HttpStatusCode.OK, o.StatusCode);
        AssertStamped(o);
    }

    [Fact]
    public async Task A_400_is_stamped()
    {
        await using var h = await ApiHarness.CreateAsync();
        var r = await h.PostAsync("{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        AssertStamped(r);
    }

    [Fact]
    public async Task A_503_is_stamped()
    {
        await using var dead = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Plant", "Host=127.0.0.1;Port=1;Username=vgf_app;Database=x;Timeout=1"));
        var r = await dead.CreateClient().PostAsync("/api/v1/track-in", new StringContent(ApiHarness.Body(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        AssertStamped(r);
    }

    sealed class BrokenSql : ITrackInProbe
    {
        public async Task AfterCollectAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx, TrackInRequest r, CancellationToken ct) =>
            await conn.ExecuteAsync(new CommandDefinition("SELECT 1/0", transaction: tx, cancellationToken: ct));
    }

    [Fact]
    public async Task A_500_from_an_unhandled_exception_is_stamped_too()
    {
        await using var h = await ApiHarness.CreateAsync(services: s => s.AddSingleton<ITrackInProbe>(new BrokenSql()));
        var r = await h.PostAsync(ApiHarness.Body());
        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        AssertStamped(r);
    }
}
