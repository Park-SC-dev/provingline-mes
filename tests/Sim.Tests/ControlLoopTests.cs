using FactorySim.Equipment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts;

namespace Sim.Tests;

public class ControlLoopTests
{
    [Fact]
    public async Task Throwing_machine_turns_health_unhealthy_and_stops_the_host()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var stopped = new TaskCompletionSource();
        var fatal = 0;
        var loop = ControlLoop.Stepping(new FactoryClock(), (_, _) => throw new InvalidOperationException("machine broke"),
            NullLogger.Instance, () => { Interlocked.Increment(ref fatal); stopped.TrySetResult(); }, TimeSpan.FromMilliseconds(10));
        app.MapHealth("FactorySim", () => loop.Failure);
        await app.StartAsync(TestContext.Current.CancellationToken);
        var url = app.Urls.First();
        using var http = new HttpClient();

        var before = await http.GetAsync($"{url}/health", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.OK, before.StatusCode);

        await loop.RunAsync(CancellationToken.None);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, fatal);
        Assert.Contains("machine broke", loop.Failure);

        var after = await http.GetAsync($"{url}/health", TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, after.StatusCode);
        var body = await after.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"status\":\"failed\"", body);
        Assert.Contains("machine broke", body);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Healthy_loop_keeps_stepping_until_cancelled()
    {
        var steps = 0;
        var loop = ControlLoop.Stepping(new FactoryClock(), (_, _) => { Interlocked.Increment(ref steps); return ValueTask.CompletedTask; }, NullLogger.Instance, () => { }, TimeSpan.FromMilliseconds(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await loop.RunAsync(cts.Token);
        Assert.True(steps > 3);
        Assert.Null(loop.Failure);
    }
}
