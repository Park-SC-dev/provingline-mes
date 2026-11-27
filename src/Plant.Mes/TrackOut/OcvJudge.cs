using ProvingLine.Contracts;

namespace Plant.Mes.TrackOut;

/// <summary>
/// MES's P22 judgment of one cell. Result is OcvDropRule's (NG for a cell without OCV1). DropV is OCV1 − OCV2 (V), MedianDropV the tray's
/// lower median drop (null below OcvDropRule.MinCells, where the fixed limit applies and no median is used), KValue the drop per day (mV/day), KLimitMvPerDay the
/// drop limit the cell was judged with, per day (null without a spec row). NoOcv1: the unit has no P20 reading; NoOcv2: its position has no P22 value (carry note
/// N13). Either way the cell is NG and its drop and K are null.
/// </summary>
public sealed record OcvVerdict(string Result, double? DropV, double? MedianDropV, double? KValue, double? KLimitMvPerDay, bool NoOcv1, bool NoOcv2 = false);

/// <summary>
/// The P22 rule as MES applies it at Track-out. The OCV2 tester judges only the OCV2 range (its spec row ocv2_v, J19); the drop over the
/// tray median is MES's: OcvDropRule, the one arithmetic INV-M7 repeats in SQL, called here and nowhere else at run time. K is the same drop over the days between
/// the readings, K = drop · 1000 / Δt (mV/day), and its limit the same limit, (median + usl) · 1000 / Δt, or the fixed 5.4 mV · 1000 / Δt below 12 cells: the
/// two say the same thing, K only in the unit a grade bin uses. Δt runs on the factory clock, so in line1-ci (waits /100) K reads about 100 times its line 1 value;
/// the judgment, on the drop, is not affected.
/// </summary>
public static class OcvJudge
{
    /// <param name="cells">The cells with an OCV1 and an OCV2 (the tray's judgment, OcvDropRule).</param>
    /// <param name="withoutOcv1">Positions with an OCV2 and no OCV1: NG (fails closed, MES cannot judge their drop), left out of the tray's median. NG even
    /// when usl is null: with no drop row nothing is NG on the drop, but a cell MES cannot judge is never passed.</param>
    /// <param name="usl">The ocv_drop_v spec row's usl (V); null: no row, nothing NG on the drop (the cells of withoutOcv1 and withoutOcv2 stay NG).</param>
    /// <param name="dtDays">Days from the lot's P20 readings to this P22 Track-out; K is null unless it is positive.</param>
    /// <param name="withoutOcv2">Bound positions with no OCV2 value (no reading, or a reading without slot 0, which CellJudge lets through only when the OCV2
    /// range has no spec row): NG like withoutOcv1 and left out of the median (carry note N13). Null: none.</param>
    public static IReadOnlyDictionary<int, OcvVerdict> Judge(IReadOnlyCollection<OcvPair> cells, IReadOnlyCollection<int> withoutOcv1, double? usl, double dtDays,
        IReadOnlyCollection<int>? withoutOcv2 = null)
    {
        withoutOcv2 ??= [];
        if (cells.Where(c => withoutOcv1.Contains(c.Pos)).Select(c => (int?)c.Pos).FirstOrDefault() is { } both)
            throw new ArgumentException($"자리 {both} 가 OCV1 있는 셀과 없는 셀 양쪽에 있습니다.", nameof(withoutOcv1));
        if (cells.Select(c => c.Pos).Concat(withoutOcv1).Where(withoutOcv2.Contains).Select(p => (int?)p).FirstOrDefault() is { } twice)
            throw new ArgumentException($"자리 {twice} 가 OCV2 없는 셀과 다른 목록에 함께 있습니다.", nameof(withoutOcv2));
        var judged = OcvDropRule.Judge(cells, usl);
        double? median = cells.Count >= OcvDropRule.MinCells ? OcvDropRule.LowerMedian(cells.Select(OcvDropRule.Drop)) : null;
        double? limitV = usl is not { } u ? null : median is { } m ? m + u : OcvDropRule.FixedLimitV;
        double? PerDay(double? v) => v is { } x && dtDays > 0 ? x * 1000 / dtDays : null;
        var result = new Dictionary<int, OcvVerdict>();
        foreach (var c in cells)
            result[c.Pos] = new(judged[c.Pos], OcvDropRule.Drop(c), median, PerDay(OcvDropRule.Drop(c)), PerDay(limitV), false);
        foreach (var pos in withoutOcv1)
            result[pos] = new(CellResult.Ng, null, median, null, PerDay(limitV), true);
        foreach (var pos in withoutOcv2)
            result[pos] = new(CellResult.Ng, null, median, null, PerDay(limitV), false, NoOcv2: true);
        return result;
    }
}
