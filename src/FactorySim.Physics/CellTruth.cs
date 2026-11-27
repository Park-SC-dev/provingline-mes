namespace FactorySim.Physics;

/// <summary>Why a cell has an internal short (spec 4.4). None: it has none.</summary>
public enum ShortCause { None, Particle, Burr }

/// <summary>
/// The fractions drawn for one stack at StackCreated, in the fixed order of spec 9장 and then the M2 additions, always all of them whether used or not
/// (spec 3.2: "난수는 쓰는 칸이 없어도 항상 같은 순서로 뽑습니다"), so a rule change never moves another value of the same stack (Phys_Crn_SameStack).
/// u_sc, u_fin and z_ret are drawn for the later rows (scrap, final grade, retest) and used by nothing in M2.
/// </summary>
public sealed record CellDraws(
    double UB, double UP, double UProg, double USc, double UFin, double UHp,
    double ZR, double ZOn, double ZTau, double ZSd, double ZOh, double ZRet,
    double ZLc, double ZQ, double ULow, double ULowMag, double ZSoc)
{
    /// <summary>6 uniforms (6 draws), 6 normals (12), then 2 normals (4), 2 uniforms (2), 1 normal (2): 26 draws in all.</summary>
    public const int DrawCount = 26;

    public static CellDraws From(IUniformSource r)
    {
        double U() => r.NextDouble();
        double N() => Draws.Normal(r);
        var (ub, up, uprog, usc, ufin, uhp) = (U(), U(), U(), U(), U(), U());
        var (zr, zon, ztau, zsd, zoh, zret) = (N(), N(), N(), N(), N(), N());
        var (zlc, zq) = (N(), N());
        var (ulow, ulowmag) = (U(), U());
        var zsoc = N();
        return new(ub, up, uprog, usc, ufin, uhp, zr, zon, ztau, zsd, zoh, zret, zlc, zq, ulow, ulowmag, zsoc);
    }
}

/// <summary>
/// One stack's hidden state (spec 3.2), from its own draws and what came down from its parents: the burr of the cathode die stroke that cut its last sheet,
/// the cathode coil's loading, and the time it was stacked (physics hours). Never sent: only FactorySim.Measure reads it, to make measured values.
/// </summary>
public sealed record CellTruth(
    CellDraws Draws, double BurrUm, double LoadingCoil, double TStackH,
    double DeltaUm, double FOh, double LoadingCell, double LossFill, double QTrueAh, double QChargeAh, double ISd25Ma,
    ShortCause Cause, double R0Ohm, double TOnH, double TauH, double SocI)
{
    public bool Progressive => !double.IsPositiveInfinity(TauH);

    public double OverhangUm(PhysicsConfig p) => p.Stack.OverhangBaseUm - Math.Abs(DeltaUm);

    /// <summary>The short resistance at physics hour t (spec 4.5): infinite before t_on; then r0, falling with tau when progressive.</summary>
    public double RShort(double tH) =>
        Cause == ShortCause.None || tH < TOnH ? double.PositiveInfinity
        : Progressive ? R0Ohm * Math.Exp(-(tH - TOnH) / TauH) : R0Ohm;

    /// <summary>
    /// spec 9장 call order: cause from the burr and the two uniforms, then the short parameters, then the M2 values. particleP replaces short.particleP for a
    /// stack whose separator lot is a configured defect (the line's config defects[], separator_pinhole); null keeps the file's value. The draws are the same
    /// either way, so a defect only turns cells with short.particleP ≤ u_p &lt; particleP into particle shorts and moves nothing else.
    /// </summary>
    public static CellTruth Create(PhysicsConfig p, CellDraws d, double burrUm, double loadingCoil, double tStackH, double? particleP = null)
    {
        var s = p.Short;
        var cause = d.UB < BurrShortP(p, burrUm) ? ShortCause.Burr : d.UP < (particleP ?? s.ParticleP) ? ShortCause.Particle : ShortCause.None;
        var r0 = s.R0MedianOhm * Math.Exp(s.R0LogSd * d.ZR);
        var tOn = tStackH + s.TOnMedianH * Math.Exp(s.TOnLogSd * d.ZOn);
        var progFrac = cause switch { ShortCause.Burr => s.ProgressiveBurr, ShortCause.Particle => s.ProgressiveParticle, _ => 0 };
        var tau = d.UProg < progFrac ? s.TauMedianH * Math.Exp(s.TauLogSd * d.ZTau) : double.PositiveInfinity;
        var isd = Physics.Draws.LogNormalMean(p.SelfDischarge.I25MeanMa, p.SelfDischarge.LogSd, d.ZSd);
        var delta = p.Stack.DeltaMeanUm + p.Stack.DeltaSdUm * d.ZOh;
        var fOh = (delta - p.Stack.DeltaMeanUm) / p.Stack.DeltaSdUm;
        var lCell = loadingCoil + p.Loading.CellSd * d.ZLc;
        var c = p.Capacity;
        var loss = d.ULow < c.LowFraction ? c.LowLossMin + d.ULowMag * (c.LowLossMax - c.LowLossMin) : 0.0;
        var q = c.DesignAh * (lCell / p.Loading.NominalMgCm2) * (1 - loss) + c.NoiseAh * d.ZQ;
        // What the cell takes on charge (P14, P15): the capacity before the low-capacity loss, which shows on discharge (P18) only [가정], so CAP_LOW stays P18's.
        var qCharge = c.DesignAh * (lCell / p.Loading.NominalMgCm2) + c.NoiseAh * d.ZQ;
        var soc = p.Ocv.SocTarget + p.Ocv.SocSd * d.ZSoc;
        return new(d, burrUm, loadingCoil, tStackH, delta, fOh, lCell, loss, q, qCharge, isd, cause, r0, tOn, tau, soc);
    }

    /// <summary>spec 4.4: P_burr(h) = min(0.5, k·s·ln(1 + exp((h − 8)/s))), a soft knee at 8 µm.</summary>
    public static double BurrShortP(PhysicsConfig p, double h)
    {
        var s = p.Short;
        var x = (h - s.BurrKneeUm) / s.BurrS;
        var softplus = x > 30 ? x : Math.Log(1 + Math.Exp(x)); // ln(1 + e^x) = x within 1e-13 past 30
        return Math.Min(s.BurrPMax, s.BurrK * s.BurrS * softplus);
    }
}

/// <summary>
/// A stack's hidden values added after the 26 draws of cell:{stack_code} were fixed: drawn from a stream of their own, cell:{stack_code}:x, in this
/// order, so a new value here never moves one of the 26 (Hidden_draw_order_is_unchanged). AcirTrueMohm: the cell's true ACIR, which P20 and P22 both read.
/// </summary>
public sealed record CellTruthX(double AcirTrueMohm)
{
    /// <summary>One normal (two draws).</summary>
    public const int DrawCount = 2;

    public static CellTruthX Create(PhysicsConfig p, IUniformSource x) => new(p.Acir.MeanMohm + p.Acir.SdMohm * Draws.Normal(x));
}

/// <summary>What a tray shares in the RT aging and at its two OCV readings (spec 5.1): its rack temperature, the reading temperatures, its electrolyte lot's k.</summary>
public sealed record TrayConditions(double RackC, double T1C, double T2C, double KLotMv)
{
    /// <summary>Three normals from the tray's own stream (6 draws), one from the electrolyte lot's (2 draws).</summary>
    public static TrayConditions Create(PhysicsConfig p, IUniformSource tray, IUniformSource lot)
    {
        var t = p.Temps;
        var rack = t.RackMeanC + t.RackSdC * Draws.Normal(tray);
        var t1 = t.MeasureMeanC + t.MeasureSdC * Draws.Normal(tray);
        var t2 = t.MeasureMeanC + t.MeasureSdC * Draws.Normal(tray);
        var k = Draws.LogNormalMean(p.Ocv.KLotMeanMv, p.Ocv.KLotLogSd, Draws.Normal(lot));
        return new(rack, t1, t2, k);
    }
}

/// <summary>The electrode side (spec 3.1, 4.4): the cathode die's burr at a stroke count, and the loading that comes down batch → mother roll → coil.</summary>
public static class Electrode
{
    /// <summary>tool.burr: the die's true burr after this many strokes. Only the die answers it (spec 9장); MES sees samples and first articles only.</summary>
    public static double Burr(PhysicsConfig p, string die, long strokes)
    {
        var d = p.DieOf(die);
        return d.Burr0Um + d.WearUmPerStroke * strokes;
    }

    /// <summary>A slurry batch's loading: one component of the three-normal mixture (one draw), its mean [가정: no spread inside a component].</summary>
    public static double Batch(PhysicsConfig p, IUniformSource s)
    {
        var u = s.NextDouble();
        var l = p.Loading;
        var acc = 0.0;
        for (var i = 0; i < l.BatchMeans.Count; i++)
        {
            acc += l.BatchWeights[i];
            if (u < acc) return l.BatchMeans[i];
        }
        return l.BatchMeans[^1];
    }

    public static double Roll(PhysicsConfig p, double batch, IUniformSource s) => batch + p.Loading.RollSd * Draws.Normal(s);

    public static double Coil(PhysicsConfig p, double roll, IUniformSource s) => roll + p.Loading.CoilSd * Draws.Normal(s);
}
