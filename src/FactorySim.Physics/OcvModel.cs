namespace FactorySim.Physics;

/// <summary>
/// The times one OCV2 reading depends on, in physics hours: formation end (P15), Shipping SoC end (P19), OCV1 and OCV2. r, t1, t2 and Δt of spec 5.1 follow
/// from them; real intervals are used, so a cell whose rest was short shows it in its value.
/// </summary>
public sealed record OcvTimes(double FormEndH, double SocEndH, double Ocv1H, double Ocv2H)
{
    public double RestH => Ocv1H - SocEndH;
    public double T1H => Ocv1H - FormEndH;
    public double T2H => Ocv2H - FormEndH;
    public double DtH => Ocv2H - Ocv1H;
}

/// <summary>ΔOCV term by term (spec 5.1), mV. The noise term ε is not here: each reading carries its own (OcvModel.Ocv1Mv, Ocv2Mv).</summary>
public sealed record DeltaOcv(double SelfDischarge, double Transient, double Relaxation, double Temperature, double Leak)
{
    public double Total => SelfDischarge + Transient + Relaxation + Temperature + Leak;
}

/// <summary>
/// The OCV measurement model (spec 5.1, 5.2, 5.5). A reading is 1000·OCV(SOC_i) + relaxation left + temperature + its own noise; OCV2 also loses the drop over
/// the interval. MES computes k-value and judges; this computes readings only.
/// </summary>
public static class OcvModel
{
    /// <summary>K = 1000 × OCV / Q × dV/dSOC, mV·Ω per hour (spec 5.2): 48.4 at 3.55 V, 80 Ah, 1.09 V.</summary>
    public static double K(PhysicsConfig p) => 1000 * p.Ocv.OcvAtTargetV / p.Ocv.NominalAh * p.Ocv.DVdSocV;

    /// <summary>OCV at the cell's SoC, V: a line through 3.55 V at 30 % with slope dV/dSOC [가정: the spec 6.1 curve is M3].</summary>
    public static double OcvV(PhysicsConfig p, double soc) => p.Ocv.OcvAtTargetV + p.Ocv.DVdSocV * (soc - p.Ocv.SocTarget);

    /// <summary>I_sd(T) = i_sd25 × 2^((T − 25)/15), mA.</summary>
    public static double SelfDischargeMa(PhysicsConfig p, double i25, double tempC) => i25 * Math.Pow(2, (tempC - 25) / p.SelfDischarge.DoublingC);

    /// <summary>The leak integral ∫ dt / R_short over [a, b] (spec 5.2), hours per ohm. a and b are clamped to t_on.</summary>
    public static double LeakIntegral(CellTruth c, double aH, double bH)
    {
        if (c.Cause == ShortCause.None) return 0;
        var a = Math.Max(aH, c.TOnH);
        var b = Math.Max(bH, c.TOnH);
        if (b <= a) return 0;
        return c.Progressive
            ? c.TauH / c.R0Ohm * (Math.Exp((b - c.TOnH) / c.TauH) - Math.Exp((a - c.TOnH) / c.TauH))
            : (b - a) / c.R0Ohm;
    }

    /// <summary>The leak drop of a fixed resistance over hours (spec 4.5 table): K × hours / R.</summary>
    public static double LeakDropMv(PhysicsConfig p, double rOhm, double hours) => K(p) * hours / rOhm;

    public static DeltaOcv Delta(PhysicsConfig p, CellTruth c, TrayConditions tray, OcvTimes t)
    {
        var o = p.Ocv;
        var sd = SelfDischargeMa(p, c.ISd25Ma, tray.RackC) * t.DtH / o.NominalAh * o.DVdSocV; // mA·h / Ah × V = mV
        var tr = tray.KLotMv * (Math.Exp(-t.T1H / o.TransientTauH) - Math.Exp(-t.T2H / o.TransientTauH)) * (1 + o.OverhangGain * c.FOh);
        var rx = Relax(p, t.RestH) - Relax(p, t.RestH + t.DtH);
        var temp = o.TempCoefMvPerC * (tray.T1C - tray.T2C); // OCV1 reads 0.10(T1 − 25) high, OCV2 0.10(T2 − 25)
        var leak = K(p) * LeakIntegral(c, t.Ocv1H, t.Ocv2H);
        return new(sd, tr, rx, temp, leak);
    }

    static double Relax(PhysicsConfig p, double restH) => p.Ocv.RelaxMv * Math.Exp(-Math.Max(0, restH) / p.Ocv.RelaxTauH);

    /// <summary>The OCV1 reading, mV (spec 5.5): 1000·OCV(SOC_i) + 3.6·e^(−r/1.5) + 0.10(T1 − 25) + e1, e1 = noise × z.</summary>
    public static double Ocv1Mv(PhysicsConfig p, CellTruth c, TrayConditions tray, OcvTimes t, double z) =>
        1000 * OcvV(p, c.SocI) + Relax(p, t.RestH) + p.Ocv.TempCoefMvPerC * (tray.T1C - 25) + p.Ocv.ReadNoiseMv * z;

    /// <summary>
    /// The OCV2 reading, mV: what OCV1 would read with no noise, minus ΔOCV, plus its own noise e2. Expanded, the relaxation and temperature parts are those of the
    /// OCV2 moment, so OCV1 − OCV2 = ΔOCV + e1 − e2 (spec 5.1, ε = e2 − e1 up to sign).
    /// </summary>
    public static double Ocv2Mv(PhysicsConfig p, CellTruth c, TrayConditions tray, OcvTimes t, double z)
    {
        var d = Delta(p, c, tray, t);
        var noiseless1 = 1000 * OcvV(p, c.SocI) + Relax(p, t.RestH) + p.Ocv.TempCoefMvPerC * (tray.T1C - 25);
        return noiseless1 - d.Total + p.Ocv.ReadNoiseMv * z;
    }
}

/// <summary>The other measured values that come from the hidden state (spec 5.5, 4.8, 4.1), each with the instrument noise z the caller drew.</summary>
public static class CellMeasures
{
    /// <summary>Sheets in one stack (Plant.Mes TrackOutUnits.SheetsPerStack, which this project cannot reference; PhysicsTests keeps the two equal).</summary>
    public const int SheetsPerStack = 40;

    /// <summary>P08 alignment error of the stack, signed µm (report item 5): the true mean offset delta plus the camera's noise. Negative is a shift the other way.</summary>
    public static double AlignMeanUm(PhysicsConfig p, CellTruth c, double z) => c.DeltaUm + p.StackErrorNoiseUm * z;

    /// <summary>
    /// P08 largest absolute sheet offset of the stack, µm: each of the 40 sheets sits delta + sheetSd × z_k from where it should (z_k from the machine's aux stream, a normal
    /// of two draws each, 80 in all), and the camera reports the largest |offset|. Recorded, not judged.
    /// </summary>
    public static double AlignMaxAbsUm(PhysicsConfig p, CellTruth c, IUniformSource aux)
    {
        var worst = 0.0;
        for (var k = 0; k < SheetsPerStack; k++) worst = Math.Max(worst, Math.Abs(c.DeltaUm + p.Stack.SheetSdUm * Draws.Normal(aux)));
        return worst;
    }

    /// <summary>spec 4.8: P_hipot_ng = 0.001 + 0.00015 × max(0, burr − 8).</summary>
    public static double HipotNgP(PhysicsConfig p, double burrUm) => Math.Min(1, p.Hipot.PBase + p.Hipot.PPerUm * Math.Max(0, burrUm - p.Hipot.KneeUm));

    /// <summary>
    /// P09 insulation resistance, MΩ (report item 2). The stack's u_hp decides whether it fails (u_hp &lt; P_hipot_ng, spec 9장, the v1 rule): the value is a lognormal that
    /// sits at the limit exactly when u_hp = P, exp(ln limit − sd × (Φ⁻¹(1 − u_hp) − Φ⁻¹(1 − P))), below it exactly when the stack fails, times the tester's noise exp(noise × z).
    /// </summary>
    public static double HipotIrMohm(PhysicsConfig p, CellTruth c, double z)
    {
        var h = p.Hipot;
        var pNg = HipotNgP(p, c.BurrUm);
        return Math.Exp(Math.Log(h.IrLimitMohm) - h.IrLogSd * (Draws.InverseNormal(1 - c.Draws.UHp) - Draws.InverseNormal(1 - pNg)) + h.IrNoiseLog * z);
    }

    /// <summary>P09 test voltage actually applied, V: the set voltage plus the tester's noise (one normal, two draws of the machine's aux stream). Recorded, not judged.</summary>
    public static double HipotTestVoltageV(PhysicsConfig p, IUniformSource aux) => p.Hipot.TestVoltageV + p.Hipot.VoltageNoiseV * Draws.Normal(aux);

    /// <summary>P09 leak current, µA: V ÷ MΩ is µA. Arithmetic on the two values measured, no draw. Recorded, not judged.</summary>
    public static double HipotLeakUa(double voltageV, double irMohm) => voltageV / irMohm;

    /// <summary>
    /// P09 slot 3, the stack's smallest overhang, µm (P2 Task 8, report item 14; the Hi-pot station taken as one with an X-ray head [가정]): the stack's overhang
    /// base − |delta| (spec 4.3) less the worst of its four corners, cornerSd × max(z1..z4), the four normals from the machine's aux stream (8 draws, in corner
    /// order). Judged by the equipment from below (seed lsl 100 µm, OVERHANG_LOW).
    /// </summary>
    public static double OverhangMinUm(PhysicsConfig p, CellTruth c, IUniformSource aux)
    {
        var worst = double.NegativeInfinity;
        for (var k = 0; k < 4; k++) worst = Math.Max(worst, Draws.Normal(aux));
        return p.Stack.OverhangBaseUm - Math.Abs(c.DeltaUm) - p.Overhang.CornerSdUm * worst;
    }

    /// <summary>P20 and P22 ACIR, mΩ: the cell's true ACIR (CellTruthX) plus the meter's noise N(0, noiseMohm), one normal (two draws) of the machine's aux stream.</summary>
    public static double AcirMohm(PhysicsConfig p, CellTruthX x, IUniformSource aux) => x.AcirTrueMohm + p.Acir.NoiseMohm * Draws.Normal(aux);

    /// <summary>A charger channel's fixed capacity bias, Ah: channel sdAh × one normal (two draws) of the channel's own stream (phys:channel:{rack}:{slot}:{pos}).</summary>
    public static double ChannelBiasAh(PhysicsConfig p, IUniformSource channel) => p.Channel.SdAh * Draws.Normal(channel);

    /// <summary>P14, P15, P18, P19 capacity values, Ah: a multiple of the capacity plus noise (P18 = q_true + N(0, 0.05), spec 5.5). The charges (P14, P15) see the capacity before the low-capacity loss.</summary>
    public static double CapacityAh(PhysicsConfig p, int op, CellTruth c, double z)
    {
        if (!p.CapacityMeasures.TryGetValue(op, out var m)) throw new InvalidOperationException($"P{op:00} 은 용량 측정 공정이 아닙니다(physics measure.capacity).");
        return m.PerAh * (op is 14 or 15 ? c.QChargeAh : c.QTrueAh) + m.SdAh * z;
    }
}

/// <summary>An aging operation's temperature summary, °C: the tray's average over its stay, and the lowest and highest the chamber or rack logged.</summary>
public sealed record AgingTemps(double AvgC, double MinC, double MaxC);

/// <summary>
/// Environment values (spec 6.5): what the dry room and the aging chambers report in their Track-outs' Summary words. The line passes the stream named
/// after the thing (LinePhysics: phys:env:dry:{hour}, phys:tray:{lot}:chamber:{op}), so no cell value and no other stream moves. One normal (two draws) each.
/// </summary>
public static class EnvMeasures
{
    /// <summary>The dry room's dew point in one factory hour, °C: dewMean + dewSd × z [spec 6.5 −45 ± 0.8 °C 가정; the spec's OU process simplified to one value per hour, 가정].</summary>
    public static double DewPointC(PhysicsConfig p, IUniformSource hour) => p.Env.DewMeanC + p.Env.DewSdC * Draws.Normal(hour);

    /// <summary>P13's (pre-aging) or P16's (HT chamber) average temperature for one tray: 25 + N(0, 0.5) [E] or 60 + N(0, 0.5) [spec 6.5 가정].</summary>
    public static double ChamberAvgC(PhysicsConfig p, int op, IUniformSource tray) => op switch
    {
        13 => p.Env.PreAgingMeanC + p.Env.PreAgingSdC * Draws.Normal(tray),
        16 => p.Env.ChamberMeanC + p.Env.ChamberSdC * Draws.Normal(tray),
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, "챔버 온도는 P13, P16 에만 있습니다(P21 은 트레이의 랙 온도)."),
    };

    /// <summary>The summary around an average: the minimum and maximum spreadC (0.3 °C [E]) below and above it.</summary>
    public static AgingTemps Around(PhysicsConfig p, double avgC) => new(avgC, avgC - p.Env.SpreadC, avgC + p.Env.SpreadC);
}
