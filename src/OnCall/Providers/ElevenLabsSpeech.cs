using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using OnCall.Calls;

namespace OnCall.Providers;

/// <summary>ElevenLabs speech to text (Scribe) and text to speech (spec 6.1, D7). The key goes in the xi-api-key header only.</summary>
public sealed class ElevenLabsSpeech(HttpClient http, string apiKey, OnCallOptions options) : ISpeechToText, ITextToSpeech
{
    public const string BaseUrl = "https://api.elevenlabs.io";

    public async Task<string> TranscribeAsync(Stream audio, string contentType, string language, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(options.SttModel), "model_id");
        form.Add(new StringContent(language), "language_code");
        var file = new StreamContent(audio);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var parsed) ? parsed : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", "turn" + ExtensionOf(contentType));
        using var request = Request(HttpMethod.Post, "/v1/speech-to-text");
        request.Content = form;
        using var answer = await http.SendAsync(request, ct);
        await EnsureAsync(answer, "speech to text", ct);
        using var json = await JsonDocument.ParseAsync(await answer.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return json.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()!.Trim() : "";
    }

    public async Task<byte[]> SpeakAsync(string text, string language, string voiceId, CancellationToken ct)
    {
        if (!options.TtsModelByLanguage.TryGetValue(language, out var model))
            throw new InvalidOperationException($"OnCall:TtsModelByLanguage has no model for '{language}'.");
        // The caller passes "" for a person without a voice of their own: that person gets the language's default voice.
        if (string.IsNullOrWhiteSpace(voiceId) && !options.DefaultVoiceByLanguage.TryGetValue(language, out voiceId!))
            throw new InvalidOperationException($"OnCall:DefaultVoiceByLanguage has no voice for '{language}'.");
        using var request = Request(HttpMethod.Post, $"/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}");
        request.Content = JsonContent.Create(new { text, model_id = model });
        using var answer = await http.SendAsync(request, ct);
        await EnsureAsync(answer, "text to speech", ct);
        return await answer.Content.ReadAsByteArrayAsync(ct);
    }

    HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("xi-api-key", apiKey);
        return request;
    }

    // Status only: the body of an error can echo the request, so it is not copied into the message.
    static Task EnsureAsync(HttpResponseMessage answer, string what, CancellationToken ct) =>
        answer.IsSuccessStatusCode ? Task.CompletedTask : throw new HttpRequestException($"ElevenLabs {what} answered {(int)answer.StatusCode}.", null, answer.StatusCode);

    static string ExtensionOf(string contentType) => contentType.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "audio/webm" => ".webm",
        "audio/ogg" => ".ogg",
        "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ".m4a",
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
        _ => ".bin",
    };
}
