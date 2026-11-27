using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Lockstep;

namespace Sim.Tests;

/// <summary>
/// One line1-ci run of 72 factory hours (seed 1) on the real MES rules and a database of its own, shared by the tests that read it: the first stacking is about
/// 50 hours in [계산: four slurry batches of a pole, 8.8 h apart, then coating, calendering, slitting, 16 h of vacuum drying, notching], so by 72 hours every
/// equipment type has worked: single, long, cranes, the dock. Line 1 draws nothing at random before the first stack is measured.
/// </summary>
public sealed class Line1ciRun : IAsyncLifetime
{
    public const long Seed = 1;
    public const long Until = 72 * 3600;

    public LockstepRig Rig { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Rig = await LockstepRig.StartLineAsync(Seed, Until);
        await Rig.Factory.RunAsync();
    }

    public async ValueTask DisposeAsync() => await Rig.DisposeAsync();
}

[CollectionDefinition(Name)]
public sealed class Line1ciCollection : ICollectionFixture<Line1ciRun>
{
    public const string Name = "line1-ci 72h";
}

/// <summary>checkpoint.md section 1 for the M1 line: the same seed gives the same lines, a changed seed does not, same-tick events keep (tick, seq), and the releases.</summary>
[Collection(Line1ciCollection.Name)]
public class LineTests(Line1ciRun run)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string Field(string line, int index) => line.Split('|')[index];
    static void Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => Assert.True(EventHash.FirstDifference(a, b) is null, EventHash.FirstDifference(a, b));

    /// <summary>
    /// line1-ci, 72 factory hours, twice: the same lines, the same hash, the same MES records. Seed 1 runs on every commit (it is the shared run); seeds 2 and 3
    /// with PL_LONG=1. The run really reached the tray part of the line: otherwise two runs of electrode work alone would be equal and prove little.
    /// </summary>
    [Theory]
    [InlineData(1L)]
    [InlineData(2L)]
    [InlineData(3L)]
    public async Task Line1ci_same_seed_same_event_hash(long seed)
    {
        if (seed != Line1ciRun.Seed) Assert.SkipUnless(Environment.GetEnvironmentVariable("PL_LONG") == "1", "시드 2, 3 은 PL_LONG=1 에서만 돌립니다(공장 72시간 두 번).");
        await using var extra = seed == Line1ciRun.Seed ? null : await RunAsync(seed, Line1ciRun.Until);
        var one = extra ?? run.Rig;
        await using var two = await RunAsync(seed, Line1ciRun.Until);

        Same(one.Lines, two.Lines);
        Assert.Equal(one.Hash, two.Hash);
        Assert.Equal(await one.MesDigestAsync(), await two.MesDigestAsync());

        Assert.Contains(one.Lines, l => Field(l, 2).StartsWith("STK-", StringComparison.Ordinal) && Field(l, 3) == "track_out" && Field(l, 6) == "ACCEPT");
        Assert.Contains(one.Lines, l => Field(l, 2) == "AGE-RT" && Field(l, 3) == "track_out" && Field(l, 6) == "ACCEPT");
        Assert.Contains(one.Lines, l => Field(l, 2) == "CRN-W1" && Field(l, 3) == "move_done" && Field(l, 6) == "ACCEPT");
    }

    static async Task<LockstepRig> RunAsync(long seed, long until)
    {
        var rig = await LockstepRig.StartLineAsync(seed, until);
        await rig.Factory.RunAsync(ct: Ct);
        return rig;
    }

    /// <summary>
    /// The line1-ci neighbour of Changed_seed_changes_the_event_hash: another seed, the same 56 hours. On the real line (real MES, breakdowns on) the lines
    /// differ. The property behind it, line 1 draws nothing at random before the first measured stack except the breakdowns (the electrode part has no spread
    /// in M1 [가정]; Task 11 breakdowns draw from each machine's event stream), is checked on the same line with breakdowns off (scripted MES, line 1's event
    /// block with mtbfS null): there the first different line is at or after the first stack measurement. Task 11 review Minor 2: with breakdowns on, the first
    /// difference is a breakdown and everything after it moves, so the property can only be seen with them off. Since P2 Task 2 the electrode Track-outs carry
    /// seed-drawn summaries, so the first different line is such a Track-out's payload; the flow (all fields but the payload hash) differs, if at all, only from a stack on.
    /// </summary>
    [Fact]
    public async Task Line1ci_changed_seed_changes_the_event_hash()
    {
        const long until = 56 * 3600;
        await using var other = await RunAsync(Line1ciRun.Seed + 1, until);
        var mine = run.Rig.Lines.Where(l => long.Parse(Field(l, 0)) <= until).ToList();
        Assert.NotEqual(EventHash.Of(mine), EventHash.Of(other.Lines));

        async Task<List<string>> Quiet(long seed)
        {
            await using var f = LockstepFactory.Start(RealismTests.Line1ci(seed, until, mtbfS: null), new ScriptedLineMes(), NoLedger.Instance);
            await f.RunAsync(ct: Ct);
            return [.. f.Events.Lines];
        }
        var a = await Quiet(Line1ciRun.Seed);
        var b = await Quiet(Line1ciRun.Seed + 1);
        Assert.NotEqual(EventHash.Of(a), EventHash.Of(b));
        // the electrode Track-outs carry measured summaries (solids, loading, ...) drawn from the seed, so their payload hash (the last field) differs
        // from the first one on; what the factory did (every field but the payload hash) differs, if at all, only from the first stack measurement on
        static string Flow(string l) => l[..l.LastIndexOf('|')];
        var first = Enumerable.Range(0, Math.Min(a.Count, b.Count)).Where(i => Flow(a[i]) != Flow(b[i])).DefaultIfEmpty(Math.Min(a.Count, b.Count)).First();
        var firstStack = a.FindIndex(l => Field(l, 2).StartsWith("STK-", StringComparison.Ordinal) && Field(l, 3) == "finish");
        Assert.True(firstStack > 0, "56시간 안에 스택 측정이 없습니다");
        // every line before the first stack measurement that differs at all is an electrode Track-out (its summary payload), and there is at least one
        var early = Enumerable.Range(0, Math.Min(firstStack, Math.Min(a.Count, b.Count))).Where(i => a[i] != b[i]).ToList();
        Assert.NotEmpty(early);
        Assert.All(early, i => { Assert.Equal("track_out", Field(a[i], 3)); Assert.Matches("^(MIX|COAT|CAL|SLIT|VD|NOTCH)-", Field(a[i], 2)); });
        Assert.True(first >= firstStack, $"{first + 1}번째 줄부터 다릅니다. 첫 스택 측정은 {firstStack + 1}번째 줄입니다:\n  {a.ElementAtOrDefault(first)}\n  {b.ElementAtOrDefault(first)}");
    }

    /// <summary>
    /// Review Focus 1: at factory second 0 five machines act in one tick (both mixers on their released batches; HIPOT-1, TAB-1 and PKG-1 on three trays put on their
    /// conveyors). Events of one tick run by seq and each settles its machines in code order, every (tick, seq) is new and increasing, and two runs give the same
    /// line file. The neighbour runs the same tick in the other event order and gets other lines: the order is decided by (tick, seq), not by chance.
    /// </summary>
    [Fact]
    public async Task Same_tick_events_keep_tick_seq_order()
    {
        var newestFirst = Comparer<ScheduledEvent>.Create((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : b.Seq.CompareTo(a.Seq));
        var one = await SameTickRunAsync(null);
        var two = await SameTickRunAsync(null);
        var reversed = await SameTickRunAsync(newestFirst);

        Same(one, two);
        var keys = one.Select(l => (Tick: long.Parse(Field(l, 0)), Seq: long.Parse(Field(l, 1)))).ToList();
        Assert.Equal(keys.OrderBy(k => k.Tick).ThenBy(k => k.Seq), keys);
        Assert.Equal(keys.Count, keys.Select(k => k.Seq).Distinct().Count());
        var atZero = one.Where(l => Field(l, 0) == "0" && Field(l, 3) == "track_in").Select(l => Field(l, 2)).ToList();
        // The batch of pole A is planned before the batch of pole C at second 0: its event comes first, and in its settle the machines go in code order;
        // MIX-C1 starts in the settle of the second event.
        Assert.Equal(new[] { "HIPOT-1", "MIX-A1", "PKG-1", "TAB-1", "MIX-C1" }, atZero);
        Assert.NotEqual(EventHash.Of(one), EventHash.Of(reversed));
    }

    static async Task<IReadOnlyList<string>> SameTickRunAsync(IComparer<ScheduledEvent>? order)
    {
        await using var f = LockstepFactory.Start(ScenarioConfig.Named("line1-ci", 5, until: 900), new ScriptedLineMes(), NoLedger.Instance, order);
        foreach (var (tray, op) in new[] { ("T-09901", 9), ("T-09902", 10), ("T-09903", 11) })
        {
            var t = f.Line.State.Trays[tray] = new TrayState { Code = tray, Lot = "LOT-" + tray, Op = op, Positions = [.. Enumerable.Range(1, 24)] };
            // put straight on a later operation: its stacks are made here, as P08 would have (the cell physics measures P09 from them)
            f.Line.Physics!.Stacked(t, 9_000_001 + 24 * (op - 9), [.. Enumerable.Range(1, 24).Select(p => new CoilStack("COIL-C-999999", p))], 0);
            f.Line.Enqueue(op.ToString(), tray, 0);
        }
        await f.RunAsync(ct: Ct);
        return f.Events.Lines;
    }

    /// <summary>process-units chapter 2: an empty tray every 254 s [계산: 24 cells at 340 cells/h], 340 ± 1 in a factory day. No MES is needed to release trays.</summary>
    [Fact]
    public void Release_rates()
    {
        var scheduler = new Scheduler();
        var events = new EventLog(scheduler);
        var line = FactoryLine.Create(ScenarioConfig.Named("line1", 1), scheduler, NoLedger.Instance, events);
        while (scheduler.Peek() is { Tick: <= 86_400 }) line.Handle(scheduler.Take()!);

        var trays = events.Lines.Count(l => Field(l, 3) == FactoryLine.Arrive);
        Assert.InRange(trays, 339, 341);
        Assert.Equal(trays, line.Trays);
        Assert.Equal(6, events.Lines.Count(l => Field(l, 3) == FactoryLine.Batch)); // a batch per pole every 31,765 s: 0, 31,765, 63,530
    }

    /// <summary>J24: the M0 cycle on the M1 kernel (stacker-only): every tray Track-in, Start, Track-out, in that order, and a tray of 24 stacks with 24 readings.</summary>
    [Fact]
    public async Task Stacker_only_runs_the_m0_cycle()
    {
        await using var rig = await LockstepRig.StartAsync(units: 3);
        await rig.RunToEndAsync();

        string[] cycle = ["request", "track_in", "start", "start_report", "process_done", "finish", "track_out", "eject"];
        foreach (var n in new[] { 1, 2, 3 })
        {
            var lot = $"LOT-DEMO-{n:D5}";
            var mine = rig.Lines.Where(l => Field(l, 4) == lot && Field(l, 2) == "STK-01").ToList();
            Assert.Equal(cycle, mine.Select(l => Field(l, 3)));
            Assert.All(mine.Where(l => Field(l, 6).Length > 0), l => Assert.Contains(Field(l, 6), new[] { "ALLOW", "ACCEPT" }));
        }
        await using var c = await rig.Db.OpenAsync();
        var trays = (await c.QueryAsync<(string Lot, int Cells, int Good, int Ng, int Bound)>("""
            SELECT l.lot_code, (SELECT count(*)::int FROM wip.cell_results r WHERE r.run_id = s.run_id), s.qty_good, s.qty_ng,
                   (SELECT count(*)::int FROM wip.carrier_bindings b WHERE b.carrier_id = l.carrier_id AND b.to_at IS NULL)
            FROM wip.step_results s JOIN wip.lots l USING (lot_id) WHERE s.op_id = 8 ORDER BY l.lot_code
            """)).ToList();
        Assert.Equal(3, trays.Count);
        Assert.All(trays, t => Assert.Equal((24, 24, t.Good), (t.Cells, t.Good + t.Ng, t.Bound)));
        Assert.Equal(72, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.units WHERE unit_code LIKE 'STACK-%'"));
    }
}
