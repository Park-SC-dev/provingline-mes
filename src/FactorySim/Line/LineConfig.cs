using System.Security.Cryptography;
using System.Text.Json;
using FactorySim.Measure;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace FactorySim.Line;

/// <summary>One machine of config equipment[]. Map is its type's PLC map with its own tag scales (PlcMap.ForConfig), the one map its memory is written with.</summary>
public sealed record EquipmentConfig(string Code, string Type, IReadOnlyList<int> Ops, int Slots, string? Pole, PlcMap? Map)
{
    /// <summary>Tanks (P02) have no Track-in (J30): the rule of LineEquipment, which the Gateway reads too.</summary>
    public bool Handshake => LineEquipment.IsHandshake(Type, Ops);
}

/// <summary>A material of config materialLots[]: lots ML-{code}-{nn} (db/seed/line1.sql), lotQty in the material's own unit per lot, perCell per cell.</summary>
public sealed record MaterialConfig(string Code, double PerCell, double LotQty, int Lots)
{
    /// <summary>The seed's lot code: two digits below 100, the plain number from 100 on (line1.sql: lpad would cut 100 to '10').</summary>
    public string LotCode(int n) => Supply.LotCode(Code, n);
}

/// <summary>
/// A recipe of config recipes[]: the version the line's machines hold for an operation and RecipeChecksum.Of its parameters, FactorySim's copy of
/// mdm.recipes / mdm.recipe_parameters (SeedTests.Line_recipes_match_seed keeps the two the same). Every machine of the operation reports it at Track-in.
/// </summary>
public sealed record HeldRecipe(int Version, ushort Checksum);

/// <summary>
/// One injected material defect of config defects[] (the demo's one root cause, a [가정] scenario, not a measured fact): every stack whose separator came
/// (wholly or partly) from lot Lot gets a particle (micro) short with probability ParticleShortP instead of physics short.particleP. separator_pinhole is the
/// only kind: pinholes and conductive foreign particles in one separator roll, which the incoming check (thickness, air permeability, tensile on a sample)
/// does not see and the dry-stack Hi-pot passes, and which show a week and more later as an OCV2 self-discharge NG. No random draw is added (the stack's own
/// u_p decides, spec 9장), so a line without defects runs exactly as before.
/// </summary>
public sealed record MaterialDefect(string Kind, string Material, string Lot, double ParticleShortP)
{
    public const string SeparatorPinhole = "separator_pinhole";
}

/// <summary>A wait window of config routeWaits[]: the Track-in of Op is checked against the Track-out of WaitFromOp (process-units chapter 5).</summary>
public sealed record RouteWait(int Op, int WaitFromOp, int MinS, int? MaxS);

/// <summary>
/// The release of empty trays (P08 input) and slurry batches (P01 input). Line 1: a tray every TrayIntervalS, a batch per pole every BatchIntervalS
/// (process-units chapter 2: 254 s and 31,765 s [계산]). The M0 stacker path draws a gap between TrayGapMinS and TrayGapMaxS instead [가정].
/// SeededLots: the tray lots already exist (stacker-only: LOT-DEMO-n on T-n); otherwise P08 makes a new lot on an empty tray (J18).
/// </summary>
public sealed record ReleaseConfig(int? TrayIntervalS, int? TrayGapMinS, int? TrayGapMaxS, int? BatchIntervalS, string TrayPrefix, int TrayDigits, int TrayCount, bool SeededLots)
{
    public string Tray(long n) => TrayPrefix + n.ToString("D" + TrayDigits);
}

/// <summary>
/// config events{} (Line/Events), every value [가정]: shift slow-down factor and window, breakdowns (MtbfS null: none), repair, PM and die change times,
/// the first-article burr range. A configuration without it (the M0 stacker path) has no realism events and waits out PM_DUE and TOOL_LIMIT as before events existed.
/// </summary>
public sealed record EventsConfig(double ShiftSlowFactor, int ShiftSlowWindowS, long? MtbfS, int MttrS, int PmS, int ToolChangeS, double BurrMinUm, double BurrMaxUm);

/// <summary>
/// config/line1.json (or line1-ci.json, stacker-only.json) as FactorySim reads it. The same file Gateway, Plant.Api and the seed tests read; FactorySim never reads
/// MES tables (Global Constraints), so everything it needs to know about the line is here or in what MES answers. Hash covers the file's bytes: a restore under
/// another file is refused (checkpoint.md section 4).
/// </summary>
public sealed class LineConfig
{
    /// <summary>Cells one slurry batch, one mother roll, feeds [계산: NewLots.SlurryBatchKg comment, about 3,000 cells per batch].</summary>
    public const int CellsPerBatch = NewLots.MotherRollM;

    /// <summary>Rolls of one pole a vacuum dryer dries together (process-units chapter 2, P06: 16 [가정]).</summary>
    public const int DryBatchRolls = 16;

    /// <summary>
    /// Which material each operation declares, by pole (C cathode, A anode, null both). P01 traces the cathode's actives, binder, conductive carbon and solvent
    /// (NCM, PVDF, CB, NMP; WMS plan D5, so CB and NMP stock moves) and the anode's active and binder (GRAPHITE, CMC). [가정] The six PLC input slots (J36) hold
    /// them because one cathode batch (3,000 cells) touches NCM in two or three lots and each of PVDF, CB, NMP in exactly one: their lot sizes are whole
    /// multiples of one batch's use (config materialLotsNote). P03 traces the foil. P08, P10, P11, P12 declare their BOM material (db/seed/line1.sql mdm.boms).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (int Op, string? Pole)> MaterialUse = new Dictionary<string, (int, string?)>(StringComparer.Ordinal)
    {
        ["NCM"] = (1, "C"), ["PVDF"] = (1, "C"), ["CB"] = (1, "C"), ["NMP"] = (1, "C"), ["GRAPHITE"] = (1, "A"), ["CMC"] = (1, "A"),
        ["AL-FOIL"] = (3, "C"), ["CU-FOIL"] = (3, "A"),
        ["SEPARATOR"] = (8, null), ["TAB"] = (10, null), ["POUCH-FILM"] = (11, null), ["ELECTROLYTE"] = (12, null),
    };

    /// <summary>PLC input slots of one Track-out (EquipmentRecord InputCodes: ASCII 20 chars x 6, J36). One P01 batch or P03 roll cannot declare more lots than this.</summary>
    public const int PlcInputSlots = 6;

    /// <summary>
    /// The most lots one P01 batch or P03 roll can touch at the configured lot sizes, per operation and pole, worst case, and which of them do not fit the PLC's six input slots
    ///. A material with batch use U and lot size L touches ceil(U / L) lots when batches line up with lots (L is a whole multiple of U, or U of L), and one
    /// more when they straddle. Empty: everything fits. Load throws when it is not, so a config tweak fails at start with a clear message instead of halting a lockstep run later.
    /// </summary>
    public static IReadOnlyList<string> InputLotMisfits(IReadOnlyList<MaterialConfig> materials, int cells = CellsPerBatch)
    {
        var problems = new List<string>();
        foreach (var op in new[] { 1, 3 })
            foreach (var pole in new[] { "C", "A" })
            {
                var parts = new List<(string Code, int Lots)>();
                foreach (var m in materials)
                {
                    if (!MaterialUse.TryGetValue(m.Code, out var use) || use.Op != op || (use.Pole is not null && use.Pole != pole) || m.LotQty <= 0) continue;
                    var u = Math.Round(m.PerCell * cells, 3);
                    if (u <= 0) continue;
                    double hi = Math.Max(u, m.LotQty), lo = Math.Min(u, m.LotQty), ratio = hi / lo;
                    var aligned = Math.Abs(ratio - Math.Round(ratio)) < 1e-9;
                    parts.Add((m.Code, (int)Math.Ceiling(u / m.LotQty - 1e-9) + (aligned ? 0 : 1)));
                }
                var total = parts.Sum(x => x.Lots);
                if (total > PlcInputSlots)
                    problems.Add($"P{op:00} {(pole == "C" ? "양극" : "음극")} 한 배치({cells}셀)가 최대 {total}개 lot 을 건드릴 수 있습니다({string.Join(", ", parts.Select(x => $"{x.Code} {x.Lots}"))}). PLC 입력칸은 {PlcInputSlots}칸입니다.");
            }
        return problems;
    }

    LineConfig() { }

    public required string Scenario { get; init; }
    public required string Hash { get; init; }
    public required string Path { get; init; }
    public required ReleaseConfig Release { get; init; }
    public required IReadOnlyDictionary<int, int> ProcessSeconds { get; init; }
    /// <summary>± spread drawn per unit (equipment stream). Line 1 has none [가정]; the M0 stacker path keeps its 120 ± 6 s.</summary>
    public required IReadOnlyDictionary<int, int> ProcessSpreadS { get; init; }
    public required IReadOnlyList<RouteWait> RouteWaits { get; init; }
    /// <summary>Code order.</summary>
    public required IReadOnlyList<EquipmentConfig> Equipment { get; init; }
    public required IReadOnlyList<MeasureSpec> Measure { get; init; }
    public required IReadOnlyList<MaterialConfig> Materials { get; init; }
    /// <summary>notcher → the die mounted at the start (config tools[].mounted).</summary>
    public required IReadOnlyDictionary<string, string> MountedTools { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlySet<string>> CraneServes { get; init; }
    /// <summary>Coils that exist before the run, by pole, in the order they were made (stacker-only: the seed's COIL-{pole}-n). Line 1 makes its own at P07.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> CoilStock { get; init; }
    /// <summary>J29: the lockstep kernel calls IMesClock.TickAsync this often (factory seconds). 0: never (the M0 stacker path has no wait windows).</summary>
    public required int MesTickS { get; init; }
    /// <summary>The supplier trucks and the incoming-inspection lab (config supply, WMS plan D1-D3); null: no trucks (line1-ci, stacker-only).</summary>
    public required SupplyConfig? Supply { get; init; }
    /// <summary>The operations of the route, in order: every operation some equipment is qualified for (line 1: P01..P25; stacker-only: P08).</summary>
    public required IReadOnlyList<int> Route { get; init; }
    /// <summary>Realism events (Line/Events), null when the configuration has none.</summary>
    public required EventsConfig? Events { get; init; }
    /// <summary>config shiftStartClock as seconds after midnight (07:00 when absent, J23).</summary>
    public required int ShiftStartClockS { get; init; }
    /// <summary>Equipment type → its alarm codes, in file order (config alarms[]).</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Alarms { get; init; }
    /// <summary>Notcher → all its dies in file order, the mounted one first on line 1 (config tools[]): a die change takes the next one.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Tools { get; init; }

    /// <summary>Operation → the recipe its machines hold (config recipes[]). Empty when the file has none (stacker-only: its map carries no recipe).</summary>
    public required IReadOnlyDictionary<int, HeldRecipe> Recipes { get; init; }

    /// <summary>Each die's strokes at the start (config tools[].initialStrokes, the same numbers as db/seed eqp.tools.strokes_used).</summary>
    public required IReadOnlyDictionary<string, long> InitialStrokes { get; init; }

    /// <summary>
    /// The cell physics (FactorySim.Physics) is on for this line: physics hours per factory hour. 1 on line 1; 100 on line1-ci, whose long waits are divided by 100
    /// [가정, J38], so the physics sees about the real intervals (OCV1 → OCV2 about 168 h). Null (stacker-only): measured values stay SimpleDistributionModel's.
    /// </summary>
    public double? PhysicsTimeScale { get; init; }

    /// <summary>Injected material defects (config defects[]); empty when the file has none (line1-ci, stacker-only). Only on a line with the physics on.</summary>
    public required IReadOnlyList<MaterialDefect> Defects { get; init; }

    /// <summary>The physics file under config/ this line selects (physics.file, e.g. physics.v2.json). Null exactly when PhysicsTimeScale is null (no physics block).</summary>
    public string? PhysicsFile { get; init; }

    public EquipmentConfig Machine(string code) => Equipment.FirstOrDefault(e => e.Code == code)
        ?? throw new InvalidOperationException($"설비 {code} 가 설정 {Path} 에 없습니다.");

    /// <summary>The operation after op on the route, or null at the end. P02 has no Track-in: P01's next is P03 (the tank wait is the P03 window).</summary>
    public int? NextOp(int op)
    {
        var i = IndexOf(op);
        for (var k = i + 1; k < Route.Count; k++)
            if (Route[k] != 2) return Route[k];
        return null;
    }

    int IndexOf(int op)
    {
        for (var i = 0; i < Route.Count; i++) if (Route[i] == op) return i;
        throw new InvalidOperationException($"P{op:00} 는 경로에 없습니다({Path}).");
    }

    public RouteWait? WaitFor(int op) => RouteWaits.FirstOrDefault(w => w.Op == op);

    /// <summary>The machines qualified for op, in code order.</summary>
    public IEnumerable<EquipmentConfig> MachinesFor(int op) => Equipment.Where(e => e.Ops.Contains(op));

    public int Seconds(int op) => ProcessSeconds.TryGetValue(op, out var s) ? s
        : throw new InvalidOperationException($"P{op:00} 의 공정 시간이 설정 processSeconds 에 없습니다({Path}).");

    /// <summary>The distribution of op's cell value (slot 0).</summary>
    public MeasureSpec? MeasureOf(int op) => Measure.FirstOrDefault(m => m.Op == op && m.Slot == 0);

    /// <summary>config/{scenario}.json beside the binaries or above them (the repository during a build or a test), the way Plant.Mes finds config/line1.json.</summary>
    public static string PathFor(string scenario)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(scenario, "^[a-z0-9][a-z0-9-]{0,39}$"))
            throw new ArgumentException($"시나리오 이름 '{scenario}' 을(를) 쓸 수 없습니다. line1, line1-ci, stacker-only 중 하나입니다.", nameof(scenario));
        return ConfigFiles.Find(scenario + ".json") ?? throw new FileNotFoundException($"config/{scenario}.json 을 찾지 못했습니다. 실행 파일 옆 config 폴더에 두거나 저장소 안에서 실행하세요.");
    }

    public static string HashOf(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>
    /// config defects[], checked here so a typo fails at start: the kind is separator_pinhole, the lot is a SEPARATOR lot code as the seed and the trucks write
    /// it (ML-SEPARATOR-nn), a truck lot passes the incoming inspection (IqcResult: a lot the lab rejects never reaches the line, so the defect would never
    /// show), a lot past the seed needs trucks, the probability is in [0, 1], a lot appears once, and the line has the physics on.
    /// </summary>
    static IReadOnlyList<MaterialDefect> ReadDefects(JsonElement root, string path, IReadOnlyList<MaterialConfig> materials, SupplyConfig? supply, bool physics)
    {
        if (!root.TryGetProperty("defects", out var df) || df.ValueKind == JsonValueKind.Null) return [];
        if (df.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"{path}: defects 는 배열입니다.");
        const string material = "SEPARATOR";
        var list = new List<MaterialDefect>();
        foreach (var d in df.EnumerateArray())
        {
            var kind = d.TryGetProperty("kind", out var k) ? k.GetString() : null;
            if (kind != MaterialDefect.SeparatorPinhole)
                throw new InvalidDataException($"{path}: defects 의 kind '{kind ?? "없음"}' 은 모릅니다. 지금은 {MaterialDefect.SeparatorPinhole} 만 있습니다.");
            if (!physics) throw new InvalidDataException($"{path}: defects 는 셀 물리(physics 블록)가 켜진 라인에서만 씁니다.");
            var m = materials.FirstOrDefault(x => x.Code == material) ?? throw new InvalidDataException($"{path}: defects 가 {material} 을 말하지만 materialLots 에 없습니다.");
            var lot = d.TryGetProperty("lot", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "";
            var match = System.Text.RegularExpressions.Regex.Match(lot, $"^ML-{material}-([0-9]{{2,6}})$");
            var n = match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            if (n <= 0 || ProvingLine.Contracts.Supply.LotCode(material, n) != lot)
                throw new InvalidDataException($"{path}: defects 의 lot '{lot}' 은 {material} lot 코드가 아닙니다(예: {ProvingLine.Contracts.Supply.LotCode(material, 8)}).");
            if (n > m.Lots && supply is null)
                throw new InvalidDataException($"{path}: defects 의 lot {lot} 은 시드 재고({m.Lots} lot) 밖인데 이 라인에는 공급 트럭(supply)이 없어 들어오지 않습니다.");
            if (n > m.Lots && supply is not null && !IqcResult.Of(lot, supply.IqcFailPerMille).Passed)
                throw new InvalidDataException($"{path}: defects 의 lot {lot} 은 입고 검사에서 불합격하는 lot 이라 라인에 들어가지 않습니다. 다른 lot 을 고르세요.");
            var p = d.TryGetProperty("particleShortP", out var pp) && pp.ValueKind == JsonValueKind.Number ? pp.GetDouble() : double.NaN;
            if (p is not (>= 0 and <= 1)) throw new InvalidDataException($"{path}: defects 의 particleShortP 는 0~1 사이 숫자입니다(lot {lot}).");
            if (list.Any(x => x.Lot == lot)) throw new InvalidDataException($"{path}: defects 에 lot {lot} 이 두 번 있습니다.");
            list.Add(new MaterialDefect(kind, material, lot, p));
        }
        return list;
    }

    public static LineConfig Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        static int? Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        var release = root.GetProperty("release");
        var trays = root.TryGetProperty("trays", out var t) ? t : default;
        var rel = new ReleaseConfig(Int(release, "trayIntervalS"), Int(release, "trayGapMinS"), Int(release, "trayGapMaxS"), Int(release, "batchIntervalS"),
            trays.ValueKind == JsonValueKind.Object ? trays.GetProperty("prefix").GetString()! : "T-",
            trays.ValueKind == JsonValueKind.Object ? trays.GetProperty("digits").GetInt32() : 5,
            trays.ValueKind == JsonValueKind.Object ? trays.GetProperty("count").GetInt32() : 4400,
            release.TryGetProperty("seededLots", out var seeded) && seeded.GetBoolean());
        if (rel.TrayIntervalS is null && (rel.TrayGapMinS is null || rel.TrayGapMaxS is null))
            throw new InvalidDataException($"{path}: release 에 trayIntervalS 나 trayGapMinS/trayGapMaxS 가 있어야 합니다.");

        var seconds = root.GetProperty("processSeconds").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetInt32());
        var spread = root.TryGetProperty("processSpreadS", out var sp)
            ? sp.EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetInt32()) : new Dictionary<int, int>();
        var waits = root.GetProperty("routeWaits").EnumerateArray()
            .Select(w => new RouteWait(w.GetProperty("op").GetInt32(), w.GetProperty("waitFromOp").GetInt32(), w.GetProperty("minS").GetInt32(), Int(w, "maxS"))).ToList();
        var equipment = root.GetProperty("equipment").EnumerateArray().Select(e =>
        {
            var d = LineEquipment.From(e);
            return new EquipmentConfig(d.Code, d.Type, d.Ops, e.GetProperty("slots").GetInt32(),
                e.TryGetProperty("pole", out var pole) && pole.ValueKind == JsonValueKind.String ? pole.GetString() : null, d.Map);
        }).OrderBy(e => e.Code, StringComparer.Ordinal).ToList();
        var measure = root.GetProperty("measure").EnumerateArray()
            .Select(m => (m.TryGetProperty("kind", out var kd) ? kd.GetString() : MeasureSpec.Normal) != MeasureSpec.Code && (m.TryGetProperty("codes", out _) || m.TryGetProperty("codeRate", out _))
                ? throw new InvalidDataException($"{path}: measure P{m.GetProperty("op").GetInt32():00} {m.GetProperty("characteristic").GetString()} 에 codes 나 codeRate 가 있지만 kind 가 code 가 아닙니다. kind 를 \"code\" 로 적거나 두 값을 지우세요.")
                : m)
            .Select(m => new MeasureSpec(m.GetProperty("op").GetInt32(), m.GetProperty("characteristic").GetString()!, m.GetProperty("mean").GetDouble(), m.GetProperty("sd").GetDouble(),
                Int(m, "slot") ?? 0)
            {
                Kind = m.TryGetProperty("kind", out var k) ? k.GetString()! : MeasureSpec.Normal,
                Codes = m.TryGetProperty("codes", out var codes) ? codes.EnumerateArray().Select(x => x.GetInt32()).ToList() : null,
                CodeRate = m.TryGetProperty("codeRate", out var rate) ? rate.GetDouble() : 0,
                WearPer1000 = m.TryGetProperty("wearPer1000", out var wear) ? wear.GetDouble() : 0,
                Of = m.TryGetProperty("of", out var of) ? of.EnumerateArray().Select(x => x.GetString()!).ToList() : null,
                Area = m.TryGetProperty("area", out var area) ? area.GetString()! : MeasureSpec.Cell,
                Every = Int(m, "every") ?? 1,
            }).ToList();
        var materials = root.GetProperty("materialLots").EnumerateArray()
            .Select(m => new MaterialConfig(m.GetProperty("material").GetString()!, m.GetProperty("perCell").GetDouble(), m.GetProperty("lotQty").GetDouble(), m.GetProperty("lots").GetInt32())).ToList();
        if (InputLotMisfits(materials) is { Count: > 0 } misfits)
            throw new InvalidDataException($"{path}: materialLots 의 lot 크기가 PLC 입력칸 {PlcInputSlots}칸에 맞지 않습니다. {string.Join(" ", misfits)} CB·PVDF·NMP 의 lotQty 는 한 배치가 쓰는 양의 배수로 두거나 lot 크기를 키우세요(materialLotsNote).");
        var tools = root.GetProperty("tools").EnumerateArray().Where(x => x.GetProperty("mounted").GetBoolean())
            .ToDictionary(x => x.GetProperty("notcher").GetString()!, x => x.GetProperty("code").GetString()!, StringComparer.Ordinal);
        var cranes = root.GetProperty("cranes").EnumerateArray().ToDictionary(c => c.GetProperty("code").GetString()!,
            c => (IReadOnlySet<string>)c.GetProperty("serves").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var coils = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (root.TryGetProperty("coilStock", out var stock))
            foreach (var p in stock.EnumerateObject())
            {
                var first = p.Value.GetProperty("first").GetInt32();
                var count = p.Value.GetProperty("count").GetInt32();
                coils[p.Name] = Enumerable.Range(first, count).Select(n => $"COIL-{p.Name}-{n:D6}").ToList();
            }
        var route = equipment.SelectMany(e => e.Ops).Distinct().Order().ToList();
        var allTools = root.GetProperty("tools").EnumerateArray()
            .GroupBy(x => x.GetProperty("notcher").GetString()!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.GetProperty("code").GetString()!).ToList(), StringComparer.Ordinal);
        var alarms = root.TryGetProperty("alarms", out var al)
            ? al.EnumerateArray().GroupBy(a => a.GetProperty("type").GetString()!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(a => a.GetProperty("code").GetString()!).ToList(), StringComparer.Ordinal)
            : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        EventsConfig? events = null;
        if (root.TryGetProperty("events", out var ev) && ev.ValueKind == JsonValueKind.Object)
        {
            var burr = ev.GetProperty("firstArticleBurrUm");
            events = new EventsConfig(ev.GetProperty("shiftSlowFactor").GetDouble(), ev.GetProperty("shiftSlowWindowS").GetInt32(),
                ev.TryGetProperty("mtbfS", out var mtbf) && mtbf.ValueKind == JsonValueKind.Number ? mtbf.GetInt64() : null,
                ev.GetProperty("mttrS").GetInt32(), ev.GetProperty("pmS").GetInt32(), ev.GetProperty("toolChangeS").GetInt32(),
                burr.GetProperty("min").GetDouble(), burr.GetProperty("max").GetDouble());
            if (events.ShiftSlowFactor is <= 0 or > 1 || events.MtbfS is <= 0 || events.MttrS <= 0 || events.PmS <= 0 || events.ToolChangeS <= 0 || events.BurrMinUm < 0 || events.BurrMaxUm < events.BurrMinUm)
                throw new InvalidDataException($"{path}: events 값이 맞지 않습니다(속도 0~1, 시간은 양수, burr min ≤ max).");
        }
        var initialStrokes = root.GetProperty("tools").EnumerateArray().ToDictionary(x => x.GetProperty("code").GetString()!,
            x => x.TryGetProperty("initialStrokes", out var n) ? n.GetInt64() : 0L, StringComparer.Ordinal);
        var recipes = new Dictionary<int, HeldRecipe>();
        if (root.TryGetProperty("recipes", out var rc))
            foreach (var r in rc.EnumerateArray())
            {
                var op = r.GetProperty("op").GetInt32();
                var version = r.GetProperty("version").GetInt32();
                if (version is < 1 or > ushort.MaxValue) throw new InvalidDataException($"{path}: recipes P{op:00} 의 version 은 1~{ushort.MaxValue} 입니다(PLC 워드 하나).");
                var parameters = r.GetProperty("parameters").EnumerateArray().Select(p => (p.GetProperty("parameter").GetString()!, p.GetProperty("target").GetDouble()));
                if (!recipes.TryAdd(op, new HeldRecipe(version, RecipeChecksum.Of(parameters))))
                    throw new InvalidDataException($"{path}: recipes 에 P{op:00} 가 두 번 있습니다. 공정마다 설비가 가진 레시피는 하나입니다.");
            }
        double? timeScale = root.TryGetProperty("physics", out var phys) && phys.ValueKind == JsonValueKind.Object ? phys.GetProperty("timeScale").GetDouble() : null;
        string? physicsFile = null;
        if (timeScale is not null)
        {
            physicsFile = phys.TryGetProperty("file", out var pf) && pf.ValueKind == JsonValueKind.String ? pf.GetString() : null;
            if (string.IsNullOrWhiteSpace(physicsFile) || !System.Text.RegularExpressions.Regex.IsMatch(physicsFile, @"^physics\.[a-z0-9.]+\.json$"))
                throw new InvalidDataException($"{path}: physics 블록에는 physics.file 이 필요합니다(예: \"physics.v2.json\"). 물리를 끄려면 physics 블록을 빼세요.");
        }
        if (timeScale is <= 0) throw new InvalidDataException($"{path}: physics.timeScale 는 양수여야 합니다.");
        var supply = ProvingLine.Contracts.Supply.From(root);
        var defects = ReadDefects(root, path, materials, supply, timeScale is not null);
        var shiftStart = root.TryGetProperty("shiftStartClock", out var clock) ? FactorySim.Line.Events.Shifts.ClockSeconds(clock.GetString()!) : FactorySim.Line.Events.Shifts.FactoryZeroClockS;

        return new LineConfig
        {
            Scenario = root.GetProperty("scenario").GetString()!,
            Hash = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Path = path,
            Release = rel,
            ProcessSeconds = seconds,
            ProcessSpreadS = spread,
            RouteWaits = waits,
            Equipment = equipment,
            Measure = measure,
            Materials = materials,
            MountedTools = tools,
            CraneServes = cranes,
            CoilStock = coils,
            MesTickS = Int(root, "mesTickS") ?? 600,
            Supply = supply,
            Route = route,
            Events = events,
            ShiftStartClockS = shiftStart,
            Alarms = alarms,
            Tools = allTools,
            InitialStrokes = initialStrokes,
            Recipes = recipes,
            PhysicsTimeScale = timeScale,
            PhysicsFile = physicsFile,
            Defects = defects,
        };
    }
}
