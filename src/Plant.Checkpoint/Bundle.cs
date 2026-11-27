using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FactorySim.Equipment;
using FactorySim.Kernel;
using Plant.Migrator;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Plant.Checkpoint;

/// <summary>A save or a restore that stopped on purpose. The message says what was wrong and what to do. Nothing was changed by the check that threw it.</summary>
public sealed class CheckpointRefusedException(string message) : Exception(message);

/// <summary>checkpoint.md section 4, in the order they are written.</summary>
public static class BundleFiles
{
    public const string Manifest = "manifest.json", Dump = "postgres.dump", State = "factorysim.state.json.gz", Ledger = "ledger.jsonl.gz", Spool = "gateway.sqlite", Config = "config.json";
    /// <summary>The event lines of checkpoint.md section 6, kept to find the first line that differs and to go on hashing after a restore.</summary>
    public const string Lines = "events.lines.gz";
    public const string Truth = "truth.jsonl.gz";

    /// <summary>A bundle without any of these is refused. Truth is not here: nothing makes cell truth before M2, and the manifest says so instead of carrying an empty file.</summary>
    public static readonly string[] Required = [Dump, State, Ledger, Spool, Config, Lines];
}

public sealed record FileEntry(string Sha256, long Bytes);

/// <summary>Cells is null, not 0: M0 has no cells to count.</summary>
public sealed record Counts(long? Cells, long Txn, long Events);

/// <summary>Its presence means the save finished. Written last, after every size and hash is known. Absent names the bundle files the spec lists that do not exist yet, with the reason.</summary>
public sealed record Manifest(int Format, string Name, long FactoryTs, string CreatedInMode, SortedDictionary<string, FileEntry> Files, SortedDictionary<string, string> Absent, Counts Counts, string EventHash);

/// <summary>checkpoint.md section 4. MasterDataVersion and CostProfileHash are null until there is a version table and a cost profile: an invented value would pass a comparison it should not.</summary>
public sealed record ConfigFile(string GitCommit, string SchemaVersion, int? MasterDataVersion, string Scenario, string ScenarioHash, long Seed,
    string EquipmentConfigHash, string PhysicsHash, string? CostProfileHash, string DotnetVersion);

/// <summary>What the running code is. A restore compares a bundle against this.</summary>
public sealed record CheckpointIdentity(string GitCommit, string SchemaVersion, string PhysicsHash, string EquipmentConfigHash, string DotnetVersion)
{
    public static CheckpointIdentity Current(string migrationsDir, string gitCommit, string scenario) =>
        new(gitCommit, MigrationRunner.DirectoryHash(migrationsDir), ScenarioConfig.CodePhysicsHashFor(scenario), CurrentEquipmentConfigHash(), System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);

    /// <summary>
    /// The PLC maps of the five equipment types (and the stacker-only map) and the machine's default times: what a stored PLC image and machine state only make
    /// sense with. Which machines a line has and their tag scales are in the scenario's configuration hash (ScenarioConfig.ConfigHash, checked by FactoryLine.FromState).
    /// </summary>
    public static string CurrentEquipmentConfigHash() => Convert.ToHexStringLower(SHA256.HashData(Canonical.Bytes(new
    {
        Maps = new[] { PlcMap.StackerV1, PlcMap.Roll, PlcMap.Batch, PlcMap.Tray, PlcMap.Crane }.Select(m => new { m.Name, m.Entries }),
        ProcessTicks = HandshakeOptions.Default.ProcessTime.Ticks,
    })));
}

public static partial class CheckpointName
{
    /// <summary>The name goes into a path and a database name, so only this. checkpoint.md uses names like snapshot-a.</summary>
    public static void Check(string name)
    {
        if (!Allowed().IsMatch(name))
            throw new CheckpointRefusedException($"체크포인트 이름 '{name}' 을 쓸 수 없습니다. 영문 소문자, 숫자, '-' 로 40자 안에서 지으세요. 예: snapshot-a");
    }

    public static string Directory(string root, string name) => Path.Combine(root, name);

    /// <summary>Carries the dump's hash, so a cache left by an older checkpoint of the same name can never be taken for this one.</summary>
    public static string Template(string name, string dumpSha256) => $"vgf_ckpt_{name.Replace('-', '_')}_{dumpSha256[..8]}";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex Allowed();
}

public static class BundleJson
{
    static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions ReadOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static byte[] Write<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(JsonDocument.Parse(Canonical.Bytes(value)).RootElement, WriteOptions);

    public static T Read<T>(string path) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), ReadOptions) ?? throw new JsonException("빈 파일"); }
        catch (JsonException e) { throw new CheckpointRefusedException($"{Path.GetFileName(path)} 을 읽지 못했습니다({e.Message}). 체크포인트를 다시 만드세요."); }
    }

    /// <summary>The state of a bundle on disk, for a check that needs only what it counted.</summary>
    public static FactoryState ReadState(string dir) => StateSerializer.Unpack(File.ReadAllBytes(Path.Combine(dir, BundleFiles.State)));

    public static FileEntry Entry(string path)
    {
        using var f = File.OpenRead(path);
        return new FileEntry(Convert.ToHexStringLower(SHA256.HashData(f)), new FileInfo(path).Length);
    }
}
