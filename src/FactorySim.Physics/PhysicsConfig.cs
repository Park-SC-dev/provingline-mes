using System.Security.Cryptography;
using System.Text.Json;

namespace FactorySim.Physics;

public sealed record DieConfig(double Burr0Um, double WearUmPerStroke);

public sealed record LoadingConfig(double NominalMgCm2, IReadOnlyList<double> BatchMeans, IReadOnlyList<double> BatchWeights, double RollSd, double CoilSd, double CellSd);

public sealed record CapacityConfig(double DesignAh, double NoiseAh, double LowFraction, double LowLossMin, double LowLossMax);

public sealed record StackConfig(double DeltaMeanUm, double DeltaSdUm, double SheetSdUm, double OverhangBaseUm);

public sealed record ShortConfig(double BurrK, double BurrS, double BurrKneeUm, double BurrPMax, double ParticleP, double R0MedianOhm, double R0LogSd,
    double TOnMedianH, double TOnLogSd, double TauMedianH, double TauLogSd, double ProgressiveBurr, double ProgressiveParticle);

public sealed record SelfDischargeConfig(double I25MeanMa, double LogSd, double DoublingC);

public sealed record OcvConfig(double SocTarget, double SocSd, double OcvAtTargetV, double DVdSocV, double NominalAh, double RelaxMv, double RelaxTauH,
    double TransientTauH, double KLotMeanMv, double KLotLogSd, double OverhangGain, double TempCoefMvPerC, double ReadNoiseMv);

public sealed record TempConfig(double RackMeanC, double RackSdC, double MeasureMeanC, double MeasureSdC);

public sealed record HipotConfig(double PBase, double PPerUm, double KneeUm, double TestVoltageV, double IrLimitMohm, double IrLogSd, double IrNoiseLog, double VoltageNoiseV);

public sealed record CapacityMeasure(double PerAh, double SdAh);

/// <summary>P01 slurry lab values (solids wt%, viscosity cP), entered at the mixer.</summary>
public sealed record SlurryConfig(double SolidMeanPct, double SolidSdPct, double ViscosityMeanCp, double ViscositySdCp);

/// <summary>P03 coater and its loading gauge: line speed, one-way scan time, roll length, profile spread, gauge noise, the NG band around nominal, pre-calender coat density.</summary>
public sealed record CoaterConfig(double LineSpeedMMin, double ScanS, double RollLengthM, double ProfileSdMgCm2, double GaugeSdMgCm2, double NgBandMgCm2, double CoatDensityPreGCm3);

/// <summary>P04 calender: the active material's true density, the coil porosity ε ~ N(mean, sd) (spec 3.1), line speed.</summary>
public sealed record CalenderConfig(double TrueDensityGCm3, double PorosityMean, double PorositySd, double LineSpeedMMin);

public sealed record SlitterConfig(double WidthMeanMm, double WidthSdMm);

/// <summary>P06 vacuum dryer: one Karl Fischer moisture per dry batch.</summary>
public sealed record DryerConfig(double MoistureMeanPpm, double MoistureSdPpm);

/// <summary>ACIR: the cell's true AC internal resistance, mean and spread over cells, and the meter's noise per reading, mΩ.</summary>
public sealed record AcirConfig(double MeanMohm, double SdMohm, double NoiseMohm);

/// <summary>Charger channels: the spread of a channel's fixed capacity bias, Ah.</summary>
public sealed record ChannelConfig(double SdAh);

/// <summary>
/// P15 formation step summary (P2 Task 4, spec 6.2): the end voltage's nominal and its volts per standard step of the charge, the charge's Ah per that step, the rack's
/// ambient, the temperature rise's mean and spread, the coulombic efficiency's mean and spread.
/// </summary>
public sealed record FormationConfig(double EndVNominalV, double EndVPerSdV, double ChargeSdAh, double AmbientC, double TempRiseMeanC, double TempRiseSdC,
    double CoulombicEffMean, double CoulombicEffSd);

/// <summary>
/// The P15 charge curve's shape (P2 Task 5, spec 6.2, physics.v2.json formationCurve): the CC current in C, the contact check's seconds, the CC share of the charge
/// (mean, spread), the CV cut-off current in C, the cell's DC resistance (mean, spread, mΩ), the cooling time constant in CV, and the recording rule (ΔV, ΔI, seconds).
/// </summary>
public sealed record FormationCurveConfig(double CRate, double ContactS, double CcShareMean, double CcShareSd, double CutoffC, double DcrMeanMohm, double DcrSdMohm,
    double TempTauS, double RecordDv, double RecordDi, double RecordS);

/// <summary>P09 slot 3, the stack's smallest corner overhang: the spread of each of the four corners about the stack's own overhang, µm.</summary>
public sealed record OverhangConfig(double CornerSdUm);

/// <summary>
/// Environment summaries (P2 Task 8, spec 6.5): the dry room's dew point (mean, spread per factory hour), the pre-aging (P13) and HT chamber (P16) temperatures
/// (mean, spread per tray), and the minimum and maximum's distance from the average, all °C.
/// </summary>
public sealed record EnvConfig(double DewMeanC, double DewSdC, double PreAgingMeanC, double PreAgingSdC, double ChamberMeanC, double ChamberSdC, double SpreadC);

/// <summary>P07 notcher: sheets (tabs) per coil and the CCD's NG probability per tab.</summary>
public sealed record NotcherConfig(int TabsPerCoil, double TabNgRate);

/// <summary>
/// config/physics.v2.json (a file per line, physics.file): every coefficient of the cell physics in one file (spec 9장). Hash is the SHA-256 of the file's bytes; a run records it, and a restore
/// under another file is refused (checkpoint physics_hash). Dies may override the wear of one die (a test's worn die), and that changes the hash too.
/// </summary>
public sealed record PhysicsConfig
{
    /// <summary>The file a line without a physics block is named after in physics_hash (stacker-only), and the one line1 and line1-ci select.</summary>
    public const string DefaultFileName = "physics.v2.json";

    public const string CurrentVersion = "physics.v2";

    public required string Version { get; init; }
    public required string Hash { get; init; }
    public required DieConfig Die { get; init; }
    public required IReadOnlyDictionary<string, DieConfig> DieOverrides { get; init; }
    public required LoadingConfig Loading { get; init; }
    public required CapacityConfig Capacity { get; init; }
    public required StackConfig Stack { get; init; }
    public required ShortConfig Short { get; init; }
    public required SelfDischargeConfig SelfDischarge { get; init; }
    public required OcvConfig Ocv { get; init; }
    public required TempConfig Temps { get; init; }
    public required HipotConfig Hipot { get; init; }
    public required double StackErrorNoiseUm { get; init; }
    public required IReadOnlyDictionary<int, CapacityMeasure> CapacityMeasures { get; init; }
    public required SlurryConfig Slurry { get; init; }
    public required CoaterConfig Coater { get; init; }
    public required CalenderConfig Calender { get; init; }
    public required SlitterConfig Slitter { get; init; }
    public required DryerConfig Dryer { get; init; }
    public required NotcherConfig Notcher { get; init; }
    public required AcirConfig Acir { get; init; }
    public required ChannelConfig Channel { get; init; }
    public required FormationConfig Formation { get; init; }
    public required FormationCurveConfig FormationCurve { get; init; }
    public required OverhangConfig Overhang { get; init; }
    public required EnvConfig Env { get; init; }

    /// <summary>The die's wear: its override, or the default.</summary>
    public DieConfig DieOf(string die) => DieOverrides.TryGetValue(die, out var d) ? d : Die;

    /// <summary>The file beside the binaries (config/), or in the repository found walking up from there.</summary>
    public static string PathOf(string fileName)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "config", fileName);
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException($"config/{fileName} 을 찾지 못했습니다(실행 파일 옆과 그 위 폴더를 봤습니다).");
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<PhysicsConfig>> Files = new(StringComparer.Ordinal);

    /// <summary>config/{fileName}, read once per file name.</summary>
    public static PhysicsConfig For(string fileName) => Files.GetOrAdd(fileName, n => new Lazy<PhysicsConfig>(() => Load(PathOf(n)))).Value;

    public static PhysicsConfig Load(string path) => Parse(File.ReadAllBytes(path), path);

    public static PhysicsConfig Parse(byte[] bytes, string what = "physics")
    {
        using var doc = JsonDocument.Parse(bytes);
        var r = doc.RootElement;
        var version = r.TryGetProperty("version", out var ver) ? ver.GetString() : null;
        if (version != CurrentVersion)
            throw new InvalidDataException($"{what}: 물리 계수 형식이 '{version ?? "없음"}' 입니다. 이 코드는 {CurrentVersion} 만 읽습니다. v1 계수로 만든 체크포인트는 그것을 만든 커밋을 체크아웃해서 복원하세요.");
        double D(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : throw new InvalidDataException($"{what}: '{name}' 숫자가 없습니다.");
        var die = r.GetProperty("die");
        var dieDefault = new DieConfig(D(die, "burr0Um"), D(die, "wearUmPerStroke"));
        var overrides = new SortedDictionary<string, DieConfig>(StringComparer.Ordinal);
        if (die.TryGetProperty("overrides", out var ov))
            foreach (var p in ov.EnumerateObject())
                overrides[p.Name] = new DieConfig(p.Value.TryGetProperty("burr0Um", out _) ? D(p.Value, "burr0Um") : dieDefault.Burr0Um,
                    p.Value.TryGetProperty("wearUmPerStroke", out _) ? D(p.Value, "wearUmPerStroke") : dieDefault.WearUmPerStroke);
        var l = r.GetProperty("loading");
        var loading = new LoadingConfig(D(l, "nominalMgCm2"), [.. l.GetProperty("batchMeans").EnumerateArray().Select(x => x.GetDouble())],
            [.. l.GetProperty("batchWeights").EnumerateArray().Select(x => x.GetDouble())], D(l, "rollSd"), D(l, "coilSd"), D(l, "cellSd"));
        if (loading.BatchMeans.Count != loading.BatchWeights.Count || Math.Abs(loading.BatchWeights.Sum() - 1) > 1e-9)
            throw new InvalidDataException($"{what}: loading.batchMeans 와 batchWeights 는 길이가 같고 비중 합이 1 이어야 합니다.");
        var c = r.GetProperty("capacity");
        var s = r.GetProperty("stack");
        var sh = r.GetProperty("short");
        var sd = r.GetProperty("selfDischarge");
        var o = r.GetProperty("ocv");
        var t = r.GetProperty("temps");
        var h = r.GetProperty("hipot");
        var m = r.GetProperty("measure");
        var sl = r.GetProperty("slurry");
        var co = r.GetProperty("coater");
        var ca = r.GetProperty("calender");
        var sp = r.GetProperty("slitter");
        var dr = r.GetProperty("dryer");
        var no = r.GetProperty("notcher");
        var ac = r.GetProperty("acir");
        var ch = r.GetProperty("channel");
        var fo = r.GetProperty("formation");
        var fc = r.GetProperty("formationCurve");
        var oh = r.GetProperty("overhang");
        var en = r.GetProperty("env");
        return new PhysicsConfig
        {
            Version = version,
            Hash = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Die = dieDefault,
            DieOverrides = overrides,
            Loading = loading,
            Capacity = new(D(c, "designAh"), D(c, "noiseAh"), D(c, "lowFraction"), D(c, "lowLossMin"), D(c, "lowLossMax")),
            Stack = new(D(s, "deltaMeanUm"), D(s, "deltaSdUm"), D(s, "sheetSdUm"), D(s, "overhangBaseUm")),
            Short = new(D(sh, "burrK"), D(sh, "burrS"), D(sh, "burrKneeUm"), D(sh, "burrPMax"), D(sh, "particleP"), D(sh, "r0MedianOhm"), D(sh, "r0LogSd"),
                D(sh, "tOnMedianH"), D(sh, "tOnLogSd"), D(sh, "tauMedianH"), D(sh, "tauLogSd"), D(sh, "progressiveBurr"), D(sh, "progressiveParticle")),
            SelfDischarge = new(D(sd, "i25MeanMa"), D(sd, "logSd"), D(sd, "doublingC")),
            Ocv = new(D(o, "socTarget"), D(o, "socSd"), D(o, "ocvAtTargetV"), D(o, "dVdSocV"), D(o, "nominalAh"), D(o, "relaxMv"), D(o, "relaxTauH"),
                D(o, "transientTauH"), D(o, "kLotMeanMv"), D(o, "kLotLogSd"), D(o, "overhangGain"), D(o, "tempCoefMvPerC"), D(o, "readNoiseMv")),
            Temps = new(D(t, "rackMeanC"), D(t, "rackSdC"), D(t, "measureMeanC"), D(t, "measureSdC")),
            Hipot = new(D(h, "pBase"), D(h, "pPerUm"), D(h, "kneeUm"), D(h, "testVoltageV"), D(h, "irLimitMohm"), D(h, "irLogSd"), D(h, "irNoiseLog"), D(h, "voltageNoiseV")),
            StackErrorNoiseUm = D(m, "stackErrorNoiseUm"),
            CapacityMeasures = m.GetProperty("capacity").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => new CapacityMeasure(D(p.Value, "perAh"), D(p.Value, "sdAh"))),
            Slurry = new(D(sl, "solidMeanPct"), D(sl, "solidSdPct"), D(sl, "viscosityMeanCp"), D(sl, "viscositySdCp")),
            Coater = new(D(co, "lineSpeedMMin"), D(co, "scanS"), D(co, "rollLengthM"), D(co, "profileSdMgCm2"), D(co, "gaugeSdMgCm2"), D(co, "ngBandMgCm2"), D(co, "coatDensityPreGCm3")),
            Calender = new(D(ca, "trueDensityGCm3"), D(ca, "porosityMean"), D(ca, "porositySd"), D(ca, "lineSpeedMMin")),
            Slitter = new(D(sp, "widthMeanMm"), D(sp, "widthSdMm")),
            Dryer = new(D(dr, "moistureMeanPpm"), D(dr, "moistureSdPpm")),
            Notcher = new((int)D(no, "tabsPerCoil"), D(no, "tabNgRate")),
            Acir = new(D(ac, "meanMohm"), D(ac, "sdMohm"), D(ac, "noiseMohm")),
            Channel = new(D(ch, "sdAh")),
            Formation = new(D(fo, "endVNominalV"), D(fo, "endVPerSdV"), D(fo, "chargeSdAh"), D(fo, "ambientC"), D(fo, "tempRiseMeanC"), D(fo, "tempRiseSdC"),
                D(fo, "coulombicEffMean"), D(fo, "coulombicEffSd")),
            FormationCurve = new(D(fc, "cRate"), D(fc, "contactS"), D(fc, "ccShareMean"), D(fc, "ccShareSd"), D(fc, "cutoffC"), D(fc, "dcrMeanMohm"), D(fc, "dcrSdMohm"),
                D(fc, "tempTauS"), D(fc, "recordDv"), D(fc, "recordDi"), D(fc, "recordS")),
            Overhang = new(D(oh, "cornerSdUm")),
            Env = new(D(en, "dewMeanC"), D(en, "dewSdC"), D(en, "preAgingMeanC"), D(en, "preAgingSdC"), D(en, "chamberMeanC"), D(en, "chamberSdC"), D(en, "spreadC")),
        };
    }

    /// <summary>This configuration with one die's wear replaced (a test's worn die). The hash changes with it, so a run made with it is told apart.</summary>
    public PhysicsConfig WithDie(string die, DieConfig wear)
    {
        var o = new SortedDictionary<string, DieConfig>(DieOverrides.ToDictionary(), StringComparer.Ordinal) { [die] = wear };
        var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Hash + "|" + string.Join(";", o.Select(x => $"{x.Key}={x.Value.Burr0Um:R},{x.Value.WearUmPerStroke:R}")))));
        return this with { DieOverrides = o, Hash = hash };
    }
}
