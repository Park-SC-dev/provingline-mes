using Plant.Mes.TrackOut;

namespace Api.Tests;

/// <summary>
/// The MES grade of an OK cell at P23 (report item 3): the bins of mdm.grade_bins in rank order, the first whose every condition the cell meets; a cell no bin takes
/// gets the last rank. Fails closed: no discharge, no grade (withheld); since Task 7 stores P22's ACIR and K, a missing ACIR or K withholds it too (GradeRule.AcirKRequired).
/// Bins are the seed's [가정] A, B, C.
/// </summary>
public class GradeRuleTests
{
    static readonly GradeBin[] Bins = [new("A", 1, 80.0, 0.55, 0.60), new("B", 2, 79.0, 0.65, 0.80), new("C", 3, null, null, null)];

    [Fact] public void Grade_takes_the_first_bin_all_conditions_pass() => Assert.Equal("B", GradeRule.Grade(Bins, 79.5, 0.50, 0.40));
    [Fact] public void Missing_inputs_do_not_block_a_bin() => Assert.Equal("A", GradeRule.Grade(Bins, 80.2, null, null, acirKRequired: false)); // only with the switch off
    [Fact] public void Below_every_bin_is_the_last_rank() => Assert.Equal("C", GradeRule.Grade(Bins, 78.1, 0.9, 1.2));
    [Fact] public void A_limit_value_is_inside_the_bin() => Assert.Equal("A", GradeRule.Grade(Bins, 80.0, 0.55, 0.60));

    /// <summary>Rank decides, not the order the rows came in; one condition over its bound (ACIR, then K) is enough to fall to the next bin.</summary>
    [Fact]
    public void Rank_not_row_order_decides_and_each_condition_counts()
    {
        GradeBin[] shuffled = [Bins[2], Bins[0], Bins[1]];
        Assert.Equal("A", GradeRule.Grade(shuffled, 81, 0.5, 0.5));
        Assert.Equal("B", GradeRule.Grade(shuffled, 81, 0.56, 0.5));
        Assert.Equal("B", GradeRule.Grade(shuffled, 81, 0.5, 0.61));
        Assert.Equal("C", GradeRule.Grade(shuffled, 81, 0.5, 0.81));
        // without a catch-all bin, a cell that meets nothing still gets the last rank
        Assert.Equal("B", GradeRule.Grade(Bins[..2], 70, 0.5, 0.5));
    }

    /// <summary>No P18 discharge: the grade is withheld, never the best bin, whatever ACIR and K say and whichever way the switch is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_discharge_withholds_the_grade(bool acirKRequired)
    {
        Assert.Equal(new GradeOutcome(null, null, GradeRule.NoDischarge), GradeRule.Evaluate(Bins, null, 0.1, 0.1, acirKRequired));
        Assert.Null(GradeRule.Grade(Bins, null, null, null, acirKRequired));
    }

    /// <summary>
    /// The switch: off (before Task 7), a missing ACIR or K meets its condition; on (the default since Task 7 stores both at P22), a cell missing either is withheld
    /// with the reason, and a cell with both is graded as before.
    /// </summary>
    [Fact]
    public void Acir_and_k_are_required_only_when_the_switch_is_on()
    {
        Assert.True(GradeRule.AcirKRequired);
        Assert.Equal("A", GradeRule.Grade(Bins, 80.2, null, null, acirKRequired: false));
        Assert.Equal("A", GradeRule.Grade(Bins, 80.2, 0.5, null, acirKRequired: false));
        Assert.Equal(GradeRule.NoAcir, GradeRule.Evaluate(Bins, 80.2, null, 0.5, acirKRequired: true).Withheld);
        Assert.Equal(GradeRule.NoK, GradeRule.Evaluate(Bins, 80.2, 0.5, null, acirKRequired: true).Withheld);
        Assert.Equal(new GradeOutcome("B", null, null), GradeRule.Evaluate(Bins, 80.2, 0.6, 0.5, acirKRequired: true));
    }

    /// <summary>The outcome names the bin row that gave the grade (values_extra.grade_bin_id).</summary>
    [Fact]
    public void The_outcome_names_the_bin_row()
    {
        GradeBin[] rows = [Bins[0] with { GradeBinId = 11 }, Bins[1] with { GradeBinId = 12 }, Bins[2] with { GradeBinId = 13 }];
        Assert.Equal(new GradeOutcome("A", 11, null), GradeRule.Evaluate(rows, 80.5, 0.5, 0.5));
        Assert.Equal(new GradeOutcome("C", 13, null), GradeRule.Evaluate(rows, 70, 0.5, 0.5));
    }

    /// <summary>
    /// Task 7 carry note: a P22 cell with no stored acir_mohm (a reading without the extra) is not graded A, however good its discharge and K: the grade is
    /// withheld (no_acir), by default.
    /// </summary>
    [Fact]
    public void A_cell_without_acir_is_not_graded_a()
    {
        var outcome = GradeRule.Evaluate(Bins, 81.0, null, 0.3);
        Assert.Equal(new GradeOutcome(null, null, GradeRule.NoAcir), outcome);
        Assert.Null(GradeRule.Grade(Bins, 81.0, null, 0.3));
    }

    [Fact]
    public void No_bins_is_refused() => Assert.Throws<ArgumentException>(() => GradeRule.Grade([], 80, null, null));
}
