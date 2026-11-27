using Microsoft.Extensions.Options;
using Npgsql;
using OnCall;
using OnCall.Calls;
using OnCall.Escalation;
using OnCall.Providers;
using OnCall.Roster;
using ProvingLine.Contracts;

// AI on-call paging on 5186. Reads the factory only through Plant.Api GET and writes only the oncall schema as vgf_oncall.
// ops-web reaches it under /api/oncall (Vite proxy in development, Ops.Console forwarding in the demo).
const string ElevenLabsClient = "elevenlabs";
const string GeminiClient = "gemini";
var builder = WebApplication.CreateBuilder(args);
builder.UseHostSettings("OnCall:Url", OnCallOptions.LegacyNames);
builder.Services.AddCheckedOptions<OnCallOptions>(OnCallOptions.Section);
builder.Services.AddCheckedOptions<OnCallConnections>(OnCallConnections.Section);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(sp.GetRequiredService<IOptions<OnCallConnections>>().Value.OnCall));
builder.Services.AddHttpClient(MesReader.Client, (sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<OnCallOptions>>().Value.ApiUrl.TrimEnd('/'));
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHttpClient(Messenger.SlackClient, c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddSingleton<IMesReader, MesReader>();
builder.Services.AddSingleton<PageStore>();
builder.Services.AddSingleton<IMessenger, Messenger>();
builder.Services.AddSingleton<EscalationEngine>();
builder.Services.AddHostedService<EscalationWorker>();
builder.Services.AddHostedService<RosterSync>();
// Calls (spec 6, D9): the real ElevenLabs and Gemini providers when both keys exist; without them the call routes answer 503 and paging stays messenger only.
var providerKeys = ProviderKeys.Load();
builder.Services.AddSingleton(providerKeys);
builder.Services.AddTransient(_ => new CallProviderStatus(providerKeys.CallsConfigured));
if (providerKeys.ElevenLabs is not null)
{
    builder.Services.AddHttpClient(ElevenLabsClient, c => c.Timeout = TimeSpan.FromSeconds(60));
    builder.Services.AddSingleton(sp => new ElevenLabsSpeech(sp.GetRequiredService<IHttpClientFactory>().CreateClient(ElevenLabsClient),
        providerKeys.ElevenLabs!, sp.GetRequiredService<IOptions<OnCallOptions>>().Value));
    builder.Services.AddSingleton<ISpeechToText>(sp => sp.GetRequiredService<ElevenLabsSpeech>());
    builder.Services.AddSingleton<ITextToSpeech>(sp => sp.GetRequiredService<ElevenLabsSpeech>());

}
else
{
    builder.Services.AddSingleton<UnconfiguredProviders>();
    builder.Services.AddSingleton<ISpeechToText>(sp => sp.GetRequiredService<UnconfiguredProviders>());
    builder.Services.AddSingleton<ITextToSpeech>(sp => sp.GetRequiredService<UnconfiguredProviders>());

}
builder.Services.AddHttpClient(GeminiClient, c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<IChatModel>(sp => new GeminiChat(sp.GetRequiredService<IHttpClientFactory>().CreateClient(GeminiClient),
    () => providerKeys.Gemini, sp.GetRequiredService<IOptions<OnCallOptions>>().Value));
builder.Services.AddSingleton<CallTools>();
builder.Services.AddSingleton<CallService>();
var app = builder.Build();

app.MapHealth("OnCall");
app.MapHealth("OnCall", path: "/api/oncall/health"); // ops-web reaches OnCall only under /api/oncall

app.Use(async (http, next) =>
{
    if (LocalOrigin.Refuse(http.Request))
    {
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync(LocalOrigin.Refused);
        return;
    }
    await next(http);
});

const int ListLimit = 200;
var api = app.MapGroup("/api/oncall");
GeminiSetup.Map(api);
RecordedCall.Map(api);
api.MapPost("/brief/{topic}", OperationsBrief.GenerateAsync);

// The demo button on a breakdown alert (spec 5): pages that stop now. Pressing it again on the same stop returns the same page.
api.MapPost("/pages", async (StartPage body, EscalationEngine engine, CancellationToken ct) =>
{
    var code = body.EquipmentCode?.Trim();
    if (string.IsNullOrEmpty(code) || code.Length > 64) return Results.BadRequest("설비 코드를 넣으세요. 예: COAT-A1");
    try
    {
        return await engine.StartAsync(code, ct) is { } pageId
            ? Results.Ok(new { pageId })
            : Results.Text($"설비 {code}는 지금 고장 정지 상태가 아닙니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status409Conflict);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
    {
        return Results.Text("MES 서버가 응답하지 않아 호출을 시작하지 못했습니다. 잠시 뒤 다시 누르세요.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status502BadGateway);
    }
});

api.MapGet("/pages", (PageStore store, CancellationToken ct) => store.SummariesAsync(ListLimit, ct));

api.MapGet("/pages/{id:long}", async (long id, PageStore store, CancellationToken ct) =>
    await store.DetailAsync(id, ct) is { } detail ? Results.Ok(detail) : Results.NotFound($"호출 {id}을(를) 찾지 못했습니다."));

// Anyone can acknowledge as anyone in the demo; the screen says so (spec D4).
api.MapPost("/pages/{id:long}/ack", async (long id, AckPage body, EscalationEngine engine, PageStore store, CancellationToken ct) =>
{
    if (!(await store.PeopleAsync(ct)).Any(p => p.PersonId == body.PersonId)) return Results.BadRequest($"사람 {body.PersonId}이(가) 당직 명단에 없습니다.");
    return await engine.AckAsync(id, body.PersonId, ct) switch
    {
        AckResult.Done => Results.Ok(),
        AckResult.NotFound => Results.NotFound($"호출 {id}을(를) 찾지 못했습니다."),
        _ => Results.Text($"호출 {id}은(는) 이미 닫혔습니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status409Conflict),
    };
});

// Ended AI calls at a glance, for the notice on opening the screens: the ones nobody has marked read (all=true: every ended call).
api.MapGet("/reviews", (bool? all, PageStore store, CancellationToken ct) => store.ReviewsAsync(all != true, ListLimit, ct));

// A person has read the call's summary. Anyone can, as in the rest of the demo (spec D4).
api.MapPost("/calls/{id:long}/review", async (long id, PageStore store, TimeProvider time, CancellationToken ct) =>
    await store.MarkReviewedAsync(id, time.GetUtcNow(), ct) switch
    {
        ReviewResult.Done => Results.Ok(),
        ReviewResult.NotFound => Results.NotFound($"통화 {id}을(를) 찾지 못했습니다."),
        _ => Results.Text($"통화 {id}은(는) 아직 끝나지 않아 확인할 수 없습니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status409Conflict),
    });

// How much Gemini was asked today (answers, translations) and in all: counts only, for the calls screen.
api.MapGet("/llm-usage", (PageStore store, TimeProvider time, IOptions<OnCallOptions> o, CancellationToken ct) =>
    store.LlmUsageAsync(o.Value.GeminiModel, time.GetUtcNow(), time.LocalTimeZone, ct));

api.MapGet("/people", (PageStore store, CancellationToken ct) => store.PeopleAsync(ct));

// Who answers first now, beside each machine (spec D11): rank 1 of every operation and equipment rule, the manager on shift, the last roster sync.
api.MapGet("/duty", async (PageStore store, TimeProvider time, CancellationToken ct) =>
{
    var now = time.GetUtcNow();
    return Coverage.Board(await store.CoverageAsync(ct), await store.StaffAsync(ct), await store.ShiftsAtAsync(now, ct), now, await store.RosterSyncedAsync(ct));
});

api.MapGet("/inbox/{personId}", (short personId, PageStore store, CancellationToken ct) => store.InboxAsync(personId, ListLimit, ct));

// The call demo (spec 6, D12): answer the ringing call, talk turn by turn (the page detects the end of each turn, D13), hang up. Audio is served from memory only, never stored (spec 7).
const string CallsNotConfigured = "통화 설정이 없습니다. ElevenLabs와 Gemini 키를 넣고 OnCall을 다시 시작하세요. 메신저 호출은 그대로 됩니다.";
const long MaxTurnAudioBytes = 10 * 1024 * 1024;

api.MapPost("/pages/{id:long}/calls", async (long id, CallProviderStatus providers, CallService calls, CancellationToken ct) =>
{
    if (!providers.Configured) return KoreanText(CallsNotConfigured, StatusCodes.Status503ServiceUnavailable);
    try
    {
        var start = await calls.StartAsync(id, ct);
        return Results.Ok(new CallStarted(start.CallId, start.Language, start.GreetingText));
    }
    catch (CallRefusedException e) { return KoreanText(e.Message, e.StatusCode); }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
    {
        return KoreanText("MES 서버가 응답하지 않아 통화를 시작하지 못했습니다. 잠시 뒤 다시 받으세요.", StatusCodes.Status502BadGateway);
    }
});

api.MapGet("/calls/{id:long}/filler/{n:int}", async (long id, int n, CallService calls) =>
    await calls.FillerAsync(id, n) is { } mp3 ? Results.File(mp3, "audio/mpeg") : KoreanText($"통화 {id}의 안내 음성 {n}이(가) 없습니다.", StatusCodes.Status404NotFound));
api.MapGet("/calls/{id:long}/audio/{n:int}", (long id, int n, CallService calls) =>
    calls.Audio(id, n) is { } mp3 ? Results.File(mp3, "audio/mpeg") : KoreanText($"통화 {id}의 {n}번 음성이 없습니다.", StatusCodes.Status404NotFound));

api.MapPost("/calls/{id:long}/turns", async (long id, HttpRequest request, CallProviderStatus providers, CallService calls, CancellationToken ct) =>
{
    if (!providers.Configured) return KoreanText(CallsNotConfigured, StatusCodes.Status503ServiceUnavailable);
    if (!request.HasFormContentType) return KoreanText("녹음은 multipart 의 audio 칸으로 보내세요.", StatusCodes.Status400BadRequest);
    var file = (await request.ReadFormAsync(ct)).Files["audio"];
    if (file is null || file.Length == 0) return KoreanText("녹음(audio)이 비어 있습니다.", StatusCodes.Status400BadRequest);
    if (file.Length > MaxTurnAudioBytes) return KoreanText("녹음이 너무 깁니다. 짧게 나눠 말하세요.", StatusCodes.Status413PayloadTooLarge);
    try
    {
        await using var audio = file.OpenReadStream();
        var turn = await calls.TurnAsync(id, audio, file.ContentType ?? "application/octet-stream", ct);
        return Results.Ok(new CallTurnResult(turn.TurnNo, turn.ReplyText, turn.Ended, turn.Outcome));
    }
    catch (CallRefusedException e) { return KoreanText(e.Message, e.StatusCode); }
});

api.MapPost("/calls/{id:long}/end", async (long id, CallService calls, CancellationToken ct) =>
{
    try
    {
        await calls.EndAsync(id, ct);
        return Results.Ok();
    }
    catch (CallRefusedException e) { return KoreanText(e.Message, e.StatusCode); }
});

api.MapPost("/calls/{id:long}/turns/{n:int}/translate", async (long id, int n, CallProviderStatus providers, CallService calls, CancellationToken ct) =>
{
    if (!providers.Configured) return KoreanText(CallsNotConfigured, StatusCodes.Status503ServiceUnavailable);
    try
    {
        return await calls.TranslateAsync(id, n, ct) is { } textKo
            ? Results.Ok(new { textKo })
            : KoreanText("번역하지 못했습니다. 잠시 뒤 다시 누르세요.", StatusCodes.Status502BadGateway);
    }
    catch (CallRefusedException e) { return KoreanText(e.Message, e.StatusCode); }
});

app.Run();

static IResult KoreanText(string text, int status) => Results.Text(text, "text/plain; charset=utf-8", statusCode: status);

/// <summary>Body of POST /api/oncall/pages.</summary>
sealed record StartPage(string? EquipmentCode);

/// <summary>Body of POST /api/oncall/pages/{id}/ack.</summary>
sealed record AckPage(short PersonId);

public partial class Program;

/// <summary>
/// Writes come only from pages served on this machine. A browser sends Origin with a cross-site POST, so a page on another site that targets the
/// local demo (answer, hang up, spend LLM quota) is refused; requests without Origin (curl, tests, server to server) are not browser pages.
/// </summary>
static class LocalOrigin
{
    public const string Refused = "다른 사이트에서 온 요청은 받지 않습니다.";

    public static bool Refuse(HttpRequest request) =>
        !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        && request.Headers.Origin.Count > 0
        && !(Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin) && origin.IsLoopback);
}
