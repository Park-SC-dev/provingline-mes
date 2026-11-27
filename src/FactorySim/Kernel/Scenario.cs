using System.Security.Cryptography;
using System.Text.Json.Serialization;
using FactorySim.Line;
using FactorySim.Measure;

namespace FactorySim.Kernel;

/// <summary>
/// A run: the scenario's name (line1, line1-ci, stacker-only), the seed every stream comes from, the line configuration file, and where the run ends.
/// The state keeps the name and the configuration's hash only (ConfigHash); LinePath is worked out outside the state, from the name, so no absolute path is
/// stored (checkpoint.md section 4), and a restore under a changed file is refused. Trays caps the empty trays released (the M0 "units"); null releases on.
/// </summary>
public sealed record ScenarioConfig(string Name, long Seed, [property: JsonIgnore] string LinePath, long? UntilFactoryTs)
{
    public long? Trays { get; init; }

    /// <summary>SHA-256 of the configuration file, filled in by the line that loads it.</summary>
    public string? ConfigHash { get; init; }

    /// <summary>SHA-256 of the physics coefficients the run used (config/physics.v2.json, or a test's override), filled in by the line; null on a line without physics.</summary>
    public string? PhysicsConfigHash { get; init; }

    /// <summary>A test's physics coefficients instead of config/physics.v2.json (a worn die). Not stored: the state keeps its hash only, and a restore reads the file.</summary>
    [JsonIgnore] public FactorySim.Physics.PhysicsConfig? PhysicsOverride { get; init; }

    /// <summary>The scenario of this name, its file found beside the binaries or in the repository (LineConfig.PathFor).</summary>
    public static ScenarioConfig Named(string name, long seed, long? until = null, long? trays = null) =>
        new(name, seed, LineConfig.PathFor(name), until) { Trays = trays };

    /// <summary>What decides the run besides the seed: the name, the configuration, the end and the release cap.</summary>
    [JsonIgnore] public string Hash => Convert.ToHexStringLower(SHA256.HashData(Canonical.Bytes(new { Name, ConfigHash, PhysicsConfigHash, UntilFactoryTs, Trays })));

    /// <summary>
    /// checkpoint.md section 4 physics_hash: how values are drawn (the model versions) and with which coefficients (the physics file's hash). A line without
    /// physics (stacker-only) still names the file in force, so one identity covers every scenario of a build.
    /// </summary>
    [JsonIgnore] public string PhysicsHash => PhysicsHashOf(PhysicsConfigHash ?? FactorySim.Physics.PhysicsConfig.For(FactorySim.Physics.PhysicsConfig.DefaultFileName).Hash);

    public static string PhysicsHashOf(string physicsConfigHash) => Convert.ToHexStringLower(SHA256.HashData(Canonical.Bytes(new
    {
        Model = SimpleDistributionModel.Version, Physics = PhysicsMeasurementModel.Version, Coefficients = physicsConfigHash,
    })));

    /// <summary>
    /// This build's physics_hash for a scenario: the code's model versions and the physics file that scenario's line configuration selects
    /// (physics.file), or PhysicsConfig.DefaultFileName for a line without physics.
    /// </summary>
    public static string CodePhysicsHashFor(string scenario)
    {
        var file = LineConfig.Load(LineConfig.PathFor(scenario)).PhysicsFile ?? FactorySim.Physics.PhysicsConfig.DefaultFileName;
        return PhysicsHashOf(FactorySim.Physics.PhysicsConfig.For(file).Hash);
    }
}
