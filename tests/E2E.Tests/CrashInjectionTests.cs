namespace E2E.Tests;

/// <summary>
/// Forced kills against published binaries, through the whole path: stacker, OPC UA, Gateway, API, PostgreSQL (recovery-matrix section 7).
/// They need the Fault publish and take minutes, so they run only when PL_FAULT_PUBLISH points at it. scripts/crash-injection.sh does that.
/// To see the negative control fail these very tests, point PL_FAULT_PUBLISH at the FaultNoStored publish.
/// </summary>
public class CrashInjectionTests
{
    const int CommitsPerUnit = 3; // Track-in, Start, Track-out

    static string Binaries() => Env("PL_FAULT_PUBLISH");
    static string Negative() => Env("PL_FAULT_PUBLISH_NOSTORED");

    static string Env(string name)
    {
        var path = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(path), $"{name} 가 없어 건너뜁니다. scripts/crash-injection.sh 로 실행하세요.");
        return path!;
    }

    static void Passes(CrashReport r, int attempts)
    {
        Assert.True(r.Passed, string.Join("\n", r.Violations));
        Assert.Equal(attempts, r.Counted);
        Assert.All(r.Attempts, a => Assert.Equal(137, a.ExitCode));
    }

    [Fact]
    public async Task Kill_after_commit_100_times_same_answer_one_effect()
    {
        var r = await CrashRun.KillApiAsync(Binaries(), "TrackIn", attempts: 100, units: 101, TestContext.Current.CancellationToken);
        Passes(r, 100);
        Assert.All(r.Attempts, a => Assert.Equal("A", a.MesState));                 // granted
        Assert.All(r.Attempts, a => Assert.Contains(a.EquipmentState, new[] { "TrackInRequested", "Blocked" })); // and not started: A×Q or A×T
        Assert.Contains(r.Attempts, a => a.EquipmentState == "Blocked");
    }

    [Fact]
    public async Task Kill_after_commit_on_start_30_times_same_answer_one_effect()
    {
        var r = await CrashRun.KillApiAsync(Binaries(), "Start", attempts: 30, units: 31, TestContext.Current.CancellationToken);
        Passes(r, 30);
        Assert.All(r.Attempts, a => Assert.Equal("R", a.MesState));
    }

    [Fact]
    public async Task Kill_after_commit_on_track_out_30_times_same_answer_one_effect()
    {
        var r = await CrashRun.KillApiAsync(Binaries(), "TrackOut", attempts: 30, units: 31, TestContext.Current.CancellationToken);
        Passes(r, 30);
        Assert.All(r.Attempts, a => Assert.Equal("D", a.MesState));
    }

    /// <summary>Every commit of every unit dies once, NG unit included, and the two records still agree line by line.</summary>
    [Fact]
    public async Task Ledger_matches_mes_records()
    {
        const int units = 12;
        var r = await CrashRun.KillApiAsync(Binaries(), kind: null, attempts: units * CommitsPerUnit, units, TestContext.Current.CancellationToken);
        Passes(r, units * CommitsPerUnit);
        Assert.NotNull(r.Ledger);
        Assert.True(r.Ledger!.Equal, string.Join("\n", r.Ledger.Findings));
        Assert.Equal(units, r.Ledger.Units);
        Assert.Equal(units, r.LedgerStarts);
    }

    // The negative control, the FaultNoStored build: no stored answer, so a repeat is decided again and its effect runs again. A repeated Track-out is made to take the run it already finished;
    // with the lookup off alone it would find no active run and be refused, and no second effect could happen.
    // If these still passed, the checks above would prove nothing. Each one states what really happens for that kind, because the kinds fail differently.

    /// <summary>The first answer said ALLOW, the repeat is refused because the lot is already running. Two real answers disagree, and the lot row shows a unit the equipment was refused.</summary>
    [Fact]
    public async Task Stored_answer_off_a_repeated_track_in_gets_another_answer_and_the_lot_row_shows_it()
    {
        var r = await CrashRun.KillApiAsync(Negative(), "TrackIn", attempts: 3, units: 4, TestContext.Current.CancellationToken);
        Assert.False(r.Passed);
        var first = r.Attempts[0];
        Assert.True(first.TwoDifferentAnswers, first.ReceivedAnswer ?? "응답 없음");
        Assert.Contains("ALLOW", first.StoredAnswer);
        Assert.Contains("REJECT", first.ReceivedAnswer);
        Assert.True(r.Ledger!.LotRows >= 1, "lot 행 확인이 실패하지 않았습니다");
    }

    /// <summary>Start has no effect on the lot row, so only the answers can disagree here: ACCEPT, then a refusal because the run has already left A. The Gateway quarantines it.</summary>
    [Fact]
    public async Task Stored_answer_off_a_repeated_start_gets_another_answer()
    {
        var r = await CrashRun.KillApiAsync(Negative(), "Start", attempts: 3, units: 4, TestContext.Current.CancellationToken);
        Assert.False(r.Passed);
        var first = r.Attempts[0];
        Assert.True(first.TwoDifferentAnswers, first.ReceivedAnswer ?? "응답 없음");
        Assert.Contains("ACCEPT", first.StoredAnswer);
        Assert.Contains("REJECT", first.ReceivedAnswer);
        Assert.True(r.Gateway!.Quarantined >= 1);
    }

    /// <summary>
    /// Task 10: M1 refuses the repeat itself. A P08 Track-out names its 24 stacks, so the repeat would create them again and MES refuses it
    /// CHECK_FAILED (codes already taken): the first answer said ACCEPT, the repeat REJECT, the Gateway quarantines it, and nothing happens twice (each lot moved
    /// once, no run or number duplicated). Renamed from Stored_answer_off_a_repeated_track_out_moves_the_lot_twice_and_only_the_lot_row_shows_it.
    /// Coverage this case no longer exercises: no negative control now shows the lot-row check catching a double effect whose answer comes out the same
    /// (the Track-in sibling still fails the lot-row check, with different answers). Revisit with M3 recovery work (an op that creates no units).
    /// </summary>
    [Fact]
    public async Task Stored_answer_off_a_repeated_track_out_gets_another_answer_and_no_second_effect()
    {
        var r = await CrashRun.KillApiAsync(Negative(), "TrackOut", attempts: 3, units: 4, TestContext.Current.CancellationToken);
        Assert.False(r.Passed);
        Assert.All(r.Attempts, a =>
        {
            Assert.True(a.TwoDifferentAnswers, a.ReceivedAnswer ?? "응답 없음");
            Assert.Contains("ACCEPT", a.StoredAnswer);
            Assert.Contains("REJECT", a.ReceivedAnswer);
            Assert.Contains("CHECK_FAILED", a.ReceivedAnswer);
        });
        Assert.True(r.Gateway!.Quarantined >= 1);
        // No second effect: every lot row and run row agrees with one Track-out per unit, nothing counted twice, nothing MES has that the equipment did not do.
        // (Lost is not asserted: the line stops behind the last quarantine, so the next tray's request may never reach MES.)
        Assert.Equal(0, r.Ledger!.LotRows);
        Assert.Equal(0, r.Ledger.Duplicated);
        Assert.Equal(0, r.Ledger.Mismatched + r.Ledger.Phantom);
    }

    static int Seed() => int.TryParse(Environment.GetEnvironmentVariable("PL_CRASH_SEED"), out var s) ? s : 20261108;

    static void GatewayPasses(CrashReport r, int units)
    {
        Assert.True(r.Passed, string.Join("\n", r.Violations));
        Assert.All(r.Rounds, g => Assert.Equal(137, g.ExitCode));
        Assert.Equal(units, r.Ledger!.Units);
    }

    [Fact]
    public async Task Gateway_killed_at_random_points_30_rounds()
    {
        var r = await CrashRun.KillGatewayAsync(Binaries(), rounds: 30, units: 60, Seed(), partwayNeeded: null, TestContext.Current.CancellationToken);
        GatewayPasses(r, 60);
        Assert.Equal(30, r.Rounds.Count);
    }

    /// <summary>Only a kill partway through acting tests the restart's handling of half-done work, so the run goes on until five have landed there.</summary>
    [Fact]
    public async Task Gateway_killed_aimed_at_the_handshake_until_5_land_partway()
    {
        var r = await CrashRun.KillGatewayAsync(Binaries(), rounds: 120, units: 170, Seed(), partwayNeeded: 5, TestContext.Current.CancellationToken);
        GatewayPasses(r, 170);
        Assert.True(r.Partway >= 5, $"일하는 도중에 맞은 회차 {r.Partway}");
    }

    /// <summary>
    /// Retained memory under a real kill. Only the numbering is tested: a kill mid-cycle leaves a run open, and closing it is M3 recovery. What must hold now is that no number is ever used twice,
    /// across several kills, and that the Gateway never sees the numbering go backwards.
    /// </summary>
    [Fact]
    public async Task FactorySim_killed_goes_on_numbering_and_never_reuses_a_seq()
    {
        await using var line = await PublishedLine.CreateAsync(Binaries(), units: 2000, "factorysim-kill");
        await line.StartAsync(kind: null, nthCommit: int.MaxValue);
        async Task PastAsync(long seq) => await Line.Until(async () => (await line.SimCountersAsync()).Seq >= seq, $"번호 {seq} 도달", seconds: 60);
        for (var round = 0; round < 5; round++)
        {
            await PastAsync((await line.SimCountersAsync()).Seq + 2);
            var seq = (await line.SimCountersAsync()).Seq;
            Assert.Equal(137, await line.KillSimAsync());
            await line.StartSimAsync();
            Assert.True((await line.SimCountersAsync()).Seq >= seq, $"재시작 뒤 번호가 {seq} 보다 작습니다");
        }
        await PastAsync((await line.SimCountersAsync()).Seq + 2);

        var used = LedgerReconciler.Read(line.LedgerPath).Where(r => r.Kind is "request" or "start" or "finish").Select(r => r.Seq).ToList();
        Assert.Equal(used.Count, used.Distinct().Count());
        Assert.Equal(used.Order(), used);
        Assert.True(used.Count >= 12);
        Assert.Equal(0, (await line.GatewayStatusAsync()).SeqResets);
    }

    /// <summary>The documented form, with no kind: the nth commit of any kind. Track-in is 1, Start is 2.</summary>
    [Fact]
    public async Task Failpoint_fires_at_the_nth_commit_of_any_kind()
    {
        await using var line = await PublishedLine.CreateAsync(Binaries(), units: 1, "failpoint-nth");
        await line.StartAsync(kind: null, nthCommit: 2);
        Assert.Equal(137, await line.WaitApiDiesAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(new[] { ("Start", "STK-01:000002") }, line.FailPointHits());
    }

    /// <summary>A kill point that silently never fires would look like a clean run.</summary>
    [Theory]
    [InlineData("after_commit_before_response:0", "TrackIn", "PL_FAILPOINT 값")]
    [InlineData("after_commit:1", "TrackIn", "PL_FAILPOINT 값")]
    [InlineData("after_commit_before_response:1", "Trackin", "PL_FAILPOINT_KIND 값")]
    public async Task Failpoint_refuses_a_value_it_cannot_read(string point, string kind, string message)
    {
        await using var line = await PublishedLine.CreateAsync(Binaries(), units: 1, "failpoint-refused");
        await Assert.ThrowsAsync<InvalidOperationException>(() => line.StartApiWithAsync(point, kind));
        Assert.Contains(message, File.ReadAllText(Path.Combine(line.LogFolder, "plant-api.log")));
    }
}
