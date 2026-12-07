namespace Nimbus.Widgets;

/// <summary>
/// One widget on the desktop. X and Y are the top-left corner as fractions (0..1) of the work area of the display named
/// by <see cref="Screen"/>, so a widget keeps its place when the resolution or the scaling changes.
/// Pure data: this file must not use WPF, WinForms or P/Invoke (the test project compiles it on its own).
/// </summary>
public class WidgetPlacement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>"Clock", "Calendar", "Battery" or "Stats".</summary>
    public string Kind { get; set; } = "Clock";
    /// <summary>"Small" or "Medium".</summary>
    public string Size { get; set; } = "Small";
    /// <summary>The display's device name (for example \\.\DISPLAY1). Empty or missing = the primary display.</summary>
    public string Screen { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>A point in device-independent pixels (DIP). Its own type so this file needs no WPF.</summary>
public readonly record struct LayoutPoint(double X, double Y);

/// <summary>A size in DIP.</summary>
public readonly record struct LayoutSize(double Width, double Height);

/// <summary>A rectangle in DIP: a widget's bounds or a display's work area.</summary>
public readonly record struct LayoutRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    /// <summary>True when the two rectangles share some area (touching edges do not count).</summary>
    public bool Intersects(LayoutRect o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;

    public LayoutRect Inflate(double d) => new(X - d, Y - d, Width + 2 * d, Height + 2 * d);
}

/// <summary>One display as the layout sees it: its device name, whether it is the primary one, and its work area in DIP.</summary>
public readonly record struct LayoutScreen(string Name, bool Primary, LayoutRect WorkArea);

/// <summary>
/// Where widgets go. Everything here works in DIP inside one display's work area, so the same numbers hold at any scaling:
/// the caller turns a display's work area into DIP (pixels / scale) and the result back into pixels (DIP * scale).
/// </summary>
public static class WidgetLayout
{
    /// <summary>Widgets snap to this grid (DIP) when they are dropped.</summary>
    public const double Grid = 8;
    /// <summary>Space between a default widget and the edge of the work area.</summary>
    public const double Margin = 16;
    /// <summary>Space a default widget keeps from the widgets already there.</summary>
    public const double Gap = 16;

    public static readonly string[] Kinds = { "Clock", "Calendar", "Battery", "Stats", "Date", "Storage", "Year", "Network", "SpeedTest", "Uptime", "Weather" };
    public static readonly string[] Sizes = { "Small", "Medium" };

    public static bool IsKnownKind(string kind) => kind != null && Array.IndexOf(Kinds, kind) >= 0;

    /// <summary>"Medium" stays "Medium"; anything else (missing, misspelt, an older "Large") is "Small".</summary>
    public static string NormalizeSize(string size) => size == "Medium" ? "Medium" : "Small";

    /// <summary>A widget's fixed size in DIP. All kinds share the two sizes, like macOS.</summary>
    public static LayoutSize SizeOf(string kind, string size) =>
        NormalizeSize(size) == "Medium" ? new LayoutSize(360, 170) : new LayoutSize(170, 170);

    // ---------- grid ----------
    public static double Snap(double value) => Math.Round(value / Grid, MidpointRounding.AwayFromZero) * Grid;

    /// <summary>Snaps a top-left corner to the grid, measured from the work area's own corner (so every display has the same grid).</summary>
    public static LayoutPoint Snap(LayoutPoint p, LayoutRect workArea) =>
        new(workArea.X + Snap(p.X - workArea.X), workArea.Y + Snap(p.Y - workArea.Y));

    // ---------- fractions ----------
    /// <summary>A stored fraction (0..1 of the work area) to a top-left corner in the work area's units.</summary>
    public static LayoutPoint ToPixels(double fx, double fy, LayoutRect workArea) =>
        new(workArea.X + fx * workArea.Width, workArea.Y + fy * workArea.Height);

    /// <summary>A top-left corner to the fractions that are saved (clamped to 0..1).</summary>
    public static (double X, double Y) FromPixels(LayoutPoint p, LayoutRect workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return (0, 0);
        return (Math.Clamp((p.X - workArea.X) / workArea.Width, 0, 1), Math.Clamp((p.Y - workArea.Y) / workArea.Height, 0, 1));
    }

    /// <summary>Moves a top-left corner so the whole widget is inside the work area (top-left wins when it can't fit).</summary>
    public static LayoutPoint ClampToWorkArea(LayoutPoint topLeft, LayoutSize size, LayoutRect workArea)
    {
        double x = Math.Max(workArea.X, Math.Min(topLeft.X, workArea.Right - size.Width));
        double y = Math.Max(workArea.Y, Math.Min(topLeft.Y, workArea.Bottom - size.Height));
        return new LayoutPoint(x, y);
    }

    /// <summary>Where a placement shows on a work area: its fractions turned into DIP, pulled fully inside.</summary>
    public static LayoutRect Bounds(WidgetPlacement p, LayoutRect workArea)
    {
        var size = SizeOf(p.Kind, p.Size);
        var at = ClampToWorkArea(ToPixels(p.X, p.Y, workArea), size, workArea);
        return new LayoutRect(at.X, at.Y, size.Width, size.Height);
    }

    /// <summary>Stores a dropped widget: snapped to the grid, kept inside the work area, saved as fractions.</summary>
    public static void MoveTo(WidgetPlacement p, LayoutPoint topLeft, LayoutRect workArea)
    {
        var at = ClampToWorkArea(Snap(topLeft, workArea), SizeOf(p.Kind, p.Size), workArea);
        (p.X, p.Y) = FromPixels(at, workArea);
    }

    // ---------- defaults ----------
    /// <summary>
    /// A new widget at the first free spot from the top-right corner, filling the right-hand column downwards and then
    /// moving left. <paramref name="existingOnScreen"/> are the widgets already on the same display (the caller filters
    /// them, because only it can tell which display an empty <see cref="WidgetPlacement.Screen"/> means). When no spot is
    /// free the widget is stacked a little down and left of the top-right corner, still inside the work area.
    /// </summary>
    public static WidgetPlacement DefaultFor(string kind, IEnumerable<WidgetPlacement> existingOnScreen, LayoutRect workArea,
                                             string size = "Small", string screen = "")
    {
        var p = new WidgetPlacement { Kind = kind, Size = NormalizeSize(size), Screen = screen ?? "" };
        var me = SizeOf(kind, p.Size);
        var taken = (existingOnScreen ?? Enumerable.Empty<WidgetPlacement>())
            .Select(e => Bounds(e, workArea).Inflate(Gap)).ToList();

        double startX = workArea.Right - Margin - me.Width, minX = workArea.X + Margin;
        double startY = workArea.Y + Margin, maxY = workArea.Bottom - Margin - me.Height;
        for (double x = startX; x >= minX; x -= Grid)
        {
            for (double y = startY; y <= maxY; y += Grid)
            {
                var r = new LayoutRect(x, y, me.Width, me.Height);
                if (!taken.Any(t => t.Intersects(r)))
                {
                    (p.X, p.Y) = FromPixels(new LayoutPoint(x, y), workArea);
                    return p;
                }
            }
        }

        double step = 3 * Grid * taken.Count;
        var fallback = ClampToWorkArea(new LayoutPoint(startX - step, startY + step), me, workArea);
        (p.X, p.Y) = FromPixels(fallback, workArea);
        return p;
    }

    // ---------- displays ----------
    /// <summary>The display a widget belongs on: the one with this device name, else the primary display, else the first. Null with no displays.</summary>
    public static LayoutScreen? ResolveScreen(string name, IReadOnlyList<LayoutScreen> screens)
    {
        if (screens == null || screens.Count == 0) return null;
        if (!string.IsNullOrEmpty(name))
            foreach (var s in screens)
                if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
        foreach (var s in screens)
            if (s.Primary) return s;
        return screens[0];
    }
}
