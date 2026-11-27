using System.Text.Json.Nodes;
using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Line.Events;
using FactorySim.Lockstep;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>
/// Task 11, realism events on line 1 (process-units chapter 9, J22, J41): shifts slow the manned machines around a change; breakdowns come only to an empty
/// machine and about every 40 hours; PM_DUE and TOOL_LIMIT refusals turn into a PM and a die change, reported to MES, after which the machine is let in again;
/// and none of it moves a measured value, because events draw from their own stream. Scripted MES answers, no database.
/// </summary>
public class RealismTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string F(string line, int i) => line.Split('|')[i];
    static long Tick(string line) => long.Parse(F(line, 0));

    /// <summary>
    /// line1-ci with line 1's own events block (the 1 h repair, 2 h PM and 1 h die change; line1-ci divides those by 100) and the given breakdown interval
    /// (null: no breakdowns), written to a file of its own.
    /// </summary>
    /// <param name="physics">false: the line without its physics block, values from SimpleDistributionModel only.</param>
    internal static ScenarioConfig Line1ci(long seed, long until, long? mtbfS, long? trays = null, bool physics = true)
    {
        var root = JsonNode.Parse(File.ReadAllText(LineConfig.PathFor("line1-ci")))!;
        if (!physics) root.AsObject().Remove("physics");
        root["events"] = JsonNode.Parse(File.ReadAllText(LineConfig.PathFor("line1")))!["events"]!.DeepClone();
        root["events"]!["mtbfS"] = mtbfS is { } v ? JsonValue.Create(v) : null;
        var dir = Path.Combine(Path.GetTempPath(), "vgf-realism-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "line1-ci.json");
        File.WriteAllText(path, root.ToJsonString());
        return new ScenarioConfig("line1-ci", seed, path, until) { Trays = trays };
    }

    /// <summary>
    /// J22 from the outside: the runs open on each machine counted from the event log (a Track-in or move request allowed opens one, its Track-out or put
    /// closes it), and no equipment report while one is open. Returns how many report lines there were.
    /// </summary>
    internal static int AssertNoReportInsideARun(IReadOnlyList<string> lines)
    {
        var open = new Dictionary<string, int>();
        var reports = 0;
        foreach (var l in lines)
        {
            var (eq, kind, decision) = (F(l, 2), F(l, 3), F(l, 6));
            if (kind is "track_in" or "move_request" && decision == "ALLOW") open[eq] = open.GetValueOrDefault(eq) + 1;
            else if (kind is "track_out" or "move_done") open[eq] = open.GetValueOrDefault(eq) - 1;
            else if (kind == "equipment_report")
            {
                reports++;
                Assert.True(open.GetValueOrDefault(eq) == 0, $"{eq}: 실행 {open.GetValueOrDefault(eq)}개가 열려 있는데 보고했습니다: {l}");
            }
        }
        return reports;
    }

    /// <summary>Factory second of a clock time: factory 0 is day 1 07:00 (J23).</summary>
    static long At(int day, int hh, int mm) => (day - 1) * 86_400L + hh * 3600 + mm * 60 - 7 * 3600;

    /// <summary>
    /// Review Focus 2: 90 % speed from 30 minutes before a change to 30 minutes after it, at 07:00 and 19:00 (factory 0 and 43,200), every day; 1.0 outside.
    /// The line takes the same rule from config/line1.json (shiftStartClock 07:00, 0.9, 1,800 s), and a 960 s stacking run that starts in the window takes 1,067 s.
    /// </summary>
    [Fact]
    public async Task Shift_speed_slows_within_30_minutes_of_change()
    {
        Assert.Equal(0.9, Shifts.SpeedFactor(0)); // factory 0 = 07:00, the start of crew A
        foreach (var day in new[] { 1, 2, 9 })
            foreach (var hh in new[] { 7, 19 })
            {
                Assert.Equal(1.0, Shifts.SpeedFactor(At(day, hh - 1, 29)));
                Assert.Equal(0.9, Shifts.SpeedFactor(At(day, hh - 1, 30)));
                Assert.Equal(0.9, Shifts.SpeedFactor(At(day, hh, 0)));
                Assert.Equal(0.9, Shifts.SpeedFactor(At(day, hh, 29)));
                Assert.Equal(1.0, Shifts.SpeedFactor(At(day, hh, 30)));
                Assert.Equal(0.9, Shifts.SpeedFactor(At(day, hh, 30) - 1)); // 07:29:59
                Assert.Equal(1.0, Shifts.SpeedFactor(At(day, hh - 1, 30) - 1)); // 06:29:59
            }
        Assert.Equal(1.0, Shifts.SpeedFactor(At(1, 13, 0)));
        Assert.Equal(1.0, Shifts.SpeedFactor(At(2, 1, 0)));
        Assert.Equal(43_200, Shifts.ShiftS);

        foreach (var name in new[] { "line1", "line1-ci" })
        {
            var config = LineConfig.Load(LineConfig.PathFor(name));
            Assert.Equal((Shifts.FactoryZeroClockS, Shifts.SlowFactor, Shifts.SlowWindowS), (config.ShiftStartClockS, config.Events!.ShiftSlowFactor, config.Events.ShiftSlowWindowS));
        }
        Assert.Equal(1067, Shifts.Slowed(960, Shifts.SpeedFactor(0)));
        Assert.Equal(960, Shifts.Slowed(960, Shifts.SpeedFactor(At(1, 12, 0))));
        // Another shift start moves the windows with it.
        Assert.Equal(0.9, Shifts.SpeedFactor(At(1, 8, 0), Shifts.ClockSeconds("08:00"), 0.9, 1800));
        Assert.Equal(1.0, Shifts.SpeedFactor(At(1, 7, 0), Shifts.ClockSeconds("08:00"), 0.9, 1800));

        // On the line: both mixers start at 07:00, inside the window, so their 14,400 s batch takes 16,000 s.
        await using var f = LockstepFactory.Start(Line1ci(1, 16_500, mtbfS: null), new ScriptedLineMes(), NoLedger.Instance);
        await f.RunAsync(ct: Ct);
        Assert.Equal(new[] { ("MIX-A1", 16_000L), ("MIX-C1", 16_000L) },
            f.Events.Lines.Where(l => F(l, 3) == "track_out" && F(l, 2).StartsWith("MIX", StringComparison.Ordinal)).Select(l => (F(l, 2), Tick(l))).Order());
    }

    /// <summary>
    /// J22, J41: 20 factory days of line 1 (no trays, so the electrode machines work batch by batch and the others mostly stand). The machines that break
    /// (every handshake machine that is not long: roll, batch, single, cranes; 39 with DEG-4) all break, the long-stay bundles and the racks never; every
    /// alarm and clear is reported while the machine has no run in; a repair takes exactly 1 h. Two means: the planned interval (repair, or factory 0, to the
    /// breakdown coming due: the drawn exponential alone) is 40 h ± 5 %; the observed time between failures (time up / failures, clear to next alarm) is 40 h
    /// ± 10 %, and never below the planned one, because a due breakdown waits for the machine to be empty (J22).
    /// </summary>
    [Fact]
    public async Task Breakdown_only_when_idle_and_mtbf_about_40h()
    {
        const long until = 20 * 86_400;
        var mes = new ScriptedLineMes();
        await using var f = LockstepFactory.Start(Line1ci(7, until, mtbfS: 144_000, trays: 0), mes, NoLedger.Instance);
        await f.RunAsync(ct: Ct);

        var config = f.Line.Config;
        var breaking = config.Equipment.Where(Breakdowns.Eligible).Select(e => e.Code).ToHashSet();
        // J41 from config: every machine with a handshake except the long ones (and the tanks, which have none)
        Assert.Equal(config.Equipment.Where(e => e.Handshake && e.Type != "long").Select(e => e.Code).Order(), breaking.Order());
        Assert.Equal(new[] { "batch", "logistics", "roll", "single" }, breaking.Select(c => config.Machine(c).Type).Distinct().Order());
        Assert.All(mes.Reports, r => Assert.Contains(r.Kind, new[] { ReportKinds.AlarmRaised, ReportKinds.AlarmCleared }));
        Assert.Equal(breaking.Order(), mes.Reports.Select(r => r.EquipmentCode).Distinct().Order());

        Assert.Equal(mes.Reports.Count, AssertNoReportInsideARun(f.Events.Lines));
        Assert.Contains(f.Events.Lines, l => F(l, 2) == "VD-1" && F(l, 3) == "track_in" && F(l, 6) == "ALLOW"); // the dryers really ran in between

        double up = 0;
        var failures = 0;
        foreach (var code in breaking)
        {
            var mine = mes.Reports.Where(r => r.EquipmentCode == code).ToList();
            long since = 0;
            for (var i = 0; i < mine.Count; i++)
            {
                var r = mine[i];
                if (r.Kind == ReportKinds.AlarmRaised)
                {
                    up += r.FactoryTs - since;
                    failures++;
                    var cleared = i + 1 < mine.Count ? mine[i + 1] : null;
                    if (cleared is null) { since = until; break; }
                    Assert.Equal((ReportKinds.AlarmCleared, r.Code, r.FactoryTs + 3600), (cleared.Kind, cleared.Code, cleared.FactoryTs));
                    Assert.Contains(r.Code, config.Alarms[config.Machine(code).Type]);
                }
                else since = r.FactoryTs;
            }
            if (since < until) up += until - since;
        }
        var mtbfH = up / failures / 3600;
        Assert.InRange(mtbfH, 36.0, 44.0);
        Assert.InRange(failures, breaking.Count * 8, breaking.Count * 16);

        // The planned interval: from factory 0 or the AlarmCleared to the alarm_due line, which is the drawn time alone.
        var planned = new List<long>();
        foreach (var code in breaking)
        {
            long from = 0;
            foreach (var l in f.Events.Lines.Where(l => F(l, 2) == code && F(l, 3) is Breakdowns.Due || F(l, 2) == code && F(l, 3) == "equipment_report" && F(l, 4) != ReportKinds.PmStarted))
            {
                if (F(l, 3) == Breakdowns.Due) planned.Add(Tick(l) - from);
                else from = Tick(l); // a report line: the raise sets nothing, the clear (the later of the pair) is the start of the next interval
            }
        }
        var plannedH = planned.Average() / 3600;
        Assert.True(planned.Count >= failures - breaking.Count, $"계획 간격 {planned.Count}개, 고장 {failures}번");
        Assert.InRange(plannedH, 38.0, 42.0);
        Assert.True(mtbfH >= plannedH, $"관측 {mtbfH:F2} h < 계획 {plannedH:F2} h");
    }

    /// <summary>
    /// Carry item 2: MES refuses MIX-C1's first batch with PM_DUE. The mixer, empty, reports PmStarted at once, asks for nothing for 2 h, reports PmDone and is let
    /// in with the next Track-in in that same second. Before Task 11 it asked again every hour.
    /// </summary>
    [Fact]
    public async Task Pm_due_reject_triggers_pm_then_retry()
    {
        var mes = new ScriptedLineMes();
        var refused = false;
        mes.TrackIn = r =>
        {
            if (r.EquipmentCode != "MIX-C1" || refused) return ScriptedLineMes.Allow(r.TxnId);
            refused = true;
            return ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.PmDue);
        };
        await using var f = LockstepFactory.Start(Line1ci(1, 8000, mtbfS: null), mes, NoLedger.Instance);
        await f.RunAsync(ct: Ct);

        var mixer = f.Events.Lines.Where(l => F(l, 2) == "MIX-C1" && F(l, 3) is "track_in" or "equipment_report" or "track_out")
            .Select(l => (Tick(l), F(l, 3), F(l, 4), F(l, 6))).ToList();
        Assert.Equal(new[]
        {
            (0L, "track_in", "LOT-SLY-C-000002", "REJECT"), // pole A's batch was numbered first at second 0
            (0L, "equipment_report", ReportKinds.PmStarted, "ACCEPT"),
            (7200L, "equipment_report", ReportKinds.PmDone, "ACCEPT"),
            (7200L, "track_in", "LOT-SLY-C-000003", "ALLOW"), // a refused batch's number is a gap, never reused
        }, mixer.Take(4));
        Assert.Equal([ReportKinds.PmStarted, ReportKinds.PmDone], mes.Reports.Where(r => r.EquipmentCode == "MIX-C1").Select(r => r.Kind));
        Assert.Null(f.Line.MachineOf("MIX-C1").Model.Down);
        // review Minor 5: the PM, not the old hourly retry, decides when the mixer asks again, so no wake is planned for 3,600 s
        Assert.DoesNotContain(f.Events.Lines, l => F(l, 3) == "wake" && Tick(l) == 3600);
        Assert.Equal("MIX-A1", Assert.Single(f.Events.Lines, l => F(l, 3) == "track_in" && Tick(l) == 0 && F(l, 6) == "ALLOW" && F(l, 2).StartsWith("MIX", StringComparison.Ordinal)).Split('|')[2]);
    }

    /// <summary>
    /// [가정] PM_DUE on a dryer's first roll: the batch is given back (the rolls not yet asked for go back in their order, behind the refused one), so the dryer is
    /// empty and its PM starts at once; the other dryer takes the same sixteen, in the same order, when the refused roll may ask again an hour later.
    /// </summary>
    [Fact]
    public async Task Pm_due_on_a_dryer_gives_its_batch_back()
    {
        var mes = new ScriptedLineMes();
        mes.TrackIn = r => r.EquipmentCode == "VD-1" && !mes.Reports.Any(x => x.EquipmentCode == "VD-1") ? ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.PmDue) : ScriptedLineMes.Allow(r.TxnId);
        await using var f = LockstepFactory.Start(Line1ci(1, 8000, mtbfS: null), mes, NoLedger.Instance);
        var rolls = Enumerable.Range(1, LineConfig.DryBatchRolls).Select(n => $"SLIT-C-9{n:D5}").ToList();
        foreach (var code in rolls)
        {
            f.Line.State.Items[code] = new ItemState { Code = code, Kind = "slit", Pole = "C", Lot = "LOT-" + code, Op = 6 };
            f.Line.Enqueue("6:C", code, 0);
        }
        await f.RunAsync(ct: Ct);

        var vd1 = f.Events.Lines.Where(l => F(l, 2) == "VD-1" && F(l, 3) is "track_in" or "equipment_report").Select(l => (Tick(l), F(l, 3), F(l, 4), F(l, 6))).ToList();
        Assert.Equal(new[]
        {
            (0L, "track_in", "LOT-" + rolls[0], "REJECT"),
            (0L, "equipment_report", ReportKinds.PmStarted, "ACCEPT"),
            (7200L, "equipment_report", ReportKinds.PmDone, "ACCEPT"),
        }, vd1);
        var vd2 = f.Events.Lines.Where(l => F(l, 2) == "VD-2" && F(l, 3) == "track_in").Select(l => (Tick(l), F(l, 4), F(l, 6))).ToList();
        Assert.Equal(rolls.Select(r => (3600L, "LOT-" + r, "ALLOW")), vd2);
    }

    /// <summary>
    /// Review Minor 6 [가정]: PM_DUE in the middle of a dryer batch (MES lets the first five rolls in, refuses the sixth). The five dry as a short batch, the
    /// eleven not yet asked for go back in their order behind the refused sixth, and the PM starts when the short batch is out, not before.
    /// </summary>
    [Fact]
    public async Task Pm_due_in_the_middle_of_a_dryer_batch_dries_a_short_batch_first()
    {
        var mes = new ScriptedLineMes();
        var asked = 0;
        mes.TrackIn = r =>
        {
            if (r.EquipmentCode != "VD-1") return ScriptedLineMes.Allow(r.TxnId);
            asked++;
            return asked == 6 ? ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.PmDue) : ScriptedLineMes.Allow(r.TxnId);
        };
        await using var f = LockstepFactory.Start(Line1ci(1, 80_000, mtbfS: null), mes, NoLedger.Instance);
        var rolls = Enumerable.Range(1, LineConfig.DryBatchRolls).Select(n => $"SLIT-C-9{n:D5}").ToList();
        foreach (var code in rolls)
        {
            f.Line.State.Items[code] = new ItemState { Code = code, Kind = "slit", Pole = "C", Lot = "LOT-" + code, Op = 6 };
            f.Line.Enqueue("6:C", code, 0);
        }
        await f.RunAsync(stop: x => x.Line.Scheduler.Peek()?.Tick > 0, ct: Ct); // second 0 only
        Assert.Equal(rolls.Skip(5), f.Line.Queue("6:C")); // the refused sixth first, then the rest in their order
        Assert.Equal(5, f.Line.MachineOf("VD-1").Model.Slots.Count);
        Assert.True(f.Line.MachineOf("VD-1").Model.PmDue);
        await f.RunAsync(ct: Ct);

        var vd1 = f.Events.Lines.Where(l => F(l, 2) == "VD-1" && F(l, 3) is "track_in" or "track_out" or "equipment_report").Select(l => (Tick(l), F(l, 3), F(l, 6))).ToList();
        var outs = vd1.Where(x => x.Item2 == "track_out").ToList();
        Assert.Equal(5, outs.Count);
        Assert.Equal(5, vd1.Count(x => x.Item2 == "track_in" && x.Item3 == "ALLOW"));
        var started = vd1.First(x => x.Item2 == "equipment_report");
        Assert.Equal(outs[^1].Item1, started.Item1); // PmStarted in the second the last roll came out
        Assert.True(vd1.IndexOf(started) > vd1.IndexOf(outs[^1]));
        Assert.Equal([ReportKinds.PmStarted, ReportKinds.PmDone], mes.Reports.Where(r => r.EquipmentCode == "VD-1").Select(r => r.Kind));
        Assert.Equal(started.Item1 + 7200, mes.Reports.Single(r => r.EquipmentCode == "VD-1" && r.Kind == ReportKinds.PmDone).FactoryTs);
    }

    /// <summary>
    /// Carry item 3: MES refuses NOTCH-C1 with TOOL_LIMIT on its die DIE-C1-A. The notcher, empty, is down 1 h (the other cathode notcher takes the next roll),
    /// then reports ToolChanged with its next stored die DIE-C1-B and the first article's burr (TOOL-PM), and the refused roll is let in on DIE-C1-B.
    /// </summary>
    [Fact]
    public async Task Tool_limit_reject_triggers_change_and_first_article()
    {
        var mes = new ScriptedLineMes();
        var asked = new List<TrackInRequest>();
        mes.TrackIn = r =>
        {
            if (r.OpId == 7) asked.Add(r);
            return r.EquipmentCode == "NOTCH-C1" && r.ToolCode == "DIE-C1-A" ? ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.ToolLimit) : ScriptedLineMes.Allow(r.TxnId);
        };
        await using var f = LockstepFactory.Start(Line1ci(1, 5000, mtbfS: null), mes, NoLedger.Instance);
        foreach (var n in new[] { 1, 2 })
        {
            var code = $"SLIT-C-9{n:D5}";
            f.Line.State.Items[code] = new ItemState { Code = code, Kind = "slit", Pole = "C", Lot = "LOT-" + code, Op = 7 };
            f.Line.Enqueue("7:C", code, 0);
        }
        await f.RunAsync(ct: Ct);

        Assert.Equal(new[]
        {
            (0L, "NOTCH-C1", "DIE-C1-A", "LOT-COIL-C-000001"), // the first roll's new coil, refused: TOOL_LIMIT
            (0L, "NOTCH-C2", "DIE-C2-A", "LOT-COIL-C-000002"),
            (3600L, "NOTCH-C1", "DIE-C1-B", "LOT-COIL-C-000001"), // the same roll and coil number, on the new die
        }, asked.Select(r => (r.FactoryTs, r.EquipmentCode, r.ToolCode ?? "", r.LotCode)));
        var change = Assert.Single(mes.Reports);
        Assert.Equal(("NOTCH-C1", ReportKinds.ToolChanged, "DIE-C1-B", ToolChanges.Reason, 3600L), (change.EquipmentCode, change.Kind, change.ToolCode, change.Code, change.FactoryTs));
        Assert.InRange(change.FirstArticleBurrUm!.Value, 2.0, 7.0);
        Assert.Equal("ALLOW", F(f.Events.Lines.Last(l => F(l, 2) == "NOTCH-C1" && F(l, 3) == "track_in"), 6));
        Assert.Equal("DIE-C1-B", f.Line.MachineOf("NOTCH-C1").Model.Tool);
        // the report came between the end of the change and the Track-in, in the same second
        var lines = f.Events.Lines.Where(l => F(l, 2) == "NOTCH-C1" && Tick(l) == 3600).Select(l => F(l, 3)).ToList();
        Assert.True(lines.IndexOf(ToolChanges.Done) < lines.IndexOf("equipment_report") && lines.IndexOf("equipment_report") < lines.IndexOf("track_in"), string.Join(", ", lines));
    }

    /// <summary>
    /// checkpoint.md section 1, process-units chapter 9: the same trays through HIPOT, TAB, PKG and FILL, once without breakdowns and once with one every hour on
    /// average. The runs differ (alarms, and trays meet other machines at other times), yet every machine's nth measured value is the same in both, because the
    /// events draw from equipment:{code}:events and the instrument from equipment:{code}.
    /// M2: the trays are put straight on P09 with no stacks behind them, and with the cell physics a value also depends on which stack it is (a tray that meets
    /// another machine brings other stacks), so this runs the line without its physics block: what it shows is the instrument stream's independence. The
    /// physics' own streams are keyed by the stack, tray and lot codes (PhysicsTests.Phys_Crn_SameStack) and drawn by no event.
    /// </summary>
    [Fact]
    public async Task Instrument_stream_unaffected_by_events()
    {
        async Task<(ScriptedLineMes Mes, string Hash, IReadOnlyList<string> Lines)> Run(long? mtbfS)
        {
            var mes = new ScriptedLineMes();
            await using var f = LockstepFactory.Start(Line1ci(3, 8 * 3600, mtbfS, physics: false), mes, NoLedger.Instance);
            for (var n = 1; n <= 120; n++)
            {
                var tray = $"T-{9000 + n:D5}";
                f.Line.State.Trays[tray] = new TrayState { Code = tray, Lot = "LOT-" + tray, Op = 9, Positions = [.. Enumerable.Range(1, 24)] };
                f.Line.Enqueue("9", tray, 0);
            }
            await f.RunAsync(ct: Ct);
            return (mes, f.Events.Hash, f.Events.Lines.ToList());
        }

        var off = await Run(null);
        var on = await Run(3600);
        Assert.Empty(off.Mes.Reports);
        // review Minor 4: J22 on a run with trays in the single machines and a breakdown every hour on average: no report while a tray is in
        Assert.Equal(on.Mes.Reports.Count, AssertNoReportInsideARun(on.Lines));
        Assert.NotEqual(off.Hash, on.Hash);
        Assert.True(on.Mes.Reports.Count(r => r.Kind == ReportKinds.AlarmRaised && r.EquipmentCode is "HIPOT-1" or "HIPOT-2" or "TAB-1" or "TAB-2" or "PKG-1" or "PKG-2") >= 6,
            "측정하는 설비에 고장이 충분히 나지 않았습니다");

        static Dictionary<string, List<double>> Values(ScriptedLineMes mes) => mes.TrackOuts.GroupBy(t => t.EquipmentCode)
            .ToDictionary(g => g.Key, g => g.SelectMany(t => t.Cells ?? []).Select(c => c.ValueNum!.Value).ToList())
            .Where(kv => kv.Value.Count > 0).ToDictionary(); // the mixers and electrode machines measure nothing in M1
        var a = Values(off.Mes);
        var b = Values(on.Mes);
        Assert.Equal(a.Keys.Order(), b.Keys.Order());
        foreach (var (code, values) in a)
        {
            var n = Math.Min(values.Count, b[code].Count);
            Assert.True(n >= 24, $"{code}: 측정값 {n}개");
            Assert.Equal(values.Take(n), b[code].Take(n));
        }
        Assert.True(a["HIPOT-1"].Count + a["HIPOT-2"].Count >= 120 * 24 * 0.9);
        // the trays did meet other machines: some machine's count of values differs between the runs
        Assert.Contains(a, kv => kv.Value.Count != b[kv.Key].Count);
    }
}

/// <summary>The realism events on the shared line1-ci run with the real MES rules: MES takes every report, and the PM refusals turned into PMs.</summary>
[Collection(Line1ciCollection.Name)]
public class RealismLineTests(Line1ciRun run)
{
    static string F(string line, int i) => line.Split('|')[i];

    /// <summary>
    /// Every alarm, PM and die-change report the 72 h run sent was accepted; eqp.alarms holds one row per alarm raised, cleared unless the run ended inside its
    /// repair; every PM_DUE refusal (audit.track_in_decisions) was followed by a PM that MES closed or still has open on that machine; and no Track-in was refused
    /// EQUIPMENT_STATE (carry item 4: FactorySim asks nothing of a machine it reported down). The line's payload field is a hash, so the facts come from MES.
    /// </summary>
    [Fact]
    public async Task Line1ci_mes_accepts_every_event_report()
    {
        var lines = run.Rig.Lines;
        var reports = lines.Where(l => F(l, 3) == "equipment_report").ToList();
        Assert.NotEmpty(reports);
        Assert.All(reports, l => Assert.Equal("ACCEPT", F(l, 6)));
        var pm = reports.Where(l => F(l, 4) is ReportKinds.PmStarted or ReportKinds.PmDone).ToList();
        var tools = reports.Where(l => F(l, 4) == ToolChanges.Reason).ToList();
        var alarmLines = reports.Count - pm.Count - tools.Count;

        await using var c = await run.Rig.Db.OpenAsync();
        var (alarms, cleared) = await c.QuerySingleAsync<(long, long)>("SELECT count(*), count(cleared_at) FROM eqp.alarms");
        Assert.True(alarms > 0, "고장이 한 번도 나지 않았습니다");
        Assert.Equal(alarms + cleared, alarmLines);
        Assert.True(alarms - cleared <= run.Rig.Factory.Line.Config.Equipment.Count(Breakdowns.Eligible)); // at most one open alarm per machine that breaks
        // Task 11 ruling (a): no held tray was taken to a degasser, so no degasser refused a Track-in for a Hold and none is held by a parked tray
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM audit.track_in_decisions d JOIN mdm.equipment e USING (equipment_id) WHERE e.equipment_code LIKE 'DEG-%' AND d.primary_code = 'HOLD'
            """));
        Assert.All(run.Rig.Factory.Line.State.Parked, t => Assert.DoesNotContain("DEG-", run.Rig.Factory.Line.State.Trays[t].Location ?? ""));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.track_in_decisions WHERE primary_code = 'EQUIPMENT_STATE'"));
        var pmRefused = (await c.QueryAsync<string>("""
            SELECT DISTINCT e.equipment_code FROM audit.track_in_decisions d JOIN mdm.equipment e USING (equipment_id) WHERE d.primary_code = 'PM_DUE' ORDER BY 1
            """)).ToList();
        Assert.NotEmpty(pmRefused);
        foreach (var code in pmRefused)
            Assert.Contains(pm, l => F(l, 2) == code && F(l, 4) == ReportKinds.PmStarted);
        Assert.Equal(pm.Count(l => F(l, 4) == ReportKinds.PmDone), await c.ExecuteScalarAsync<long>("SELECT count(*) FROM eqp.pm_schedules WHERE done_at IS NOT NULL"));
    }
}
