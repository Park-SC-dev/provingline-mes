using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Plant.Mes.Ops;
using Plant.Mes.Transactions;
using ProvingLine.Contracts;

namespace Plant.Api.Live;

/// <summary>Clients only listen. Nothing can be sent to the server through this hub.</summary>
public sealed class LiveHub : Hub;

/// <summary>
/// Pushes a committed transaction to every screen. Call it only after CommitAsync returned: a screen must never show a row the database could still roll back.
/// A failed push is logged and swallowed, because the transaction is already true and the screen catches up from the snapshot when it reconnects.
/// </summary>
public sealed partial class LiveFeed(IHubContext<LiveHub> hub, ILogger<LiveFeed> log) : ITxnFeed
{
    public async Task PublishAsync(TxnEvent e, CancellationToken ct)
    {
        try { await hub.Clients.All.SendAsync(LiveHubNames.Txn, e, ct); }
        catch (Exception ex) { LogPushFailed(log, ex, e.TxnId); }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning, Message = "화면으로 거래 {TxnId} 를 보내지 못했습니다. 거래는 이미 저장됐습니다.")]
    static partial void LogPushFailed(ILogger log, Exception e, string txnId);
}

public static class LiveEndpoint
{
    public const int RecentCount = LiveSnapshotQuery.RecentCount;
    static readonly System.Text.Json.JsonSerializerOptions SnapshotJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static IServiceCollection AddLive(this IServiceCollection services)
    {
        services.AddSignalR(o => o.KeepAliveInterval = TimeSpan.FromSeconds(2)).AddJsonProtocol(o => o.PayloadSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);
        services.AddSingleton<ITxnFeed, LiveFeed>();
        return services;
    }

    public static IEndpointRouteBuilder MapLive(this IEndpointRouteBuilder app)
    {
        app.MapHub<LiveHub>(LiveHubNames.Path);
        app.MapGet("/api/v1/live/snapshot", async (NpgsqlDataSource ds, TimeProvider time, CancellationToken ct) =>
        {
            var (equipment, recent) = await LiveSnapshotQuery.ReadAsync(ds, ct);
            return Results.Json(new LiveSnapshot(equipment, recent, time.GetUtcNow()), SnapshotJson);
        });
        return app;
    }
}
