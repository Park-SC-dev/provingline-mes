using System.Text.Json;
using Dapper;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Line.Machines;
using FactorySim.Lockstep;
using ProvingLine.Contracts;

namespace Sim.Tests;

/// <summary>
/// MES rules with no database, for kernel tests: every call is answered by a rule the test sets (default: allow, accept, and a crane gets REST-01, PRE-0001 ...
/// never mind which; tests that move trays set Move). Calls are recorded in order.
/// </summary>
public sealed class ScriptedLineMes : IEquipmentMes
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public List<string> Calls { get; } = [];
    public Func<TrackInRequest, TxnOutcome> TrackIn { get; set; } = r => Allow(r.TxnId);

    public static TxnOutcome Allow(string txn) => new TxnOutcome.Decided(JsonSerializer.Serialize(new TrackInResponse(txn, HandshakeDecision.Allow, [], 1), Json));
    public static TxnOutcome Refuse(string txn, string code, long? retryAfter = null) =>
        new TxnOutcome.Decided(JsonSerializer.Serialize(new TrackInResponse(txn, HandshakeDecision.Reject, [new Reason(code, "t", "o", "e")], null, RetryAfterS: retryAfter), Json));
    public static TxnOutcome Accept(string txn) => new TxnOutcome.Decided(JsonSerializer.Serialize(new TxnResponse(txn, TxnDecision.Accept, []), Json));

    public Task<TxnOutcome> TrackInAsync(TrackInRequest r, CancellationToken ct) { Calls.Add($"track-in {r.TxnId} {r.LotCode}"); return Task.FromResult(TrackIn(r)); }
    public Task<TxnOutcome> StartAsync(StartRequest r, CancellationToken ct) { Calls.Add($"start {r.TxnId} {r.LotCode}"); return Task.FromResult(Accept(r.TxnId)); }
    public Task<TxnOutcome> TrackOutAsync(TrackOutRequest r, CancellationToken ct) { Calls.Add($"track-out {r.TxnId} {r.LotCode}"); TrackOuts.Add(r); return Task.FromResult(Accept(r.TxnId)); }
    /// <summary>Every Track-out and equipment report as it came, for tests that read their fields.</summary>
    public List<TrackOutRequest> TrackOuts { get; } = [];
    public List<EquipmentReport> Reports { get; } = [];
    /// <summary>A crane's request: by default refused (NO_DESTINATION), so a test that moves trays says where to.</summary>
    public Func<MoveRequest, TxnOutcome> Move { get; set; } = r => new TxnOutcome.Decided(JsonSerializer.Serialize(
        new MoveResponse(r.TxnId, HandshakeDecision.Reject, [new Reason(ReasonCodes.NoDestination, "t", "o", "e")], r.CarrierCode, null, null), Json));
    public Func<MoveDoneRequest, TxnOutcome> Put { get; set; } = r => Accept(r.TxnId);

    public static TxnOutcome MoveTo(string txn, string tray, string to) =>
        new TxnOutcome.Decided(JsonSerializer.Serialize(new MoveResponse(txn, HandshakeDecision.Allow, [], tray, to, 1), Json));
    public static TxnOutcome Reject(string txn, string code) => new TxnOutcome.Decided(JsonSerializer.Serialize(new TxnResponse(txn, TxnDecision.Reject, [new Reason(code, "t", "o", "e")]), Json));

    public Task<TxnOutcome> MoveRequestAsync(MoveRequest r, CancellationToken ct) { Calls.Add($"move-request {r.TxnId} {r.CarrierCode ?? r.FromLocation}"); return Task.FromResult(Move(r)); }
    public Task<TxnOutcome> MoveStartAsync(MoveStartRequest r, CancellationToken ct) { Calls.Add($"move-start {r.TxnId} {r.CarrierCode}"); return Task.FromResult(Accept(r.TxnId)); }
    public Task<TxnOutcome> MoveDoneAsync(MoveDoneRequest r, CancellationToken ct) { Calls.Add($"move-done {r.TxnId} {r.CarrierCode} {r.ToLocation}"); return Task.FromResult(Put(r)); }
    public Task<TxnOutcome> ReportAsync(EquipmentReport r, CancellationToken ct) { Calls.Add($"report {r.TxnId}"); Reports.Add(r); return Task.FromResult(Accept(r.TxnId)); }
}

/// <summary>The five equipment types of process-units chapter 8, each in its own scenario, read from the shared line1-ci run.</summary>
[Collection(Line1ciCollection.Name)]
public class MachineTypeTests(Line1ciRun run)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static string F(string line, int i) => line.Split('|')[i];

    static readonly (string, string)[] Handshake =
        [("request", ""), ("track_in", "ALLOW"), ("start", ""), ("start_report", "ACCEPT"), ("finish", ""), ("track_out", "ACCEPT"), ("eject", "")];

    /// <summary>
    /// A full cycle: the handshake lines in order, and one process_done after the start at the tick of the finish. On a tick where another event ran first the
    /// machine, stepped to that tick, already finished, so process_done may come after the finish (M0 rule, Every_lot_that_arrived_has_exactly_one_process_done_line).
    /// </summary>
    static void FullCycle(IReadOnlyList<string> lines, string equipment, string unit)
    {
        var mine = lines.Where(l => F(l, 2) == equipment && F(l, 4) == unit).ToList();
        Assert.Equal(Handshake, mine.Where(l => F(l, 3) != "process_done").Select(l => (F(l, 3), F(l, 6))));
        var done = Assert.Single(mine, l => F(l, 3) == "process_done");
        Assert.True(mine.IndexOf(done) > mine.FindIndex(l => F(l, 3) == "start"), $"{equipment} {unit}: process_done 이 시작보다 앞입니다");
        Assert.Equal(F(mine.Single(l => F(l, 3) == "finish"), 0), F(done, 0));
    }

    /// <summary>
    /// The shared line1-ci run, read for each type: roll (start, run, the Track-out at the end, for P03, P04, P05, P07); batch (a mixer cycle with its tank transfer,
    /// and a dryer batch of 16 rolls of one pole that go in one by one, dry together and come out one by one); single (a stacker tray of 24 readings, made into
    /// 24 stacks); long (slots running at the same time, one handshake at a time); crane (request, pick and put in one second, for each crane).
    /// </summary>
    [Theory]
    [InlineData("roll")]
    [InlineData("batch")]
    [InlineData("single")]
    [InlineData("long")]
    [InlineData("crane")]
    public async Task Each_type_runs_its_scenario(string type)
    {
        var lines = run.Rig.Lines.ToList();
        await using var c = await run.Rig.Db.OpenAsync();
        switch (type)
        {
            case "roll":
                foreach (var (code, op) in new[] { ("COAT-C1", 3), ("CAL-C1", 4), ("SLIT-A1", 5), ("NOTCH-A1", 7) })
                {
                    var lot = lines.First(l => F(l, 2) == code && F(l, 3) == "track_in" && F(l, 6) == "ALLOW").Split('|')[4];
                    FullCycle(lines, code, lot);
                    Assert.Equal((op, "D"), await c.QuerySingleAsync<(int, string)>(
                        "SELECT s.op_id::int, s.run_state::text FROM wip.step_results s JOIN wip.lots l USING (lot_id) JOIN mdm.equipment e USING (equipment_id) WHERE l.lot_code = @lot AND e.equipment_code = @code",
                        new { lot, code }));
                }
                Assert.Equal(4, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.lots WHERE lot_code LIKE 'LOT-SLIT-C-%' AND opened_at = (SELECT min(opened_at) FROM wip.lots WHERE lot_code LIKE 'LOT-SLIT-C-%')"));
                break;
            case "batch":
                var batch = lines.First(l => F(l, 2) == "MIX-C1" && F(l, 3) == "track_in" && F(l, 6) == "ALLOW").Split('|')[4];
                FullCycle(lines, "MIX-C1", batch);
                Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.vessel_transfers v JOIN wip.units u ON u.unit_id = v.batch_unit_id WHERE 'LOT-' || u.unit_code = @batch", new { batch }));
                var groups = (await c.QueryAsync<(long Group, string Equipment, int Runs, int Poles, int Done, long FirstIn, long LastIn, long FirstOut)>("""
                    SELECT s.run_group_id, e.equipment_code, count(*)::int, count(DISTINCT substr(l.lot_code, 10, 1))::int, count(*) FILTER (WHERE s.run_state = 'D')::int,
                           min(s.track_in_at), max(s.track_in_at), min(s.track_out_at)
                    FROM wip.step_results s JOIN wip.lots l USING (lot_id) JOIN mdm.equipment e USING (equipment_id) WHERE s.op_id = 6 GROUP BY 1, 2 ORDER BY 1
                    """)).ToList();
                // Task 11: a batch can still be drying when the 72 h end (shift slow-downs and breakdowns move the times): its runs are in, none done yet.
                // A batch has sixteen rolls of one pole, unless MES refused one of its rolls (BatchMachine [가정]: the batch goes on without it; on PM_DUE
                // the rolls not yet asked for go back too), so a short batch is only allowed on a dryer that had a refusal in this run. Done is all or none.
                var refusedDryers = (await c.QueryAsync<string>(
                    "SELECT DISTINCT e.equipment_code FROM audit.track_in_decisions d JOIN mdm.equipment e USING (equipment_id) WHERE d.op_id = 6 AND d.result = 'REJECT'")).ToHashSet();
                Assert.Contains(groups, g => g.Done > 0);
                Assert.All(groups, g => Assert.Equal(1, g.Poles));
                Assert.All(groups, g => Assert.True(g.Runs == LineConfig.DryBatchRolls || (g.Runs < LineConfig.DryBatchRolls && refusedDryers.Contains(g.Equipment)),
                    $"건조 배치 {g.Group} ({g.Equipment}): 실행 {g.Runs}개, 거부 있던 건조기 {string.Join(",", refusedDryers)}"));
                Assert.All(groups, g => Assert.True(g.Done == 0 || g.Done == g.Runs, $"건조 배치 {g.Group}: 끝난 실행 {g.Done}/{g.Runs}"));
                Assert.All(groups.Where(g => g.Done > 0), g => Assert.True(g.LastIn < g.FirstOut, $"건조 배치 {g.Group}: 마지막 투입 {g.LastIn} 전에 배출 {g.FirstOut}"));
                break;
            case "single":
                var stacks = (await c.QueryAsync<(int Cells, int Good, int Ng)>("""
                    SELECT (SELECT count(*)::int FROM wip.cell_results r WHERE r.run_id = s.run_id), s.qty_good, s.qty_ng FROM wip.step_results s WHERE s.op_id = 8 AND s.run_state = 'D'
                    """)).ToList();
                Assert.NotEmpty(stacks);
                Assert.All(stacks, t => Assert.Equal((24, 24), (t.Cells, t.Good + t.Ng)));
                var tray = lines.First(l => F(l, 2).StartsWith("STK-", StringComparison.Ordinal) && F(l, 3) == "track_out" && F(l, 6) == "ACCEPT");
                FullCycle(lines, F(tray, 2), F(tray, 4));
                Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM wip.cells") > 0); // P11 made cells of the stacks
                break;
            case "long":
                // Two P13 runs on different slots of AGE-PRE overlap in time; the handshake still takes one request at a time (no AGE-PRE line between a request and its start).
                Assert.True(await c.ExecuteScalarAsync<bool>("""
                    SELECT EXISTS (SELECT 1 FROM wip.step_results a JOIN wip.step_results b ON a.equipment_id = b.equipment_id AND a.run_id < b.run_id AND a.slot_no <> b.slot_no
                                   JOIN mdm.equipment e ON e.equipment_id = a.equipment_id
                                   WHERE e.equipment_code = 'AGE-PRE' AND a.op_id = 13 AND b.started_at < a.track_out_at)
                    """));
                var pre = lines.Where(l => F(l, 2) == "AGE-PRE" && F(l, 3) is "request" or "start" or "finish" or "eject").Select(l => F(l, 3)).ToList();
                for (var i = 0; i < pre.Count; i++)
                    if (pre[i] == "request") Assert.Equal("start", pre[i + 1]);
                Assert.Contains(lines, l => F(l, 2) == "RACK-01" && F(l, 3) == "track_in" && F(l, 6) == "ALLOW");
                break;
            case "crane":
                foreach (var crane in new[] { "CRN-A01", "CRN-A02", "CRN-W1" })
                {
                    var req = lines.FindIndex(l => F(l, 2) == crane && F(l, 3) == "move_request" && F(l, 6) == "ALLOW");
                    Assert.True(req >= 0, $"{crane} 의 이동 허가가 없습니다");
                    var after = lines.Skip(req).Where(l => F(l, 2) == crane).Take(6).Select(l => (F(l, 0), F(l, 3), F(l, 6))).ToList();
                    var tick = F(lines[req], 0);
                    Assert.Equal(new[] { (tick, "move_request", "ALLOW"), (tick, "start", ""), (tick, "move_start", "ACCEPT"), (tick, "finish", ""), (tick, "move_done", "ACCEPT"), (tick, "eject", "") }, after);
                }
                Assert.True(await c.ExecuteScalarAsync<long>("SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Ship'") > 0); // the dock shipped (J21)
                break;
        }
    }

    /// <summary>
    /// P11 sends its peel sample (Summary slot 1, config measure[] area "summary", every 10) on one tray in ten, the k-th tray of cells (first cell
    /// number (k × 24) + 1) when k is a multiple of 10 [가정], and MES stores it in qual.run_measurements, judged on the seed's lower limit 40 N/15mm: 95 ± 5 [E]
    /// passes every time, so no SEAL_PEEL_LOW Hold. No other tray operation sends a summary yet; the electrode ones do since Task 2.
    /// </summary>
    [Fact]
    public async Task P11_sends_its_peel_sample_on_one_tray_in_ten()
    {
        await using var c = await run.Rig.Db.OpenAsync();
        var runs = (await c.QueryAsync<(long Run, long First, double? Peel, string? Result, bool Judged)>("""
            SELECT s.run_id, (SELECT min(substr(u.unit_code, 6)::bigint) FROM wip.units u WHERE u.born_txn_no = s.out_txn_no AND u.unit_rank = 7),
                   m.value_num, m.result, m.spec_limit_id IS NOT NULL
            FROM wip.step_results s LEFT JOIN qual.run_measurements m ON m.run_id = s.run_id AND m.characteristic = 'peel_n_15mm'
            WHERE s.op_id = 11 AND s.run_state = 'D' ORDER BY 2
            """)).ToList();
        Assert.True(runs.Count >= 10, $"P11 실행 {runs.Count}개");
        Assert.All(runs, r => Assert.Equal((r.First - 1) / NewLots.TrayCells % 10 == 0, r.Peel is not null));
        var samples = runs.Where(r => r.Peel is not null).ToList();
        Assert.NotEmpty(samples);
        Assert.All(samples, r => Assert.Equal(("OK", true), (r.Result, r.Judged)));
        Assert.All(samples, r => Assert.InRange(r.Peel!.Value, 95 - 6 * 5, 95 + 6 * 5));
        // the other summaries of the run are the electrode ones (P2 Task 2, PhysicsLineTests.Electrode_summaries_reach_mes) and, since P2 Task 8, P08's dew point and
        // the aging temperatures of P13, P16, P21 (PhysicsLineTests.Aging_summaries_reach_mes); no other tray operation sends one
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM qual.run_measurements WHERE op_id NOT IN (1, 3, 4, 5, 6, 7, 8, 11, 13, 16, 21)"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM qual.holds WHERE reason_code = 'SEAL_PEEL_LOW'"));
    }

}

/// <summary>The two places the kernel must hold back, with scripted MES answers and no database (no shared line run needed).</summary>
public class MachineLimitTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// J34: a tray a crane put on a port that is refused stays on the port and holds it (the machine takes no other tray), and asks again after the seconds MES gave
    /// (MIN_TIME, RetryAfterS); a refused conveyor tray goes to FactorySim's waiting place and the machine takes the next tray at once.
    /// </summary>
    [Fact]
    public async Task Rejected_tray_is_parked_and_retried()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var mes = new ScriptedLineMes();
        var asked = new Dictionary<string, int>();
        mes.TrackIn = r =>
        {
            var n = asked[r.LotCode] = asked.GetValueOrDefault(r.LotCode) + 1;
            return (r.LotCode, n) switch
            {
                ("LOT-T-09901", 1) => ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.MinTime, 30), // the port tray: 30 s still to wait
                ("LOT-T-09903", 1) => ScriptedLineMes.Refuse(r.TxnId, ReasonCodes.Hold),        // the conveyor tray: held, ask again in an hour
                _ => ScriptedLineMes.Allow(r.TxnId),
            };
        };

        TrayState Tray(string code, int op, string? at) => line.State.Trays[code] = new TrayState
        {
            Code = code, Lot = "LOT-" + code, Op = op, Positions = [.. Enumerable.Range(1, 24)], Location = at,
        };
        // On DEG-1's port, put there by a crane; and one more for DEG in the operation's queue, to show the port holds DEG-1 and the queue goes to another DEG.
        Tray("T-09901", 17, "DEG-1-PORT");
        line.MachineOf("DEG-1").Placed("T-09901", 1);
        Tray("T-09902", 17, null);
        line.Enqueue("17", "T-09902", 0);
        // Three trays for the two HIPOTs on their conveyor: HIPOT-1 gets the first, HIPOT-2 the second, the third waits.
        foreach (var code in new[] { "T-09903", "T-09904", "T-09905" })
        {
            Tray(code, 9, null);
            line.Enqueue("9", code, 0);
        }

        var deg = (TrayMachine)line.MachineOf("DEG-1");
        var hipot = (TrayMachine)line.MachineOf("HIPOT-1");
        var channels = new[] { deg, hipot }.Select(m => (m, new DirectChannel(m.Memory, m.Map, m.Code, mes, (_, _, _, _, _) => { }))).ToList();
        async Task Settle()
        {
            for (var i = 0; i < 40; i++)
            {
                line.Poll();
                foreach (var (m, ch) in channels)
                {
                    m.Handshake.Step(TimeSpan.FromSeconds(line.Scheduler.Tick) - m.Handshake.FactoryNow, TimeSpan.Zero);
                    await ch.ExchangeAsync(Ct);
                }
            }
        }

        await Settle();
        // The port tray was refused and stayed; the machine did not take the conveyor tray. The refused conveyor tray waits, the next one went in.
        Assert.Equal("T-09901", deg.Model.Port);
        Assert.Null(deg.Model.Current);
        Assert.Equal(30, deg.Model.RetryAt);
        Assert.Equal("T-09902", line.MachineOf("DEG-2").Model.Current); // the free DEG took the queue's tray, DEG-1 did not
        Assert.Empty(line.Queue("17"));
        Assert.Equal("T-09905", hipot.Model.Current); // refused, HIPOT-1 took the next tray at once
        Assert.Equal("T-09904", line.MachineOf("HIPOT-2").Model.Current);
        Assert.Equal(["T-09903"], line.Queue("9"));
        Assert.Equal(3600, line.Tray("T-09903").ReadyAt);

        // At the second MES gave, the port tray asks again and goes in; the conveyor tray behind it still waits for the port.
        while (line.Scheduler.Peek() is { Tick: < 30 }) line.Handle(line.Scheduler.Take()!);
        Assert.Equal(30, line.Scheduler.Peek()!.Tick);
        line.Handle(line.Scheduler.Take()!);
        await Settle();
        Assert.Equal("T-09901", deg.Model.Current);
        Assert.Null(deg.Model.Port);
        Assert.Equal(2, mes.Calls.Count(c => c.StartsWith("track-in DEG-1:", StringComparison.Ordinal)));
        Assert.Equal(["track-in DEG-1:000001 LOT-T-09901", "track-in DEG-1:000002 LOT-T-09901"], mes.Calls.Where(c => c.StartsWith("track-in DEG-1:", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Carry note N15: an 11-cell tray whose drops were all over 5.4 mV. The tester called every cell OK, so the tray went on to P23, but MES made all of them NG
    /// and closed the lot at P22; P23 refuses it with LOT_CLOSED (MES's half: P22_all_mes_ng_closes_the_lot_and_p23_refuses_lot_closed). The operator pulls it:
    /// one refusal, no retry, its stacks' hidden state is gone, and it is an empty tray again. The FIN machine takes the next tray.
    /// </summary>
    [Fact]
    public Task A_tray_mes_closed_at_p22_is_pulled_at_p23() => P23RefusalAsync(ReasonCodes.LotClosed, pulled: true);

    /// <summary>
    /// Task 8 review: STEP_MISMATCH for a lot that is still open (not yet at this step) is not a closed lot. The tray is not pulled: it keeps its cells and
    /// its hidden state, and asks again after the hour (RetryDelay).
    /// </summary>
    [Fact]
    public Task A_p23_step_mismatch_for_an_open_lot_is_retried_not_pulled() => P23RefusalAsync(ReasonCodes.StepMismatch, pulled: false);

    static async Task P23RefusalAsync(string refusal, bool pulled)
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        const string closed = "T-09980", next = "T-09981";
        const long first = 9_000_001;
        foreach (var code in new[] { closed, next })
        {
            line.State.Trays[code] = new TrayState { Code = code, Lot = "LOT-" + code, Op = 23, Positions = [.. Enumerable.Range(1, 11)], Phys = new TrayPhysics { FirstStack = first } };
            line.Enqueue("23", code, 0);
        }
        foreach (var pos in Enumerable.Range(1, 11))
            line.State.Physics.Stacks[FactorySim.Measure.LinePhysics.StackCode(first, pos)] = new StackTruthState(0, 0, 0);
        line.State.Trays[next].Phys = null; // the next tray needs no hidden state for this test

        var mes = new ScriptedLineMes();
        mes.TrackIn = r => r.LotCode == "LOT-" + closed ? ScriptedLineMes.Refuse(r.TxnId, refusal) : ScriptedLineMes.Allow(r.TxnId);
        var fins = new[] { "FIN-1", "FIN-2" }.Select(c => (TrayMachine)line.MachineOf(c)).ToList();
        var channels = fins.Select(m => (m, new DirectChannel(m.Memory, m.Map, m.Code, mes, (_, _, _, _, _) => { }))).ToList();
        async Task Settle()
        {
            for (var i = 0; i < 40; i++)
            {
                line.Poll();
                foreach (var (m, ch) in channels)
                {
                    m.Handshake.Step(TimeSpan.FromSeconds(line.Scheduler.Tick) - m.Handshake.FactoryNow, TimeSpan.Zero);
                    await ch.ExchangeAsync(Ct);
                }
            }
        }

        await Settle();
        // an hour on (a refused tray's retry, RetryDelay): the pulled tray is not asked for again, an open lot's tray is
        while (line.Scheduler.Peek() is { Tick: <= 3600 }) { line.Handle(line.Scheduler.Take()!); await Settle(); }
        var asked = mes.Calls.Count(c => c.StartsWith("track-in ", StringComparison.Ordinal) && c.EndsWith(" LOT-" + closed, StringComparison.Ordinal));
        if (!pulled)
        {
            Assert.Equal(2, asked);
            Assert.True(line.State.Trays.ContainsKey(closed));
            Assert.Equal(11, line.Tray(closed).Positions.Count);
            Assert.Equal(11, line.State.Physics.Stacks.Count);
            Assert.DoesNotContain(closed, line.State.EmptyTrays);
            Assert.Equal(0, line.State.Emptied);
            return;
        }
        Assert.Equal(1, asked);
        Assert.False(line.State.Trays.ContainsKey(closed));
        Assert.Contains(closed, line.State.EmptyTrays);
        Assert.Empty(line.State.Physics.Stacks);
        Assert.Equal(1, line.State.Emptied);
        Assert.DoesNotContain(closed, line.Queue("23"));
        Assert.All(fins, m => Assert.NotEqual(closed, m.Model.Current));
        Assert.Contains(fins, m => m.Model.Current == next || mes.Calls.Contains($"track-in {m.Code}:000001 LOT-{next}"));
    }

    /// <summary>
    /// Carry item 4: the dock refused a shipment (a Hold came between the request and the put): MES left the tray on its warehouse slot and ended the job, so FactorySim
    /// keeps it there and the FIFO outbound asks again an hour later; then it ships and the tray is an empty tray again.
    /// </summary>
    [Fact]
    public async Task A_refused_dock_put_leaves_the_tray_in_the_warehouse()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        const string tray = "T-09990";
        line.State.Trays[tray] = new TrayState { Code = tray, Lot = "LOT-" + tray, Op = 24, Positions = [.. Enumerable.Range(1, 24)], Location = "WH-0005" };
        var wh = (LongMachine)line.MachineOf("WH-1");
        Assert.True(wh.Load(tray, 5));
        wh.Model.Slots[5].State = "pick"; // out of P24, waiting for the warehouse crane
        line.State.Trays[tray].Op = 25;
        line.Cranes.Add("CRN-W1", new MoveTask(null, "WH-1", 25, false));

        var mes = new ScriptedLineMes { Move = r => ScriptedLineMes.MoveTo(r.TxnId, tray, "DOCK-1") };
        var refuse = true;
        mes.Put = r => refuse ? ScriptedLineMes.Reject(r.TxnId, ReasonCodes.Hold) : ScriptedLineMes.Accept(r.TxnId);
        var crane = line.MachineOf("CRN-W1");
        var channel = new DirectChannel(crane.Memory, crane.Map, crane.Code, mes, (kind, _, _, decision, _) => crane.Decided(kind, decision));
        async Task Settle()
        {
            for (var i = 0; i < 20; i++)
            {
                crane.Poll();
                crane.Handshake.Step(TimeSpan.FromSeconds(line.Scheduler.Tick) - crane.Handshake.FactoryNow, TimeSpan.Zero);
                await channel.ExchangeAsync(Ct);
            }
        }

        await Settle();
        Assert.Equal(["move-request CRN-W1:000001 WH-1", "move-start CRN-W1:000002 T-09990", "move-done CRN-W1:000003 T-09990 DOCK-1"], mes.Calls);
        Assert.Equal("WH-0005", line.Tray(tray).Location);
        Assert.Equal("pick", wh.Model.Slots[5].State);
        Assert.Equal(0, line.State.Shipped);
        Assert.Equal(1, line.Cranes.Count("CRN-W1"));
        Assert.DoesNotContain(tray, line.State.EmptyTrays);

        refuse = false;
        while (line.Scheduler.Peek() is { Tick: < 3600 } e) line.Handle(line.Scheduler.Take()!);
        line.Handle(line.Scheduler.Take()!); // the wake at 3600
        await Settle();
        Assert.Equal(1, line.State.Shipped);
        Assert.False(line.State.Trays.ContainsKey(tray));
        Assert.False(wh.Model.Slots.ContainsKey(5));
        Assert.Equal(tray, line.State.EmptyTrays[^1]);
    }

    /// <summary>
    /// Task 11 ruling (a): MCS refuses to take a held tray to equipment that works it (MoveRequest REJECT HOLD). The crane parks it: the tray stays on its rack
    /// position, is counted in LineState.Parked, and is never asked for again (an hourly retry would only be refused again: M1 has no Hold release). So it never
    /// reaches a DEG port. A tray that is not held is moved as before.
    /// </summary>
    [Fact]
    public async Task A_held_tray_is_parked_and_never_reaches_a_deg_port()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        const string held = "T-09970", free = "T-09971";
        foreach (var (tray, slot) in new[] { (held, 5), (free, 6) })
        {
            line.State.Trays[tray] = new TrayState { Code = tray, Lot = "LOT-" + tray, Op = 17, Positions = [.. Enumerable.Range(1, 24)], Location = $"RACK-01-P{slot:D2}" };
            line.Cranes.Add("CRN-A01", new MoveTask(tray, $"RACK-01-P{slot:D2}", 17, false));
        }
        var mes = new ScriptedLineMes
        {
            Move = r => r.CarrierCode == held
                ? new TxnOutcome.Decided(System.Text.Json.JsonSerializer.Serialize(new MoveResponse(r.TxnId, HandshakeDecision.Reject, [new Reason(ReasonCodes.Hold, "lot:LOT-" + held, "hold_id=1", "active_holds=0")], held, null, null),
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)))
                : ScriptedLineMes.MoveTo(r.TxnId, r.CarrierCode!, "DEG-1-PORT"),
        };
        var crane = line.MachineOf("CRN-A01");
        var channel = new DirectChannel(crane.Memory, crane.Map, crane.Code, mes, (kind, _, _, decision, _) => crane.Decided(kind, decision));
        async Task Settle()
        {
            for (var i = 0; i < 30; i++)
            {
                crane.Poll();
                crane.Handshake.Step(TimeSpan.FromSeconds(line.Scheduler.Tick) - crane.Handshake.FactoryNow, TimeSpan.Zero);
                await channel.ExchangeAsync(Ct);
            }
        }

        await Settle();
        while (line.Scheduler.Peek() is { Tick: <= 7200 }) { line.Handle(line.Scheduler.Take()!); await Settle(); }
        Assert.Equal([held], line.State.Parked);
        Assert.Equal(1, mes.Calls.Count(c => c.StartsWith("move-request", StringComparison.Ordinal) && c.EndsWith(held, StringComparison.Ordinal))); // asked once, never again
        Assert.Equal("RACK-01-P05", line.Tray(held).Location);
        Assert.Equal(0, line.Cranes.Count("CRN-A01"));
        Assert.DoesNotContain(mes.Calls, c => c.StartsWith("move-done", StringComparison.Ordinal) && c.Contains(held, StringComparison.Ordinal));
        Assert.Equal("T-09971", line.MachineOf("DEG-1").Model.Port); // the free tray went on as before
    }

    /// <summary>
    /// A refused put anywhere but the dock (a port, a position, REST) has no reaction in M1: FactorySim would believe the tray is there and MES would not.
    /// In lockstep mode the run stops with a sentence instead of moving the tray silently.
    /// </summary>
    [Fact]
    public async Task A_refused_put_off_the_dock_stops_the_run()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        const string tray = "T-09980";
        line.State.Trays[tray] = new TrayState { Code = tray, Lot = "LOT-" + tray, Op = 13, Positions = [.. Enumerable.Range(1, 24)], Location = "FILL-1-PORT" };
        line.Cranes.Add("CRN-A01", new MoveTask(tray, "FILL-1-PORT", 13, false));
        var mes = new ScriptedLineMes { Move = r => ScriptedLineMes.MoveTo(r.TxnId, tray, "PRE-0001"), Put = r => ScriptedLineMes.Reject(r.TxnId, ReasonCodes.Hold) };
        var crane = line.MachineOf("CRN-A01");
        var channel = new DirectChannel(crane.Memory, crane.Map, crane.Code, mes, (kind, _, _, decision, _) => crane.Decided(kind, decision));

        var e = await Assert.ThrowsAsync<LockstepHaltedException>(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                crane.Poll();
                crane.Handshake.Step(TimeSpan.Zero, TimeSpan.Zero);
                await channel.ExchangeAsync(Ct);
            }
        });
        Assert.Contains("PRE-0001", e.Message);
        Assert.Equal("FILL-1-PORT", line.Tray(tray).Location); // not moved
        Assert.False(((LongMachine)line.MachineOf("AGE-PRE")).Model.Slots.ContainsKey(1));
    }

    /// <summary>
    /// The Track-out record lives only in the running handshake, not in the stored machine state. A state taken with TrackOutReq up (the quiet-point rule forbids
    /// it) would eject with no record: the restored machine says so instead of failing later with a null.
    /// </summary>
    [Fact]
    public async Task An_eject_without_its_record_is_refused_with_a_sentence()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("stacker-only", 1, trays: 0), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        line.State.Trays["T-00001"] = new TrayState { Code = "T-00001", Lot = "LOT-DEMO-00001", Op = 8 };
        line.Enqueue("8", "T-00001", 0);
        var stacker = line.MachineOf("STK-01");
        var mes = new ScriptedLineMes();
        var channel = new DirectChannel(stacker.Memory, stacker.Map, stacker.Code, mes, (_, _, _, _, _) => { });
        for (var i = 0; i < 10 && stacker.Handshake.State != EquipmentState.Running; i++)
        {
            line.Poll();
            stacker.Handshake.Step(TimeSpan.Zero, TimeSpan.Zero);
            await channel.ExchangeAsync(Ct);
        }
        stacker.Handshake.Step(TimeSpan.FromSeconds(300), TimeSpan.Zero); // the process ends: TrackOutReq goes up, nobody has answered
        Assert.Equal(EquipmentState.TrackOutRequested, stacker.Handshake.State);

        var restored = FactoryLine.FromState(line.Capture(new LedgerPosition(0), new EventPosition(0, "")), Scheduler.Restore(line.Scheduler.Capture()), NoLedger.Instance, NoEvents.Instance);
        var again = restored.MachineOf("STK-01");
        var hosted = new DirectChannel(again.Memory, again.Map, again.Code, mes, (_, _, _, _, _) => { });
        await hosted.ExchangeAsync(Ct); // MES acknowledges the Track-out
        var e = Assert.Throws<StateFormatException>(() => again.Handshake.Step(TimeSpan.Zero, TimeSpan.Zero));
        Assert.Contains("Track-out", e.Message);
    }

    /// <summary>
    /// A refusal about the machine (PM_DUE here) stops it asking for an hour; a busy slot (EQUIPMENT_STATE: MES still has a run open on that slot, the M0 crash case
    /// that recovery closes in M3) is about the request, so the refused tray waits its hour and the next tray is asked for at once, as M0 did.
    /// </summary>
    [Theory]
    [InlineData(ReasonCodes.PmDue, false)]
    [InlineData(ReasonCodes.EquipmentState, true)]
    public async Task Only_machine_refusals_pause_the_machine(string code, bool nextGoesAtOnce)
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("stacker-only", 1, trays: 0), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var mes = new ScriptedLineMes();
        mes.TrackIn = r => r.LotCode == "LOT-DEMO-00001" ? ScriptedLineMes.Refuse(r.TxnId, code) : ScriptedLineMes.Allow(r.TxnId);
        foreach (var n in new[] { 1, 2 })
        {
            var tray = $"T-{n:D5}";
            line.State.Trays[tray] = new TrayState { Code = tray, Lot = $"LOT-DEMO-{n:D5}", Op = 8 };
            line.Enqueue("8", tray, 0);
        }
        var stacker = line.MachineOf("STK-01");
        var channel = new DirectChannel(stacker.Memory, stacker.Map, stacker.Code, mes, (_, _, _, _, _) => { });
        for (var i = 0; i < 20; i++)
        {
            line.Poll();
            stacker.Handshake.Step(TimeSpan.Zero, TimeSpan.Zero);
            await channel.ExchangeAsync(Ct);
        }

        Assert.Equal(nextGoesAtOnce, mes.Calls.Contains("track-in STK-01:000002 LOT-DEMO-00002"));
        Assert.Equal(nextGoesAtOnce ? "T-00002" : null, stacker.Model.Current);
        Assert.Equal(3600, line.Tray("T-00001").ReadyAt);
    }

    /// <summary>
    /// J22, carry item 6: an alarm, PM or die change goes on the Track-out bit only while the machine is idle. With a tray in it, or a handshake running, the kernel
    /// refuses the report and writes nothing; idle, it takes it. Task 11 decides when to ask.
    /// </summary>
    [Fact]
    public void Reports_only_when_the_machine_is_idle()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var stacker = line.MachineOf("STK-1");
        var pm = ProvingLine.Contracts.Plc.PlcMap.ResultPmStarted;

        stacker.Model.Current = "T-09999"; // a tray in it
        Assert.False(stacker.TryReport(pm, "PM-TIME"));
        Assert.Equal(0, stacker.Handshake.QueueLength);

        stacker.Model.Current = null;
        Assert.True(stacker.TryReport(pm, "PM-TIME"));
        Assert.Equal(1, stacker.Handshake.QueueLength);
        Assert.False(stacker.TryReport(pm, "PM-TIME")); // one already waits: not idle for a second
    }

    /// <summary>A long machine never asks for a slot it does not have: AGE-PRE takes 540 trays (36 h pre-aging), the 541st is not loaded and no request is ever made for it.</summary>
    [Fact]
    public async Task Long_machine_respects_slot_count()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var pre = (LongMachine)line.MachineOf("AGE-PRE");
        var mes = new ScriptedLineMes();
        var channel = new DirectChannel(pre.Memory, pre.Map, pre.Code, mes, (_, _, _, _, _) => { });
        for (var n = 1; n <= 541; n++)
        {
            var code = $"T-{9000 + n:D5}";
            line.State.Trays[code] = new TrayState { Code = code, Lot = "LOT-" + code, Op = 13, Positions = [.. Enumerable.Range(1, 24)], Location = $"PRE-{n:D4}" };
            Assert.Equal(n <= 540, pre.Load(code, n));
        }
        Assert.False(pre.Load("T-09001", 1)); // a slot in use is not taken twice either

        for (var i = 0; i < 6000 && (pre.Model.Loads.Count > 0 || !pre.HandshakeFree); i++)
        {
            pre.Poll();
            pre.Handshake.Step(TimeSpan.Zero, TimeSpan.Zero);
            await channel.ExchangeAsync(Ct);
        }
        var requests = mes.Calls.Where(c => c.StartsWith("track-in ", StringComparison.Ordinal)).ToList();
        Assert.Equal(540, requests.Count);
        Assert.DoesNotContain(requests, c => c.EndsWith("LOT-T-09541", StringComparison.Ordinal));
        Assert.Equal(540, pre.Model.Slots.Values.Count(s => s.State == "run"));
        Assert.Equal(540, requests.Distinct().Count()); // one handshake at a time, each its own number
    }
}
