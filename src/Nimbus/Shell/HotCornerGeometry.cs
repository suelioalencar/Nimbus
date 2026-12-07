namespace Nimbus.Shell;

/// <summary>A monitor's bounds in physical pixels; Right and Bottom are exclusive.</summary>
public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>
/// Which screen corner the pointer is in. Kept free of WPF and WinForms (and linked into the tests): the hot corners
/// timer asks this several times a second, so it works on monitor bounds cached once per display change.
/// </summary>
public static class HotCornerGeometry
{
    public static (string Corner, ScreenRect? Screen) CornerAt(int x, int y, IReadOnlyList<ScreenRect> screens, int cornerPx)
    {
        foreach (var b in screens)
        {
            if (!b.Contains(x, y)) continue;
            bool left = x <= b.Left + cornerPx, right = x >= b.Right - 1 - cornerPx;
            bool top = y <= b.Top + cornerPx, bottom = y >= b.Bottom - 1 - cornerPx;
            string corner = top && left ? "TL" : top && right ? "TR" : bottom && left ? "BL" : bottom && right ? "BR" : null;
            return (corner, b);
        }
        return (null, null);
    }

    /// <summary>True once the pointer has moved clearly away from every corner of this screen (re-arms a corner).</summary>
    public static bool FarFromCorners(int x, int y, ScreenRect b, int rearmPx) =>
        Math.Min(Math.Abs(x - b.Left), Math.Abs(x - b.Right)) > rearmPx ||
        Math.Min(Math.Abs(y - b.Top), Math.Abs(y - b.Bottom)) > rearmPx;

    /// <summary>False when the pointer is away from every screen edge, so there is nothing to check.</summary>
    public static bool NearAnyEdge(int x, int y, IReadOnlyList<ScreenRect> screens, int px)
    {
        foreach (var b in screens)
            if (b.Contains(x, y))
                return x <= b.Left + px || x >= b.Right - 1 - px || y <= b.Top + px || y >= b.Bottom - 1 - px;
        return false;
    }
}
