using FactorySim.Line.Machines;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Events;

/// <summary>
/// Planned maintenance (process-units chapter 9, J22) [가정]: FactorySim keeps no PM calendar of its own (it reads no MES table); MES's PM_DUE refusal is the
/// trigger. The machine stops asking, and as soon as nothing is in it reports PmStarted (MES: scheduled_down), stays down pmS (2 h), reports PmDone (MES closes
/// the due eqp.pm_schedules row and returns it to work) and asks again at once. The PM renews the machine's wearing parts: its uses go back to 0 [가정].
/// </summary>
public static class Maintenance
{
    /// <summary>The PM time is over.</summary>
    public const string Done = "pm_done";

    public static bool TryStart(LineMachine m)
    {
        if (!m.CanReport) return false;
        if (!m.TryReport(PlcMap.ResultPmStarted, null)) throw new InvalidOperationException($"{m.Code}: PM 시작 보고를 받지 않았습니다.");
        m.Model.PmDue = false;
        m.Model.Down = LineMachine.DownPm;
        m.Line.Scheduler.Schedule(m.Line.Now + m.Line.Config.Events!.PmS, Done, m.Code);
        return true;
    }

    public static bool TryFinish(LineMachine m)
    {
        if (!m.CanReport) return false;
        if (!m.TryReport(PlcMap.ResultPmDone, null)) throw new InvalidOperationException($"{m.Code}: PM 끝 보고를 받지 않았습니다.");
        m.Model.Uses = 0; // the PM renews the wearing parts (P10's horn) [가정]
        m.BackUp();
        return true;
    }
}
