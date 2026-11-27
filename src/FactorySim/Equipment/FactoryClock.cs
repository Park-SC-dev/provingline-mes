namespace FactorySim.Equipment;

/// <summary>
/// Two clocks. Real time drives timeouts and heartbeats (the Gateway measures round trips in wall time).
/// Factory time = real time x speed and drives process durations. Default speed is 60x (1 real second = 1 factory minute).
/// </summary>
public sealed class FactoryClock
{
    public const double DefaultSpeed = 60;

    readonly TimeProvider _time;
    long _last;

    public FactoryClock(double speed = DefaultSpeed, TimeProvider? time = null)
    {
        if (speed <= 0) throw new ArgumentOutOfRangeException(nameof(speed), "speed must be positive");
        Speed = speed;
        _time = time ?? TimeProvider.System;
        _last = _time.GetTimestamp();
    }

    public double Speed { get; }
    public TimeSpan RealElapsed { get; private set; }
    public TimeSpan FactoryElapsed { get; private set; }

    /// <summary>Returns the real and factory time that passed since the previous call.</summary>
    public (TimeSpan Factory, TimeSpan Real) Tick()
    {
        var now = _time.GetTimestamp();
        var real = _time.GetElapsedTime(_last, now);
        _last = now;
        var factory = TimeSpan.FromTicks((long)(real.Ticks * Speed));
        RealElapsed += real;
        FactoryElapsed += factory;
        return (factory, real);
    }
}
