using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Control = System.Windows.Forms.Control;
using MouseButtons = System.Windows.Forms.MouseButtons;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;

namespace Nimbus.WindowControls;

/// <summary>
/// macOS-style close / minimize / zoom buttons drawn in the title bar of the active window.
/// An overlay for windows that do not have the in-app buttons.
/// </summary>
public sealed class TrafficLightsWindow : OverlayWindow
{
    private const double Dot = 14, Gap = 9, PadX = 12, BarH = 32;
    // Each button carries a trailing Gap margin (3 of them), so the strip must be wide enough for all three or the last dot is clipped.
    private static readonly double W = PadX + (Dot + Gap) * 3 + 4;

    private IntPtr _target;
    private readonly List<(Ellipse Circle, Path Glyph, Color Base)> _buttons = new();
    // The green button's symbol: two triangles pointing out to the corners, and (when the window is maximised) pointing back in.
    private const string ExpandGlyph = "M3.4,3.4 L7.2,3.4 L3.4,7.2 Z M8.6,8.6 L4.8,8.6 L8.6,4.8 Z";
    private const string RestoreGlyph = "M5,5 L5,2 L2,5 Z M7,7 L7,10 L10,7 Z";
    private static readonly Geometry ExpandGeometry = Frozen(ExpandGlyph), RestoreGeometry = Frozen(RestoreGlyph);
    private Path? _zoomGlyph;
    private bool _hover;

    public TrafficLightsWindow()
    {
        Title = "Nimbus Window Controls";
        Width = W;
        Height = BarH;
        // Never appear at a default (often the middle of the screen) before Follow has placed the strip.
        WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
        Left = -20000;
        Top = -20000;
        // Alpha 1 keeps the whole strip clickable between the dots.
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(PadX, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent,
        };
        // Glyph geometry is drawn in a 12×12 box.
        _close = MakeButton(Color.FromRgb(0xFF, 0x5F, 0x57), Color.FromRgb(0x4D, 0x00, 0x00),
            "M3.6,3.6 L8.4,8.4 M8.4,3.6 L3.6,8.4", false, () => WindowAnimator.Close(_target));
        _min = MakeButton(Color.FromRgb(0xFE, 0xBC, 0x2E), Color.FromRgb(0x99, 0x57, 0x00),
            "M3,6 L9,6", false, () => WindowAnimator.Minimize(_target));
        _zoom = MakeButton(Color.FromRgb(0x28, 0xC8, 0x40), Color.FromRgb(0x00, 0x65, 0x00),
            ExpandGlyph, true, () => WindowTracker.ToggleZoom(_target));
        _zoomGlyph = _buttons[^1].Glyph;   // the green button was added last
        panel.Children.Add(_close);
        panel.Children.Add(_min);
        panel.Children.Add(_zoom);
        Content = panel;
        _panel = panel;

        // macOS shows the symbols on all three buttons while hovering the group.
        panel.MouseEnter += (_, _) => { _hover = true; Refresh(); };
        panel.MouseLeave += (_, _) => { _hover = false; Refresh(); };

        Loaded += (_, _) =>
        {
            WindowTracker.Instance.ForegroundChanged += Follow;
            WindowTracker.Instance.ForegroundMoved += OnMoved;
            _handoff.Start();
            Follow();
        };
        Closed += (_, _) =>
        {
            WindowTracker.Instance.ForegroundChanged -= Follow;
            WindowTracker.Instance.ForegroundMoved -= OnMoved;
            _cover?.Close();
            _resample.Stop();
            _handoff.Stop();
        };
        _resample.Tick += (_, _) => { _resample.Stop(); Follow(); };
        // A window can get its buttons from inside its app (WindowHookInjector) a moment after this overlay has already appeared for it,
        // for example a Store window that has just opened. Nothing tells us, so look now and then, and step aside.
        _handoff.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            // The target can close (or stop being the foreground) without a foreground-changed event: re-check, so
            // the dots never stay behind at the old window's place.
            if (WindowTracker.Instance.ForegroundWindow != _target || !Win32.IsWindow(_target)
                || !Win32.IsWindowVisible(_target) || Win32.IsIconic(_target)
                || WindowHookInjector.IsHandledByHook(_target))
                Follow();
        };
    }

    private CaptionCoverWindow _cover;
    private StackPanel _panel;
    private FrameworkElement _close, _min, _zoom;

    private enum Layout { Left, Right }
    private Layout _layout = Layout.Left;

    /// <summary>
    /// Left: red, yellow, green like macOS. Right: green, yellow, red, so close is in the corner where the Windows close button was.
    /// </summary>
    private void ApplyLayout(Layout l)
    {
        if (_panel == null || l == _layout) return;
        _layout = l;
        _panel.Children.Clear();
        var order = l switch
        {
            Layout.Left => new[] { _close, _min, _zoom },
            _ => new[] { _zoom, _min, _close },
        };
        foreach (var b in order) { b.Margin = new Thickness(0, 0, Gap, 0); _panel.Children.Add(b); }
        _panel.Margin = new Thickness(PadX, 0, 0, 0);
    }

    private IntPtr _sampledFor;
    // Title bars fade to their active color; sample again once that settles.
    private readonly System.Windows.Threading.DispatcherTimer _resample = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly System.Windows.Threading.DispatcherTimer _handoff = new() { Interval = TimeSpan.FromMilliseconds(300) };

    private void HideOverlays()
    {
        if (IsVisible) Hide();
        if (_cover?.IsVisible == true) _cover.Hide();
    }

    private FrameworkElement MakeButton(Color fill, Color glyphColor, string glyph, bool filled, Action action)
    {
        var circle = new Ellipse
        {
            Width = Dot, Height = Dot,
            Fill = new SolidColorBrush(fill),
            Stroke = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0)), StrokeThickness = 0.6,
        };
        var path = new Path
        {
            Data = Geometry.Parse(glyph), Width = 12, Height = 12, Stretch = Stretch.None, // 12x12 glyph centered in the larger dot
            Stroke = filled ? null : new SolidColorBrush(glyphColor), StrokeThickness = 1.4,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Fill = filled ? new SolidColorBrush(glyphColor) : null,
            Visibility = Visibility.Hidden, IsHitTestVisible = false,
        };
        var g = new Grid { Width = Dot, Height = Dot, Margin = new Thickness(0, 0, Gap, 0), Cursor = Cursors.Arrow };
        g.Children.Add(circle);
        g.Children.Add(path);
        _buttons.Add((circle, path, fill));

        g.MouseLeftButtonDown += (_, e) => { circle.Fill = new SolidColorBrush(Darken(fill, 0.78)); e.Handled = true; };
        g.MouseLeftButtonUp += (_, e) => { circle.Fill = new SolidColorBrush(fill); action(); e.Handled = true; };
        g.MouseLeave += (_, _) => circle.Fill = new SolidColorBrush(fill);
        return g;
    }

    private static Geometry Frozen(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    private static Color Darken(Color c, double k) => Color.FromRgb((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));

    private void Refresh()
    {
        foreach (var b in _buttons) b.Glyph.Visibility = _hover ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnMoved(IntPtr hwnd) => Follow();

    private bool _following;

    /// <summary>Showing a WPF window pumps messages, and a window event arriving meanwhile calls Follow again: a second Show() on a window
    /// that is still being created throws "root Visual cannot have a parent". A call made while one is running is retried shortly instead.</summary>
    internal void Follow()
    {
        if (_following) { _resample.Stop(); _resample.Start(); return; }
        _following = true;
        try { FollowCore(); }
        finally { _following = false; }
    }

    private void FollowCore()
    {
        var cfg = SettingsStore.Current;
        // The window-buttons switch hides this overlay. Turning off "Put them inside each app" only turns off the
        // in-app helper; the simpler overlay on the front window stays, as the settings text says.
        if (!cfg.WindowControlsEnabled)
        {
            HideOverlays();
            return;
        }
        _target = WindowTracker.Instance.ForegroundWindow;
        // Nimbus's own windows (Finder) draw their own red, yellow and green buttons: a second set over them would double them.
        if (_target != IntPtr.Zero && Win32.GetWindowThreadProcessId(_target, out uint targetPid) != 0 && targetPid == (uint)Environment.ProcessId)
        {
            HideOverlays();
            return;
        }
        // An app that already has buttons from inside (WindowHookInjector) does not need a second set.
        if (WindowHookInjector.IsHandledByHook(_target))
        {
            HideOverlays();
            return;
        }
        // Task Manager and other programs running as administrator: Windows refuses the close and minimise Nimbus would send them, so
        // dots there could not work. Leave their own Windows buttons alone.
        if (WindowHookInjector.IsAboveUs(_target) || WindowHookInjector.IsExcludedWindow(_target))
        {
            HideOverlays();
            return;
        }
        // Games get no buttons or title-bar cover (a window over a full-screen game knocks it out of full screen).
        if (_target == IntPtr.Zero || !Win32.IsWindow(_target) || Win32.IsIconic(_target) || !HasCaption(_target)
            || GameDetector.IsGameProcess(_target)
            || WindowTracker.Instance.IsFullScreenOn(Win32.GetMonitorInfoFor(_target).rcMonitor))
        {
            HideOverlays();
            return;
        }

        // The green button shows "expand" on a window that can still grow and "restore" on one that is already maximised.
        if (_zoomGlyph != null)
        {
            var glyph = Win32.IsZoomed(_target) ? RestoreGeometry : ExpandGeometry;
            if (!ReferenceEquals(_zoomGlyph.Data, glyph)) _zoomGlyph.Data = glyph;
        }

        var frame = Win32.GetFrameBounds(_target);
        var r = frame;
        // Only the part of the window inside the work area is visible: a maximised window reports bounds that include the frame pushed
        // off the screen, and any window can reach up under the menu bar. The title bar starts where the window becomes visible.
        var workArea = Win32.GetMonitorInfoFor(_target).rcWork;
        if (r.Top < workArea.Top) r.Top = workArea.Top;
        if (Win32.IsZoomed(_target))
        {
            if (r.Left < workArea.Left) r.Left = workArea.Left;
            if (r.Right > workArea.Right) r.Right = workArea.Right;
        }
        double s = Win32.GetScaleForMonitorRect(r);
        if (r.Width < 220 * s || r.Height < 80 * s) { HideOverlays(); return; }

        // The real height of the visible title bar (it differs per app, per DPI, and between restored and maximised windows), so the
        // dots are centred in it and the cover never reaches into the app below it. Not looked at on screen while a button is held.
        bool dragging = Control.MouseButtons != MouseButtons.None;
        int barPx = TitleBarMetrics.VisibleHeight(_target, frame, r.Top, s, !dragging);
        // Too little of the bar in view (its top is under the menu bar): the dots would hang over the app's content.
        if (barPx < TitleBarMetrics.MinDip * s)
        {
            HideOverlays();
            return;
        }
        var settings = SettingsStore.Current;
        bool? buttonsRight = CaptionCoverWindow.ButtonsOnRight(_target, s, r, out var bounds);
        bool fixedLeft = settings.WindowControlsPosition == "Left";
        // An uncertain caption area or a fixed-right position across from the real buttons can hide app content.
        if (buttonsRight is not bool right || (settings.WindowControlsPosition == "Right" && !right))
        {
            HideOverlays();
            return;
        }

        ApplyLayout(right && !fixedLeft ? Layout.Right : Layout.Left);
        bool targetChanged = _target != _sampledFor;
        bool sampleAgain = false;
        if (!fixedLeft || !right || settings.HideWindowsCaptionButtons)
        {
            _cover ??= new CaptionCoverWindow();
            sampleAgain = !_cover.Cover(r, s, _target, right, bounds, barPx);
        }
        else if (_cover?.IsVisible == true) _cover.Hide();

        if (sampleAgain || (targetChanged && !dragging))
        {
            _resample.Stop();
            _resample.Start();
        }
        _sampledFor = _target;
        int w = (int)Math.Ceiling(W * s);
        int x = _layout == Layout.Right ? r.Right - w - (int)(4 * s) : r.Left + 1;
        int y = r.Top, h = barPx;   // the strip is the bar itself; its content is centred vertically
        if (bounds.Height > 0 && (_layout == Layout.Right) == right) { y = bounds.Top; h = bounds.Height; }   // the real caption-button area
        // A maximised window's reported button rectangle hugs the top of the screen, above the row of window controls the app
        // actually draws, so use the measured bar and centre the dots in it instead.
        if (Win32.IsZoomed(_target) && barPx > h) { y = r.Top + (barPx - h) / 2; }
        // Keep the dots inside the part of the title bar that is actually on screen: a maximised window's caption area starts
        // under the frame hidden behind the menu bar, and buttons peeking out above it look pasted on.
        if (y < r.Top) { h -= r.Top - y; y = r.Top; }
        if (y + h > r.Top + barPx) h = r.Top + barPx - y;
        if (h < 16) { HideOverlays(); return; }
        // Keep the dots on the screen: a window dragged partly off an edge must not carry them away with it.
        var mon = Win32.GetMonitorInfoFor(_target).rcMonitor;
        x = Math.Max(mon.Left, Math.Min(x, mon.Right - w));
        y = Math.Max(mon.Top, Math.Min(y, mon.Bottom - h));
        // The dots belong on top of their own window: a hidden or covered one (the remote desktop client keeps invisible
        // session windows whose corner sits in the middle of the screen) would put them over whatever is really in front.
        // PearUI's own caption cover sits over that very corner, so a window of this process never counts as a cover.
        var spot = new Win32.POINT { X = x + w / 2, Y = y + h / 2 };
        IntPtr over = Win32.GetAncestor(Win32.WindowFromPoint(spot), Win32.GA_ROOT);
        if (over != _target && Win32.GetWindowThreadProcessId(over, out uint overPid) != 0 && overPid != (uint)Environment.ProcessId)
        {
            HideOverlays();
            return;
        }
        // Position before revealing so Show() never flashes a frame at the previous target's location.
        try
        {
            double scale = Handle != IntPtr.Zero ? Win32.GetScaleForWindow(Handle) : s;
            Left = x / scale;
            Top = y / scale;
        }
        catch { }
        if (Handle != IntPtr.Zero) PlacePx(x, y, w, h);
        if (!IsVisible) Show();
        PlacePx(x, y, w, h);
    }

    private static bool HasCaption(IntPtr hwnd)
    {
        // Normal windows (WS_CAPTION) and custom-title-bar apps that are still resizable (WS_THICKFRAME).
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        return (style & 0x00C00000L) == 0x00C00000L || (style & 0x00040000L) != 0;
    }
}
