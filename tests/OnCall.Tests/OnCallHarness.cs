using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Db.Tests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OnCall.Calls;
using OnCall.Escalation;
using OnCall.Roster;
using ProvingLine.Contracts;

namespace OnCall.Tests;

/// <summary>
/// OnCall in memory: its own migrated database with the demo on-call people (db/seed/oncall.sql), connected as vgf_oncall,
/// a wall clock the test moves by hand, and a fake Plant.Api whose alerts the test sets. The background workers are removed so only the test ticks
/// and syncs. The roster is a temporary file the test writes; by default every person works a shift around the start time.
/// </summary>
public sealed class OnCallHarness : IAsyncDisposable
{
    public TestDb Db { get; }
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 17, 3, 0, 0, TimeSpan.Zero));
    public FakeMesReader Mes { get; } = new();
    public FakeStt Stt { get; } = new();
    public FakeChat Chat { get; } = new();
    public FakeTts Tts { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }
    public HttpClient Client { get; }
    public EscalationEngine Engine => Factory.Services.GetRequiredService<EscalationEngine>();
    public PageStore Store => Factory.Services.GetRequiredService<PageStore>();
    public string RosterPath { get; } = Path.Combine(Path.GetTempPath(), $"oncall-roster-{Guid.NewGuid():N}.json");
    /// <summary>A roster sync of its own, run only when the test calls it.</summary>
    public RosterSync Sync { get; }

    /// <summary>Everyone of db/seed/oncall.sql: twelve equipment owners and two MES managers.</summary>
    public static readonly short[] Everyone = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14];

    OnCallHarness(TestDb db, bool callsConfigured, IReadOnlyDictionary<string, string>? settings)
    {
        Db = db;
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:OnCall", db.ConnectionString.Replace("Username=provingline", "Username=vgf_oncall"));
            b.UseSetting("OnCall:AutoDetect", "false");
            b.UseSetting("OnCall:DemoMode", "false");
            b.UseSetting("OnCall:SlackWebhookUrl", "");
            b.UseSetting("OnCall:RosterFile", RosterPath);
            foreach (var (key, value) in settings ?? new Dictionary<string, string>()) b.UseSetting(key, value);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(Time);
                s.RemoveAll<IMesReader>();
                s.AddSingleton<IMesReader>(Mes);
                s.RemoveAll<ISpeechToText>();
                s.AddSingleton<ISpeechToText>(Stt);
                s.RemoveAll<ITextToSpeech>();
                s.AddSingleton<ITextToSpeech>(Tts);
                s.RemoveAll<IChatModel>();
                s.AddSingleton<IChatModel>(Chat);
                s.RemoveAll<CallProviderStatus>();
                s.AddSingleton(new CallProviderStatus(callsConfigured));
                foreach (var worker in s.Where(d => d.ServiceType == typeof(IHostedService)
                             && (d.ImplementationType == typeof(EscalationWorker) || d.ImplementationType == typeof(RosterSync))).ToList())
                    s.Remove(worker);
            });
        });
        Client = Factory.CreateClient();
        Sync = ActivatorUtilities.CreateInstance<RosterSync>(Factory.Services);
    }

    /// <summary>
    /// A migrated, seeded OnCall whose roster has the persons in <paramref name="onShift"/> (default <see cref="Everyone"/>) on a shift
    /// from one hour before the start time to eleven hours after it, already synced. The call providers are the fakes below; with
    /// <paramref name="callsConfigured"/> false they count as missing keys. <paramref name="settings"/> overrides configuration keys.
    /// </summary>
    public static async Task<OnCallHarness> CreateAsync(short[]? onShift = null, bool callsConfigured = true, IReadOnlyDictionary<string, string>? settings = null)
    {
        var db = await TestDb.CreateAsync();
        await using (var c = await db.OpenAsync()) await c.ExecuteAsync(await File.ReadAllTextAsync(SeedPath()));
        var h = new OnCallHarness(db, callsConfigured, settings);
        var start = h.Time.GetUtcNow().AddHours(-1);
        await h.WriteRosterAsync((onShift ?? Everyone).Select(p => (object)new
        {
            personId = p, kind = "night", start = start.ToString("yyyy-MM-ddTHH:mm:ssK"), end = start.AddHours(12).ToString("yyyy-MM-ddTHH:mm:ssK"), @ref = $"TEST-{p}",
        }).ToArray());
        if (!await h.Sync.SyncOnceAsync(TestContext.Current.CancellationToken)) throw new InvalidOperationException("시험 근무표를 넣지 못했습니다.");
        return h;
    }

    /// <summary>Writes the roster file in the export format of scripts/oncall-roster.py.</summary>
    public Task WriteRosterAsync(object[] shifts) =>
        File.WriteAllTextAsync(RosterPath, JsonSerializer.Serialize(new { source = "시험 근무표", generatedWall = Time.GetUtcNow(), shifts }), TestContext.Current.CancellationToken);

    /// <summary>Presses the demo button: POST /api/oncall/pages and returns the page id.</summary>
    public async Task<long> PageAsync(string equipmentCode)
    {
        var r = await Client.PostAsJsonAsync("/api/oncall/pages", new { equipmentCode }, TestContext.Current.CancellationToken);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<PageCreated>(TestContext.Current.CancellationToken))!.PageId;
    }

    public async Task<PageDetail> DetailAsync(long pageId) =>
        (await Client.GetFromJsonAsync<PageDetail>($"/api/oncall/pages/{pageId}", TestContext.Current.CancellationToken))!;

    public async Task<IReadOnlyList<InboxItem>> InboxAsync(short personId) =>
        (await Client.GetFromJsonAsync<List<InboxItem>>($"/api/oncall/inbox/{personId}", TestContext.Current.CancellationToken))!;

    /// <summary>Moves the wall clock and runs one escalation pass, as the worker would.</summary>
    public async Task AdvanceAndTickAsync(int seconds)
    {
        Time.Advance(TimeSpan.FromSeconds(seconds));
        await Engine.TickAsync(TestContext.Current.CancellationToken);
    }

    public async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return await c.ExecuteScalarAsync<T>(sql, args) ?? throw new InvalidOperationException("no row");
    }

    public async Task<List<T>> Rows<T>(string sql, object? args = null)
    {
        await using var c = await Db.OpenAsync();
        return (await c.QueryAsync<T>(sql, args)).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Db.DisposeAsync();
        File.Delete(RosterPath);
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

    sealed record PageCreated(long PageId);
}

/// <summary>Plant.Api as the test wants it: one overview whose alerts the test sets, and the machines it knows.</summary>
public sealed class FakeMesReader : IMesReader
{
    readonly Lock _gate = new();
    readonly List<FloorAlert> _alerts = [];
    readonly Dictionary<string, FloorEquipmentDetail> _equipment = new(StringComparer.Ordinal);
    readonly Dictionary<string, FloorOpDetail> _ops = new(StringComparer.Ordinal);
    public long AsOf { get; set; } = 100_000;
    /// <summary>Plant.Api is down: every read throws, as MesReader does on a failed request.</summary>
    public bool Broken { get; set; }

    static readonly FloorKpis NoKpis = new(0, 0, 0, 0, 0);

    /// <summary>The machine stopped by breakdown at factory second <paramref name="since"/>; it shows as a critical equipment_down alert.</summary>
    public void Down(string code, string opCode, long since, string opNameKo = "공정")
    {
        var opId = int.Parse(opCode.AsSpan(1));
        lock (_gate)
        {
            _alerts.RemoveAll(a => a.Subject == code);
            _alerts.Add(new FloorAlert("equipment_down", "critical", opId, opCode, code, "고장 정지", since));
            _equipment[code] = new FloorEquipmentDetail(AsOf, code, "machine", opId, opCode, opNameKo, "down", "online", since, null, null);
        }
    }

    /// <summary>Extra alerts beside the breakdowns, for the line alert list.</summary>
    public void Alert(FloorAlert alert)
    {
        lock (_gate) _alerts.Add(alert);
    }

    /// <summary>The operation detail Plant.Api returns for <paramref name="detail"/>.Op.OpCode.</summary>
    public void Op(FloorOpDetail detail)
    {
        lock (_gate) _ops[detail.Op.OpCode] = detail;
    }

    /// <summary>The machine runs again: its alert is gone from the overview.</summary>
    public void Up(string code)
    {
        lock (_gate) _alerts.RemoveAll(a => a.Subject == code);
    }

    public Task<FloorOverview> OverviewAsync(CancellationToken ct)
    {
        ThrowIfBroken();
        lock (_gate)
            return Task.FromResult(new FloorOverview(AsOf, [], _alerts.ToList(), NoKpis, [], NoKpis, new Dictionary<string, int>(), []));
    }

    public Task<FloorEquipmentDetail?> EquipmentAsync(string code, CancellationToken ct)
    {
        ThrowIfBroken();
        lock (_gate) return Task.FromResult(_equipment.GetValueOrDefault(code));
    }

    public Task<FloorOpDetail?> OpAsync(string opCode, CancellationToken ct)
    {
        ThrowIfBroken();
        lock (_gate) return Task.FromResult(_ops.GetValueOrDefault(opCode));
    }

    void ThrowIfBroken()
    {
        if (Broken) throw new HttpRequestException("Plant.Api is down (test).");
    }
}

/// <summary>Speech to text that hears the queued sentences in order; an empty queue hears nothing.</summary>
public sealed class FakeStt : ISpeechToText
{
    readonly Queue<string> _heard = new();
    public List<string> Languages { get; } = [];

    public void Hear(params string[] texts)
    {
        lock (_heard) foreach (var t in texts) _heard.Enqueue(t);
    }

    public Task<string> TranscribeAsync(Stream audio, string contentType, string language, CancellationToken ct)
    {
        lock (_heard)
        {
            Languages.Add(language);
            return Task.FromResult(_heard.TryDequeue(out var t) ? t : "");
        }
    }
}

/// <summary>Text to speech that always returns the same three bytes.</summary>
public sealed class FakeTts : ITextToSpeech
{
    public List<(string Text, string Language)> Spoken { get; } = [];
    /// <summary>The voice of each entry of <see cref="Spoken"/>, same order.</summary>
    public List<string> Voices { get; } = [];

    public Task<byte[]> SpeakAsync(string text, string language, string voiceId, CancellationToken ct)
    {
        lock (Spoken) { Spoken.Add((text, language)); Voices.Add(voiceId); }
        return Task.FromResult<byte[]>([1, 2, 3]);
    }
}

/// <summary>
/// The LLM as the test scripts it. Call requests (the ones that offer tools) get the queued replies in order and are recorded; a queued null
/// hangs until the request is cancelled. Translation requests (no tools) are answered by <see cref="Translate"/> (by default a sentence with no
/// number or code, which the translation check always lets through) and recorded apart, so the
/// background translation never takes a scripted call reply.
/// </summary>
public sealed class FakeChat : IChatModel
{
    readonly Queue<ChatReply?> _replies = new();
    public List<ChatRequest> Requests { get; } = [];
    public List<ChatRequest> TranslationRequests { get; } = [];
    public Func<string, string> Translate { get; set; } = _ => "한국어 번역";

    public void Answer(string text) => Enqueue(new ChatReply(text, []));

    public void CallTool(string name, object args) =>
        Enqueue(new ChatReply(null, [new ToolCall(name, JsonSerializer.SerializeToElement(args))]));

    public void Hang() => Enqueue(null);

    void Enqueue(ChatReply? reply)
    {
        lock (_replies) _replies.Enqueue(reply);
    }

    public async Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct)
    {
        if (request.Tools.Count == 0)
        {
            lock (TranslationRequests) TranslationRequests.Add(request);
            var text = request.Messages.Last(m => m.Role == "user").Text ?? "";
            return new ChatReply(Translate(text), []);
        }
        ChatReply? next;
        lock (_replies)
        {
            Requests.Add(request);
            if (!_replies.TryDequeue(out next)) throw new InvalidOperationException("FakeChat has no scripted reply left.");
        }
        if (next is null)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
        return next;
    }
}
