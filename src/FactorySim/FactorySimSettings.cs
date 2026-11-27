using System.ComponentModel.DataAnnotations;

namespace FactorySim;

/// <summary>
/// FactorySim section of appsettings.json, live mode. Scenario: config/{scenario}.json (stacker-only is the M0 one-stacker path). Seed [가정].
/// Speed: factory seconds per real second. OpcEquipment: empty serves every machine of the line, a code serves that one only.
/// AutoFeed 0 releases no tray. MaxUnits: the release stops after that many trays, 0 for no limit. Ledger: empty is Home/factorysim/ledger.jsonl.
/// Home also holds the certificates (pki) and the restore drop. Slmp:Port: the SLMP 3E server beside OPC UA, 0 (the default) for none.
/// Hsms:Port: the HSMS (SEMI E37) server beside OPC UA, 0 (the default) for none.
/// Curves:Root: the folder P15 writes its charge curves under, empty (the default) for none.
/// </summary>
public sealed class FactorySimSettings : IValidatableObject
{
    public const string Section = "FactorySim";

    [Required] public string Url { get; set; } = "";
    [Required] public string Scenario { get; set; } = "";
    [Required] public long? Seed { get; set; }
    [Required, Range(double.Epsilon, double.MaxValue)] public double? Speed { get; set; }
    [Required, Range(1, 65535)] public int? OpcPort { get; set; }
    public string? OpcEquipment { get; set; }
    [Required] public int? AutoFeed { get; set; }
    [Required, Range(0, long.MaxValue)] public long? MaxUnits { get; set; }
    public string? Ledger { get; set; }
    [Required] public string Home { get; set; } = "";
    [Required] public SlmpSettings Slmp { get; set; } = new();
    [Required] public HsmsSettings Hsms { get; set; } = new();
    public CurveSettings Curves { get; set; } = new();

    /// <summary>The nested sections are not checked by the data annotations of this class on their own.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext context) => Nested("Slmp", Slmp).Concat(Nested("Hsms", Hsms));

    static IEnumerable<ValidationResult> Nested(string name, object section)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(section, new ValidationContext(section), results, validateAllProperties: true);
        return results.Select(r => new ValidationResult($"{name}: {r.ErrorMessage}", r.MemberNames.Select(m => $"{name}.{m}")));
    }

    /// <summary>The flat names the scripts and tests set, mapped onto section keys (docs/configuration.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["FACTORYSIM_URL"] = "FactorySim:Url",
        ["VGF_SCENARIO"] = "FactorySim:Scenario",
        ["FACTORYSIM_SEED"] = "FactorySim:Seed",
        ["FACTORYSIM_SPEED"] = "FactorySim:Speed",
        ["FACTORYSIM_OPC_PORT"] = "FactorySim:OpcPort",
        ["FACTORYSIM_OPC_EQUIPMENT"] = "FactorySim:OpcEquipment",
        ["FACTORYSIM_AUTOFEED"] = "FactorySim:AutoFeed",
        ["FACTORYSIM_MAX_UNITS"] = "FactorySim:MaxUnits",
        ["FACTORYSIM_LEDGER"] = "FactorySim:Ledger",
        ["VGF_HOME"] = "FactorySim:Home",
    };
}

/// <summary>
/// FactorySim:Slmp. Port 0 serves no SLMP; the demo stays on OPC UA. SECURITY: SLMP has no authentication, so the server binds 127.0.0.1 only and must not be exposed.
/// </summary>
public sealed class SlmpSettings
{
    [Required, Range(0, 65535)] public int? Port { get; set; }
}

/// <summary>
/// FactorySim:Hsms. Port 0 serves no HSMS; the demo stays on OPC UA. Above 0 an HSMS (SEMI E37) server, the PLC image tunnel (not GEM), serves
/// the same machines on that port, device ID = the machine's place among the handshake machines, from 1. SECURITY: HSMS has no authentication, so the server
/// binds 127.0.0.1 only and must not be exposed.
/// </summary>
public sealed class HsmsSettings
{
    [Required, Range(0, 65535)] public int? Port { get; set; }
}

/// <summary>
/// FactorySim:Curves. Root empty (the default): no curve is written and P15 sends no Summary. Set (e.g. ~/vgf/curves; ~ is the home
/// folder): one gzip CSV per P15 cell under it, 2.6 to 3.0 KB each [exact, a 24-cell sample on 2026-11-20], about 392 MB over demo-busy's 20 days [E 계산 from
/// that sample's mean]; docs/configuration.md. Plant.Api's Curves:Root must name the same folder for the trace screen to show them. Nothing cleans the folder: ./demo reset leaves it, and a reset run writes the same names again.
/// </summary>
public sealed class CurveSettings
{
    public string Root { get; set; } = "";
}
