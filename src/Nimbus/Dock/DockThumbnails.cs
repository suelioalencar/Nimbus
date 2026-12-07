using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Nimbus.Core;
using Nimbus.Native;

namespace Nimbus.Dock;

/// <summary>
/// Open windows as live thumbnails in the Dock (macOS-style): one tile per window, a picture of the window with the app's icon
/// as a badge in the corner. Pictures come from PrintWindow on a background thread, a few seconds apart, only while the Dock shows.
/// </summary>
public partial class DockWindow
{
    // Wide on a bottom Dock (like the reference); taller than wide on a side Dock so tiles grow along it.
    private double TileAspect => IsVertical ? 1.1 : 1.6;   // vertical tiles are widened past the icon column, so they still read landscape
    private const int MaxTiles = 12;
    private const double TileRadius = 6;
    private static readonly TimeSpan CaptureEvery = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim CaptureGate = new(1, 1);   // one capture at a time: bounded memory and CPU

    private static readonly Brush TileBorder = Frozen(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileBorderActive = Frozen(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF));
    private static readonly Brush TileCard = Frozen(Color.FromRgb(0x22, 0x23, 0x27));

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    private sealed class ThumbEntry
    {
        public BitmapSource Image;
        public DateTime At = DateTime.MinValue;   // when the last capture started or finished
        public bool Busy;
    }

    private readonly Dictionary<IntPtr, ThumbEntry> _thumbs = new();

    // ===================== items =====================
    /// <summary>One tile per open window: pinned apps' windows first (in Dock order), then the other apps', ordered by app then window.</summary>
    private List<Item> BuildTileItems(IReadOnlyList<RunningApp> apps, List<Item> built, List<RunningApp> extras, int recentCount)
    {
        var ordered = new List<(RunningApp app, PinnedApp pin)>();
        foreach (var pi in built)
            if (pi.Kind == Kind.App && pi.Pin != null && pi.Running != null) ordered.Add((pi.Running, pi.Pin));
        foreach (var a in extras) ordered.Add((a, null));

        int cap = MaxTiles;
        if (!IsVertical)
        {
            // Keep the whole Dock on the screen: tiles are 1.6 icons wide.
            double b = IconSize, gap = Gap;
            double screenW = _screen.Bounds.Width / Win32.GetScaleForScreen(_screen);
            double fixedCount = built.Count + recentCount + 4;
            double room = screenW - 80 - Pad * 2 - fixedCount * (b + gap) - Math.Max(0, MagSize - b) * 2.5;
            cap = (int)Math.Clamp(Math.Floor(room / (b * TileAspect + gap)), 1, MaxTiles);
        }

        var tiles = new List<Item>();
        foreach (var (app, pin) in ordered)
            foreach (var w in app.Windows.OrderBy(w => w.Hwnd.ToInt64()))
            {
                if (tiles.Count >= cap) return tiles;
                tiles.Add(new Item
                {
                    Kind = Kind.Window,
                    Key = "win:" + w.Hwnd.ToInt64(),
                    Name = string.IsNullOrWhiteSpace(w.Title) ? app.Name : w.Title,
                    Running = app,
                    Pin = pin,
                    Hwnd = w.Hwnd,
                    Aspect = TileAspect,
                    Minimized = w.Minimized,
                    IconSource = pin?.Target ?? app.IconSource,
                });
            }
        return tiles;
    }

    private string TileTitle(Item it)
    {
        string title = null;
        foreach (var a in WindowTracker.Instance.Apps)
        {
            var w = a.Windows.FirstOrDefault(x => x.Hwnd == it.Hwnd);
            if (w != null) { title = w.Title; break; }
        }
        if (string.IsNullOrWhiteSpace(title)) title = it.Running?.Name ?? it.Name;
        return title.Length > 90 ? title[..87] + "…" : title;
    }

    // ===================== view =====================
    private void BuildTileView(ItemView v, Item it)
    {
        // The picture; it comes pre-cropped to the tile's shape, so it simply fills it.
        var thumb = v.Image;
        thumb.RenderTransform = null;
        thumb.Stretch = Stretch.Fill;
        thumb.IsHitTestVisible = false;

        var fallback = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(fallback, BitmapScalingMode.HighQuality);

        var inner = new Grid();
        inner.Children.Add(fallback);
        inner.Children.Add(thumb);

        var card = new Border
        {
            Background = TileCard,
            BorderBrush = TileBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(TileRadius),
            Child = inner,
            IsHitTestVisible = false,
            RenderTransform = v.Bounce,
        };

        var badge = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Opacity = 0.45, Color = Colors.Black },
            RenderTransform = v.Bounce,
        };
        RenderOptions.SetBitmapScalingMode(badge, BitmapScalingMode.HighQuality);

        v.Card = card;
        v.Badge = badge;
        v.Fallback = fallback;
        v.Root.Children.Add(card);
        v.Root.Children.Add(badge);

        if (_thumbs.TryGetValue(it.Hwnd, out var e) && e.Image != null)
        {
            thumb.Source = e.Image;
            fallback.Visibility = Visibility.Collapsed;
        }
        else badge.Visibility = Visibility.Collapsed;   // the large centred icon already says which app it is
    }

    /// <summary>Sizes the parts of a tile for its slot; called every layout pass, so it only touches what changed.</summary>
    private void SizeTile(ItemView v, double w, double h)
    {
        if (v.Card == null) return;
        if (Math.Abs(v.LastW - w) < 0.05 && Math.Abs(v.LastH - h) < 0.05) return;
        v.LastW = w;
        v.LastH = h;
        v.Card.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(1, w), Math.Max(1, h)), TileRadius, TileRadius);
        double side = Math.Min(w, h);
        double badge = Math.Round(Math.Min(Math.Max(w, h) * 0.42, side * 0.8), 1);
        v.Badge.Width = badge;
        v.Badge.Height = badge;
        double over = Math.Round(badge * 0.08, 1);
        v.Badge.Margin = new Thickness(0, 0, -over, -over);
        v.Fallback.Width = v.Fallback.Height = Math.Round(side * 0.72, 1);   // no picture yet (minimised): the app icon, large
    }

    private void ApplyTileState(Item it)
    {
        var v = it.View;
        if (v?.Card == null) return;
        v.Card.Opacity = it.Minimized ? 0.6 : 1;   // a minimised window shows its last picture, dimmed
        v.Card.BorderBrush = TileBorder;
        v.Active = false;                           // UpdateTileHighlights sets the bright border where it belongs
    }

    /// <summary>The window in front gets a brighter border.</summary>
    private void UpdateTileHighlights()
    {
        IntPtr fg = WindowTracker.Instance.ForegroundWindow;
        foreach (var it in _items)
        {
            if (it.Kind != Kind.Window || it.View?.Card == null) continue;
            bool active = it.Hwnd == fg && !it.Minimized;
            if (it.View.Active == active) continue;
            it.View.Active = active;
            it.View.Card.BorderBrush = active ? TileBorderActive : TileBorder;
        }
    }

    private void OnForegroundForTiles() => Dispatcher.BeginInvoke(UpdateTileHighlights);

    private void ReloadTileIcon(Item it)
    {
        if (it.View?.Badge == null || string.IsNullOrEmpty(it.IconSource)) return;
        string src = AppCatalog.Instance.IconFor(it.IconSource);
        LoadIconAsync(it.View.Badge, src);
        LoadIconAsync(it.View.Fallback, src);
    }

    private void ReloadTileIcons()
    {
        foreach (var i in _items)
            if (i.Kind == Kind.Window) ReloadTileIcon(i);
    }

    // ===================== interaction =====================
    private void ActivateTile(Item it, bool toggle = true)
    {
        ClosePreview();
        IntPtr hwnd = it.Hwnd;
        if (!Win32.IsWindow(hwnd)) return;
        if (Win32.IsIconic(hwnd))
            Nimbus.WindowControls.WindowAnimator.Restore(hwnd, activate: true);
        else if (toggle && hwnd == Win32.GetForegroundWindow())
            WindowTracker.Minimize(hwnd);
        else
            Win32.ActivateWindow(hwnd);
    }

    // ===================== capture =====================
    private void PruneThumbnails()
    {
        var alive = new HashSet<IntPtr>(_items.Where(i => i.Kind == Kind.Window).Select(i => i.Hwnd));
        foreach (var h in _thumbs.Keys.Where(h => !alive.Contains(h)).ToList()) _thumbs.Remove(h);
    }

    /// <summary>Asks for a new picture of each tile's window when the last one is older than ~2 s. Does nothing while the Dock is out of sight.</summary>
    private void RefreshThumbnails()
    {
        if (!S.DockWindowThumbnails || _concealed || _fullScreenHidden || !IsVisible || _items.Count == 0) return;

        double scale = _scale > 0 ? _scale : 1;
        int th = (int)Math.Clamp(Math.Round(Math.Max(IconSize * 2, MagSize) * scale), 64, 400);   // about 2x the tile's pixels
        double aspect = TileAspect;
        int tw = (int)Math.Round(th * aspect);
        var now = DateTime.UtcNow;
        var ui = Dispatcher;

        foreach (var it in _items)
        {
            if (it.Kind != Kind.Window) continue;
            IntPtr hwnd = it.Hwnd;
            if (!_thumbs.TryGetValue(hwnd, out var e)) _thumbs[hwnd] = e = new ThumbEntry();
            if (e.Busy || now - e.At < CaptureEvery) continue;
            // A minimised or hidden-on-another-desktop window cannot be drawn: it keeps its last picture.
            if (Win32.IsIconic(hwnd) || Win32.IsCloaked(hwnd) || !Win32.IsWindowVisible(hwnd)) continue;

            e.Busy = true;
            e.At = now;
            _ = Task.Run(async () =>
            {
                BitmapSource picture = null;
                try
                {
                    await CaptureGate.WaitAsync().ConfigureAwait(false);
                    try { picture = WindowThumbCapture.Capture(hwnd, tw, th, aspect); }
                    finally { CaptureGate.Release(); }
                }
                catch { /* no picture this time */ }
                ui.BeginInvoke(() => OnCaptured(hwnd, picture));
            });
        }
    }

    private void OnCaptured(IntPtr hwnd, BitmapSource picture)
    {
        if (!_thumbs.TryGetValue(hwnd, out var e)) return;   // the window went away meanwhile
        e.Busy = false;
        e.At = DateTime.UtcNow;
        if (picture == null) return;                          // a blank or failed frame keeps the previous picture
        e.Image = picture;
        if (_views.TryGetValue("win:" + hwnd.ToInt64(), out var v) && v.Image != null)
        {
            v.Image.Source = picture;
            if (v.Fallback != null) v.Fallback.Visibility = Visibility.Collapsed;
            if (v.Badge != null) v.Badge.Visibility = Visibility.Visible;
        }
    }
}

/// <summary>Takes a window's picture with PrintWindow into a DIB, crops it to the tile's shape and scales it down. Runs on a background thread.</summary>
internal static class WindowThumbCapture
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);

    private const uint PW_RENDERFULLCONTENT = 2;
    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;

    private static BITMAPINFOHEADER Header(int w, int h) => new()
    {
        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
        biWidth = w,
        biHeight = -h,          // top-down
        biPlanes = 1,
        biBitCount = 32,
        biCompression = 0,      // BI_RGB
    };

    /// <summary>Returns a frozen picture of tw x th pixels, or null when the window cannot be drawn or the frame is blank.</summary>
    public static BitmapSource Capture(IntPtr hwnd, int tw, int th, double aspect)
    {
        if (!Win32.IsWindow(hwnd) || IsHungAppWindow(hwnd)) return null;
        // PrintWindow makes the app redraw everything into our DC: Revit's sheets and 3D views flickered on every capture.
        if (Nimbus.WindowControls.WindowHookInjector.IsExcludedWindow(hwnd)) return null;
        if (!Win32.GetWindowRect(hwnd, out var r)) return null;
        int w = r.Width, h = r.Height;
        if (w < 64 || h < 48 || (long)w * h > 36_000_000) return null;

        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr srcDc = IntPtr.Zero, srcBmp = IntPtr.Zero, srcOld = IntPtr.Zero;
        IntPtr dstDc = IntPtr.Zero, dstBmp = IntPtr.Zero, dstOld = IntPtr.Zero;
        try
        {
            if (screen == IntPtr.Zero) return null;
            srcDc = CreateCompatibleDC(screen);
            dstDc = CreateCompatibleDC(screen);
            if (srcDc == IntPtr.Zero || dstDc == IntPtr.Zero) return null;

            var srcHdr = Header(w, h);
            srcBmp = CreateDIBSection(screen, ref srcHdr, 0, out _, IntPtr.Zero, 0);
            var dstHdr = Header(tw, th);
            dstBmp = CreateDIBSection(screen, ref dstHdr, 0, out IntPtr dstBits, IntPtr.Zero, 0);
            if (srcBmp == IntPtr.Zero || dstBmp == IntPtr.Zero || dstBits == IntPtr.Zero) return null;
            srcOld = SelectObject(srcDc, srcBmp);
            dstOld = SelectObject(dstDc, dstBmp);

            if (!PrintWindow(hwnd, srcDc, PW_RENDERFULLCONTENT)) return null;

            // Drop the invisible resize borders, then take the largest tile-shaped part: centred sideways, from the top down.
            var f = Win32.GetFrameBounds(hwnd);
            int cx = Math.Max(0, f.Left - r.Left), cy = Math.Max(0, f.Top - r.Top);
            int cw = Math.Min(w - cx, f.Width), ch = Math.Min(h - cy, f.Height);
            if (cw < 32 || ch < 32) { cx = 0; cy = 0; cw = w; ch = h; }
            int sw = cw, sh = ch;
            if (cw / (double)ch > aspect) { sw = Math.Max(1, (int)Math.Round(ch * aspect)); cx += (cw - sw) / 2; }
            else sh = Math.Max(1, (int)Math.Round(cw / aspect));

            SetStretchBltMode(dstDc, HALFTONE);
            SetBrushOrgEx(dstDc, 0, 0, IntPtr.Zero);
            if (!StretchBlt(dstDc, 0, 0, tw, th, srcDc, cx, cy, sw, sh, SRCCOPY)) return null;

            var pixels = new byte[tw * th * 4];
            Marshal.Copy(dstBits, pixels, 0, pixels.Length);

            // An entirely black frame means PrintWindow got nothing (GPU surfaces, protected content): keep the last good picture.
            bool content = false;
            for (int i = 0; i < pixels.Length; i += 4)
                if (pixels[i] > 6 || pixels[i + 1] > 6 || pixels[i + 2] > 6) { content = true; break; }
            if (!content) return null;

            var bmp = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgr32, null, pixels, tw * 4);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            if (srcDc != IntPtr.Zero && srcOld != IntPtr.Zero) SelectObject(srcDc, srcOld);
            if (dstDc != IntPtr.Zero && dstOld != IntPtr.Zero) SelectObject(dstDc, dstOld);
            if (srcBmp != IntPtr.Zero) Win32.DeleteObject(srcBmp);
            if (dstBmp != IntPtr.Zero) Win32.DeleteObject(dstBmp);
            if (srcDc != IntPtr.Zero) DeleteDC(srcDc);
            if (dstDc != IntPtr.Zero) DeleteDC(dstDc);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
