using System.Net;
using System.Text;
using Eap.Gateway;
using Microsoft.Extensions.Logging.Abstractions;
using ProvingLine.Contracts;

namespace Gateway.Tests;

/// <summary>Scripted answers from Plant.Api. Real boundaries are covered in E2E.Tests; these pin the classification table.</summary>
public class ForwarderTests
{
    sealed class Script(Func<string, byte[], Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public readonly List<(string Path, byte[] Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add((path, body));
            return await answer(path, body);
        }
        public int Count { get { lock (Calls) return Calls.Count; } }
    }

    static HttpResponseMessage Http(int code, string text = "")
    {
        var r = Foreign(code, text);
        r.Headers.Add(ServiceStamp.Header, ServiceStamp.PlantApi);
        return r;
    }

    static HttpResponseMessage Foreign(int code, string text = "") => new((HttpStatusCode)code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    static string Answer(string decision, long seq, string eq = "STK-01") =>
        $$"""{"txnId":"{{eq}}:{{seq:D6}}","decision":"{{decision}}","reasons":[{{(decision == "REJECT" ? """{"code":"X","target":"t","observed":"o","expected":"e"}""" : "")}}]}""";

    static (Forwarder f, List<string> woken) Build(Spool spool, HttpMessageHandler handler, TimeSpan? retryStart = null)
    {
        var woken = new List<string>();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://api.test") };
        var f = new Forwarder(http, spool, new ForwarderOptions(retryStart ?? TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20)),
            NullLogger<Forwarder>.Instance, eq => { lock (woken) woken.Add(eq); });
        return (f, woken);
    }

    static async Task Until(Func<Task<bool>> ok, int ms = 5000)
    {
        var end = Environment.TickCount64 + ms;
        while (!await ok())
        {
            if (Environment.TickCount64 > end) throw new TimeoutException("조건이 제한 시간 안에 참이 되지 않았습니다");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    static async Task<SpoolRow> Row(TempSpool t, long seq, string equipment = "STK-01", byte fingerprint = 1) =>
        (await t.Spool.FindAsync(equipment, seq, [fingerprint, (byte)seq]))!;

    static async Task WithLanes(Forwarder f, string[] lanes, Func<Task> body)
    {
        using var cts = new CancellationTokenSource();
        var run = Task.WhenAll(lanes.Select(code => f.RunLaneAsync(code, cts.Token)));
        try { await body(); }
        finally { await cts.CancelAsync(); await run; }
    }

    [Theory]
    [InlineData(SpoolKind.TrackIn, "ALLOW", SpoolStatus.Answered)]
    [InlineData(SpoolKind.TrackIn, "REJECT", SpoolStatus.Answered)]
    [InlineData(SpoolKind.Start, "ACCEPT", SpoolStatus.Done)]
    [InlineData(SpoolKind.Start, "REJECT", SpoolStatus.Quarantine)]
    [InlineData(SpoolKind.TrackOut, "ACCEPT", SpoolStatus.Done)]
    [InlineData(SpoolKind.TrackOut, "REJECT", SpoolStatus.Quarantine)]
    public async Task Answered_200_is_final(string kind, string decision, string status)
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) => Task.FromResult(Http(200, Answer(decision, 1))));
        var (f, woken) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: kind));
        await WithLanes(f, ["STK-01"], async () =>
        {
            f.Kick("STK-01");
            await Until(async () => (await Row(t, 1)).Status == status);
        });
        Assert.Equal(1, script.Count);
        Assert.Equal(Answer(decision, 1), (await Row(t, 1)).ResponseJson);
        Assert.Contains("STK-01", woken);
    }

    [Theory]
    [InlineData(SpoolKind.TrackIn, "/api/v1/track-in")]
    [InlineData(SpoolKind.Start, "/api/v1/start")]
    [InlineData(SpoolKind.TrackOut, "/api/v1/track-out")]
    public async Task Each_kind_goes_to_its_own_route(string kind, string path)
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) => Task.FromResult(Http(400, "no")));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: kind));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Dead));
        Assert.Equal(path, script.Calls.Single().Path);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(500)]
    public async Task Poison_is_dead_lettered_once_and_the_next_row_still_goes(int code)
    {
        await using var t = new TempSpool();
        var script = new Script((_, body) => Task.FromResult(Encoding.UTF8.GetString(body).Contains("\"seq\":1") ? Http(code, "고칠 수 없는 요청") : Http(200, Answer("ACCEPT", 2))));
        var (f, woken) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 2)).Status == SpoolStatus.Done));
        var dead = await Row(t, 1);
        Assert.Equal(SpoolStatus.Dead, dead.Status);
        Assert.Equal(code, dead.HttpStatus);
        Assert.Contains("고칠 수 없는 요청", dead.LastError);
        Assert.Equal(2, script.Count);                                     // never re-sent
        Assert.Equal(1, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).DeadLetters);
        Assert.Contains("STK-01", woken);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(502)]
    [InlineData(403)]                 // macOS AirTunes answers 403 on port 5000 after a process dies: a foreign 4xx is not our verdict
    [InlineData(404)]
    [InlineData(429)]
    public async Task Anything_else_is_retried_with_the_same_bytes_until_delivered(int code)
    {
        await using var t = new TempSpool();
        var calls = 0;
        var script = new Script((_, _) => Task.FromResult(Interlocked.Increment(ref calls) <= 3 ? Http(code, "not now") : Http(200, Answer("ACCEPT", 1))));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Done));
        Assert.Equal(4, script.Count);
        Assert.Single(script.Calls.Select(c => Convert.ToHexString(c.Body)).Distinct());
        Assert.Equal(3, (await Row(t, 1)).Attempts);
    }

    [Fact]
    public async Task Network_failure_and_timeout_are_retried()
    {
        await using var t = new TempSpool();
        var calls = 0;
        var script = new Script((_, _) => Interlocked.Increment(ref calls) switch
        {
            1 => throw new HttpRequestException("connection refused"),
            2 => throw new TaskCanceledException("timed out"),
            _ => Task.FromResult(Http(200, Answer("ACCEPT", 1))),
        });
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Done));
        Assert.Equal(3, script.Count);
    }

    [Theory]
    [InlineData("<html>not our service</html>")]
    [InlineData("""{"txnId":"STK-01:999999","decision":"ACCEPT","reasons":[]}""")]
    [InlineData("""{"txnId":"STK-01:000001","decision":"MAYBE","reasons":[]}""")]
    public async Task A_200_that_is_not_an_answer_to_this_request_is_dead_lettered_not_trusted(string body)
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) => Task.FromResult(Http(200, body)));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Dead));
        Assert.Equal(1, script.Count);
    }

    [Theory]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[]}""")]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"REJECT"}""")]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[null]}""")]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[{}]}""")]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"ALLOW","reasons":[],"recipeNo":70000}""")]
    [InlineData(SpoolKind.TrackIn, """{"txnId":"STK-01:000001","decision":"ALLOW","reasons":[],"recipeNo":-1}""")]
    [InlineData(SpoolKind.TrackOut, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[]}""")]
    [InlineData(SpoolKind.TrackOut, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[{"code":" "}]}""")]
    [InlineData(SpoolKind.Start, """{"txnId":"STK-01:000001","decision":"REJECT"}""")]
    [InlineData(SpoolKind.Start, """{"txnId":"STK-01:000001","decision":"REJECT","reasons":[{"code":"X"},null]}""")]
    public async Task A_malformed_answer_stops_at_the_forwarder_and_never_reaches_the_worker(string kind, string body)
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) => Task.FromResult(Http(200, body)));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: kind));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status != SpoolStatus.Pending));
        var row = await Row(t, 1);
        Assert.Equal(1, script.Count);
        Assert.Equal(SpoolStatus.Dead, row.Status);
        Assert.Null(row.ResponseJson);
    }

    [Theory]
    [InlineData(400, "고칠 수 없다고 말하는 낯선 서비스")]
    [InlineData(500, "낯선 서비스의 오류")]
    [InlineData(200, "<html>not our service</html>")]
    public async Task Without_the_stamp_a_verdict_is_not_believed_and_the_row_is_retried(int code, string body)
    {
        await using var t = new TempSpool();
        var calls = 0;
        var script = new Script((_, _) => Task.FromResult(Interlocked.Increment(ref calls) <= 3 ? Foreign(code, body) : Http(200, Answer("ACCEPT", 1))));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Done));
        Assert.Equal(4, script.Count);
        Assert.Equal(0, (await t.Spool.SnapshotAsync(TestContext.Current.CancellationToken)).DeadLetters);
    }

    [Fact]
    public async Task Even_a_perfect_answer_without_the_stamp_is_not_taken()
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) => Task.FromResult(Foreign(200, Answer("ACCEPT", 1))));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(() => Task.FromResult(script.Count >= 3)));
        Assert.Equal(SpoolStatus.Pending, (await Row(t, 1)).Status);
    }

    [Fact]
    public async Task A_stamp_of_another_service_counts_as_no_stamp()
    {
        await using var t = new TempSpool();
        var script = new Script((_, _) =>
        {
            var r = Foreign(400, "no");
            r.Headers.Add(ServiceStamp.Header, "something-else");
            return Task.FromResult(r);
        });
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(() => Task.FromResult(script.Count >= 3)));
        Assert.Equal(SpoolStatus.Pending, (await Row(t, 1)).Status);
    }

    [Fact]
    public async Task One_equipment_waiting_on_retries_does_not_hold_another()
    {
        await using var t = new TempSpool();
        var script = new Script((_, body) => Task.FromResult(Encoding.UTF8.GetString(body).Contains("\"seq\":1") ? Http(503) : Http(200, Answer("ACCEPT", 2, "STK-02"))));
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, equipment: "STK-01", kind: SpoolKind.TrackOut));
        await t.Spool.AppendAsync(TempSpool.Entry(2, equipment: "STK-02", kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01", "STK-02"], async () =>
            await Until(async () => (await Row(t, 2, "STK-02")).Status == SpoolStatus.Done));
        Assert.Equal(SpoolStatus.Pending, (await Row(t, 1, "STK-01")).Status);
    }

    [Fact]
    public async Task Within_one_equipment_a_retry_keeps_later_rows_behind_it()
    {
        await using var t = new TempSpool();
        var firstTries = 0;
        var script = new Script((_, body) =>
        {
            var one = Encoding.UTF8.GetString(body).Contains("\"seq\":1");
            if (one && Interlocked.Increment(ref firstTries) <= 2) return Task.FromResult(Http(503));
            return Task.FromResult(Http(200, Answer("ACCEPT", one ? 1 : 2)));
        });
        var (f, _) = Build(t.Spool, script);
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await t.Spool.AppendAsync(TempSpool.Entry(2, kind: SpoolKind.TrackOut));
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 2)).Status == SpoolStatus.Done));
        Assert.Equal(new[] { 1, 1, 1, 2 }, script.Calls.Select(c => Encoding.UTF8.GetString(c.Body).Contains("\"seq\":1") ? 1 : 2).ToArray());
    }

    [Fact]
    public async Task Rows_left_from_before_a_restart_go_without_a_kick()
    {
        await using var t = new TempSpool();
        await t.Spool.AppendAsync(TempSpool.Entry(1, kind: SpoolKind.TrackOut));
        await t.ReopenAsync();
        var script = new Script((_, _) => Task.FromResult(Http(200, Answer("ACCEPT", 1))));
        var (f, _) = Build(t.Spool, script);
        await WithLanes(f, ["STK-01"], async () => await Until(async () => (await Row(t, 1)).Status == SpoolStatus.Done));
    }

    [Fact]
    public void Backoff_starts_at_the_spec_value_doubles_and_caps()
    {
        var o = ForwarderOptions.Default;
        Assert.Equal(TimeSpan.FromSeconds(0.2), o.RetryStart);
        Assert.Equal(TimeSpan.FromSeconds(2), o.RetryMax);
        Assert.Equal(TimeSpan.FromSeconds(0.4), o.Next(TimeSpan.FromSeconds(0.2)));
        Assert.Equal(TimeSpan.FromSeconds(2), o.Next(TimeSpan.FromSeconds(1.6)));
    }
}
