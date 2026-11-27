using Plant.Mes.TrackOut;
using ProvingLine.Contracts;

namespace Api.Tests;

/// <summary>
/// MES's P22 judgment: the OCV2 tester judges only the OCV2 range; MES judges the drop OCV1 − OCV2 with the tray rule (OcvDropRule, one
/// arithmetic), and reports K = drop over the days between the readings (mV/day) and the same limit as a K limit. A cell with no OCV1 is MES NG (fails closed).
/// </summary>
public class OcvJudgeTests
{
    const double Ocv1 = 3.48;

    /// <summary>n cells at positions 1..n, each with the same drop except the ones named.</summary>
    static List<OcvPair> Pairs(int n = 24, double drop = 0.0030, params (int Pos, double Drop)[] other) =>
        [.. Enumerable.Range(1, n).Select(p => new OcvPair(p, Ocv1, Ocv1 - (other.FirstOrDefault(o => o.Pos == p) is { Pos: > 0 } o ? o.Drop : drop)))];

    [Fact]
    public void Mes_ocv_rule_is_ocv_drop_rule()
    {
        var rng = new Random(20261119);
        for (var tray = 0; tray < 1000; tray++)
        {
            var n = rng.Next(1, 25);
            var cells = Enumerable.Range(1, n).Select(p => new OcvPair(p, 3.48 + rng.NextDouble() * 0.002, 3.477 + rng.NextDouble() * 0.004 - (rng.Next(20) == 0 ? 0.004 : 0))).ToList();
            double? usl = rng.Next(10) == 0 ? null : 0.0024;
            var expected = OcvDropRule.Judge(cells, usl);
            var mes = OcvJudge.Judge(cells, [], usl, 7.0);
            Assert.Equal(n, mes.Count);
            foreach (var c in cells) Assert.Equal(expected[c.Pos], mes[c.Pos].Result);
        }
    }

    [Fact]
    public void K_is_drop_over_days()
    {
        var v = OcvJudge.Judge(Pairs(drop: 0.0030), [], 0.0024, 7.0)[1];
        Assert.Equal(0.0030 * 1000 / 7.0, v.KValue!.Value, 12);
        Assert.Equal(0.0030, v.DropV!.Value, 12);
        Assert.False(v.NoOcv1);
    }

    [Fact]
    public void K_limit_is_the_drop_limit_over_days()
    {
        var cells = Pairs(24, 0.0030, (3, 0.0060), (4, 0.0010));
        var all = OcvJudge.Judge(cells, [], 0.0024, 6.5);
        var median = OcvDropRule.LowerMedian(cells.Select(OcvDropRule.Drop));
        Assert.All(all.Values, v => Assert.Equal((median + 0.0024) * 1000 / 6.5, v.KLimitMvPerDay!.Value, 12));
        Assert.All(all.Values, v => Assert.Equal(median, v.MedianDropV!.Value, 15));
        Assert.Equal(CellResult.Ng, all[3].Result); // 6.0 mV − 3.0 mV > 2.4 mV
        Assert.Equal(CellResult.Ok, all[4].Result);
    }

    /// <summary>Review Focus 2: fewer than 12 judged cells keep the fixed 5.4 mV rule after the move to MES, and the K limit says the same limit.</summary>
    [Fact]
    public void Mes_ocv_rule_uses_fixed_limit_below_12_cells()
    {
        var all = OcvJudge.Judge(Pairs(11, 0.0050, (2, 0.0055)), [], 0.0024, 7.0);
        Assert.Equal(CellResult.Ng, all[2].Result);   // 5.5 mV > 5.4 mV
        Assert.Equal(CellResult.Ok, all[1].Result);   // 5.0 mV: under the fixed limit, though 12 cells would judge it on the median
        Assert.All(all.Values, v => Assert.Equal(OcvDropRule.FixedLimitV * 1000 / 7.0, v.KLimitMvPerDay!.Value, 12));
        Assert.All(all.Values, v => Assert.Null(v.MedianDropV));
    }

    /// <summary>Review Focus 3: a cell without OCV1 is MES NG with no drop and no K, and is not part of its tray's judgment (the other cells are judged without it).</summary>
    [Fact]
    public void Cell_without_ocv1_is_mes_ng_not_a_mismatch()
    {
        // 12 cells with OCV1 (median rule) and position 13 without; with 13 judged, a 13th low drop would move the median
        var cells = Pairs(12, 0.0030, (12, 0.0056));
        var all = OcvJudge.Judge(cells, [13], 0.0024, 7.0);
        Assert.Equal(13, all.Count);
        Assert.Equal(new OcvVerdict(CellResult.Ng, null, all[1].MedianDropV, null, all[1].KLimitMvPerDay, true), all[13]);
        Assert.Equal(OcvDropRule.Judge(cells, 0.0024)[12], all[12].Result);
        Assert.Equal(CellResult.Ng, all[12].Result);
        Assert.All(Enumerable.Range(1, 11), p => Assert.Equal(CellResult.Ok, all[p].Result));
        // no limit at all: still NG (MES cannot say the cell is good without its OCV1)
        Assert.Equal(CellResult.Ng, OcvJudge.Judge([], [5], null, 7.0)[5].Result);
        Assert.Throws<ArgumentException>(() => OcvJudge.Judge(cells, [1], 0.0024, 7.0));
    }

    /// <summary>
    /// Carry note N12: 11 cells with OCV1 and one without. The one without is left out of the count, so the tray is judged on 11 cells: the fixed 5.4 mV rule,
    /// no median on any verdict (the cell without OCV1 included), the K limit the fixed limit over the days.
    /// </summary>
    [Fact]
    public void Eleven_with_ocv1_and_one_without_keep_the_fixed_rule()
    {
        var all = OcvJudge.Judge(Pairs(11, 0.0050, (2, 0.0055)), [12], 0.0024, 7.0);
        Assert.Equal(12, all.Count);
        Assert.Equal(CellResult.Ok, all[1].Result);   // 5.0 mV: under 5.4 mV; on a 12-cell median rule it would be judged against median + 2.4 mV instead
        Assert.Equal(CellResult.Ng, all[2].Result);   // 5.5 mV > 5.4 mV
        Assert.Equal(CellResult.Ng, all[12].Result);
        Assert.True(all[12].NoOcv1);
        Assert.All(all.Values, v => Assert.Null(v.MedianDropV));
        Assert.All(all.Values, v => Assert.Equal(OcvDropRule.FixedLimitV * 1000 / 7.0, v.KLimitMvPerDay!.Value, 12));
    }

    /// <summary>
    /// Carry note N13: a bound position with no OCV2 value (no reading, or one without slot 0) cannot be judged on its drop either: MES NG (fails closed), NoOcv2,
    /// no drop and no K, and left out of the tray's median like a cell without OCV1.
    /// </summary>
    [Fact]
    public void Cell_without_ocv2_is_mes_ng()
    {
        var cells = Pairs(12, 0.0030, (12, 0.0056));
        var all = OcvJudge.Judge(cells, [], 0.0024, 7.0, withoutOcv2: [13]);
        Assert.Equal(13, all.Count);
        Assert.Equal(new OcvVerdict(CellResult.Ng, null, all[1].MedianDropV, null, all[1].KLimitMvPerDay, false, NoOcv2: true), all[13]);
        Assert.Equal(OcvDropRule.Judge(cells, 0.0024)[12], all[12].Result);
        Assert.All(Enumerable.Range(1, 11), p => Assert.Equal(CellResult.Ok, all[p].Result));
        Assert.Equal(CellResult.Ng, OcvJudge.Judge([], [], null, 7.0, withoutOcv2: [5])[5].Result);   // no limit at all: still NG
        Assert.Throws<ArgumentException>(() => OcvJudge.Judge(cells, [], 0.0024, 7.0, withoutOcv2: [1]));
        Assert.Throws<ArgumentException>(() => OcvJudge.Judge(cells, [13], 0.0024, 7.0, withoutOcv2: [13]));
    }
}
