using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;

namespace Nimbus.Shell;

/// <summary>
/// The Nimbus mark: a crisp Windows 11 four-pane window icon.
/// Drawn in a 16×16 box; one definition is used for WPF (menu bar) and GDI+ (tray / shortcut icon).
/// </summary>
public static class PearLogo
{
    /// <summary>Single-color WPF geometry (four equal rounded panes in a 2×2 grid).</summary>
    public static Geometry CreateGeometry()
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        group.Children.Add(new RectangleGeometry(new Rect(1.2, 1.2, 6.2, 6.2), 0.7, 0.7));
        group.Children.Add(new RectangleGeometry(new Rect(8.6, 1.2, 6.2, 6.2), 0.7, 0.7));
        group.Children.Add(new RectangleGeometry(new Rect(1.2, 8.6, 6.2, 6.2), 0.7, 0.7));
        group.Children.Add(new RectangleGeometry(new Rect(8.6, 8.6, 6.2, 6.2), 0.7, 0.7));
        group.Freeze();
        return group;
    }

    /// <summary>
    /// The full-colour app icon (a Fluent blue tile with a white four-pane Windows icon), rendered at exactly <paramref name="size"/> pixels.
    /// It is drawn at four times the size and scaled down, so edges stay smooth at every size.
    /// </summary>
    public static Drawing.Bitmap CreateColorBitmap(int size) => Render(size, size, (dc, px) => DrawTile(dc, px));

    /// <summary>Just the Windows icon (no tile) in full colour on a transparent background, for places such as the terminal's <c>info</c> command.</summary>
    public static Drawing.Bitmap CreateGlyphBitmap(int size) => Render(size, size, (dc, px) => DrawGlyphOnly(dc, px));

    /// <summary>The Windows icon alone, stretched to a <paramref name="width"/> by <paramref name="height"/> grid whose pixels need not be square (terminal sub-cells are taller than wide).</summary>
    public static Drawing.Bitmap CreateGlyphBitmap(int width, int height, bool forLightBackground = false) => Render(width, height, (dc, px) => DrawGlyphOnly(dc, px, forLightBackground));

    private static Drawing.Bitmap Render(int width, int height, Action<DrawingContext, int> draw)
    {
        const int Supersample = 4;
        var big = RenderLayer(width * Supersample, height * Supersample, draw);

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.Fant);
        using (var dc = visual.RenderOpen()) dc.DrawImage(big, new Rect(0, 0, width, height));
        var small = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        small.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(small));
        using var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;
        using var decoded = new Drawing.Bitmap(ms);
        return new Drawing.Bitmap(decoded);   // detach from the stream
    }

    private static RenderTargetBitmap RenderLayer(int pxW, int pxH, Action<DrawingContext, int> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(pxW / 256.0, pxH / 256.0));
            draw(dc, Math.Min(pxW, pxH));
            dc.Pop();
        }
        var bmp = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static TransformGroup CenterMark(double scale)
    {
        var glyph = new TransformGroup();
        glyph.Children.Add(new TranslateTransform(-8, -8));
        glyph.Children.Add(new ScaleTransform(scale, scale));
        glyph.Children.Add(new TranslateTransform(128, 128));
        return glyph;
    }

    private static void DrawGlyphOnly(DrawingContext dc, int px, bool forLightBackground = false)
    {
        // Four panes span 13.6 units centered at (8, 8); scale up to fill the 256×256 canvas.
        var panes = CreateGeometry();
        var brush = new LinearGradientBrush(
            forLightBackground ? Color.FromRgb(0x00, 0x78, 0xD4) : Color.FromRgb(0x5C, 0xC8, 0xFF),
            forLightBackground ? Color.FromRgb(0x00, 0x4E, 0x8C) : Color.FromRgb(0x00, 0x78, 0xD4),
            new Point(0.15, 0), new Point(0.85, 1));

        dc.PushTransform(CenterMark(17.6));
        dc.DrawGeometry(brush, null, panes);
        dc.Pop();
    }

    private static void DrawTile(DrawingContext dc, int px)
    {
        bool small = px <= 32 * 4;
        var tile = new RectangleGeometry(new Rect(8, 8, 240, 240), 58, 58);

        // tile: Fluent Windows blue gradient from sky blue to deep azure
        var fill = new LinearGradientBrush(Color.FromRgb(0x38, 0xBD, 0xF8), Color.FromRgb(0x00, 0x5F, 0xB8), new Point(0.2, 0), new Point(0.8, 1));
        dc.DrawGeometry(fill, null, tile);

        // soft gloss over the top half
        dc.PushClip(tile);
        var gloss = new LinearGradientBrush(Color.FromArgb(0x55, 255, 255, 255), Color.FromArgb(0x00, 255, 255, 255), new Point(0, 0), new Point(0, 1));
        dc.DrawRectangle(gloss, null, new Rect(8, 8, 240, 118));
        dc.Pop();

        // fine inner edge
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x44, 255, 255, 255)), 2.5), new RectangleGeometry(new Rect(9.5, 9.5, 237, 237), 56.5, 56.5));

        // the four-pane Windows mark, centred; a little larger at small sizes so it stays readable
        var glyph = CenterMark(small ? 11.4 : 10.0);
        var panes = CreateGeometry();

        if (!small)
        {
            // a soft drop shadow, built from a few faint copies
            for (int i = 1; i <= 5; i++)
            {
                dc.PushTransform(new TranslateTransform(0, i * 1.6));
                dc.PushTransform(glyph);
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x18, 0x00, 0x20, 0x4A)), null, panes);
                dc.Pop();
                dc.Pop();
            }
        }

        dc.PushTransform(glyph);
        dc.DrawGeometry(new LinearGradientBrush(Colors.White, Color.FromRgb(0xDB, 0xEE, 0xFF), new Point(0.2, 0), new Point(0.8, 1)), null, panes);
        dc.Pop();
    }

    /// <summary>
    /// Gives a window the app icon drawn at exactly the title-bar and Alt+Tab sizes for the display's scaling,
    /// so it is crisp instead of a stretched copy of the nearest stored size.
    /// </summary>
    public static void ApplyWindowIcon(Window window)
    {
        void Set()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi == 0) dpi = 96;
            int small = Math.Max(16, GetSystemMetricsForDpi(49 /*SM_CXSMICON*/, dpi));
            int big = Math.Max(32, GetSystemMetricsForDpi(11 /*SM_CXICON*/, dpi));
            SendMessage(hwnd, 0x0080 /*WM_SETICON*/, (IntPtr)0, CreateIcon(small).Handle);
            SendMessage(hwnd, 0x0080, (IntPtr)1, CreateIcon(big).Handle);
        }
        if (new System.Windows.Interop.WindowInteropHelper(window).Handle != IntPtr.Zero) Set();
        else window.SourceInitialized += (_, _) => Set();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    public static Drawing.Icon CreateIcon(int size = 32) => Drawing.Icon.FromHandle(CreateColorBitmap(size).GetHicon());
}
