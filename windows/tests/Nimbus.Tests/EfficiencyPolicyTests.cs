using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

public class EfficiencyPolicyTests
{
    [Theory]
    [InlineData("Off", SaverState.On, false)]
    [InlineData("Off", SaverState.Off, false)]
    [InlineData("On", SaverState.Off, true)]
    [InlineData("On", SaverState.Unknown, true)]
    [InlineData("Auto", SaverState.On, true)]
    [InlineData("Auto", SaverState.Off, false)]
    [InlineData("Auto", SaverState.Unknown, false)]   // can't tell: stay at full speed
    [InlineData(null, SaverState.On, true)]           // missing setting = Auto
    [InlineData("something else", SaverState.On, true)]
    public void Active_follows_the_mode(string mode, SaverState saver, bool active) =>
        Assert.Equal(active, EfficiencyPolicy.IsActive(mode, saver));

    [Fact]
    public void Normal_mode_keeps_every_interval()
    {
        foreach (var poll in Enum.GetValues<Poll>())
            Assert.Equal(EfficiencyPolicy.Normal(poll), EfficiencyPolicy.Interval(poll, active: false));
    }

    [Fact]
    public void Efficient_mode_polls_less_often_but_stays_responsive()
    {
        foreach (var poll in Enum.GetValues<Poll>())
        {
            var normal = EfficiencyPolicy.Normal(poll);
            var slow = EfficiencyPolicy.Interval(poll, active: true);
            Assert.True(slow >= normal * 2, $"{poll}: {slow} is not at least twice {normal}");
        }
        // Things the pointer triggers must still feel immediate.
        Assert.True(EfficiencyPolicy.Interval(Poll.HotCorners, true) <= TimeSpan.FromMilliseconds(200));
        Assert.True(EfficiencyPolicy.Interval(Poll.DockEdge, true) <= TimeSpan.FromMilliseconds(300));
    }

    [Theory]
    [InlineData(2, false, 2)]
    [InlineData(2, true, 10)]
    [InlineData(30, true, 30)]   // already slow: unchanged
    public void Widgets_refresh_at_most_every_ten_seconds_when_efficient(int seconds, bool active, int expected) =>
        Assert.Equal(TimeSpan.FromSeconds(expected), EfficiencyPolicy.WidgetInterval(TimeSpan.FromSeconds(seconds), active));
}
