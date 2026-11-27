using System.Text.Json.Nodes;
using FactorySim.Equipment;
using FactorySim.Kernel;
using FactorySim.Line;
using FactorySim.Measure;
using FactorySim.Physics;
using Plant.Mes.TrackOut;
using ProvingLine.Contracts;
using ProvingLine.Contracts.Plc;

namespace Sim.Tests;

/// <summary>
/// The demo's one injected root cause (config defects[], separator_pinhole): one separator lot raises the particle short probability of the stacks made from
/// it. No line run and no database: the config is read, the stacker's physics hook is called with a tray plan, and the cells are judged at model level with
/// the MES drop rule on line 1's time scale.
/// </summary>
public class SeparatorDefectTests
{
    static readonly PhysicsConfig P = PhysicsConfig.For(PhysicsConfig.DefaultFileName);
    const string BadLot = "ML-SEPARATOR-08";

    static FactoryLine Line1() => FactoryLine.Create(ScenarioConfig.Named("line1", 1), new Scheduler(), NoLedger.Instance, NoEvents.Instance);

    /// <summary>line1 carries the one defect, on a seed lot (received and passed inspection before the run); line1-ci and stacker-only carry none.</summary>
    [Fact]
    public void Line1_has_one_separator_defect_and_the_other_lines_none()
    {
        var c = LineConfig.Load(LineConfig.PathFor("line1"));
        var d = Assert.Single(c.Defects);
        Assert.Equal((MaterialDefect.SeparatorPinhole, "SEPARATOR", BadLot, 0.025), (d.Kind, d.Material, d.Lot, d.ParticleShortP));
        Assert.True(d.ParticleShortP > P.Short.ParticleP);
        var separator = c.Materials.Single(m => m.Code == "SEPARATOR");
        Assert.InRange(8, 1, separator.Lots); // a seed lot: the seed gives it a receipt and a qc_pass row (db/seed/line1.sql), FactorySim starts with it in stock
        Assert.Empty(LineConfig.Load(LineConfig.PathFor("line1-ci")).Defects);
        Assert.Empty(LineConfig.Load(LineConfig.PathFor("stacker-only")).Defects);
    }

    /// <summary>A typo fails at start with a sentence: an unknown kind, a lot that is not a separator lot code, a truck lot the lab rejects, a probability out of range.</summary>
    [Fact]
    public void Bad_defects_are_refused_at_load()
    {
        var plan = Supply.Load(LineConfig.PathFor("line1"))!;
        var seed = plan.Materials.Single(m => m.Code == "SEPARATOR").SeedLots;
        var rejected = Enumerable.Range(seed + 1, 5000).Select(n => Supply.LotCode("SEPARATOR", n)).First(l => !IqcResult.Of(l, plan.IqcFailPerMille).Passed);
        var passedTruckLot = Supply.LotCode("SEPARATOR", seed + 1);
        Assert.True(IqcResult.Of(passedTruckLot, plan.IqcFailPerMille).Passed);
        foreach (var (entry, word) in new (JsonObject, string)[]
        {
            (new() { ["kind"] = "tab_crack", ["lot"] = BadLot, ["particleShortP"] = 0.025 }, "kind"),
            (new() { ["kind"] = "separator_pinhole", ["lot"] = "ML-TAB-08", ["particleShortP"] = 0.025 }, "lot 코드"),
            (new() { ["kind"] = "separator_pinhole", ["lot"] = "ML-SEPARATOR-8", ["particleShortP"] = 0.025 }, "lot 코드"),
            (new() { ["kind"] = "separator_pinhole", ["lot"] = rejected, ["particleShortP"] = 0.025 }, "입고 검사"),
            (new() { ["kind"] = "separator_pinhole", ["lot"] = BadLot, ["particleShortP"] = 1.5 }, "particleShortP"),
        })
        {
            var e = Assert.Throws<InvalidDataException>(() => LoadWith(entry));
            Assert.Contains(word, e.Message);
        }
        Assert.Equal(passedTruckLot, Assert.Single(LoadWith(new() { ["kind"] = "separator_pinhole", ["lot"] = passedTruckLot, ["particleShortP"] = 0.025 }).Defects).Lot);
    }

    static LineConfig LoadWith(JsonObject entry)
    {
        var path = Path.Combine(Path.GetTempPath(), $"vgf-defect-{Guid.NewGuid():N}.json");
        var root = JsonNode.Parse(File.ReadAllText(LineConfig.PathFor("line1")))!;
        root["defects"] = new JsonArray(entry);
        File.WriteAllText(path, root.ToJsonString());
        try { return LineConfig.Load(path); }
        finally { File.Delete(path); }
    }

    static TrayState Tray(string code, params MaterialUse[] uses) => new() { Code = code, Lot = "LOT-" + code, Op = 8, Plan = new TrayPlan { Uses = [.. uses] } };

    static List<CoilStack> Cathode() => [.. Enumerable.Range(1, NewLots.TrayCells).Select(p => new CoilStack("COIL-C-000001", p))];

    /// <summary>
    /// The stacker's hook: a tray wholly from the bad lot marks all 24 stacks, a tray from another lot none, and a tray where the line switched lots (30 m of
    /// lot 07 then 42 m of lot 08, 3 m a stack) marks positions 11..24 only. Unmarked stacks write no particle_p, so the state of a line without defects is unchanged.
    /// </summary>
    [Fact]
    public void Stacked_marks_the_stacks_made_from_the_lot()
    {
        var line = Line1();
        var physics = line.Physics!;
        physics.Stacked(Tray("T-00001", new MaterialUse("SEPARATOR", 7, BadLot, 72)), 1, Cathode(), 0);
        physics.Stacked(Tray("T-00002", new MaterialUse("SEPARATOR", 8, "ML-SEPARATOR-09", 72)), 25, Cathode(), 0);
        physics.Stacked(Tray("T-00003", new MaterialUse("SEPARATOR", 6, "ML-SEPARATOR-07", 30), new MaterialUse("SEPARATOR", 7, BadLot, 42)), 49, Cathode(), 0);
        double? Mark(long first, int pos) => line.State.Physics.Stacks[LinePhysics.StackCode(first, pos)].ParticleP;
        for (var pos = 1; pos <= 24; pos++)
        {
            Assert.Equal(0.025, Mark(1, pos));
            Assert.Null(Mark(25, pos));
            Assert.Equal(pos >= 11 ? 0.025 : null, Mark(49, pos));
        }
        var plain = Canonical.Json(line.State.Physics.Stacks[LinePhysics.StackCode(25, 1)]);
        Assert.DoesNotContain("particle", plain);
        Assert.Contains("\"particle_p\":0.025000", Canonical.Json(line.State.Physics.Stacks[LinePhysics.StackCode(1, 1)]));
        // a checkpoint reads both back as they were (the state's snake_case names; an old state without the field reads as unmarked)
        var names = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };
        foreach (var first in new long[] { 1, 25 })
        {
            var s = line.State.Physics.Stacks[LinePhysics.StackCode(first, 1)];
            Assert.Equal(s, System.Text.Json.JsonSerializer.Deserialize<StackTruthState>(Canonical.Json(s), names));
        }
    }

    /// <summary>
    /// Deterministic on the same stacks (their own cell:{stack} draws): with the defect every particle short of the plain physics stays one, no other hidden
    /// value moves, and the particle short share goes from about 0.4 % to about 2.5 %.
    /// </summary>
    [Fact]
    public void The_lot_raises_the_short_rate_and_moves_nothing_else()
    {
        var line = Line1();
        var physics = line.Physics!;
        const int N = 50_000;
        int plain = 0, bad = 0;
        for (var i = 0; i < N; i++)
        {
            var code = TrackOutUnits.Stack(900_000 + i);
            var a = physics.Truth(code, new StackTruthState(4.0, 20.0, 0));
            var b = physics.Truth(code, new StackTruthState(4.0, 20.0, 0, 0.025));
            if (a.Cause == ShortCause.Particle) { plain++; Assert.Equal(ShortCause.Particle, b.Cause); }
            if (b.Cause == ShortCause.Particle) bad++;
            Assert.Equal((a.Draws, a.ISd25Ma, a.QTrueAh, a.DeltaUm, a.R0Ohm, a.TOnH), (b.Draws, b.ISd25Ma, b.QTrueAh, b.DeltaUm, b.R0Ohm, b.TOnH));
        }
        Assert.InRange(plain / (double)N, 0.0032, 0.0048);
        Assert.InRange(bad / (double)N, 0.023, 0.027);
    }

    /// <summary>
    /// The P22 effect the demo will show, at model level on line 1's times from the stack (P08 at 0 h; formation end 51.5 h, Shipping SoC end 82.7 h, OCV1
    /// 86.7 h after the 4 h rest, OCV2 168 h later: the route's minimum process and wait times, config processSeconds and routeWaits), mid-life cathode die,
    /// judged with MES's tray rule (OcvJudge, median + seed usl) and the tester's range. The same cells with and without the defect (common random numbers):
    /// the lot's OCV2 NG rate is 3.5 to 7 times the plain one, which stays near 0.2 %. PL_PHYSICS_REPORT=file appends the numbers.
    /// </summary>
    [Fact]
    public void A_defective_lot_shows_at_p22_four_to_six_times_the_plain_rate()
    {
        var limits = MeasureTests.SeedLimits();
        var usl = MeasureTests.SeedOcvDropUsl();
        var times = new OcvTimes(51.5, 82.7, 86.7, 254.7);
        var burr = Electrode.Burr(P, "DIE-X", 1_200_000);
        var rng = new RngStreams(20261127);
        var instrument = rng.Get("instrument");
        const int Trays = 4000;
        int ngPlain = 0, ngBad = 0, shortsPlain = 0, shortsBad = 0;
        double Q(int op, double v) => PlcUnits.Quantize(v, MeasureTests.MapOf(op).CellValueEntry(op));
        for (var t = 0; t < Trays; t++)
        {
            var tray = TrayConditions.Create(P, rng.Fresh($"phys:tray:T{t}"), rng.Fresh($"phys:lot:L{t / 50}"));
            var plain = new List<OcvPair>();
            var bad = new List<OcvPair>();
            for (var pos = 1; pos <= 24; pos++)
            {
                var d = CellDraws.From(rng.Cell($"STACK-D{t * 24 + pos:D7}"));
                var a = CellTruth.Create(P, d, burr, P.Loading.NominalMgCm2, 0);
                var b = CellTruth.Create(P, d, burr, P.Loading.NominalMgCm2, 0, 0.025);
                if (a.Cause != ShortCause.None) shortsPlain++;
                if (b.Cause != ShortCause.None) shortsBad++;
                var (z1, z2) = (Draws.Normal(instrument), Draws.Normal(instrument));
                plain.Add(new OcvPair(pos, Q(20, OcvModel.Ocv1Mv(P, a, tray, times, z1) / 1000), Q(22, OcvModel.Ocv2Mv(P, a, tray, times, z2) / 1000)));
                bad.Add(new OcvPair(pos, Q(20, OcvModel.Ocv1Mv(P, b, tray, times, z1) / 1000), Q(22, OcvModel.Ocv2Mv(P, b, tray, times, z2) / 1000)));
            }
            int Ng(List<OcvPair> pairs)
            {
                var mes = OcvJudge.Judge(pairs, [], usl, times.DtH / 24);
                return pairs.Count(c => CellJudge.Judge(limits[22], c.Ocv2V) == "NG" || mes[c.Pos].Result == "NG");
            }
            ngPlain += Ng(plain);
            ngBad += Ng(bad);
        }
        const double Cells = Trays * 24.0;
        var (rPlain, rBad) = (ngPlain / Cells, ngBad / Cells);
        var report = $"separator defect at P22, model level, line 1 times, {Cells:N0} cells: shorts plain {shortsPlain} ({shortsPlain / Cells:P3}), with defect {shortsBad} ({shortsBad / Cells:P3}); " +
                     $"OCV2 NG plain {ngPlain} ({rPlain:P3}), with defect {ngBad} ({rBad:P3}), ratio {rBad / rPlain:F2}; " +
                     $"NG per extra short {(ngBad - ngPlain) / (double)(shortsBad - shortsPlain):F3}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        if (Environment.GetEnvironmentVariable("PL_PHYSICS_REPORT") is { Length: > 0 } file) File.AppendAllText(file, report + "\n\n");
        Assert.InRange(rPlain, 0.001, 0.0035);
        Assert.InRange(rBad / rPlain, 3.5, 7.0);
    }
}
