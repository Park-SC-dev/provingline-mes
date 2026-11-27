using System.Net.Http.Json;
using Dapper;
using Npgsql;
using ProvingLine.Contracts;

namespace E2E.Tests;

/// <summary>
/// A live-feed client (Support/LiveFeedClient.cs) against a real Plant.Api process, its SignalR hub and real PostgreSQL. The process is killed with SIGKILL, not stopped.
/// The hub must send only committed transactions, keep the last values when the API dies, and catch up after it returns.
/// </summary>
public class LiveFeedTests
{
    static async Task PostAsync(HttpClient http, string line, string path, object body, int expect = 200)
    {
        var r = await http.PostAsJsonAsync(line + path, body);
        Assert.Equal(expect, (int)r.StatusCode);
    }

    // opId 10: the step 1 of Line's seed since Task 10 (Line.Step, J39; it was P08, which now needs FirstUnitNo).
    static object Req(long seq, string lot = "LOT-1", long ts = 100, string eq = "STK-01") => new { txnId = $"{eq}:{seq:D6}", equipmentCode = eq, seq, lotCode = lot, opId = 10, factoryTs = ts };

    [Fact]
    public async Task Feed_keeps_last_values_when_api_dies()
    {
        await using var l = await Line.CreateAsync(startApi: false, startGateway: false);
        await l.StartApiProcessAsync();
        using var http = new HttpClient();
        await using var feed = new LiveFeedClient(new LiveOptions(l.ApiUrl, "http://127.0.0.1:1") { Retry = TimeSpan.FromMilliseconds(200), ServerTimeout = TimeSpan.FromSeconds(4) });
        var committedWhenSeen = new List<bool>();
        feed.Changed += () =>
        {
            // Runs on the hub's thread the moment the event lands: is the row already in the database, as a stranger's connection sees it?
            foreach (var e in feed.State.Recent.Take(1))
            {
                using var c = new NpgsqlConnection(l.Db.ConnectionString);
                c.Open();
                using var cmd = new NpgsqlCommand("SELECT count(*) FROM audit.txn_log WHERE txn_id = @id", c);
                cmd.Parameters.AddWithValue("id", e.TxnId);
                lock (committedWhenSeen) committedWhenSeen.Add((long)cmd.ExecuteScalar()! == 1);
            }
        };
        feed.Start();
        await Line.Until(() => feed.State.Link == Link.Live, "화면이 /live 에 연결됨");

        // A committed Track-in reaches the client with the fields the page shows.
        await PostAsync(http, l.ApiUrl, "/api/v1/track-in", Req(1));
        await Line.Until(() => feed.State.Recent.Count == 1, "Track-in 이벤트가 화면 클라이언트에 도착");
        var e1 = feed.State.Recent[0];
        Assert.Equal(("STK-01:000001", "TrackIn", "ALLOW", "LOT-1", "STK-01", 100L), (e1.TxnId, e1.Kind, e1.Decision, e1.Lot, e1.Equipment, e1.FactoryAt));
        Assert.True(DateTimeOffset.UtcNow - e1.CommittedWall < TimeSpan.FromMinutes(1));
        Assert.NotNull(feed.State.LastReceivedAt);

        // Rejected answers are committed rows too; a repeat of the same number and a malformed request are not new events.
        await PostAsync(http, l.ApiUrl, "/api/v1/track-in", Req(2, "LOT-2", 110));
        await PostAsync(http, l.ApiUrl, "/api/v1/track-in", Req(2, "LOT-2", 110));
        await PostAsync(http, l.ApiUrl, "/api/v1/track-in", Req(3, eq: "NOPE-99"), expect: 400);
        await PostAsync(http, l.ApiUrl, "/api/v1/start", Req(4, ts: 120));
        await Line.Until(() => feed.State.Recent.Count == 3, "세 건이 도착");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "STK-01:000004", "STK-01:000002", "STK-01:000001" }, feed.State.Recent.Select(e => e.TxnId));
        Assert.Equal("ACCEPT", feed.State.Recent[0].Decision);
        Assert.Equal("REJECT", feed.State.Recent[1].Decision); // the only slot is taken by LOT-1
        lock (committedWhenSeen) Assert.All(committedWhenSeen, Assert.True);

        // Kill the process. Nothing may be cleared.
        var before = feed.State;
        await l.KillApiProcessAsync();
        await Line.Until(() => feed.State.Link == Link.Down, "죽은 API 를 끊김으로 표시", 20);
        var down = feed.State;
        Assert.NotNull(down.DisconnectedAt);
        Assert.True(DateTimeOffset.UtcNow - down.DisconnectedAt < TimeSpan.FromSeconds(30));
        Assert.Equal(before.Recent, down.Recent);
        Assert.Equal(before.Equipment, down.Equipment);
        Assert.Equal(before.LastReceivedAt, down.LastReceivedAt);
        await Line.Until(() => feed.State.Attempts >= 2, "다시 연결을 시도하는 중", 20);
        Assert.Equal(down.DisconnectedAt, feed.State.DisconnectedAt);
        Assert.Equal(3, feed.State.Recent.Count);

        // The API comes back with a transaction the screen did not see happen: the snapshot catches it up, and the gap is said once.
        await l.StartApiProcessAsync();
        await PostAsync(http, l.ApiUrl, "/api/v1/track-in", Req(5, "LOT-3", 130));
        await Line.Until(() => feed.State.Link == Link.Live && feed.State.Recent.Count == 4, "복귀 뒤 최신 거래가 보임", 20);
        Assert.Equal("STK-01:000005", feed.State.Recent[0].TxnId);
        Assert.Null(feed.State.DisconnectedAt);
        Assert.Matches(@"^\d+초 끊겼음, 최신으로 갱신함$", feed.State.RecoveryNote);
    }

    /// <summary>
    /// The row exists in the transaction but the commit is held (a deferred trigger waits for an advisory lock the test holds). The screen must see nothing until release.
    /// A publish placed before CommitAsync would fire during the hold and fail this.
    /// </summary>
    [Fact]
    public async Task Feed_sees_nothing_until_the_commit_goes_through()
    {
        await using var l = await Line.CreateAsync(startApi: false, startGateway: false);
        await using (var c = await l.Db.OpenAsync())
            await c.ExecuteAsync("""
                CREATE FUNCTION public.hold_commit() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN PERFORM pg_advisory_xact_lock(4242); RETURN NULL; END $f$;
                CREATE CONSTRAINT TRIGGER hold_commit AFTER INSERT ON audit.txn_log DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.hold_commit();
                """);
        await l.StartApiProcessAsync();
        await using var feed = new LiveFeedClient(new LiveOptions(l.ApiUrl, "http://127.0.0.1:1") { Retry = TimeSpan.FromMilliseconds(200) });
        feed.Start();
        await Line.Until(() => feed.State.Link == Link.Live, "화면이 /live 에 연결됨");

        var receivedAtConnect = feed.State.LastReceivedAt; // the snapshot on connect counts as a receipt; nothing after it may
        await using var holder = await l.Db.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(4242)", holder)) await hold.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient();
        var post = http.PostAsJsonAsync(l.ApiUrl + "/api/v1/track-in", Req(1), TestContext.Current.CancellationToken);

        // The API has written the ledger row inside its transaction and is waiting to commit (the process is blocked at COMMIT, not at the lot lock).
        await Line.Until(async () => await l.Scalar<long>("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND wait_event = 'advisory'") == 1, "API 가 커밋에서 기다림");
        await Task.Delay(800, TestContext.Current.CancellationToken); // well inside vgf_app's 2s lock_timeout
        Assert.False(post.IsCompleted);
        Assert.Empty(feed.State.Recent);
        Assert.Equal(receivedAtConnect, feed.State.LastReceivedAt);
        Assert.Equal(0, await l.Scalar<long>("SELECT count(*) FROM audit.txn_log"));

        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock(4242)", holder)) await release.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        Assert.Equal(200, (int)(await post).StatusCode);
        await Line.Until(() => feed.State.Recent.Count == 1, "커밋 뒤 이벤트가 도착");
        Assert.Equal("STK-01:000001", feed.State.Recent[0].TxnId);
    }
}
