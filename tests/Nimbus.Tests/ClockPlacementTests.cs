using Nimbus.MenuBar;
using Xunit;

namespace Nimbus.Tests;

/// <summary>When the menu bar can hold the clock in its middle, and how far the app menus may reach before it.</summary>
public class ClockPlacementTests
{
    // A 1440 DIP wide bar with a 160 DIP clock: the clock spans 640..800, so each side has 640 DIPs.
    [Theory]
    [InlineData(400, true)]
    [InlineData(624, true)]    // exactly the gap left before the clock
    [InlineData(625, false)]   // one DIP too wide: the items would touch the clock
    [InlineData(900, false)]
    public void Fits_only_while_the_right_items_stay_clear_of_the_clock(double right, bool fits)
    {
        Assert.Equal(fits, ClockPlacement.FitsCentered(barWidth: 1440, rightWidth: right, clockWidth: 160));
    }

    [Fact]
    public void Does_not_fit_before_the_bar_has_a_width()
    {
        Assert.False(ClockPlacement.FitsCentered(barWidth: 0, rightWidth: 0, clockWidth: 160));
        Assert.False(ClockPlacement.FitsCentered(barWidth: double.NaN, rightWidth: 0, clockWidth: 160));
    }

    [Fact]
    public void Does_not_fit_when_the_clock_is_wider_than_the_bar()
    {
        Assert.False(ClockPlacement.FitsCentered(barWidth: 120, rightWidth: 0, clockWidth: 160));
    }

    [Fact]
    public void Left_menus_stop_a_gap_before_the_clock()
    {
        // 640 DIPs to the clock, less the 16 DIP gap and the panel's own 8 DIP margin.
        Assert.Equal(616, ClockPlacement.LeftLimit(barWidth: 1440, clockWidth: 160, leftMargin: 8));
    }

    [Fact]
    public void Left_limit_never_goes_negative()
    {
        Assert.Equal(0, ClockPlacement.LeftLimit(barWidth: 100, clockWidth: 160, leftMargin: 8));
    }
}
