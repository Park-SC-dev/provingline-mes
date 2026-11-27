namespace FactorySim.Physics;

/// <summary>
/// What a formation channel reports for one cell at the end of P15's charge step (spec 6.2, report item 9): the voltage it ended at, the charge it put in, the
/// cell's highest temperature during the step and the coulombic efficiency. Values only, before any channel bias or PLC step.
/// </summary>
public sealed record FormationStep(double EndV, double ChargeAh, double MaxTempC, double CoulombicEff);

/// <summary>One recorded point of a formation channel's charge curve: seconds from the step's start, cell voltage (V), current (A, charging positive), cell temperature (degC).</summary>
public sealed record CurvePoint(double TS, double V, double I, double TC);

/// <summary>
/// The P15 formation step summary. FORM_V_FAULT is a voltage fault, so the equipment judges the end voltage (lsl 4.191 V), not the charge.
/// The charge is the formula P15 has always used (1.15 × q_charge + 1.108 z, CellMeasures.CapacityAh), and the end voltage is tied to the same z through it:
/// a cell that took less charge stops short of 4.20 V by endVPerSd per chargeSd Ah below 1.15 × designAh, so the cells the voltage rule finds are the ones the
/// old charge rule found. The charger channel's bias is an error of the Ah meter: the line adds it to the reported charge only, never to EndV (ruling G8).
/// The temperature rise and the efficiency come from the machine's aux stream, two draws each, in that order (slots 2 and 3).
/// The P15 charge curve (P2 Task 5, Curve) ends on these values, so it lives beside them.
/// </summary>
public static class FormationModel
{
    /// <summary>The whole summary of one cell: the charge and end voltage from the instrument draw z, then the temperature and the efficiency from aux (four draws).</summary>
    public static FormationStep Step(PhysicsConfig p, CellTruth c, double z, IUniformSource aux)
    {
        var charge = CellMeasures.CapacityAh(p, 15, c, z);
        var endV = EndV(p, charge);
        var maxTemp = MaxTempC(p, aux);
        return new FormationStep(endV, charge, maxTemp, CoulombicEff(p, aux));
    }

    /// <summary>The end voltage of a cell that took chargeAh (without the channel's bias): 4.20 V at 1.15 × designAh, endVPerSd lower per chargeSd Ah less. No draw.</summary>
    public static double EndV(PhysicsConfig p, double chargeAh)
    {
        var f = p.Formation;
        return f.EndVNominalV + f.EndVPerSdV * (chargeAh - p.CapacityMeasures[15].PerAh * p.Capacity.DesignAh) / f.ChargeSdAh;
    }

    /// <summary>The cell's highest temperature during the step, degC: the rack's ambient plus a rise ΔT ~ N(mean, sd). Two draws of aux.</summary>
    public static double MaxTempC(PhysicsConfig p, IUniformSource aux) => p.Formation.AmbientC + p.Formation.TempRiseMeanC + p.Formation.TempRiseSdC * Draws.Normal(aux);

    /// <summary>
    /// The coulombic efficiency the formation channel reports for the cell (1.0 = no loss; spec 6.2's 8 % irreversible first-charge loss gives 0.92), N(mean, sd),
    /// two draws of aux. A recorded value drawn on its own: it is not the ratio of the modelled P15 charge (1.15·Q) and P18 discharge (1.0·Q), and nothing reads it.
    /// </summary>
    public static double CoulombicEff(PhysicsConfig p, IUniformSource aux) => p.Formation.CoulombicEffMean + p.Formation.CoulombicEffSd * Draws.Normal(aux);

    // ───────────── the charge curve ─────────────

    /// <summary>
    /// The P15 charge curve of one cell as its channel records it (spec 6.2, physics.v2.json formationCurve), ending on the step summary the channel reported:
    /// CONTACT_CHECK (no current, the open-circuit voltage at P14's state of charge, contactS seconds), CC_CHARGE at cRate × designAh until the voltage reaches
    /// step.EndV, CV_CHARGE at step.EndV with the current falling exponentially to cutoffC × designAh. REST is not part of this curve [가정].
    /// <list type="bullet">
    /// <item>The current is linear between recorded points (the curve's own definition), so the trapezoid of the points is the charge: step.ChargeAh within
    /// floating error. CC carries ccShare of it (a normal of the stream, cut to 0.5..0.98), CV the rest; the CV time axis is scaled by a factor near 1 so its
    /// sampled trapezoid is exactly its share.</item>
    /// <item>The CC voltage is the Chen 2020 OCV shape (spec 6.1, another chemistry: shape only) plus I·R with R the cell's DC resistance (a normal of the stream),
    /// stretched so its last point is step.EndV exactly.</item>
    /// <item>The temperature starts at the rack's ambient, reaches step.MaxTempC at the end of CC (the curve's highest point) and cools in CV with tempTauS.</item>
    /// <item>Points are kept by the recording rule: ΔV ≥ recordDv, ΔI ≥ recordDi or recordS seconds since the last kept point [V Neware; 60 s 가정], sampled every
    /// second, plus every state change. A few hundred points per cell.</item>
    /// </list>
    /// Draws: two normals (four draws) of curve, in that order, whatever the cell; the line passes the cell's own Fresh stream phys:curve:{stack}, so making a curve
    /// moves no other stream and no measured value. The cell's hidden state is not read: the curve is drawn from what the channel reported.
    /// </summary>
    public static IReadOnlyList<CurvePoint> Curve(PhysicsConfig p, FormationStep step, IUniformSource curve)
    {
        var k = p.FormationCurve;
        var share = Math.Clamp(k.CcShareMean + k.CcShareSd * Draws.Normal(curve), 0.5, 0.98);
        var rOhm = Math.Max(0.1, k.DcrMeanMohm + k.DcrSdMohm * Draws.Normal(curve)) / 1000;
        if (!(step.ChargeAh > 0)) throw new ArgumentOutOfRangeException(nameof(step), step.ChargeAh, "충전량이 0 이하인 셀은 충전 곡선이 없습니다.");

        var iCc = k.CRate * p.Capacity.DesignAh;
        var iEnd = k.CutoffC * p.Capacity.DesignAh;
        var (qCc, qCv) = (share * step.ChargeAh, (1 - share) * step.ChargeAh);
        var t0 = k.ContactS;
        var tCc = 3600 * qCc / iCc;
        var ambient = Math.Min(p.Formation.AmbientC, step.MaxTempC);
        var s0 = p.CapacityMeasures[14].PerAh;                  // P14 put this much of the design capacity in [가정]
        var sCcEnd = s0 + (1 - s0) * share;
        double Shape(double x) => OcvShapeV(s0 + (sCcEnd - s0) * x);
        var (g0, g1) = (Shape(0), Shape(1));
        var vOpen = g0;
        var vStart = g0 + iCc * rOhm;
        double Vcc(double x) => g1 > g0 ? vStart + (step.EndV - vStart) * (Shape(x) - g0) / (g1 - g0) : vStart + (step.EndV - vStart) * x;
        double Tcc(double x) => ambient + (step.MaxTempC - ambient) * Math.Pow(x, 1.5);

        var points = new List<CurvePoint> { new(0, vOpen, 0, ambient), new(t0, vOpen, 0, ambient), new(t0, vStart, iCc, ambient) };
        var last = points[^1];
        for (var t = Math.Floor(t0) + 1; t < t0 + tCc; t++)
        {
            var x = (t - t0) / tCc;
            var v = Vcc(x);
            if (Math.Abs(v - last.V) >= k.RecordDv || t - last.TS >= k.RecordS) points.Add(last = new CurvePoint(t, v, iCc, Tcc(x)));
        }
        var ccEnd = t0 + tCc;
        points.Add(new CurvePoint(ccEnd, step.EndV, iCc, step.MaxTempC));

        // CV: I(u) = iCc·exp(−u/τ) down to iEnd; τ so that the continuous charge is qCv, then the sampled points' trapezoid is scaled onto qCv exactly
        var ratio = iEnd / iCc;
        var tau = 3600 * qCv / (iCc * (1 - ratio));
        var uEnd = tau * Math.Log(1 / ratio);
        var cv = new List<(double U, double I)> { (0, iCc) };
        for (var u = 1.0; u < uEnd; u++)
        {
            var i = iCc * Math.Exp(-u / tau);
            if (cv[^1].I - i >= k.RecordDi || u - cv[^1].U >= k.RecordS) cv.Add((u, i));
        }
        cv.Add((uEnd, iEnd));
        var area = 0.0;
        for (var j = 0; j + 1 < cv.Count; j++) area += (cv[j + 1].U - cv[j].U) * (cv[j].I + cv[j + 1].I) / 2;
        var scale = 3600 * qCv / area;
        for (var j = 1; j < cv.Count; j++)
        {
            var dt = scale * cv[j].U;
            points.Add(new CurvePoint(ccEnd + dt, step.EndV, cv[j].I, ambient + (step.MaxTempC - ambient) * Math.Exp(-dt / k.TempTauS)));
        }
        return points;
    }

    /// <summary>
    /// The open-circuit voltage's shape over the state of charge (spec 6.1, Chen 2020 LG M50 fit [확인: PyBaMM 코드]; graphite-SiOx/NMC811, another chemistry than
    /// this cell's, so the curve uses its shape only and is stretched onto the reported end voltage). No draw.
    /// </summary>
    public static double OcvShapeV(double soc)
    {
        var x = 0.0279 + soc * (0.9014 - 0.0279);
        var y = 0.9084 - soc * (0.9084 - 0.2661);
        var ua = 1.9793 * Math.Exp(-39.3631 * x) + 0.2482 - 0.0909 * Math.Tanh(29.8538 * (x - 0.1234)) - 0.04478 * Math.Tanh(14.9159 * (x - 0.2769))
                 - 0.0205 * Math.Tanh(30.4444 * (x - 0.6103));
        var uc = -0.8090 * y + 4.4875 - 0.0428 * Math.Tanh(18.5138 * (y - 0.5542)) - 17.7326 * Math.Tanh(15.7890 * (y - 0.3117)) + 17.5842 * Math.Tanh(15.9308 * (y - 0.3120));
        return uc - ua;
    }
}
