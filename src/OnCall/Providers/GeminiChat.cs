using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OnCall.Calls;

namespace OnCall.Providers;

/// <summary>
/// Gemini generateContent (spec 6.4). Mapping follows the v1beta REST shape: systemInstruction, contents (user/model; tool results are
/// functionResponse parts of a user turn) and tools[0].functionDeclarations. The shape follows the public docs (checked 2026-11-18 via Context7) and has not yet been run
/// against the live API. Gemini 3 models need each functionCall's thoughtSignature returned (see <see cref="CallPart"/>).
/// </summary>
public sealed class GeminiChat(HttpClient http, Func<string?> getKey, OnCallOptions options) : IChatModel
{
    public GeminiChat(HttpClient http, string apiKey, OnCallOptions options) : this(http, () => apiKey, options) { }

    public const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta/models/";

    public async Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{Uri.EscapeDataString(options.GeminiModel)}:generateContent");
        message.Headers.Add("x-goog-api-key", getKey() ?? throw new InvalidOperationException("Gemini 미연결"));
        message.Content = JsonContent.Create(BuildBody(request));
        using var answer = await http.SendAsync(message, ct);
        if (!answer.IsSuccessStatusCode) throw new HttpRequestException($"Gemini answered {(int)answer.StatusCode}.", null, answer.StatusCode);
        using var json = await JsonDocument.ParseAsync(await answer.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return ParseReply(json.RootElement);
    }

    /// <summary>The request body. Adjacent messages of one role are merged: Gemini wants the results of parallel calls in one user turn.</summary>
    public static JsonObject BuildBody(ChatRequest request)
    {
        var contents = new JsonArray();
        string? lastRole = null;
        foreach (var m in request.Messages)
        {
            var role = m.Role == "model" ? "model" : "user";
            var part = m switch
            {
                { Call: { } call } => CallPart(call),
                { Result: { } result } => new JsonObject { ["functionResponse"] = new JsonObject { ["name"] = result.Name, ["response"] = ResponseObject(result.Json) } },
                _ => new JsonObject { ["text"] = m.Text ?? "" },
            };
            if (role == lastRole) ((JsonArray)contents[^1]!["parts"]!).Add(part);
            else contents.Add(new JsonObject { ["role"] = role, ["parts"] = new JsonArray(part) });
            lastRole = role;
        }
        foreach (var recording in (request.RecordedMp3 is { } first ? [first] : Array.Empty<byte[]>()).Concat(request.MoreMp3))
        {
            var parts = contents[^1]!["parts"]!.AsArray();
            parts.Add(new JsonObject { ["inlineData"] = new JsonObject
                { ["mimeType"] = "audio/mpeg", ["data"] = Convert.ToBase64String(recording) } });
        }
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = request.System }) },
            ["contents"] = contents,
        };
        if (request.MaxOutputTokens is { } limit) body["generationConfig"] = new JsonObject { ["maxOutputTokens"] = limit };
        if (request.Tools.Count > 0)
        {
            var declarations = new JsonArray();
            foreach (var t in request.Tools)
                declarations.Add(new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.ParametersSchema.GetRawText()) });
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
        }
        return body;
    }

    /// <summary>A functionCall part, with the thoughtSignature it arrived with (Gemini 3 checks it on every call of the current turn).</summary>
    static JsonObject CallPart(ToolCall call)
    {
        var part = new JsonObject { ["functionCall"] = new JsonObject { ["name"] = call.Name, ["args"] = JsonNode.Parse(call.Args.GetRawText()) } };
        if (call.Signature is { } signature) part["thoughtSignature"] = signature;
        return part;
    }

    /// <summary>Gemini wants the response of a function as an object; a tool result that is a bare value is wrapped as {"result": value}.</summary>
    static JsonNode ResponseObject(string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { node = JsonValue.Create(json); }
        return node is JsonObject obj ? obj : new JsonObject { ["result"] = node };
    }

    /// <summary>Text parts become the reply text; functionCall parts become the tool calls. A reply with calls carries no text.</summary>
    public static ChatReply ParseReply(JsonElement root)
    {
        var text = new StringBuilder();
        var calls = new List<ToolCall>();
        if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0
            && candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("functionCall", out var call))
                {
                    var args = call.TryGetProperty("args", out var a) ? a.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                    var signature = part.TryGetProperty("thoughtSignature", out var sig) && sig.ValueKind == JsonValueKind.String ? sig.GetString() : null;
                    calls.Add(new ToolCall(call.GetProperty("name").GetString() ?? "", args, signature));
                }
                else if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                         && !(part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
                    text.Append(t.GetString());
            }
        }
        return calls.Count > 0 ? new ChatReply(null, calls) : new ChatReply(text.Length > 0 ? text.ToString() : null, calls);
    }
}
