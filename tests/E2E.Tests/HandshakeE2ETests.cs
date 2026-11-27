using System.Text.Json;
using Dapper;
using Eap.Gateway;
using FactorySim.Equipment;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Plant.Mes.TrackIn;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace E2E.Tests;

/// <summary>Real OPC UA, real SQLite, real HTTP, real PostgreSQL (see Line). These stop at the database; screen events are tested in Task 8.</summary>
public class HandshakeE2ETests
{
    const string Lot = "LOT-1";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static Task<long> Long(Line l, string sql) => l.Scalar<long>(sql);
    static async Task<long> StatusNumber(Line l, string field) => (await l.StatusAsync()).GetProperty(field).GetInt64();

    static Task PlaceHold(Line l) => l.Db.OpenAsync().ContinueWith(async t =>
    {
        await using var c = t.Result;
        await c.ExecuteAsync("""
            INSERT INTO audit.txn_log (txn_id, txn_kind, source_kind, request_hash, response_json, actor, actor_role, reason_code, factory_at)
            VALUES ('SYS:hold1', 'Hold', 'SYS', decode(repeat('00', 32), 'hex'), '{}', 'qa', 'quality', 'Q1', 0);
            INSERT INTO qual.holds (hold_kind, scope_kind, lot_id, reason_code, placed_by, placed_at, placed_txn_no)
            SELECT 'quality', 'lot', lot_id, 'Q1', 'qa', 0, (SELECT txn_no FROM audit.txn_log WHERE txn_id = 'SYS:hold1') FROM wip.lots WHERE lot_code = 'LOT-1';
            """);
    }).Unwrap();

    [Fact]
    public async Task Cycle_reaches_db()
    {
        await using var l = await Line.CreateAsync();
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "Track-out이 DB에 커밋됨");

        Assert.Equal(1, await l.Scalar<int>("""
            SELECT count(*) FROM wip.step_results s JOIN wip.lots l USING (lot_id) JOIN mdm.equipment e USING (equipment_id)
            WHERE l.lot_code = 'LOT-1' AND e.equipment_code = 'STK-01' AND s.op_id = 10 AND s.qty_in = 10 AND s.qty_good = 10 AND s.qty_ng = 0
            """));
        Assert.Equal(new[] { "STK-01:000001|TrackIn", "STK-01:000002|Start", "STK-01:000003|TrackOut" }, await Ledger(l));
        // Times are what the equipment wrote: Track-out is one process time (6 factory seconds) or more after the start.
        Assert.True(await l.Scalar<long>("SELECT track_out_at - started_at FROM wip.step_results") >= 6);
        Assert.True(await l.Scalar<bool>("SELECT started_at >= track_in_at FROM wip.step_results"));
        Assert.Equal(1, await l.Scalar<int>("SELECT count(*) FROM wip.step_results s JOIN audit.txn_log t ON t.txn_no = s.start_txn_no WHERE t.txn_id = 'STK-01:000002'"));
        Assert.Equal(("wait", 2), await LotPosition(l));

        await Line.Until(() => l.Machine.State == EquipmentState.Idle && !l.Bit("TrackOutAck") && !l.Bit("TrackInAck") && !l.Bit("TrackOutReq"), "handshake 비트가 모두 내려감");
        var s = await l.StatusAsync();
        Assert.True(s.GetProperty("connected").GetBoolean());
        Assert.Equal(0, s.GetProperty("spoolDepth").GetInt64());
        Assert.Equal(3, s.GetProperty("lastSeqByEquipment").GetProperty("STK-01").GetInt64());
        Assert.Equal(0, s.GetProperty("gaps").GetInt64());
        Assert.Equal(0, s.GetProperty("dropped").GetInt64());
        Assert.Equal(0, s.GetProperty("deadLetters").GetInt64());
        Assert.Equal(0, s.GetProperty("tornReads").GetInt64());
        Assert.Equal(0, s.GetProperty("seqResets").GetInt64());
    }

    static async Task<string[]> Ledger(Line l)
    {
        await using var c = await l.Db.OpenAsync();
        return (await c.QueryAsync<string>("SELECT txn_id || '|' || txn_kind FROM audit.txn_log WHERE source_kind = 'EQP' ORDER BY seq")).ToArray();
    }

    static async Task<(string, int)> LotPosition(Line l, string lot = Lot)
    {
        await using var c = await l.Db.OpenAsync();
        return await c.QuerySingleAsync<(string, int)>("SELECT status, step_no::int FROM wip.lots WHERE lot_code = @lot", new { lot });
    }

    [Fact]
    public async Task Consecutive_cycles_run_end_to_end_with_ng_units()
    {
        await using var l = await Line.CreateAsync();
        l.StartSim();
        l.Feed("LOT-1");
        l.Feed("LOT-2", ng: true);
        l.Feed("LOT-3");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 3, "세 사이클 완료");
        Assert.Equal(9, (await Ledger(l)).Length);
        Assert.Equal(("wait", 2), await LotPosition(l, "LOT-1"));
        Assert.Equal(("closed", 1), await LotPosition(l, "LOT-2"));
        Assert.Equal(("wait", 2), await LotPosition(l, "LOT-3"));
        Assert.Equal(10L, await Long(l, "SELECT s.qty_ng::bigint FROM wip.step_results s JOIN wip.lots l USING (lot_id) WHERE l.lot_code = 'LOT-2'"));
        await Line.Until(async () => await StatusNumber(l, "spoolDepth") == 0, "스풀 비움");
        Assert.Equal(9, (await l.StatusAsync()).GetProperty("lastSeqByEquipment").GetProperty("STK-01").GetInt64());
    }

    [Fact]
    public async Task Reject_keeps_equipment_waiting()
    {
        await using var l = await Line.CreateAsync();
        await PlaceHold(l);
        // Watches the bits on its own: the refusal is only up for the few milliseconds until the equipment takes it.
        using var watching = new CancellationTokenSource();
        var sawReject = false;
        var startedAnyway = false;
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                sawReject |= l.Bit("TrackInNg") && l.Bit("TrackInAck");
                startedAnyway |= l.Machine.State == EquipmentState.Running;
                await Task.Yield();
            }
        }, TestContext.Current.CancellationToken);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackIn'") == 1 && l.Machine.State == EquipmentState.Idle && l.Machine.Seq > 0,
            "거부 응답이 설비에 도달");
        await watching.CancelAsync();
        await watcher;
        Assert.True(sawReject, "TrackInNg와 TrackInAck가 함께 올라간 순간을 보지 못했습니다");
        Assert.False(startedAnyway);
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM wip.step_results"));
        Assert.Equal(("wait", 1), await LotPosition(l));
        Assert.Contains("HOLD", await l.Scalar<string>("SELECT response_json::text FROM audit.txn_log WHERE txn_kind = 'TrackIn'"));
        await Line.Until(() => !l.Bit("TrackInAck") && !l.Bit("TrackInNg") && !l.Bit("TrackInReq"), "거부 뒤 비트가 내려감");
        Assert.Equal(3, l.Memory.GetWord(Line.Map.Word("HostRejectCode").Address));
        Assert.Equal(1, l.Memory.GetWord(Line.Map.Word("HostResultCode").Address));
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind IN ('Start', 'TrackOut')"));
        Assert.Equal(1L, l.Machine.Seq);                   // a refusal writes no Start record
        Assert.Equal(0, await StatusNumber(l, "dropped")); // a refusal has nothing to start, so nothing was left unconsumed
    }

    [Fact]
    public async Task Rejected_equipment_takes_the_next_unit()
    {
        await using var l = await Line.CreateAsync();
        await PlaceHold(l);
        l.StartSim();
        l.Feed("LOT-1");
        l.Feed("LOT-2");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "다음 물건이 끝까지 진행");
        Assert.Equal(("wait", 1), await LotPosition(l, "LOT-1"));
        Assert.Equal(("wait", 2), await LotPosition(l, "LOT-2"));
    }

    [Fact]
    public async Task Trackout_ack_after_sqlite_commit()
    {
        await using var l = await Line.CreateAsync(processSeconds: 60);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(() => l.Machine.State == EquipmentState.Running, "시작");
        await Line.Until(async () => await StatusNumber(l, "spoolDepth") == 0 && !l.Bit("TrackInAck"), "Track-in 정리");

        // Another writer holds the SQLite write lock, so the Gateway cannot commit. The real file, no hook.
        await using var blocker = new SqliteConnection($"Data Source={l.SpoolPath};Pooling=False");
        await blocker.OpenAsync(TestContext.Current.CancellationToken);
        using var hold = blocker.BeginTransaction(deferred: false);

        await Line.Until(() => l.Machine.State == EquipmentState.TrackOutRequested, "Track-out 요청");
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.False(l.Bit("TrackOutAck"), "SQLite에 커밋되기 전에 TrackOutAck가 올라갔습니다");
        Assert.True(l.Bit("TrackOutReq"));

        hold.Rollback();
        await Line.Until(() => l.Machine.State == EquipmentState.Idle, "커밋 뒤 Ack를 받고 배출");
        Assert.True(await l.Spool<long>("SELECT count(*) FROM spool WHERE kind = 'TrackOut' AND seq = 3") == 1);
    }

    [Fact]
    public async Task Trackout_ack_does_not_wait_for_mes_and_the_result_arrives_later()
    {
        await using var l = await Line.CreateAsync(processSeconds: 60);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R'") == 1, "시작 이벤트 도착");
        await l.StopApiAsync();

        await Line.Until(() => l.Machine.State == EquipmentState.Idle, "MES 없이 Ack를 받고 배출");
        Assert.Equal(1, await StatusNumber(l, "spoolDepth"));
        Assert.Equal("R", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(SpoolStatus.Pending, await l.Spool<string>("SELECT status FROM spool WHERE kind = 'TrackOut'"));
        await Line.Until(async () => await l.Spool<int>("SELECT attempts FROM spool WHERE kind = 'TrackOut'") >= 2, "다운 중 재시도");

        await l.StartApiAsync();
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "복구 뒤 결과 도착");
        await Line.Until(async () => await StatusNumber(l, "spoolDepth") == 0, "스풀 비움");
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-01:000003'"));
    }

    [Fact]
    public async Task Gateway_restart_with_buffered_results_finishes_the_delivery()
    {
        await using var l = await Line.CreateAsync(processSeconds: 60);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(() => l.Machine.State == EquipmentState.Running, "시작");
        await l.StopApiAsync();
        await Line.Until(() => l.Machine.State == EquipmentState.Idle, "MES 없이 배출");
        await l.StopGatewayAsync();
        await l.StartApiAsync();
        await l.StartGatewayAsync();
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "재시작 뒤 버퍼 전달");
    }

    /// <summary>Track-in and Start done by hand, Gateway stopped, Track-out record written and committed to the spool as the Gateway would have done just before dying.</summary>
    static async Task<Line> LineStoppedAfterCommitBeforeAck()
    {
        var l = await Line.CreateAsync(startGateway: false);
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
        await l.StopGatewayAsync();

        l.WriteRecord(seq: 3, Lot, result: 1, good: 10, ts: 200);
        var record = EquipmentRecord.Decode(Line.Map, l.Memory.GetWords(0, Line.Map.WordCount));
        await using var spool = Spool.Open(l.SpoolPath);
        await spool.AppendAsync(new NewEntry(Line.Equipment, 3, SpoolKind.TrackOut, record.Fingerprint, record.TrackOutBody(Line.Equipment), SpoolStatus.Stored));
        return l;
    }

    [Fact]
    public async Task Death_between_commit_and_ack_gives_the_ack_after_restart_without_a_second_row()
    {
        await using var l = await LineStoppedAfterCommitBeforeAck();
        l.SetEquipmentBit("TrackOutReq", true);          // Ack never went out, so the equipment still holds the bit
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackOutAck"), "재시작 뒤 Ack");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "결과 전달");
        Assert.Equal(1L, await l.Spool<long>("SELECT count(*) FROM spool WHERE kind = 'TrackOut'"));
    }

    [Fact]
    public async Task Death_between_ack_and_release_still_forwards_once_the_request_bit_is_gone()
    {
        await using var l = await LineStoppedAfterCommitBeforeAck();
        // The equipment saw the Ack and dropped its bit while the Gateway was away; the row is still marked stored.
        await l.StartGatewayAsync();
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "결과 전달");
        // MES commits before it answers and the Gateway marks the row done only when the answer is back: read at once, a slow machine (CI) still sees pending.
        await Line.Until(async () => await l.Spool<string>("SELECT status FROM spool WHERE kind = 'TrackOut'") == SpoolStatus.Done, "스풀 완료 표시");
    }

    [Fact]
    public async Task Rejected_trackout_is_quarantined_and_not_sent_back_to_the_equipment()
    {
        await using var l = await Line.CreateAsync(lotQty: 11); // MES let 11 in, the stacker reports 10: input != good + bad
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await StatusNumber(l, "quarantined") == 1, "격리 표시");

        await Line.Until(() => l.Machine.State == EquipmentState.Idle, "설비는 이미 배출");
        Assert.Null(l.Machine.AlarmCode);
        Assert.Equal(SpoolStatus.Quarantine, await l.Spool<string>("SELECT status FROM spool WHERE kind = 'TrackOut'"));
        Assert.Contains("QTY_MISMATCH", await l.Spool<string>("SELECT response_json FROM spool WHERE kind = 'TrackOut'"));
        Assert.Equal("R", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(0, await StatusNumber(l, "spoolDepth"));
        Assert.Equal(0, await StatusNumber(l, "deadLetters"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackOut'")); // stored by MES, not retried
    }

    [Fact]
    public async Task Track_in_stays_fail_closed_until_mes_answers_and_the_resend_is_byte_identical()
    {
        await using var l = await Line.CreateAsync();
        await l.StopApiAsync();
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await l.Spool<int>("SELECT attempts FROM spool WHERE kind = 'TrackIn'") >= 3, "API 다운 중 재시도");
        Assert.Equal(EquipmentState.TrackInRequested, l.Machine.State);
        Assert.False(l.Bit("TrackInAck"));
        var stored = await l.Spool<byte[]>("SELECT request_body FROM spool WHERE kind = 'TrackIn'");

        await l.StartApiAsync();
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "복구 뒤 사이클 완료");

        Assert.Equal(stored, await l.Spool<byte[]>("SELECT request_body FROM spool WHERE kind = 'TrackIn'"));
        var request = JsonSerializer.Deserialize<TrackInRequest>(stored!, Json)!;
        Assert.Equal(TrackInService.RequestHash(request), await l.Scalar<byte[]>("SELECT request_hash FROM audit.txn_log WHERE txn_id = 'STK-01:000001'"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_id = 'STK-01:000001'"));
    }

    [Fact]
    public async Task Poison_request_is_dead_lettered_once_and_the_equipment_stays_waiting()
    {
        await using var l = await Line.CreateAsync(register: false); // unknown equipment: Plant.Api answers 400
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await StatusNumber(l, "deadLetters") == 1, "dead letter 표시");
        Assert.Equal(400, await l.Spool<int>("SELECT http_status FROM spool"));
        Assert.Contains("STK-01", await l.Spool<string>("SELECT last_error FROM spool"));
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.Equal(0, await l.Spool<int>("SELECT attempts FROM spool")); // no loop
        Assert.Equal(1L, await l.Spool<long>("SELECT count(*) FROM spool"));
        Assert.Equal(EquipmentState.TrackInRequested, l.Machine.State);
        Assert.False(l.Bit("TrackInAck"));
        Assert.Equal(0, await StatusNumber(l, "spoolDepth"));
    }

    [Fact]
    public async Task Gap_in_sequence_is_reported()
    {
        await using var l = await Line.CreateAsync(processSeconds: 60);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(() => l.Machine.State == EquipmentState.Running, "시작");
        l.DropNextRequests(2); // the Track-out burns seq 3 and 4, the real one goes out as seq 5
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "빈틈 뒤 요청도 처리");
        var s = await l.StatusAsync();
        Assert.Equal(2, s.GetProperty("gaps").GetInt64());
        Assert.Equal(2, s.GetProperty("gapsByEquipment").GetProperty("STK-01").GetInt64());
        Assert.Equal(5, s.GetProperty("lastSeqByEquipment").GetProperty("STK-01").GetInt64());
        Assert.Equal(new[] { "STK-01:000001|TrackIn", "STK-01:000002|Start", "STK-01:000005|TrackOut" }, await Ledger(l));
    }

    [Fact]
    public async Task Reads_current_state_after_resubscribe()
    {
        // The request is already up and nothing changes afterwards. The slow read is an hour away, so only the read on connect can find it.
        await using var l = await Line.CreateAsync(readPeriod: TimeSpan.FromHours(1), startGateway: false);
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "재시작 뒤 현재 상태를 읽어 응답");
        Assert.True(Line.Map.CanStart(l.Memory, 1));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'A'"));
    }

    [Fact]
    public async Task Reads_current_state_after_the_opc_link_comes_back()
    {
        await using var l = await Line.CreateAsync(readPeriod: TimeSpan.FromHours(1));
        await Line.Until(async () => (await l.StatusAsync()).GetProperty("connected").GetBoolean(), "연결");
        await l.StopOpcAsync();
        await Line.Until(async () => !(await l.StatusAsync()).GetProperty("connected").GetBoolean(), "끊김 감지");
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);          // raised while the Gateway cannot see it
        await l.StartOpcAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "재연결 뒤 현재 상태를 읽어 응답", 20);
        Assert.True((await l.StatusAsync()).GetProperty("connected").GetBoolean());
    }

    [Fact]
    public async Task A_request_answered_before_a_restart_is_not_answered_twice()
    {
        await using var l = await Line.CreateAsync(startGateway: false);
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "응답");
        await l.StopGatewayAsync();
        await l.StartGatewayAsync();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.True(l.Bit("TrackInAck"));                // left alone: the equipment has not taken it yet
        Assert.Equal(1L, await l.Spool<long>("SELECT count(*) FROM spool"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log"));
        Assert.Equal(SpoolStatus.Answered, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(() => !l.Bit("TrackInAck"), "시작을 받은 뒤 Ack 내림");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R'") == 1, "시작 이벤트 도착");
        Assert.Equal(SpoolStatus.Done, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        Assert.Equal(0, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task Track_in_row_closes_on_start_not_on_ack()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "응답");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(SpoolStatus.Answered, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));

        l.ConsumeAnswer(startSeq: 2, Lot, ts: 130);
        await Line.Until(async () => await l.Spool<string>("SELECT status FROM spool WHERE seq = 1") == SpoolStatus.Done, "시작에서 행이 닫힘");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R' AND started_at = 130") == 1, "설비 시각으로 R");
        Assert.Equal(0, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task Start_written_while_the_gateway_is_away_is_found_after_restart()
    {
        await using var l = await Line.CreateAsync(readPeriod: TimeSpan.FromHours(1));
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "응답");
        await l.StopGatewayAsync();
        l.ConsumeAnswer(startSeq: 2, Lot);
        await l.StartGatewayAsync();
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R'") == 1, "재시작 뒤 시작 전달");
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
    }

    [Fact]
    public async Task A_start_caught_with_the_request_still_up_is_kept_not_taken_for_an_old_answer()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");

        // The instant between the record and the falling bit, held open: a pass lands here.
        l.WriteRecord(seq: 2, Lot, result: PlcMap.ResultStarted, ts: 130);
        await Line.Until(async () => await l.Spool<long>("SELECT count(*) FROM spool WHERE kind = 'Start'") == 1, "완성된 시작 기록을 처리");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.True(l.Bit("TrackInAck"), "요청이 아직 올라가 있는데 Ack를 내렸습니다");
        Assert.Equal(0, await StatusNumber(l, "dropped"));

        l.SetEquipmentBit("TrackInReq", false);
        await Line.Until(() => !l.Bit("TrackInAck"), "요청이 내려간 뒤 Ack 내림");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R' AND started_at = 130") == 1, "시작 도착");
        Assert.Equal(1L, await l.Spool<long>("SELECT count(*) FROM spool WHERE kind = 'Start'"));
        Assert.Equal(0, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task A_half_written_start_with_the_request_still_up_keeps_the_ack()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.WriteRecord(seq: 2, Lot, result: PlcMap.ResultStarted, ts: 130, badChecksum: true);
        await Line.Until(async () => await StatusNumber(l, "tornReads") >= 2, "다시 읽음");
        Assert.True(l.Bit("TrackInAck"));
        Assert.Equal(0, await StatusNumber(l, "dropped"));
        l.ConsumeAnswer(startSeq: 2, Lot, ts: 130);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R'") == 1, "완성된 뒤 처리");
    }

    /// <summary>Reads as fast as the link allows against a 10 ms equipment tick, to land reads inside every window between a record and its bit.</summary>
    [Fact]
    public async Task Stress_300_cycles_lose_no_start()
    {
        const int cycles = 300;
        await using var l = await Line.CreateAsync(processSeconds: 1, readPeriod: TimeSpan.FromMilliseconds(1), lots: cycles);
        l.StartSim();
        for (var i = 1; i <= cycles; i++) l.Feed($"LOT-{i}");
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == cycles, $"{cycles} 사이클 완료", 240);
        await Line.Until(async () => await StatusNumber(l, "spoolDepth") == 0, "스풀 비움");

        Assert.Equal(cycles, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Start'"));
        Assert.Equal(cycles, await l.Spool<long>("SELECT count(*) FROM spool WHERE kind = 'Start' AND status = 'done'"));
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM wip.step_results WHERE started_at IS NULL OR start_txn_no IS NULL"));
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM wip.step_results WHERE qty_in <> qty_good + qty_ng + qty_abort"));
        Assert.Equal(cycles * 3, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE source_kind = 'EQP'"));
        var s = await l.StatusAsync();
        Assert.Equal(0, s.GetProperty("dropped").GetInt64());
        Assert.Equal(0, s.GetProperty("gaps").GetInt64());
        Assert.Equal(0, s.GetProperty("deadLetters").GetInt64());
        Assert.Equal(0, s.GetProperty("quarantined").GetInt64());
        Assert.Equal(0, s.GetProperty("heldRequests").GetInt64());
        Assert.Equal(0, s.GetProperty("seqResets").GetInt64());
        Assert.Equal(cycles * 3, s.GetProperty("lastSeqByEquipment").GetProperty("STK-01").GetInt64());
        TestContext.Current.SendDiagnosticMessage($"tornReads={s.GetProperty("tornReads").GetInt64()}");
    }

    [Fact]
    public async Task Rec_A_I_request_gone_with_no_start_is_counted_and_nothing_is_invented()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.SetEquipmentBit("TrackInReq", false);          // equipment restarted: the allow was read by nobody, no Start record
        await Line.Until(async () => await StatusNumber(l, "dropped") == 1, "쓰이지 않은 허가 표시");
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
        Assert.Equal(SpoolStatus.Done, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        Assert.Equal("A", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results")); // M3 aborts it (A×I)
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'Start'"));
    }

    [Fact]
    public async Task Rec_A_F_track_out_after_a_lost_start_finishes_the_run()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.SetEquipmentBit("TrackInReq", false);
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
        l.WriteRecord(seq: 3, Lot, result: 1, good: 10, ts: 200);
        l.SetEquipmentBit("TrackOutReq", true);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D' AND started_at IS NULL AND start_txn_no IS NULL") == 1, "A에서 Track-out");
    }

    [Fact]
    public async Task Start_refused_by_mes_is_quarantined_and_not_sent_back()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.ConsumeAnswer(startSeq: 2, "LOT-2");           // starts a lot MES never granted: W×P
        await Line.Until(async () => await StatusNumber(l, "quarantined") == 1, "격리 표시");
        Assert.Contains("NO_GRANTED_RUN", await l.Spool<string>("SELECT response_json FROM spool WHERE kind = 'Start'"));
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack는 정상으로 내려감");
        Assert.Equal("A", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_record_after_done_is_judged_by_mes_revoked_code_7_and_the_ledger_is_unchanged()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
        l.WriteRecord(seq: 3, Lot, result: 1, good: 10, ts: 200);
        l.SetEquipmentBit("TrackOutReq", true);
        await Line.Until(() => l.Bit("TrackOutAck"), "Track-out Ack");
        l.SetEquipmentBit("TrackOutReq", false);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1 && !l.Bit("TrackOutAck"), "실행 완료");
        var ledger = await Ledger(l);

        // The equipment restarts holding the old record and asks again: the same words, the same seq.
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "다시 온 요청에 응답");

        Assert.False(Line.Map.CanStart(l.Memory, 1), "끝난 작업이 다시 시작될 수 있습니다");
        Assert.True(l.Bit("TrackInNg"));
        Assert.Equal(1, l.Memory.GetWord(Line.Map.Word("HostResultCode").Address));
        Assert.Equal(HostAnswer.RevokedCode, l.Memory.GetWord(Line.Map.Word("HostRejectCode").Address));
        Assert.Equal(ledger, await Ledger(l));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM wip.step_results"));
        Assert.Contains("\"revoked\":true", (await l.Spool<string>("SELECT response_json FROM spool WHERE seq = 1"))!.Replace(" ", ""));

        l.SetEquipmentBit("TrackInReq", false);
        await Line.Until(() => !l.Bit("TrackInAck") && !l.Bit("TrackInNg"), "거부 뒤 비트가 내려감");
        Assert.Equal(0, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task Same_record_while_running_is_ALREADY_RUNNING_not_a_second_start()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'R'") == 1 && !l.Bit("TrackInAck"), "진행 중");

        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "다시 온 요청에 응답");

        Assert.False(Line.Map.CanStart(l.Memory, 1), "진행 중인 작업이 다시 시작될 수 있습니다");
        Assert.Equal(HostAnswer.RejectNumber(ReasonCodes.AlreadyRunning), l.Memory.GetWord(Line.Map.Word("HostRejectCode").Address));
        Assert.Equal("R", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log WHERE txn_kind = 'TrackIn'"));
    }

    [Fact]
    public async Task Same_record_while_the_start_is_still_in_the_spool_waits_behind_it()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        await l.StopApiAsync();
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(() => !l.Bit("TrackInAck"), "시작을 스풀에 넣고 Ack 내림");

        l.WriteRecord(seq: 1, Lot, ts: 100);             // the Start has not reached MES: run is still A, a replay would say ALLOW
        l.SetEquipmentBit("TrackInReq", true);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await l.StartApiAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "시작이 먼저 도착한 뒤 응답");

        Assert.False(Line.Map.CanStart(l.Memory, 1), "전달되지 않은 시작을 앞질러 허가가 나갔습니다");
        Assert.Equal("R", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task Same_record_after_a_dead_start_stays_waiting_with_a_visible_hold()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(() => l.Bit("TrackInAck"), "허가");
        await l.StopApiAsync();
        await l.StartForeignServiceAsync(500, "처리하지 못한 오류", stamped: true);
        l.ConsumeAnswer(startSeq: 2, Lot);
        await Line.Until(async () => await StatusNumber(l, "deadLetters") == 1, "시작이 dead letter");
        await Line.Until(() => !l.Bit("TrackInAck"), "Ack 내림");
        await l.StopApiAsync();
        await l.StartApiAsync();                         // MES is healthy again and still thinks the run is A: a replay would say ALLOW

        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(async () => await StatusNumber(l, "heldRequests") == 1, "보이는 보류 상태");
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.False(l.Bit("TrackInAck"), "시작이 전달되지 않았는데 같은 기록에 응답했습니다");
        Assert.False(Line.Map.CanStart(l.Memory, 1) && l.Bit("TrackInAck"));
        Assert.Equal(SpoolStatus.Held, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log")); // the Track-in, nothing since
        Assert.Equal("A", await l.Scalar<string>("SELECT run_state::text FROM wip.step_results"));
    }

    [Fact]
    public async Task An_old_ack_left_by_an_outage_is_cleared_before_the_new_answer()
    {
        await using var l = await Line.CreateAsync(startGateway: false);
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "응답");
        await l.StopGatewayAsync();
        // While the Gateway is away the equipment restarts, the old allow unused, and asks with a new number.
        l.SetEquipmentBit("TrackInReq", false);
        l.WriteRecord(seq: 3, "LOT-2");
        l.SetEquipmentBit("TrackInReq", true);
        Assert.False(Line.Map.CanStart(l.Memory, 3));
        await l.StartGatewayAsync();
        await Line.Until(() => Line.Map.ReadHostSeq(l.Memory) == 3 && l.Bit("TrackInAck"), "새 번호로 응답");
        Assert.Equal("STK-01:000003", await l.Scalar<string>("SELECT txn_id FROM audit.txn_log ORDER BY seq DESC LIMIT 1"));
        Assert.Equal(SpoolStatus.Done, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        Assert.Equal(1, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task An_old_refusal_left_by_an_outage_is_closed_and_not_counted_as_dropped()
    {
        await using var l = await Line.CreateAsync(startGateway: false);
        await PlaceHold(l);
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => l.Bit("TrackInAck") && l.Bit("TrackInNg"), "거부");
        await l.StopGatewayAsync();
        // The equipment took the refusal and moved on while the Gateway was away.
        l.SetEquipmentBit("TrackInReq", false);
        l.WriteRecord(seq: 2, "LOT-2");
        l.SetEquipmentBit("TrackInReq", true);
        await l.StartGatewayAsync();
        await Line.Until(() => Line.Map.ReadHostSeq(l.Memory) == 2 && l.Bit("TrackInAck"), "새 번호로 응답");
        Assert.Equal(SpoolStatus.Done, await l.Spool<string>("SELECT status FROM spool WHERE seq = 1"));
        Assert.Equal(0, await StatusNumber(l, "dropped"));
    }

    [Fact]
    public async Task A_stranger_on_the_api_port_is_not_believed_and_nothing_is_dead_lettered()
    {
        await using var l = await Line.CreateAsync(startGateway: false);
        await l.StopApiAsync();
        await l.StartForeignServiceAsync(400, "낯선 서비스의 거절");
        await l.StartGatewayAsync();
        l.WriteRecord(seq: 1, Lot, ts: 100);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(async () => await l.Spool<int>("SELECT attempts FROM spool WHERE seq = 1") >= 2, "도장 없는 응답은 재시도");
        Assert.Equal(0, await StatusNumber(l, "deadLetters"));
        Assert.False(l.Bit("TrackInAck"));

        await l.StopApiAsync();                          // the stranger leaves, the real API comes back
        await l.StartApiAsync();
        await Line.Until(() => l.Bit("TrackInAck"), "진짜 API가 응답");
        Assert.True(Line.Map.CanStart(l.Memory, 1));
        Assert.Equal(0, await StatusNumber(l, "deadLetters"));
    }

    [Fact]
    public async Task Bad_checksum_is_reread_not_processed()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, badChecksum: true);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(async () => await StatusNumber(l, "tornReads") >= 3, "다시 읽으며 횟수 증가");
        Assert.False(l.Bit("TrackInAck"));
        Assert.Equal(0L, await l.Spool<long>("SELECT count(*) FROM spool"));
        Assert.Equal(0L, await Long(l, "SELECT count(*) FROM audit.txn_log"));

        l.WriteRecord(seq: 1, Lot);                     // the writer finishes
        await Line.Until(() => l.Bit("TrackInAck"), "완성된 기록 처리");
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log"));
        var counted = await StatusNumber(l, "tornReads");
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(counted, await StatusNumber(l, "tornReads"));
    }

    [Fact]
    public async Task Bad_checksum_on_track_out_gets_no_ack()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 2, Lot, result: 1, good: 10, badChecksum: true);
        l.SetEquipmentBit("TrackOutReq", true);
        await Line.Until(async () => await StatusNumber(l, "tornReads") >= 2, "다시 읽음");
        Assert.False(l.Bit("TrackOutAck"));
        Assert.Equal(0L, await l.Spool<long>("SELECT count(*) FROM spool"));
    }

    [Fact]
    public async Task A_record_of_the_wrong_kind_under_a_request_bit_is_not_processed()
    {
        await using var l = await Line.CreateAsync();
        l.WriteRecord(seq: 1, Lot, result: 1, good: 10);  // a finished result, but the bit says Track-in
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(async () => await StatusNumber(l, "tornReads") >= 2, "처리하지 않고 다시 읽음");
        Assert.Equal(0L, await l.Spool<long>("SELECT count(*) FROM spool"));
    }

    [Fact]
    public async Task A_request_withdrawn_before_the_answer_is_counted_and_gets_no_ack()
    {
        await using var l = await Line.CreateAsync();
        await l.StopApiAsync();
        l.WriteRecord(seq: 1, Lot);
        l.SetEquipmentBit("TrackInReq", true);
        await Line.Until(async () => await l.Spool<long>("SELECT count(*) FROM spool") == 1, "요청 저장");
        l.SetEquipmentBit("TrackInReq", false);         // equipment restarted, the request is gone
        await l.StartApiAsync();
        await Line.Until(async () => await StatusNumber(l, "dropped") == 1, "버린 응답 표시");
        Assert.False(l.Bit("TrackInAck"));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM audit.txn_log")); // MES has A×I now; M3 reconciles it
    }

    [Fact]
    public async Task Host_heartbeat_flips_while_the_gateway_lives()
    {
        await using var l = await Line.CreateAsync();
        var first = l.Bit("HostHeartbeat");
        await Line.Until(() => l.Bit("HostHeartbeat") != first, "첫 반전");
        await Line.Until(() => l.Bit("HostHeartbeat") == first, "두 번째 반전");
    }

    // ───────────── P1 Task 9: the same handshake over another transport (SLMP 3E binary) ─────────────

    [Theory, InlineData("opcua"), InlineData("slmp"), InlineData("hsms")]
    public async Task Same_cycle_over_each_transport(string transport)
    {
        await using var l = await Line.CreateAsync(transport: transport);
        l.StartSim();
        l.Feed(Lot);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "Track-out이 DB에 커밋됨");
        Assert.Equal(new[] { "STK-01:000001|TrackIn", "STK-01:000002|Start", "STK-01:000003|TrackOut" }, await Ledger(l));
        Assert.Equal(1, await l.Scalar<int>("SELECT count(*) FROM wip.step_results WHERE qty_in = 10 AND qty_good = 10 AND qty_ng = 0"));
        var s = await l.StatusAsync();
        foreach (var f in new[] { "gaps", "dropped", "deadLetters", "tornReads", "seqResets" }) Assert.Equal(0, s.GetProperty(f).GetInt64());
    }

    /// <summary>
    /// Review Focus 5: the link breaks in the middle of the host's writes. The first host word write of the Track-in answer lands in PLC memory and the server
    /// then closes the socket without answering (half an answer, no checksum, no Ack), and is stopped and started again on the same memory. Later the TrackOutAck
    /// write lands and its answer is lost the same way. Each time IsLinkFailure sends the worker back to connect, the spool's row writes the same answer again,
    /// and MES sees every record once: the same outcome as the OPC UA link-loss tests.
    /// </summary>
    [Fact]
    public async Task Slmp_link_loss_reconnects_and_cycle_completes()
    {
        var hostWords = Line.Map.HostWords.Start;
        var outAck = Line.Map.Bit("TrackOutAck").Address;
        var cutAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cutAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Line? line = null;
        Task? stopping = null;
        await using var l = await Line.CreateAsync(transport: "slmp", slmpCut: r =>
        {
            if (r is { Command: Slmp.CmdBatchWrite, Device: Slmp.DeviceW } && r.Head == hostWords && !cutAnswer.Task.IsCompleted)
            {
                // Stop the listener here, on the session's own thread, before the cut connection closes: otherwise the Gateway can reconnect and finish
                // the Track-in before the test stops the server, and the "half an answer is not an answer" check below races it.
                stopping = line!.StopSlmpAsync();
                return cutAnswer.TrySetResult();
            }
            if (r is { Command: Slmp.CmdBatchWrite, Device: Slmp.DeviceB } && r.Head == outAck && r.Data[0] >> 4 == 1) return cutAck.TrySetResult();
            return false;
        });
        line = l;
        l.StartSim();
        l.Feed(Lot);

        await cutAnswer.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await stopping!.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.False(l.Bit("TrackInAck")); // the half-written answer is not an answer
        await Line.Until(async () => !(await l.StatusAsync()).GetProperty("connected").GetBoolean(), "끊김 감지");
        await l.StartSlmpAsync();                         // same memory, same port

        await cutAck.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "재연결 뒤 사이클 완료", 20);
        await Line.Until(() => l.Machine.State == EquipmentState.Idle && !l.Bit("TrackOutAck") && !l.Bit("TrackInAck"), "handshake 비트가 모두 내려감");

        Assert.Equal(new[] { "STK-01:000001|TrackIn", "STK-01:000002|Start", "STK-01:000003|TrackOut" }, await Ledger(l));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM wip.step_results"));
        var s = await l.StatusAsync();
        Assert.True(s.GetProperty("connected").GetBoolean());
        Assert.Equal(0, s.GetProperty("spoolDepth").GetInt64());
        foreach (var f in new[] { "gaps", "dropped", "deadLetters", "seqResets" }) Assert.Equal(0, s.GetProperty(f).GetInt64());
    }

    /// <summary>The SLMP server keeps the same ownership rule as the OPC UA node manager: a host write into the equipment's words is refused and changes nothing.</summary>
    [Fact]
    public async Task Slmp_server_refuses_a_host_write_to_equipment_words()
    {
        await using var l = await Line.CreateAsync(transport: "slmp", startGateway: false);
        l.WriteRecord(seq: 1, Lot);
        var before = l.Memory.GetWords(0, Line.Map.WordCount);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", l.SlmpPort, TestContext.Current.CancellationToken);
        var stream = tcp.GetStream();
        ushort Send(byte[] frame)
        {
            stream.Write(frame);
            return Slmp.ParseResponse(Slmp.ReadFrame(stream)).EndCode;
        }

        Assert.Equal(Slmp.EndWriteRefused, Send(Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW, 0, 1, Slmp.PackWords([0xFFFF]))));
        Assert.Equal(Slmp.EndWriteRefused, Send(Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubWord, Slmp.DeviceW, Line.Map.HostWords.Start - 1, 2, Slmp.PackWords([1, 1])))); // straddles both areas
        Assert.Equal(Slmp.EndWriteRefused, Send(Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, 0, 1, Slmp.PackBits([true]))));   // TrackInReq is the equipment's
        Assert.Equal(Slmp.EndOutOfRange, Send(Slmp.Request(2, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0, 1)));                          // no station 2
        Assert.Equal(Slmp.EndOutOfRange, Send(Slmp.Request(1, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0, Line.Map.WordCount + 1)));    // past the last word
        Assert.Equal(before, l.Memory.GetWords(0, Line.Map.WordCount));
        Assert.False(l.Bit("TrackInReq"));

        // The host's own area is writable, and a read returns what is there.
        Assert.Equal(Slmp.EndOk, Send(Slmp.Request(1, Slmp.CmdBatchWrite, Slmp.SubBit, Slmp.DeviceB, Line.Map.Bit("HostHeartbeat").Address, 1, Slmp.PackBits([true]))));
        Assert.True(l.Bit("HostHeartbeat"));
        stream.Write(Slmp.Request(1, Slmp.CmdBatchRead, Slmp.SubWord, Slmp.DeviceW, 0, 2));
        Assert.Equal(new ushort[] { 0, 1 }, Slmp.UnpackWords(Slmp.ParseResponse(Slmp.ReadFrame(stream)).Data)); // Seq 1, high word first
    }

    // ───────────── HSMS (SEMI E37 session, SECS-II S1F3/4, S1F13/14, S2F41/42, S6F11/12), a PLC image tunnel, not GEM ─────────────

    /// <summary>The HSMS server keeps the same ownership rule: S2F41 WRITE_W at word 0 (the equipment's) answers HCACK 3 and changes nothing.</summary>
    [Fact]
    public async Task Hsms_host_write_to_equipment_words_is_refused()
    {
        await using var l = await Line.CreateAsync(transport: "hsms", startGateway: false);
        l.WriteRecord(seq: 1, Lot);
        var before = l.Memory.GetWords(0, Line.Map.WordCount);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync("127.0.0.1", l.HsmsPort, TestContext.Current.CancellationToken);
        var stream = tcp.GetStream();
        async Task<HsmsMessage> Ask(byte[] frame)
        {
            await stream.WriteAsync(frame, TestContext.Current.CancellationToken);
            while (true)
            {
                var m = Hsms.Parse(await Hsms.ReadMessageAsync(stream, Hsms.T8, TestContext.Current.CancellationToken));
                if (m.Header is not { IsData: true, Stream: 6, Function: 11 }) return m;
            }
        }

        Assert.Equal(Hsms.STypeSelectRsp, (await Ask(Hsms.Control(Hsms.STypeSelectReq, 1))).Header.SType);
        var refused = await Ask(Hsms.Data(1, 2, 41, true, 2, PlcImageTunnel.WriteWordsCommand(0, [0xFFFF])));
        Assert.Equal((2, 42), (refused.Header.Stream, refused.Header.Function));
        Assert.Equal(PlcImageTunnel.HcackBadParameter, PlcImageTunnel.Hcack(refused.Body));
        Assert.Equal(PlcImageTunnel.HcackBadParameter, PlcImageTunnel.Hcack((await Ask(Hsms.Data(1, 2, 41, true, 3, PlcImageTunnel.WriteWordsCommand(Line.Map.HostWords.Start - 1, [1, 1])))).Body)); // straddles both areas
        Assert.Equal(before, l.Memory.GetWords(0, Line.Map.WordCount));
        Assert.Equal(0, (await Ask(Hsms.Data(2, 1, 3, true, 4, PlcImageTunnel.StatusRequest()))).Header.Function); // no device 2: aborted
    }

    /// <summary>
    /// The HSMS form of Slmp_link_loss_reconnects_and_cycle_completes: the first host word write of the Track-in answer lands and the server closes the
    /// connection before its S2F42; later the TrackOutAck write lands and its S2F42 is lost the same way. The worker reconnects (Select, S1F13, S1F3), the
    /// spool writes the same answer again, and MES sees every record once.
    /// </summary>
    [Fact]
    public async Task Hsms_link_loss_reconnects_and_cycle_completes()
    {
        var hostWords = Line.Map.HostWords.Start;
        var outAck = Line.Map.Bit("TrackOutAck").Address;
        var cutAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cutAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Line? line = null;
        Task? stopping = null;
        await using var l = await Line.CreateAsync(transport: "hsms", hsmsCut: m =>
        {
            var command = PlcImageTunnel.ReadCommand(m.Body);
            if (command is { Rcmd: PlcImageTunnel.WriteWords } && command.Address == hostWords && !cutAnswer.Task.IsCompleted)
            {
                stopping = line!.StopHsmsAsync();
                return cutAnswer.TrySetResult();
            }
            if (command is { Rcmd: PlcImageTunnel.WriteBits, Data: [1] } && command.Address == outAck) return cutAck.TrySetResult();
            return false;
        });
        line = l;
        l.StartSim();
        l.Feed(Lot);

        await cutAnswer.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await stopping!.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.False(l.Bit("TrackInAck")); // the half-written answer is not an answer
        await Line.Until(async () => !(await l.StatusAsync()).GetProperty("connected").GetBoolean(), "끊김 감지");
        await l.StartHsmsAsync();                         // same memory, same port

        await cutAck.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await Line.Until(async () => await Long(l, "SELECT count(*) FROM wip.step_results WHERE run_state = 'D'") == 1, "재연결 뒤 사이클 완료", 20);
        await Line.Until(() => l.Machine.State == EquipmentState.Idle && !l.Bit("TrackOutAck") && !l.Bit("TrackInAck"), "handshake 비트가 모두 내려감");

        Assert.Equal(new[] { "STK-01:000001|TrackIn", "STK-01:000002|Start", "STK-01:000003|TrackOut" }, await Ledger(l));
        Assert.Equal(1L, await Long(l, "SELECT count(*) FROM wip.step_results"));
        var s = await l.StatusAsync();
        Assert.True(s.GetProperty("connected").GetBoolean());
        Assert.Equal(0, s.GetProperty("spoolDepth").GetInt64());
        foreach (var f in new[] { "gaps", "dropped", "deadLetters", "seqResets" }) Assert.Equal(0, s.GetProperty(f).GetInt64());
    }

    [Fact]
    public async Task A_spool_that_cannot_be_written_stops_the_gateway_with_no_ack_given()
    {
        await using var l = await Line.CreateAsync();
        var runtime = l.Gateway!.Services.GetRequiredService<GatewayRuntime>();
        await Line.Until(() => runtime.Connected, "연결");
        await using (var c = new SqliteConnection($"Data Source={l.SpoolPath};Pooling=False"))
        {
            await c.OpenAsync(TestContext.Current.CancellationToken);
            await c.ExecuteAsync("DROP TABLE spool");
        }
        l.WriteRecord(seq: 2, Lot, result: 1, good: 10);
        l.SetEquipmentBit("TrackOutReq", true);
        await Line.Until(() => runtime.Failure is not null, "내부 오류 기록");
        Assert.False(l.Bit("TrackOutAck"));
        var stopping = l.Gateway!.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await Line.Until(() => stopping.IsCancellationRequested, "프로세스 종료 시작");
        Environment.ExitCode = 0; // the runtime sets it for the real process; the test run must not inherit it
    }
}
