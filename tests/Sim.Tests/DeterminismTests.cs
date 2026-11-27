using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using Plant.Checkpoint;

namespace Sim.Tests;

/// <summary>
/// checkpoint.md section 6. The whole factory in lockstep mode: the machine, the kernel, the real MES rules on real PostgreSQL. Every test that asserts equality has a neighbour that shows
/// the same comparison failing when something is changed: a hash that ignored its inputs would pass the first and fail the second.
/// </summary>
public class DeterminismTests
{
    static string Field(string line, int index) => line.Split('|')[index];
    static int Count(IEnumerable<string> lines, string kind) => lines.Count(l => Field(l, 3) == kind);
    static void Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => Assert.True(EventHash.FirstDifference(a, b) is null, EventHash.FirstDifference(a, b));

    /// <summary>Three seeds, the chosen one and two others: equality on one seed alone could be luck of that seed. Across processes, demo_test compares two saves of one seed.</summary>
    [Theory]
    [InlineData(LockstepRig.Seed)]
    [InlineData(7L)]
    [InlineData(20261108L)]
    public async Task Lockstep_same_seed_same_event_hash(long seed)
    {
        await using var one = await LockstepRig.StartAsync(seed: seed);
        await using var two = await LockstepRig.StartAsync(seed: seed);
        await one.RunToEndAsync();
        await two.RunToEndAsync();

        Same(one.Lines, two.Lines);
        Assert.Equal(one.Hash, two.Hash);
        Assert.Equal(await one.MesDigestAsync(), await two.MesDigestAsync());

        // The run really happened: otherwise two empty runs would also be equal.
        Assert.Equal(LockstepRig.Units, Count(one.Lines, "eject"));
        Assert.Equal(LockstepRig.Units, one.Lines.Count(l => Field(l, 3) == "track_in" && Field(l, 6) == "ALLOW"));
        Assert.Equal(LockstepRig.Units, one.Lines.Count(l => Field(l, 3) == "start_report" && Field(l, 6) == "ACCEPT"));
        Assert.Equal(LockstepRig.Units, one.Lines.Count(l => Field(l, 3) == "track_out" && Field(l, 6) == "ACCEPT"));
    }

    /// <summary>
    /// The line file must say which unit each event belongs to. When an arrival and the end of a process fall on one tick, the arrival has the lower seq and runs first: the machine,
    /// stepped to that tick, ends the process and takes the next unit before the process end event is taken. Reading the machine then named the wrong unit.
    /// Each lot gets exactly one process_done, after its own start and at the tick of its own finish. On such a tick it comes after the finish, in (tick, seq) order.
    /// </summary>
    [Fact]
    public async Task Every_lot_that_arrived_has_exactly_one_process_done_line_at_its_own_finish()
    {
        await using var rig = await LockstepRig.StartAsync();
        await rig.RunToEndAsync();

        var lines = rig.Lines.Select((l, i) => (Index: i, Tick: long.Parse(Field(l, 0)), Kind: Field(l, 3), Lot: Field(l, 4))).ToList();
        var wrong = new List<string>();
        foreach (var lot in lines.Where(l => l.Kind == "arrive").Select(l => l.Lot))
        {
            var done = lines.Where(l => l.Kind == "process_done" && l.Lot == lot).ToList();
            if (done.Count != 1) { wrong.Add($"{lot}: process_done {done.Count}줄"); continue; }
            var start = lines.Single(l => l.Kind == "start" && l.Lot == lot);
            var finish = lines.Single(l => l.Kind == "finish" && l.Lot == lot);
            if (done[0].Index < start.Index) wrong.Add($"{lot}: process_done이 시작보다 앞에 있습니다");
            if (done[0].Tick != finish.Tick) wrong.Add($"{lot}: process_done은 tick {done[0].Tick}, 완료는 tick {finish.Tick}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task Changed_seed_changes_the_event_hash()
    {
        await using var one = await LockstepRig.StartAsync();
        await using var other = await LockstepRig.StartAsync(seed: LockstepRig.Seed + 1);
        await one.RunToEndAsync();
        await other.RunToEndAsync();

        Assert.NotEqual(one.Hash, other.Hash);
        Assert.NotNull(EventHash.FirstDifference(one.Lines, other.Lines));
        Assert.Equal(LockstepRig.Units, Count(other.Lines, "eject")); // the same work, at other times with other results
    }

    [Fact]
    public async Task Reordered_lines_change_the_event_hash_and_the_line_file_finds_the_place()
    {
        await using var rig = await LockstepRig.StartAsync(units: 6);
        await rig.RunToEndAsync();

        var swapped = rig.Lines.ToList();
        (swapped[10], swapped[11]) = (swapped[11], swapped[10]);

        Assert.NotEqual(rig.Hash, EventHash.Of(swapped));
        Assert.Contains("11번째 줄", EventHash.FirstDifference(rig.Lines, swapped));
    }

    /// <summary>The real thing: the same run, except that events planned for one tick go in the other order. Nothing else differs, so if no two events ever shared a tick the hashes would be equal and this would fail.</summary>
    [Fact]
    public async Task Reordered_same_tick_events_change_the_event_hash()
    {
        var newestFirst = Comparer<ScheduledEvent>.Create((a, b) => a.Tick != b.Tick ? a.Tick.CompareTo(b.Tick) : b.Seq.CompareTo(a.Seq));
        await using var normal = await LockstepRig.StartAsync();
        await using var reversed = await LockstepRig.StartAsync(order: newestFirst);
        await normal.RunToEndAsync();
        await reversed.RunToEndAsync();

        Assert.NotEqual(normal.Hash, reversed.Hash);
    }

    [Fact]
    public async Task Lines_run_in_tick_seq_order()
    {
        await using var rig = await LockstepRig.StartAsync(units: 6);
        await rig.RunToEndAsync();

        var keys = rig.Lines.Select(l => (Tick: long.Parse(Field(l, 0)), Seq: long.Parse(Field(l, 1)))).ToList();
        Assert.Equal(keys.OrderBy(k => k.Tick).ThenBy(k => k.Seq), keys);
        Assert.Equal(keys.Count, keys.Select(k => k.Seq).Distinct().Count());
    }

    [Fact]
    public async Task Hash_input_carries_no_path_no_database_name_and_no_wall_clock()
    {
        await using var rig = await LockstepRig.StartAsync(units: 6);
        await rig.RunToEndAsync();

        Assert.DoesNotContain(rig.Lines, l => l.Contains(rig.Dir) || l.Contains(rig.Db.Name));
        Assert.DoesNotContain(rig.Lines, l => l.Contains(Environment.UserName) || l.Contains(Environment.ProcessId.ToString() + "|"));
        var year = DateTime.Now.Year.ToString();
        Assert.All(rig.Lines, l => Assert.DoesNotContain(year + "-", l));
        // The tick is factory time: the first event is a drawn gap, not an epoch.
        Assert.InRange(long.Parse(Field(rig.Lines[0], 0)), LockstepRig.StackerConfig.Release.TrayGapMinS!.Value, LockstepRig.StackerConfig.Release.TrayGapMaxS!.Value);
        // Internal numbers are in the database and not on the line: no line has a seq of 0, and txn_id is the equipment's own number.
        Assert.All(rig.Lines.Where(l => Field(l, 5).Length > 0), l => Assert.Matches(@"^STK-01:\d{6,}$", Field(l, 5)));
    }

    [Fact]
    public async Task A_run_takes_the_same_path_whatever_real_time_it_takes()
    {
        await using var quick = await LockstepRig.StartAsync(units: 4);
        await using var slow = await LockstepRig.StartAsync(units: 4, wrap: mes => new SlowMes(mes));
        await quick.RunToEndAsync();
        await slow.RunToEndAsync();
        Same(quick.Lines, slow.Lines);
    }

    [Fact]
    public async Task Restore_then_run_matches_uninterrupted_run()
    {
        await using var uninterrupted = await LockstepRig.StartAsync();
        await uninterrupted.RunToEndAsync();

        await using var first = await LockstepRig.StartAsync();
        await first.RunUntilAsync(LockstepRig.MidRun);
        var point = first.Lines.Count;
        Assert.Equal(EquipmentState.Running, first.Factory.Line.Machine.State); // a unit is in process at the checkpoint
        Assert.NotNull(first.Factory.Line.Machine.Unit);
        Assert.True(first.Factory.Line.Machine.ProcessLeft > TimeSpan.Zero);
        Assert.True(first.Factory.Line.Queue("8").Count >= 1); // waiting trays are the line's (FactoryLine pulls one at a time)
        Assert.Contains(first.Factory.Line.Scheduler.Pending, e => e.Kind == FactoryLine.Arrive);
        Assert.Contains(first.Factory.Line.Scheduler.Pending, e => e.Kind == FactoryLine.ProcessDone);
        await using (var c = await first.Db.OpenAsync())
            Assert.Equal("R", await c.ExecuteScalarAsync<string>("SELECT run_state::text FROM wip.step_results WHERE run_state IN ('A','R')"));
        var saved = await first.SaveAsync();

        await using var restored = await LockstepRig.ResumeAsync(saved.Directory);
        await restored.RunToEndAsync();

        Same(uninterrupted.Lines.Take(point).ToList(), first.Lines);
        var expectedTail = uninterrupted.Lines.Skip(point).ToList();
        var tail = restored.Lines.Skip(point).ToList();
        Assert.True(expectedTail.Count > 50, $"뒤쪽이 {expectedTail.Count}줄뿐입니다");
        Same(expectedTail, tail);
        Assert.Equal(EventHash.Of(expectedTail), EventHash.Of(tail));
        Assert.Equal(uninterrupted.Hash, restored.Hash); // the whole run too, across the restore
        Assert.Equal(await uninterrupted.MesDigestAsync(), await restored.MesDigestAsync());
        Assert.Equal(await File.ReadAllLinesAsync(uninterrupted.LedgerPath, TestContext.Current.CancellationToken), await File.ReadAllLinesAsync(restored.LedgerPath, TestContext.Current.CancellationToken)); // the independent ledger, line by line
    }

    /// <summary>Each of these loses one part of the state. If the comparison above could not see it, the part would not need to be in the checkpoint, or the comparison would be worth nothing.</summary>
    [Theory]
    [InlineData("random streams")]
    [InlineData("event queue")]
    [InlineData("seq numbers")]
    [InlineData("process time left")]
    [InlineData("waiting units")]
    public async Task A_restore_that_loses_a_part_of_the_state_does_not_match(string lost)
    {
        await using var uninterrupted = await LockstepRig.StartAsync();
        await uninterrupted.RunToEndAsync();

        await using var first = await LockstepRig.StartAsync();
        await first.RunUntilAsync(LockstepRig.MidRun);
        var point = first.Lines.Count;
        var saved = await first.SaveAsync();

        await using var restored = await LockstepRig.ResumeAsync(saved.Directory, state => Lose(state, lost));
        try { await restored.RunToEndAsync(); }
        catch (FactorySim.Lockstep.LockstepHaltedException) { return; } // stopping is also a way of not matching
        Assert.NotEqual(EventHash.Of(uninterrupted.Lines.Skip(point)), EventHash.Of(restored.Lines.Skip(point)));
    }

    static FactoryState Lose(FactoryState s, string lost)
    {
        EquipmentSnapshot Machine(Func<MachineState, MachineState> change) => s.Equipment[0] with { Machine = change(s.Equipment[0].Machine) };
        return lost switch
        {
            "random streams" => s with { Rng = new RngStreams(s.Scenario.Seed).Capture() },
            "event queue" => s with { Clock = s.Clock with { Queue = s.Clock.Queue.Where(e => e.Kind != FactoryLine.Arrive).ToList() } },
            "seq numbers" => s with { Equipment = [Machine(m => m with { Seq = 0 })] },
            "process time left" => s with { Equipment = [Machine(m => m with { ProcessLeft = m.ProcessLeft + TimeSpan.FromSeconds(1).Ticks })] },
            "waiting units" => s with { Line = Without(s.Line!, "8") },
            _ => throw new ArgumentOutOfRangeException(nameof(lost)),
        };
    }

    /// <summary>The line's waiting trays of one queue, gone (the M0 machine queue lives in the line state since Task 10).</summary>
    static FactorySim.Line.LineState Without(FactorySim.Line.LineState line, string queue)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<FactorySim.Line.LineState>(Canonical.Bytes(line), new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower })!;
        Assert.NotEmpty(copy.Queues[queue]); // something waits, or losing it would prove nothing
        foreach (var t in copy.Queues[queue]) copy.Trays.Remove(t);
        copy.Queues[queue].Clear();
        return copy;
    }

    [Fact]
    public async Task Ckpt_Hash_TwoRuns()
    {
        await using var first = await LockstepRig.StartAsync();
        await first.RunUntilAsync(LockstepRig.MidRun);
        var point = first.Lines.Count;
        var saved = await first.SaveAsync();

        await using var one = await LockstepRig.ResumeAsync(saved.Directory);
        await using var two = await LockstepRig.ResumeAsync(saved.Directory);
        await one.RunToEndAsync();
        await two.RunToEndAsync();

        Same(one.Lines, two.Lines);
        Assert.True(one.Lines.Count > point);
    }

    [Fact]
    public async Task A_stopped_and_resumed_run_in_one_process_is_the_same_run()
    {
        await using var whole = await LockstepRig.StartAsync(units: 6);
        await whole.RunToEndAsync();

        await using var parts = await LockstepRig.StartAsync(units: 6);
        await parts.RunUntilAsync(f => f.Line.Trays >= 3);
        Assert.True(parts.Factory.Quiet().IsQuiet);
        await parts.RunToEndAsync();

        Same(whole.Lines, parts.Lines);
    }
}

/// <summary>A database that takes its time, so a line that depended on real time would come out different.</summary>
sealed class SlowMes(ProvingLine.Contracts.IEquipmentMes mes) : ProvingLine.Contracts.IEquipmentMes
{
    public async Task<ProvingLine.Contracts.TxnOutcome> TrackInAsync(ProvingLine.Contracts.TrackInRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.TrackInAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> StartAsync(ProvingLine.Contracts.StartRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.StartAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> TrackOutAsync(ProvingLine.Contracts.TrackOutRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.TrackOutAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> MoveRequestAsync(ProvingLine.Contracts.MoveRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.MoveRequestAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> MoveStartAsync(ProvingLine.Contracts.MoveStartRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.MoveStartAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> MoveDoneAsync(ProvingLine.Contracts.MoveDoneRequest r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.MoveDoneAsync(r, ct); }
    public async Task<ProvingLine.Contracts.TxnOutcome> ReportAsync(ProvingLine.Contracts.EquipmentReport r, CancellationToken ct) { await Task.Delay(25, ct); return await mes.ReportAsync(r, ct); }
}
