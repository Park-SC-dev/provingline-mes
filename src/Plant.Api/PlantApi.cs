using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Plant.Api.Live;
using Plant.Api.Logistics;
using Plant.Api.Ops;
using Plant.Api.Quality;
using Plant.Api.Start;
using Plant.Api.TrackIn;
using Plant.Api.TrackOut;
using Plant.Api.Transactions;
using Plant.Api.Wms;
using Plant.Mes;
using ProvingLine.Contracts;

namespace Plant.Api;

/// <summary>The API as one piece, so Program.cs and an end-to-end host run the same pipeline.</summary>
public static class PlantApi
{
    public static IServiceCollection AddPlantApi(this IServiceCollection services)
    {
        // Wall time only for timers and "received at" stamps; a host or test may register its own clock first.
        services.TryAddSingleton(TimeProvider.System);
        services.AddLive();
        services.AddCheckedOptions<PlantConnections>(PlantConnections.Section);
        services.AddCheckedOptions<LineOptions>(LineOptions.Section);
        services.AddCheckedOptions<InvariantWatchOptions>(InvariantWatchOptions.Section);
        services.AddCheckedOptions<Plant.Mes.TrackIn.TrackInOptions>(Plant.Mes.TrackIn.TrackInOptions.Section);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<Plant.Mes.TrackIn.TrackInOptions>>().Value);
        services.AddMesRules(
            sp => NpgsqlDataSource.Create(sp.GetRequiredService<IOptions<PlantConnections>>().Value.Plant),
            sp => sp.GetRequiredService<IOptions<LineOptions>>().Value.Config is { Length: > 0 } path ? LineConfig.Load(path) : LineConfig.Default);
        services.AddQTimeWatch();
        services.AddDock();
        services.AddWarehouse();
        services.AddOps();
        services.AddCurves();
        return services;
    }

    /// <summary>How long /health waits for PostgreSQL: below the two seconds ./demo gives the whole /health answer.</summary>
    public static readonly TimeSpan DatabaseProbeTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// The /health check of the API: null when PostgreSQL answers a round trip on the connection the MES rules write with, else why not.
    /// An API that cannot reach its database cannot decide a single transaction, so it must not report "ok".
    /// </summary>
    public static Func<CancellationToken, Task<string?>> DatabaseFailure(IServiceProvider services) => async ct =>
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(DatabaseProbeTimeout);
        try
        {
            await using var c = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(probe.Token);
            await using var cmd = new NpgsqlCommand("SELECT 1", c);
            await cmd.ExecuteScalarAsync(probe.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"PostgreSQL 이 {DatabaseProbeTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}초 안에 답하지 않았습니다.";
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return "PostgreSQL 에 연결하지 못했습니다: " + e.Message;
        }
    };

    /// <summary>The stamp goes first so that every response carries it.</summary>
    public static WebApplication UsePlantApi(this WebApplication app)
    {
        app.UseServiceStamp();
        app.MapLive();
        app.MapTrackIn();
        app.MapStart();
        app.MapTrackOut();
        app.MapLogistics();
        app.MapOps();
        app.MapSpc();
        app.MapCurves();
        app.MapFloor();
        app.MapPassport();
        app.MapWarehouse();
        return app;
    }
}
