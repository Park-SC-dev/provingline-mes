using Dapper;
using Npgsql;

namespace Plant.Mes.TrackOut;

/// <summary>One mdm.grade_bins row (0014): the grade, its rank, and its conditions; a null bound is no condition. GradeBinId is the row's key (null outside the database).</summary>
public sealed record GradeBin(string Grade, int Rank, double? MinDischargeAh, double? MaxAcirMohm, double? MaxKValue, int? GradeBinId = null);

/// <summary>A grading result: the grade and the bin row that gave it, or why no grade is given (Withheld: no_discharge, no_acir, no_k). Exactly one of the two sides is set.</summary>
public sealed record GradeOutcome(string? Grade, int? GradeBinId, string? Withheld);

/// <summary>
/// The MES grade of an OK cell at P23 Track-out (report item 3): the first bin in rank order whose every condition the cell meets, a bound itself included
/// (discharge ≥ min, ACIR ≤ max, K ≤ max); a cell no bin takes gets the last rank. Fails closed: a cell without a stored P18 discharge gets no grade
/// (withheld, no_discharge), never the best bin. ACIR and K are stored at P22 since Task 7 (values_extra acir_mohm, the tester's reading, and k_value, MES's
/// OcvJudge, in mV/day, the unit of max_k_value), so a cell missing either is withheld too (no_acir, no_k): AcirKRequired is on.
/// In line1-ci K is about 100 times its line 1 value (the time scale shortens the P20→P22 wait, not the self-discharge), so grades there are only A|B|C (ruling F3).
/// </summary>
public static class GradeRule
{
    /// <summary>Whether a cell needs a stored ACIR and K to be graded. False before Task 7 (nothing stored them); on since Task 7 stores both at P22.</summary>
    public const bool AcirKRequired = true;

    public const string NoDischarge = "no_discharge", NoAcir = "no_acir", NoK = "no_k";

    public static GradeOutcome Evaluate(IReadOnlyList<GradeBin> bins, double? dischargeAh, double? acirMohm, double? kValue, bool acirKRequired = AcirKRequired)
    {
        if (bins.Count == 0) throw new ArgumentException("등급 구간(mdm.grade_bins)이 없습니다.", nameof(bins));
        if (dischargeAh is null) return new(null, null, NoDischarge);
        if (acirKRequired && acirMohm is null) return new(null, null, NoAcir);
        if (acirKRequired && kValue is null) return new(null, null, NoK);
        var ordered = bins.OrderBy(b => b.Rank).ToList();
        static bool AtMost(double? value, double? max) => value is not { } v || max is not { } m || v <= m; // a missing value reaches here only with acirKRequired off
        var bin = ordered.FirstOrDefault(b => (b.MinDischargeAh is not { } min || dischargeAh >= min) && AtMost(acirMohm, b.MaxAcirMohm) && AtMost(kValue, b.MaxKValue))
            ?? ordered[^1];
        return new(bin.Grade, bin.GradeBinId, null);
    }

    /// <summary>The grade alone; null when it is withheld (Evaluate says why).</summary>
    public static string? Grade(IReadOnlyList<GradeBin> bins, double? dischargeAh, double? acirMohm, double? kValue, bool acirKRequired = AcirKRequired) =>
        Evaluate(bins, dischargeAh, acirMohm, kValue, acirKRequired).Grade;

    /// <summary>The bins valid at a factory time (the run's Track-in, as the spec rows), rank order. Empty on a database seeded before 0014.</summary>
    public static async Task<IReadOnlyList<GradeBin>> BinsAsync(NpgsqlConnection c, NpgsqlTransaction tx, long at, CancellationToken ct) =>
        (await c.QueryAsync<GradeBin>(new CommandDefinition("""
            SELECT grade AS Grade, rank::int AS Rank, min_discharge_ah AS MinDischargeAh, max_acir_mohm AS MaxAcirMohm, max_k_value AS MaxKValue, grade_bin_id AS GradeBinId
            FROM mdm.grade_bins WHERE valid @> @at::bigint ORDER BY rank, grade
            """, new { at }, tx, cancellationToken: ct))).ToList();
}
