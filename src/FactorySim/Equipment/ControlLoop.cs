using Microsoft.Extensions.Logging;

namespace FactorySim.Equipment;

/// <summary>
/// Drives the equipment on a fixed tick. If a step throws, the loop logs it, records Failure (health turns 503),
/// calls onFatal (the host stops) and ends. It never dies silently.
/// </summary>
public sealed class ControlLoop
{
    readonly FactoryClock _clock;
    readonly Func<TimeSpan, TimeSpan, ValueTask> _step;
    readonly ILogger _logger;
    readonly Action _onFatal;
    readonly TimeSpan _period;
    volatile string? _failure;

    ControlLoop(FactoryClock clock, ILogger logger, Action onFatal, TimeSpan? period, Func<TimeSpan, TimeSpan, ValueTask> step)
    {
        _clock = clock; _step = step; _logger = logger; _onFatal = onFatal;
        _period = period ?? TimeSpan.FromMilliseconds(50);
    }

    /// <summary>A step that also gives the channel its turn.</summary>
    public static ControlLoop Stepping(FactoryClock clock, Func<TimeSpan, TimeSpan, ValueTask> step, ILogger logger, Action onFatal, TimeSpan? period = null) => new(clock, logger, onFatal, period, step);

    public string? Failure => _failure;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_period);
            while (await timer.WaitForNextTickAsync(ct))
            {
                var (factory, real) = _clock.Tick();
                await _step(factory, real);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            _failure = $"{e.GetType().Name}: {e.Message}";
            _logger.LogCritical(e, "control loop failed, stopping FactorySim");
            _onFatal();
        }
    }
}
