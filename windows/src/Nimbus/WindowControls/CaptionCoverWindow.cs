using System.Runtime.InteropServices;
using System.Windows.Media;
using Nimbus.Native;
using Nimbus.Shell;

namespace Nimbus.WindowControls;

/// <summary>
/// Covers the Windows caption buttons of the active window when the app draws them itself
/// (Chrome, Edge, VS Code, File Explorer, Store apps…), painted in the title bar's own color so the
/// title bar looks clean. Clicks on the hidden buttons are blocked; use the macOS buttons instead.
/// </summary>
public sealed class CaptionCoverWindow : OverlayWindow
{
    /// <summary>Standard Windows 11 caption buttons: 3 × 46 DIP wide, ~32 DIP tall.</summary>
    private const double CoverW = 140;
    private const int CaptionButtonBounds = 5;
    private const long LayoutRtl = 0x00400000;
    private const int HitMinimize = 8, HitMaximize = 9, HitClose = 20;
    private const int NoHitResult = int.MinValue;

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Win32.POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr target, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    // The border rounds the outer corner to match the target window.
    private readonly System.Windows.Controls.Border _fill = new();
    private Color _top, _mid, _bottom;
    private bool _haveColour;
    private IntPtr _lastTarget;

    public CaptionCoverWindow()
    {
        Title = "Nimbus Caption Cover";
        Width = CoverW;
        Height = TitleBarMetrics.DefaultDip;
        // Never appear at a default position before Cover has placed it.
        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        Left = -20000;
        Top = -20000;
        Background = Brushes.Transparent;
        WrapContent = false;
        Content = _fill;
    }

    internal static bool? ButtonsOnRight(IntPtr target, double scale, Win32.RECT frame, out Win32.RECT bounds)
    {
        bool? reportedSide = ReportedButtonsOnRight(target, scale, out bounds);
        // Some custom title bars report the default DWM side or an empty rectangle. Ask the actual window
        // at the close button on each edge before using the reported geometry.
        int inset = (int)Math.Round(23 * scale), y = frame.Top + (int)Math.Round(17 * scale);
        int leftHit = CaptionHit(target, frame.Left + inset, y);
        int rightHit = leftHit == NoHitResult ? NoHitResult : CaptionHit(target, frame.Right - inset, y);
        if (rightHit == NoHitResult || (leftHit == HitClose && rightHit == HitClose)) return reportedSide;
        if (leftHit != HitClose && rightHit != HitClose) return reportedSide;

        bool right = rightHit == HitClose;
        if (reportedSide != right || bounds.Width == 0)
            bounds = MeasureButtons(target, frame, scale, right, inset, y);
        return right;
    }

    private static bool? ReportedButtonsOnRight(IntPtr target, double scale, out Win32.RECT bounds)
    {
        bounds = default;
        bool mirrored = (Win32.GetWindowLongPtr(target, Win32.GWL_EXSTYLE).ToInt64() & LayoutRtl) != 0;
        if (Win32.DwmGetWindowAttribute(target, CaptionButtonBounds, out Win32.RECT buttons, Marshal.SizeOf<Win32.RECT>()) == 0
            && Win32.GetWindowRect(target, out var window)
            && buttons.Width > 0 && buttons.Width < window.Width && buttons.Height > 0 && buttons.Top >= 0
            && buttons.Left >= 0 && buttons.Right <= window.Width && buttons.Bottom <= 64 * scale)
        {
            int leftGap = buttons.Left, rightGap = window.Width - buttons.Right;
            if (Math.Min(leftGap, rightGap) > 24 * scale || leftGap == rightGap) return null;
            // DWM sometimes reports an unmirrored rectangle for a window with WS_EX_LAYOUTRTL.
            if (mirrored && rightGap < leftGap)
            {
                buttons.Right = window.Width - leftGap;
                buttons.Left = rightGap;
            }
            bounds = new Win32.RECT(window.Left + buttons.Left, window.Top + buttons.Top,
                window.Left + buttons.Right, window.Top + buttons.Bottom);
            return !mirrored && rightGap < leftGap;
        }

        string windowClass = Win32.GetClass(target);
        // App frames can create their own mirrored title bar without mirroring the top-level window.
        if (windowClass == "ApplicationFrameWindow") return mirrored ? false : null;
        if (!mirrored) return true;
        if (windowClass == "CabinetWClass") return false;
        return null;
    }

    private static int CaptionHit(IntPtr target, int x, int y)
    {
        var point = new IntPtr((y << 16) | (x & 0xffff));
        return SendMessageTimeout(target, 0x0084 /* WM_NCHITTEST */, IntPtr.Zero, point, 3, 25, out var hit) == IntPtr.Zero
            ? NoHitResult : hit.ToInt32();
    }

    private static Win32.RECT MeasureButtons(IntPtr target, Win32.RECT frame, double scale, bool right, int inset, int y)
    {
        int edge = right ? frame.Right : frame.Left;
        int direction = right ? -1 : 1;
        int outer = edge + direction * inset;
        int width = CaptionExtent(inset, Math.Min(frame.Width / 2, (int)(180 * scale)),
            distance => CaptionHit(target, edge + direction * distance, y));
        int height = CaptionExtent(y - frame.Top, (int)(64 * scale),
            distance => CaptionHit(target, outer, frame.Top + distance));
        return width == 0 || height == 0 ? default : new Win32.RECT(
            right ? edge - width : edge, frame.Top, right ? edge : edge + width, frame.Top + height);
    }

    private static int CaptionExtent(int inside, int outside, Func<int, int> hitAt)
    {
        while (outside - inside > 1)
        {
            int mid = inside + (outside - inside) / 2;
            int hit = hitAt(mid);
            if (hit == NoHitResult) return 0;
            if (hit is HitClose or HitMaximize or HitMinimize) inside = mid;
            else outside = mid;
        }
        return outside;
    }

    /// <summary>
    /// Positions over the target's caption buttons, as tall as its title bar (<paramref name="barPx"/>, measured by
    /// <see cref="TitleBarMetrics"/>), and repaints with the sampled title-bar color. Returns false when the title bar could not be read
    /// because something else is in front of it (the Alt+Tab switcher, a menu): try again shortly.
    /// </summary>
    public bool Cover(Win32.RECT frame, double scale, IntPtr target, bool right, Win32.RECT bounds, int barPx)
    {
        int w = (int)Math.Ceiling(CoverW * scale);
        int y = frame.Top + 1;
        int h = Math.Max(1, barPx - 1);   // from just under the window's top border down to the bottom of the bar, never into the app
        if (bounds.Width > 0 && (!right || Win32.GetClass(target) is "ApplicationFrameWindow" or "CabinetWClass"))
        {
            w = Math.Max(w, right ? frame.Right - bounds.Left : bounds.Right - frame.Left);
            h = Math.Max(h, bounds.Bottom - y);
        }
        int x = right ? frame.Right - w : frame.Left;

        // The colour belongs to one window: another window is sampled afresh, never painted with the previous one's colour.
        if (target != _lastTarget) { _lastTarget = target; _haveColour = false; }
        // While a mouse button is down (dragging or resizing) the pixels underneath are in flux: keep the colour and just follow.
        bool dragging = System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None && _haveColour;

        // Sample just inside the cover's inner edge, where the actual title bar is still visible, but only where the window really is
        // on top: the Alt+Tab switcher would hand us its dimmed, blurred colour, and the cover would keep it.
        int inset = (int)(3 * scale);
        int sx = right ? x - inset : x + w + inset, sy = y + (int)Math.Min(4 * scale, h / 3.0);
        bool onTop = dragging || Win32.GetAncestor(WindowFromPoint(new Win32.POINT { X = sx, Y = sy }), 2 /*GA_ROOT*/) == target;
        if (!dragging && onTop && SampleBar(sx, y, h, scale, right) is Color[] stops)
        {
            _top = stops[0];
            _mid = stops[1];
            _bottom = stops[2];
            _haveColour = true;
        }
        // Nothing sampled for this window yet: a cover in some other colour would be a block of the wrong colour. Wait for the sample.
        if (!_haveColour)
        {
            if (IsVisible) Hide();
            return false;
        }
        _fill.Background = BuildBrush();
        double radius = Win32.IsZoomed(target) ? 0 : 8;
        _fill.CornerRadius = new System.Windows.CornerRadius(right ? 0 : radius, right ? radius : 0, 0, 0);
        if (!IsVisible) Show();
        PlacePx(x, y, w, h);
        try { double s = Win32.GetScaleForWindow(Handle); Left = x / s; Top = y / s; } catch { }
        return onTop;
    }

    /// <summary>
    /// The bar's colour from several points (two columns, three rows in its upper part), the one most of them agree on: a single
    /// pixel can land on a glyph, a tab edge or a 1-pixel highlight line and paint the whole cover in the wrong colour.
    /// </summary>
    private static Color[] SampleBar(int x, int top, int barH, double scale, bool right)
    {
        if (barH < 3) return null;
        var stops = new Color[3];
        double[] fractions = { 0.15, 0.5, 0.85 };
        for (int i = 0; i < 3; i++)
        {
            var points = new List<Color>();
            foreach (int dx in new[] { 0, (right ? -1 : 1) * (int)(14 * scale) })
                foreach (int dy in new[] { 0, (int)(4 * scale) })
                {
                    int yy = Math.Clamp(top + (int)(barH * fractions[i]) + dy, top, top + barH - 1);
                    if (Sample(x + dx, yy) is Color c) points.Add(c);
                }
            if (points.Count == 0) return null;
            stops[i] = points.OrderByDescending(p => points.Count(q => Near(p, q))).First();
        }
        return stops;
    }

    private static bool Near(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) <= 9;

    /// <summary>A title bar is not one flat colour: painting it with three sampled stops keeps the cover from reading as a patch.</summary>
    private System.Windows.Media.Brush BuildBrush()
    {
        if (Near(_top, _bottom) && Near(_top, _mid)) return new SolidColorBrush(_top);
        var brush = new LinearGradientBrush(_top, _bottom, 90);
        brush.GradientStops.Insert(1, new GradientStop(_mid, 0.5));
        return brush;
    }


    private static Color? Sample(int x, int y)
    {
        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            uint p = GetPixel(dc, x, y);
            if (p == 0xFFFFFFFF) return null; // CLR_INVALID
            return Color.FromRgb((byte)(p & 0xFF), (byte)((p >> 8) & 0xFF), (byte)((p >> 16) & 0xFF));
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }
}
