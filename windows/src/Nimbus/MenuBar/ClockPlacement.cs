using System;

namespace Nimbus.MenuBar;

/// <summary>
/// The maths behind the clock in the middle of the menu bar (the ClockCentered setting). Kept free of WPF so the tests
/// project can compile it. All widths are in DIPs.
/// </summary>
public static class ClockPlacement
{
    /// <summary>The space kept between the clock and the items on either side of it.</summary>
    public const double Gap = 16;

    /// <summary>
    /// True while the status items on the right stay at least <paramref name="gap"/> clear of a clock centred on the
    /// bar. When they don't, the clock goes back to the right end so nothing overlaps.
    /// </summary>
    /// <param name="rightWidth">The status items' width without the clock, margins included.</param>
    public static bool FitsCentered(double barWidth, double rightWidth, double clockWidth, double gap = Gap)
    {
        if (!(barWidth > 0) || clockWidth > barWidth) return false;
        return rightWidth + gap <= (barWidth - clockWidth) / 2;
    }

    /// <summary>
    /// How wide the app menus on the left may be so they stop <paramref name="gap"/> short of the centred clock; they
    /// are clipped beyond that.
    /// </summary>
    public static double LeftLimit(double barWidth, double clockWidth, double leftMargin, double gap = Gap)
        => Math.Max(0, (barWidth - clockWidth) / 2 - gap - leftMargin);
}
