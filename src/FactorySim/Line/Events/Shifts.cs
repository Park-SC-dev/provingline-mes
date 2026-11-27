namespace FactorySim.Line.Events;

/// <summary>
/// Shifts (process-units chapter 9, J23): two 12-hour crews; factory second 0 is day 1 07:00, the start of crew A, so the changes are at 07:00 and 19:00
/// (config shiftStartClock). Within 30 minutes either side of a change the manned machines (roll, batch, single) work at 90 % speed, so a run that starts then
/// takes 1/0.9 of its time. Values [가정] (config/line1.json events). The crew itself is not stored: MES works it out from the time (ops.shift_of, J23).
/// </summary>
public static class Shifts
{
    public const long ShiftS = 43_200;

    /// <summary>J23: factory second 0 is 07:00 on the clock.</summary>
    public const int FactoryZeroClockS = 7 * 3600;

    /// <summary>Line 1's rule [가정]: shift start 07:00, 90 % speed within 1,800 s of a change.</summary>
    public const double SlowFactor = 0.9;
    public const int SlowWindowS = 1800;

    /// <summary>Line 1's speed at a factory second: 0.9 from 30 minutes before a change up to 30 minutes after it (06:30 ≤ t &lt; 07:30, 18:30 ≤ t &lt; 19:30), else 1.0.</summary>
    public static double SpeedFactor(long factoryTs) => SpeedFactor(factoryTs, FactoryZeroClockS, SlowFactor, SlowWindowS);

    /// <param name="shiftStartClockS">The clock second a crew starts (config shiftStartClock); the other crew starts 12 hours later.</param>
    public static double SpeedFactor(long factoryTs, int shiftStartClockS, double factor, int windowS)
    {
        var sinceStart = Mod(factoryTs + FactoryZeroClockS - shiftStartClockS, ShiftS); // seconds since the last change
        return sinceStart < windowS || sinceStart >= ShiftS - windowS ? factor : 1.0;
    }

    /// <summary>The seconds a run takes at that speed: the configured seconds / factor, to the nearest second (half away from zero).</summary>
    public static int Slowed(int seconds, double factor) =>
        factor >= 1.0 ? seconds : (int)Math.Round(seconds / factor, MidpointRounding.AwayFromZero);

    /// <summary>"HH:mm" as seconds after midnight.</summary>
    public static int ClockSeconds(string hhmm)
    {
        var parts = hhmm.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m) || h is < 0 or > 23 || m is < 0 or > 59)
            throw new InvalidDataException($"shiftStartClock '{hhmm}' 은 HH:mm 형식이어야 합니다(예: 07:00).");
        return h * 3600 + m * 60;
    }

    static long Mod(long a, long n) => ((a % n) + n) % n;
}
