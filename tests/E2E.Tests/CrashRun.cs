using System.Diagnostics;
using System.Text.Json;
using Dapper;

namespace E2E.Tests;

/// <param name="MesState">run_state at the moment of the kill, read before anything restarted.</param>
/// <param name="EquipmentState">State of the stacker at the same moment.</param>
/// <param name="GatewayRetries">How many times the Gateway failed to deliver this request before it got its answer. Zero would mean the answer was not lost.</param>
/// <param name="StoredAnswer">What the ledger committed before the kill.</param>
/// <param name="ReceivedAnswer">What the Gateway ended up holding. Null if it never got an answer.</param>
public sealed record KillAttempt(int Number, string Kind, string TxnId, int ExitCode, string MesState, string EquipmentState, double ApiDownSeconds, long GatewayRetries, string StoredAnswer, string? ReceivedAnswer)
{
    public bool SameAnswer => ReceivedAnswer == StoredAnswer;
    /// <summary>Two real answers disagree, as opposed to one of them missing.</summary>
    public bool TwoDifferentAnswers => ReceivedAnswer is not null && ReceivedAnswer != StoredAnswer;
}

/// <param name="Aim">What the round waited for: "any moment", or the record the kill followed by DelayMs.</param>
/// <param name="State">Stacker state read just after the kill.</param>
/// <param name="Bits">TrackInReq, TrackInAck, TrackOutReq, TrackOutAck as the kill left them. The host's two can no longer move.</param>
/// <param name="NewestRow">Kind and status of the newest spool row in the file the kill left, and "+answer" if it held MES's answer.</param>
/// <param name="Landing">GatewayLanding of NewestRow and Bits.</param>
public sealed record GatewayRound(int Number, string Aim, double DelayMs, string State, long Seq, string Bits, string NewestRow, string Landing, int ExitCode, double RestartSeconds);

/// <summary>Everything one run saw. A violation is a broken pass rule, in words. Counted says how many kills really reached the kill point: others do not count. Seed: null when nothing in the run was random.</summary>
public sealed record CrashReport(string Binaries, string? Kind, int? Seed, int Units, IReadOnlyList<KillAttempt> Attempts, IReadOnlyList<GatewayRound> Rounds, IReadOnlyList<string> Violations, GatewayStatus? Gateway, SimCounters? Sim, Reconciliation? Ledger, long LedgerStarts, double Seconds)
{
    public int Counted => Attempts.Count;
    public bool Passed => Violations.Count == 0;
    public int Partway => Rounds.Count(r => r.Landing == GatewayLanding.Partway);
}

/// <summary>
/// The injection loop. It is the same code for the real build and the negative control, so a control that fails has failed the same checks.
/// Pass rule, per attempt and at the end: same answer, one effect, ledger equal, no gaps, no dropped, no dead letters.
/// One effect is the end-of-run comparison of every unit's run row and lot row with the ledger. A row count per txn_id would prove nothing: the database caps it at one.
/// </summary>
public static class CrashRun
{
    static readonly TimeSpan ReachLimit = TimeSpan.FromSeconds(60), AnswerLimit = TimeSpan.FromSeconds(30), DrainLimit = TimeSpan.FromMinutes(10);
    /// <summary>Past the stacker's Track-in limit, T_TRACKIN_RSP = 10 s, so an equipment that gave up waiting (A×T) is exercised as well as A×Q.</summary>
    static readonly TimeSpan LongOutage = TimeSpan.FromSeconds(11);
    const int LongOutageEvery = 10;

    static string Folder(string binaries) => Path.GetFileName(binaries.TrimEnd('/'));

    /// <summary>Kills the API at every commit of this kind (null: of every kind), until attempts kills have reached the point, then lets the line finish its units.</summary>
    public static async Task<CrashReport> KillApiAsync(string binaries, string? kind, int attempts, int units, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var name = $"{Folder(binaries)}-{kind ?? "all"}";
        await using var line = await PublishedLine.CreateAsync(binaries, units, name);
        var violations = new List<string>();
        var done = new List<KillAttempt>();
        await line.StartAsync(kind);

        for (var n = 1; n <= attempts; n++)
        {
            ct.ThrowIfCancellationRequested();
            var exit = await line.WaitApiDiesAsync(ReachLimit);
            if (exit is null) { violations.Add($"시도 {n}: {ReachLimit.TotalSeconds}초 안에 종료 지점에 도달하지 않음"); break; }
            var hits = line.FailPointHits();
            if (hits.Length != n) { violations.Add($"시도 {n}: 도달 기록이 {hits.Length}건 (종료 코드 {exit})"); break; }
            var (hitKind, txnId) = hits[^1];
            if (exit != 137) violations.Add($"시도 {n}: SIGKILL 이 아님 (종료 코드 {exit})");

            var stored = await StoredAnswerAsync(line, txnId);
            if (stored is null) { violations.Add($"시도 {n} {txnId}: 죽기 전에 커밋되지 않음"); break; }
            var seq = long.Parse(txnId.Split(':')[1]);
            if ((await line.SpoolRowAsync(seq))?.ResponseJson is not null) violations.Add($"시도 {n} {txnId}: 응답이 죽기 전에 이미 Gateway 에 도달함");
            var mesState = await RunStateAsync(line, txnId);
            var sim = await line.SimCountersAsync();

            var outage = Stopwatch.StartNew();
            if (n % LongOutageEvery == 0)
            {
                await Task.Delay(LongOutage, ct);
                sim = await line.SimCountersAsync(); // the state the outage pushed the equipment into
            }
            await line.StartApiAsync(kind, armed: n < attempts);
            var down = outage.Elapsed.TotalSeconds;

            var row = await AnswerAsync(line, seq);
            var attempt = new KillAttempt(n, hitKind, txnId, exit.Value, mesState, sim.State, Math.Round(down, 3), row?.Attempts ?? 0, stored, row?.ResponseJson);
            if (!attempt.SameAnswer) violations.Add($"시도 {n} {txnId}: 같은 답이 아님. 저장 {stored}, Gateway 는 {row?.Status}/{row?.ResponseJson ?? "응답 없음"}");
            if (row is { Attempts: 0 }) violations.Add($"시도 {n} {txnId}: 재시도가 없었음. 응답이 유실되지 않았다는 뜻입니다");
            done.Add(attempt);
            if (row is null || row.Status == "dead") break; // the equipment waits forever on this one: nothing further can reach the kill point
        }
        return await FinishAsync(line, binaries, kind, null, name, units, done, [], violations, clock, ct);
    }

    /// <summary>
    /// kill -9 the Gateway from outside, restart it, keep the line running, and compare at the end. The stacker and the API are never touched.
    /// A moment picked uniformly lands in the 2 s process time about nine times in ten, where the Gateway is idle. So aimed rounds wait for a new Track-in, Start or Track-out record, in turn,
    /// and kill a random few milliseconds later. Most of those still land before the Gateway has done anything, so an aimed run goes on until enough rounds landed partway through acting.
    /// Each round records where the kill really landed, because that, not the round count, is what was tested.
    /// </summary>
    /// <param name="rounds">The number of rounds, or for an aimed run the most it may take.</param>
    /// <param name="partwayNeeded">Aimed only: stop after this many landed partway. Not reaching it is a failure.</param>
    public static async Task<CrashReport> KillGatewayAsync(string binaries, int rounds, int units, int seed, int? partwayNeeded, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var aimed = partwayNeeded is not null;
        var name = $"{Folder(binaries)}-gateway-{(aimed ? "aimed" : "uniform")}-seed{seed}";
        await using var line = await PublishedLine.CreateAsync(binaries, units, name);
        var violations = new List<string>();
        var done = new List<GatewayRound>();
        var random = new Random(seed);
        await line.StartApiAsync(null, armed: false);
        await line.StartSimAsync();
        await line.StartGatewayAsync();

        for (var n = 1; n <= rounds; n++)
        {
            ct.ThrowIfCancellationRequested();
            string aim;
            double delayMs;
            if (aimed)
            {
                var record = RecordKinds[n % RecordKinds.Length];
                delayMs = random.NextDouble() * HandshakeWindowMs;
                if (!await WaitForRecordAsync(line, record.Remainder, ct)) { violations.Add($"회차 {n}: {record.Kind} 기록이 나타나지 않음"); break; }
                aim = record.Kind;
                await Spin(delayMs, ct);
            }
            else
            {
                aim = "any moment";
                delayMs = random.NextDouble() * UniformWindowMs; // about two cycles, so every phase of the cycle can be hit
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
            }
            var exit = await line.KillGatewayAsync();
            var sim = await line.SimCountersAsync();
            var row = await line.NewestRowAfterKillAsync();
            if (exit != 137) violations.Add($"회차 {n}: SIGKILL 이 아님 (종료 코드 {exit})");
            var restart = Stopwatch.StartNew();
            await line.StartGatewayAsync();
            var newest = row is null ? "no row" : $"{row.Kind}/{row.Status}{(row.ResponseJson is null ? "" : "+answer")}";
            done.Add(new GatewayRound(n, aim, Math.Round(delayMs, 1), sim.State, sim.Seq, sim.Bits, newest, GatewayLanding.Of(newest, sim.Bits), exit, Math.Round(restart.Elapsed.TotalSeconds, 3)));
            if (done.Count(r => r.Landing == GatewayLanding.Partway) >= partwayNeeded) break;
        }
        var partway = done.Count(r => r.Landing == GatewayLanding.Partway);
        if (partway < partwayNeeded) violations.Add($"{done.Count}회차 동안 Gateway 가 일하는 도중에 맞은 회차가 {partway}회뿐입니다. {partwayNeeded}회가 필요합니다");
        return await FinishAsync(line, binaries, aimed ? "gateway-aimed" : "gateway-uniform", seed, name, units, [], done, violations, clock, ct);
    }

    /// <summary>Numbers go Track-in, Start, Track-out, so the remainder by 3 tells which record a new number is.</summary>
    static readonly (string Kind, long Remainder)[] RecordKinds = [("TrackIn", 1), ("Start", 2), ("TrackOut", 0)];
    const double HandshakeWindowMs = 120, UniformWindowMs = 4000; // 120: where the Ack reached PLC memory in the round-trip runs, p95 58 to 118 ms

    static async Task<bool> WaitForRecordAsync(PublishedLine line, long remainder, CancellationToken ct)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        var last = (await line.SimCountersAsync()).Seq;
        while (DateTime.UtcNow < end)
        {
            ct.ThrowIfCancellationRequested();
            var seq = (await line.SimCountersAsync()).Seq;
            if (seq != last && seq % 3 == remainder) return true;
            last = seq;
        }
        return false;
    }

    /// <summary>Task.Delay is too coarse for a window of a few milliseconds.</summary>
    static async Task Spin(double ms, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < ms)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    /// <summary>The API stays up without a failpoint now. Waits for the stacker to finish every unit and the spool to empty, then applies the end of the pass rule.</summary>
    static async Task<CrashReport> FinishAsync(PublishedLine line, string binaries, string? kind, int? seed, string name, int units, List<KillAttempt> attempts, List<GatewayRound> rounds, List<string> violations, Stopwatch clock, CancellationToken ct)
    {
        var drained = false;
        var end = DateTime.UtcNow + DrainLimit;
        var stuck = violations.Count > 0;
        while (!stuck && DateTime.UtcNow < end)
        {
            ct.ThrowIfCancellationRequested();
            var ejects = await line.LedgerCountAsync("eject");
            if (ejects > units)
            {
                violations.Add($"물건 {units}개에 배출 {ejects}번");
                stuck = true;
                break;
            }
            if (ejects == units && await line.SpoolOpenRowsAsync() == 0 && (await line.SimCountersAsync()).State == "Idle")
            {
                drained = true;
                break;
            }
            await Task.Delay(200, ct);
        }
        if (!drained && !stuck) violations.Add($"{DrainLimit.TotalMinutes}분 안에 모든 물건이 끝나지 않음");

        var gateway = await line.GatewayStatusAsync();
        var sim = await line.SimCountersAsync();
        if (gateway.Gaps != 0) violations.Add($"Gateway 빈틈 {gateway.Gaps}");
        if (gateway.Dropped != 0) violations.Add($"Gateway dropped {gateway.Dropped}");
        if (gateway.DeadLetters != 0) violations.Add($"dead letter {gateway.DeadLetters}");
        if (gateway.Quarantined != 0) violations.Add($"격리 {gateway.Quarantined}");
        if (gateway.HeldRequests != 0) violations.Add($"보류 요청 {gateway.HeldRequests}");
        if (gateway.SeqResets != 0) violations.Add($"번호 되돌림 {gateway.SeqResets}");
        if (sim.Gaps != 0 || sim.RequestsLostBeforeWire != 0) violations.Add($"설비 빈틈 {sim.Gaps}, 전송 전 유실 {sim.RequestsLostBeforeWire}");

        var ledger = await line.ReconcileAsync();
        if (!ledger.Equal) violations.Add($"원장 불일치: 유실 {ledger.Lost}, 없는 기록 {ledger.Phantom}, 중복 {ledger.Duplicated}, 값 다름 {ledger.Mismatched}, 빈틈 {ledger.Gaps}, lot 행 {ledger.LotRows}: {string.Join("; ", ledger.Findings.Take(5))}");
        var report = new CrashReport(Folder(binaries), kind, seed, units, attempts, rounds, violations, gateway, sim, ledger, await line.LedgerCountAsync("start"), Math.Round(clock.Elapsed.TotalSeconds, 1));
        Save(report, name);
        return report;
    }

    /// <summary>The bytes that went into the ledger. The Gateway must end up with exactly these.</summary>
    static async Task<string?> StoredAnswerAsync(PublishedLine line, string txnId)
    {
        await using var c = await line.Db.OpenAsync();
        return await c.ExecuteScalarAsync<string?>("SELECT response_json::text FROM audit.txn_log WHERE txn_id = @txnId", new { txnId });
    }

    static async Task<string> RunStateAsync(PublishedLine line, string txnId)
    {
        await using var c = await line.Db.OpenAsync();
        return await c.ExecuteScalarAsync<string?>("""
            SELECT s.run_state::text FROM wip.step_results s JOIN wip.lots l USING (lot_id) JOIN audit.txn_log t ON t.unit_ref = l.lot_code WHERE t.txn_id = @txnId
            """, new { txnId }) ?? "W";
    }

    /// <summary>The row once it has an answer, or a final state without one. Null if neither came in time.</summary>
    static async Task<SpoolView?> AnswerAsync(PublishedLine line, long seq)
    {
        var end = DateTime.UtcNow + AnswerLimit;
        while (DateTime.UtcNow < end)
        {
            var row = await line.SpoolRowAsync(seq);
            if (row is { ResponseJson: not null } or { Status: "dead" or "quarantine" or "held" }) return row;
            await Task.Delay(20);
        }
        return await line.SpoolRowAsync(seq);
    }

    static void Save(CrashReport report, string name)
    {
        if (Environment.GetEnvironmentVariable("PL_CRASH_REPORT_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".json"), JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
