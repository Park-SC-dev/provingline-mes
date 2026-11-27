using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Ops.Console;
using ProvingLine.Contracts;

// Host of the operator screens on 5181. The screens are the React build of src/ops-web (OpsConsole:WebDist, built by ./demo start).
// They call /api on this same origin and this host forwards those reads to Plant.Api, so the browser never talks to the API directly.
var builder = WebApplication.CreateBuilder(args);
builder.UseHostSettings("OpsConsole:Url", OpsConsoleOptions.LegacyNames);
builder.Services.AddCheckedOptions<OpsConsoleOptions>(OpsConsoleOptions.Section);
builder.Services.AddHttpClient("api", (sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<OpsConsoleOptions>>().Value.ApiUrl.TrimEnd('/'));
    c.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHttpClient("oncall", (sp, c) =>
{
    var o = sp.GetRequiredService<IOptions<OpsConsoleOptions>>().Value;
    c.BaseAddress = new Uri(o.OnCallUrl.TrimEnd('/'));
    c.Timeout = TimeSpan.FromSeconds(o.OnCallTimeoutSeconds); // a call turn: speech to text, up to four LLM replies (10 s each) and speech
});
var app = builder.Build();
// A relative folder is beside the binaries, wherever the host was started from.
var dist = Path.Combine(AppContext.BaseDirectory, app.Services.GetRequiredService<IOptions<OpsConsoleOptions>>().Value.WebDist);

app.MapHealth("Ops.Console");

// The on-call service is the one place the screens write (pages, acknowledgements, calls), so /api/oncall passes every method and its body (spec D4).
app.Map("/api/oncall/{**rest}", async (HttpContext http, IHttpClientFactory clients, string? rest) =>
{
    if (LocalOrigin.Refuse(http.Request)) return Results.Text(LocalOrigin.Refused, "text/plain; charset=utf-8", statusCode: StatusCodes.Status403Forbidden);
    using var request = new HttpRequestMessage(new HttpMethod(http.Request.Method), "/api/oncall/" + rest + http.Request.QueryString);
    if (http.Request.Headers["X-ProvingLine-Setup"] == "local")
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null || !System.Net.IPAddress.IsLoopback(ip)
            || !Uri.TryCreate("http://" + http.Request.Host.Value, UriKind.Absolute, out var host) || !host.IsLoopback)
            return Results.StatusCode(403);
        request.Headers.Add("X-ProvingLine-Setup", "local");
    }
    if (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count > 0)
    {
        request.Content = new StreamContent(http.Request.Body);
        if (http.Request.ContentType is { } contentType) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
    }
    try
    {
        using var answer = await clients.CreateClient("oncall").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted);
        // Status and body pass through as they are: OnCall's errors are already short Korean text for the screen.
        http.Response.StatusCode = (int)answer.StatusCode;
        if (answer.Content.Headers.ContentType is { } type) http.Response.ContentType = type.ToString();
        await answer.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
        return Results.Empty;
    }
    catch (HttpRequestException)
    {
        return Results.Text("AI 당직 호출 서버가 응답하지 않습니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status502BadGateway);
    }
    catch (TaskCanceledException) when (!http.RequestAborted.IsCancellationRequested)
    {
        // HttpClient's timeout, not the browser leaving: OnCall still finishes and logs the turn by itself.
        return Results.Text("호출 서버가 제시간에 답하지 않았습니다. 잠시 뒤 다시 시도하세요.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status504GatewayTimeout);
    }
});

// Read-only forwarding: the screens only read. Anything but GET is refused here rather than passed on.
app.Map("/api/{**rest}", async (HttpContext http, IHttpClientFactory clients, string? rest) =>
{
    if (!HttpMethods.IsGet(http.Request.Method)) return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
    try
    {
        using var answer = await clients.CreateClient("api").GetAsync("/api/" + rest + http.Request.QueryString, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted);
        var body = await answer.Content.ReadAsByteArrayAsync(http.RequestAborted);
        var type = answer.Content.Headers.ContentType?.ToString();
        // Errors from the API are short Korean text; they pass through with their status so the screen can say what happened.
        return answer.IsSuccessStatusCode
            ? Results.Bytes(body, type)
            : Results.Text(System.Text.Encoding.UTF8.GetString(body), type, statusCode: (int)answer.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Text("MES 서버가 응답하지 않습니다.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status502BadGateway);
    }
    catch (TaskCanceledException) when (!http.RequestAborted.IsCancellationRequested)
    {
        return Results.Text("MES 서버가 제시간에 답하지 않았습니다. 잠시 뒤 다시 시도하세요.", "text/plain; charset=utf-8", statusCode: StatusCodes.Status504GatewayTimeout);
    }
});

if (Directory.Exists(dist))
{
    var files = new PhysicalFileProvider(dist);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
    // Client-side routes (/lots/..., /trace?cell=...) all load the same page.
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = files });
}
else
{
    app.MapGet("/", () => Results.Text($"운영 화면 빌드가 없습니다({dist}). ./demo start 가 만듭니다. 개발 중에는 'cd src/ops-web && npm run dev' 로 5173을 쓰세요.", "text/plain; charset=utf-8", statusCode: 503));
}

app.Run();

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
