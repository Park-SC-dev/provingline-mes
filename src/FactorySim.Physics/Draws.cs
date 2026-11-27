namespace FactorySim.Physics;

/// <summary>A source of fractions in [0, 1): FactorySim's RngStream. The physics never owns a generator, so the stream keys and checkpoints stay FactorySim's.</summary>
public interface IUniformSource
{
    double NextDouble();
}

/// <summary>The fixed-draw helpers every physics value uses: a normal always takes two fractions (Box-Muller, cosine half), as SimpleDistributionModel does.</summary>
public static class Draws
{
    public static double Normal(IUniformSource s)
    {
        var u1 = 1.0 - s.NextDouble(); // (0, 1]: log(0) never happens
        var u2 = s.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>
    /// The standard normal quantile (Acklam's rational approximation, relative error under 1.2e-9). Plain arithmetic only, so every runtime gives the same double.
    /// p is clamped into [1e-12, 1 - 1e-12].
    /// </summary>
    public static double InverseNormal(double p)
    {
        p = Math.Clamp(p, 1e-12, 1 - 1e-12);
        const double plow = 0.02425, phigh = 1 - plow;
        double[] a = [-3.969683028665376e+01, 2.209460984245205e+02, -2.759285104469687e+02, 1.383577518672690e+02, -3.066479806614716e+01, 2.506628277459239e+00];
        double[] b = [-5.447609879822406e+01, 1.615858368580409e+02, -1.556989798598866e+02, 6.680131188771972e+01, -1.328068155288572e+01];
        double[] c = [-7.784894002430293e-03, -3.223964580411365e-01, -2.400758277161838e+00, -2.549732539343734e+00, 4.374664141464968e+00, 2.938163982698783e+00];
        double[] d = [7.784695709041462e-03, 3.224671290700398e-01, 2.445134137142996e+00, 3.754408661907416e+00];
        if (p < plow)
        {
            var q = Math.Sqrt(-2 * Math.Log(p));
            return (((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        if (p > phigh)
        {
            var q = Math.Sqrt(-2 * Math.Log(1 - p));
            return -(((((c[0] * q + c[1]) * q + c[2]) * q + c[3]) * q + c[4]) * q + c[5]) / ((((d[0] * q + d[1]) * q + d[2]) * q + d[3]) * q + 1);
        }
        var r = p - 0.5;
        var s = r * r;
        return (((((a[0] * s + a[1]) * s + a[2]) * s + a[3]) * s + a[4]) * s + a[5]) * r / (((((b[0] * s + b[1]) * s + b[2]) * s + b[3]) * s + b[4]) * s + 1);
    }

    /// <summary>A mean-preserving lognormal: mean × exp(σz − σ²/2) (spec 3.2: i_sd25, k_lot).</summary>
    public static double LogNormalMean(double mean, double logSd, double z) => mean * Math.Exp(logSd * z - logSd * logSd / 2);
}
