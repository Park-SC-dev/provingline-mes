using System.Net.Http.Json;
using OnCall.Escalation;
using OnCall.Roster;
using ProvingLine.Contracts;

namespace OnCall.Tests;

/// <summary>
/// Who is on duty (spec D10): the roster decides, not a fixed shift. An owner on shift takes the page; an owner who is off is replaced by
/// someone on shift in the same zone (marked as a substitute); an empty zone passes to the next rank; rank 3 is the MES manager on shift.
/// </summary>
public class RosterTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly DateTimeOffset Noon = new(2026, 11, 17, 12, 0, 0, TimeSpan.FromHours(9));

    static readonly StaffMember[] People =
    [
        new(1, "김도윤", "equipment_owner", "ko", "+00-0000-0001", "@kim.doyoon", "electrode"),
        new(2, "이서준", "equipment_owner", "ko", "+00-0000-0002", "@lee.seojun", "assembly"),
        new(3, "Kovács Bence", "equipment_owner", "hu", "+00-0000-0003", "@kovacs.bence", "electrode"),
        new(4, "Nagy Eszter", "equipment_owner", "hu", "+00-0000-0004", "@nagy.eszter", "assembly"),
        new(6, "박지현", "mes_manager", "ko", "+00-0000-0006", "@park.jihyun", "line"),
        new(7, "최하은", "equipment_owner", "ko", "+00-0000-0007", "@choi.haeun", "electrode"),
        new(14, "정민호", "mes_manager", "ko", "+00-0000-0014", "@jung.minho", "line"),
    ];

    static readonly CoverageRow[] Rows =
    [
        new("equipment", "COAT-A1", 1, 1, "all"),
        new("op", "P03", 3, 1, "all"),
        new("op", "P03", 2, 2, "all"),
        new("op", "P07", 4, 1, "all"),
        new("op", "P07", 1, 2, "all"),
        new("line", "*", 6, 3, "all"),
    ];

    /// <summary>A twelve-hour shift around <paramref name="at"/> for each person.</summary>
    static RosterShift[] OnShift(DateTimeOffset at, params short[] people) =>
        people.Select(p => new RosterShift(p, "day", at.AddHours(-5), at.AddHours(7))).ToArray();

    [Fact]
    public void Owner_on_shift_is_chosen()
    {
        var duty = Coverage.Resolve(Rows, People, OnShift(Noon, 1, 3, 7), "COAT-A1", "P03", 1, Noon);
        Assert.Equal(new Duty(1, "김도윤", "ko", "+00-0000-0001", "@kim.doyoon", false, null), duty);

        // The equipment rule beats the op rule; another machine of P03 follows the op owner.
        Assert.Equal<short?>(3, Coverage.Resolve(Rows, People, OnShift(Noon, 1, 3), "COAT-B1", "P03", 1, Noon)?.PersonId);
    }

    [Fact]
    public void Owner_off_gets_same_zone_substitute_marked()
    {
        // Person 1 (electrode) is off. 2 is on shift but in assembly; 7 and 3 are electrode, and the lowest id wins.
        var duty = Coverage.Resolve(Rows, People, OnShift(Noon, 2, 7, 3), "COAT-A1", "P03", 1, Noon);
        Assert.Equal(new Duty(3, "Kovács Bence", "hu", "+00-0000-0003", "@kovacs.bence", true, 1), duty);

        // A person already paged for this page is never chosen again, at any rank.
        var next = Coverage.Resolve(Rows, People, OnShift(Noon, 2, 7, 3), "COAT-A1", "P03", 1, Noon, new HashSet<short> { 3 });
        Assert.Equal<short?>(7, next?.PersonId);
        Assert.Equal<short?>(1, next?.ForPersonId);

        // The owner on shift but already paged is skipped the same way: COAT-A1's rank 2 must not be its rank 1 again.
        CoverageRow[] sameTwice = [new("equipment", "COAT-A1", 1, 1, "all"), new("op", "P03", 1, 2, "all")];
        var second = Coverage.Resolve(sameTwice, People, OnShift(Noon, 1, 7), "COAT-A1", "P03", 2, Noon, new HashSet<short> { 1 });
        Assert.Equal(new Duty(7, "최하은", "ko", "+00-0000-0007", "@choi.haeun", true, 1), second);
    }

    [Fact]
    public void No_one_in_zone_moves_to_next_rank()
    {
        // Nobody of electrode is on shift: rank 1 has no one, the first rank that has someone is rank 2 (person 2, assembly).
        var shifts = OnShift(Noon, 2, 4, 6);
        Assert.Null(Coverage.Resolve(Rows, People, shifts, "COAT-A1", "P03", 1, Noon));
        var first = Coverage.FirstFrom(Rows, People, shifts, "COAT-A1", "P03", 1, Noon);
        Assert.Equal(2, first?.Rank);
        Assert.Equal<short?>(2, first?.Duty.PersonId);
        Assert.False(first?.Duty.Substitute);

        // With 2 already paged, assembly's other person on shift stands in at rank 2; with both paged it is the manager at rank 3.
        Assert.Equal((2, (short)4), Pick(Coverage.FirstFrom(Rows, People, shifts, "COAT-A1", "P03", 1, Noon, new HashSet<short> { 2 })));
        Assert.Equal((3, (short)6), Pick(Coverage.FirstFrom(Rows, People, shifts, "COAT-A1", "P03", 1, Noon, new HashSet<short> { 2, 4 })));
        Assert.Null(Coverage.FirstFrom(Rows, People, shifts, "COAT-A1", "P03", 1, Noon, new HashSet<short> { 2, 4, 6 }));
    }

    [Fact]
    public void Night_shift_crosses_midnight()
    {
        var kst = TimeSpan.FromHours(9);
        RosterShift[] night = [new(1, "night", new(2026, 11, 16, 19, 0, 0, kst), new(2026, 11, 17, 7, 0, 0, kst))];
        Assert.Equal<short?>(1, Coverage.Resolve(Rows, People, night, "COAT-A1", "P03", 1, new(2026, 11, 17, 2, 0, 0, kst))?.PersonId);
        Assert.Equal<short?>(1, Coverage.Resolve(Rows, People, night, "COAT-A1", "P03", 1, new(2026, 11, 16, 19, 0, 0, kst))?.PersonId);
        Assert.Null(Coverage.Resolve(Rows, People, night, "COAT-A1", "P03", 1, new(2026, 11, 17, 7, 0, 0, kst))); // the end is exclusive
        Assert.Null(Coverage.Resolve(Rows, People, night, "COAT-A1", "P03", 1, new(2026, 11, 16, 18, 59, 0, kst)));
    }

    [Fact]
    public void Manager_is_the_one_on_shift()
    {
        // The line rule names person 6, but rank 3 is whichever manager works now, and that is not a substitution.
        Assert.Equal(new Duty(14, "정민호", "ko", "+00-0000-0014", "@jung.minho", false, null),
            Coverage.Resolve(Rows, People, OnShift(Noon, 14), "COAT-A1", "P03", 3, Noon));
        Assert.Equal<short?>(6, Coverage.Resolve(Rows, People, OnShift(Noon, 6), "COAT-A1", "P03", 3, Noon)?.PersonId);
        Assert.Null(Coverage.Resolve(Rows, People, OnShift(Noon, 1, 2), "COAT-A1", "P03", 3, Noon));
    }

    [Fact]
    public async Task Sync_upserts_and_records_time()
    {
        await using var h = await OnCallHarness.CreateAsync(onShift: []);
        var start = h.Time.GetUtcNow().AddHours(-1);
        object[] shifts =
        [
            new { personId = 1, kind = "day", start = Iso(start), end = Iso(start.AddHours(12)), @ref = "WFM-A" },
            new { personId = 4, kind = "night", start = Iso(start), end = Iso(start.AddHours(12)), @ref = "WFM-B" },
        ];
        await h.WriteRosterAsync(shifts);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));
        var firstSync = h.Time.GetUtcNow();

        h.Time.Advance(TimeSpan.FromMinutes(10));
        shifts[1] = new { personId = 4, kind = "day", start = Iso(start), end = Iso(start.AddHours(10)), @ref = "WFM-B2" };
        await h.WriteRosterAsync(shifts);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));

        var rows = await h.Rows<(short PersonId, string Kind, DateTime Start, DateTime End, string Ref)>(
            "SELECT person_id, shift_kind, start_wall, end_wall, source_ref FROM oncall.roster_shifts ORDER BY person_id");
        Assert.Equal(2, rows.Count); // the second run updated, it did not add
        Assert.Equal(((short)4, "day", "WFM-B2"), (rows[1].PersonId, rows[1].Kind, rows[1].Ref));
        Assert.Equal(start.UtcDateTime, rows[1].Start.ToUniversalTime());
        Assert.Equal(start.AddHours(10).UtcDateTime, rows[1].End.ToUniversalTime());

        var sync = Assert.Single(await h.Rows<(DateTime Synced, string File, int Count)>("SELECT synced_wall, source_file, shift_count FROM oncall.roster_sync"));
        Assert.NotEqual(firstSync, h.Time.GetUtcNow());
        Assert.Equal(h.Time.GetUtcNow().UtcDateTime, sync.Synced.ToUniversalTime());
        Assert.Equal(h.RosterPath, sync.File);
        Assert.Equal(2, sync.Count);
    }

    [Fact]
    public async Task Sync_drops_shifts_the_latest_export_no_longer_has()
    {
        // File A has 1 and 7 of electrode on shift; file B no longer has 1. Nothing is deleted, but 1 stops counting as on shift.
        await using var h = await OnCallHarness.CreateAsync(onShift: []);
        var now = h.Time.GetUtcNow();
        var start = now.AddHours(-1);
        object Shift(short p) => new { personId = p, kind = "day", start = Iso(start), end = Iso(start.AddHours(12)), @ref = $"WFM-{p}" };

        await h.WriteRosterAsync([Shift(1), Shift(7)]);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));
        Assert.Equal([1, 7], (await h.Store.ShiftsAtAsync(now, Ct)).Select(s => (int)s.PersonId));

        h.Time.Advance(TimeSpan.FromMinutes(10));
        now = h.Time.GetUtcNow();
        await h.WriteRosterAsync([Shift(7)]);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));

        var shifts = await h.Store.ShiftsAtAsync(now, Ct);
        Assert.Equal([7], shifts.Select(s => (int)s.PersonId));
        Assert.Equal(2L, await h.Scalar<long>("SELECT count(*) FROM oncall.roster_shifts")); // kept, not deleted
        var duty = Coverage.Resolve(await h.Store.CoverageAsync(Ct), await h.Store.StaffAsync(Ct), shifts, "COAT-A1", "P03", 1, now);
        Assert.Equal(((short)7, true), (duty!.PersonId, duty.Substitute));
        var board = (await h.Client.GetFromJsonAsync<DutyBoard>("/api/oncall/duty", Ct))!;
        Assert.Equal(7, board.ByEquipment["COAT-A1"].PersonId);

        // A bad file afterwards changes nothing: the last good export still decides.
        await File.WriteAllTextAsync(h.RosterPath, "{", Ct);
        Assert.False(await h.Sync.SyncOnceAsync(Ct));
        Assert.Equal([7], (await h.Store.ShiftsAtAsync(now, Ct)).Select(s => (int)s.PersonId));
    }

    [Fact]
    public async Task Naive_times_are_local_time_of_the_host()
    {
        await using var h = await OnCallHarness.CreateAsync(onShift: []);
        h.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("KST", TimeSpan.FromHours(9), "KST", "KST"));
        await h.WriteRosterAsync([new { personId = 1, kind = "day", start = "2026-11-17T07:00:00", end = "2026-11-17T19:00:00", @ref = "WFM-L" }]);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));
        var start = await h.Scalar<DateTime>("SELECT start_wall FROM oncall.roster_shifts");
        Assert.Equal(new DateTime(2026, 11, 16, 22, 0, 0, DateTimeKind.Utc), start.ToUniversalTime());
    }

    [Fact]
    public async Task Bad_roster_file_keeps_last_data()
    {
        await using var h = await OnCallHarness.CreateAsync(); // everyone on shift, synced once
        var before = await h.Scalar<long>("SELECT count(*) FROM oncall.roster_shifts");
        var synced = await h.Scalar<DateTime>("SELECT synced_wall FROM oncall.roster_sync");
        h.Time.Advance(TimeSpan.FromMinutes(10));

        await File.WriteAllTextAsync(h.RosterPath, "{ \"shifts\": [ { \"personId\": ", Ct);
        Assert.False(await h.Sync.SyncOnceAsync(Ct));
        await h.WriteRosterAsync([new { personId = 99, kind = "day", start = "2026-11-17T07:00:00", end = "2026-11-17T19:00:00", @ref = "X" }]); // nobody 99
        Assert.False(await h.Sync.SyncOnceAsync(Ct));
        await h.WriteRosterAsync([new { personId = 1, kind = "evening", start = "2026-11-17T07:00:00", end = "2026-11-17T19:00:00", @ref = "X" }]);
        Assert.False(await h.Sync.SyncOnceAsync(Ct));
        await h.WriteRosterAsync([new { personId = 1, kind = "day", start = "2026-11-17T19:00:00", end = "2026-11-17T07:00:00", @ref = "X" }]);
        Assert.False(await h.Sync.SyncOnceAsync(Ct));
        File.Delete(h.RosterPath);
        Assert.False(await h.Sync.SyncOnceAsync(Ct));

        Assert.Equal(before, await h.Scalar<long>("SELECT count(*) FROM oncall.roster_shifts"));
        Assert.Equal(synced, await h.Scalar<DateTime>("SELECT synced_wall FROM oncall.roster_sync"));
        Assert.Equal(0L, await h.Scalar<long>("SELECT count(*) FROM oncall.roster_shifts WHERE source_ref = 'X'"));
    }

    // ./demo start brings the services up before it migrates, so the first sync can meet a database without the oncall tables. A failed sync
    // tries again after RetrySeconds, not after the full RosterSyncSeconds (found 2026-11-18: the duty board stayed empty for 10 minutes).
    [Fact]
    public async Task Failed_sync_is_retried_soon()
    {
        await using var h = await OnCallHarness.CreateAsync();
        await File.WriteAllTextAsync(h.RosterPath, "{", Ct);
        await h.Sync.StartAsync(Ct); // first pass fails
        try
        {
            await Task.Delay(500, Ct); // let that first pass read the bad file before the good one is written
            await h.WriteRosterAsync([new { personId = 7, kind = "day", start = "2026-11-17T07:00:00Z", end = "2026-11-17T19:00:00Z", @ref = "RETRY" }]);
            // One fake second at a time (the background loop may not be waiting yet); well under the 600 s period.
            long found = 0;
            var waited = 0;
            for (; waited < 60 && found == 0; waited++)
            {
                h.Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(30, Ct);
                found = await h.Scalar<long>("SELECT count(*) FROM oncall.roster_shifts WHERE source_ref = 'RETRY'");
            }
            Assert.Equal(1L, found);
            Assert.InRange(waited, RosterSync.RetrySeconds, RosterSync.RetrySeconds + 5);
        }
        finally { await h.Sync.StopAsync(Ct); }
    }

    [Fact]
    public async Task Duty_board_lists_every_op()
    {
        await using var h = await OnCallHarness.CreateAsync();
        var board = (await h.Client.GetFromJsonAsync<DutyBoard>("/api/oncall/duty", Ct))!;

        Assert.Equal(h.Time.GetUtcNow(), board.NowWall);
        Assert.Equal(h.Time.GetUtcNow(), board.RosterSyncedWall);
        Assert.Equal(Enumerable.Range(1, 25).Select(n => $"P{n:00}"), board.ByOp.Keys.Order());
        Assert.All(board.ByOp.Values, d => Assert.False(d.Substitute));
        Assert.Equal(4, board.ByOp["P07"].PersonId);
        Assert.Equal("+00-0000-0004", board.ByOp["P07"].Phone);
        Assert.Equal("@nagy.eszter", board.ByOp["P07"].Messenger);
        Assert.Equal(1, Assert.Single(board.ByEquipment, kv => kv.Key == "COAT-A1").Value.PersonId);
        Assert.Equal<short?>(6, board.Manager?.PersonId);
    }

    [Fact]
    public async Task Duty_board_marks_substitutes()
    {
        // Only person 7 of electrode and the night manager work: COAT-A1's owner 1 is replaced by 7 and the board says so.
        await using var h = await OnCallHarness.CreateAsync(onShift: [7, 14]);
        var board = (await h.Client.GetFromJsonAsync<DutyBoard>("/api/oncall/duty", Ct))!;

        var coat = board.ByEquipment["COAT-A1"];
        Assert.Equal(((short)7, true, (short?)1), (coat.PersonId, coat.Substitute, coat.ForPersonId));
        Assert.Equal(Enumerable.Range(1, 6).Select(n => $"P{n:00}"), board.ByOp.Keys.Order()); // only electrode has someone on shift
        Assert.Equal<short?>(14, board.Manager?.PersonId);
        Assert.False(board.Manager?.Substitute);
    }

    [Fact]
    public async Task Committed_roster_covers_every_zone_around_the_clock()
    {
        // config/oncall-roster.json from scripts/oncall-roster.py: at every hour of its 28 days exactly one person per zone and one manager work.
        await using var h = await OnCallHarness.CreateAsync(onShift: []);
        var people = await h.Store.StaffAsync(Ct);
        var path = ConfigFiles.Find("oncall-roster.json") ?? throw new FileNotFoundException("config/oncall-roster.json");
        var shifts = RosterSync.Parse(await File.ReadAllTextAsync(path, Ct), TimeZoneInfo.Local);
        Assert.Equal(14, people.Count);

        var first = shifts.Where(s => s.Kind == "day").Min(s => s.StartWall);
        for (var t = first.AddMinutes(-30); t < first.AddDays(28).AddMinutes(-60); t = t.AddHours(1))
        {
            var on = shifts.Where(s => s.StartWall <= t && t < s.EndWall).Select(s => people.Single(p => p.PersonId == s.PersonId).Zone).ToList();
            Assert.Equal(["assembly", "electrode", "formation", "line", "shipping"], on.Order());
        }
    }

    [Fact]
    public async Task Demo_stops_have_someone_through_the_first_day()
    {
        // The two demo breakdowns on the committed roster's first day: daytime COAT-A1 goes to 최하은 standing in for 김도윤, NOTCH-C2 to its owner
        // Nagy Eszter; at night 김도윤 takes COAT-A1 himself. Before 07:00 both are substitutes, never nobody.
        await using var h = await OnCallHarness.CreateAsync(onShift: []);
        File.Copy(ConfigFiles.Find("oncall-roster.json")!, h.RosterPath, overwrite: true);
        Assert.True(await h.Sync.SyncOnceAsync(Ct));
        var rows = await h.Store.CoverageAsync(Ct);
        var people = await h.Store.StaffAsync(Ct);
        var dayStart = RosterSync.Parse(await File.ReadAllTextAsync(h.RosterPath, Ct), h.Time.LocalTimeZone).Where(s => s.Kind == "day").Min(s => s.StartWall);

        async Task<(short, bool)> At(DateTimeOffset t, string code, string op)
        {
            var d = Coverage.Resolve(rows, people, await h.Store.ShiftsAtAsync(t, Ct), code, op, 1, t)!;
            return (d.PersonId, d.Substitute);
        }
        Assert.Equal(((short)7, true), await At(dayStart.AddHours(5), "COAT-A1", "P03"));
        Assert.Equal(((short)4, false), await At(dayStart.AddHours(5), "NOTCH-C2", "P07"));
        Assert.Equal(((short)1, false), await At(dayStart.AddHours(14), "COAT-A1", "P03"));
        Assert.Equal(((short)2, true), await At(dayStart.AddHours(14), "NOTCH-C2", "P07"));
        Assert.Equal(((short)3, true), await At(dayStart.AddHours(-5), "COAT-A1", "P03"));
        Assert.Equal(((short)8, true), await At(dayStart.AddHours(-5), "NOTCH-C2", "P07"));
    }

    static (int, short)? Pick((int Rank, Duty Duty)? x) => x is { } v ? (v.Rank, v.Duty.PersonId) : null;

    static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-ddTHH:mm:ssK");
}
