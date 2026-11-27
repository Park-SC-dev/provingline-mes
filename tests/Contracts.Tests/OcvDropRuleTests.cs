using ProvingLine.Contracts;

namespace Contracts.Tests;

/// <summary>The P22 rule every reader shares: the lower median, the 2.4 mV tray rule, the fixed fallback under twelve cells.</summary>
public class OcvDropRuleTests
{
    static List<OcvPair> Tray(params double[] dropsMv) => [.. dropsMv.Select((d, i) => new OcvPair(i + 1, 3.55, 3.55 - d / 1000))];

    [Fact]
    public void Lower_median_is_a_value_of_the_set_never_an_average()
    {
        Assert.Equal(2.0, OcvDropRule.LowerMedian([4.0, 1.0, 3.0, 2.0])); // even count: the lower of the two middle values
        Assert.Equal(3.0, OcvDropRule.LowerMedian([5.0, 1.0, 3.0]));
    }

    [Fact]
    public void Tray_rule_judges_over_the_median_and_the_fixed_rule_below_twelve_cells()
    {
        var warm = Tray([.. Enumerable.Repeat(6.0, 22), 8.0, 9.0]); // a warm tray: every drop over 5.4 mV, two over the median by more than 2.4 mV
        var judged = OcvDropRule.Judge(warm, 0.0024);
        Assert.Equal(["NG"], judged.Where(x => x.Key == 24).Select(x => x.Value));
        Assert.Equal(22, judged.Values.Count(v => v == "OK") - 1); // 8.0 is 2.0 over: OK
        var small = Tray([.. Enumerable.Repeat(3.0, 10), 5.5]);
        Assert.Equal("NG", OcvDropRule.Judge(small, 0.0024)[11]); // eleven cells: fixed 5.4 mV
        Assert.All(OcvDropRule.Judge(warm, null).Values, v => Assert.Equal("OK", v));
    }
}
