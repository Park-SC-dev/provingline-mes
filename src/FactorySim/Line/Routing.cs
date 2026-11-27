using System.Text.RegularExpressions;

namespace FactorySim.Line;

/// <summary>What a location code stands for: the machine it belongs to and its place there (slot), REST (a rest place, no machine) or the dock (the exit).</summary>
public sealed record Place(string? Equipment, int Slot, bool Rest, bool Dock)
{
    /// <summary>The name a crane's serves uses for the place (config cranes[].serves): the machine's code, or REST, or the dock's code.</summary>
    public string Zone(string code) => Equipment ?? (Rest ? "REST" : code);
}

/// <summary>
/// Where trays go, from config alone (FactorySim reads no MES table): the location codes of db/seed/line1.sql (`{code}-PORT`, `PRE-0001`, `RACK-01-P03`,
/// `HT-0001`, `RT-0001`, `REST-01`, `WH-0001`, `DOCK-1`), which crane serves a move (J40: both ends in one crane's serves), and the rest before P20
/// (process-units chapter 5: a wait whose window counts from the operation right before, with no process of its own, is spent on a REST place, as MES Dispatch does).
/// </summary>
public static partial class Routing
{
    /// <summary>Position prefixes of the long location bundles (config locations[]: pattern and equipment).</summary>
    static readonly Dictionary<string, string> Bundles = new(StringComparer.Ordinal) { ["PRE"] = "AGE-PRE", ["HT"] = "AGE-HT", ["RT"] = "AGE-RT", ["WH"] = "WH-1" };

    public static Place Parse(string location)
    {
        if (location.EndsWith("-PORT", StringComparison.Ordinal)) return new(location[..^5], 1, false, false);
        if (Rack().Match(location) is { Success: true } r) return new($"RACK-{r.Groups[1].Value}", int.Parse(r.Groups[2].Value), false, false);
        if (Numbered().Match(location) is { Success: true } m)
        {
            var prefix = m.Groups[1].Value;
            if (prefix == "REST") return new(null, int.Parse(m.Groups[2].Value), true, false);
            if (prefix == "DOCK") return new(null, 0, false, true);
            if (Bundles.TryGetValue(prefix, out var equipment)) return new(equipment, int.Parse(m.Groups[2].Value), false, false);
        }
        throw new InvalidOperationException($"위치 코드 '{location}' 를 모릅니다. db/seed/line1.sql 의 위치 규칙(PORT, PRE, RACK, HT, RT, REST, WH, DOCK)에 맞지 않습니다.");
    }

    public static string PortOf(string equipment) => equipment + "-PORT";

    /// <summary>The tray waits on a REST place before op: the window of op counts from the operation right before it on the route, with a minimum.</summary>
    public static bool RestsBefore(LineConfig line, int op) =>
        line.WaitFor(op) is { MinS: > 0 } w && line.Route.Contains(w.WaitFromOp) && line.NextOp(w.WaitFromOp) == op && line.MachinesFor(op).All(m => m.Type == "single");

    /// <summary>
    /// The crane that serves a move from a place to where the tray goes next: a machine of op, a REST place (rest), or the dock (op is the shipping step).
    /// The first crane, in code order, whose serves hold both ends. Null: no crane does (a conveyor move, or a configuration fault).
    /// </summary>
    public static string? CraneFor(LineConfig line, string fromZone, int op, bool rest)
    {
        IEnumerable<string> ends = rest ? ["REST"] : IsShipping(line, op) ? ["DOCK-1"] : line.MachinesFor(op).Select(m => m.Code);
        var to = ends.ToList();
        return line.CraneServes.Keys.Order(StringComparer.Ordinal).FirstOrDefault(c => line.CraneServes[c].Contains(fromZone) && to.Any(line.CraneServes[c].Contains));
    }

    /// <summary>The shipping step: the one a crane, not a machine, works (P25, CRN-W1 qualified, J21).</summary>
    public static bool IsShipping(LineConfig line, int op) => line.MachinesFor(op).All(m => m.Type == "logistics") && line.MachinesFor(op).Any();

    [GeneratedRegex(@"^RACK-(\d+)-P(\d+)$")]
    private static partial Regex Rack();

    [GeneratedRegex(@"^([A-Z]+)-(\d+)$")]
    private static partial Regex Numbered();
}
