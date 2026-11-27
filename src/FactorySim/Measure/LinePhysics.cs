using System.Globalization;
using FactorySim.Line;
using FactorySim.Physics;
using ProvingLine.Contracts;

namespace FactorySim.Measure;

/// <summary>
/// The line's side of the cell physics: it hands FactorySim.Physics what came down the line (the batch, roll and coil codes, the die and
/// its strokes, which coil and stack cut each stack, the tray's times) and keeps the little that must outlive an event in LineState.Physics. Everything else is
/// drawn again from the thing's own stream when it is needed (RngStreams.Fresh), so it is the same however often and in whatever order it is asked for.
/// Streams: cell:{stack_code} (spec 9장 CellRng), phys:batch:{code}, phys:roll:{code}, phys:coil:{code}, phys:tray:{tray lot}, phys:lot:{electrolyte lot}, the
/// electrode summaries' phys:batch:{code}:qc, phys:roll:{code}:profile, :eps, :slit, phys:coil:{code}:ccd, and P2 Task 3's cell:{stack_code}:x (ACIR
/// truth) and phys:channel:{rack}:{slot}:{pos} (a charger channel's bias), P2 Task 8's phys:env:dry:{hour} (the dry room's dew point) and
/// phys:tray:{lot}:chamber:{op} (a tray's P13 or P16 temperature).
/// None of them is an instrument or event stream, so a breakdown or an extra measurement moves no hidden value.
/// </summary>
public sealed class LinePhysics(FactoryLine line, PhysicsConfig config, double timeScale)
{
    public PhysicsConfig Config { get; } = config;
    public double TimeScale { get; } = timeScale;
    PhysicsState State => line.State.Physics;

    /// <summary>Physics hours of a factory second (line1-ci counts 100 per factory hour, LineConfig.PhysicsTimeScale).</summary>
    public double Hours(long factoryS) => factoryS * TimeScale / 3600.0;

    /// <summary>A double as the checkpoint stores it (Canonical writes six places), so a restored line has exactly what the running one had.</summary>
    public static double Six(double v) => double.Parse(v.ToString("F6", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    // ───────────── electrode: loading and die wear ─────────────

    /// <summary>P03 made a cathode mother roll from a slurry batch: the batch's mixture component, then the roll's own spread (spec 3.1).</summary>
    public void MotherRoll(string batch, ItemState roll)
    {
        if (roll.Pole != "C") return;
        roll.Loading = RollLoading(batch, roll.Code);
    }

    /// <summary>A cathode mother roll's hidden loading: its batch's mixture component, then its own spread (spec 3.1). The same at Track-out and when it is made.</summary>
    double RollLoading(string batch, string roll) =>
        Six(Electrode.Roll(Config, Electrode.Batch(Config, line.Rng.Fresh("phys:batch:" + batch)), line.Rng.Fresh("phys:roll:" + roll)));

    // ───────────── electrode summaries (P2 Task 2, process-units 4장 P01~P07) ─────────────
    // What each electrode Track-out reports in its Summary words, by characteristic (PlcUnits.SummarySlots). Every value comes from a stream named after the thing
    // (phys:batch:{code}:qc, phys:roll:{code}:profile/:eps/:slit, phys:coil:{code}:ccd), never the instrument's, so no cell value and no other stream moves.

    /// <summary>
    /// P01: the batch's lab values, entered at the mixer [가정]: solids, then viscosity, from phys:batch:{batch}:qc. Cathode batches only: the coefficients are
    /// the NMC slurry's, and the anode (water-based) slurry has no sourced values here [미확인], so an anode batch reports none.
    /// </summary>
    public IReadOnlyList<(string Characteristic, double Value)> MixingSummary(string batch, string pole)
    {
        if (pole != "C") return [];
        var qc = line.Rng.Fresh($"phys:batch:{batch}:qc");
        var solid = ElectrodeMeasures.SolidPct(Config, qc);
        return [("solid_pct", solid), ("viscosity_cp", ElectrodeMeasures.ViscosityCp(Config, qc))];
    }

    /// <summary>
    /// P03: the coating gauge's 1,000 profiles over the mother roll (phys:roll:{roll}:profile) and the coated thickness from their mean. An anode roll has no hidden
    /// loading (ruling G7) and no sourced coefficients, so it reports the line speed [가정] alone; its loading and thickness are not simulated [미확인].
    /// </summary>
    public IReadOnlyList<(string Characteristic, double Value)> CoatingSummary(string batch, string roll, string pole)
    {
        (string, double) speed = ("line_speed_m_min", Config.Coater.LineSpeedMMin);
        if (pole != "C") return [speed];
        var s = ElectrodeMeasures.Loading(Config, RollLoading(batch, roll), line.Rng.Fresh($"phys:roll:{roll}:profile"));
        return [("loading_mg_cm2", s.Mean), ("loading_min_mg_cm2", s.Min), ("loading_max_mg_cm2", s.Max), ("loading_sd_mg_cm2", s.Sd), ("loading_profiles", s.Profiles),
            ("thickness_um", ElectrodeMeasures.CoatThicknessUm(Config, s.Mean)), speed, ("ng_length_m", s.NgLengthM)];
    }

    /// <summary>
    /// P04: the roll's porosity ε from phys:roll:{code}:eps (ruling G7c; drawn again whenever asked, like every Fresh value, so it is not kept in LineState), its calendered
    /// thickness from the hidden loading, porosity %, density and line speed. An anode roll reports the line speed [가정] alone: its thickness, porosity and density
    /// would need the graphite's coefficients, which have no source here [미확인].
    /// </summary>
    public IReadOnlyList<(string Characteristic, double Value)> CalenderingSummary(ItemState roll)
    {
        (string, double) speed = ("line_speed_m_min", Config.Calender.LineSpeedMMin);
        if (roll.Pole != "C" || roll.Loading is not { } loading) return [speed];
        var eps = ElectrodeMeasures.Porosity(Config, line.Rng.Fresh($"phys:roll:{roll.Code}:eps"));
        return [("thickness_um", ElectrodeMeasures.CalenderedThicknessUm(Config, loading, eps)), ("porosity_pct", ElectrodeMeasures.PorosityPct(eps)),
            ("density_g_cm3", ElectrodeMeasures.DensityGCm3(Config, eps)), speed];
    }

    /// <summary>P05: the slit width, one value per mother roll [가정], from phys:roll:{code}:slit. The slitter's speed has no public basis and is not sent [미확인].</summary>
    public IReadOnlyList<(string Characteristic, double Value)> SlittingSummary(ItemState roll) =>
        [("width_mm", ElectrodeMeasures.WidthMm(Config, line.Rng.Fresh($"phys:roll:{roll.Code}:slit")))];

    /// <summary>P06: the dry batch's one Karl Fischer moisture, from phys:batch:{group}:qc (ruling G7b).</summary>
    public IReadOnlyList<(string Characteristic, double Value)> DryingSummary(string group) =>
        [("moisture_ppm", ElectrodeMeasures.MoisturePpm(Config, line.Rng.Fresh($"phys:batch:{group}:qc")))];

    /// <summary>P07: the coil's tab CCD NG count, from phys:coil:{coil}:ccd (one draw).</summary>
    public IReadOnlyList<(string Characteristic, double Value)> NotchingSummary(string coil) =>
        [("tab_ng_count", ElectrodeMeasures.TabNgCount(Config, line.Rng.Fresh($"phys:coil:{coil}:ccd")))];

    /// <summary>P07 notched a cathode coil from a slit roll with die: the coil's loading, and where it starts on the die. The die wears by the coil's sheets.</summary>
    public void Coil(ItemState slit, string coil, string? die, long sheets)
    {
        if (slit.Pole != "C" || die is null) return;
        var strokes = DieStrokes(die);
        var lRoll = slit.Loading ?? Config.Loading.NominalMgCm2;
        State.Coils[coil] = new CoilTruthState(die, strokes, Six(Electrode.Coil(Config, lRoll, line.Rng.Fresh("phys:coil:" + coil))));
        State.DieStrokes[die] = strokes + sheets;
    }

    /// <summary>The die's true stroke count: what config tools[] started it with, plus every coil it cut.</summary>
    public long DieStrokes(string die) =>
        State.DieStrokes.TryGetValue(die, out var n) ? n : line.Config.InitialStrokes.GetValueOrDefault(die);

    /// <summary>
    /// A coil the line did not notch (config coilStock): no die history, so the fresh burr, and a loading drawn along the same chain from the coil's own code.
    /// </summary>
    CoilTruthState CoilTruth(string coil)
    {
        if (State.Coils.TryGetValue(coil, out var c)) return c;
        var l = Electrode.Coil(Config, Electrode.Roll(Config, Electrode.Batch(Config, line.Rng.Fresh("phys:batch:" + coil)), line.Rng.Fresh("phys:roll:" + coil)),
            line.Rng.Fresh("phys:coil:" + coil));
        return new CoilTruthState(null, 0, Six(l));
    }

    /// <summary>tool.burr of the sheet that ends stack index of coil: the die's burr after its strokes up to that sheet (stacks are cut in order, so it is the stack's largest).</summary>
    public double StackBurr(CoilTruthState coil, int index) =>
        coil.Die is null ? Config.Die.Burr0Um : Electrode.Burr(Config, coil.Die, coil.FirstStroke + (long)index * (NewLots.CoilSheets / TrackOutUnits.CellsPerCoil));

    // ───────────── stacks ─────────────

    /// <summary>StackCreated (spec 9장): the stacker made the tray's stacks, numbers first.. first + n − 1, position p from cathode[p − 1].</summary>
    public void Stacked(TrayState tray, long first, IReadOnlyList<CoilStack> cathode, long now)
    {
        tray.Phys ??= new TrayPhysics();
        tray.Phys.FirstStack = first;
        var defect = SeparatorDefects(tray, cathode.Count);
        for (var pos = 1; pos <= cathode.Count; pos++)
        {
            var coil = CoilTruth(cathode[pos - 1].Coil);
            State.Stacks[StackCode(first, pos)] = new StackTruthState(Six(StackBurr(coil, cathode[pos - 1].Index)), coil.Loading, now, defect[pos - 1]);
        }
    }

    /// <summary>
    /// Per tray position (index pos − 1), the particle short probability of a defective separator lot (config defects[], separator_pinhole) the stack drew
    /// from, or null. The stacker's Track-in drew perCell × 24 metres oldest lot first (FactoryLine.Use, the tray plan's SEPARATOR uses in order), position p
    /// taking metres [(p − 1)·perCell, p·perCell): a position is the lot's when its metres overlap the lot's. A tray where the line switched lots shares it out
    /// by position, while MES genealogy gives every stack of the tray both lots; that is one or two trays per lot of about 139.
    /// </summary>
    double?[] SeparatorDefects(TrayState tray, int positions)
    {
        var result = new double?[positions];
        var defects = line.Config.Defects;
        if (defects.Count == 0 || positions == 0 || tray.Plan is not { } plan) return result;
        var perCell = line.Config.Materials.First(m => m.Code == "SEPARATOR").PerCell;
        var end = 0.0;
        foreach (var u in plan.Uses.Where(u => u.Material == "SEPARATOR"))
        {
            var start = end;
            end += u.Qty;
            if (defects.FirstOrDefault(d => d.Lot == u.LotCode) is not { } d) continue;
            for (var p = 1; p <= positions; p++)
                if ((p - 1) * perCell < end - 1e-9 && p * perCell > start + 1e-9) result[p - 1] = Math.Max(result[p - 1] ?? 0, d.ParticleShortP);
        }
        return result;
    }

    public static string StackCode(long first, int pos) => TrackOutUnits.Stack(first + pos - 1);

    /// <summary>Cells that left the line (NG at an operation, shipped, a tray emptied): their stacks are not needed any more.</summary>
    public void Left(TrayState tray, IEnumerable<int> positions)
    {
        if (tray.Phys?.FirstStack is not { } first) return;
        foreach (var pos in positions) State.Stacks.Remove(StackCode(first, pos));
    }

    /// <summary>The stack's whole hidden state, from its stored inputs and its own stream.</summary>
    public CellTruth Truth(TrayState tray, int pos)
    {
        var first = tray.Phys?.FirstStack ?? throw new InvalidOperationException($"{tray.Code}: 스택 번호가 없는 트레이입니다(P08 전).");
        var code = StackCode(first, pos);
        var s = State.Stacks.TryGetValue(code, out var x) ? x : throw new InvalidOperationException($"{tray.Code} 자리 {pos}: 스택 {code} 의 숨은 상태가 없습니다.");
        return Truth(code, s);
    }

    public CellTruth Truth(string stackCode, StackTruthState s) =>
        CellTruth.Create(Config, CellDraws.From(line.Rng.Cell(stackCode)), s.Burr, s.Loading, Hours(s.At), s.ParticleP);

    /// <summary>The stack's hidden values drawn after the 26: its ACIR truth, from cell:{stack_code}:x, never cell:{stack_code} itself.</summary>
    public CellTruthX TruthX(TrayState tray, int pos)
    {
        var first = tray.Phys?.FirstStack ?? throw new InvalidOperationException($"{tray.Code}: 스택 번호가 없는 트레이입니다(P08 전).");
        return CellTruthX.Create(Config, line.Rng.Fresh($"cell:{StackCode(first, pos)}:x"));
    }

    /// <summary>
    /// The fixed capacity bias of a charger channel, Ah: the rack, the rack slot the tray sits in and the tray position name the channel,
    /// and its value is drawn from phys:channel:{rack}:{slot}:{pos}, so it is the same for every cell that ever sits there and no other stream moves.
    /// </summary>
    public double ChannelBiasAh(string rack, int slot, int pos) => CellMeasures.ChannelBiasAh(Config, line.Rng.Fresh($"phys:channel:{rack}:{slot}:{pos}"));

    /// <summary>The tray's rack and reading temperatures and its electrolyte lot's k.</summary>
    public TrayConditions Conditions(TrayState tray) =>
        TrayConditions.Create(Config, line.Rng.Fresh("phys:tray:" + (tray.Lot ?? tray.Code)), line.Rng.Fresh("phys:lot:" + (tray.Phys?.Electrolyte ?? "none")));

    // ───────────── environment summaries (P2 Task 8, spec 6.5) ─────────────

    /// <summary>
    /// The dry room's dew point at a factory second, °C: one value per factory hour, drawn from phys:env:dry:{floor(t/3600)}, so every P08 Track-out of that hour
    /// reports the same and nothing else moves [가정: spec 6.5's OU with a 2 h time constant simplified to a constant per hour].
    /// </summary>
    public double DewPointC(long factoryTs) => EnvMeasures.DewPointC(Config, line.Rng.Fresh($"phys:env:dry:{(factoryTs < 0 ? factoryTs - 3599 : factoryTs) / 3600}")); // floor

    /// <summary>
    /// A tray's temperature summary at an aging operation: P13 and P16 from the tray's own stream for that operation (phys:tray:{lot}:chamber:{op}), P21 the
    /// tray's hidden rack temperature (Conditions(tray).RackC, the temperature its OCV2 drop is made with); minimum and maximum spreadC around it.
    /// </summary>
    public AgingTemps ChamberTemps(TrayState tray, int op) => EnvMeasures.Around(Config, op switch
    {
        13 or 16 => EnvMeasures.ChamberAvgC(Config, op, line.Rng.Fresh($"phys:tray:{tray.Lot ?? tray.Code}:chamber:{op}")),
        21 => Conditions(tray).RackC,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "에이징 온도 요약은 P13, P16, P21 에만 있습니다."),
    });

    /// <summary>What an aging Track-out (P13, P16, P21) reports in its Summary words: the temperature average, minimum, maximum, and the tray's stay in seconds.</summary>
    public IReadOnlyList<(string Characteristic, double Value)> AgingSummary(TrayState tray, int op, long stayS)
    {
        var t = ChamberTemps(tray, op);
        return [("temp_avg_c", t.AvgC), ("temp_min_c", t.MinC), ("temp_max_c", t.MaxC), ("duration_s", stayS)];
    }

    /// <summary>The times of the tray's OCV readings, OCV2 at ocv2At (P22 now; for OCV1 itself, the same moment, so Δt is 0 and only r matters).</summary>
    public OcvTimes Times(TrayState tray, long ocv1At, long ocv2At)
    {
        var p = tray.Phys ?? throw new InvalidOperationException($"{tray.Code}: 물리 기록이 없습니다.");
        var form = p.FormEndAt ?? throw new InvalidOperationException($"{tray.Code}: 화성(P15) 끝 시각이 없습니다.");
        var soc = p.SocEndAt ?? throw new InvalidOperationException($"{tray.Code}: Shipping SoC(P19) 끝 시각이 없습니다.");
        return new OcvTimes(Hours(form), Hours(soc), Hours(ocv1At), Hours(ocv2At));
    }
}
