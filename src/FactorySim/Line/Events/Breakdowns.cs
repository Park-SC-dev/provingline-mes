using FactorySim.Kernel;
using FactorySim.Line.Machines;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Events;

/// <summary>
/// Breakdowns (process-units chapter 9, J22, J41) [가정]: the roll, batch and single machines and the cranes (every handshake machine that is not long: 39 on
/// line 1 with DEG-4; the long-stay bundles and the charge racks never break in M1) run an exponential time with mean mtbfS (40 h) from the start or from the last repair; when it is up the machine breaks at the first
/// moment nothing is in it (J22: never in the middle of a run), raises an alarm of its type's table (config alarms), and clears it mttrS (1 h) later. Each machine
/// draws from its own stream equipment:{code}:events, never from its instrument's (equipment:{code}): a breakdown moves no measured value.
/// </summary>
public static class Breakdowns
{
    /// <summary>The run time is up (the machine breaks when it is next empty); the repair is done (the alarm is cleared when the machine can report).</summary>
    public const string Due = "alarm_due", Repaired = "alarm_clear";

    public static bool Eligible(EquipmentConfig e) => e.Handshake && e.Type is "roll" or "batch" or "single" or "logistics";

    /// <summary>The machine's stream for everything that is not a measurement.</summary>
    public static RngStream Stream(FactoryLine line, string code) => line.Rng.Get($"equipment:{code}:events");

    /// <summary>An exponential time with this mean, in whole seconds, at least 1 (one draw).</summary>
    public static long Exponential(RngStream s, long mean) => Math.Max(1, (long)Math.Round(-mean * Math.Log(1.0 - s.NextDouble()), MidpointRounding.AwayFromZero));

    /// <summary>Plans the machine's next breakdown from now, when the line has breakdowns and the machine is one that breaks.</summary>
    public static void Plan(LineMachine m)
    {
        if (m.Line.Config.Events?.MtbfS is not { } mtbf || !Eligible(m.Config)) return;
        m.Line.Scheduler.Schedule(m.Line.Now + Exponential(Stream(m.Line, m.Code), mtbf), Due, m.Code);
    }

    /// <summary>The run time was up: an alarm now, if the machine is empty and its handshake free; otherwise nothing and it is asked again.</summary>
    public static bool TryRaise(LineMachine m)
    {
        if (!m.CanReport) return false;
        var codes = m.Line.Config.Alarms.TryGetValue(m.Config.Type, out var c) && c.Count > 0 ? c
            : throw new InvalidOperationException($"{m.Code}: 설비 유형 {m.Config.Type} 의 경보 코드가 config alarms 에 없습니다.");
        var code = codes[Stream(m.Line, m.Code).NextInt(codes.Count)];
        if (!m.TryReport(PlcMap.ResultAlarmRaised, code)) throw new InvalidOperationException($"{m.Code}: 보고할 수 있다던 설비가 경보 보고를 받지 않았습니다.");
        m.Model.FailDue = false;
        m.Model.Down = LineMachine.DownAlarm;
        m.Model.AlarmCode = code;
        m.Line.Scheduler.Schedule(m.Line.Now + m.Line.Config.Events!.MttrS, Repaired, m.Code, Canonical.Json(new { code }));
        return true;
    }

    /// <summary>The repair is done: the alarm is cleared and the next breakdown planned from now.</summary>
    public static bool TryClear(LineMachine m)
    {
        if (!m.CanReport) return false;
        if (!m.TryReport(PlcMap.ResultAlarmCleared, m.Model.AlarmCode)) throw new InvalidOperationException($"{m.Code}: 경보 복귀 보고를 받지 않았습니다.");
        m.Model.Down = null;
        m.Model.EndDue = false;
        m.Model.AlarmCode = null;
        Plan(m);
        return true;
    }
}
