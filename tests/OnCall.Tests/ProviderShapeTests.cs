using System.Net;
using System.Text;
using System.Text.Json;
using OnCall.Calls;
using OnCall.Providers;

namespace OnCall.Tests;

/// <summary>The request and reply shapes of the real providers, against a fake HTTP handler: no network, no keys.</summary>
public class ProviderShapeTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request, body));
            return answer(request, body);
        }
    }

    static OnCallOptions Options() => new()
    {
        GeminiModel = "gemini-test",
        SttModel = "scribe_v2",
        TtsModelByLanguage = new() { ["ko"] = "eleven_v4", ["en"] = "eleven_v4", ["hu"] = "eleven_v4" },
        DefaultVoiceByLanguage = new() { ["ko"] = "voice-ko-default", ["en"] = "voice-en-default", ["hu"] = "voice-hu-default" },
    };

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void Web_registration_is_available_immediately_and_survives_restart()
    {
        var home = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var keys = ProviderKeys.Load(_ => null, home);
            keys.SaveFirstGeminiKey("sample-local-test");
            Assert.Equal("sample-local-test", keys.Gemini);
            Assert.Equal(keys.Gemini, ProviderKeys.Load(_ => null, home).Gemini);
            Assert.Throws<InvalidOperationException>(() => keys.SaveFirstGeminiKey("replacement"));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(home, ".config", "provingline", "gemini.env")));
        }
        finally { Directory.Delete(home, true); }
    }

    [Fact]
    public async Task Tts_sends_model_id_and_key_header()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        var speech = new ElevenLabsSpeech(new HttpClient(handler), "test-key", Options());

        var mp3 = await speech.SpeakAsync("안녕하세요", "ko", "voice-own", Ct);

        Assert.Equal([1, 2, 3], mp3);
        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal("https://api.elevenlabs.io/v1/text-to-speech/voice-own", request.RequestUri!.ToString());
        Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("xi-api-key")));
        using var json = JsonDocument.Parse(body);
        Assert.Equal("eleven_v4", json.RootElement.GetProperty("model_id").GetString());
        Assert.Equal("안녕하세요", json.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Tts_with_empty_voice_uses_the_default_voice_of_the_language()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) });
        var speech = new ElevenLabsSpeech(new HttpClient(handler), "k", Options());

        await speech.SpeakAsync("Jó napot", "hu", "", Ct);

        Assert.EndsWith("/v1/text-to-speech/voice-hu-default", handler.Seen[0].Request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Stt_sends_model_language_and_audio_and_returns_the_text()
    {
        var handler = new FakeHandler((_, _) => Json("""{"text":" A COAT-A1 áll. ","language_code":"hu"}"""));
        var speech = new ElevenLabsSpeech(new HttpClient(handler), "test-key", Options());

        var text = await speech.TranscribeAsync(new MemoryStream([5, 6, 7]), "audio/webm;codecs=opus", "hu", Ct);

        Assert.Equal("A COAT-A1 áll.", text);
        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal("https://api.elevenlabs.io/v1/speech-to-text", request.RequestUri!.ToString());
        Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("xi-api-key")));
        Assert.Contains("scribe_v2", body);
        Assert.Contains("name=language_code", body);
        Assert.Contains("hu", body);
    }

    [Fact]
    public async Task Tts_error_message_has_the_status_but_not_the_key()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad key secret-value") });
        var speech = new ElevenLabsSpeech(new HttpClient(handler), "secret-value", Options());

        var e = await Assert.ThrowsAsync<HttpRequestException>(() => speech.SpeakAsync("x", "en", "v", Ct));

        Assert.Contains("401", e.Message);
        Assert.DoesNotContain("secret-value", e.Message);
    }

    [Fact]
    public async Task Gemini_function_call_maps_to_ToolCall()
    {
        var handler = new FakeHandler((_, _) => Json("""
            {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"get_operation","args":{"op_code":"P06"}}}]}}]}
            """));
        var chat = new GeminiChat(new HttpClient(handler), "test-key", Options());
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"op_code":{"type":"string"}}}""").RootElement;

        var reply = await chat.CompleteAsync(new ChatRequest("system", [ChatMessage.User("P06 상태는?")], [new ToolSpec("get_operation", "공정 조회", schema)]), Ct);

        var call = Assert.Single(reply.Calls);
        Assert.Equal("get_operation", call.Name);
        Assert.Equal("P06", call.Args.GetProperty("op_code").GetString());
        Assert.Null(reply.Text);

        var (request, body) = Assert.Single(handler.Seen);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-test:generateContent", request.RequestUri!.ToString());
        Assert.Equal("test-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
        using var json = JsonDocument.Parse(body);
        Assert.Equal("system", json.RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("user", json.RootElement.GetProperty("contents")[0].GetProperty("role").GetString());
        var declaration = json.RootElement.GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
        Assert.Equal("get_operation", declaration.GetProperty("name").GetString());
        Assert.Equal("string", declaration.GetProperty("parameters").GetProperty("properties").GetProperty("op_code").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Gemini_text_reply_and_tool_history_shape()
    {
        var handler = new FakeHandler((_, _) => Json("""{"candidates":[{"content":{"parts":[{"text":"P06은 "},{"text":"가동 중입니다."}]}}]}"""));
        var chat = new GeminiChat(new HttpClient(handler), "k", Options());
        var args = JsonDocument.Parse("""{"op_code":"P06"}""").RootElement;
        var messages = new[]
        {
            ChatMessage.User("P06?"),
            ChatMessage.ModelCall(new ToolCall("get_operation", args)),
            ChatMessage.ModelCall(new ToolCall("get_operation", args)),
            ChatMessage.Tool(new ToolResult("get_operation", """{"state":"run"}""")),
            ChatMessage.Tool(new ToolResult("get_operation", "[1,2]")),
        };

        var reply = await chat.CompleteAsync(new ChatRequest("s", messages, []), Ct);

        Assert.Equal("P06은 가동 중입니다.", reply.Text);
        Assert.Empty(reply.Calls);
        using var json = JsonDocument.Parse(handler.Seen[0].Body);
        Assert.False(json.RootElement.TryGetProperty("tools", out _));
        var contents = json.RootElement.GetProperty("contents");
        Assert.Equal(3, contents.GetArrayLength());
        Assert.Equal("model", contents[1].GetProperty("role").GetString());
        Assert.Equal(2, contents[1].GetProperty("parts").GetArrayLength());
        Assert.Equal("P06", contents[1].GetProperty("parts")[0].GetProperty("functionCall").GetProperty("args").GetProperty("op_code").GetString());
        Assert.Equal("user", contents[2].GetProperty("role").GetString());
        Assert.Equal("run", contents[2].GetProperty("parts")[0].GetProperty("functionResponse").GetProperty("response").GetProperty("state").GetString());
        Assert.Equal(2, contents[2].GetProperty("parts")[1].GetProperty("functionResponse").GetProperty("response").GetProperty("result").GetArrayLength());
    }

    // Gemini 3 rejects (400) a history whose functionCall part lost the thoughtSignature it came with (ai.google.dev, thought signatures).
    [Fact]
    public async Task Gemini_thought_signature_goes_back_on_the_call_it_came_with()
    {
        var replies = new Queue<string>([
            """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"get_operation","args":{"op_code":"P06"}},"thoughtSignature":"SIG-1"},{"functionCall":{"name":"get_line_alerts","args":{}}}]}}]}""",
            """{"candidates":[{"content":{"parts":[{"text":"가동 중입니다."}]}}]}""",
        ]);
        var handler = new FakeHandler((_, _) => Json(replies.Dequeue()));
        var chat = new GeminiChat(new HttpClient(handler), "k", Options());

        var first = await chat.CompleteAsync(new ChatRequest("s", [ChatMessage.User("P06?")], []), Ct);

        Assert.Equal("SIG-1", first.Calls[0].Signature);
        Assert.Null(first.Calls[1].Signature);
        var history = new List<ChatMessage> { ChatMessage.User("P06?") };
        history.AddRange(first.Calls.Select(ChatMessage.ModelCall));
        history.Add(ChatMessage.Tool(new ToolResult("get_operation", """{"state":"run"}""")));
        history.Add(ChatMessage.Tool(new ToolResult("get_line_alerts", "[]")));
        await chat.CompleteAsync(new ChatRequest("s", history, []), Ct);

        using var json = JsonDocument.Parse(handler.Seen[1].Body);
        var parts = json.RootElement.GetProperty("contents")[1].GetProperty("parts");
        Assert.Equal("SIG-1", parts[0].GetProperty("thoughtSignature").GetString());
        Assert.False(parts[1].TryGetProperty("thoughtSignature", out _));
    }

    [Fact]
    public void Keys_absent_means_not_configured()
    {
        var home = Path.Combine(Path.GetTempPath(), $"oncall-keys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        try
        {
            Assert.False(ProviderKeys.Load(_ => null, home).CallsConfigured);
            // One key is not enough: a call needs speech and the LLM.
            Assert.False(ProviderKeys.Load(n => n == ProviderKeys.ElevenLabsVariable ? "e" : null, home).CallsConfigured);
            Assert.True(ProviderKeys.Load(n => n == ProviderKeys.ElevenLabsVariable ? "e" : n == ProviderKeys.GeminiVariable ? "g" : null, home).CallsConfigured);
        }
        finally { Directory.Delete(home, true); }
    }

    [Fact]
    public void Keys_fall_back_to_the_key_files_and_strip_quotes()
    {
        var home = Path.Combine(Path.GetTempPath(), $"oncall-keys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, ".config", "elevenlabs"));
        Directory.CreateDirectory(Path.Combine(home, ".config", "gemini"));
        File.WriteAllText(Path.Combine(home, ".config", "elevenlabs", ".env"), "# comment\nOTHER=x\nELEVENLABS_API_KEY=\"file-el\"\n");
        File.WriteAllText(Path.Combine(home, ".config", "gemini", ".env"), "GEMINI_API_KEY=file-gem\n");
        try
        {
            var keys = ProviderKeys.Load(_ => null, home);
            Assert.Equal("file-el", keys.ElevenLabs);
            Assert.Equal("file-gem", keys.Gemini);
            Assert.True(keys.CallsConfigured);
            // The environment wins over the file.
            Assert.Equal("env-el", ProviderKeys.Load(n => n == ProviderKeys.ElevenLabsVariable ? "env-el" : null, home).ElevenLabs);
        }
        finally { Directory.Delete(home, true); }
    }
}
