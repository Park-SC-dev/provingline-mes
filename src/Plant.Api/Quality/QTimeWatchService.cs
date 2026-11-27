using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Plant.Mes.Quality;
using ProvingLine.Contracts;

namespace Plant.Api.Quality;

/// <summary>How often the live watch runs, in real time [가정: 10 s, J29]. Zero or less turns it off (the in-memory API of the tests).</summary>
public sealed record QTimeWatchOptions(TimeSpan Interval);

/// <summary>QTimeWatch section: IntervalSeconds, 10 in appsettings.json [가정, J29]; 0 turns the live watch off.</summary>
public sealed class QTimeWatchSettings
{
    public const string Section = "QTimeWatch";

    [Required] public int? IntervalSeconds { get; set; }
}

/// <summary>
/// The Q-time watch of live mode (J29): every Interval of real time it runs QTimeWatch at the largest factory_ts MES has received from equipment
/// (audit.txn_log, source EQP), never at the wall clock. Lockstep mode has no service: the kernel's tick calls the same watch (IMesClock).
/// A failed run is logged and the next tick tries again; a stopped watch costs nothing in safety, because the Track-in refuses MAX_TIME and holds by itself.
/// </summary>
public sealed class QTimeWatchService(QTimeWatch watch, QTimeWatchOptions options, TimeProvider time, ILogger<QTimeWatchService> log) : BackgroundService
{
    /// <summary>One run at the largest received factory_ts. Returns the Holds placed; 0 when no equipment transaction has arrived yet.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct) =>
        await watch.LatestEquipmentFactoryTsAsync(ct) is { } factoryAt ? await watch.RunAsync(factoryAt, ct) : 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Interval <= TimeSpan.Zero) return;
        using var timer = new PeriodicTimer(options.Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning(e, "Q-time 감시를 돌리지 못했습니다. 다음 주기에 다시 돌립니다(Track-in 은 MAX_TIME 을 따로 막습니다).");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

public static class QTimeWatchSetup
{
    public static IServiceCollection AddQTimeWatch(this IServiceCollection services)
    {
        services.AddCheckedOptions<QTimeWatchSettings>(QTimeWatchSettings.Section);
        services.AddSingleton(sp => new QTimeWatchOptions(TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<QTimeWatchSettings>>().Value.IntervalSeconds!.Value)));
        services.AddHostedService<QTimeWatchService>();
        return services;
    }
}
