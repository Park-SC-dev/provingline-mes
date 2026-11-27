using System.Text.Json;

namespace E2E.Tests;

/// <summary>Where a Gateway kill landed is what that round tested, so the sorting is itself tested, on every combination the kills have produced, and against the committed raw data.</summary>
public class GatewayLandingTests
{
    [Theory]
    [InlineData("Start/done+answer", "0000", GatewayLanding.Outside)]
    [InlineData("TrackOut/done+answer", "0000", GatewayLanding.Outside)]
    [InlineData("no row", "0000", GatewayLanding.Outside)]
    [InlineData("TrackIn/answered+answer", "0100", GatewayLanding.BeforeStore)]  // Start written, not stored
    [InlineData("Start/done+answer", "0010", GatewayLanding.BeforeStore)]        // Track-out raised, not stored
    [InlineData("TrackOut/done+answer", "1000", GatewayLanding.BeforeStore)]     // Track-in raised, not stored
    [InlineData("no row", "1000", GatewayLanding.BeforeStore)]
    [InlineData("TrackIn/pending", "1000", GatewayLanding.Partway)]              // stored, MES has not answered
    [InlineData("TrackIn/answered+answer", "1000", GatewayLanding.Partway)]      // answered, Ack not written
    [InlineData("TrackIn/answered+answer", "1100", GatewayLanding.Partway)]      // Ack written, equipment has not read it
    [InlineData("Start/pending", "0100", GatewayLanding.Partway)]                // Start stored, Ack not lowered
    [InlineData("TrackOut/stored", "0010", GatewayLanding.Partway)]              // committed, Ack not written
    [InlineData("TrackOut/stored", "0011", GatewayLanding.Partway)]              // Ack written, not released
    [InlineData("TrackOut/pending", "0011", GatewayLanding.Partway)]
    [InlineData("TrackOut/done+answer", "0001", GatewayLanding.Partway)]         // request gone, Ack not lowered
    [InlineData("TrackOut/done+answer", "1001", GatewayLanding.Partway)]         // the same, with the next request already up
    public void Sorts_a_kill_by_what_the_gateway_was_doing(string newestRow, string bits, string expected) =>
        Assert.Equal(expected, GatewayLanding.Of(newestRow, bits));

    [Fact]
    public void The_committed_raw_data_says_what_the_classifier_says()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ProvingLine.slnx"))) root = root.Parent;
        var folder = Path.Combine(root!.FullName, "docs", "measurements", "m0-raw", "crash");
        Assert.SkipUnless(Directory.Exists(folder), "m0-raw/crash 가 없습니다.");
        var rounds = Directory.GetFiles(folder, "*gateway*.json").SelectMany(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.GetProperty("rounds").EnumerateArray().ToArray()).ToArray();
        Assert.NotEmpty(rounds);
        Assert.All(rounds, r => Assert.Equal(r.GetProperty("landing").GetString(), GatewayLanding.Of(r.GetProperty("newestRow").GetString()!, r.GetProperty("bits").GetString()!)));
    }
}
