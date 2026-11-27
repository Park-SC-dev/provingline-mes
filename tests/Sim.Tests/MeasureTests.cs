using System.Globalization;
using System.Text.RegularExpressions;
using Db.Tests;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Line.Machines;
using FactorySim.Measure;
using Plant.Mes.TrackOut;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>
/// The measurement model (J4) against the spec rows (J25), and the judgment the equipment makes against the one MES makes (J19, J36). No database: the spec rows are
/// read from db/seed/line1.sql itself, the distributions from config/line1.json, so a change to either shows here.
/// </summary>
public partial class MeasureTests
{
    static readonly LineConfig Line1 = LineConfig.Load(LineConfig.PathFor("line1"));

    /// <summary>
    /// Every equipment-judged spec row of db/seed/line1.sql (op, characteristic, lsl, usl), parsed from the seed's VALUES block, never copied, each on the cell
    /// slot its characteristic has (PlcUnits.CellSlots), as CellJudge.LimitsAsync answers it. P11 has three. P22's ocv_drop_v is no cell slot: MES judges
    /// it, SeedOcvDropUsl gives it.
    /// </summary>
    internal static IReadOnlyList<(int Op, SpecLimit Limit)> SeedLimitRows() =>
        [.. SeedRows().Where(x => PlcUnits.CellSlots.TryGetValue(x.Op, out var slots) && slots.Contains(x.Limit.Characteristic))
            .Select(x => (x.Op, x.Limit with { Slot = PlcUnits.CellSlots[x.Op].ToList().IndexOf(x.Limit.Characteristic) }))];

    /// <summary>The usl of P22's ocv_drop_v row (V), the limit MES judges the drop with (OcvJudge).</summary>
    internal static double? SeedOcvDropUsl() => SeedRows().Single(x => x.Op == 22 && x.Limit.Characteristic == OcvDropRule.Characteristic).Limit.Usl;

    static List<(int Op, SpecLimit Limit)> SeedRows()
    {
        var sql = File.ReadAllText(Path.Combine(Path.GetDirectoryName(TestDb.MigrationsDir)!, "seed", "line1.sql"));
        var block = sql[sql.IndexOf("INSERT INTO mdm.spec_limits", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("AS v(op_id", StringComparison.Ordinal)];
        static double? Num(string s) => s.StartsWith("NULL", StringComparison.Ordinal) ? null : double.Parse(s.Replace("::float8", ""), CultureInfo.InvariantCulture);
        var rows = new List<(int, SpecLimit)>();
        var id = 1;
        foreach (Match m in SpecRow().Matches(block))
        {
            if (m.Groups[2].Value == "tool_strokes") continue;
            rows.Add((int.Parse(m.Groups[1].Value), new SpecLimit(id++, m.Groups[2].Value, Num(m.Groups[3].Value), Num(m.Groups[4].Value))));
        }
        return rows;
    }

    /// <summary>The spec row of each operation's cell value (slot 0; P22 its OCV2 range), by operation.</summary>
    internal static IReadOnlyDictionary<int, SpecLimit> SeedLimits() =>
        SeedLimitRows().Where(x => x.Limit.Slot == 0).ToDictionary(x => x.Op, x => x.Limit);

    [GeneratedRegex(@"\((\d+),\s*'(\w+)',\s*(NULL(?:::float8)?|-?[\d.]+(?:::float8)?),\s*(NULL(?:::float8)?|-?[\d.]+(?:::float8)?)\)")]
    private static partial Regex SpecRow();

    /// <summary>The first machine of the operation on line 1: its tag scale decides the step a value is written in.</summary>
    internal static PlcMap MapOf(int op) => Line1.MachinesFor(op).First(e => e.Map is not null).Map!;

    /// <summary>
    /// 100,000 cells per judged operation of SimpleDistributionModel (P10, P11, P12, P17, P23): each operation's NG rate within 15 % of its target (25 % where the
    /// target is below 0.3 %), the targets of all ten adding up to 4.31 % (4.3 % before 0019 added P15's 0.01 % temperature row) and these five measured to 1.6 % ± 0.3 %p (J25). The other five (P08, P09, P15, P18, P22)
    /// come from the cell physics and are held to their targets by PhysicsTests.Physics_ng_rates_near_targets. A cell is drawn, written as its machine writes
    /// it, and judged the way MES judges it.
    /// </summary>
    [Fact]
    public void Measured_ng_rate_matches_target()
    {
        const int Cells = 100_000;
        var model = new SimpleDistributionModel(Line1.Measure);
        var limits = SeedLimits();
        // an operation's target is the sum over its cell rows: P15 judges two extras since 0019 (end voltage 1.2 %, highest temperature 0.01 %), every other
        // operation's extras have target 0 (summary rows are run values, not cells). P22's 0.2 % is MES's drop NG (mesNgRate, OCV_NG); its tester's range NG is 0
        var targets = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Line1.Path)).RootElement.GetProperty("measure").EnumerateArray()
            .Where(m => !m.TryGetProperty("area", out var a) || a.GetString() == "cell")
            .GroupBy(m => m.GetProperty("op").GetInt32())
            .ToDictionary(g => g.Key, g => g.Sum(m => m.GetProperty("ngRate").GetDouble() + (m.TryGetProperty("mesNgRate", out var mes) ? mes.GetDouble() : 0)));
        Assert.Equal(10, SeedLimitRows().Select(x => x.Op).Distinct().Count());
        Assert.Equal(9, limits.Count);                                   // P15 judges no slot 0 since 0019
        Assert.Equal(0.0431, targets.Values.Sum(), 6);
        double measuredSum = 0, targetSum = 0;
        var report = new List<string>();
        var rows = SeedLimitRows();
        foreach (var (op, limit) in limits.Where(x => !PhysicsMeasurementModel.Ops.Contains(x.Key)).OrderBy(x => x.Key))
        {
            // every slot the operation reports, drawn as the machine draws them (slot 0 instrument, extras aux), written in its tag and judged with all its rows
            // (P11: temperature, pressure and time, Task 6); the operation's target is its slot-0 entry's, the extras' targets being 0
            var streams = new RngStreams(20261109);
            var stream = streams.Get("measure-test:" + op);
            var aux = streams.Get("measure-test:" + op + ":aux");
            var slots = PlcUnits.CellSlots[op];
            var opRows = rows.Where(x => x.Op == op).Select(x => x.Limit).ToList();
            var map = MapOf(op);
            var ng = 0;
            for (var i = 0; i < Cells; i++)
            {
                var drawn = LineMachine.DrawSlots(model, op, slots, stream, aux);
                double? Slot(int k) => k < drawn.Length ? PlcUnits.Quantize(drawn[k], k == 0 ? map.CellValueEntry(op) : map.CellExtraEntry(op, k)) : null;
                if (LineMachine.Judge(opRows, new CellReading(i + 1, "", Slot(0), Slot(1), Slot(2), Slot(3), Slot(4))) == CellJudge.Ng) ng++;
            }
            var rate = (double)ng / Cells;
            var target = targets[op];
            var tolerance = target < 0.003 ? 0.25 : 0.15;
            report.Add($"P{op:00} {string.Join("+", opRows.Select(x => x.Characteristic))}: {rate:P3} (목표 {target:P3} ± {tolerance:P0})");
            Assert.True(Math.Abs(rate - target) <= target * tolerance, string.Join("\n", report));
            measuredSum += rate;
            targetSum += target;
        }
        Assert.Equal(0.016, targetSum, 6);
        Assert.True(Math.Abs(measuredSum - 0.016) <= 0.003, $"합계 {measuredSum:P3}\n{string.Join("\n", report)}");
    }

    /// <summary>
    /// Every drawn value takes the same two draws, whatever it is: the n-th value of a stream is where it is whatever came before (checkpoint.md section 1). The one
    /// exception is kind "sum" (P12 post_weight_g, ruling G11): arithmetic on the lower slots of the same cell, no draw at all, so it never moves a stream either.
    /// </summary>
    [Fact]
    public void A_value_always_takes_two_draws()
    {
        var model = new SimpleDistributionModel(Line1.Measure);
        var s = new RngStreams(1).Get("x");
        var drawn = Line1.Measure.Where(m => m.Kind != MeasureSpec.Sum).ToList();
        foreach (var m in drawn) model.Measure(m.Op, m.Characteristic, s);
        Assert.Equal(2 * drawn.Count, s.Drawn);
        Assert.Equal(["post_weight_g"], Line1.Measure.Where(m => m.Kind == MeasureSpec.Sum).Select(m => m.Characteristic));
        var before = s.Drawn;
        model.Measure(12, "post_weight_g", s, null, [200.0, 880.0]);
        Assert.Equal(before, s.Drawn);
    }

    // ───────────── tab welding, filling and degassing signatures (report items 10, 11, 12) ─────────────

    /// <summary>
    /// Kind "wear" (P10 weld_time_ms, ruling G11): the mean rises with the machine's uses since its last PM, WearPer1000 per 1,000 uses, the spread stays: a new
    /// horn welds in 400 ms on average, 40,000 welds later in 404 ms (horn wear: the same energy takes longer [V Herrmann]). Two draws per value as every normal.
    /// A PM done report sets the machine's uses back to 0.
    /// </summary>
    [Fact]
    public void Weld_time_rises_with_uses_and_resets_at_pm()
    {
        const int N = 20_000;
        var model = new SimpleDistributionModel(Line1.Measure);
        var weld = Line1.Measure.Single(m => m.Op == 10 && m.Slot == 0);
        Assert.Equal(("weld_time_ms", MeasureSpec.Wear, 400.0, 15.0, 0.1), (weld.Characteristic, weld.Kind, weld.Mean, weld.Sd, weld.WearPer1000));
        double Mean(long uses)
        {
            var s = new RngStreams(20261120).Get("weld:" + uses);
            var mean = Enumerable.Range(0, N).Average(_ => model.Measure(10, "weld_time_ms", s, null, null, uses));
            Assert.Equal(2L * N, s.Drawn);
            return mean;
        }
        Assert.InRange(Mean(0), 399.5, 400.5);
        Assert.InRange(Mean(40_000), 403.5, 404.5);
        // the same draws, more uses: exactly WearPer1000 × uses / 1000 more
        var (a, b) = (new RngStreams(3).Get("w"), new RngStreams(3).Get("w"));
        Assert.Equal(model.Measure(10, "weld_time_ms", a) + 4.0, model.Measure(10, "weld_time_ms", b, null, null, 40_000), 9);

        var line = FactoryLine.Create(ScenarioConfig.Named("line1", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var tab = line.MachineOf("TAB-1");
        tab.Model.Uses = 40_000;
        tab.Model.Down = LineMachine.DownPm;
        Assert.True(FactorySim.Line.Events.Maintenance.TryFinish(tab));
        Assert.Equal(0, tab.Model.Uses);
    }

    /// <summary>
    /// A machine counts every cell it measures in its uses (MachineModel.Uses) and passes the count before the cell to the model, so the tray's first cell is
    /// measured at the count the machine had and the tray adds one per position.
    /// </summary>
    [Fact]
    public void Draw_slots_pass_the_machine_uses()
    {
        var model = new SimpleDistributionModel(Line1.Measure);
        var slots = PlcUnits.CellSlots[10];
        Assert.Equal(["weld_time_ms", "weld_energy_j", "amplitude_um", "post_height_mm"], slots);
        var (a, b) = (new RngStreams(9), new RngStreams(9));
        var fresh = LineMachine.DrawSlots(model, 10, slots, a.Equipment("TAB-1"), a.EquipmentAux("TAB-1"));
        var worn = LineMachine.DrawSlots(model, 10, slots, b.Equipment("TAB-1"), b.EquipmentAux("TAB-1"), null, 10_000);
        Assert.Equal(fresh[0] + 1.0, worn[0], 9);
        Assert.Equal(fresh.Skip(1), worn.Skip(1));                      // energy, amplitude and height do not wear
        Assert.Equal((2L, 6L), (a.Equipment("TAB-1").Drawn, a.EquipmentAux("TAB-1").Drawn));
    }

    /// <summary>
    /// Carry note C15: every slot P10 (TAB), P12 (FILL) and P17 (DEG) report fits its tag on every machine of the operation at the mean ± 8σ, never clipped (ToRaw
    /// throws past a tag). The worn horn at its worst: TAB-2's slot 0 (s ×100,000, the finer tag) at 10^6 uses since PM, 25 times the PM interval, mean 500 ms.
    /// post_weight_g is the sum of its inputs' extremes.
    /// </summary>
    [Fact]
    public void Assembly_signature_extremes_fit_their_tags()
    {
        var model = new SimpleDistributionModel(Line1.Measure);
        var checkedSlots = 0;
        foreach (var op in new[] { 10, 12, 17 })
        {
            var slots = PlcUnits.CellSlots[op];
            foreach (var machine in Line1.MachinesFor(op).Where(e => e.Map is not null))
                for (var k = 0; k < slots.Count; k++)
                {
                    var entry = k == 0 ? machine.Map!.CellValueEntry(op) : machine.Map!.CellExtraEntry(op, k);
                    var spec = Line1.Measure.Single(m => m.Op == op && m.Slot == k);
                    var (lo, hi) = spec.Kind == MeasureSpec.Sum
                        ? (spec.Of!.Sum(c => Line1.Measure.Single(m => m.Op == op && m.Characteristic == c) is var s ? s.Mean - 8 * s.Sd : 0),
                           spec.Of!.Sum(c => Line1.Measure.Single(m => m.Op == op && m.Characteristic == c) is var s ? s.Mean + 8 * s.Sd : 0))
                        : (spec.Mean - 8 * spec.Sd, spec.Mean + 8 * spec.Sd + (spec.Kind == MeasureSpec.Wear ? spec.WearPer1000 * 1_000 : 0));
                    PlcUnits.ToRaw(lo, entry);
                    PlcUnits.ToRaw(hi, entry);
                    checkedSlots++;
                }
        }
        Assert.Equal(2 * 4 + 4 * 4 + 4 * 3, checkedSlots);              // TAB-1/2 × 4, FILL-1..4 × 4, DEG-1..4 × 3

        // the worn horn, drawn as the machine draws it: 10^6 uses add 100 ms, z = +8 on top
        var tab2 = Line1.Equipment.Single(e => e.Code == "TAB-2").Map!;
        var worn = model.Measure(10, "weld_time_ms", new RngStreams(1).Get("w"), null, null, 1_000_000) - model.Measure(10, "weld_time_ms", new RngStreams(1).Get("w"));
        Assert.Equal(100.0, worn, 9);
        Assert.Equal(0.62, PlcUnits.ToCanonical(PlcUnits.ToRaw(400 + 100 + 8 * 15, tab2.CellValueEntry(10)), tab2.CellValueEntry(10)) / 1000, 9);
    }

    /// <summary>
    /// P12 weighs the cell before and after filling (ruling G11): post_weight_g is pre_weight_g + fill_g of the same cell, before quantization, with no draw of its
    /// own; the vacuum after it still takes its two aux draws, so the aux stream is at 4 per cell.
    /// </summary>
    [Fact]
    public void Fill_weights_add_up()
    {
        var model = new SimpleDistributionModel(Line1.Measure);
        var slots = PlcUnits.CellSlots[12];
        Assert.Equal(["fill_g", "pre_weight_g", "post_weight_g", "vacuum_kpa"], slots);
        var streams = new RngStreams(20261120);
        for (var i = 0; i < 1_000; i++)
        {
            var v = LineMachine.DrawSlots(model, 12, slots, streams.Equipment("FILL-1"), streams.EquipmentAux("FILL-1"));
            Assert.Equal(v[1] + v[0], v[2]);
            Assert.InRange(v[3], -100, -90);
        }
        Assert.Equal((2_000L, 4_000L), (streams.Equipment("FILL-1").Drawn, streams.EquipmentAux("FILL-1").Drawn));
        Assert.Throws<InvalidOperationException>(() => model.Measure(12, "post_weight_g", streams.Get("x"), null, [200.0])); // its inputs first, never guessed
    }

    /// <summary>
    /// The two new kinds are checked when the model is built, as kind code is: wear needs WearPer1000 above 0 and is the only kind that takes it; sum needs its
    /// inputs (Of), each a cell value of the same operation on a lower slot, and takes no codes. LineConfig reads wearPer1000 and of from measure[].
    /// </summary>
    [Fact]
    public void Wear_and_sum_kinds_are_checked_when_built()
    {
        MeasureSpec Fill() => new(12, "fill_g", 200, 0.5);
        MeasureSpec Pre() => new(12, "pre_weight_g", 880, 2, Slot: 1);
        MeasureSpec Post(params string[] of) => new(12, "post_weight_g", 0, 0, Slot: 2) { Kind = MeasureSpec.Sum, Of = of };
        _ = new SimpleDistributionModel([Fill(), Pre(), Post("pre_weight_g", "fill_g")]);
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Fill(), Pre(), Post()]));                          // no inputs
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Fill(), Post("pre_weight_g", "fill_g")]));          // an input not measured
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Fill(), Pre() with { Slot = 3 }, Post("pre_weight_g", "fill_g")])); // not below
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([new MeasureSpec(10, "weld_time_ms", 400, 15) { Kind = MeasureSpec.Wear }]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([new MeasureSpec(10, "weld_time_ms", 400, 15) { WearPer1000 = 0.1 }]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([new MeasureSpec(10, "weld_time_ms", 400, 15) { Kind = MeasureSpec.Wear, WearPer1000 = 0.1, CodeRate = 0.1 }]));
        var p12 = Line1.Measure.Single(m => m is { Op: 12, Characteristic: "post_weight_g" });
        Assert.Equal((MeasureSpec.Sum, 2), (p12.Kind, p12.Slot));
        Assert.Equal(["pre_weight_g", "fill_g"], p12.Of);
    }

    /// <summary>
    /// kind "code" (P23 visual NG code, Task 6): two draws u1, u2 per value as every value; u1 &lt; CodeRate gives Codes[(int)(u2 × Count)], else 0. 100,000 values:
    /// the share of codes within 0.35 %~0.45 % of CodeRate 0.4 %, every value 0 or a listed code, every listed code seen, the stream at 2n.
    /// </summary>
    [Fact]
    public void Code_kind_draws_two_and_gives_zero_or_a_listed_code()
    {
        const int N = 100_000;
        var spec = new MeasureSpec(23, "vis_ng_code", 0, 0) { Kind = "code", Codes = [1, 2, 3, 4], CodeRate = 0.004 };
        var model = new SimpleDistributionModel([spec]);
        var s = new RngStreams(20261119).Get("code-kind");
        var values = Enumerable.Range(0, N).Select(_ => model.Measure(23, "vis_ng_code", s)).ToList();
        Assert.Equal(2L * N, s.Drawn);
        Assert.All(values, v => Assert.Contains(v, new[] { 0d, 1, 2, 3, 4 }));
        Assert.InRange(values.Count(v => v != 0) / (double)N, 0.0035, 0.0045);
        Assert.Equal([1d, 2, 3, 4], values.Where(v => v != 0).Distinct().Order());
        // line 1's P23 is this kind
        var line = Line1.Measure.Single(m => m.Op == 23 && m.Slot == 0);
        Assert.Equal(("vis_ng_code", "code", 0.004), (line.Characteristic, line.Kind, line.CodeRate));
        Assert.Equal([1, 2, 3, 4], line.Codes);
    }

    /// <summary>
    /// A code distribution needs its codes and a rate strictly between 0 and 1, and a normal one takes neither: the model refuses such a spec when it is built, and
    /// LineConfig refuses codes or codeRate on a measure[] item that is not kind code, with a sentence that says what to change.
    /// </summary>
    [Fact]
    public void Code_kind_config_is_checked_when_loaded()
    {
        MeasureSpec Code(IReadOnlyList<int>? codes, double rate) => new(23, "vis_ng_code", 0, 0) { Kind = MeasureSpec.Code, Codes = codes, CodeRate = rate };
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Code(null, 0.004)]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Code([], 0.004)]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Code([1], 0)]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([Code([1], 1)]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([new MeasureSpec(10, "weld_mohm", 0.1, 0.02) { CodeRate = 0.01 }]));
        Assert.Throws<InvalidOperationException>(() => new SimpleDistributionModel([new MeasureSpec(10, "weld_mohm", 0.1, 0.02) { Kind = "poisson" }]));
        _ = new SimpleDistributionModel([Code([1, 2], 0.5)]);

        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Line1.Path))!;
        var weld = root["measure"]!.AsArray().First(m => (int)m!["op"]! == 10)!;
        weld["codeRate"] = 0.01;
        var dir = Directory.CreateTempSubdirectory("measure-kind-");
        try
        {
            var path = Path.Combine(dir.FullName, "line1.json");
            File.WriteAllText(path, root.ToJsonString());
            var e = Assert.Throws<InvalidDataException>(() => LineConfig.Load(path));
            Assert.Contains("kind 가 code 가 아닙니다", e.Message);
        }
        finally { dir.Delete(true); }
    }

    /// <summary>
    /// Extra slots draw from the machine's aux stream (equipment:{code}:aux), never from its instrument stream: the same seed with and without an extra slot gives
    /// bit for bit the same cell values, and the instrument stream is where it was. Each extra value takes two aux draws.
    /// </summary>
    [Fact]
    public void Extra_slots_draw_from_the_aux_stream()
    {
        const int Cells = 1_000, Op = 12;
        var model = new SimpleDistributionModel([.. Line1.Measure, new MeasureSpec(Op, "weight_loss_g", 1.5, 0.2, Slot: 1)]);
        (List<double> Values, RngStreams Streams) Run(IReadOnlyList<string> slots)
        {
            var streams = new RngStreams(20261119);
            var values = Enumerable.Range(0, Cells)
                .Select(_ => LineMachine.DrawSlots(model, Op, slots, streams.Equipment("FILL-1"), streams.EquipmentAux("FILL-1"))[0]).ToList();
            return (values, streams);
        }
        var (valuesWithout, without) = Run(["fill_g"]);
        var (valuesWith, with) = Run(["fill_g", "weight_loss_g"]);
        Assert.Equal(valuesWithout, valuesWith);
        Assert.Equal(without.Equipment("FILL-1").Drawn, with.Equipment("FILL-1").Drawn);
        Assert.Equal((0L, 2L * Cells), (without.EquipmentAux("FILL-1").Drawn, with.EquipmentAux("FILL-1").Drawn));
        Assert.Contains("equipment:FILL-1:aux", with.Capture().Keys);
    }

    /// <summary>
    /// A spec row on a slot the cell does not have (a Slot word outside 0..4 read from the PLC) is a row on an empty slot: the cell is NG, and Judge does not throw
    /// inside the machine (Task 2 review leftover b; Contracts.Tests PlcMapV2Tests.Limit_on_a_slot_word_past_the_cell_slots_reads_without_throwing).
    /// </summary>
    [Fact]
    public void Judge_makes_a_row_on_no_cell_slot_ng()
    {
        var reading = new CellReading(1, "", 0.1, 0.2, 0.3, 0.4, 0.5);
        Assert.Equal(CellJudge.Ok, LineMachine.Judge([new SpecLimit(1, "weld_mohm", null, 1.0, 4)], reading));
        Assert.Equal(CellJudge.Ng, LineMachine.Judge([new SpecLimit(1, "", null, 1.0, 7)], reading));
        Assert.Equal(CellJudge.Ng, LineMachine.Judge([new SpecLimit(1, "", null, 1.0, -1)], reading));
    }

    /// <summary>
    /// J36, carry item 2: values half a step either side of each limit, on every machine of the operation (OCV-2 in µV, TAB-2 in µΩ ×10, RACK-07 in mAh ×10 included).
    /// The equipment judges the value it wrote; MES decodes the same words and judges again with CellJudge: the same answer every time, and CellJudge.Check finds no
    /// JUDGE_MISMATCH. The neighbour shows the test can fail: judging the unwritten value instead disagrees with MES somewhere.
    /// </summary>
    [Fact]
    public void Judgment_uses_quantized_value()
    {
        var limits = SeedLimits();
        var cases = 0;
        var unquantizedDisagrees = 0;
        foreach (var (op, limit) in limits.Where(x => PlcUnits.CellCharacteristic(x.Key) is not null))
            foreach (var machine in Line1.MachinesFor(op).Where(e => e.Map is not null))
            {
                var map = machine.Map!;
                var entry = map.CellValueEntry(op);
                var lsb = PlcUnits.ToCanonical(1, entry); // one step of this machine's tag in the canonical unit
                var values = new[] { limit.Lsl, limit.Usl }.OfType<double>()
                    .SelectMany(l => new[] { l - lsb / 2, l - lsb / 2 + 1e-12, l, l + lsb / 2 - 1e-12, l + lsb / 2, l + lsb, l - lsb }).ToList();
                var cells = new List<CellReading>();
                for (var i = 0; i < values.Count; i++)
                {
                    var written = PlcUnits.Quantize(values[i], entry);
                    var machineSays = LineMachine.Judge([limit], new CellReading(i + 1, "", written, null, null));
                    if (LineMachine.Judge([limit], new CellReading(i + 1, "", values[i], null, null)) != CellJudge.Judge(limit, written)) unquantizedDisagrees++;
                    cells.Add(new CellReading(i + 1, machineSays, written, null, null));
                }
                // Through the PLC words, as both readers decode them.
                var record = EquipmentRecord.New(1, "LOT-X", op, PlcMap.ResultOk, 100) with { Cells = cells, QtyGood = (ushort)cells.Count(c => c.Result == "OK"), QtyBad = (ushort)cells.Count(c => c.Result == "NG") };
                var words = new ushort[map.WordCount];
                EquipmentRecord.Encode(map, record).CopyTo(words.AsSpan(map.EquipmentWords.Start));
                var decoded = EquipmentRecord.Decode(map, words).Cells!;
                foreach (var c in decoded)
                {
                    Assert.Equal(CellJudge.Judge(limit, c.ValueNum!.Value), c.Result);
                    cases++;
                }
                var reasons = CellJudge.Check($"lot:LOT-X", decoded.Select(c => c.Pos).ToHashSet(), decoded, [limit], record.QtyGood, record.QtyBad);
                Assert.DoesNotContain(reasons, r => r.Code == ReasonCodes.JudgeMismatch);
            }
        Assert.True(cases > 100, $"{cases}건뿐입니다");
        Assert.True(unquantizedDisagrees > 0, "양자화 전 값으로 판정해도 MES와 같다면 이 시험은 아무것도 보이지 못합니다");
    }

    /// <summary>
    /// P22 split (Task 7, J19, J36): on both OCV testers (OCV-1 in V ×100,000 since P2 Task 3, OCV-2 in µV) the host writes only the ocv2_v range row and the machine reads it back
    /// exactly; the machine judges the range on what it wrote and MES CellJudge.Check agrees after the PLC words. The drop is MES's: a tray whose drops sit on,
    /// one step under and one step over median + 2.4 mV, all inside the range, is all OK for the tester, and MES OcvJudge on the decoded values gives exactly
    /// OcvDropRule's answer (some cells of each kind), never a mismatch.
    /// </summary>
    [Fact]
    public void Ocv2_range_through_the_plc_and_drop_by_mes()
    {
        var limit = SeedLimits()[22];
        Assert.Equal(("ocv2_v", (double?)3.40, (double?)3.70, 0), (limit.Characteristic, limit.Lsl, limit.Usl, limit.Slot));
        var usl = SeedOcvDropUsl();
        Assert.Equal(0.0024, usl);
        foreach (var machine in Line1.MachinesFor(22).Where(e => e.Map is not null))
        {
            var map = machine.Map!;
            var memory = new PlcMemory(map.BitCount, map.WordCount);
            HostAnswer.Write(new PlcView(memory, PlcWriter.Host, map), map, 1, new TrackInAnswer(true, 1, 0) { Limits = [limit] });
            var seen = HostAnswer.Read(map, memory.GetWords(0, map.WordCount), 22).Limits!.Single(l => l.Slot == 0);
            Assert.Equal((limit.Lsl, limit.Usl), (seen.Lsl, seen.Usl));

            var entry = map.CellValueEntry(22);
            var step = PlcUnits.ToCanonical(1, entry);
            var ocv1 = new Dictionary<int, double>();
            var cells = new List<CellReading>();
            for (var pos = 1; pos <= 24; pos++)
            {
                ocv1[pos] = PlcUnits.Quantize(3.5512 + pos * 1e-5, MapOf(20).CellValueEntry(20));
                // drops: 3.0 mV for most, median 3.0 mV; then exactly median + 2.4 mV, one step under, one step over, and far over; position 2 below the range
                var drop = pos switch { 21 => 0.0054, 22 => 0.0054 - step, 23 => 0.0054 + step, 24 => 0.0090, _ => 0.0030 };
                var value = PlcUnits.Quantize(pos == 2 ? 3.3999 : ocv1[pos] - drop, entry);
                cells.Add(new CellReading(pos, LineMachine.Judge([seen], new CellReading(pos, "", value, null, null)), value, 0.5, 25.0));
            }
            Assert.Equal(["NG"], cells.Where(c => c.Pos == 2).Select(c => c.Result)); // the tester's own NG: out of range
            Assert.All(cells.Where(c => c.Pos != 2), c => Assert.Equal("OK", c.Result)); // the drop is not the tester's to judge
            var record = EquipmentRecord.New(1, "LOT-X", 22, PlcMap.ResultOk, 100) with
            {
                Cells = cells, QtyGood = (ushort)cells.Count(c => c.Result == "OK"), QtyBad = (ushort)cells.Count(c => c.Result == "NG"),
            };
            var words = new ushort[map.WordCount];
            EquipmentRecord.Encode(map, record).CopyTo(words.AsSpan(map.EquipmentWords.Start));
            var decoded = EquipmentRecord.Decode(map, words).Cells!;
            Assert.Empty(CellJudge.Check("lot:LOT-X", decoded.Select(c => c.Pos).ToHashSet(), decoded, [limit], record.QtyGood, record.QtyBad));
            Assert.All(decoded, c => Assert.Equal((0.5, 25.0), (c.Extra1, c.Extra2)));

            var pairs = decoded.Select(c => new OcvPair(c.Pos, ocv1[c.Pos], c.ValueNum!.Value)).ToList();
            var mes = OcvJudge.Judge(pairs, [], usl, 7.0);
            var rule = OcvDropRule.Judge(pairs, usl);
            Assert.All(pairs, c => Assert.Equal(rule[c.Pos], mes[c.Pos].Result));
            Assert.Equal(("OK", "NG"), (mes[1].Result, mes[24].Result)); // 3.0 mV at the median, 9.0 mV far over; 21 to 23 fall either side by a rounding
        }
    }
}
