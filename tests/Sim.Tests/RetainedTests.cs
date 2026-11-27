using FactorySim.Equipment;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>A real PLC keeps its numbers in retained memory. After a stop or a kill the numbering goes on, and a new request never reuses a used seq (ruling from Task 7).</summary>
public sealed class RetainedTests : IDisposable
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    readonly string _dir = Path.Combine(Path.GetTempPath(), "vgf-retained-" + Guid.NewGuid().ToString("N"));
    string File_ => Path.Combine(_dir, "retained.bin");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    HandshakeMachine Machine(IRetainedNumbers retained) => new(new PlcView(new PlcMemory(Map.BitCount, Map.WordCount), PlcWriter.Equipment), HandshakeOptions.Default, retained: retained);

    [Fact]
    public void A_restarted_machine_goes_on_numbering_and_reports_no_gap()
    {
        using (var first = new RetainedFile(File_))
        {
            var m = Machine(first);
            m.Enqueue(WorkUnit.Numbered(1, ng: false));
            m.Step(TimeSpan.Zero, TimeSpan.Zero);
            Assert.Equal(1, m.Seq);
        }

        using var second = new RetainedFile(File_);
        var again = Machine(second);
        Assert.Equal(1, again.Seq);
        again.Enqueue(WorkUnit.Numbered(2, ng: false));
        again.Step(TimeSpan.Zero, TimeSpan.Zero);

        Assert.Equal(2, again.Seq);
        Assert.Equal(0, again.Counters.Gaps);
    }

    /// <summary>The number has to be in the file before anything can see it on the wire. A machine that kept it afterwards would pass every test that stops cleanly.</summary>
    [Fact]
    public void A_number_is_kept_before_the_request_bit_goes_up()
    {
        var seen = new List<(long Kept, bool BitUp)>();
        var memory = new PlcMemory(Map.BitCount, Map.WordCount);
        var retained = new Spy(n => seen.Add((n, memory.GetBit(Map.Bit("TrackInReq").Address))));
        var m = new HandshakeMachine(new PlcView(memory, PlcWriter.Equipment), HandshakeOptions.Default, retained: retained);
        m.Enqueue(WorkUnit.Numbered(1, ng: false));
        m.Step(TimeSpan.Zero, TimeSpan.Zero);
        Assert.Equal([(1L, false)], seen);
        Assert.True(memory.GetBit(Map.Bit("TrackInReq").Address));
    }

    [Fact]
    public void A_number_lost_before_the_wire_stays_used()
    {
        using (var first = new RetainedFile(File_))
        {
            var m = Machine(first);
            m.DropNextRequests(2);
            m.Enqueue(WorkUnit.Numbered(1, ng: false));
            m.Enqueue(WorkUnit.Numbered(2, ng: false));
            m.Step(TimeSpan.Zero, TimeSpan.Zero);
            m.Step(TimeSpan.Zero, TimeSpan.Zero);
            Assert.Equal(2, m.Seq);
        }
        using var second = new RetainedFile(File_);
        Assert.Equal(2, second.Seq);
    }

    [Fact]
    public void The_tray_count_is_kept_too()
    {
        using (var first = new RetainedFile(File_)) first.KeepFed(41);
        using var second = new RetainedFile(File_);
        Assert.Equal(41, second.Fed);
        var gate = new FeedGate(long.MaxValue, TimeSpan.Zero, second.Fed);
        Assert.True(gate.Next(idle: true, TimeSpan.Zero));
        Assert.Equal(42, gate.Fed); // the next tray has a new number, so the next lot is a new lot
    }

    [Fact]
    public void A_new_file_starts_at_zero()
    {
        using var r = new RetainedFile(File_);
        Assert.Equal((0, 0), (r.Seq, r.Fed));
    }

    [Theory]
    [InlineData(5)]     // too short
    [InlineData(0xFF)]  // right length, damaged
    public void A_damaged_file_stops_the_start_rather_than_guessing_a_number(int damage)
    {
        using (var r = new RetainedFile(File_)) r.KeepSeq(9);
        var bytes = File.ReadAllBytes(File_);
        if (damage == 5) File.WriteAllBytes(File_, bytes[..5]);
        else { bytes[9] ^= (byte)damage; File.WriteAllBytes(File_, bytes); }

        var e = Assert.Throws<InvalidDataException>(() => new RetainedFile(File_));
        Assert.Contains("시작하지 않습니다", e.Message);
    }

    sealed class Spy(Action<long> kept) : IRetainedNumbers
    {
        public long Seq => 0;
        public void KeepSeq(long seq) => kept(seq);
        public void KeepFed(long fed) { }
    }
}
