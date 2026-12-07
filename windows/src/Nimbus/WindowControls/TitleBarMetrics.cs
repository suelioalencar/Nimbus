using System.Runtime.InteropServices;
using Nimbus.Native;

namespace Nimbus.WindowControls;

/// <summary>
/// Where a window's title bar really is on screen, so the window buttons can sit in it on any app, theme, DPI and monitor layout
/// instead of assuming one fixed height.
///
///  - A window whose title bar Windows draws (a classic caption) is measured exactly from its geometry: the bar is everything between
///    the top of the window that is on screen and the top of its client area. That also covers a maximised window, whose visible bar is
///    shorter than a restored one's (part of its frame is pushed off the screen).
///  - A window that draws its own title bar (browsers, Electron, WinUI) has no geometry to go by: the bar is found on screen, where
///    its colour ends, looking down a few columns next to the caption buttons. That look is remembered per window and size.
/// </summary>
internal static class TitleBarMetrics
{
    public const double MinDip = 20, MaxDip = 48, DefaultDip = 32;
    /// <summary>Columns left of the caption-button area that are looked at for custom title bars (DIPs from the area's left edge).</summary>
    private static readonly double[] ColumnsDip = { 2, 20, 36, 54 };
    private const double ButtonsDip = 140;   // the 3 × 46 caption-button area at the right of a title bar

    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref Win32.POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Win32.POINT p);

    private static readonly Dictionary<(IntPtr Hwnd, bool Zoomed, int Width), int> Measured = new();

    /// <summary>
    /// Height in pixels of the part of the title bar that is on screen, starting at <paramref name="visibleTop"/> (the window's top, or
    /// the work area's top when the window reaches under the menu bar). May be small or 0 when the bar is mostly hidden: the caller hides
    /// the buttons then. <paramref name="mayLook"/> false (the window is being dragged) uses what was seen before instead of the screen.
    /// </summary>
    public static int VisibleHeight(IntPtr hwnd, Win32.RECT frame, int visibleTop, double s, bool mayLook)
    {
        int hi = (int)Math.Round(MaxDip * s);
        int hidden = Math.Max(0, visibleTop - frame.Top);

        // Windows draws the bar: exact.
        var origin = new Win32.POINT();
        if (ClientToScreen(hwnd, ref origin) && origin.Y - frame.Top >= MinDip * s)
            return Math.Clamp(origin.Y - visibleTop, 0, hi);

        bool zoomed = Win32.IsZoomed(hwnd);
        // A custom bar whose top is under the menu bar cannot be measured where it is hidden: take the usual height, less the hidden part.
        if (hidden > 0 && !zoomed) return Math.Max(0, (int)Math.Round(DefaultDip * s) - hidden);

        var key = (hwnd, zoomed, frame.Width);
        if (Measured.TryGetValue(key, out int known)) return known;
        if (!mayLook) return LastFor(hwnd) ?? (int)Math.Round(DefaultDip * s);

        int? seen = Look(hwnd, frame, visibleTop, s);
        if (seen is not int h) return LastFor(hwnd) ?? (int)Math.Round(DefaultDip * s);   // covered by something: look again later
        if (Measured.Count > 256) Measured.Clear();
        Measured[key] = h;
        return h;
    }

    /// <summary>Forget what was seen for a window (it changed its look: theme, mode, a new tab strip).</summary>
    public static void Forget(IntPtr hwnd)
    {
        foreach (var k in Measured.Keys.Where(k => k.Hwnd == hwnd).ToList()) Measured.Remove(k);
    }

    private static int? LastFor(IntPtr hwnd)
    {
        foreach (var kv in Measured) if (kv.Key.Hwnd == hwnd) return kv.Value;
        return null;
    }

    /// <summary>
    /// Finds where the bar ends: going down a column, the first sudden step in colour that then stays (a gradient such as Mica changes a
    /// little every row and is not an edge). A glyph or a tab in one column would end the bar too early, so the tallest of four is taken.
    /// Null when the window is not on top there (another window, a menu or the Alt+Tab switcher in front).
    /// </summary>
    private static int? Look(IntPtr hwnd, Win32.RECT frame, int top, double s)
    {
        int areaLeft = frame.Right - (int)Math.Ceiling(ButtonsDip * s) - 1;
        int width = (int)Math.Ceiling(ColumnsDip[^1] * s) + 1;
        int rows = (int)Math.Round(60 * s);
        int left = areaLeft - width;
        if (left <= frame.Left) return null;   // too narrow to have a bar next to the buttons

        var probe = new Win32.POINT { X = areaLeft - (int)(2 * s), Y = top + (int)(8 * s) };
        if (Win32.GetAncestor(WindowFromPoint(probe), 2 /*GA_ROOT*/) != hwnd) return null;

        using var bmp = new System.Drawing.Bitmap(width, rows);
        try
        {
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen(left, top, 0, 0, bmp.Size);
        }
        catch { return null; }

        static int Delta(System.Drawing.Color a, System.Drawing.Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        int refRow = (int)(3 * s), start = (int)(10 * s);
        int bar = 0;
        foreach (double c in ColumnsDip)
        {
            int x = width - 1 - (int)(c * s);
            if (x < 0) continue;
            var reference = bmp.GetPixel(x, refRow);
            for (int j = start; j + 3 < rows; j++)
            {
                if (Delta(bmp.GetPixel(x, j), bmp.GetPixel(x, j + 1)) > 12 && Delta(reference, bmp.GetPixel(x, j + 1)) > 12
                    && Delta(reference, bmp.GetPixel(x, j + 2)) > 12 && Delta(reference, bmp.GetPixel(x, j + 3)) > 12)
                {
                    bar = Math.Max(bar, j + 1);
                    break;
                }
            }
        }
        if (bar == 0) bar = (int)Math.Round(DefaultDip * s);   // no edge anywhere: a bar that runs into a panel of the same colour
        return Math.Clamp(bar, (int)Math.Round(MinDip * s), (int)Math.Round(MaxDip * s));
    }
}
