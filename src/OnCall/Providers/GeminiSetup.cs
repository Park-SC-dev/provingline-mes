using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace OnCall.Providers;

public static class GeminiSetup
{
    public sealed record Input(string? Key);
    public static void Map(RouteGroupBuilder api)
    {
        var group = api.MapGroup("/gemini-setup");
        group.MapGet("", (ProviderKeys keys) => Results.Ok(new { configured = keys.Gemini is not null }));
        group.MapPost("", CheckAsync);
    }

    static async Task<IResult> CheckAsync(Input input, HttpContext context, ProviderKeys keys, IHttpClientFactory clients,
        IOptions<OnCallOptions> settings, CancellationToken ct)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null || !IPAddress.IsLoopback(ip) || !context.Request.Host.UriComponentIsLocal()
            || context.Request.Headers["X-ProvingLine-Setup"] != "local")
            return Results.StatusCode(403);
        var existing = keys.Gemini;
        if (existing is not null && !string.IsNullOrEmpty(input.Key)) return Results.Conflict();
        var key = existing ?? input.Key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 512 || key.Any(c => c < 33 || c > 126))
            return Results.BadRequest(new { error = "복사한 API 키를 확인하세요." });
        var model = settings.Value.GeminiModel;
        using var http = clients.CreateClient("gemini");
        using var message = new HttpRequestMessage(HttpMethod.Get, GeminiChat.BaseUrl + Uri.EscapeDataString(model));
        message.Headers.Add("x-goog-api-key", key);
        try
        {
            using var response = await http.SendAsync(message, ct);
            if (!response.IsSuccessStatusCode)
                return Results.Json(new { error = $"Google 모델 조회 실패 ({(int)response.StatusCode}). 키와 프로젝트의 모델 접근 권한을 확인하세요." }, statusCode: 400);
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("name", out var name) || name.GetString() != "models/" + model)
                return Results.Json(new { error = "설정한 모델을 확인할 수 없습니다." }, statusCode: 502);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        { return Results.Json(new { error = "Google에 연결할 수 없습니다. 다시 시도하세요." }, statusCode: 502); }
        if (existing is null)
        {
            try { keys.SaveFirstGeminiKey(key); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            { return Results.Conflict(new { error = "로컬 키 파일을 저장하지 못했습니다. 기존 설정과 폴더 권한을 확인하세요." }); }
        }
        return Results.Ok(new { configured = true, model });
    }

    static bool UriComponentIsLocal(this HostString host) =>
        Uri.TryCreate("http://" + host.Value, UriKind.Absolute, out var uri) && uri.IsLoopback;
}
