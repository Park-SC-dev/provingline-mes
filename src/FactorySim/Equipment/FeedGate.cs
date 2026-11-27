namespace FactorySim.Equipment;

/// <summary>Decides when the automatic feed hands the stacker its next unit: never past maxUnits, and only after it stood idle for gap of real time. With no gap, on the first idle tick.</summary>
public sealed class FeedGate(long maxUnits, TimeSpan gap, long alreadyFed = 0)
{
    TimeSpan _idle;

    /// <summary>Units fed so far, the ones before a restart included: the next unit never repeats a number.</summary>
    public long Fed { get; private set; } = alreadyFed;

    public bool Next(bool idle, TimeSpan real)
    {
        _idle = idle ? _idle + real : TimeSpan.Zero;
        if (!idle || Fed >= maxUnits || _idle < gap) return false;
        Fed++;
        _idle = TimeSpan.Zero;
        return true;
    }
}
