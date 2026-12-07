namespace Nimbus.Core;

/// <summary>The checks Nimbus repeats while idle, which Efficiency mode spaces out.</summary>
public enum Poll { MenuBarStatus, WindowTracker, DockEdge, HotCorners }

/// <summary>
/// What Efficiency mode changes, kept free of WPF (and linked into the tests). Modes: "Off", "Auto" (follows Windows'
/// Energy Saver, the default) and "On".
/// </summary>
public static class EfficiencyPolicy
{
    public static bool IsActive(string mode, SaverState saver) => mode switch
    {
        "Off" => false,
        "On" => true,
        _ => saver == SaverState.On,
    };

    public static TimeSpan Normal(Poll poll) => poll switch
    {
        Poll.MenuBarStatus => TimeSpan.FromSeconds(3),
        Poll.WindowTracker => TimeSpan.FromSeconds(1.5),
        Poll.DockEdge => TimeSpan.FromMilliseconds(100),
        _ => TimeSpan.FromMilliseconds(60),
    };

    private static TimeSpan Efficient(Poll poll) => poll switch
    {
        Poll.MenuBarStatus => TimeSpan.FromSeconds(15),   // battery, network, volume, microphone and camera
        Poll.WindowTracker => TimeSpan.FromSeconds(5),    // a safety net: window events still arrive at once
        Poll.DockEdge => TimeSpan.FromMilliseconds(250),  // auto-hide Dock still answers the pointer within a quarter second
        _ => TimeSpan.FromMilliseconds(150),              // hot corners wait 180 ms anyway
    };

    public static TimeSpan Interval(Poll poll, bool active) => active ? Efficient(poll) : Normal(poll);

    /// <summary>Widgets that refresh on a timer (system stats) do so at most every 10 seconds while efficient.</summary>
    public static TimeSpan WidgetInterval(TimeSpan normal, bool active) =>
        active && normal < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : normal;
}
