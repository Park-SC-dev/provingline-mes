using ProvingLine.Contracts;

namespace Contracts.Tests;

public class HealthEndpointTests
{
    [Theory]
    [InlineData("1.0.0+abc1234", "abc1234")]
    [InlineData("1.0.0+abc+def", "abc+def")]
    [InlineData("1.0.0", "unknown")]
    [InlineData("1.0.0+", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public void ParseBuildHash_reads_text_after_plus(string? version, string expected) =>
        Assert.Equal(expected, HealthEndpoint.ParseBuildHash(version));
}
