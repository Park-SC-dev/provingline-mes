using Eap.Gateway;
using Microsoft.Data.Sqlite;

namespace Gateway.Tests;

public sealed class TempSpool : IAsyncDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "vgf-spool-test-" + Guid.NewGuid().ToString("N"));
    public string FilePath => Path.Combine(Dir, "spool.db");
    public Spool Spool { get; private set; }

    public TempSpool() => Spool = Spool.Open(FilePath);

    public async Task ReopenAsync()
    {
        await Spool.DisposeAsync();
        Spool = Spool.Open(FilePath);
    }

    public async ValueTask DisposeAsync()
    {
        await Spool.DisposeAsync(); // safe twice
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }

    public static NewEntry Entry(long seq, string equipment = "STK-01", string kind = SpoolKind.TrackIn, byte fingerprint = 1, string? status = null) =>
        new(equipment, seq, kind, [fingerprint, (byte)seq], System.Text.Encoding.UTF8.GetBytes($"{{\"seq\":{seq}}}"), status ?? SpoolStatus.Pending);
}

public class SpoolTests
{
    [Fact]
    public async Task Writer_uses_wal_synchronous_full_and_no_fullfsync()
    {
        await using var t = new TempSpool();
        Assert.Equal("wal", await t.Spool.PragmaAsync("journal_mode"));
        Assert.Equal("2", await t.Spool.PragmaAsync("synchronous")); // FULL
        Assert.Equal("0", await t.Spool.PragmaAsync("fullfsync"));
        Assert.Equal("0", await t.Spool.PragmaAsync("checkpoint_fullfsync"));
    }

    [Fact]
    public async Task Committed_row_is_there_after_reopen_with_the_same_bytes()
    {
        await using var t = new TempSpool();
        var body = new byte[] { 0x7B, 0x20, 0x7D, 0xFF, 0x00 }; // not even JSON: the spool stores bytes, it does not parse them
        var first = await t.Spool.AppendAsync(new NewEntry("STK-01", 5, SpoolKind.TrackOut, [9], body, SpoolStatus.Stored));
        await t.ReopenAsync();
        var row = await t.Spool.FindAsync("STK-01", 5, [9], TestContext.Current.CancellationToken);
        Assert.NotNull(row);
        Assert.Equal(first.Id, row.Id);
        Assert.Equal(body, row.RequestBody);
        Assert.Equal(SpoolStatus.Stored, row.Status);
    }

    [Fact]
    public async Task Row_is_on_disk_when_append_returns()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(1));
        await using var other = new SqliteConnection($"Data Source={t.FilePath};Mode=ReadOnly;Pooling=False");
        await other.OpenAsync(TestContext.Current.CancellationToken);
        var cmd = other.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM spool";
        Assert.Equal(1L, await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Same_record_read_again_is_the_same_row()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Done, 200, "{}");
        var b = await t.Spool.AppendAsync(TempSpool.Entry(1));
        Assert.Equal(a.Id, b.Id);
        Assert.Equal(SpoolStatus.Done, b.Status); // a re-read does not reopen a finished row
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().LastSeq);
    }

    [Fact]
    public async Task Same_number_with_a_different_record_is_kept_as_its_own_row_for_MES_to_judge()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1, fingerprint: 1));
        var b = await t.Spool.AppendAsync(TempSpool.Entry(1, fingerprint: 2));
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(0, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Gaps);
    }

    [Fact]
    public async Task Parallel_appends_share_commits()
    {
        await using var t = new TempSpool();
        var rows = await Task.WhenAll(Enumerable.Range(1, 200).Select(i => t.Spool.AppendAsync(TempSpool.Entry(i, equipment: $"E{i % 4}"))));
        Assert.Equal(200, rows.Select(r => r.Id).Distinct().Count());
        Assert.True(t.Spool.CommitCount < 200, $"commits={t.Spool.CommitCount}: every append paid for its own commit");
    }

    [Fact]
    public async Task One_bad_write_fails_alone_and_the_rest_of_the_batch_commits()
    {
        await using var t = new TempSpool();
        var good = Enumerable.Range(1, 20).Select(i => t.Spool.AppendAsync(TempSpool.Entry(i))).ToList();
        var bad = t.Spool.AppendAsync(new NewEntry("STK-01", 99, SpoolKind.TrackIn, [1], [1], "not-a-status"));
        var more = Enumerable.Range(21, 20).Select(i => t.Spool.AppendAsync(TempSpool.Entry(i))).ToList();
        await Assert.ThrowsAsync<SqliteException>(() => bad);
        await Task.WhenAll(good.Concat(more));
        Assert.Equal(40, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).SpoolDepth);
    }

    [Fact]
    public async Task Skipped_numbers_are_counted_with_the_row_and_survive_reopen()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.AppendAsync(TempSpool.Entry(2));
        await t.Spool.AppendAsync(TempSpool.Entry(5));
        await t.Spool.AppendAsync(TempSpool.Entry(1, equipment: "STK-02"));
        await t.ReopenAsync();
        var s = await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, s.Progress.Single(p => p.Equipment == "STK-01").Gaps);
        Assert.Equal(5, s.Progress.Single(p => p.Equipment == "STK-01").LastSeq);
        Assert.Equal(0, s.Progress.Single(p => p.Equipment == "STK-02").Gaps);
    }

    [Fact]
    public async Task First_number_counts_from_zero_because_equipment_numbers_from_one()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(4));
        Assert.Equal(3, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Gaps);
    }

    [Fact]
    public async Task A_number_that_goes_backwards_is_a_seq_reset_not_a_gap()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(9, fingerprint: 1));
        await t.Spool.AppendAsync(TempSpool.Entry(1, fingerprint: 2));
        await t.Spool.AppendAsync(TempSpool.Entry(2, fingerprint: 2));
        await t.ReopenAsync();
        var p = (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single();
        Assert.Equal(2, p.LastSeq);
        Assert.Equal(8, p.Gaps);      // only the first jump, 1..8
        Assert.Equal(1, p.SeqResets);
    }

    [Fact]
    public async Task Start_row_and_closing_its_track_in_are_one_commit()
    {
        await using var t = new TempSpool();
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Answered, 200, "{}");
        var start = await t.Spool.AppendStartAsync(TempSpool.Entry(2, kind: SpoolKind.Start), trackInSeq: 1);
        Assert.Equal(SpoolKind.Start, start.Kind);
        Assert.Equal(SpoolStatus.Pending, start.Status);
        Assert.Equal(SpoolStatus.Done, (await t.Spool.FindAsync("STK-01", 1, TempSpool.Entry(1).RecordHash, TestContext.Current.CancellationToken))!.Status);
        Assert.Equal(0, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Dropped);
        var again = await t.Spool.AppendStartAsync(TempSpool.Entry(2, kind: SpoolKind.Start), trackInSeq: 1);
        Assert.Equal(start.Id, again.Id);
    }

    [Fact]
    public async Task An_allow_nobody_started_is_counted_once_and_a_refusal_is_not()
    {
        await using var t = new TempSpool();
        var allow = await t.Spool.AppendAsync(TempSpool.Entry(1));
        var refused = await t.Spool.AppendAsync(TempSpool.Entry(2));
        await t.Spool.ResolveAsync(allow.Id, SpoolStatus.Answered, 200, "{}");
        await t.Spool.ResolveAsync(refused.Id, SpoolStatus.Answered, 200, "{}");
        await t.Spool.FinishAnsweredAsync("STK-01", 1, unconsumed: true);
        await t.Spool.FinishAnsweredAsync("STK-01", 1, unconsumed: true); // already closed
        await t.Spool.FinishAnsweredAsync("STK-01", 2, unconsumed: false);
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Dropped);
        Assert.Contains("start", (await t.Spool.FindAsync("STK-01", 1, TempSpool.Entry(1).RecordHash, TestContext.Current.CancellationToken))!.LastError);
    }

    [Fact]
    public async Task Reopen_puts_a_closed_row_back_with_the_same_bytes_and_forgets_the_old_answer()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Done, 200, "{\"old\":true}");
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(a.Id, "STK-01"));
        var row = (await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken))!;
        Assert.Equal(a.Id, row.Id);
        Assert.Equal(a.RequestBody, row.RequestBody);
        Assert.Null(row.ResponseJson);
        Assert.Null(row.HttpStatus);
    }

    [Fact]
    public async Task Reopen_waits_while_anything_is_ahead_of_it()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Done, 200, "{}");
        var start = await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.Start));
        Assert.Equal(ReopenResult.NotYet, await t.Spool.ReopenAsync(a.Id, "STK-01"));   // the reopened row is older and would overtake the Start
        Assert.Equal(start.Id, (await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken))!.Id);
        await t.Spool.ResolveAsync(start.Id, SpoolStatus.Done, 200, "{}");
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(a.Id, "STK-01"));
    }

    [Fact]
    public async Task Another_equipments_queue_does_not_hold_a_reopen()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Done, 200, "{}");
        await t.Spool.AppendAsync(TempSpool.Entry(1, equipment: "STK-02"));
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(a.Id, "STK-01"));
    }

    [Theory]
    [InlineData(SpoolStatus.Dead)]
    [InlineData(SpoolStatus.Quarantine)]
    public async Task Reopen_never_revives_a_row_a_person_has_to_look_at(string status)
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, status, 400, null, "bad");
        Assert.Equal(ReopenResult.NotYet, await t.Spool.ReopenAsync(a.Id, "STK-01"));
        Assert.Null(await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken));
        Assert.Equal(status, (await t.Spool.FindAsync("STK-01", 1, TempSpool.Entry(1).RecordHash, TestContext.Current.CancellationToken))!.Status);
    }

    [Theory]
    [InlineData(SpoolStatus.Dead)]
    [InlineData(SpoolStatus.Quarantine)]
    public async Task A_later_start_nobody_delivered_holds_the_request_and_shows_it(string status)
    {
        await using var t = new TempSpool();
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Done, 200, "{}");
        var start = await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.Start));
        await t.Spool.ResolveAsync(start.Id, status, 500, null, "boom");

        Assert.Equal(ReopenResult.Held, await t.Spool.ReopenAsync(trackIn.Id, "STK-01"));

        var row = (await t.Spool.FindAsync("STK-01", 1, TempSpool.Entry(1).RecordHash, TestContext.Current.CancellationToken))!;
        Assert.Equal(SpoolStatus.Held, row.Status);
        Assert.Contains("start", row.LastError);
        Assert.Null(await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken));
        var s = await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, s.Held);
        Assert.Equal(0, s.SpoolDepth);
        await t.ReopenAsync();
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Held);
    }

    [Fact]
    public async Task A_held_row_is_not_released_by_asking_again()
    {
        await using var t = new TempSpool();
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Done, 200, "{}");
        var start = await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.Start));
        await t.Spool.ResolveAsync(start.Id, SpoolStatus.Dead, 500, null, "boom");
        await t.Spool.ReopenAsync(trackIn.Id, "STK-01");
        Assert.Equal(ReopenResult.Held, await t.Spool.ReopenAsync(trackIn.Id, "STK-01"));
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Held);
    }

    [Fact]
    public async Task An_earlier_dead_start_does_not_hold_a_later_request()
    {
        await using var t = new TempSpool();
        var start = await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.Start));
        await t.Spool.ResolveAsync(start.Id, SpoolStatus.Dead, 500, null, "boom");
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(4));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Done, 200, "{}");
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(trackIn.Id, "STK-01"));
    }

    [Fact]
    public async Task A_dead_start_of_another_equipment_does_not_hold_this_one()
    {
        await using var t = new TempSpool();
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Done, 200, "{}");
        var start = await t.Spool.AppendAsync(TempSpool.Entry(2, equipment: "STK-02", kind: SpoolKind.Start));
        await t.Spool.ResolveAsync(start.Id, SpoolStatus.Dead, 500, null, "boom");
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(trackIn.Id, "STK-01"));
    }

    [Fact]
    public async Task A_dead_track_out_does_not_hold_a_reopen()
    {
        await using var t = new TempSpool();
        var trackIn = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(trackIn.Id, SpoolStatus.Done, 200, "{}");
        var trackOut = await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.TrackOut));
        await t.Spool.ResolveAsync(trackOut.Id, SpoolStatus.Dead, 500, null, "boom");
        Assert.Equal(ReopenResult.Reopened, await t.Spool.ReopenAsync(trackIn.Id, "STK-01")); // the Start reached MES, so MES can answer
    }

    [Theory]
    [InlineData(Spool.NextPendingSql)]
    [InlineData(Spool.HasAnsweredSql)]
    [InlineData(Spool.HasStoredSql)]
    [InlineData(Spool.FindAnsweredSql)]
    [InlineData(Spool.StartNotDeliveredSql)]
    public async Task Work_queries_use_the_index_and_do_not_sort(string sql)
    {
        await using var t = new TempSpool();
        await using var c = new SqliteConnection($"Data Source={t.FilePath};Pooling=False");
        await c.OpenAsync(TestContext.Current.CancellationToken);
        var cmd = c.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var name in new[] { "$eq", "$seq", "$id" })
            if (sql.Contains(name)) cmd.Parameters.AddWithValue(name, name == "$eq" ? "STK-01" : 1);
        var plan = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await r.ReadAsync(TestContext.Current.CancellationToken)) plan.Add(r.GetString(3));
        Assert.Contains(plan, line => line.Contains("USING INDEX ix_spool_work") || line.Contains("USING COVERING INDEX ix_spool_work"));
        Assert.DoesNotContain(plan, line => line.Contains("TEMP B-TREE") || line.Contains("SCAN spool"));
    }

    [Fact]
    public async Task A_file_from_an_older_gateway_is_refused_with_a_sentence_and_left_alone()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.DisposeAsync();
        await using (var c = new SqliteConnection($"Data Source={t.FilePath};Pooling=False"))
        {
            await c.OpenAsync(TestContext.Current.CancellationToken);
            var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 1";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var e = Assert.Throws<InvalidOperationException>(() => Spool.Open(t.FilePath));
        Assert.Contains("./demo reset", e.Message);
        Assert.Matches("[가-힣]", e.Message);
        await using (var c = new SqliteConnection($"Data Source={t.FilePath};Pooling=False"))
        {
            await c.OpenAsync(TestContext.Current.CancellationToken);
            var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA user_version = {Spool.SchemaVersion}";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await t.ReopenAsync();
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).SpoolDepth);
    }

    [Fact]
    public async Task Next_pending_follows_arrival_and_never_returns_stored_rows()
    {
        await using var t = new TempSpool();
        var stored = await t.Spool.AppendAsync(TempSpool.Entry(1, status: SpoolStatus.Stored, kind: SpoolKind.TrackOut));
        var second = await t.Spool.AppendAsync(TempSpool.Entry(2));
        Assert.Equal(second.Id, (await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken))!.Id);
        await t.Spool.ReleaseStoredAsync(stored.Id);
        Assert.Equal(stored.Id, (await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken))!.Id);
        Assert.Null(await t.Spool.NextPendingAsync("STK-02", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Release_all_says_whether_it_released_anything()
    {
        await using var t = new TempSpool();
        Assert.False(await t.Spool.ReleaseAllStoredAsync("STK-01", TestContext.Current.CancellationToken));
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1, status: SpoolStatus.Stored));
        Assert.True(await t.Spool.ReleaseAllStoredAsync("STK-01", TestContext.Current.CancellationToken));
        Assert.False(await t.Spool.ReleaseAllStoredAsync("STK-01", TestContext.Current.CancellationToken));
        Assert.Equal(a.Id, (await t.Spool.NextPendingAsync("STK-01", TestContext.Current.CancellationToken))!.Id);
    }

    [Fact]
    public async Task Depth_counts_what_MES_has_not_received_yet()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1, status: SpoolStatus.Stored));
        var b = await t.Spool.AppendAsync(TempSpool.Entry(2));
        var c = await t.Spool.AppendAsync(TempSpool.Entry(3));
        var d = await t.Spool.AppendAsync(TempSpool.Entry(4));
        var e = await t.Spool.AppendAsync(TempSpool.Entry(5));
        await t.Spool.ResolveAsync(c.Id, SpoolStatus.Quarantine, 200, "{}");
        await t.Spool.ResolveAsync(d.Id, SpoolStatus.Dead, 400, null, "bad");
        await t.Spool.ResolveAsync(e.Id, SpoolStatus.Answered, 200, "{}");
        var s = await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, s.SpoolDepth);
        Assert.Equal(1, s.Quarantined);
        Assert.Equal(1, s.DeadLetters);
    }

    [Fact]
    public async Task Attempts_and_the_last_error_are_kept_for_the_reader()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.NoteRetryAsync(a.Id, "503");
        await t.Spool.NoteRetryAsync(a.Id, "timeout");
        var row = await t.Spool.FindAsync("STK-01", 1, TempSpool.Entry(1).RecordHash, TestContext.Current.CancellationToken);
        Assert.Equal(2, row!.Attempts);
        Assert.Equal("timeout", row.LastError);
    }

    [Fact]
    public async Task Torn_reads_and_dropped_survive_reopen()
    {
        await using var t = new TempSpool();
        await t.Spool.CountTornReadAsync("STK-01");
        await t.Spool.CountTornReadAsync("STK-01");
        var a = await t.Spool.AppendAsync(TempSpool.Entry(1));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Answered, 200, "{}");
        await t.Spool.DropWithdrawnAsync("STK-01", currentSeq: null, TestContext.Current.CancellationToken);
        await t.ReopenAsync();
        var p = (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single();
        Assert.Equal(2, p.TornReads);
        Assert.Equal(1, p.Dropped);
    }

    [Fact]
    public async Task An_answer_for_the_request_still_up_is_not_withdrawn()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(7));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Answered, 200, "{}");
        await t.Spool.DropWithdrawnAsync("STK-01", currentSeq: 7, TestContext.Current.CancellationToken);
        Assert.Equal(0, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Dropped);
        await t.Spool.DropWithdrawnAsync("STK-01", currentSeq: 9, TestContext.Current.CancellationToken);
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Dropped);
    }

    [Fact]
    public async Task Finish_by_number_closes_an_answered_track_in_without_counting_a_drop()
    {
        await using var t = new TempSpool();
        var a = await t.Spool.AppendAsync(TempSpool.Entry(3));
        await t.Spool.ResolveAsync(a.Id, SpoolStatus.Answered, 200, "{}");
        await t.Spool.FinishAnsweredAsync("STK-01", 3, unconsumed: false);
        await t.Spool.DropWithdrawnAsync("STK-01", currentSeq: null, TestContext.Current.CancellationToken);
        Assert.Equal(0, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).Progress.Single().Dropped);
    }
}
