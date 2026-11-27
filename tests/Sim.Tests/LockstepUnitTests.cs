using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Lockstep;
using FactorySim.Opc;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>The transport and the two ways of moving the factory, with no database: a scripted MES says what each call answers.</summary>
public class LockstepUnitTests
{
    static readonly ScenarioConfig Scenario = ScenarioConfig.Named("stacker-only", 11, trays: 2);

    sealed class ScriptedMes : IEquipmentMes
    {
        public List<string> Calls { get; } = [];
        public Func<TrackInRequest, TxnOutcome> TrackIn { get; set; } = r => Allow(r.TxnId);
        public Func<StartRequest, TxnOutcome> Start { get; set; } = r => Accept(r.TxnId);
        public Func<TrackOutRequest, TxnOutcome> TrackOut { get; set; } = r => Accept(r.TxnId);

        public static TxnOutcome Allow(string txn) => new TxnOutcome.Decided(System.Text.Json.JsonSerializer.Serialize(new TrackInResponse(txn, HandshakeDecision.Allow, [], 3), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        public static TxnOutcome Accept(string txn) => new TxnOutcome.Decided(System.Text.Json.JsonSerializer.Serialize(new TxnResponse(txn, TxnDecision.Accept, []), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        public static TxnOutcome Reject(string txn, string code) => new TxnOutcome.Decided(System.Text.Json.JsonSerializer.Serialize(new TxnResponse(txn, TxnDecision.Reject, [new Reason(code, "t", "o", "e")]), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        public static TxnOutcome Refuse(string txn, string code) => new TxnOutcome.Decided(System.Text.Json.JsonSerializer.Serialize(new TrackInResponse(txn, HandshakeDecision.Reject, [new Reason(code, "t", "o", "e")], null), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        public Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct) { Calls.Add("track-in " + r.TxnId); return Task.FromResult(TrackIn(r)); }
        public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) { Calls.Add("start " + r.TxnId); return Task.FromResult(Start(r)); }
        public Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct) { Calls.Add("track-out " + r.TxnId); return Task.FromResult(TrackOut(r)); }
        // The M0 stacker kernel never moves trays or reports events (Task 8 widened the interface); a call here is recorded so a test would see it.
        public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) { Calls.Add("move-request " + r.TxnId); return Task.FromResult(Accept(r.TxnId)); }
        public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) { Calls.Add("move-start " + r.TxnId); return Task.FromResult(Accept(r.TxnId)); }
        public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) { Calls.Add("move-done " + r.TxnId); return Task.FromResult(Accept(r.TxnId)); }
        public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) { Calls.Add("report " + r.TxnId); return Task.FromResult(Accept(r.TxnId)); }
    }

    static LockstepFactory Factory(IEquipmentMes mes) => LockstepFactory.Start(Scenario, mes, NoLedger.Instance);
    static Task Run(LockstepFactory f, Func<LockstepFactory, bool>? stop = null) => f.RunAsync(stop, TestContext.Current.CancellationToken);
    static IEnumerable<string> Kinds(LockstepFactory f) => f.Events.Lines.Select(l => l.Split('|')[3]);

    /// <summary>
    /// TXN_CONFLICT: MES already holds this txn_id with other content, so the equipment used one of its numbers twice. With one thread and no network in lockstep mode
    /// that can only be a broken state (a restore that lost the seq), never something to wait out: the factory stops and says so, for any kind of call.
    /// </summary>
    [Theory]
    [InlineData("track-in")]
    [InlineData("start")]
    [InlineData("track-out")]
    public async Task A_reused_number_stops_the_factory(string call)
    {
        var mes = new ScriptedMes();
        switch (call)
        {
            case "track-in": mes.TrackIn = r => ScriptedMes.Refuse(r.TxnId, ReasonCodes.TxnConflict); break;
            case "start": mes.Start = r => ScriptedMes.Reject(r.TxnId, ReasonCodes.TxnConflict); break;
            default: mes.TrackOut = r => ScriptedMes.Reject(r.TxnId, ReasonCodes.TxnConflict); break;
        }
        await using var f = Factory(mes);
        var e = await Assert.ThrowsAsync<LockstepHaltedException>(() => Run(f));
        Assert.Contains("TXN_CONFLICT", e.Message);
    }

    [Fact]
    public async Task One_request_at_a_time_in_the_order_of_the_handshake()
    {
        var mes = new ScriptedMes();
        await Run(Factory(mes));
        Assert.Equal(new[]
        {
            "track-in STK-01:000001", "start STK-01:000002", "track-out STK-01:000003",
            "track-in STK-01:000004", "start STK-01:000005", "track-out STK-01:000006",
        }, mes.Calls);
    }

    [Fact]
    public async Task A_cycle_leaves_these_events_in_this_order()
    {
        await using var f = LockstepFactory.Start(Scenario with { Trays = 1 }, new ScriptedMes(), NoLedger.Instance);
        await Run(f);
        Assert.Equal(new[] { "arrive", "request", "track_in", "start", "start_report", "process_done", "finish", "track_out", "eject" }, Kinds(f));
    }

    [Fact]
    public async Task A_refused_track_in_starts_nothing_and_the_next_unit_comes()
    {
        var mes = new ScriptedMes();
        mes.TrackIn = r => r.Seq == 1 ? ScriptedMes.Refuse(r.TxnId, ReasonCodes.Hold) : ScriptedMes.Allow(r.TxnId);
        await using var f = Factory(mes);
        await Run(f);
        Assert.Contains("refused", Kinds(f));
        // M1: the refused tray waits in FactorySim and asks again an hour later (the brief's [가정]); the next tray went first meanwhile.
        Assert.Equal(new[] { "track-in STK-01:000001", "track-in STK-01:000002", "start STK-01:000003", "track-out STK-01:000004",
            "track-in STK-01:000005", "start STK-01:000006", "track-out STK-01:000007" }, mes.Calls);
        Assert.Equal(2, Kinds(f).Count(k => k == "eject"));
        Assert.DoesNotContain(true, f.Line.Memory.GetBits());
    }

    /// <summary>recovery-matrix section 3: the equipment has already acted, so a refused Track-out is not sent back to it.</summary>
    [Fact]
    public async Task A_refused_track_out_still_ejects_and_the_decision_is_on_the_line()
    {
        var mes = new ScriptedMes { TrackOut = r => ScriptedMes.Reject(r.TxnId, ReasonCodes.QtyMismatch) };
        await using var f = Factory(mes);
        await Run(f);
        Assert.Equal(2, Kinds(f).Count(k => k == "eject"));
        Assert.Equal(2, f.Events.Lines.Count(l => l.Contains("|track_out|") && l.Contains("|REJECT|")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_undecided_answer_stops_the_run_with_the_request_still_up(bool invalid)
    {
        var mes = new ScriptedMes { TrackIn = _ => invalid ? new TxnOutcome.Invalid("잘못된 요청") : new TxnOutcome.Unavailable("연결 끊김") };
        await using var f = Factory(mes);

        await Assert.ThrowsAsync<LockstepHaltedException>(() => Run(f));

        Assert.True(f.Line.Memory.GetBit(f.Line.Map.Bit("TrackInReq").Address)); // not dropped: the request stands
        Assert.Contains(f.Quiet().Blocking, b => b.Contains("TrackInReq"));
    }

    [Fact]
    public async Task The_clock_waits_for_the_answer_and_stands_still_during_it()
    {
        var seen = new List<long>();
        LockstepFactory? f = null;
        var mes = new ScriptedMes();
        mes.TrackIn = r => { seen.Add(f!.Line.Scheduler.Tick); seen.Add(r.FactoryTs); return ScriptedMes.Allow(r.TxnId); };
        f = Factory(mes);
        await Run(f, x => x.Line.Machine.State == EquipmentState.Running);
        Assert.Equal(seen[0], seen[1]);
        Assert.Equal(seen[0], f.Line.Scheduler.Tick);
    }

    [Fact]
    public async Task A_factory_held_at_a_quiet_point_runs_no_further_until_released()
    {
        await using var f = Factory(new ScriptedMes());
        await Run(f, x => x.Line.Machine.State == EquipmentState.Running);
        var report = await f.HoldAtQuietPointAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.True(report.IsQuiet);

        var lines = f.Events.Lines.Count;
        var run = Run(f);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(lines, f.Events.Lines.Count);

        f.Release();
        await run;
        Assert.True(f.Events.Lines.Count > lines);
    }

    [Fact]
    public async Task Same_seed_same_lines_with_no_database_at_all()
    {
        await using var a = Factory(new ScriptedMes());
        await using var b = Factory(new ScriptedMes());
        await Run(a);
        await Run(b);
        Assert.Equal(a.Events.Lines, b.Events.Lines);
    }

    /// <summary>Live mode after a restore: the same line, moved by elapsed time instead of event by event.</summary>
    [Fact]
    public void Elapsed_time_runs_the_events_that_came_due_each_at_its_own_tick()
    {
        var scheduler = new Scheduler();
        var memo = new List<long>();
        var line = FactorySim.Line.FactoryLine.Create(Scenario with { Trays = 2 }, scheduler, new Timed(memo), NoEvents.Instance);
        var first = scheduler.Peek()!.Tick;

        line.Advance(TimeSpan.FromSeconds(first - 1), TimeSpan.Zero);
        Assert.Equal(0, line.Trays);
        line.Advance(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, line.Trays);
        Assert.Equal(new[] { first }, memo); // the request carries the tick of the arrival
        Assert.True(scheduler.Peek()!.Tick > first);
        Assert.Equal(EquipmentState.TrackInRequested, line.Machine.State);
    }

    /// <summary>The tray count of a restored line, like the seq, has to outlive a restart. A tray fed after the restore would otherwise get its number a second time.</summary>
    [Fact]
    public async Task A_restored_line_keeps_each_tray_number_before_the_unit_arrives()
    {
        await using var saved = Factory(new ScriptedMes());
        await Run(saved, x => x.Line.Trays >= 1 && x.Line.Machine.State == EquipmentState.Running);
        var retained = new KeptNumbers();
        var state = saved.Capture();
        var line = FactorySim.Line.FactoryLine.FromState(state with { Scenario = state.Scenario with { Trays = 5 } }, Scheduler.Restore(state.Clock), NoLedger.Instance, NoEvents.Instance, retained);

        line.Advance(TimeSpan.FromSeconds(LockstepRig.StackerConfig.Release.TrayGapMaxS!.Value * 3), TimeSpan.Zero);

        Assert.True(line.Trays > 1);
        Assert.Equal(line.Trays, retained.Fed);
    }

    sealed class KeptNumbers : IRetainedNumbers
    {
        public long Seq { get; private set; }
        public long Fed { get; private set; }
        public void KeepSeq(long seq) => Seq = seq;
        public void KeepFed(long fed) => Fed = fed;
    }

    sealed class Timed(List<long> memo) : IEquipmentLedger
    {
        public void Record(LedgerEntry entry) => memo.Add(entry.FactoryTs);
    }

    [Fact]
    public async Task The_live_channel_never_makes_the_equipment_wait()
    {
        var memory = new ProvingLine.Contracts.Plc.PlcMemory(ProvingLine.Contracts.Plc.PlcMap.StackerV1.BitCount, ProvingLine.Contracts.Plc.PlcMap.StackerV1.WordCount);
        await using var channel = new OpcChannel(memory, new OpcServerOptions(0, Path.Combine(Path.GetTempPath(), "vgf-opcchannel-unused")));
        Assert.Equal(ChannelModes.Live, channel.Mode);
        Assert.True(channel.ExchangeAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);
    }
}
