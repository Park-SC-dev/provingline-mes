using FactorySim.Line.Machines;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line.Events;

/// <summary>
/// Notching die changes (process-units chapter 9, J22) [가정]: MES's TOOL_LIMIT refusal is the trigger (MES counts the strokes). The notcher stops asking, and as soon
/// as nothing is in it is down toolChangeS (1 h), then reports ToolChanged with the next die of its own in config tools[] order (DIE-C1-A → B → C) and the burr of
/// the first article off it (uniform in firstArticleBurrUm, from the machine's event stream); MES retires the old die, mounts the new one and records the first
/// article. The next Track-in names the new die. A notcher with no stored die left stays stopped and says so in the event log (a line, tool_none).
/// </summary>
public static class ToolChanges
{
    /// <summary>The die change time is over.</summary>
    public const string Done = "tool_done";

    /// <summary>The reason of a change MES asked for (mdm.reason_codes TOOL-PM), as the report carries it.</summary>
    public const string Reason = "TOOL-PM";

    /// <summary>The die on the notcher: the one it changed to last, or config tools[].mounted.</summary>
    public static string Mounted(LineMachine m) => m.Model.Tool ?? m.Line.Config.MountedTools.GetValueOrDefault(m.Code)
        ?? throw new InvalidOperationException($"{m.Code} 에 장착 금형이 없습니다(config tools).");

    /// <summary>The die after the mounted one in this notcher's config order, or null when it was the last.</summary>
    public static string? Next(LineMachine m)
    {
        var dies = m.Line.Config.Tools.TryGetValue(m.Code, out var d) ? d : [];
        var at = dies.ToList().IndexOf(Mounted(m));
        return at >= 0 && at + 1 < dies.Count ? dies[at + 1] : null;
    }

    public static bool TryStart(LineMachine m)
    {
        if (!m.CanReport) return false;
        m.Model.ToolDue = false;
        if (Next(m) is null)
        {
            m.Model.Down = LineMachine.DownNoTool;
            m.Line.Log(m.Code, "tool_none", Mounted(m), "", "", new { m.Line.Now, Mounted = Mounted(m) });
            return true;
        }
        m.Model.Down = LineMachine.DownTool;
        m.Line.Scheduler.Schedule(m.Line.Now + m.Line.Config.Events!.ToolChangeS, Done, m.Code);
        return true;
    }

    public static bool TryFinish(LineMachine m)
    {
        if (!m.CanReport) return false;
        var next = Next(m)!;
        var ev = m.Line.Config.Events!;
        var burr = Math.Round(ev.BurrMinUm + Breakdowns.Stream(m.Line, m.Code).NextDouble() * (ev.BurrMaxUm - ev.BurrMinUm), 3, MidpointRounding.AwayFromZero);
        if (!m.TryReport(PlcMap.ResultToolChanged, Reason, next, burr)) throw new InvalidOperationException($"{m.Code}: 금형 교체 보고를 받지 않았습니다.");
        m.Model.Tool = next;
        m.BackUp();
        return true;
    }
}
