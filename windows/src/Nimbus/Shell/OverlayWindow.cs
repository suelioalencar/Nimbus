using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Nimbus.Native;
using Nimbus.Themes;

namespace Nimbus.Shell;

/// <summary>How a shell window draws its background.</summary>
public enum SurfaceKind
{
    /// <summary>Per-pixel transparent (layered). Used by the Dock, which draws its own plate.</summary>
    Transparent,
    /// <summary>Frosted bar with square corners (menu bar).</summary>
    Bar,
    /// <summary>Frosted panel with native rounded corners and hairline border (search, Control Center).</summary>
    Popup,
    /// <summary>Frosted full-screen overlay (All Apps).</summary>
    Fullscreen,
    /// <summary>Non-layered but fully see-through (Stage Manager strip: needs DWM thumbnails).</summary>
    Clear,
}

/// <summary>
/// Base for every Nimbus surface: borderless, topmost, hidden from Alt+Tab and the taskbar.
///
/// "Glass" surfaces are real non-layered windows: Windows draws acrylic blur behind them and native,
/// anti-aliased rounded corners + border around them. When blur isn't available (Transparency effects
/// off) they fall back to layered windows with a semi-transparent background and WPF-drawn rounded corners.
/// The choice is made once, at construction; the app recreates windows when it changes.
/// </summary>
public class OverlayWindow : Window
{
    public SurfaceKind Kind { get; }
    public bool IsGlass { get; }
    public bool NoActivate { get; set; }
    /// <summary>Hidden from the taskbar and Alt+Tab (right for popups and bars). Off for ordinary windows such as Settings.</summary>
    public bool ToolWindow { get; set; } = true;
    /// <summary>Wrap the XAML content in a themed surface (background / corners). Off for Dock & backdrops.</summary>
    public bool WrapContent { get; set; } = true;
    public double FallbackCornerRadius { get; set; } = 12;

    private Border _surface;

    public OverlayWindow() : this(SurfaceKind.Transparent, true) { }

    /// <param name="useChrome">
    /// WindowChrome extends the glass frame cleanly but resets any window region on every move.
    /// Windows that clip themselves with SetWindowRgn (the Dock backdrop) pass false.
    /// </param>
    public OverlayWindow(SurfaceKind kind, bool noActivate, bool useChrome = true)
    {
        Kind = kind;
        NoActivate = noActivate;
        IsGlass = kind == SurfaceKind.Clear || (kind != SurfaceKind.Transparent && Backdrop.BlurAvailable);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = !noActivate;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Background = Brushes.Transparent;
        AllowsTransparency = !IsGlass;
        SetResourceReference(FontFamilyProperty, "Font.UI");
        SetResourceReference(ForegroundProperty, "Brush.Text");
        FontSize = 13;

        if (IsGlass && useChrome)
        {
            // Extend the (invisible) glass frame over the whole window so DWM effects show through.
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                GlassFrameThickness = new Thickness(-1),
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });
        }
    }

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Every popup-style window (pear menu, Control Center, search…) that exists right now, so a surface that must stay below popups can find them.</summary>
    public static readonly List<OverlayWindow> LivePopups = new();

    /// <summary>
    /// Puts this window directly under every visible popup of Nimbus that overlaps it, so a popup that opens over it is never covered by it
    /// (the Stage Manager strip's thumbnails are drawn over the pear menu otherwise). The window stays above everything else.
    /// </summary>
    public void StayBelowPopups()
    {
        IntPtr me = Handle;
        if (me == IntPtr.Zero || !IsVisible) return;
        if (!Win32.GetWindowRect(me, out var mine)) return;
        foreach (var p in LivePopups.ToList())
        {
            if (p == this || !p.IsVisible) continue;
            IntPtr ph = p.Handle;
            if (ph == IntPtr.Zero || !Win32.GetWindowRect(ph, out var r)) continue;
            if (r.Right <= mine.Left || r.Left >= mine.Right || r.Bottom <= mine.Top || r.Top >= mine.Bottom) continue;   // does not overlap
            if (Win32.GetWindow(me, 3 /* GW_HWNDPREV */) == ph) continue;   // already directly below this popup
            Win32.SetWindowPos(me, ph, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// Wraps the content in the themed surface. Runs once in OnSourceInitialized (just before the first
    /// show) — doing it from OnInitialized can re-enter a Content assignment that is still in progress.
    /// </summary>
    private void WrapIfNeeded()
    {
        if (_surface != null || Content == null) return;
        if (!WrapContent || Kind == SurfaceKind.Transparent || Kind == SurfaceKind.Clear) return;

        var content = Content as UIElement;
        Content = null;
        _surface = new Border { Child = content };
        string key = Kind switch
        {
            SurfaceKind.Bar => IsGlass ? "Brush.BarGlass" : "Brush.BarBackground",
            SurfaceKind.Popup => IsGlass ? "Brush.PopupGlass" : "Brush.PopupBackground",
            _ => IsGlass ? "Brush.FullscreenGlass" : "Brush.FullscreenBackground",
        };
        _surface.SetResourceReference(Border.BackgroundProperty, key);
        if (!IsGlass && Kind == SurfaceKind.Popup)
        {
            // Layered fallback: WPF draws smooth corners itself.
            _surface.CornerRadius = new CornerRadius(FallbackCornerRadius);
            _surface.BorderThickness = new Thickness(1);
            _surface.SetResourceReference(Border.BorderBrushProperty, "Brush.PopupBorder");
        }
        Content = _surface;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WrapIfNeeded();
        long flags = ToolWindow ? Win32.WS_EX_TOOLWINDOW : 0;
        if (NoActivate) flags |= Win32.WS_EX_NOACTIVATE;
        Win32.AddExStyle(Handle, flags);
        HwndSource.FromHwnd(Handle)?.AddHook(WndProc);
        if (Kind == SurfaceKind.Popup) { LivePopups.Add(this); Closed += (_, _) => LivePopups.Remove(this); }

        if (IsGlass)
        {
            var src = HwndSource.FromHwnd(Handle);
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var m = new Win32.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Win32.DwmExtendFrameIntoClientArea(Handle, ref m);
            ApplyGlass();
            ThemeManager.ThemeChanged += OnThemeChanged;
            Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
        }
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(ApplyGlass);

    /// <summary>Tint laid over the blur; override for custom surfaces.</summary>
    protected virtual Color GlassTint => Kind switch
    {
        SurfaceKind.Bar => ThemeManager.BarTint,
        SurfaceKind.Popup => ThemeManager.PopupTint,
        SurfaceKind.Fullscreen => ThemeManager.FullscreenTint,
        _ => ThemeManager.DockTint,
    };

    protected virtual void ApplyGlass()
    {
        if (Handle == IntPtr.Zero) return;
        Backdrop.SetDarkFrame(Handle, ThemeManager.IsDark);
        if (Kind == SurfaceKind.Clear) Backdrop.EnableClear(Handle);
        else Backdrop.EnableBlur(Handle, GlassTint);
        Backdrop.SetCorners(Handle, Kind == SurfaceKind.Popup, Kind == SurfaceKind.Popup ? ThemeManager.PopupBorderColor : null);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (NoActivate && msg == Win32.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Win32.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Moves/resizes the window in device pixels. By default the window is also put on top of the other topmost windows; pass
    /// <paramref name="raise"/> false to leave its place in the stacking order alone (a surface that is placed often, such as the Stage Manager
    /// strip, must not jump above a menu or popup that opened after it).
    /// </summary>
    public void PlacePx(int x, int y, int w, int h, bool topmost = true, bool raise = true)
    {
        if (!raise) { Win32.SetWindowPos(Handle, IntPtr.Zero, x, y, w, h, Win32.SWP_NOACTIVATE | Win32.SWP_NOZORDER); return; }
        Win32.SetWindowPos(Handle, topmost ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST, x, y, w, h, Win32.SWP_NOACTIVATE);
    }

    /// <summary>
    /// A topmost window can still end up under a normal window (a maximised browser) in the stacking order, and then it is hidden behind it.
    /// Puts the window back on top, but only when a visible window that is not topmost really is above it: surfaces that are already in
    /// the right place are left alone, so popups and menus that opened after them stay above them. Returns true when it raised.
    /// </summary>
    public bool RaiseIfCovered()
    {
        IntPtr h = Handle;
        if (h == IntPtr.Zero || !IsVisible) return false;
        // Walk up the whole stacking order from this window and remember the highest visible normal (non-topmost) window. Topmost windows
        // can be mixed in below it, so the walk must not stop at the first one. The window is then put directly above that normal window:
        // above every normal window, but still below the menus and popups of Nimbus that sit higher.
        IntPtr highestNormal = IntPtr.Zero;
        int n = 0;
        for (IntPtr w = Win32.GetWindow(h, 3 /* GW_HWNDPREV: the window above */); w != IntPtr.Zero && n < 600; w = Win32.GetWindow(w, 3), n++)
            if (Win32.IsWindowVisible(w) && (Win32.GetWindowLongPtr(w, Win32.GWL_EXSTYLE).ToInt64() & Win32.WS_EX_TOPMOST) == 0) highestNormal = w;
        if (highestNormal == IntPtr.Zero) return false;   // nothing normal above it: it is where it should be
        // The nearest topmost window above that normal window; this window goes directly under it (placing it under a normal window
        // would make it a normal window too).
        IntPtr above = Win32.GetWindow(highestNormal, 3);
        for (int k = 0; above != IntPtr.Zero && k < 600 && (Win32.GetWindowLongPtr(above, Win32.GWL_EXSTYLE).ToInt64() & Win32.WS_EX_TOPMOST) == 0; k++)
            above = Win32.GetWindow(above, 3);
        Win32.SetWindowPos(h, above != IntPtr.Zero ? above : Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        return true;
    }

    public double DpiScale => Win32.GetScaleForWindow(Handle);
}
