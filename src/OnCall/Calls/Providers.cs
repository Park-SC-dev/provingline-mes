using System.Text.Json;

namespace OnCall.Calls;

// The three outside services of a call (spec 6.1, 6.4). Real ElevenLabs and Gemini clients come in Task 7; tests use fakes.

/// <summary>Speech to text in the call's language (ElevenLabs Scribe). Returns an empty string when nothing was heard.</summary>
public interface ISpeechToText
{
    Task<string> TranscribeAsync(Stream audio, string contentType, string language, CancellationToken ct);
}

/// <summary>Text to speech: mp3 bytes. An empty <c>voiceId</c> means the provider's default voice for the language.</summary>
public interface ITextToSpeech
{
    Task<byte[]> SpeakAsync(string text, string language, string voiceId, CancellationToken ct);
}

/// <summary>The LLM (Gemini): one completion, which is either text or tool calls.</summary>
public interface IChatModel
{
    Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct);
}

public sealed record ChatRequest(string System, IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ToolSpec> Tools)
{
    public byte[]? RecordedMp3 { get; init; }
    /// <summary>More recordings after RecordedMp3, in order (the recorded call's log draft sends both person turns).</summary>
    public IReadOnlyList<byte[]> MoreMp3 { get; init; } = [];
    public int? MaxOutputTokens { get; init; }
}

/// <summary>One message of the conversation. Role is user (Text), model (Text or Call) or tool (Result).</summary>
public sealed record ChatMessage(string Role, string? Text, ToolCall? Call, ToolResult? Result)
{
    public static ChatMessage User(string text) => new("user", text, null, null);
    public static ChatMessage Model(string text) => new("model", text, null, null);
    public static ChatMessage ModelCall(ToolCall call) => new("model", null, call, null);
    public static ChatMessage Tool(ToolResult result) => new("tool", null, null, result);
}

/// <summary>Text, or the tools the model wants run before it answers.</summary>
public sealed record ChatReply(string? Text, IReadOnlyList<ToolCall> Calls);

/// <summary>A tool the model asked for. Signature is Gemini 3's thoughtSignature, sent back unchanged on this call (a missing one is a 400).</summary>
public sealed record ToolCall(string Name, JsonElement Args, string? Signature = null);

public sealed record ToolResult(string Name, string Json);

/// <summary>A tool offered to the model; ParametersSchema is the OpenAPI-style object schema of its arguments.</summary>
public sealed record ToolSpec(string Name, string Description, JsonElement ParametersSchema);

/// <summary>
/// Whether the speech and LLM keys are present. Without them the call routes answer 503 and paging works as before (messenger only).
/// Task 7 registers true together with the real providers.
/// </summary>
public sealed record CallProviderStatus(bool Configured);

/// <summary>Stands in for the three providers when the keys are missing; the routes check <see cref="CallProviderStatus"/> first, so it is never called.</summary>
public sealed class UnconfiguredProviders : ISpeechToText, ITextToSpeech, IChatModel
{
    public Task<string> TranscribeAsync(Stream audio, string contentType, string language, CancellationToken ct) => throw NotConfigured();
    public Task<byte[]> SpeakAsync(string text, string language, string voiceId, CancellationToken ct) => throw NotConfigured();
    public Task<ChatReply> CompleteAsync(ChatRequest request, CancellationToken ct) => throw NotConfigured();

    static InvalidOperationException NotConfigured() => new("Call providers are not configured (speech or LLM key missing).");
}
