using System.Collections.Concurrent;

namespace OnCall.Calls;

/// <summary>
/// What one answered call keeps in memory: the conversation for the LLM, the greeting facts every turn may quote, and the audio of each AI turn
/// (spec 7: audio is served while the call is on screen and never stored). One turn runs at a time (<see cref="Gate"/>).
/// </summary>
public sealed class CallSession(CallContext context, string voiceId, string greeting, string alertJson, DateTimeOffset ringWall, int exchanges)
{
    readonly ConcurrentDictionary<int, byte[]> _audio = new();

    public CallContext Context { get; } = context;
    public string VoiceId { get; } = voiceId;
    /// <summary>The greeting as spoken, in the call's language.</summary>
    public string Greeting { get; } = greeting;
    /// <summary>The alert the greeting told of, as JSON with its elapsedSeconds: evidence for every turn (spec 6.3).</summary>
    public string AlertJson { get; } = alertJson;
    /// <summary>When the call rang (calls.started_wall); MaxCallSeconds counts from here, as the escalation engine does.</summary>
    public DateTimeOffset RingWall { get; } = ringWall;
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>Everything said so far, tool calls and results included, oldest first. Only the turn that holds <see cref="Gate"/> changes it.</summary>
    public List<ChatMessage> History { get; } = [];
    /// <summary>Person/AI exchanges so far (calls.turn_count). Exchange k is logged as turns 2k-1 (person) and 2k (AI).</summary>
    public int Exchanges { get; set; } = exchanges;
    public DateTimeOffset? EndedWall { get; set; }
    public bool Ended => EndedWall is not null;

    public void SetAudio(int turnNo, byte[] mp3) => _audio[turnNo] = mp3;

    /// <summary>The mp3 of an AI turn (0 is the greeting); null when there is none or speech synthesis failed.</summary>
    public byte[]? Audio(int turnNo) => _audio.TryGetValue(turnNo, out var a) && a.Length > 0 ? a : null;
}
