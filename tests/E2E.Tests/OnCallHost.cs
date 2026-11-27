extern alias oncall;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using oncall::OnCall.Calls;

namespace E2E.Tests;

/// <summary>
/// The OnCall service for the screens: the real program on a real port over the line's database, reading the line's Plant.Api, with the demo people
/// (db/seed/oncall.sql) all on shift and fake speech and LLM (no keys, no network). Its own background workers run on the wall clock.
/// </summary>
public sealed class OnCallHost : IAsyncDisposable
{
    readonly WebApplicationFactory<oncall::Program> _factory;
    readonly string _roster;
    public string Url { get; }
    public E2EStt Stt { get; } = new();
    public E2EChat Chat { get; } = new();
    public HttpClient Http { get; } = new();

    OnCallHost(TestDb db, string apiUrl, int ackWaitSeconds)
    {
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}";
        _roster = Path.Combine(Path.GetTempPath(), $"vgf-e2e-roster-{Guid.NewGuid():N}.json");
        var start = DateTimeOffset.Now.AddHours(-1);
        File.WriteAllText(_roster, JsonSerializer.Serialize(new
        {
            source = "시험 근무표", generatedWall = DateTimeOffset.Now,
            shifts = Enumerable.Range(1, 14).Select(p => new
            {
                personId = p, kind = "night", start = start.ToString("yyyy-MM-ddTHH:mm:ssK"), end = start.AddHours(12).ToString("yyyy-MM-ddTHH:mm:ssK"), @ref = $"E2E-{p}",
            }).ToArray(),
        }));
        _factory = new WebApplicationFactory<oncall::Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:OnCall", db.ConnectionString.Replace("Username=provingline", "Username=vgf_oncall"));
            b.UseSetting("OnCall:Url", Url);
            b.UseSetting("OnCall:ApiUrl", apiUrl);
            b.UseSetting("OnCall:AutoDetect", "false");
            b.UseSetting("OnCall:DemoMode", "false");
            b.UseSetting("OnCall:AckWaitSeconds", ackWaitSeconds.ToString());
            b.UseSetting("OnCall:PollSeconds", "1");
            b.UseSetting("OnCall:SlackWebhookUrl", "");
            b.UseSetting("OnCall:RosterFile", _roster);
            b.ConfigureLogging(l => l.ClearProviders());
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<ISpeechToText>();
                s.AddSingleton<ISpeechToText>(Stt);
                s.RemoveAll<ITextToSpeech>();
                s.AddSingleton<ITextToSpeech>(new E2ETts());
                s.RemoveAll<IChatModel>();
                s.AddSingleton<IChatModel>(Chat);
                s.RemoveAll<CallProviderStatus>();
                s.AddSingleton(new CallProviderStatus(true));
            });
        });
        _factory.UseKestrel(port);
    }

    /// <param name="ackWaitSeconds">How long rank 1 has to acknowledge before the call rings (wall seconds).</param>
    public static async Task<OnCallHost> StartAsync(TestDb db, string apiUrl, int ackWaitSeconds = 300)
    {
        await using (var c = await db.OpenAsync()) await c.ExecuteAsync(await File.ReadAllTextAsync(SeedPath()));
        var host = new OnCallHost(db, apiUrl, ackWaitSeconds);
        host._factory.StartServer();
        // The roster is read once at start, in the background; nobody is on shift before that.
        await Line.Until(async () =>
        {
            try
            {
                var duty = await host.Http.GetFromJsonAsync<JsonElement>(host.Url + "/api/oncall/duty", TestContext.Current.CancellationToken);
                if (duty.GetProperty("rosterSyncedWall").ValueKind == JsonValueKind.String) return true;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
            return false;
        }, "OnCall 이 근무표를 읽음", 30);
        return host;
    }

    /// <summary>The demo button through the API: POST /api/oncall/pages.</summary>
    public async Task<long> PageAsync(string equipmentCode)
    {
        var r = await Http.PostAsJsonAsync(Url + "/api/oncall/pages", new { equipmentCode }, TestContext.Current.CancellationToken);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("pageId").GetInt64();
    }

    public async Task<JsonElement> DetailAsync(long pageId) =>
        await Http.GetFromJsonAsync<JsonElement>($"{Url}/api/oncall/pages/{pageId}", TestContext.Current.CancellationToken);

    /// <summary>Waits until the escalation worker rings the page (AckWait passed), then answers it. Returns the call id.</summary>
    public async Task<long> AnswerWhenRingingAsync(long pageId)
    {
        await Line.Until(async () =>
        {
            if ((await DetailAsync(pageId)).GetProperty("page").GetProperty("status").GetString() == "calling") return true;
            await Task.Delay(200);
            return false;
        }, "호출이 전화 단계로 감", 30);
        var r = await Http.PostAsync($"{Url}/api/oncall/pages/{pageId}/calls", null, TestContext.Current.CancellationToken);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("callId").GetInt64();
    }

    /// <summary>One spoken turn with a few bytes of "audio"; the fake speech to text hears what the test queued.</summary>
    public async Task<JsonElement> SayAsync(long callId)
    {
        using var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent([0x1a, 0x45, 0xdf, 0xa3]);
        audio.Headers.ContentType = new("audio/webm");
        form.Add(audio, "audio", "turn.webm");
        var r = await Http.PostAsync($"{Url}/api/oncall/calls/{callId}/turns", form, TestContext.Current.CancellationToken);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _factory.DisposeAsync();
        File.Delete(_roster);
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    static string SeedPath()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "db", "seed", "oncall.sql");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("db/seed/oncall.sql 을 찾지 못했습니다.");
    }
}

/// <summary>Speech to text that hears the queued sentences in order; an empty queue hears nothing.</summary>
public sealed class E2EStt : ISpeechToText
{
    readonly Queue<string> _heard = new();

    public void Hear(params string[] texts)
    {
        lock (_heard) foreach (var t in texts) _heard.Enqueue(t);
    }

    public Task<string> TranscribeAsync(Stream audio, string contentType, string language, CancellationToken ct)
    {
        lock (_heard) return Task.FromResult(_heard.TryDequeue(out var t) ? t : "");
    }
}

/// <summary>Text to speech that returns three bytes.</summary>
public sealed class E2ETts : ITextToSpeech
{
    public Task<byte[]> SpeakAsync(string text, string language, string voiceId, CancellationToken ct) => Task.FromResult<byte[]>([1, 2, 3]);
}

/// <summary>
/// The LLM as the test scripts it: call requests (the ones that offer tools) get the queued replies in order; translation requests (no tools)
/// go to <see cref="Translate"/> (by default a sentence with no number or code, which the translation check lets through), which may throw to
/// make the translation fail. <see cref="Translations"/> counts the translation attempts.
/// </summary>
public sealed class E2EChat : IChatModel
{
    readonly Queue<ChatReply> _replies = new();
    int _translations;
    public int Translations => Volatile.Read(ref _translations);
    public Func<string, string> Translate { get; set; } = _ => "한국어 번역";

    public void Answer(string text) => Enqueue(new ChatReply(text, []));

    public void CallTool(string name, object args) => Enqueue(new ChatReply(null, [new ToolCall(name, JsonSerializer.SerializeToElement(args))]));

    void Enqueue(ChatReply reply)
    {
        lock (_replies) _replies.Enqueue(reply);
    }

    public Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct)
    {
        if (request.Tools.Count == 0)
        {
            try { return Task.FromResult(new ChatReply(Translate(request.Messages.Last(m => m.Role == "user").Text ?? ""), [])); }
            finally { Interlocked.Increment(ref _translations); }
        }
        lock (_replies)
            return _replies.TryDequeue(out var next) ? Task.FromResult(next) : throw new InvalidOperationException("E2EChat has no scripted reply left.");
    }
}
