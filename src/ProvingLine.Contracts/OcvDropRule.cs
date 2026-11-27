namespace ProvingLine.Contracts;

/// <summary>One cell of a P22 judgment: its position, its OCV1 (P20) and OCV2 readings in volts, as stored (wip.cell_results.value_num).</summary>
public readonly record struct OcvPair(int Pos, double Ocv1V, double Ocv2V);

/// <summary>
/// The P22 OCV2 rule (process-units P22): NG when a cell's drop OCV1 − OCV2 is more than the spec row's usl (2.4 mV) above the median
/// drop of the cells judged with it in the same tray; a tray with fewer than MinCells such cells falls back to a fixed limit on the drop itself.
/// The limit is the mdm.spec_limits row of P22 (characteristic ocv_drop_v, usl in volts); FixedLimitV and MinCells are this rule's own [가정] constants.
/// MES only: MES applies it at the P22 Track-out (Plant.Mes OcvJudge), and INV-M7 repeats the same arithmetic in SQL; the OCV2 tester judges only its
/// OCV2 range and never calls this. The drop is one subtraction of the two stored doubles, the median is the lower middle value (percentile_disc(0.5)), never an
/// average, so every reader computes the same double and agrees at the limit.
/// </summary>
public static class OcvDropRule
{
    public const string Characteristic = "ocv_drop_v";

    /// <summary>Fixed limit on the drop, V: value table C mean + 4σ, 5.4 mV [가정]. Used below MinCells.</summary>
    public const double FixedLimitV = 0.0054;

    /// <summary>Fewer judged cells than this in the tray: the fixed rule (spec 5.3) [가정].</summary>
    public const int MinCells = 12;

    public static double Drop(OcvPair c) => c.Ocv1V - c.Ocv2V;

    /// <summary>The lower median of the drops: sorted, the value at (n − 1) / 2.</summary>
    public static double LowerMedian(IEnumerable<double> drops)
    {
        var sorted = drops.Order().ToList();
        if (sorted.Count == 0) throw new ArgumentException("셀이 없습니다.", nameof(drops));
        return sorted[(sorted.Count - 1) / 2];
    }

    /// <summary>OK or NG of each cell, by position. usl is the spec row's usl (V); null: nothing is NG (no limit to judge with).</summary>
    public static IReadOnlyDictionary<int, string> Judge(IReadOnlyCollection<OcvPair> cells, double? usl)
    {
        var result = new Dictionary<int, string>();
        if (cells.Count == 0) return result;
        if (usl is not { } limit)
        {
            foreach (var c in cells) result[c.Pos] = CellResult.Ok;
            return result;
        }
        if (cells.Count < MinCells)
        {
            foreach (var c in cells) result[c.Pos] = Drop(c) > FixedLimitV ? CellResult.Ng : CellResult.Ok;
            return result;
        }
        var median = LowerMedian(cells.Select(Drop));
        foreach (var c in cells) result[c.Pos] = Drop(c) - median > limit ? CellResult.Ng : CellResult.Ok;
        return result;
    }
}
