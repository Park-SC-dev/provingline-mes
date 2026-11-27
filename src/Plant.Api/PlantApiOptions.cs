using System.ComponentModel.DataAnnotations;

namespace Plant.Api;

/// <summary>PlantApi section: where the API listens.</summary>
public sealed class PlantApiOptions
{
    public const string Section = "PlantApi";

    [Required] public string Url { get; set; } = "";

    /// <summary>The flat names the scripts and tests set, mapped onto section keys (docs/configuration.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PLANT_API_URL"] = "PlantApi:Url",
        ["INVARIANT_WATCH_S"] = "InvariantWatch:IntervalSeconds",
    };
}

/// <summary>ConnectionStrings section: Plant is the role the MES rules write with (vgf_app), Readonly the one the operations screens read with (vgf_readonly).</summary>
public sealed class PlantConnections
{
    public const string Section = "ConnectionStrings";

    [Required] public string Plant { get; set; } = "";
    [Required] public string Readonly { get; set; } = "";
}

/// <summary>Line section: Config names a line file other than config/line1.json; empty reads that one.</summary>
public sealed class LineOptions
{
    public const string Section = "Line";

    public string? Config { get; set; }
}
