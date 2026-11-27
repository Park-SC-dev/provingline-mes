namespace FactorySim.Physics;

/// <summary>
/// What the coating gauge saw over one mother roll (P03): the mean, smallest, largest and sample standard deviation of its profiles (mg/cm²/side),
/// how many profiles, and the roll length whose profile lay outside the NG band around nominal (profiles × the metres between two scans).
/// </summary>
public sealed record RollLoadingSummary(double Mean, double Min, double Max, double Sd, int Profiles, double NgLengthM);

/// <summary>
/// The electrode operations' measured values (P2 Task 2, process-units 4장 P01~P07, report items 7 and 19). Each value comes from the thing's own stream, which the
/// line names (LinePhysics: phys:roll:{code}:profile, :eps, :slit; phys:batch:{code}:qc; phys:coil:{code}:ccd), so a breakdown or another measurement moves none of
/// them. A normal takes two draws (Draws.Normal); the counts below say how many a call takes.
/// </summary>
public static class ElectrodeMeasures
{
    /// <summary>Profiles over one roll: round(roll length / (line speed × scan time / 60)) — 3,000 m / 3 m = 1,000 [E 계산].</summary>
    public static int ProfileCount(PhysicsConfig p) => (int)Math.Round(p.Coater.RollLengthM / ProfileSpacingM(p));

    /// <summary>The metres of roll between two scans of the gauge: line speed (m/min) × scan time (s) / 60.</summary>
    public static double ProfileSpacingM(PhysicsConfig p) => p.Coater.LineSpeedMMin * p.Coater.ScanS / 60.0;

    /// <summary>
    /// The gauge's profiles over a roll whose true loading is lRoll: each profile lRoll + profileSd·z (the roll's spread along its length), read with the gauge's
    /// noise gaugeSd·z, four draws per profile in that order. NgLengthM counts profiles further than ngBand from nominal.
    /// </summary>
    public static RollLoadingSummary Loading(PhysicsConfig p, double lRoll, IUniformSource profile)
    {
        var c = p.Coater;
        var n = ProfileCount(p);
        double sum = 0, min = double.PositiveInfinity, max = double.NegativeInfinity;
        var ng = 0;
        var values = new double[n];
        for (var i = 0; i < n; i++)
        {
            var truth = lRoll + c.ProfileSdMgCm2 * Draws.Normal(profile);
            var v = truth + c.GaugeSdMgCm2 * Draws.Normal(profile);
            values[i] = v;
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
            if (Math.Abs(v - p.Loading.NominalMgCm2) > c.NgBandMgCm2) ng++;
        }
        var mean = sum / n;
        var ss = 0.0;
        foreach (var v in values) ss += (v - mean) * (v - mean);
        return new RollLoadingSummary(mean, min, max, n > 1 ? Math.Sqrt(ss / (n - 1)) : 0, n, ng * ProfileSpacingM(p));
    }

    /// <summary>Coated thickness per side before calendering, µm: 10 × loading (mg/cm²) / coat density (g/cm³).</summary>
    public static double CoatThicknessUm(PhysicsConfig p, double loading) => 10 * loading / p.Coater.CoatDensityPreGCm3;

    /// <summary>Calendered thickness per side, µm: 10 × loading / (true density × (1 − ε)). 20 mg/cm², ε 0.30 → 58.9 µm.</summary>
    public static double CalenderedThicknessUm(PhysicsConfig p, double loading, double eps) => 10 * loading / DensityGCm3(p, eps);

    public static double PorosityPct(double eps) => 100 * eps;

    /// <summary>Electrode density after calendering, g/cm³: true density × (1 − ε).</summary>
    public static double DensityGCm3(PhysicsConfig p, double eps) => p.Calender.TrueDensityGCm3 * (1 - eps);

    /// <summary>The coil's porosity ε ~ N(mean, sd) (spec 3.1), two draws.</summary>
    public static double Porosity(PhysicsConfig p, IUniformSource s) => p.Calender.PorosityMean + p.Calender.PorositySd * Draws.Normal(s);

    /// <summary>P01 solids, wt%: two draws. Drawn before the viscosity from the same batch stream.</summary>
    public static double SolidPct(PhysicsConfig p, IUniformSource s) => p.Slurry.SolidMeanPct + p.Slurry.SolidSdPct * Draws.Normal(s);

    /// <summary>P01 viscosity, cP: two draws, after the solids.</summary>
    public static double ViscosityCp(PhysicsConfig p, IUniformSource s) => p.Slurry.ViscosityMeanCp + p.Slurry.ViscositySdCp * Draws.Normal(s);

    /// <summary>P05 slit width, mm: two draws.</summary>
    public static double WidthMm(PhysicsConfig p, IUniformSource s) => p.Slitter.WidthMeanMm + p.Slitter.WidthSdMm * Draws.Normal(s);

    /// <summary>P06 Karl Fischer moisture of a dry batch, ppm: two draws.</summary>
    public static double MoisturePpm(PhysicsConfig p, IUniformSource s) => p.Dryer.MoistureMeanPpm + p.Dryer.MoistureSdPpm * Draws.Normal(s);

    /// <summary>
    /// P07 the coil's tab CCD NG count ~ Binomial(tabs per coil, NG rate): the inverse of its distribution function at one draw, the probabilities built up term by
    /// term (pmf(k + 1) = pmf(k) × (n − k) / (k + 1) × q / (1 − q)), plain arithmetic, so every runtime gives the same count.
    /// </summary>
    public static int TabNgCount(PhysicsConfig p, IUniformSource s)
    {
        var u = s.NextDouble();
        var n = p.Notcher.TabsPerCoil;
        var q = p.Notcher.TabNgRate;
        var pmf = Math.Exp(n * Math.Log(1 - q));
        var cdf = pmf;
        var k = 0;
        while (u >= cdf && k < n)
        {
            pmf *= (double)(n - k) / (k + 1) * q / (1 - q);
            k++;
            cdf += pmf;
            if (pmf == 0) break; // far in the tail: nothing more to add
        }
        return k;
    }
}
