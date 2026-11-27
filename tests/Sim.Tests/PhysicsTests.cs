using System.Security.Cryptography;
using System.Xml.Linq;
using FactorySim.Kernel;
using FactorySim.Equipment;
using FactorySim.Line;
using FactorySim.Line.Machines;
using FactorySim.Measure;
using FactorySim.Physics;
using Plant.Mes.TrackOut;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>
/// The cell physics (M2 rows) at model level: no line, no database. Cells are made the way the line makes them (CellDraws from the
/// stack's own stream, CellTruth.Create), read the way the OCV tester reads them (OcvModel with the instrument's noise), and judged with the rule MES uses
/// (OcvDropRule). Times are spec 5.1's: formation end 0 h, Shipping SoC end 31.2 h, OCV1 35.2 h (rest 4 h), OCV2 203.2 h.
/// </summary>
public class PhysicsTests
{
    static readonly PhysicsConfig P = PhysicsConfig.For(PhysicsConfig.DefaultFileName);
    static string Config(string file) => PhysicsConfig.PathOf(file);

    [Fact] public void Physics_v1_file_is_byte_identical() =>
        Assert.Equal("e1ce125817f5722fc0b3d7f17c7a41a3c84a521858c96569bdbcfcfcb7c7dcbd", Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Config("physics.v1.json")))));

    [Fact]
    public void Line_configs_select_physics_v2()
    {
        Assert.Equal("physics.v2.json", LineConfig.Load(LineConfig.PathFor("line1")).PhysicsFile);
        Assert.Equal("physics.v2.json", LineConfig.Load(LineConfig.PathFor("line1-ci")).PhysicsFile);
        Assert.Null(LineConfig.Load(LineConfig.PathFor("stacker-only")).PhysicsFile);
    }

    [Fact]
    public void Parse_refuses_a_v1_file_with_a_sentence()
    {
        var e = Assert.Throws<InvalidDataException>(() => PhysicsConfig.Load(Config("physics.v1.json")));
        Assert.Contains("physics.v2", e.Message);
        Assert.Contains("커밋", e.Message);
    }

    [Fact]
    public void Line_records_the_hash_of_the_file_it_selected()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        Assert.Equal(PhysicsConfig.For("physics.v2.json").Hash, line.Scenario.PhysicsConfigHash);
        Assert.Equal(PhysicsConfig.For("physics.v2.json").Hash, PhysicsConfig.For(PhysicsConfig.DefaultFileName).Hash);
        Assert.Equal(ScenarioConfig.PhysicsHashOf(PhysicsConfig.For("physics.v2.json").Hash), ScenarioConfig.CodePhysicsHashFor("stacker-only"));
        Assert.Equal(ScenarioConfig.CodePhysicsHashFor("line1-ci"), ScenarioConfig.CodePhysicsHashFor("stacker-only"));
    }

    static readonly OcvTimes Nominal = new(0, 31.2, 35.2, 203.2);

    /// <summary>A die at mid-life on line 1: 1.2 M strokes of normal wear, 5.8 µm.</summary>
    static readonly double MidBurr = Electrode.Burr(P, "DIE-X", 1_200_000);

    static CellTruth Cell(RngStreams rng, int i, double burr = 4.0, PhysicsConfig? p = null) =>
        CellTruth.Create(p ?? P, CellDraws.From(rng.Cell($"STACK-T{i:D7}")), burr, P.Loading.NominalMgCm2, 0);

    /// <summary>One cell's OCV1 and OCV2 readings (mV) with the tester's noise from instrument, two draws each.</summary>
    static (double Ocv1, double Ocv2) Read(CellTruth c, TrayConditions tray, OcvTimes t, RngStream instrument) =>
        (OcvModel.Ocv1Mv(P, c, tray, t, Draws.Normal(instrument)), OcvModel.Ocv2Mv(P, c, tray, t, Draws.Normal(instrument)));

    /// <summary>
    /// trays × 24 cells; per tray its conditions (changed by warm), per cell its OCV pair. The same seed gives the same cells, so a changed condition is compared
    /// on the very same cells (common random numbers). Returns NG counts by the tray rule (2.4 mV over the median) and by the fixed rule (drop &gt; 5.4 mV).
    /// </summary>
    static (int Tray, int Fixed, int Cells) Judge(int trays, Func<int, TrayConditions, TrayConditions>? warm = null, double restH = 4.0, double burr = 4.0)
    {
        var rng = new RngStreams(20261113);
        var instrument = rng.Get("instrument");
        var times = new OcvTimes(0, 35.2 - restH, 35.2, 203.2);
        int ngTray = 0, ngFixed = 0, n = 0;
        for (var t = 0; t < trays; t++)
        {
            var tray = TrayConditions.Create(P, rng.Fresh($"phys:tray:T{t}"), rng.Fresh($"phys:lot:L{t / 50}"));
            if (warm is not null) tray = warm(t, tray);
            var pairs = new List<OcvPair>();
            for (var pos = 1; pos <= 24; pos++)
            {
                var (o1, o2) = Read(Cell(rng, t * 24 + pos, burr), tray, times, instrument);
                pairs.Add(new OcvPair(pos, o1 / 1000, o2 / 1000));
            }
            var judged = OcvDropRule.Judge(pairs, 0.0024);
            ngTray += judged.Values.Count(v => v == "NG");
            ngFixed += pairs.Count(c => OcvDropRule.Drop(c) > OcvDropRule.FixedLimitV);
            n += pairs.Count;
        }
        return (ngTray, ngFixed, n);
    }

    /// <summary>Phys_Body_MeanSd: cells without a short, ΔOCV = OCV1 − OCV2 as read, mean 3.0 ± 0.1 mV and standard deviation 0.6 ± 0.05 mV (value table C).</summary>
    [Fact]
    public void Phys_Body_MeanSd()
    {
        var rng = new RngStreams(7);
        var instrument = rng.Get("instrument");
        var drops = new List<double>();
        for (var i = 0; i < 100_000; i++)
        {
            var tray = TrayConditions.Create(P, rng.Fresh($"phys:tray:T{i / 24}"), rng.Fresh($"phys:lot:L{i / 1200}"));
            var c = Cell(rng, i);
            if (c.Cause != ShortCause.None) continue;
            var (o1, o2) = Read(c, tray, Nominal, instrument);
            drops.Add(o1 - o2);
        }
        var mean = drops.Average();
        var sd = Math.Sqrt(drops.Sum(d => (d - mean) * (d - mean)) / (drops.Count - 1));
        Assert.InRange(mean, 2.9, 3.1);
        Assert.InRange(sd, 0.55, 0.65);
        // the terms of spec 5.1 at the nominal times: 1.37 + 1.40 + 0.25 [계산]
        var d0 = OcvModel.Delta(P, Cell(rng, 0) with { ISd25Ma = 0.6, FOh = 0, Cause = ShortCause.None }, new TrayConditions(25, 25, 25, 3.95), Nominal);
        Assert.Equal(1.37, d0.SelfDischarge, 2);
        Assert.Equal(1.40, d0.Transient, 2);
        Assert.Equal(0.25, d0.Relaxation, 2);
    }

    /// <summary>
    /// Phys_Leak_Table: spec 4.5's table at SOC 30 %, 80 Ah, 1.09 V/SOC. Each row within 1 % or half a unit of the table's last printed digit (the table rounds).
    /// A short of that fixed resistance, on from before OCV1, gives the same drop through the cell model's integral.
    /// </summary>
    [Theory]
    [InlineData(100, 35.5, 0.05, 81, 0.5)]
    [InlineData(1_000, 3.5, 0.05, 8.1, 0.05)]
    [InlineData(3_390, 1.0, 0.05, 2.4, 0.05)]
    [InlineData(10_000, 0.35, 0.005, 0.81, 0.005)]
    [InlineData(30_000, 0.12, 0.005, 0.27, 0.005)]
    [InlineData(100_000, 0.035, 0.0005, 0.08, 0.005)]
    public void Phys_Leak_Table(double rOhm, double leakMa, double leakHalfUnit, double drop7d, double dropHalfUnit)
    {
        static void Near(double table, double computed, double halfUnit) =>
            Assert.True(Math.Abs(computed - table) <= Math.Max(0.01 * table, halfUnit * (1 + 1e-9)), $"표 {table}, 계산 {computed}");
        Near(leakMa, 1000 * P.Ocv.OcvAtTargetV / rOhm, leakHalfUnit);
        var drop = OcvModel.LeakDropMv(P, rOhm, 168);
        Near(drop7d, drop, dropHalfUnit);
        var shorted = Cell(new RngStreams(1), 1) with { Cause = ShortCause.Particle, R0Ohm = rOhm, TOnH = 0, TauH = double.PositiveInfinity };
        Assert.Equal(drop, OcvModel.K(P) * OcvModel.LeakIntegral(shorted, 35.2, 203.2), 9);
        Assert.Equal(48.4, OcvModel.K(P), 1);
    }

    /// <summary>
    /// Phys_Tray_Rule_Warm (spec 5.3, f1_v4 8장): one tray in ten 5 °C warmer in RT aging. The tray rule's NG count stays within 10 % (the median moves with the
    /// tray); the fixed rule's goes up. The same cells in both runs.
    /// </summary>
    [Fact]
    public void Phys_Tray_Rule_Warm()
    {
        var baseline = Judge(10_000, burr: MidBurr);
        var warm = Judge(10_000, (t, c) => t % 10 == 0 ? c with { RackC = c.RackC + 5 } : c, burr: MidBurr);
        Assert.True(baseline.Tray > 100, $"트레이 판정 불량 {baseline.Tray}건");
        Assert.InRange(warm.Tray, baseline.Tray * 0.9, baseline.Tray * 1.1);
        Assert.True(warm.Fixed > baseline.Fixed, $"고정 판정 {baseline.Fixed} → {warm.Fixed}");
    }

    /// <summary>Phys_Rest_Short: a rest of 1 h before OCV1 instead of 4 h. The tray rule stays within 10 %; the fixed rule rises several times (spec 5.3: 0.23 % → 10 %).</summary>
    [Fact]
    public void Phys_Rest_Short()
    {
        var baseline = Judge(10_000, burr: MidBurr);
        var shortRest = Judge(10_000, restH: 1.0, burr: MidBurr);
        Assert.InRange(shortRest.Tray, baseline.Tray * 0.9, baseline.Tray * 1.1);
        Assert.True(shortRest.Fixed > 5 * baseline.Fixed, $"고정 판정 {baseline.Fixed} → {shortRest.Fixed}");
        Assert.InRange((double)shortRest.Fixed / shortRest.Cells, 0.05, 0.2);
    }

    /// <summary>
    /// Phys_Crn_SameStack (spec 3.2, scoring 6장): the same stack_code gets the same draws whatever else was drawn before and whatever the rules are. Changing the
    /// particle probability changes the cause of some stacks and nothing else of any stack.
    /// </summary>
    [Fact]
    public void Phys_Crn_SameStack()
    {
        var a = new RngStreams(42);
        var b = new RngStreams(42);
        for (var i = 0; i < 1000; i++) b.Get("equipment:STK-1").NextDouble(); // other streams used in between
        b.Get("fault").NextDouble();
        var rules = P with { Short = P.Short with { ParticleP = 0.05 } };
        var changedCause = 0;
        for (var i = 0; i < 2000; i++)
        {
            var code = TrackOutUnits.Stack(1000 + i);
            var da = CellDraws.From(a.Cell(code));
            Assert.Equal(da, CellDraws.From(b.Cell(code)));
            Assert.Equal(da, CellDraws.From(a.Cell(code))); // asked again: the same, the stream is not consumed
            var x = CellTruth.Create(P, da, 6.0, 20.0, 10);
            var y = CellTruth.Create(rules, da, 6.0, 20.0, 10);
            Assert.Equal((x.R0Ohm, x.TOnH, x.DeltaUm, x.QTrueAh, x.ISd25Ma, x.SocI), (y.R0Ohm, y.TOnH, y.DeltaUm, y.QTrueAh, y.ISd25Ma, y.SocI));
            if (x.Cause != y.Cause) changedCause++;
        }
        Assert.InRange(changedCause, 40, 160); // about 4.6 % of 2,000
        var s = new RngStreams(1).Cell("STACK-0000001");
        CellDraws.From(s);
        Assert.Equal(CellDraws.DrawCount, s.Drawn);
    }

    // ───────────── P08 stack alignment: signed, two-sided (report item 5) ─────────────

    static readonly SpecLimit AlignLimits = new(1, "align_mean_um", -250, 250);

    [Fact]
    public void Alignment_is_signed_with_mean_zero()
    {
        var rng = new RngStreams(20261119);
        var instrument = rng.Get("instrument");
        const int N = 20_000;
        var v = new double[N];
        for (var i = 0; i < N; i++)
            v[i] = CellMeasures.AlignMeanUm(P, CellTruth.Create(P, CellDraws.From(rng.Cell($"STACK-A{i:D7}")), 4.0, P.Loading.NominalMgCm2, 0), Draws.Normal(instrument));
        var mean = v.Average();
        var sd = Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (N - 1));
        Assert.True(Math.Abs(mean) < 2.0, $"평균 {mean:F2}");
        Assert.InRange(v.Count(x => x < 0) / (double)N, 0.48, 0.52);
        Assert.InRange(sd, 85, 89);
    }

    [Fact]
    public void Negative_misalignment_is_judged()
    {
        var rng = new RngStreams(1);
        var c = Cell(rng, 0) with { DeltaUm = -300 };
        Assert.Equal(-300, CellMeasures.AlignMeanUm(P with { StackErrorNoiseUm = 0 }, c, 0));
        Assert.Equal("NG", LineMachine.Judge([AlignLimits], new CellReading(1, "", -300, null, null)));
        Assert.Equal("OK", LineMachine.Judge([AlignLimits], new CellReading(1, "", -250, null, null)));
        Assert.Equal("NG", LineMachine.Judge([AlignLimits], new CellReading(1, "", -250.1, null, null)));
        Assert.Equal("NG", CellJudge.Judge(AlignLimits, -300));
        Assert.Equal("OK", CellJudge.Judge(AlignLimits, -250));
    }

    [Fact]
    public void Overhang_factor_is_the_standardised_draw()
    {
        // the v1 stack error was N(100, 40) one-sided; v2 is N(0, 87). Same stack, same draws: the standardised factor is the same, so the OCV transient is too
        var v1 = P with { Stack = new(100, 40, 15, 500) };
        for (var i = 0; i < 200; i++)
        {
            var rng = new RngStreams(7);
            var a = Cell(rng, i, 4.0, v1);
            var b = Cell(rng, i);
            Assert.Equal(a.FOh, b.FOh, 9);
            Assert.Equal(a.Draws.ZOh, b.FOh, 9);
        }
    }

    [Fact]
    public void Alignment_extremes_fit_their_tags()
    {
        var c = Cell(new RngStreams(2), 0);
        var entryMean = MeasureTests.MapOf(8).CellValueEntry(8);
        var entryMax = MeasureTests.MapOf(8).CellExtraEntry(8, 1);
        foreach (var z in new[] { -6.0, 6.0 })
        {
            var cell = c with { DeltaUm = P.Stack.DeltaMeanUm + P.Stack.DeltaSdUm * z };
            Assert.Equal(P.Stack.DeltaSdUm * z, PlcUnits.ToCanonical(PlcUnits.ToRaw(CellMeasures.AlignMeanUm(P, cell, 0), entryMean), entryMean), 1);
            var worst = CellMeasures.AlignMaxAbsUm(P, cell, new RngStreams(3).Get("aux"));
            Assert.True(worst <= 3276.7, $"z={z}: {worst}");
            PlcUnits.ToRaw(worst, entryMax); // no exception: a value past the tag never gets clipped
        }
    }

    [Fact]
    public void Max_abs_draws_exactly_80_from_aux()
    {
        var aux = new RngStreams(4).Get("aux");
        var before = aux.Drawn;
        var m = CellMeasures.AlignMaxAbsUm(P, Cell(new RngStreams(5), 1), aux);
        Assert.Equal(80, aux.Drawn - before);
        Assert.True(m >= 0);
    }

    [Fact]
    public void Sheet_maximum_is_the_largest_of_forty_sheets()
    {
        var c = Cell(new RngStreams(5), 2);
        var a = new RngStreams(9).Get("aux");
        var m = CellMeasures.AlignMaxAbsUm(P, c, a);
        var b = new RngStreams(9).Get("aux");
        var expect = Enumerable.Range(0, TrackOutUnits.SheetsPerStack).Max(_ => Math.Abs(c.DeltaUm + P.Stack.SheetSdUm * Draws.Normal(b)));
        Assert.Equal(expect, m);
    }

    // ───────────── P09 Hi-pot as an insulation-resistance judgment (report item 2) ─────────────

    static readonly SpecLimit IrLimit = new(1, "ir_mohm", 200, null);

    [Fact]
    public void Hipot_ir_median_is_about_500_mohm()
    {
        var rng = new RngStreams(20261119);
        var instrument = rng.Get("instrument");
        const int N = 20_000;
        var v = new double[N];
        for (var i = 0; i < N; i++)
            v[i] = CellMeasures.HipotIrMohm(P, CellTruth.Create(P, CellDraws.From(rng.Cell($"STACK-H{i:D7}")), 4.0, P.Loading.NominalMgCm2, 0), Draws.Normal(instrument));
        Array.Sort(v);
        var median = (v[N / 2 - 1] + v[N / 2]) / 2;
        Assert.InRange(median, 480, 520);
    }

    /// <summary>The fail set is v1's (u_hp &lt; P_hipot_ng) except for cells within three noise widths of the limit, where the tester's noise can tip the reading.</summary>
    [Fact]
    public void Hipot_fail_set_matches_v1_away_from_the_limit()
    {
        var rng = new RngStreams(20261120);
        var instrument = rng.Get("instrument");
        const int N = 60_000;
        int fails = 0, compared = 0, skipped = 0;
        for (var i = 0; i < N; i++)
        {
            var burr = 4.0 + 10.0 * (i % 7) / 6.0; // 4 .. 14 um: the failure probability runs from 0.1 % to 0.19 %
            var c = CellTruth.Create(P, CellDraws.From(rng.Cell($"STACK-V{i:D7}")), burr, P.Loading.NominalMgCm2, 0);
            var ir = CellMeasures.HipotIrMohm(P, c, Draws.Normal(instrument));
            var v1Ng = c.Draws.UHp < CellMeasures.HipotNgP(P, burr);
            if (Math.Abs(Math.Log(ir / P.Hipot.IrLimitMohm)) < 3 * P.Hipot.IrNoiseLog) { skipped++; continue; }
            compared++;
            if (v1Ng) fails++;
            Assert.Equal(v1Ng ? "NG" : "OK", CellJudge.Judge(IrLimit, ir));
        }
        Assert.True(fails >= 50, $"불합격 {fails}개: 비교가 의미 있으려면 더 필요합니다");
        Assert.True(skipped < compared / 100, $"한계 근처 제외 {skipped}개 / 비교 {compared}개");
    }

    /// <summary>
    /// P22 slot 0 (OCV2) takes exactly two instrument draws, the same as before the ACIR and temperature slots came: the extras draw only from the
    /// aux stream (two each), so the OCV2 value and the instrument stream are bit for bit those of a P22 that reports OCV2 alone (determinism, replay).
    /// </summary>
    [Fact]
    public async Task Ocv2_slot_takes_two_instrument_draws_and_extras_come_from_aux()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var line = f.Line;
        Assert.Equal(["ocv2_v", "acir_mohm", "t_c"], PlcUnits.CellSlots[22]);
        var full = new RngStreams(22);
        var alone = new RngStreams(22);
        for (var n = 0; n < 3; n++)
        {
            var tray = new TrayState { Code = $"T-9998{n}", Lot = $"LOT-T-9998{n}-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
            line.Physics!.Stacked(tray, 9_000_201 + 100 * n, [new CoilStack($"COIL-C-99998{n}", 1)], 0);
            var (i0, a0) = (full.Equipment("OCV-2").Drawn, full.EquipmentAux("OCV-2").Drawn);
            var d = LineMachine.DrawSlots(line.Model, 22, PlcUnits.CellSlots[22], full.Equipment("OCV-2"), full.EquipmentAux("OCV-2"), new CellSubject(tray, 1));
            var only = LineMachine.DrawSlots(line.Model, 22, ["ocv2_v"], alone.Equipment("OCV-2"), null, new CellSubject(tray, 1));
            Assert.Equal(only[0], d[0]);                                         // the extras move no OCV2 value
            Assert.Equal(2, full.Equipment("OCV-2").Drawn - i0);                 // OCV2: two instrument draws
            Assert.Equal(4, full.EquipmentAux("OCV-2").Drawn - a0);              // ACIR and temperature: two aux draws each
            Assert.Equal(alone.Equipment("OCV-2").Drawn, full.Equipment("OCV-2").Drawn);
        }
    }

    [Fact]
    public async Task Leak_is_voltage_over_ir()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var line = f.Line;
        var streams = new RngStreams(11);
        var instrument = streams.Equipment("HIPOT-1");
        var aux = streams.EquipmentAux("HIPOT-1");
        Assert.Equal(["ir_mohm", "test_voltage_v", "leak_ua", "overhang_min_um"], PlcUnits.CellSlots[9]);
        for (var n = 0; n < 3; n++)
        {
            var tray = new TrayState { Code = $"T-9999{n}", Lot = $"LOT-T-9999{n}-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
            line.Physics!.Stacked(tray, 9_000_101 + 100 * n, [new CoilStack($"COIL-C-99999{n}", 1)], 0);
            var (i0, a0) = (instrument.Drawn, aux.Drawn);
            var d = LineMachine.DrawSlots(line.Model, 9, PlcUnits.CellSlots[9], instrument, aux, new CellSubject(tray, 1));
            Assert.Equal(d[1] / d[0], d[2]);                        // exactly, before anything is quantized
            Assert.InRange(d[1], 249, 251);                         // 250 V, noise 0.1 V
            Assert.Equal(2, instrument.Drawn - i0);                 // the IR is the one measured value: two draws
            Assert.Equal(2 + 8, aux.Drawn - a0);                    // the voltage's two, the four overhang corners' eight; the leak is arithmetic
            Assert.InRange(d[3], 100, 520);                         // the overhang minimum, µm
        }
    }

    [Fact]
    public void Hipot_extremes_fit_their_tags()
    {
        var c = Cell(new RngStreams(2), 0);
        var map = MeasureTests.MapOf(9);
        // u_hp -> 0: the worst insulation (lowest IR, highest leak); u_hp -> 1: the best (highest IR, lowest leak). Never clipped: a value past its tag would throw in ToRaw
        foreach (var u in new[] { 1e-9, 1 - 1e-12, 1 - 1e-16 })
            foreach (var z in new[] { -6.0, 0.0, 6.0 })
            {
                var cell = c with { BurrUm = 14, Draws = c.Draws with { UHp = u } };
                var ir = CellMeasures.HipotIrMohm(P, cell, z);
                var volts = CellMeasures.HipotTestVoltageV(P, new RngStreams(3).Get("aux"));
                var leak = CellMeasures.HipotLeakUa(volts, ir);
                Assert.True(double.IsFinite(ir) && ir > 0 && double.IsFinite(leak), $"u={u:R} z={z}: IR {ir}, leak {leak}");
                PlcUnits.ToRaw(ir, map.CellValueEntry(9));
                PlcUnits.ToRaw(volts, map.CellExtraEntry(9, 1));
                PlcUnits.ToRaw(leak, map.CellExtraEntry(9, 2));
                // the leak tag (×1000, 0.001 µA, carry note N10) holds 32.767 µA, IR ≥ 7.63 MΩ at 250 V: the worst cell the physics makes (about 35 MΩ, 7 µA) sits well inside
                Assert.True(leak < 32.767 / 2 && ir > 250 / 32.767 * 2, $"u={u:R} z={z}: IR {ir} MΩ, leak {leak} µA");
            }
        Assert.Equal(1000, map.CellExtraEntry(9, 2).Scale);
    }

    // ───────────── overhang at the Hi-pot/X-ray station, the dry room's dew point, aging temperatures ─────────────

    /// <summary>
    /// P09 slot 3 (report item 14): the smallest overhang of the stack's four corners, overhangBase − |delta| − cornerSd × max(z1..z4), the four corner normals
    /// from the machine's aux stream (eight draws). It is exactly that, so it sits below base − |delta| whenever the largest corner normal is positive
    /// (15 in 16 cells), 20.6 µm below on average (E[max of 4 normals] = 1.029 × 20 µm); a stack inside the ±250 µm alignment limit keeps it far above
    /// the 100 µm limit (500 − 250 − 60 ≫ 100: NG about 0).
    /// </summary>
    [Fact]
    public void Overhang_min_is_below_base_minus_abs_delta()
    {
        var rng = new RngStreams(20261120);
        var (below, n, deficit) = (0, 4000, 0.0);
        for (var i = 0; i < n; i++)
        {
            var c = Cell(rng, i);
            var aux = new RngStreams(7).Get($"aux{i}");
            var v = CellMeasures.OverhangMinUm(P, c, aux);
            Assert.Equal(8, aux.Drawn);
            var replay = new RngStreams(7).Get($"aux{i}");
            var corners = Enumerable.Range(0, 4).Select(_ => Draws.Normal(replay)).ToList();
            Assert.Equal(P.Stack.OverhangBaseUm - Math.Abs(c.DeltaUm) - P.Overhang.CornerSdUm * corners.Max(), v);
            if (v < P.Stack.OverhangBaseUm - Math.Abs(c.DeltaUm)) below++;
            deficit += P.Stack.OverhangBaseUm - Math.Abs(c.DeltaUm) - v;
            if (Math.Abs(c.DeltaUm) <= 250) Assert.True(v > 100, $"cell {i}: delta {c.DeltaUm:F1} µm, overhang {v:F1} µm");
        }
        Assert.Equal(20.0, P.Overhang.CornerSdUm);
        Assert.InRange((double)below / n, 0.92, 0.95);
        Assert.InRange(deficit / n, 19.6, 21.6);
    }

    /// <summary>The overhang tag (×10, 0.1 µm, int16) holds the physics' extremes: |delta| at ±6σ (522 µm) and a corner at +6σ give about −142 µm, never clipped.</summary>
    [Fact]
    public void Overhang_extremes_fit_their_tags()
    {
        var c = Cell(new RngStreams(2), 0);
        var entry = MeasureTests.MapOf(9).CellExtraEntry(9, 3);
        Assert.Equal(("overhang_min_um", 10.0, "um"), (entry.Characteristic, entry.Scale, entry.Unit));
        foreach (var z in new[] { -6.0, 0.0, 6.0 })
            for (var s = 0; s < 50; s++)
            {
                var cell = c with { DeltaUm = P.Stack.DeltaMeanUm + P.Stack.DeltaSdUm * z };
                var v = CellMeasures.OverhangMinUm(P, cell, new RngStreams(30 + s).Get("aux"));
                Assert.InRange(v, P.Stack.OverhangBaseUm - Math.Abs(cell.DeltaUm) - 6 * P.Overhang.CornerSdUm, P.Stack.OverhangBaseUm - Math.Abs(cell.DeltaUm) + 6 * P.Overhang.CornerSdUm);
                PlcUnits.ToRaw(v, entry); // no exception: a value past the tag never gets clipped
            }
        PlcUnits.ToRaw(P.Stack.OverhangBaseUm - 6 * P.Stack.DeltaSdUm - 6 * P.Overhang.CornerSdUm, entry);
    }

    /// <summary>
    /// The dry room's dew point (spec 6.5, simplified [가정]): −45 + 0.8 z, one value per factory hour from phys:env:dry:{hour}, so every P08 Track-out of the same
    /// hour reports the same, a line made again from the same seed reports the same, and over many hours it is −45 ± 0.8 °C, far below the −40 °C MES limit.
    /// </summary>
    [Fact]
    public void Dew_point_is_constant_within_an_hour_and_deterministic()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var again = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var ph = line.Physics!;
        Assert.Equal(ph.DewPointC(7200), ph.DewPointC(7200 + 3599));
        Assert.Equal(ph.DewPointC(7200), again.Physics!.DewPointC(7250));
        Assert.NotEqual(ph.DewPointC(7200), ph.DewPointC(7200 + 3600));
        var hours = Enumerable.Range(0, 5000).Select(h => ph.DewPointC(h * 3600L)).ToList();
        var mean = hours.Average();
        var sd = Math.Sqrt(hours.Sum(v => (v - mean) * (v - mean)) / (hours.Count - 1));
        Assert.InRange(mean, -45.05, -44.95);
        Assert.InRange(sd, 0.77, 0.83);
        Assert.All(hours, v => Assert.True(v < -40, $"{v}"));
    }

    /// <summary>
    /// The aging summaries' temperatures (spec 6.5): P13 25 + N(0, 0.5) [E] and P16 the chamber's 60 + N(0, 0.5), each from the tray's own stream for that
    /// operation; P21 the tray's hidden rack temperature (TrayConditions.RackC, what its OCV2 drop already reads). Minimum and maximum ±0.3 °C [E]. Asked again,
    /// the same values.
    /// </summary>
    [Fact]
    public void Aging_temperatures_follow_their_chamber()
    {
        var line = FactoryLine.Create(ScenarioConfig.Named("line1-ci", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);
        var ph = line.Physics!;
        var avg = new Dictionary<int, List<double>> { [13] = [], [16] = [], [21] = [] };
        for (var t = 0; t < 2000; t++)
        {
            var tray = new TrayState { Code = $"T-{t:D5}", Lot = $"LOT-T-{t:D5}-000001", Positions = [1] };
            foreach (var op in avg.Keys)
            {
                var a = ph.ChamberTemps(tray, op);
                Assert.Equal(a, ph.ChamberTemps(tray, op));
                Assert.Equal((a.AvgC - 0.3, a.AvgC + 0.3), (a.MinC, a.MaxC));
                avg[op].Add(a.AvgC);
            }
            Assert.Equal(ph.Conditions(tray).RackC, ph.ChamberTemps(tray, 21).AvgC);
        }
        Assert.InRange(avg[13].Average(), 24.95, 25.05);
        Assert.InRange(avg[16].Average(), 59.95, 60.05);
        Assert.InRange(avg[21].Average(), 24.9, 25.1);
        Assert.Throws<ArgumentOutOfRangeException>(() => ph.ChamberTemps(new TrayState { Code = "T-1", Lot = "LOT-T-1" }, 14));
    }

    /// <summary>
    /// The P09 leak reads its inputs by the slots PlcUnits.CellSlots gives ir_mohm and test_voltage_v (carry note N8), never by a fixed index, and refuses to compute
    /// without them. An ArraySegment of the slots drawn so far is what LineMachine.DrawSlots passes (N9).
    /// </summary>
    [Fact]
    public async Task Leak_needs_its_named_inputs()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var aux = new RngStreams(12).EquipmentAux("HIPOT-1");
        Assert.Equal(250.0 / 500.0, f.Line.Model.Measure(9, "leak_ua", aux, null, new ArraySegment<double>([500.0, 250.0, 99.0], 0, 2)));
        Assert.Throws<InvalidOperationException>(() => f.Line.Model.Measure(9, "leak_ua", aux, null, [500.0]));
        Assert.Throws<InvalidOperationException>(() => f.Line.Model.Measure(9, "leak_ua", aux, null));
        Assert.Equal(0, aux.Drawn);
    }

    /// <summary>A burr's short probability (spec 4.4 table) and the Hi-pot NG probability (4.8).</summary>
    [Theory]
    [InlineData(7.0, 0.0012)]
    [InlineData(7.5, 0.0045)]
    [InlineData(8.0, 0.0146)]
    [InlineData(10.0, 0.120)]
    [InlineData(14.0, 0.360)]
    public void Burr_short_probability_matches_the_table(double burr, double p) => Assert.InRange(CellTruth.BurrShortP(P, burr), p * 0.95, p * 1.05);

    /// <summary>
    /// The physics' share of the NG budget (J25, measureNote 4.3 %): P08, P09, P15, P18 within 15 % of their targets (25 % below 0.3 %), P22 near 0.2 % (it comes
    /// from the short model, not from a fitted limit: 0.1 % to 0.35 %), each judged the way the machine writes it and MES judges it. P22's NG is the tester's
    /// range (ocv2_v) or MES's tray rule (OcvJudge, Task 7), the union, as the Track-out stores it.
    /// </summary>
    [Fact]
    public void Physics_ng_rates_near_targets()
    {
        var limits = MeasureTests.SeedLimits();
        var p15 = MeasureTests.SeedLimitRows().Where(x => x.Op == 15).Select(x => x.Limit).ToList(); // end_v and max_temp_c, extras 1 and 2 (0019)
        var rack = MeasureTests.MapOf(15);
        var rng = new RngStreams(20261109);
        var instrument = rng.Get("instrument");
        var aux = rng.Get("aux"); // P15's temperature and efficiency: the instrument stream is the same as before they came
        var ng = new Dictionary<int, int> { [8] = 0, [9] = 0, [15] = 0, [18] = 0, [22] = 0 };
        const int Trays = 8000;
        for (var t = 0; t < Trays; t++)
        {
            var tray = TrayConditions.Create(P, rng.Fresh($"phys:tray:T{t}"), rng.Fresh($"phys:lot:L{t / 50}"));
            var pairs = new List<OcvPair>();
            for (var pos = 1; pos <= 24; pos++)
            {
                var c = CellTruth.Create(P, CellDraws.From(rng.Cell($"STACK-N{t * 24 + pos:D7}")), MidBurr,
                    Electrode.Coil(P, Electrode.Roll(P, Electrode.Batch(P, rng.Fresh($"b{t / 30}")), rng.Fresh($"r{t / 30}")), rng.Fresh($"c{t / 30}")), 0);
                double Q(int op, double v) => PlcUnits.Quantize(v, MeasureTests.MapOf(op).CellValueEntry(op));
                if (CellJudge.Judge(limits[8], Q(8, CellMeasures.AlignMeanUm(P, c, Draws.Normal(instrument)))) == "NG") ng[8]++;
                if (CellJudge.Judge(limits[9], Q(9, CellMeasures.HipotIrMohm(P, c, Draws.Normal(instrument)))) == "NG") ng[9]++;
                // with the charger channel's bias as the rack adds it: 12 racks × 28 slots, the tray's position. P15 judges the formation step summary
                //: the end voltage (from the charge without the bias, G8) and the highest temperature, every slot written in its tag
                var bias = CellMeasures.ChannelBiasAh(P, rng.Fresh($"phys:channel:RACK-{t % 12 + 1:D2}:{t / 12 % 28 + 1}:{pos}"));
                var step = FormationModel.Step(P, c, Draws.Normal(instrument), aux);
                var formation = new CellReading(pos, "", Q(15, step.ChargeAh + bias), PlcUnits.Quantize(step.EndV, rack.CellExtraEntry(15, 1)),
                    PlcUnits.Quantize(step.MaxTempC, rack.CellExtraEntry(15, 2)), PlcUnits.Quantize(step.CoulombicEff, rack.CellExtraEntry(15, 3)), null);
                if (LineMachine.Judge(p15, formation) == "NG") ng[15]++;
                if (CellJudge.Judge(limits[18], Q(18, CellMeasures.CapacityAh(P, 18, c, Draws.Normal(instrument)) + bias)) == "NG") ng[18]++;
                var (o1, o2) = Read(c, tray, Nominal, instrument);
                pairs.Add(new OcvPair(pos, Q(20, o1 / 1000), Q(22, o2 / 1000)));
            }
            var mes = OcvJudge.Judge(pairs, [], MeasureTests.SeedOcvDropUsl(), 7.0);
            ng[22] += pairs.Count(c => CellJudge.Judge(limits[22], c.Ocv2V) == "NG" || mes[c.Pos].Result == "NG");
        }
        const double Cells = Trays * 24.0;
        var report = string.Join("\n", ng.Select(x => $"P{x.Key:00} {x.Value / Cells:P3}"));
        foreach (var (op, target) in new[] { (8, 0.004), (9, 0.001), (15, 0.012), (18, 0.008) })
            Assert.True(Math.Abs(ng[op] / Cells - target) <= target * (target < 0.003 ? 0.25 : 0.15), report);
        Assert.InRange(ng[22] / Cells, 0.001, 0.0035);
        Assert.Equal("ocv2_v", limits[22].Characteristic);
    }

    /// <summary>
    /// Final review item 3: the grade on line 1's time scale, at model level. line1-ci shortens the P20→P22 wait 100 times, so its K is about 100 times line 1's and
    /// every cell is C there (ruling F3); the line1 split has never been measured on a running line (that needs the demo reseed). Here the cells are made and read
    /// as in Physics_ng_rates_near_targets, with line 1's OCV times (Nominal: OCV1 35.2 h, OCV2 203.2 h, 7 days apart), the P18 discharge with its capacity noise
    /// and the charger channel's bias, the P22 ACIR from the cell's truth (cell:{stack}:x) with the meter's noise, and K = MES's OcvJudge KValue over 7 days.
    /// The cells that pass P18 (CAP_LOW) and P22 (OCV range and MES's drop) are graded with the seed bins (SeedTests.Grade_bins_are_seeded; A needs at least
    /// 80.0 Ah, the design capacity mean [가정], which about 41 % of the cells reach). The split is non-degenerate: A and B each hold at least 20 % of the graded cells and C at least 0.5 %.
    /// The figures are a model-level [E 계산], not a line measurement (docs/measurements/m1.md).
    /// </summary>
    [Fact]
    public void Line1_time_scale_grades_split_into_a_b_and_c()
    {
        GradeBin[] bins = [new("A", 1, 80.0, 0.55, 0.60), new("B", 2, 79.0, 0.65, 0.80), new("C", 3, null, null, null)];
        var limits = MeasureTests.SeedLimits();
        var rng = new RngStreams(20261120);
        var (instrument, aux) = (rng.Get("instrument"), rng.Get("aux22"));
        var grades = new Dictionary<string, int> { ["A"] = 0, ["B"] = 0, ["C"] = 0 };
        var (kA, acirA, ahA) = (0, 0, 0);
        const int Trays = 2000;
        for (var t = 0; t < Trays; t++)
        {
            var tray = TrayConditions.Create(P, rng.Fresh($"phys:tray:T{t}"), rng.Fresh($"phys:lot:L{t / 50}"));
            var cells = new List<(int Pos, double Ah, double Acir, OcvPair Ocv)>();
            for (var pos = 1; pos <= 24; pos++)
            {
                var stack = $"STACK-G{t * 24 + pos:D7}";
                var c = CellTruth.Create(P, CellDraws.From(rng.Cell(stack)), MidBurr,
                    Electrode.Coil(P, Electrode.Roll(P, Electrode.Batch(P, rng.Fresh($"b{t / 30}")), rng.Fresh($"r{t / 30}")), rng.Fresh($"c{t / 30}")), 0);
                double Q(int op, double v) => PlcUnits.Quantize(v, MeasureTests.MapOf(op).CellValueEntry(op));
                var bias = CellMeasures.ChannelBiasAh(P, rng.Fresh($"phys:channel:RACK-{t % 12 + 1:D2}:{t / 12 % 28 + 1}:{pos}"));
                var ah = Q(18, CellMeasures.CapacityAh(P, 18, c, Draws.Normal(instrument)) + bias);
                var acir = CellMeasures.AcirMohm(P, CellTruthX.Create(P, rng.Fresh($"cell:{stack}:x")), aux);
                var (o1, o2) = Read(c, tray, Nominal, instrument);
                cells.Add((pos, ah, acir, new OcvPair(pos, Q(20, o1 / 1000), Q(22, o2 / 1000))));
            }
            var mes = OcvJudge.Judge([.. cells.Select(x => x.Ocv)], [], MeasureTests.SeedOcvDropUsl(), (Nominal.Ocv2H - Nominal.Ocv1H) / 24);
            foreach (var x in cells)
            {
                if (CellJudge.Judge(limits[18], x.Ah) == "NG" || CellJudge.Judge(limits[22], x.Ocv.Ocv2V) == "NG" || mes[x.Pos].Result == "NG") continue;
                var k = mes[x.Pos].KValue;
                grades[GradeRule.Grade(bins, x.Ah, x.Acir, k)!]++;
                if (k <= 0.60) kA++;
                if (x.Acir <= 0.55) acirA++;
                if (x.Ah >= 80.0) ahA++;
            }
        }
        var graded = grades.Values.Sum();
        var report = $"line1 time scale, {graded} graded cells: A {grades["A"]} ({grades["A"] / (double)graded:P1}), B {grades["B"]} ({grades["B"] / (double)graded:P1}), " +
                     $"C {grades["C"]} ({grades["C"] / (double)graded:P1}); A conditions met: discharge >= 80.0 Ah {ahA / (double)graded:P1}, ACIR <= 0.55 {acirA / (double)graded:P1}, K <= 0.60 {kA / (double)graded:P1}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        if (Environment.GetEnvironmentVariable("PL_PHYSICS_REPORT") is { Length: > 0 } file) File.AppendAllText(file, report + "\n\n");
        Assert.True(graded > Trays * 24 * 0.95, report);
        // non-degenerate: every grade occurs, A and B are each a large share, C (discharge below 79 Ah or K/ACIR over B's bounds) a small but real one
        Assert.True(grades["A"] >= graded * 0.20 && grades["B"] >= graded * 0.20 && grades["C"] >= graded * 0.005, report);
    }

    /// <summary>
    /// spec 9장: tool.burr and the hidden state live in FactorySim.Physics, which no MES-side project may reference, directly or through another project, so
    /// MES code that named them would not compile. Read from the project files, the build's own graph.
    /// </summary>
    [Fact]
    public void Hidden_state_is_not_referenceable_from_mes()
    {
        var src = Path.Combine(Path.GetDirectoryName(Db.Tests.TestDb.MigrationsDir)!, "..", "src");
        IEnumerable<string> Refs(string project)
        {
            var file = Path.Combine(src, project, project + ".csproj");
            return XDocument.Load(file).Descendants("ProjectReference").Select(r => Path.GetFileNameWithoutExtension(r.Attribute("Include")!.Value.Replace('\\', '/')));
        }
        HashSet<string> Closure(string project)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var todo = new Stack<string>([project]);
            while (todo.TryPop(out var p))
                foreach (var r in Refs(p))
                    if (seen.Add(r)) todo.Push(r);
            return seen;
        }
        foreach (var mes in new[] { "Plant.Mes", "Plant.Api", "Eap.Gateway", "Ops.Console", "ProvingLine.Contracts" })
        {
            var closure = Closure(mes);
            Assert.DoesNotContain("FactorySim.Physics", closure);
            Assert.DoesNotContain("FactorySim", closure);
        }
        Assert.Contains("FactorySim.Physics", Closure("FactorySim"));
        Assert.Empty(Refs("FactorySim.Physics")); // it reaches nothing of the repository either
        Assert.DoesNotContain(typeof(CellJudge).Assembly.GetReferencedAssemblies(), a => a.Name is "FactorySim.Physics" or "FactorySim");
    }

    /// <summary>The physics model takes two instrument draws per value, like SimpleDistributionModel, whatever the operation (P08's largest sheet offset takes 80 from the aux stream, P09's overhang 8).</summary>
    [Fact]
    public async Task Physics_value_always_takes_two_draws()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var line = f.Line;
        var physics = line.Physics!;
        var tray = new TrayState { Code = "T-99999", Lot = "LOT-T-99999-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
        physics.Stacked(tray, 9_000_001, [new CoilStack("COIL-C-999999", 1)], 0);
        var s = new RngStreams(3).Get("x");
        var earlier = new Dictionary<int, List<double>>();
        foreach (var m in line.Config.Measure)
        {
            var sofar = earlier.TryGetValue(m.Op, out var l) ? l : earlier[m.Op] = [];
            sofar.Add(line.Model.Measure(m.Op, m.Characteristic, s, new CellSubject(tray, 1, "RACK-01", 1), sofar)); // a charger channel for P14/P15/P18/P19
        }
        // the exceptions: P08's largest sheet offset (40 sheets, two draws each, from the aux stream in the line, Max_abs_draws_exactly_80_from_aux), P09's leak and
        // P15's end voltage, and P12's post-fill weight (P2 Task 6, kind sum) (arithmetic on the values before them, no draw), P09's smallest overhang (four corner
        // normals, eight draws from the aux stream in the line)
        Assert.Equal(line.Config.Measure.Sum(m => m.Characteristic switch
        {
            "align_max_abs_um" => 2 * CellMeasures.SheetsPerStack,
            "overhang_min_um" => 8,
            "leak_ua" or "end_v" or "post_weight_g" => 0,
            _ => 2,
        }), s.Drawn);
        Assert.Equal(PhysicsMeasurementModel.Ops.Order(), line.Config.Measure.Select(m => m.Op).Where(PhysicsMeasurementModel.Ops.Contains).Distinct().Order());
        Assert.Equal(TrackOutUnits.SheetsPerStack, CellMeasures.SheetsPerStack);
    }

    // ───────────── electrode measurements (P01~P07) ─────────────

    static RollLoadingSummary LoadingOf(long seed, string roll, double lRoll = 20.0) => ElectrodeMeasures.Loading(P, lRoll, new RngStreams(seed).Fresh($"phys:roll:{roll}:profile"));

    /// <summary>
    /// The coating gauge scans the mother roll every 3 s at 60 m/min: 3,000 m / 3 m = 1,000 profiles [E 계산]. The same roll name gives the same summary (a stream
    /// of its own, Fresh), another roll another one; each profile takes four draws (the roll's profile spread, then the gauge noise).
    /// </summary>
    [Fact]
    public void Loading_summary_has_1000_profiles_and_is_deterministic()
    {
        Assert.Equal(1000, ElectrodeMeasures.ProfileCount(P));
        var a = LoadingOf(1, "MR-C-000001");
        Assert.Equal(a, LoadingOf(1, "MR-C-000001"));
        Assert.NotEqual(a, LoadingOf(1, "MR-C-000002"));
        Assert.NotEqual(a, LoadingOf(2, "MR-C-000001"));
        Assert.Equal(1000, a.Profiles);
        Assert.True(a.Min < a.Mean && a.Mean < a.Max);
        Assert.InRange(a.Sd, 0.09, 0.115);                               // sqrt(0.10² + 0.02²) = 0.102
        Assert.Equal(0, a.NgLengthM % 3);                                // profiles × 3 m
        var s = new RngStreams(1).Fresh("x");
        ElectrodeMeasures.Loading(P, 20.0, s);
        Assert.Equal(4 * 1000, s.Drawn);
        // the profile length and the coil are the line's: the physics file repeats them (FactorySim.Physics references nothing)
        Assert.Equal(NewLots.MotherRollM, P.Coater.RollLengthM);
        Assert.Equal(NewLots.CoilSheets, P.Notcher.TabsPerCoil);
    }

    /// <summary>The mean of 1,000 profiles sits on the roll's hidden loading: within 0.02 mg/cm² (the gauge's 2σ) for 99 % of rolls and more.</summary>
    [Fact]
    public void Loading_mean_tracks_the_hidden_roll_loading()
    {
        var rolls = Enumerable.Range(1, 300).Select(i => (L: 19.92 + 0.08 * (i % 3), S: LoadingOf(5, $"MR-C-{i:D6}", 19.92 + 0.08 * (i % 3)))).ToList();
        Assert.True(rolls.Count(r => Math.Abs(r.S.Mean - r.L) < 0.02) >= 0.99 * rolls.Count);
        // the NG length counts profiles more than 0.4 from the nominal 20.0: a roll at 20.6 is mostly out, one at 20.0 almost all in
        Assert.True(LoadingOf(5, "MR-C-999999", 20.6).NgLengthM > 2000);
        Assert.True(LoadingOf(5, "MR-C-999999", 20.0).NgLengthM < 30);
    }

    /// <summary>Calendered thickness per side = 10 × loading / (true density × (1 − ε)): 20 mg/cm², ε 0.30, 4.85 g/cm³ → 58.9 µm; before calendering 10 × 20 / 2.5 = 80 µm.</summary>
    [Fact]
    public void Calendered_thickness_follows_loading_and_porosity()
    {
        Assert.Equal(58.9, ElectrodeMeasures.CalenderedThicknessUm(P, 20.0, 0.30), 0.1);
        Assert.Equal(80.0, ElectrodeMeasures.CoatThicknessUm(P, 20.0), 1e-9);
        Assert.Equal(30.0, ElectrodeMeasures.PorosityPct(0.30), 1e-9);
        Assert.Equal(4.85 * 0.7, ElectrodeMeasures.DensityGCm3(P, 0.30), 1e-9);
        Assert.True(ElectrodeMeasures.CalenderedThicknessUm(P, 20.0, 0.32) > ElectrodeMeasures.CalenderedThicknessUm(P, 20.0, 0.30));
        Assert.True(ElectrodeMeasures.CalenderedThicknessUm(P, 20.4, 0.30) > ElectrodeMeasures.CalenderedThicknessUm(P, 20.0, 0.30));
        // ε ~ N(0.30, 0.01) (spec 3.1): two draws
        var s = new RngStreams(1).Fresh("phys:roll:MR-C-000001:eps");
        var eps = Enumerable.Range(0, 2000).Select(_ => ElectrodeMeasures.Porosity(P, s)).ToList();
        Assert.Equal(4000, s.Drawn);
        Assert.Equal(0.30, eps.Average(), 0.002);
    }

    /// <summary>
    /// The other electrode values: P01 solids N(72, 0.6) then viscosity N(10,000, 1,000) from the batch's qc stream (two draws each), P05 width N(300.0, 0.05),
    /// P06 moisture N(250, 30), P07 the coil's tab CCD NG count ~ Binomial(30,000, 5e-5) from one draw (mean 1.5).
    /// </summary>
    [Fact]
    public void Batch_slit_dryer_and_notcher_values_have_their_distributions()
    {
        var rng = new RngStreams(11);
        var mix = Enumerable.Range(1, 3000).Select(i => { var q = rng.Fresh($"phys:batch:BATCH-C-{i:D6}:qc"); return (S: ElectrodeMeasures.SolidPct(P, q), V: ElectrodeMeasures.ViscosityCp(P, q), N: q.Drawn); }).ToList();
        Assert.All(mix, m => Assert.Equal(4, m.N));
        Assert.Equal(72.0, mix.Average(m => m.S), 0.05);
        Assert.Equal(10_000, mix.Average(m => m.V), 60.0);
        Assert.Equal(300.0, Enumerable.Range(1, 2000).Average(i => ElectrodeMeasures.WidthMm(P, rng.Fresh($"phys:roll:MR-C-{i:D6}:slit"))), 0.005);
        Assert.Equal(250, Enumerable.Range(1, 2000).Average(i => ElectrodeMeasures.MoisturePpm(P, rng.Fresh($"phys:batch:DRY-{i:D6}:qc"))), 2.5);
        var tabs = Enumerable.Range(1, 4000).Select(i => ElectrodeMeasures.TabNgCount(P, rng.Fresh($"phys:coil:COIL-C-{i:D6}:ccd"))).ToList();
        Assert.Equal(1.5, tabs.Average(), 0.1);
        Assert.All(tabs, n => Assert.InRange(n, 0, 15));
        var one = rng.Fresh("one");
        ElectrodeMeasures.TabNgCount(P, one);
        Assert.Equal(1, one.Drawn);
    }

    // ───────────── ACIR truth, measuring temperatures, OCV in 10 µV, charger channel bias (report items 8, 18) ─────────────

    /// <summary>
    /// The 26 hidden draws of cell:{stack_code} are those of the code before Task 3, bit for bit (a fingerprint of 50 stacks' draws and four values made from them):
    /// the cell's new hidden value, its ACIR truth, comes from a stream of its own, cell:{stack_code}:x, and reading it moves nothing of the 26. The hash was computed
    /// on the commit before Task 3 (da86fd7) with the same loop. Those values go through Math.Log, Math.Cos and Math.Exp, whose last bit is the platform's own
    /// (macOS arm64 and the Linux x64 CI runner differ), so that hash is checked on macOS arm64 only, where it was made. The order itself is checked everywhere
    /// by the raw fractions the stream hands out, which are exact (53-bit integers scaled by 2^-53): their hash was taken on macOS arm64 (2026-11-20),
    /// with the derived-value hash passing on the same run, so it is the same order.
    /// </summary>
    [Fact]
    public void Hidden_draw_order_is_unchanged()
    {
        var rng = new RngStreams(7);
        var text = new System.Text.StringBuilder();
        var raw = new System.Text.StringBuilder();
        for (var i = 0; i < 50; i++)
        {
            var code = TrackOutUnits.Stack(5_000 + i);
            var seen = new RecordingSource(rng.Cell(code));
            var before = CellDraws.From(seen);
            foreach (var u in seen.Fractions) raw.Append(u.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
            var x = CellTruthX.Create(P, rng.Fresh($"cell:{code}:x"));
            var d = CellDraws.From(rng.Cell(code));
            Assert.Equal(before, d);
            var c = CellTruth.Create(P, d, 6.0, 20.0, 10);
            foreach (var v in new[] { d.UB, d.UP, d.UProg, d.USc, d.UFin, d.UHp, d.ZR, d.ZOn, d.ZTau, d.ZSd, d.ZOh, d.ZRet, d.ZLc, d.ZQ, d.ULow, d.ULowMag, d.ZSoc, c.QTrueAh, c.ISd25Ma, c.DeltaUm, c.SocI })
                text.Append(v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
            Assert.InRange(x.AcirTrueMohm, 0.2, 0.8);
        }
        var rawHash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw.ToString())));
        Assert.Equal("669e2a047f59f3f23207e4f97a2a75d1e33309573cc5c9264026e6fa6973971f", rawHash);
        if (OperatingSystem.IsMacOS() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
            Assert.Equal("ce7beb25434c205b0e97f68bc3e46d98063f24fe1df7b5065fbed2e64ed69195", Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()))));
        var s = rng.Cell("STACK-0000001");
        CellDraws.From(s);
        Assert.Equal(26, s.Drawn);
        var xs = rng.Fresh("cell:STACK-0000001:x");
        CellTruthX.Create(P, xs);
        Assert.Equal(CellTruthX.DrawCount, xs.Drawn);
    }

    /// <summary>
    /// P20 and P22 read the same cell's ACIR truth, each with its own meter noise N(0, 0.002 mΩ) [E] from its aux stream: over 5,000 cells the spread of
    /// P20 − P22 is √2 × 0.002 ≈ 0.0028 mΩ, while the cells themselves spread 0.03 mΩ around 0.50. On the line both slots come from the physics.
    /// </summary>
    [Fact]
    public async Task Acir_reads_the_same_truth_at_p20_and_p22()
    {
        var rng = new RngStreams(31);
        var (aux20, aux22) = (rng.Get("aux20"), rng.Get("aux22"));
        var cells = Enumerable.Range(0, 5000).Select(i => CellTruthX.Create(P, rng.Fresh($"cell:{TrackOutUnits.Stack(1 + i)}:x"))).ToList();
        var diff = cells.Select(x => CellMeasures.AcirMohm(P, x, aux20) - CellMeasures.AcirMohm(P, x, aux22)).ToList();
        static double Sd(IReadOnlyList<double> v) { var m = v.Average(); return Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Count - 1)); }
        Assert.InRange(Sd(diff), 0.0025, 0.0032);
        Assert.InRange(cells.Average(x => x.AcirTrueMohm), 0.498, 0.502);
        Assert.InRange(Sd([.. cells.Select(x => x.AcirTrueMohm)]), 0.028, 0.032);
        Assert.Equal((10_000L, 10_000L), (aux20.Drawn, aux22.Drawn)); // two draws per reading

        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var line = f.Line;
        Assert.Equal(["ocv1_v", "acir_mohm", "t_c"], PlcUnits.CellSlots[20]);
        var streams = new RngStreams(5);
        for (var n = 0; n < 3; n++)
        {
            var tray = new TrayState { Code = $"T-9997{n}", Lot = $"LOT-T-9997{n}-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
            line.Physics!.Stacked(tray, 9_000_301 + 100 * n, [new CoilStack($"COIL-C-99997{n}", 1)], 0);
            var truth = line.Physics.TruthX(tray, 1).AcirTrueMohm;
            var conditions = line.Physics.Conditions(tray);
            var p20 = LineMachine.DrawSlots(line.Model, 20, PlcUnits.CellSlots[20], streams.Equipment("OCV-1"), streams.EquipmentAux("OCV-1"), new CellSubject(tray, 1));
            var p22 = LineMachine.DrawSlots(line.Model, 22, PlcUnits.CellSlots[22], streams.Equipment("OCV-1"), streams.EquipmentAux("OCV-1"), new CellSubject(tray, 1));
            Assert.InRange(p20[1] - truth, -0.012, 0.012);   // 6 σ of the meter noise
            Assert.InRange(p22[1] - truth, -0.012, 0.012);
            Assert.InRange(p20[2] - conditions.T1C, -0.6, 0.6); // P20 reads T1, P22 T2, each with the sensor's N(0, 0.1 degC)
            Assert.InRange(p22[2] - conditions.T2C, -0.6, 0.6);
        }
    }

    /// <summary>
    /// A charger channel (rack, rack slot, tray position) has one fixed bias, channelSdAh × z from phys:channel:{rack}:{slot}:{pos}: the same channel asked twice
    /// gives the same value, the next position another; over the 12 × 28 × 24 channels of line 1 they spread 0.10 Ah. It is added to what P14, P15, P18 and P19
    /// report (the cell's hidden capacity is untouched), so a cell's capacity values move by its channel's bias and nothing else.
    /// </summary>
    [Fact]
    public async Task Channel_bias_is_fixed_per_channel()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var physics = f.Line.Physics!;
        Assert.Equal(physics.ChannelBiasAh("RACK-03", 7, 12), physics.ChannelBiasAh("RACK-03", 7, 12));
        Assert.NotEqual(physics.ChannelBiasAh("RACK-03", 7, 12), physics.ChannelBiasAh("RACK-03", 7, 13));
        var all = (from r in Enumerable.Range(1, 12) from s in Enumerable.Range(1, 28) from p in Enumerable.Range(1, 24) select physics.ChannelBiasAh($"RACK-{r:D2}", s, p)).ToList();
        Assert.Equal(12 * 28 * 24, all.Count);
        var mean = all.Average();
        Assert.InRange(Math.Sqrt(all.Sum(x => (x - mean) * (x - mean)) / (all.Count - 1)), 0.09, 0.11);

        var tray = new TrayState { Code = "T-99960", Lot = "LOT-T-99960-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
        physics.Stacked(tray, 9_000_401, [new CoilStack("COIL-C-999960", 1)], 0);
        foreach (var op in new[] { 14, 15, 18, 19 })
        {
            var (a, b) = (new RngStreams(9).Get("i"), new RngStreams(9).Get("i"));
            var on3 = f.Line.Model.Measure(op, PlcUnits.CellCharacteristic(op)!, a, new CellSubject(tray, 1, "RACK-03", 7));
            var on4 = f.Line.Model.Measure(op, PlcUnits.CellCharacteristic(op)!, b, new CellSubject(tray, 1, "RACK-04", 7));
            Assert.Equal(physics.ChannelBiasAh("RACK-03", 7, 1) - physics.ChannelBiasAh("RACK-04", 7, 1), on3 - on4, 9);
            Assert.Equal(2, a.Drawn); // the bias is not the instrument's: still two draws
        }
        Assert.Throws<InvalidOperationException>(() => f.Line.Model.Measure(15, "charge_ah", new RngStreams(9).Get("i"), new CellSubject(tray, 1))); // no channel: refused, never guessed
    }

    /// <summary>
    /// OCV in 10 µV (Hioki BT3562A 6 V range resolution [V]): OCV-1 writes volts × 100,000, so 3.55012 V is 355,012 counts in the int32 cell word and comes back
    /// the same double; the MES drop limit 0.0024 V is 240 counts of that scale (pure arithmetic: ocv_drop_v has no PLC word since P1 Task 7). OCV-2 keeps µV.
    /// </summary>
    [Fact]
    public void Ocv_scale_is_10_microvolts()
    {
        Assert.Equal(100_000, PlcUnits.OcvScale);
        var ocv1 = MeasureTests.MapOf(20);
        Assert.Equal(355_012L, PlcUnits.ToRaw(3.55012, ocv1.CellValueEntry(20)));
        Assert.Equal(3.55012, PlcUnits.Quantize(3.55012, ocv1.CellValueEntry(20)));
        Assert.Equal(new PlcScale(100_000, "V"), ocv1.Scales["ocv2_v"]);
        Assert.Equal(240L, PlcUnits.ToRaw(0.0024, ocv1.LimitEntry("ocv_drop_v")));
        Assert.Equal(new PlcScale(1, "uV"), FactorySim.Line.LineConfig.Load(FactorySim.Line.LineConfig.PathFor("line1")).Equipment.First(e => e.Code == "OCV-2").Map!.Scales["ocv1_v"]);
    }

    /// <summary>
    /// No tag of P20 or P22 clips at the physics' extremes (global constraint: ToRaw refuses, never clips): OCV at SoC ± 6σ with every term at 6σ fits the int32
    /// cell word at ×100,000 (and µV on OCV-2), ACIR truth ± 8σ plus 6σ of noise fits the ×1000 mΩ int16 extra (32.767 mΩ), the measuring temperature ± 6σ the
    /// ×100 degC int16 (327.67 °C), and the capacities with a ±6σ channel bias their ×1000 Ah int32 words.
    /// </summary>
    [Fact]
    public void Ocv_acir_and_capacity_extremes_fit_their_tags()
    {
        var config = FactorySim.Line.LineConfig.Load(FactorySim.Line.LineConfig.PathFor("line1"));
        // OCV at SoC + 6σ, plus a margin for every other OCV term (relaxation, lot k, overhang, temperature, read noise) at its extreme: together they stay in
        // millivolts, so 0.1 V covers them many times over [가정]
        const double otherOcvTermsMarginV = 0.1;
        var ocvHighV = P.Ocv.OcvAtTargetV + 6 * P.Ocv.DVdSocV * P.Ocv.SocSd + otherOcvTermsMarginV;
        foreach (var code in new[] { "OCV-1", "OCV-2" })
        {
            var map = config.Equipment.First(e => e.Code == code).Map!;
            foreach (var op in new[] { 20, 22 })
                foreach (var v in new[] { 0.0, 2.5, ocvHighV, 4.5 })
                    PlcUnits.ToRaw(v, map.CellValueEntry(op));
            foreach (var op in new[] { 20, 22 })
            {
                foreach (var z in new[] { -8.0, 8.0 })
                    foreach (var e in new[] { -6.0, 6.0 })
                    {
                        var acir = CellMeasures.AcirMohm(P, new CellTruthX(P.Acir.MeanMohm + P.Acir.SdMohm * z), new FixedNormal(e));
                        Assert.True(acir > 0, $"ACIR {acir}");
                        PlcUnits.ToRaw(acir, map.CellExtraEntry(op, 1));
                    }
                foreach (var t in new[] { P.Temps.MeasureMeanC - 6 * P.Temps.MeasureSdC - 0.6, P.Temps.MeasureMeanC + 6 * P.Temps.MeasureSdC + 0.6, -40.0, 85.0 })
                    PlcUnits.ToRaw(t, map.CellExtraEntry(op, 2));
            }
        }
        var c = Cell(new RngStreams(2), 0);
        var rack = config.Equipment.First(e => e.Code == "RACK-01").Map!;
        foreach (var op in new[] { 14, 15, 18, 19 })
            foreach (var bias in new[] { -6 * P.Channel.SdAh, 6 * P.Channel.SdAh })
                PlcUnits.ToRaw(CellMeasures.CapacityAh(P, op, c, 6) + bias, rack.CellValueEntry(op));
    }

    // ───────────── the formation step summary (report item 9) ─────────────

    /// <summary>The P15 rule before 0019: the formation charge judged from below, lsl 89.3 Ah (seed line1.sql until P2 Task 4), slot 0.</summary>
    static readonly SpecLimit OldChargeLimit = new(0, "charge_ah", 89.3, null, 0);

    /// <summary>
    /// FORM_V_FAULT is judged on the end voltage now (lsl 4.191 V, 1 mV tag), not on the charge: over 20,000 cells made as the line makes them, the voltage rule
    /// (end_v as RACK-01 writes it, the seed row) and the old charge rule (charge_ah with the charger channel's bias as the rack writes it, lsl 89.3 Ah) give the
    /// same judgment to at least 99.5 % of the cells, cell by cell (carry note C9: per-cell agreement, not the overlap of the two NG sets). The bias is an
    /// instrument error on the Ah and never enters the end voltage (ruling G8), so it is the only real source of disagreement: physics formation.chargeSdAh puts
    /// 89.3 Ah at 4.1905 V, where the 1 mV tag rounds up to the lsl, so without the bias the two rules differ only where the 1 mAh charge step and the 1 mV step
    /// part (a few cells in 100,000). Both agreements, and the NG-set overlap, are in the message.
    /// </summary>
    [Fact]
    public void Form_v_fault_set_matches_the_old_charge_rule()
    {
        var rack = MeasureTests.MapOf(15);
        var endV = MeasureTests.SeedLimitRows().Single(x => x.Op == 15 && x.Limit.Characteristic == "end_v").Limit;
        Assert.Equal((4.191, (double?)null, 1), (endV.Lsl!.Value, endV.Usl, endV.Slot));
        var rng = new RngStreams(20261120);
        var (instrument, aux) = (rng.Get("instrument"), rng.Get("aux"));
        const int N = 20_000;
        int same = 0, sameNoBias = 0, ngV = 0, ngQ = 0, both = 0;
        for (var i = 0; i < N; i++)
        {
            var c = CellTruth.Create(P, CellDraws.From(rng.Cell($"STACK-F{i:D7}")), MidBurr,
                Electrode.Coil(P, Electrode.Roll(P, Electrode.Batch(P, rng.Fresh($"b{i / 720}")), rng.Fresh($"r{i / 720}")), rng.Fresh($"c{i / 720}")), 0);
            var step = FormationModel.Step(P, c, Draws.Normal(instrument), aux);
            var bias = CellMeasures.ChannelBiasAh(P, rng.Fresh($"phys:channel:RACK-{i % 12 + 1:D2}:{i / 12 % 28 + 1}:{i % 24 + 1}"));
            var v = CellJudge.Judge(endV, PlcUnits.Quantize(step.EndV, rack.CellExtraEntry(15, 1))) == CellJudge.Ng;
            var q = CellJudge.Judge(OldChargeLimit, PlcUnits.Quantize(step.ChargeAh + bias, rack.CellValueEntry(15))) == CellJudge.Ng;
            var q0 = CellJudge.Judge(OldChargeLimit, PlcUnits.Quantize(step.ChargeAh, rack.CellValueEntry(15))) == CellJudge.Ng;
            if (v == q) same++;
            if (v == q0) sameNoBias++;
            if (v) ngV++;
            if (q) ngQ++;
            if (v && q) both++;
        }
        var report = $"셀별 일치 {same / (double)N:P3} (채널 편차 없이 {sameNoBias / (double)N:P3}), 전압 NG {ngV}, 충전량 NG {ngQ}, 둘 다 {both}, NG 집합 겹침 {both / (double)(ngV + ngQ - both):P1}";
        Assert.True(same >= 0.995 * N, report);
        Assert.True(sameNoBias >= 0.9995 * N, report);           // without the bias only the two tags' steps differ (1 mV ~ 0.5 mAh of charge at the limit)
        Assert.True(ngV >= 150, report);                          // enough NG cells for the comparison to mean something (the rate is Physics_ng_rates_near_targets')
    }

    /// <summary>
    /// The first charge warms a cell by less than 3 °C [V batterydesign]: ΔT ~ N(1.5, 0.4) [E] over a 25 °C rack, so max_temp_c above 28.0 (FORM_TEMP_HIGH) is about
    /// 0.01 %, and P(ΔT &gt; 3) under 0.1 %. The coulombic efficiency is N(0.92, 0.003) (spec 6.2's 8 % irreversible loss [가정]).
    /// </summary>
    [Fact]
    public void Formation_temperature_rise_is_under_3c_mostly()
    {
        var c = Cell(new RngStreams(4), 0);
        var aux = new RngStreams(20261121).Get("aux");
        const int N = 100_000;
        var steps = Enumerable.Range(0, N).Select(_ => FormationModel.Step(P, c, 0, aux)).ToList();
        Assert.Equal(4L * N, aux.Drawn);                                       // two for the temperature, two for the efficiency
        var rises = steps.Select(s => s.MaxTempC - P.Formation.AmbientC).ToList();
        Assert.True(rises.Count(r => r > 3) < 0.001 * N, $"ΔT > 3 °C: {rises.Count(r => r > 3)}");
        Assert.InRange(rises.Average(), 1.49, 1.51);
        Assert.True(steps.Count(s => s.MaxTempC > 28.0) < 0.0003 * N, $"28 °C 초과 {steps.Count(s => s.MaxTempC > 28.0)}");
        Assert.InRange(steps.Average(s => s.CoulombicEff), 0.9198, 0.9202);
        var mean = steps.Average(s => s.CoulombicEff);
        Assert.InRange(Math.Sqrt(steps.Sum(s => (s.CoulombicEff - mean) * (s.CoulombicEff - mean)) / (N - 1)), 0.0029, 0.0031);
        Assert.All(steps, s => Assert.Equal(steps[0].ChargeAh, s.ChargeAh)); // z = 0: the charge is the cell's own 1.15 × q_charge, no draw
        Assert.Equal(P.CapacityMeasures[15].PerAh * c.QChargeAh, steps[0].ChargeAh);
    }

    /// <summary>
    /// P15 reports four slots (charge_ah, end_v, max_temp_c, coulombic_eff). The charge keeps its two instrument draws, so its value and the instrument stream
    /// are bit for bit those of a P15 that reports the charge alone; the end voltage is arithmetic on that charge without the channel's bias (no draw, G8); the
    /// temperature and the efficiency take two aux draws each. What the line draws is FormationModel.Step's values (plus the bias on the charge), which the
    /// formation curve ends on. A P15 end voltage without its charge, or without a charger channel, is refused.
    /// </summary>
    [Fact]
    public async Task Formation_step_uses_two_instrument_draws_and_aux_only_for_extras()
    {
        await using var f = FactorySim.Lockstep.LockstepFactory.Start(RealismTests.Line1ci(1, 1, mtbfS: null), new ScriptedLineMes(), FactorySim.Equipment.NoLedger.Instance);
        var line = f.Line;
        Assert.Equal(["charge_ah", "end_v", "max_temp_c", "coulombic_eff"], PlcUnits.CellSlots[15]);
        var full = new RngStreams(15);
        var alone = new RngStreams(15);
        var replay = new RngStreams(15);
        for (var n = 0; n < 3; n++)
        {
            var tray = new TrayState { Code = $"T-9995{n}", Lot = $"LOT-T-9995{n}-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
            line.Physics!.Stacked(tray, 9_000_501 + 100 * n, [new CoilStack($"COIL-C-99995{n}", 1)], 0);
            var subject = new CellSubject(tray, 1, "RACK-05", 3 + n);
            var (i0, a0) = (full.Equipment("RACK-05").Drawn, full.EquipmentAux("RACK-05").Drawn);
            var d = LineMachine.DrawSlots(line.Model, 15, PlcUnits.CellSlots[15], full.Equipment("RACK-05"), full.EquipmentAux("RACK-05"), subject);
            var only = LineMachine.DrawSlots(line.Model, 15, ["charge_ah"], alone.Equipment("RACK-05"), null, subject);
            Assert.Equal(only[0], d[0]);                                          // the extras move no charge value
            Assert.Equal(2, full.Equipment("RACK-05").Drawn - i0);                // the charge: two instrument draws
            Assert.Equal(4, full.EquipmentAux("RACK-05").Drawn - a0);             // temperature and efficiency: two aux draws each; the end voltage none
            Assert.Equal(alone.Equipment("RACK-05").Drawn, full.Equipment("RACK-05").Drawn);

            var step = FormationModel.Step(line.Physics.Config, line.Physics.Truth(tray, 1), Draws.Normal(replay.Equipment("RACK-05")), replay.EquipmentAux("RACK-05"));
            var bias = line.Physics.ChannelBiasAh("RACK-05", 3 + n, 1);
            Assert.Equal(step.ChargeAh + bias, d[0], 12);                          // the bias on the Ah only (G8)
            Assert.Equal(step.EndV, d[1], 12);
            Assert.Equal((step.MaxTempC, step.CoulombicEff), (d[2], d[3]));
        }
        var t = new TrayState { Code = "T-99959", Lot = "LOT-T-99959-000001", Positions = [1], Phys = new TrayPhysics { FormEndAt = 0, SocEndAt = 0, Ocv1At = 0 } };
        line.Physics!.Stacked(t, 9_000_901, [new CoilStack("COIL-C-999959", 1)], 0);
        var aux = new RngStreams(16).Get("aux");
        Assert.Throws<InvalidOperationException>(() => line.Model.Measure(15, "end_v", aux, new CellSubject(t, 1, "RACK-05", 1)));              // no charge before it
        Assert.Throws<InvalidOperationException>(() => line.Model.Measure(15, "end_v", aux, new CellSubject(t, 1), [92.0]));                 // no charger channel
        Assert.Equal(0, aux.Drawn);
    }

    /// <summary>
    /// The P15 extras fit their int16 tags on every rack at the physics' extremes (ToRaw refuses, never clips): end_v ×1000 V (32.767 V) with the charge at ±8σ,
    /// max_temp_c ×100 degC (327.67 °C) with ΔT at ±8σ, coulombic_eff ×10000 (3.2767) at ±8σ; the charge itself stays in its int32 word (RACK-07 in mAh ×10).
    /// The end_v lsl 4.191 V sits exactly on a step of the tag (4191 counts).
    /// </summary>
    [Fact]
    public void Formation_extremes_fit_their_tags()
    {
        var config = FactorySim.Line.LineConfig.Load(FactorySim.Line.LineConfig.PathFor("line1"));
        var c = Cell(new RngStreams(2), 0);
        foreach (var e in config.Equipment.Where(e => e.Code.StartsWith("RACK-", StringComparison.Ordinal)))
        {
            var map = e.Map!;
            Assert.Equal(1000, map.CellExtraEntry(15, 1).Scale);
            Assert.Equal(4191L, PlcUnits.ToRaw(4.191, map.CellExtraEntry(15, 1)));
            foreach (var z in new[] { -8.0, 8.0 })
            {
                var step = FormationModel.Step(P, c, z, new FixedNormal(z));
                PlcUnits.ToRaw(step.ChargeAh + 6 * P.Channel.SdAh, map.CellValueEntry(15));
                PlcUnits.ToRaw(step.EndV, map.CellExtraEntry(15, 1));
                PlcUnits.ToRaw(step.MaxTempC, map.CellExtraEntry(15, 2));
                PlcUnits.ToRaw(step.CoulombicEff, map.CellExtraEntry(15, 3));
                Assert.InRange(step.CoulombicEff, 0.85, 1.0);
            }
        }
    }

    // ───────────── the formation charge curve (report item 16) ─────────────

    /// <summary>The trapezoid of the recorded current over time, Ah: the curve's own definition of the charge (the current is linear between recorded points).</summary>
    static double TrapezoidAh(IReadOnlyList<CurvePoint> c) =>
        Enumerable.Range(0, c.Count - 1).Sum(k => (c[k + 1].TS - c[k].TS) * (c[k].I + c[k + 1].I) / 2) / 3600;

    /// <summary>
    /// The P15 curve ends on the step summary the channel reported: its last voltage is EndV exactly, the trapezoid of its current is ChargeAh within 1e-6 Ah,
    /// its highest temperature is MaxTempC exactly, time never runs back. It starts at rest (contact check, no current) and keeps spec 6.2's order: CONTACT_CHECK,
    /// CC_CHARGE at one current, CV_CHARGE at EndV with the current falling to the cut-off. Points follow the recording rule: no two consecutive points more than
    /// 60 s apart (a hair over where the CV time axis is scaled), at most a few hundred per cell [E 계산].
    /// </summary>
    [Fact]
    public void Curve_ends_at_the_step_summary()
    {
        var rng = new RngStreams(20261122);
        var (instrument, aux) = (rng.Get("instrument"), rng.Get("aux"));
        var cc = P.FormationCurve;
        for (var i = 0; i < 200; i++)
        {
            var c = Cell(rng, i);
            var step = FormationModel.Step(P, c, Draws.Normal(instrument), aux);
            var curve = FormationModel.Curve(P, step, rng.Fresh($"phys:curve:STACK-{i:D7}"));
            Assert.Equal(step.EndV, curve[^1].V);
            Assert.Equal(step.ChargeAh, TrapezoidAh(curve), 6);
            Assert.Equal(step.MaxTempC, curve.Max(x => x.TC));
            Assert.Equal((0.0, 0.0), (curve[0].TS, curve[0].I));
            Assert.All(curve.Zip(curve.Skip(1)), x => Assert.True(x.Second.TS >= x.First.TS, $"{x.First.TS} → {x.Second.TS}"));
            Assert.All(curve.Zip(curve.Skip(1)), x => Assert.True(x.Second.TS - x.First.TS <= cc.RecordS * 1.05, $"{x.First.TS} → {x.Second.TS}"));
            var iCc = cc.CRate * P.Capacity.DesignAh;
            var charging = curve.SkipWhile(x => x.I == 0).ToList();
            var cvStart = charging.FindIndex(x => x.V == step.EndV);
            Assert.All(charging.Take(cvStart + 1), x => Assert.Equal(iCc, x.I));                                     // CC: one current up to EndV
            Assert.All(charging.Skip(cvStart), x => Assert.Equal(step.EndV, x.V));                                    // CV: held at EndV
            Assert.All(charging.Skip(cvStart).Zip(charging.Skip(cvStart + 1)), x => Assert.True(x.Second.I <= x.First.I));
            Assert.Equal(cc.CutoffC * P.Capacity.DesignAh, curve[^1].I, 9);
            Assert.InRange(curve.Count, 100, 1000);
        }
    }

    /// <summary>
    /// A cell's curve is a function of its step summary and its own stream phys:curve:{stack} (Fresh): the same twice, a different cell's stream gives another, and
    /// making it draws a fixed four values (two normals) and touches no other stream, so turning curves on moves no measured value.
    /// </summary>
    [Fact]
    public void Curve_is_deterministic_per_cell()
    {
        var rng = new RngStreams(20261123);
        var step = FormationModel.Step(P, Cell(rng, 0), 0.3, rng.Get("aux"));
        var a = FormationModel.Curve(P, step, rng.Fresh("phys:curve:STACK-0000001"));
        var b = FormationModel.Curve(P, step, rng.Fresh("phys:curve:STACK-0000001"));
        var other = FormationModel.Curve(P, step, rng.Fresh("phys:curve:STACK-0000002"));
        Assert.Equal(a, b);
        Assert.NotEqual(a, other);
        var s = rng.Fresh("phys:curve:STACK-0000001");
        FormationModel.Curve(P, step, s);
        Assert.Equal(4, s.Drawn);
        Assert.DoesNotContain(rng.Capture().Keys, k => k.StartsWith("phys:curve:", StringComparison.Ordinal)); // Fresh: never kept in a checkpoint
    }

    /// <summary>An IUniformSource whose Box-Muller normal is z (1 − u1 = exp(−z²/2), u2 = 0 or ½ for the sign): a test's way to put a draw at a chosen σ.</summary>
    sealed class FixedNormal(double z) : IUniformSource
    {
        int n;
        public double NextDouble() => n++ % 2 == 0 ? 1 - Math.Exp(-z * z / 2) : z >= 0 ? 0.0 : 0.5;
    }
}

/// <summary>Hands out the wrapped stream's fractions and keeps them, in order (Hidden_draw_order_is_unchanged).</summary>
file sealed class RecordingSource(IUniformSource inner) : IUniformSource
{
    public List<double> Fractions { get; } = [];
    public double NextDouble() { var u = inner.NextDouble(); Fractions.Add(u); return u; }
}
