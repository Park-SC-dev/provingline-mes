using FactorySim.Equipment;

namespace Sim.Tests;

public class FeedGateTests
{
    static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    [Fact]
    public void Without_a_gap_an_idle_machine_gets_a_unit_on_the_same_tick_and_a_busy_one_never()
    {
        var f = new FeedGate(long.MaxValue, TimeSpan.Zero);
        Assert.False(f.Next(idle: false, Tick));
        Assert.True(f.Next(idle: true, Tick));
        Assert.Equal(1, f.Fed);
    }

    [Fact]
    public void The_feed_stops_after_the_last_unit()
    {
        var f = new FeedGate(2, TimeSpan.Zero);
        Assert.True(f.Next(true, Tick));
        Assert.True(f.Next(true, Tick));
        Assert.False(f.Next(true, Tick));
        Assert.Equal(2, f.Fed);
    }

    [Fact]
    public void A_gap_counts_only_real_time_spent_idle_and_starts_over_after_a_unit()
    {
        var f = new FeedGate(long.MaxValue, TimeSpan.FromMilliseconds(100));
        Assert.False(f.Next(true, Tick));
        Assert.False(f.Next(false, TimeSpan.FromHours(1))); // busy time is not idle time
        Assert.False(f.Next(true, Tick));
        Assert.True(f.Next(true, Tick));
        Assert.False(f.Next(true, Tick));
        Assert.True(f.Next(true, Tick));
    }
}
