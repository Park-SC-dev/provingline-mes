using Plant.Checkpoint;

namespace Sim.Tests;

/// <summary>Review Minor 6: an option without its value used to be dropped, and the command ran with the default.</summary>
public class CliOptionsTests
{
    [Fact]
    public void Pairs_are_read()
    {
        var o = CliOptions.Parse(["--units", "12", "--until", "900"]);
        Assert.Equal("12", o["units"]);
        Assert.Equal("900", o["until"]);
    }

    [Theory]
    [InlineData("--units")]               // value missing at the end
    [InlineData("--units", "--until", "9")] // value missing in the middle
    [InlineData("units", "12")]           // not an option
    [InlineData("--", "12")]
    [InlineData("--units", "1", "--units", "2")]
    public void Anything_else_is_refused_with_a_sentence(params string[] args) =>
        Assert.Throws<CheckpointRefusedException>(() => CliOptions.Parse(args));
}
