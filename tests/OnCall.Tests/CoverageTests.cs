using OnCall.Escalation;

namespace OnCall.Tests;

/// <summary>Which rule names the owner (spec 4) on the demo seed with everyone on shift: equipment rule, then operation, then the line.</summary>
public class CoverageTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<Func<string, string, int, short?>> SeedAsync()
    {
        await using var h = await OnCallHarness.CreateAsync();
        var now = h.Time.GetUtcNow();
        var rows = await h.Store.CoverageAsync(Ct);
        var people = await h.Store.StaffAsync(Ct);
        var shifts = await h.Store.ShiftsAtAsync(now, Ct);
        return (code, op, rank) => Coverage.Resolve(rows, people, shifts, code, op, rank, now)?.PersonId;
    }

    [Fact]
    public async Task Equipment_rule_beats_op_rule()
    {
        var who = await SeedAsync();
        Assert.Equal<short?>(1, who("COAT-A1", "P03", 1)); // P03 rank 1 is person 3; COAT-A1 has its own owner
        Assert.Equal<short?>(3, who("COAT-B1", "P03", 1));
    }

    [Fact]
    public async Task Op_rule_when_no_equipment_rule()
    {
        var who = await SeedAsync();
        Assert.Equal<short?>(4, who("NOTCH-C2", "P07", 1));
        Assert.Equal<short?>(2, who("COAT-A1", "P03", 2)); // the deputy comes from the neighbouring zone, never the rank 1 owner again
        Assert.Equal<short?>(1, who("NOTCH-C2", "P07", 2));
    }

    [Fact]
    public async Task Rank3_is_line_manager()
    {
        var who = await SeedAsync();
        Assert.Equal<short?>(6, who("NOTCH-C2", "P07", 3));
        Assert.Equal<short?>(6, who("COAT-A1", "P03", 3));
    }
}
