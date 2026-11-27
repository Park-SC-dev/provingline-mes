using System.ComponentModel.DataAnnotations;

namespace OnCall;

/// <summary>OnCall section (docs/configuration.md). Waits are wall-clock seconds; DemoMode swaps in the short demo waits.</summary>
public sealed class OnCallOptions
{
    public const string Section = "OnCall";

    [Required] public string Url { get; set; } = "";
    /// <summary>Plant.Api, the only source of MES data.</summary>
    [Required] public string ApiUrl { get; set; } = "";

    [Range(1, 86_400)] public int AckWaitSeconds { get; set; }
    [Range(1, 86_400)] public int NextRankWaitSeconds { get; set; }
    [Range(1, 86_400)] public int DemoAckWaitSeconds { get; set; }
    [Range(1, 86_400)] public int DemoNextRankWaitSeconds { get; set; }
    /// <summary>How long a call rings before it counts as unanswered; once answered, MaxCallSeconds applies instead.</summary>
    [Range(1, 3_600)] public int RingSeconds { get; set; }
    [Range(1, 3_600)] public int DemoRingSeconds { get; set; }
    [Range(1, 3_600)] public int PollSeconds { get; set; }
    /// <summary>The roster export (spec D10): absolute, or relative to the binaries like config/*.json. Read every RosterSyncSeconds.</summary>
    [Required] public string RosterFile { get; set; } = "";
    [Range(1, 86_400)] public int RosterSyncSeconds { get; set; }
    /// <summary>Pages every new breakdown alert by itself. Off in the demo, whose stopped data would page at every start (spec D2).</summary>
    public bool AutoDetect { get; set; }
    public bool DemoMode { get; set; }

    [Range(1, 100)] public int MaxTurns { get; set; }
    [Range(1, 3_600)] public int MaxCallSeconds { get; set; }
    [Range(1, 120)] public int LlmTimeoutSeconds { get; set; }

    [Required] public string GeminiModel { get; set; } = "";
    [Required] public string SttModel { get; set; } = "";
    public Dictionary<string, string> TtsModelByLanguage { get; set; } = new(StringComparer.Ordinal);
    /// <summary>The voice a person without a voice of their own speaks with, per language (people.voice_id empty). Filled by scripts/oncall-fillers.sh.</summary>
    public Dictionary<string, string> DefaultVoiceByLanguage { get; set; } = new(StringComparer.Ordinal);
    /// <summary>When set, every messenger message is also posted here (one way).</summary>
    public string? SlackWebhookUrl { get; set; }

    public TimeSpan AckWait => TimeSpan.FromSeconds(DemoMode ? DemoAckWaitSeconds : AckWaitSeconds);
    public TimeSpan NextRankWait => TimeSpan.FromSeconds(DemoMode ? DemoNextRankWaitSeconds : NextRankWaitSeconds);
    public TimeSpan Ring => TimeSpan.FromSeconds(DemoMode ? DemoRingSeconds : RingSeconds);
    public TimeSpan MaxCall => TimeSpan.FromSeconds(MaxCallSeconds);

    /// <summary>The flat names the scripts and tests set, mapped onto section keys (docs/configuration.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ONCALL_URL"] = "OnCall:Url",
        ["ONCALL_API_URL"] = "OnCall:ApiUrl",
        ["ONCALL_AUTO_DETECT"] = "OnCall:AutoDetect",
        ["ONCALL_DEMO"] = "OnCall:DemoMode",
    };
}

/// <summary>ConnectionStrings section: OnCall connects as vgf_oncall, which can write only the oncall schema.</summary>
public sealed class OnCallConnections
{
    public const string Section = "ConnectionStrings";

    [Required] public string OnCall { get; set; } = "";
}
