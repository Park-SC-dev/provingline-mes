using System.ComponentModel.DataAnnotations;

namespace Ops.Console;

/// <summary>OpsConsole section: where the screens are served, the Plant.Api they read from, the OnCall service they page through, and the folder of the React build (relative to the binaries or absolute).</summary>
public sealed class OpsConsoleOptions
{
    public const string Section = "OpsConsole";

    [Required] public string Url { get; set; } = "";
    [Required] public string ApiUrl { get; set; } = "";
    [Required] public string OnCallUrl { get; set; } = "";
    [Required] public string WebDist { get; set; } = "";
    /// <summary>How long a forwarded /api/oncall request may take. One call turn is speech to text, up to four LLM replies and speech.</summary>
    [Range(1, 600)] public int OnCallTimeoutSeconds { get; set; } = 120;

    /// <summary>The flat names the scripts and tests set, mapped onto section keys (docs/configuration.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["OPS_CONSOLE_URL"] = "OpsConsole:Url",
        ["PLANT_API_URL"] = "OpsConsole:ApiUrl",
        ["ONCALL_URL"] = "OpsConsole:OnCallUrl",
        ["OPS_WEB_DIST"] = "OpsConsole:WebDist",
    };
}
