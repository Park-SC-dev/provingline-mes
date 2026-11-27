using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Plant.Mes.Ops;
using ProvingLine.Contracts;

namespace Plant.Api.Ops;

/// <summary>InvariantWatch section (INVARIANT_WATCH_S in the scripts): IntervalSeconds, 300 in appsettings.json [가정]; 0 or less turns the watch off.</summary>
public sealed class InvariantWatchOptions
{
    public const string Section = "InvariantWatch";

    [Required] public int? IntervalSeconds { get; set; }
}

/// <summary>
/// Runs InvariantWatch for real every InvariantWatch:IntervalSeconds of wall time. The first run comes a few seconds after start.
/// A failed run is remembered and shown, never turned into zeros: the screen says "검사 못 함" and since when.
/// </summary>
public sealed class InvariantWatchService(InvariantWatch watch, IOptions<InvariantWatchOptions> options, TimeProvider time, ILogger<InvariantWatchService> log) : BackgroundService
{
    public static readonly TimeSpan FirstRunAfter = TimeSpan.FromSeconds(3);
    readonly object _gate = new();
    DateTimeOffset? _lastSuccess, _lastAttempt;
    string? _lastError;

    public int IntervalSeconds { get; } = options.Value.IntervalSeconds!.Value;

    public WatchStatus Status { get { lock (_gate) return new WatchStatus(IntervalSeconds, _lastSuccess, _lastAttempt, _lastError); } }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        lock (_gate) _lastAttempt = time.GetUtcNow();
        try
        {
            await watch.RunAsync(ct);
            lock (_gate) { _lastSuccess = time.GetUtcNow(); _lastError = null; }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lock (_gate) _lastError = e.Message;
            log.LogWarning(e, "불변식 감시를 돌리지 못했습니다. 다음 주기에 다시 돌립니다.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (IntervalSeconds <= 0) return;
        try
        {
            await Task.Delay(FirstRunAfter, time, stoppingToken);
            await RunOnceAsync(stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(IntervalSeconds), time);
            while (await timer.WaitForNextTickAsync(stoppingToken)) await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
