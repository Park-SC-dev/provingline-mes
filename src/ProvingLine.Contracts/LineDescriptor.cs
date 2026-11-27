using System.Text.Json;
using ProvingLine.Contracts.Plc;

namespace ProvingLine.Contracts;

/// <summary>Where the shared configuration files (config/line1.json and the other scenarios) are found, the same way for every program.</summary>
public static class ConfigFiles
{
    /// <summary>config/{fileName} beside the running binaries, else the first one found walking up from them (the repository during a build or a test). Null when there is none.</summary>
    public static string? Find(string fileName)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "config", fileName);
            if (File.Exists(p)) return p;
        }
        return null;
    }
}

/// <summary>One machine of config equipment[]: what the simulator, the Gateway and MES all read the same way. Map is set for a machine with a handshake only.</summary>
public sealed record LineEquipment(string Code, string Type, IReadOnlyList<int> Ops, PlcMap? Map)
{
    /// <summary>Tanks (P02) have no Track-in: P01's Track-out records the transfer. Everything else talks to MES through its PLC.</summary>
    public static bool IsHandshake(string type, IReadOnlyList<int> ops) => !(type == "batch" && ops.SequenceEqual([Op.Tank]));

    public bool HasHandshake => IsHandshake(Type, Ops);

    /// <summary>One equipment[] element. The map is the type's PLC map with this machine's own tag scales (PlcMap.ForConfig).</summary>
    public static LineEquipment From(JsonElement e)
    {
        var type = e.GetProperty("type").GetString()!;
        var ops = e.GetProperty("ops").EnumerateArray().Select(x => x.GetInt32()).ToList();
        return new LineEquipment(e.GetProperty("code").GetString()!, type, ops, IsHandshake(type, ops) ? PlcMap.ForConfig(e) : null);
    }
}

/// <summary>The equipment list of a line configuration file, in file order.</summary>
public sealed record LineDescriptor(IReadOnlyList<LineEquipment> Equipment)
{
    public static LineDescriptor Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return new LineDescriptor(doc.RootElement.GetProperty("equipment").EnumerateArray().Select(LineEquipment.From).ToList());
    }
}
