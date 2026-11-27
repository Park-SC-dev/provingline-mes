using System.ComponentModel.DataAnnotations;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;
using ProvingLine.Contracts.Secs;

namespace Eap.Gateway;

/// <summary>
/// Gateway section of appsettings.json. Home holds the spool (gateway/spool.db) and the certificates (pki); Scenario names the line configuration
/// config/{scenario}.json the machine maps come from; Equipment is a comma separated list, empty for every handshake machine of that configuration.
/// </summary>
public sealed class GatewaySettings
{
    public const string Section = "Gateway";

    [Required] public string StatusUrl { get; set; } = "";
    [Required] public string ApiUrl { get; set; } = "";
    [Required] public string OpcUrl { get; set; } = "";
    public string? Equipment { get; set; }
    [Required] public string Scenario { get; set; } = "";
    [Required] public string Home { get; set; } = "";
    /// <summary>OpcUa (the demo), Slmp or Hsms. With Slmp or Hsms, OpcUrl is not used.</summary>
    [Required] public PlcTransportKind? Transport { get; set; }
    /// <summary>host:port of the SLMP server. SLMP has no authentication: a server on this machine only. Needed only with Transport Slmp (From checks it).
    /// The shipped appsettings.json sets DefaultSlmpEndpoint; with Transport Slmp a blanked value is refused, never replaced by the default (carry note C22).</summary>
    public string? SlmpEndpoint { get; set; }
    /// <summary>host:port of the HSMS (SEMI E37) server. HSMS has no authentication: a server on this machine only. Needed only with Transport Hsms (From checks it).
    /// The same rule as SlmpEndpoint: the shipped appsettings.json sets DefaultHsmsEndpoint; with Transport Hsms a blanked value is refused (carry note C22).</summary>
    public string? HsmsEndpoint { get; set; }

    /// <summary>The flat names the scripts and tests set, mapped onto section keys (docs/configuration.md).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GATEWAY_STATUS_URL"] = "Gateway:StatusUrl",
        ["GATEWAY_API_URL"] = "Gateway:ApiUrl",
        ["GATEWAY_OPC_URL"] = "Gateway:OpcUrl",
        ["GATEWAY_EQUIPMENT"] = "Gateway:Equipment",
        ["VGF_SCENARIO"] = "Gateway:Scenario",
        ["VGF_HOME"] = "Gateway:Home",
    };
}

/// <summary>
/// Everything that differs between the demo and a test: GatewaySettings resolved (From), or built by hand in a test.
/// ReadPeriod: the slow read that runs even if no change notification ever arrives.
/// Maps: each machine's PLC map with its tag scales (PlcMap.ForConfig), the same map FactorySim writes with. A machine not in the configuration is read on the
/// stacker-only map (StackerV1) only when a test builds the options by hand; From refuses such a code. Without an equipment list every handshake machine of the configuration is read.
/// </summary>
public sealed record GatewayOptions(string StatusUrl, string ApiUrl, string OpcUrl, IReadOnlyList<string> Equipment, string SpoolPath, string PkiRoot)
{
    public const string DefaultSlmpEndpoint = "127.0.0.1:48510"; // [가정]
    public const string DefaultHsmsEndpoint = "127.0.0.1:48610"; // [가정]

    /// <summary>How the machines are reached. The handshake is the same over all three (HandshakeE2ETests.Same_cycle_over_each_transport).</summary>
    public PlcTransportKind Transport { get; init; } = PlcTransportKind.OpcUa;
    public string SlmpEndpoint { get; init; } = DefaultSlmpEndpoint;
    /// <summary>Machine code to SLMP station number (1~120). From settings: the configuration's handshake machines in file order, from 1 (Slmp.StationsInOrder) [가정].</summary>
    public IReadOnlyDictionary<string, byte> SlmpStations { get; init; } = new Dictionary<string, byte>();
    public string HsmsEndpoint { get; init; } = DefaultHsmsEndpoint;
    /// <summary>Machine code to HSMS device ID (= session ID). From settings: the configuration's handshake machines in file order, from 1 (Hsms.DeviceIdsInOrder) [가정].</summary>
    public IReadOnlyDictionary<string, ushort> HsmsDeviceIds { get; init; } = new Dictionary<string, ushort>();

    public IReadOnlyDictionary<string, PlcMap> Maps { get; init; } = new Dictionary<string, PlcMap>();

    public PlcMap MapOf(string code) => Maps.TryGetValue(code, out var m) ? m : PlcMap.StackerV1;

    public TimeSpan ReadPeriod { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);
    public ForwarderOptions Forwarding { get; init; } = ForwarderOptions.Default;

    public static GatewayOptions From(GatewaySettings settings)
    {
        var home = HostSettings.ExpandHome(settings.Home);
        var scenario = settings.Scenario;
        var line = HandshakeEquipmentFromConfig(scenario);
        var listed = settings.Equipment is { Length: > 0 } l
            ? l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
        // Without GATEWAY_EQUIPMENT every machine with a handshake in config/{scenario}.json is read. No configuration file: the M0 default, one stacker.
        var equipment = listed ?? (line is { Count: > 0 } ? line.Keys.ToArray() : ["STK-01"]);
        // A code the configuration does not know would be read on the M0 stacker map and fail in ways that look like a machine fault. Refuse it here.
        if (line is { Count: > 0 } && equipment.Where(c => !line.ContainsKey(c)).ToArray() is { Length: > 0 } unknown)
            throw new InvalidOperationException($"설비 {string.Join(", ", unknown)} 는 config/{scenario}.json 의 handshake 설비가 아닙니다. GATEWAY_EQUIPMENT 를 고치거나 비우세요(비우면 설정의 설비 전부).");
        var transport = settings.Transport ?? PlcTransportKind.OpcUa;
        // The SLMP endpoint matters only over SLMP; an OPC UA Gateway starts with it empty.
        if (transport == PlcTransportKind.Slmp && string.IsNullOrWhiteSpace(settings.SlmpEndpoint))
            throw new InvalidOperationException("Gateway:Transport 가 Slmp 이면 Gateway:SlmpEndpoint(host:port)가 필요합니다.");
        if (transport == PlcTransportKind.Hsms && string.IsNullOrWhiteSpace(settings.HsmsEndpoint))
            throw new InvalidOperationException("Gateway:Transport 가 Hsms 이면 Gateway:HsmsEndpoint(host:port)가 필요합니다.");
        return new GatewayOptions(settings.StatusUrl, settings.ApiUrl, settings.OpcUrl, equipment,
            Path.Combine(home, "gateway", "spool.db"),
            Path.Combine(home, "pki"))
        {
            Maps = equipment.Where(c => line?.ContainsKey(c) == true).ToDictionary(c => c, c => line![c], StringComparer.Ordinal),
            Transport = transport,
            SlmpEndpoint = string.IsNullOrWhiteSpace(settings.SlmpEndpoint) ? DefaultSlmpEndpoint : settings.SlmpEndpoint,
            // Numbered over the whole configuration, not the listed machines, so that FactorySim (which numbers the same file) agrees.
            SlmpStations = Slmp.StationsInOrder(line is { Count: > 0 } ? line.Keys : equipment),
            HsmsEndpoint = string.IsNullOrWhiteSpace(settings.HsmsEndpoint) ? DefaultHsmsEndpoint : settings.HsmsEndpoint,
            HsmsDeviceIds = Hsms.DeviceIdsInOrder(line is { Count: > 0 } ? line.Keys : equipment),
        };
    }

    /// <summary>The maps of the listed machines that config/{scenario}.json has (beside the binaries or above them). A missing file gives no maps.</summary>
    public static IReadOnlyDictionary<string, PlcMap> MapsFromConfig(string scenario, IReadOnlyCollection<string> equipment) =>
        (HandshakeEquipmentFromConfig(scenario) ?? new()).Where(kv => equipment.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    /// <summary>Every machine of config/{scenario}.json that has a handshake, in file order, with its own map (tag scales included). Null if there is no such file.</summary>
    public static Dictionary<string, PlcMap>? HandshakeEquipmentFromConfig(string scenario) =>
        ConfigFiles.Find(scenario + ".json") is { } path
            ? LineDescriptor.Load(path).Equipment.Where(e => e.HasHandshake).ToDictionary(e => e.Code, e => e.Map!, StringComparer.Ordinal)
            : null;
}
