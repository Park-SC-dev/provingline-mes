using System.Text;
using FactorySim.Kernel;

namespace Sim.Tests;

/// <summary>The three parts everything else stands on: the event queue, the random streams, the bytes of a state.</summary>
public class KernelTests
{
    [Fact]
    public void Events_come_out_by_tick_then_seq_whatever_order_they_went_in()
    {
        var s = new Scheduler();
        s.Schedule(30, "c", "E");
        s.Schedule(10, "a", "E");
        s.Schedule(30, "d", "E"); // same tick as c, later seq
        s.Schedule(20, "b", "E");

        var order = new List<string>();
        while (s.Take() is { } e) order.Add(e.Kind);

        Assert.Equal(new[] { "a", "b", "c", "d" }, order);
        Assert.Equal(30, s.Tick);
    }

    [Fact]
    public void The_clock_follows_the_events_and_never_runs_back()
    {
        var s = new Scheduler();
        s.Schedule(10, "a", "E");
        s.Take();
        Assert.Equal(10, s.Tick);
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Schedule(9, "late", "E"));
        s.Schedule(10, "now", "E"); // the present is allowed
    }

    [Fact]
    public void Seq_is_never_issued_twice_across_events_and_stamps()
    {
        var s = new Scheduler();
        var a = s.Schedule(1, "a", "E").Seq;
        var b = s.Stamp();
        var c = s.Schedule(1, "c", "E").Seq;
        Assert.Equal(new[] { a, a + 1, a + 2 }, new[] { a, b, c });
    }

    [Fact]
    public void A_restored_queue_gives_the_same_events_in_the_same_order_and_goes_on_numbering()
    {
        var s = new Scheduler();
        s.Schedule(5, "x", "E", """{"n":1}""");
        s.Schedule(5, "y", "E");
        s.Schedule(2, "z", "F");
        s.Take();

        var copy = Scheduler.Restore(s.Capture());

        Assert.Equal(s.Tick, copy.Tick);
        Assert.Equal(s.NextSeq, copy.NextSeq);
        Assert.Equal(s.Pending, copy.Pending);
        Assert.Equal(s.Schedule(9, "later", "E").Seq, copy.Schedule(9, "later", "E").Seq);
    }

    /// <summary>Pinned on 2026-11-08. A change here means every stored run stops being reproducible. checkpoint.md: values stay fixed across .NET versions.</summary>
    [Fact]
    public void A_queue_with_the_same_tick_and_seq_twice_is_refused_not_shortened()
    {
        var twice = new SchedulerState(10, 9, [new ScheduledEvent(20, 5, "arrive", "STK-01"), new ScheduledEvent(20, 5, "process_done", "STK-01")]);
        var e = Assert.Throws<StateFormatException>(() => Scheduler.Restore(twice));
        Assert.Contains("두 번", e.Message);
    }

    [Theory]
    [InlineData(20, 9)]  // seq not below the next seq: it would be issued again
    [InlineData(5, 3)]   // tick before the clock: the clock would run back
    public void A_queue_that_does_not_fit_its_clock_is_refused(long tick, long seq) =>
        Assert.Throws<StateFormatException>(() => Scheduler.Restore(new SchedulerState(10, 9, [new ScheduledEvent(tick, seq, "arrive", "STK-01")])));

    [Fact]
    public void The_values_of_a_stream_are_pinned()
    {
        var r = new RngStreams(20261107).Equipment("STK-01");
        Assert.Equal(new ulong[] { 8725889783470014206, 15883722764724010302, 4323177825731745696 }, new[] { r.NextUInt64(), r.NextUInt64(), r.NextUInt64() });
    }

    /// <summary>The published reference values of xoshiro256** for the state 1, 2, 3, 4, so this is the known generator and not a near miss of it.</summary>
    [Fact]
    public void The_generator_gives_the_reference_values_of_xoshiro256_starstar()
    {
        var r = RngStreams.Restore(0, new Dictionary<string, RngState> { ["equipment:X"] = new([1, 2, 3, 4], 0) }).Equipment("X");
        Assert.Equal(new ulong[] { 11520, 0, 1509978240, 1215971899390074240, 1216172134540287360, 607988272756665600, 16172922978634559625, 8476171486693032832, 10595114339597558777, 2904607092377533576 },
            Enumerable.Range(0, 10).Select(_ => r.NextUInt64()));
    }

    [Fact]
    public void Drawing_from_one_stream_does_not_move_another()
    {
        var quiet = new RngStreams(7);
        var busy = new RngStreams(7);
        for (var i = 0; i < 1000; i++) busy.Equipment("STK-02").NextUInt64(); // extra events on one equipment
        busy.FaultInjection.NextDouble();
        Assert.Equal(quiet.Equipment("STK-01").NextUInt64(), busy.Equipment("STK-01").NextUInt64());
    }

    [Fact]
    public void Streams_differ_by_seed_and_by_name()
    {
        var one = new RngStreams(1).Equipment("STK-01").NextUInt64();
        Assert.NotEqual(one, new RngStreams(2).Equipment("STK-01").NextUInt64());
        Assert.NotEqual(one, new RngStreams(1).Equipment("STK-02").NextUInt64());
        Assert.NotEqual(new RngStreams(1).CoilAssignment.NextUInt64(), new RngStreams(1).FaultInjection.NextUInt64());
    }

    [Fact]
    public void A_cell_stream_comes_from_the_seed_and_the_stack_code()
    {
        Assert.Equal(new RngStreams(1).Cell("S-1").NextUInt64(), new RngStreams(1).Cell("S-1").NextUInt64());
        Assert.NotEqual(new RngStreams(1).Cell("S-1").NextUInt64(), new RngStreams(1).Cell("S-2").NextUInt64());
    }

    [Fact]
    public void A_restored_stream_goes_on_exactly_where_it_stopped()
    {
        var a = new RngStreams(3);
        a.Equipment("STK-01").NextUInt64();
        a.FaultInjection.NextUInt64();
        var b = RngStreams.Restore(3, a.Capture());
        Assert.Equal(a.Equipment("STK-01").NextUInt64(), b.Equipment("STK-01").NextUInt64());
        Assert.Equal(a.FaultInjection.NextUInt64(), b.FaultInjection.NextUInt64());
        Assert.Equal(a.Equipment("STK-01").Drawn, b.Equipment("STK-01").Drawn);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1000)]
    public void A_bounded_draw_stays_inside_its_range(int bound)
    {
        var r = new RngStreams(9).Equipment("STK-01");
        for (var i = 0; i < 5000; i++) Assert.InRange(r.NextInt(bound), 0, bound - 1);
    }

    [Fact]
    public void A_fraction_stays_in_zero_to_one()
    {
        var r = new RngStreams(9).Equipment("STK-01");
        for (var i = 0; i < 5000; i++) Assert.InRange(r.NextDouble(), 0, 0.9999999999999999);
    }

    [Fact]
    public void Canonical_json_sorts_keys_whatever_the_insertion_order()
    {
        var one = new Dictionary<string, object?> { ["b"] = 1, ["a"] = new Dictionary<string, object?> { ["z"] = 1, ["y"] = 2 } };
        var two = new Dictionary<string, object?> { ["a"] = new Dictionary<string, object?> { ["y"] = 2, ["z"] = 1 }, ["b"] = 1 };
        Assert.Equal("""{"a":{"y":2,"z":1},"b":1}""", Canonical.Json(one));
        Assert.Equal(Canonical.Json(one), Canonical.Json(two));
    }

    [Fact]
    public void Canonical_json_writes_fractions_with_six_places_and_integers_as_they_are()
    {
        Assert.Equal("""{"fraction":0.100000,"third":0.333333,"whole":3}""", Canonical.Json(new { Whole = 3, Fraction = 0.1, Third = 1.0 / 3 }));
    }

    [Fact]
    public void Canonical_json_uses_snake_case_names()
    {
        Assert.Equal("""{"factory_ts":5}""", Canonical.Json(new { FactoryTs = 5 }));
    }

    [Fact]
    public void The_same_state_gives_the_same_bytes()
    {
        var one = StateSerializer.Pack(TestStates.Sample());
        var two = StateSerializer.Pack(TestStates.Sample());
        Assert.Equal(one, two);
    }

    [Fact]
    public void A_different_state_gives_different_bytes()
    {
        var state = TestStates.Sample();
        Assert.NotEqual(StateSerializer.Pack(state), StateSerializer.Pack(state with { Clock = state.Clock with { Tick = state.Clock.Tick + 1 } }));
    }

    [Fact]
    public void A_state_reads_back_as_written()
    {
        var state = TestStates.Sample();
        var read = StateSerializer.Unpack(StateSerializer.Pack(state));
        Assert.Equal(StateSerializer.ToJson(state), StateSerializer.ToJson(read));
    }

    [Fact]
    public void A_state_of_another_format_is_refused_not_converted()
    {
        var state = TestStates.Sample() with { Format = StateSerializer.Format + 1 };
        var e = Assert.Throws<StateFormatException>(() => StateSerializer.Unpack(StateSerializer.Pack(state)));
        Assert.Contains("다시 만드세요", e.Message);
    }

    [Fact]
    public void Garbage_is_refused_with_a_sentence()
    {
        var e = Assert.Throws<StateFormatException>(() => StateSerializer.Unpack(Encoding.UTF8.GetBytes("not gzip")));
        Assert.Contains("읽지 못했습니다", e.Message);
    }

    [Fact]
    public void Same_lines_same_hash_and_the_hash_is_of_the_lines_in_order()
    {
        var hash = EventHash.Of(["a", "b"]);
        Assert.Equal(hash, EventHash.Of(["a", "b"]));
        Assert.NotEqual(hash, EventHash.Of(["b", "a"]));
        Assert.NotEqual(hash, EventHash.Of(["a"]));
        Assert.NotEqual(hash, EventHash.Of(["ab"]));
        Assert.NotEqual(hash, EventHash.Of(["a", "c"]));
    }

    [Fact]
    public void First_difference_names_the_line()
    {
        Assert.Null(EventHash.FirstDifference(["a", "b"], ["a", "b"]));
        Assert.Contains("2번째 줄", EventHash.FirstDifference(["a", "b"], ["a", "x"]));
        Assert.Contains("3번째 줄", EventHash.FirstDifference(["a", "b"], ["a", "b", "c"]));
    }

    [Fact]
    public void A_line_has_the_spec_fields_and_hashes_the_payload()
    {
        var line = EventHash.Line(120, 7, "STK-01", "track_in", "LOT-1", "STK-01:000001", "ALLOW", """{"a":1}""");
        var parts = line.Split('|');
        Assert.Equal(new[] { "120", "7", "STK-01", "track_in", "LOT-1", "STK-01:000001", "ALLOW" }, parts[..7]);
        Assert.Equal(64, parts[7].Length);
        Assert.NotEqual(line, EventHash.Line(120, 7, "STK-01", "track_in", "LOT-1", "STK-01:000001", "ALLOW", """{"a":2}"""));
    }
}

public static class TestStates
{
    public static FactoryState Sample() => new(
        StateSerializer.Format,
        new ScenarioConfig("test", 7, "", null) { Trays = 3 },
        new SchedulerState(100, 9, [new ScheduledEvent(120, 5, "arrive", "STK-01", "{}")]),
        [new EquipmentSnapshot("STK-01",
            new FactorySim.Equipment.MachineState(FactorySim.Equipment.EquipmentState.Running, "None", null,
                new FactorySim.Equipment.WorkUnit("T-00001", "LOT-1", "P08", "LAM-01", false, 10, 118), [], 90, 0, 1000, 0, 2000, 0, 0, 0, 2, new FactorySim.Equipment.CounterState(0, 0, 2, 2)),
            new PlcImage([true, false], [1, 2, 3]))],
        new IdPositions(1, null, null, null),
        new RngStreams(7).Capture(),
        new LedgerPosition(2),
        new EventPosition(4, "abc"),
        new SortedDictionary<string, string> { ["hidden_state"] = "M2" });
}
