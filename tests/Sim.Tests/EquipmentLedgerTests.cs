using System.Text.Json;
using FactorySim.Equipment;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>The ledger is what the equipment did, kept by the equipment. Everything in it comes from the machine's own state.</summary>
public class EquipmentLedgerTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    static readonly TimeSpan Process = TimeSpan.FromSeconds(120);
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    static readonly TimeSpan Zero = TimeSpan.Zero;

    sealed class Memo : IEquipmentLedger
    {
        public List<LedgerEntry> Lines { get; } = [];
        public void Record(LedgerEntry entry) => Lines.Add(entry);
    }

    sealed class Rig
    {
        public readonly PlcMemory Memory = new(Map.BitCount, Map.WordCount);
        public readonly PlcView Host;
        public readonly HandshakeMachine Machine;
        public readonly Memo Ledger = new();

        public Rig(bool ng = false)
        {
            Host = new PlcView(Memory, PlcWriter.Host);
            Machine = new HandshakeMachine(new PlcView(Memory, PlcWriter.Equipment), new HandshakeOptions(Process, Timeout), ledger: Ledger);
            Machine.Enqueue(new WorkUnit("T-00412", "LOT-1", "P08", "LAM-01", ng));
        }

        public void Answer(bool reject = false)
        {
            var w = new ushort[Map.HostPayloadLength];
            w[0] = (ushort)(Machine.Seq >> 16); w[1] = (ushort)Machine.Seq;
            w[3] = reject ? PlcMap.HostResultReject : PlcMap.HostResultAllow;
            Host.SetWords(Map.HostWords.Start, w);
            Host.SetWords(Map.HostChecksumAddress, new[] { PlcMap.Checksum(w) });
            if (reject) Host.SetBit(Map.Bit("TrackInNg").Address, true);
            Host.SetBit(Map.Bit("TrackInAck").Address, true);
        }

        public void LowerAck() => Host.SetBit(Map.Bit("TrackInAck").Address, false);
        public void TrackOutAck(bool up) => Host.SetBit(Map.Bit("TrackOutAck").Address, up);
    }

    [Fact]
    public void One_cycle_leaves_request_start_finish_and_eject_with_the_numbers_on_the_wire()
    {
        var r = new Rig();
        r.Machine.Step(TimeSpan.FromSeconds(90), Zero);
        r.Answer();
        r.Machine.Step(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(150));
        r.LowerAck();
        r.Machine.Step(Process, Zero);
        r.TrackOutAck(true);
        r.Machine.Step(Zero, TimeSpan.FromMilliseconds(70));

        Assert.Equal(new[] { LedgerKinds.Request, LedgerKinds.Start, LedgerKinds.Finish, LedgerKinds.Eject }, r.Ledger.Lines.Select(l => l.Kind));
        Assert.Equal(new long[] { 1, 2, 3, 3 }, r.Ledger.Lines.Select(l => l.Seq));
        Assert.All(r.Ledger.Lines, l => Assert.Equal("LOT-1", l.Lot));
        Assert.Equal(new long[] { 90, 120, 240, 240 }, r.Ledger.Lines.Select(l => l.FactoryTs));
        Assert.Equal(10, r.Ledger.Lines[2].Good);
        Assert.Equal(0, r.Ledger.Lines[2].Bad);
    }

    [Fact]
    public void Round_trip_is_real_time_from_the_request_bit_to_the_tick_that_reads_the_answer()
    {
        var r = new Rig();
        r.Machine.Step(Zero, TimeSpan.FromSeconds(30));                        // the time before the request does not count
        r.Machine.Step(TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(100)); // factory time must not leak in
        r.Answer();
        r.Machine.Step(Zero, TimeSpan.FromMilliseconds(50));
        Assert.Equal(150, r.Ledger.Lines.Single(l => l.Kind == LedgerKinds.Start).RoundTripMs);

        r.LowerAck();
        r.Machine.Step(Process, Zero);
        r.Machine.Step(Zero, TimeSpan.FromMilliseconds(50));
        r.TrackOutAck(true);
        r.Machine.Step(Zero, TimeSpan.FromMilliseconds(50));
        Assert.Equal(100, r.Ledger.Lines.Single(l => l.Kind == LedgerKinds.Eject).RoundTripMs);
    }

    [Fact]
    public void A_refusal_is_recorded_and_nothing_starts()
    {
        var r = new Rig();
        r.Machine.Step(Zero, Zero);
        r.Answer(reject: true);
        r.Machine.Step(Zero, TimeSpan.FromMilliseconds(50));
        Assert.Equal(new[] { LedgerKinds.Request, LedgerKinds.Refused }, r.Ledger.Lines.Select(l => l.Kind));
        Assert.Equal(1, r.Ledger.Lines[1].Seq);
    }

    [Fact]
    public void An_ng_unit_is_recorded_as_bad()
    {
        var r = new Rig(ng: true);
        r.Machine.Step(Zero, Zero);
        r.Answer();
        r.Machine.Step(Zero, Zero);
        r.LowerAck();
        r.Machine.Step(Process, Zero);
        var finish = r.Ledger.Lines.Single(l => l.Kind == LedgerKinds.Finish);
        Assert.Equal((0, 10), (finish.Good, finish.Bad));
    }

    [Theory]
    [InlineData(LedgerKinds.Request, LedgerKinds.Start)]
    [InlineData(LedgerKinds.Request, LedgerKinds.Refused)]
    [InlineData(LedgerKinds.Finish, LedgerKinds.Eject)]
    public void File_ledger_times_the_answer_landing_in_plc_memory_finer_than_a_tick(string request, string answer)
    {
        var path = Path.Combine(Path.GetTempPath(), "vgf-ledger-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using (var ledger = new EquipmentLedgerFile(path, "STK-01"))
            {
                ledger.Record(new LedgerEntry(request, 1, "LOT-1", 5));
                Thread.Sleep(20);
                ledger.HostAnswered();
                var landed = clock.Elapsed.TotalMilliseconds;
                Thread.Sleep(60);                                                        // the tick that reads it comes later and must not count
                ledger.Record(new LedgerEntry(answer, 2, "LOT-1", 6));
                var lines = File.ReadAllLines(path).Select(l => JsonDocument.Parse(l).RootElement).ToArray();
                Assert.False(lines[0].TryGetProperty("answerMs", out _));
                var ms = lines[1].GetProperty("answerMs").GetDouble();
                Assert.InRange(ms, 15, landed + 1);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void File_ledger_appends_one_json_line_per_entry_and_never_rewrites()
    {
        var path = Path.Combine(Path.GetTempPath(), "vgf-ledger-" + Guid.NewGuid().ToString("N"), "nested", "ledger.jsonl");
        try
        {
            using (var first = new EquipmentLedgerFile(path, "STK-01"))
                first.Record(new LedgerEntry(LedgerKinds.Request, 1, "LOT-1", 5));
            using (var second = new EquipmentLedgerFile(path, "STK-01"))
            {
                second.Record(new LedgerEntry(LedgerKinds.Finish, 3, "LOT-1", 9, Good: 7, Bad: 3, RoundTripMs: 12.5));
                Assert.Equal(2, File.ReadAllLines(path).Length); // readable while it is being written, and already on its way to disk
            }
            var lines = File.ReadAllLines(path).Select(l => JsonDocument.Parse(l).RootElement).ToArray();
            Assert.Equal("STK-01", lines[0].GetProperty("equipment").GetString());
            Assert.Equal("request", lines[0].GetProperty("kind").GetString());
            Assert.Equal(1, lines[0].GetProperty("seq").GetInt64());
            Assert.Equal(7, lines[1].GetProperty("good").GetInt32());
            Assert.Equal(12.5, lines[1].GetProperty("roundTripMs").GetDouble());
        }
        finally { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); }
    }
}
