using FactorySim.Equipment;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

public class HandshakeTests
{
    static readonly PlcMap Map = PlcMap.StackerV1;
    static readonly TimeSpan Process = TimeSpan.FromSeconds(120);   // factory time
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);     // real time
    static readonly TimeSpan Zero = TimeSpan.Zero;

    sealed class Rig
    {
        public PlcMemory Memory = new(Map.BitCount, Map.WordCount);
        public PlcView Host;
        public HandshakeMachine Machine;
        public Rig(bool ng = false)
        {
            Host = new PlcView(Memory, PlcWriter.Host);
            Machine = new HandshakeMachine(new PlcView(Memory, PlcWriter.Equipment), new HandshakeOptions(Process, Timeout));
            Machine.Enqueue(new WorkUnit("T-00412", "LOT-2026-11-08-00042", "P08", "LAM-01", ng));
        }
        public bool Bit(string n) => Memory.GetBit(Map.Bit(n).Address);

        /// <summary>Host answers in the documented order: words, checksum, Ng (if reject), Ack last.</summary>
        public void HostAnswer(long seqEcho, bool reject = false, Action<string>? onStep = null)
        {
            var w = new ushort[Map.HostPayloadLength];
            w[0] = (ushort)(seqEcho >> 16); w[1] = (ushort)seqEcho;
            w[2] = 7; // recipe
            w[3] = reject ? PlcMap.HostResultReject : PlcMap.HostResultAllow;
            w[4] = reject ? (ushort)9 : (ushort)0;
            Host.SetWords(Map.HostWords.Start, w); onStep?.Invoke("words");
            Host.SetWords(Map.HostChecksumAddress, new[] { PlcMap.Checksum(w) }); onStep?.Invoke("checksum");
            if (reject) { Host.SetBit(Map.Bit("TrackInNg").Address, true); onStep?.Invoke("ng"); }
            Host.SetBit(Map.Bit("TrackInAck").Address, true); onStep?.Invoke("ack");
        }
        public void Step(TimeSpan factory, TimeSpan real) => Machine.Step(factory, real);

        /// <summary>Equipment consumes the answer, host takes the Start record and lowers its Ack.</summary>
        public void StartRun()
        {
            Step(Zero, Zero);
            Host.SetBit(Map.Bit("TrackInAck").Address, false);
        }
    }

    [Fact]
    public void Default_track_in_limit_is_the_spec_value()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), HandshakeOptions.Default.TrackInTimeout); // T_TRACKIN_RSP, recovery-matrix section 5
        Assert.Equal(TimeSpan.FromSeconds(10), HandshakeOptions.Default.TrackOutLimit);  // T_TRACKOUT_RSP
    }

    [Fact]
    public void Record_carries_the_factory_time_of_the_request_and_a_retry_keeps_it()
    {
        var r = new Rig();
        r.Step(TimeSpan.FromSeconds(90), Zero);                     // factory clock runs while Idle, request raised at 90 s
        Assert.Equal(90L, Map.ReadEquipmentFactoryTs(r.Memory));
        r.Step(TimeSpan.FromHours(1), Timeout);                     // still waiting, past the timeout: same record, same time
        Assert.Equal(90L, Map.ReadEquipmentFactoryTs(r.Memory));
        r.HostAnswer(r.Machine.Seq);
        r.StartRun();
        r.Step(Process, Zero);                                      // Track-out record, later time
        Assert.Equal(90L + 3600 + 120, Map.ReadEquipmentFactoryTs(r.Memory));
    }

    [Fact]
    public void Does_not_start_without_ack()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);
        // Time passes (less than the timeout) but no host answer: the machine stays put and the bit stays up.
        r.Step(TimeSpan.FromHours(1), TimeSpan.FromSeconds(2));
        Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);
        Assert.True(r.Bit("TrackInReq"));
        // A stale Ack for another seq must not start it either.
        r.HostAnswer(seqEcho: r.Machine.Seq + 5);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);
    }

    [Fact]
    public void Writes_data_before_request_bit()
    {
        var m = new PlcMemory(Map.BitCount, Map.WordCount);
        var order = new List<string>();
        var spy = new SpyView(m, order);
        var machine = new HandshakeMachine(spy, new HandshakeOptions(Process, Timeout));
        machine.Enqueue(new WorkUnit("T-00412", "LOT-1", "P08", "LAM-01", false));
        machine.Step(Zero, Zero);
        var firstBit = order.FindIndex(x => x == "bit:TrackInReq=1");
        var checksum = order.FindIndex(x => x == $"words:{Map.EquipmentChecksumAddress}");
        var payload = order.FindIndex(x => x == $"words:{Map.EquipmentWords.Start}");
        Assert.True(payload >= 0 && payload < checksum, string.Join(",", order));
        Assert.True(checksum < firstBit, string.Join(",", order));
        // At the moment the bit goes up the record is already consistent.
        Assert.True(Map.IsEquipmentRecordConsistent(m));
    }

    sealed class SpyView : PlcView
    {
        readonly List<string> _log;
        public SpyView(PlcMemory m, List<string> log) : base(m, PlcWriter.Equipment) { _log = log; }
        public override void SetBit(int address, bool value)
        {
            var name = PlcMap.StackerV1.Entries.FirstOrDefault(e => e.Address == address && e.Length == 1 && e.Area is PlcArea.EquipmentBits or PlcArea.HostBits)?.Name ?? address.ToString();
            _log.Add($"bit:{name}={(value ? 1 : 0)}");
            base.SetBit(address, value);
        }
        public override void SetWords(int address, ReadOnlySpan<ushort> values)
        {
            _log.Add($"words:{address}");
            base.SetWords(address, values);
        }
    }

    [Fact]
    public void Keeps_request_bit_until_ack()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        Assert.True(r.Bit("TrackInReq"));
        // Host is mid-answer at every step except the last: the bit must stay up and the machine must not start.
        r.HostAnswer(r.Machine.Seq, onStep: step =>
        {
            r.Step(Zero, Zero);
            if (step != "ack")
            {
                Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);
                Assert.True(r.Bit("TrackInReq"));
            }
        });
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        Assert.False(r.Bit("TrackInReq")); // lowered only after the answer was consumed
    }

    [Fact]
    public void Rejected_answer_returns_to_idle_without_starting()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        r.HostAnswer(r.Machine.Seq, reject: true);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.Idle, r.Machine.State);
        Assert.False(r.Bit("TrackInReq"));
    }

    [Fact]
    public void Times_out_to_blocked_with_alarm()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        r.Step(Zero, TimeSpan.FromSeconds(4.9));
        Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);
        Assert.False(r.Bit("Alarm"));
        r.Step(Zero, TimeSpan.FromSeconds(0.2));
        Assert.Equal(EquipmentState.Blocked, r.Machine.State);
        Assert.True(r.Bit("Alarm"));
        Assert.True(r.Bit("TrackInReq"));   // bit stays so a late Gateway can still answer
        Assert.Equal("TI_TIMEOUT", r.Machine.AlarmCode);
        // A valid late answer unblocks it and clears the alarm.
        r.HostAnswer(r.Machine.Seq);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        Assert.False(r.Bit("Alarm"));
    }

    [Fact]
    public void Timeout_uses_real_time_process_uses_factory_time()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        // A huge amount of factory time with no real time does not time out the wait.
        r.Step(TimeSpan.FromHours(10), Zero);
        Assert.Equal(EquipmentState.TrackInRequested, r.Machine.State);

        r.HostAnswer(r.Machine.Seq);
        r.StartRun();
        Assert.Equal(EquipmentState.Running, r.Machine.State);

        // Real time alone never finishes the process.
        r.Step(Zero, TimeSpan.FromHours(10));
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        Assert.False(r.Bit("TrackOutReq"));
        // Factory time alone does.
        r.Step(Process - TimeSpan.FromSeconds(1), Zero);
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        r.Step(TimeSpan.FromSeconds(1), Zero);
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.True(r.Bit("TrackOutReq"));
    }

    [Fact]
    public void Track_out_writes_result_then_waits_for_ack_before_idle()
    {
        var r = new Rig(ng: true);
        r.Step(Zero, Zero);
        r.HostAnswer(r.Machine.Seq);
        r.StartRun();
        r.Step(Process, Zero);
        Assert.Equal(2, r.Memory.GetWord(Map.Word("ResultCode").Address)); // NG
        Assert.True(Map.IsEquipmentRecordConsistent(r.Memory));
        r.Step(Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.True(r.Bit("TrackOutReq"));
        r.Host.SetBit(Map.Bit("TrackOutAck").Address, true);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.Idle, r.Machine.State);
        Assert.False(r.Bit("TrackOutReq"));
    }

    [Fact]
    public void Sequence_increments_per_request()
    {
        var r = new Rig();
        for (int i = 0; i < 3; i++) r.Machine.Enqueue(new WorkUnit("T-00413", "LOT-2", "P08", "LAM-01", false));
        var trackIn = new List<long>(); var start = new List<long>(); var trackOut = new List<long>();
        for (int cycle = 0; cycle < 4; cycle++)
        {
            r.Step(Zero, Zero);                       // Idle -> Track-in request
            trackIn.Add(Map.ReadEquipmentSeq(r.Memory));
            // many extra steps while waiting must not bump seq (a retry of one request keeps its seq)
            for (int k = 0; k < 5; k++) r.Step(Zero, TimeSpan.FromMilliseconds(100));
            Assert.Equal(trackIn[^1], Map.ReadEquipmentSeq(r.Memory));
            r.HostAnswer(r.Machine.Seq);
            r.StartRun();                             // Start event
            start.Add(Map.ReadEquipmentSeq(r.Memory));
            r.Step(Process, Zero);                    // Track-out request
            trackOut.Add(Map.ReadEquipmentSeq(r.Memory));
            for (int k = 0; k < 5; k++) r.Step(Zero, TimeSpan.FromMilliseconds(100));
            Assert.Equal(trackOut[^1], Map.ReadEquipmentSeq(r.Memory));
            r.Host.SetBit(Map.Bit("TrackOutAck").Address, true);
            r.Step(Zero, Zero);
            r.Host.SetBit(Map.Bit("TrackOutAck").Address, false);
        }
        Assert.Equal(new long[] { 1, 4, 7, 10 }, trackIn);
        Assert.Equal(new long[] { 2, 5, 8, 11 }, start);
        Assert.Equal(new long[] { 3, 6, 9, 12 }, trackOut); // each request has its own number
        Assert.Equal(12, r.Machine.Counters.Issued);
        Assert.Equal(0, r.Machine.Counters.Gaps);
    }

    [Fact]
    public void Start_record_is_complete_before_the_request_bit_falls()
    {
        var m = new PlcMemory(Map.BitCount, Map.WordCount);
        var order = new List<string>();
        var machine = new HandshakeMachine(new SpyView(m, order), new HandshakeOptions(Process, Timeout));
        var host = new PlcView(m, PlcWriter.Host);
        machine.Enqueue(new WorkUnit("T-00412", "LOT-1", "P08", "LAM-01", false));
        machine.Step(TimeSpan.FromSeconds(30), Zero);
        var requestSeq = machine.Seq;
        var w = new ushort[Map.HostPayloadLength];
        w[0] = (ushort)(requestSeq >> 16); w[1] = (ushort)requestSeq;
        host.SetWords(Map.HostWords.Start, w);
        host.SetWords(Map.HostChecksumAddress, new[] { PlcMap.Checksum(w) });
        host.SetBit(Map.Bit("TrackInAck").Address, true);
        order.Clear();

        machine.Step(TimeSpan.FromSeconds(15), Zero);

        Assert.Equal(new[] { $"words:{Map.EquipmentWords.Start}", $"words:{Map.EquipmentChecksumAddress}", "bit:TrackInReq=0" }, order);
        Assert.True(Map.IsEquipmentRecordConsistent(m));
        Assert.Equal(requestSeq + 1, Map.ReadEquipmentSeq(m));
        Assert.Equal(PlcMap.ResultStarted, m.GetWord(Map.Word("ResultCode").Address));
        Assert.Equal(45L, Map.ReadEquipmentFactoryTs(m));
        Assert.Equal("LOT-1", AsciiWords.Decode(m.GetWords(Map.Word("LotCode").Address, Map.Word("LotCode").Length)));
    }

    [Fact]
    public void A_refused_request_writes_no_start_record()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        var seq = r.Machine.Seq;
        r.HostAnswer(seq, reject: true);
        r.Step(Zero, Zero);
        Assert.Equal(seq, r.Machine.Seq);
        Assert.Equal(PlcMap.ResultRequest, r.Memory.GetWord(Map.Word("ResultCode").Address));
    }

    [Fact]
    public void No_new_request_while_TrackInAck_is_up()
    {
        var r = new Rig();
        r.Machine.Enqueue(new WorkUnit("T-00413", "LOT-2", "P08", "LAM-01", false));
        r.Step(Zero, Zero);
        var first = r.Machine.Seq;
        r.HostAnswer(first, reject: true);
        r.Step(Zero, Zero);                              // refusal taken, back to Idle, Ack not lowered yet
        Assert.Equal(EquipmentState.Idle, r.Machine.State);
        r.Step(Zero, TimeSpan.FromSeconds(1));
        r.Step(Zero, TimeSpan.FromSeconds(1));
        Assert.False(r.Bit("TrackInReq"));               // the record area is still the host's
        Assert.Equal(first, r.Machine.Seq);
        Assert.Equal(1, r.Machine.QueueLength);          // the unit waits, it is not lost
        Assert.Equal(first, Map.ReadEquipmentSeq(r.Memory));
        r.Host.SetBit(Map.Bit("TrackInNg").Address, false);
        r.Host.SetBit(Map.Bit("TrackInAck").Address, false);
        r.Step(Zero, Zero);
        Assert.True(r.Bit("TrackInReq"));
        Assert.Equal(first + 1, r.Machine.Seq);
    }

    [Fact]
    public void Track_out_waits_until_the_host_took_the_start_record()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        r.HostAnswer(r.Machine.Seq);
        r.Step(Zero, Zero);                              // started, Ack still up: the host has not read the Start record
        var start = r.Machine.Seq;
        r.Step(Process, Zero);
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        Assert.False(r.Bit("TrackOutReq"));
        Assert.Equal(start, Map.ReadEquipmentSeq(r.Memory)); // not overwritten
        r.Step(Zero, TimeSpan.FromSeconds(10.1));
        Assert.Equal(EquipmentState.Blocked, r.Machine.State);
        Assert.Equal("TO_TIMEOUT", r.Machine.AlarmCode);
        Assert.Equal(start, Map.ReadEquipmentSeq(r.Memory));
        r.Host.SetBit(Map.Bit("TrackInAck").Address, false);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.False(r.Bit("Alarm"));
        Assert.Equal(start + 1, Map.ReadEquipmentSeq(r.Memory));
    }

    [Fact]
    public void Lost_track_in_request_leaves_a_visible_gap()
    {
        var r = new Rig();
        for (int i = 0; i < 2; i++) r.Machine.Enqueue(new WorkUnit("T-00413", "LOT-2", "P08", "LAM-01", false));
        r.Machine.DropNextRequests(1);
        r.Step(Zero, Zero); // seq 1 consumed, nothing written
        Assert.Equal(EquipmentState.Idle, r.Machine.State);
        Assert.False(r.Bit("TrackInReq"));
        r.Step(Zero, Zero); // seq 2 issued
        Assert.Equal(2, Map.ReadEquipmentSeq(r.Memory));
        Assert.Equal(1, r.Machine.Counters.RequestsLostBeforeWire);
        Assert.Equal(1, r.Machine.Counters.Gaps);
    }

    [Fact]
    public void Lost_track_out_request_leaves_a_visible_gap_and_the_real_request_follows()
    {
        var r = new Rig();
        r.Step(Zero, Zero);                              // Track-in seq 1
        r.HostAnswer(r.Machine.Seq);
        r.StartRun();                                    // Start seq 2
        r.Machine.DropNextRequests(1);
        r.Step(Process, Zero);                           // Track-out: seq 3 lost, seq 4 raised
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.Equal(4, Map.ReadEquipmentSeq(r.Memory));
        Assert.True(r.Bit("TrackOutReq"));
        Assert.Equal(1, r.Machine.Counters.RequestsLostBeforeWire);
        Assert.Equal(1, r.Machine.Counters.Gaps);
    }

    [Fact]
    public void Missing_track_out_ack_times_out_with_alarm_and_stays_held()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        r.HostAnswer(r.Machine.Seq);
        r.StartRun();
        r.Step(Process, Zero);
        var seq = Map.ReadEquipmentSeq(r.Memory);
        r.Step(Zero, TimeSpan.FromSeconds(9.9));
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.False(r.Bit("Alarm"));
        r.Step(Zero, TimeSpan.FromSeconds(0.2));
        Assert.Equal(EquipmentState.Blocked, r.Machine.State);
        Assert.True(r.Bit("Alarm"));
        Assert.Equal("TO_TIMEOUT", r.Machine.AlarmCode);
        Assert.True(r.Bit("TrackOutReq"));               // held: bit stays
        Assert.Equal(seq, Map.ReadEquipmentSeq(r.Memory)); // result and seq stay
        r.Step(Zero, TimeSpan.FromHours(1));
        Assert.Equal(EquipmentState.Blocked, r.Machine.State);
        // A late Ack releases it.
        r.Host.SetBit(Map.Bit("TrackOutAck").Address, true);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.Idle, r.Machine.State);
        Assert.False(r.Bit("Alarm"));
        Assert.False(r.Bit("TrackOutReq"));
    }

    [Fact]
    public void Stale_track_out_ack_times_out_before_the_request_is_raised()
    {
        var r = new Rig();
        r.Step(Zero, Zero);
        r.HostAnswer(r.Machine.Seq);
        r.StartRun();
        r.Host.SetBit(Map.Bit("TrackOutAck").Address, true); // left over, host never cleared it
        r.Step(Process, Zero);
        Assert.Equal(EquipmentState.Running, r.Machine.State);
        Assert.False(r.Bit("TrackOutReq"));
        r.Step(Zero, TimeSpan.FromSeconds(10.1));
        Assert.Equal(EquipmentState.Blocked, r.Machine.State);
        Assert.Equal("TO_TIMEOUT", r.Machine.AlarmCode);
        Assert.True(r.Bit("Alarm"));
        Assert.False(r.Bit("TrackOutReq"));
        // Once the host drops the stale Ack the request goes out and the alarm clears.
        r.Host.SetBit(Map.Bit("TrackOutAck").Address, false);
        r.Step(Zero, Zero);
        Assert.Equal(EquipmentState.TrackOutRequested, r.Machine.State);
        Assert.True(r.Bit("TrackOutReq"));
        Assert.False(r.Bit("Alarm"));
    }

    /// <summary>Stored at every stage of a cycle and put back on a fresh machine: from there on both write the same PLC memory at the same moments.</summary>
    [Theory]
    [InlineData(0)] // request up
    [InlineData(1)] // running, Ack still up
    [InlineData(2)] // running
    [InlineData(3)] // Track-out request up
    [InlineData(4)] // ejected, idle
    public void A_stored_machine_goes_on_exactly_like_the_original(int stage)
    {
        var a = new Rig();
        void Advance(Rig r, int at)
        {
            if (at == 0) r.Step(Zero, Zero);
            if (at == 1) { r.HostAnswer(r.Machine.Seq); r.Step(Zero, Zero); }
            if (at == 2) { r.Host.SetBit(Map.Bit("TrackInAck").Address, false); r.Step(TimeSpan.FromSeconds(20), Zero); }
            if (at == 3) r.Step(Process, Zero);
            if (at == 4) { r.Host.SetBit(Map.Bit("TrackOutAck").Address, true); r.Step(Zero, Zero); r.Host.SetBit(Map.Bit("TrackOutAck").Address, false); }
        }
        for (var i = 0; i <= stage; i++) Advance(a, i);

        var b = new Rig();
        b.Memory.Load(a.Memory.GetBits(), a.Memory.GetWords(0, a.Memory.WordCount));
        b.Machine.Restore(a.Machine.Capture());

        Assert.Equal(a.Machine.Capture().State, b.Machine.Capture().State);
        for (var i = stage + 1; i <= 4; i++)
        {
            Advance(a, i);
            Advance(b, i);
            Assert.Equal(a.Machine.State, b.Machine.State);
            Assert.Equal(a.Machine.Seq, b.Machine.Seq);
            Assert.Equal(a.Memory.GetWords(0, a.Memory.WordCount), b.Memory.GetWords(0, b.Memory.WordCount));
            Assert.Equal(a.Memory.GetBits(), b.Memory.GetBits());
        }
    }

    [Fact]
    public void A_unit_with_its_own_process_time_takes_that_time()
    {
        var quick = new Rig();
        quick.Machine.Restore(quick.Machine.Capture() with { Queue = [new WorkUnit("T-1", "L-1", "P08", "LAM-01", false, ProcessSeconds: 30)] });
        quick.Step(Zero, Zero);
        quick.HostAnswer(quick.Machine.Seq);
        quick.StartRun();
        Assert.Equal(TimeSpan.FromSeconds(30), quick.Machine.ProcessLeft);
    }

    /// <summary>checkpoint.md section 2 lists the start time of the work in process, and it has to survive with it.</summary>
    [Fact]
    public void A_stored_machine_says_when_its_unit_started()
    {
        var r = new Rig();
        r.Step(TimeSpan.FromSeconds(90), Zero);
        r.HostAnswer(r.Machine.Seq);
        r.Step(TimeSpan.FromSeconds(30), Zero);
        Assert.Equal(120, r.Machine.Capture().StartedAt);

        var b = new Rig();
        b.Machine.Restore(r.Machine.Capture());
        Assert.Equal(120, b.Machine.Capture().StartedAt);
    }
}
