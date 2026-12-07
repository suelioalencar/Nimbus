using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Forms = System.Windows.Forms;
using PillMode = Nimbus.OpenPixel.DynamicIslandView.PillMode;

namespace Nimbus.OpenPixel;

/// <summary>The notch's silhouette: black, flush with the bar's top edge, with concave "shoulders" that melt its top corners into the bar.</summary>
internal static class IslandShape
{
    public const double Shoulder = 8;

    public static System.Windows.Shapes.Path MakeShoulder(bool left)
    {
        double r = Shoulder;
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            if (left)
            {
                c.BeginFigure(new Point(0, 0), true, true);
                c.LineTo(new Point(r + 0.6, 0), false, false);
                c.LineTo(new Point(r + 0.6, r), false, false);
                c.LineTo(new Point(r, r), false, false);
                c.ArcTo(new Point(0, 0), new Size(r, r), 0, false, SweepDirection.Counterclockwise, false, false);
            }
            else
            {
                c.BeginFigure(new Point(r, 0), true, true);
                c.LineTo(new Point(-0.6, 0), false, false);
                c.LineTo(new Point(-0.6, r), false, false);
                c.LineTo(new Point(0, r), false, false);
                c.ArcTo(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            }
        }
        g.Freeze();
        return new System.Windows.Shapes.Path
        {
            Data = g,
            Fill = IslandUi.ObsidianFill,
            Width = r + 0.6,
            Height = r,
            Stretch = Stretch.None,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = left ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Margin = left ? new Thickness(0, 0, -0.6, 0) : new Thickness(-0.6, 0, 0, 0),
            IsHitTestVisible = false,
            SnapsToDevicePixels = false,
        };
    }
}

/// <summary>
/// The Dynamic Island expanded in place: a no-activate topmost window laid exactly over the compact notch, whose black shape grows
/// downwards and sideways into a card (Music / Timer / Wellness / Files) with the top still attached to the bar. It collapses back into the
/// notch on a click outside, Esc, or when the mouse has been away for a moment.
/// </summary>
public sealed class IslandExpandedWindow : OverlayWindow
{
    public const double ExpW = 404;
    public const double ExpH = 196;
    public const double SettingsW = 470;
    public const double SettingsH = 306;
    private const double SlackX = 30;
    private const double SlackY = 26;
    private const double ExpRadius = 14;
    private const double LeaveDelaySec = 1.0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    public static readonly DependencyProperty BottomRadiusProperty = DependencyProperty.Register(
        nameof(BottomRadius), typeof(double), typeof(IslandExpandedWindow),
        new PropertyMetadata(13.0, (d, e) => ((IslandExpandedWindow)d)._shape.CornerRadius = new CornerRadius((double)e.NewValue)));

    public double BottomRadius { get => (double)GetValue(BottomRadiusProperty); set => SetValue(BottomRadiusProperty, value); }

    private static IslandExpandedWindow _current;
    public static bool IsOpen => _current != null;

    /// <summary>Puts the open island back above the bar (the bar re-asserts itself as topmost now and then).</summary>
    public static void Raise() => _current?.RaiseTop();

    /// <summary>Expands the island over the given notch rectangle (screen pixels). Re-targets the open one when it is already expanded.</summary>
    public static void Open(int notchLeftPx, int notchTopPx, int notchWPx, int notchHPx, PillMode mode, WellnessAlert alert, double autoCollapseSec,
        Action<PillMode> onMode, Action onShown, Action onClosed)
    {
        if (_current != null)
        {
            _current.SwitchTo(mode, alert);
            if (autoCollapseSec > 0) _current.ExtendAuto(autoCollapseSec);
            return;
        }
        var w = new IslandExpandedWindow(onMode, onShown, onClosed);
        _current = w;
        w.Begin(notchLeftPx, notchTopPx, notchWPx, notchHPx, mode, alert, autoCollapseSec);
    }

    public static void CollapseCurrent() => _current?.Collapse();

    private readonly Action<PillMode> _onMode;
    private readonly Action _onShown;
    private readonly Action _onClosed;
    private readonly Border _shape;
    private readonly Grid _body;
    private readonly Grid _pageHost;
    private readonly Border[] _dots = new Border[4];
    private readonly StackPanel _dotsStrip;
    private readonly Border _gear;
    private readonly DispatcherTimer _saveTimer;
    private bool _inSettings;
    private int _winXpx, _topPx;
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _refreshTimer;

    private bool _rebuildNeeded;
    private PillMode _mode;
    private WellnessAlert _alert;
    private Action _refreshPage;
    private double _scale = 1;
    private double _notchW, _notchH;
    private DateTime _openedAt;
    private double _autoSec;
    private bool _entered, _closing, _prevDown, _prevEsc, _dragging, _shown;
    private DateTime? _outsideSince;
    private int _pollTick;
    private int _gen;
    private RichMediaState _media = new();
    private bool _polling;

    private IslandExpandedWindow(Action<PillMode> onMode, Action onShown, Action onClosed) : base(SurfaceKind.Transparent, noActivate: true)
    {
        _onMode = onMode;
        _onShown = onShown;
        _onClosed = onClosed;
        Title = "OpenPixel Island";
        WrapContent = false;
        ToolWindow = true;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        System.Windows.Documents.TextElement.SetForeground(this, Brushes.White);

        _pageHost = new Grid { Margin = new Thickness(22, 0, 22, 0) };

        var dotsStrip = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < _dots.Length; i++)
        {
            int idx = i;
            var dot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(3, 0, 3, 0),
                Background = IslandUi.FrozenBrush(0x4A, 0xFF, 0xFF, 0xFF),
                Cursor = Cursors.Hand,
            };
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; SwitchTo((PillMode)idx, null); };
            // Bigger hit area than the visible dot.
            _dots[i] = dot;
            dotsStrip.Children.Add(new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 6, 0, 6), Child = dot });
        }

        _dotsStrip = dotsStrip;
        _body = new Grid { Width = ExpW, Height = ExpH, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });   // overwritten with the bar's height
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        Grid.SetRow(_pageHost, 1);
        Grid.SetRow(dotsStrip, 2);
        _body.Children.Add(_pageHost);
        _body.Children.Add(dotsStrip);
        // The gear sits in the dots row, at the right: it opens the in-island settings.
        var gear = RoundBtn(Glyph("", 11, Dim), 20, Brushes.Transparent, IslandUi.SubtleChipBg, () => SetSettings(true), "Configurações da Ilha");
        gear.HorizontalAlignment = HorizontalAlignment.Right;
        gear.VerticalAlignment = VerticalAlignment.Center;
        gear.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetRow(gear, 2);
        _gear = gear;
        _body.Children.Add(gear);

        _shape = new Border
        {
            Background = IslandUi.BarColourFill,   // the bar's colour, opaque enough to read over the desktop
            BorderBrush = IslandUi.RimBrush,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(13),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            AllowDrop = true,
            Child = _body,
        };
        _shape.MouseWheel += (_, e) =>
        {
            if (_inSettings) return;
            DynamicIslandView.ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
            int total = Enum.GetValues<PillMode>().Length;
            SwitchTo((PillMode)((((int)_mode + (e.Delta < 0 ? 1 : -1)) + total) % total), null);
            e.Handled = true;
        };
        _shape.PreviewDragEnter += OnDragOverShape;
        _shape.PreviewDragOver += OnDragOverShape;
        _shape.PreviewDrop += (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                IslandShelfService.Instance.AddFiles(paths);
                SwitchTo(PillMode.FileHub, null);
            }
        };

        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = IslandShape.MakeShoulder(true);
        var right = IslandShape.MakeShoulder(false);
        Grid.SetColumn(_shape, 1);
        Grid.SetColumn(right, 2);
        host.Children.Add(_shape);   // an island: it floats, no shoulders joining it to the bar
        host.Margin = new Thickness(0, 0, 0, 14);
        host.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.45, Color = Colors.Black };

        // Drag down anywhere on the open island = next column.
        Point? swipeFrom = null;
        _shape.PreviewMouseLeftButtonDown += (_, e) => swipeFrom = e.GetPosition(_shape);
        _shape.PreviewMouseLeftButtonUp += (_, _) => swipeFrom = null;
        _shape.PreviewMouseMove += (_, e) =>
        {
            if (swipeFrom is not Point from || _inSettings) return;
            if (e.LeftButton != MouseButtonState.Pressed) { swipeFrom = null; return; }
            var pos = e.GetPosition(_shape);
            if (pos.Y - from.Y < 28) return;
            swipeFrom = pos;
            DynamicIslandView.ManualLockUntil = DateTime.UtcNow.AddSeconds(30);
            int total = Enum.GetValues<PillMode>().Length;
            SwitchTo((PillMode)(((int)_mode + 1) % total), null);
            e.Handled = true;
        };
        Content = new Grid { Children = { host } };

        _poll = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Normal, OnPoll, Dispatcher);
        _poll.Stop();
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => { _refreshPage?.Invoke(); }, Dispatcher);
        _refreshTimer.Stop();

        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => FlushSave(), Dispatcher);
        _saveTimer.Stop();

        Closed += (_, _) =>
        {
            FlushSave();
            _poll.Stop();
            _refreshTimer.Stop();
            FocusTimerService.Instance.Tick -= OnFocusTick;
            IslandShelfService.Instance.Changed -= OnShelfChanged;
            SystemStatus.MediaChanged -= OnMediaChanged;
            if (ReferenceEquals(_current, this)) _current = null;
        };
    }

    private void OnDragOverShape(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    // ---- Open / close ----

    private void Begin(int left, int top, int wPx, int hPx, PillMode mode, WellnessAlert alert, double autoSec)
    {
        var center = new System.Drawing.Point(left + wPx / 2, top + hPx / 2);
        var screen = Forms.Screen.FromPoint(center);
        double s = Win32.GetScaleForScreen(screen);
        if (s <= 0) s = 1;
        _scale = s;
        _notchW = wPx / s;
        _notchH = hPx / s;
        _autoSec = autoSec;
        _openedAt = DateTime.UtcNow;
        _mode = mode;
        _alert = alert;

        _body.RowDefinitions[0].Height = new GridLength(Math.Max(22, _notchH));
        _shape.Width = _notchW;
        _shape.Height = _notchH;
        BottomRadius = DynamicIslandView.PillRadius;

        double winW = SettingsW + 2 * SlackX + 40;
        double winH = ExpH + SlackY + 30;
        int winWpx = (int)Math.Ceiling(winW * s);
        int winHpx = (int)Math.Ceiling(winH * s);
        int x = left + wPx / 2 - winWpx / 2;
        var area = screen.Bounds;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - winWpx));
        Width = winW;
        Height = winH;
        Left = x / s;
        Top = top / s;

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _winXpx = x;
        _topPx = top;
        PlacePx(x, top, winWpx, winHpx);
        BuildPage(animate: false);
        UpdateDots();

        FocusTimerService.Instance.Tick += OnFocusTick;
        IslandShelfService.Instance.Changed += OnShelfChanged;
        SystemStatus.MediaChanged += OnMediaChanged;

        ContentRendered += OnFirstRender;
        Show();
        PlacePx(x, top, winWpx, winHpx);
        RaiseTop();
    }

    private void OnFirstRender(object sender, EventArgs e)
    {
        ContentRendered -= OnFirstRender;
        if (_shown) return;
        _shown = true;
        _onShown?.Invoke();   // the compact notch underneath may go now: this window shows the very same shape
        Grow();
        _poll.Start();
        _refreshTimer.Start();
        _ = PollMediaAsync();
    }

    private void Grow()
    {
        var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 };
        var smooth = new CubicEase { EasingMode = EasingMode.EaseOut };
        _shape.BeginAnimation(WidthProperty, new DoubleAnimation(_notchW, ExpW, TimeSpan.FromMilliseconds(340)) { EasingFunction = smooth });
        _shape.BeginAnimation(HeightProperty, new DoubleAnimation(_notchH, ExpH, TimeSpan.FromMilliseconds(380)) { EasingFunction = back });
        BeginAnimation(BottomRadiusProperty, new DoubleAnimation(DynamicIslandView.PillRadius, ExpRadius, TimeSpan.FromMilliseconds(340)) { EasingFunction = smooth });
        _body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { BeginTime = TimeSpan.FromMilliseconds(130) });
    }

    public void Collapse()
    {
        if (_closing || !IsVisible) return;
        _closing = true;
        _poll.Stop();
        _refreshTimer.Stop();

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        _body.BeginAnimation(OpacityProperty, new DoubleAnimation(_body.Opacity, 0, TimeSpan.FromMilliseconds(110)));
        var wAnim = new DoubleAnimation(_shape.ActualWidth, _notchW, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(60), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        wAnim.Completed += (_, _) =>
        {
            try { _onClosed?.Invoke(); } catch { }
            try { Close(); } catch { }
        };
        _shape.BeginAnimation(WidthProperty, wAnim);
        _shape.BeginAnimation(HeightProperty, new DoubleAnimation(_shape.ActualHeight, _notchH, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(60), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        BeginAnimation(BottomRadiusProperty, new DoubleAnimation(BottomRadius, DynamicIslandView.PillRadius, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(60), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
    }

    private void ExtendAuto(double sec)
    {
        _autoSec = sec;
        _openedAt = DateTime.UtcNow;
        _entered = false;
        _outsideSince = null;
    }

    private void RaiseTop()
    {
        if (!IsVisible) return;
        var h = Handle;
        if (h != IntPtr.Zero)
            Win32.SetWindowPos(h, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private bool CursorInside()
    {
        if (!Win32.GetCursorPos(out var p)) return true;
        var tl = _shape.PointToScreen(new Point(0, 0));
        double w = _shape.ActualWidth * _scale, h = _shape.ActualHeight * _scale;
        return p.X >= tl.X - 3 && p.X <= tl.X + w + 3 && p.Y >= tl.Y - 3 && p.Y <= tl.Y + h + 3;
    }

    private void OnPoll(object sender, EventArgs e)
    {
        if (_closing) return;
        _pollTick++;
        if (_pollTick % 6 == 0) RaiseTop();

        bool inside = CursorInside();
        bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
        bool esc = (GetAsyncKeyState(0x1B) & 0x8000) != 0;

        if (down && !_prevDown && !inside && !_dragging) { _prevDown = down; Collapse(); return; }
        if (esc && !_prevEsc) { _prevEsc = esc; Collapse(); return; }
        _prevDown = down;
        _prevEsc = esc;

        if (inside)
        {
            _entered = true;
            _outsideSince = null;
            return;
        }
        if (_dragging || down) return;

        if (_entered)
        {
            _outsideSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - _outsideSince.Value).TotalSeconds >= LeaveDelaySec) Collapse();
        }
        else if (_autoSec > 0 && (DateTime.UtcNow - _openedAt).TotalSeconds >= _autoSec)
        {
            Collapse();
        }
    }

    // ---- Modes ----

    private void SwitchTo(PillMode mode, WellnessAlert alert)
    {
        if (_inSettings) SetSettings(false, rebuild: false);
        bool same = mode == _mode && alert == null && !_rebuildNeeded;
        _rebuildNeeded = false;
        _mode = mode;
        if (alert != null) _alert = alert;
        else if (mode != PillMode.Wellness) _alert = null;
        _onMode?.Invoke(mode);
        UpdateDots();
        if (!same || alert != null) BuildPage(animate: true);
    }

    private void UpdateDots()
    {
        for (int i = 0; i < _dots.Length; i++)
        {
            bool active = i == (int)_mode;
            _dots[i].Width = active ? 16 : 6;
            _dots[i].Background = active ? Brushes.White : IslandUi.FrozenBrush(0x4A, 0xFF, 0xFF, 0xFF);
        }
    }

    private void BuildPage(bool animate)
    {
        _refreshPage = null;
        _pageHost.Children.Clear();
        UIElement page = _inSettings ? BuildSettings() : _mode switch
        {
            PillMode.Music => BuildMusic(),
            PillMode.Pomodoro => BuildTimer(),
            PillMode.Wellness => BuildWellness(),
            _ => BuildFiles(),
        };
        _pageHost.Children.Add(page);
        _refreshPage?.Invoke();

        if (animate)
        {
            var tt = new TranslateTransform();
            page.RenderTransform = tt;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        }
    }

    // ---- Settings (in-island) ----

    private static AppSettings Cfg => SettingsStore.Current;

    private void QueueSave() { _saveTimer.Stop(); _saveTimer.Start(); }

    private void FlushSave()
    {
        if (!_saveTimer.IsEnabled) return;
        _saveTimer.Stop();
        SettingsStore.Save();
    }

    /// <summary>Opens / closes the settings view inside the island, growing or shrinking the card (and the window around it) to fit.</summary>
    private void SetSettings(bool on, bool rebuild = true)
    {
        if (_inSettings == on) return;
        _inSettings = on;
        if (!on) FlushSave();
        _dotsStrip.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        _gear.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        double w = on ? SettingsW : ExpW, h = on ? SettingsH : ExpH;
        if (on) ResizeWindow(SettingsH);
        var smooth = new CubicEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(260);
        foreach (FrameworkElement el in new FrameworkElement[] { _shape, _body })
        {
            double fw = el.ActualWidth > 0 ? el.ActualWidth : (on ? ExpW : SettingsW);
            double fh = el.ActualHeight > 0 ? el.ActualHeight : (on ? ExpH : SettingsH);
            el.BeginAnimation(WidthProperty, new DoubleAnimation(fw, w, d) { EasingFunction = smooth });
            el.BeginAnimation(HeightProperty, new DoubleAnimation(fh, h, d) { EasingFunction = smooth });
        }
        if (!on)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
            t.Tick += (_, _) => { t.Stop(); if (!_inSettings && !_closing) ResizeWindow(ExpH); };
            t.Start();
        }
        if (rebuild) BuildPage(animate: true); else _rebuildNeeded = true;
    }

    private void ResizeWindow(double shapeH)
    {
        double winH = shapeH + SlackY + 30;
        int hpx = (int)Math.Ceiling(winH * _scale);
        int wpx = (int)Math.Ceiling((SettingsW + 2 * SlackX + 40) * _scale);
        Height = winH;
        PlacePx(_winXpx, _topPx, wpx, hpx);
    }

    private static readonly Brush StepBg = IslandUi.FrozenBrush(0x26, 0xFF, 0xFF, 0xFF);

    private static Border StepBtn(string text, Action click)
    {
        var tb = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) };
        var b = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = tb };
        b.MouseEnter += (_, _) => b.Background = IslandUi.SubtleChipHoverBg;
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    /// <summary>Compact "– value +" stepper. <paramref name="offText"/> is shown instead of the number at 0 when given.</summary>
    private FrameworkElement Stepper(Func<int> get, Action<int> set, int min, int max, int step, string unit, string offText = null)
    {
        var val = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Width = 46, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        void Refresh() { int v = get(); val.Text = v == 0 && offText != null ? offText : (unit.Length > 0 ? $"{v} {unit}" : v.ToString()); val.Foreground = v == 0 && offText != null ? Faint : Brushes.White; }
        void Bump(int dir) { int v = Math.Clamp(get() + dir * step, min, max); if (v == get()) return; set(v); Refresh(); QueueSave(); }
        Refresh();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(StepBtn("\u2013", () => Bump(-1)));
        row.Children.Add(val);
        row.Children.Add(StepBtn("+", () => Bump(1)));
        return new Border { Background = StepBg, CornerRadius = new CornerRadius(9), Padding = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Child = row };
    }

    private FrameworkElement Switch(Func<bool> get, Action<bool> set)
    {
        var knob = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        var host = new Border { Width = 30, Height = 18, CornerRadius = new CornerRadius(9), Cursor = Cursors.Hand, Child = knob, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        void Refresh() { bool on = get(); host.Background = on ? IslandUi.CyanAccent : IslandUi.FrozenBrush(0x38, 0xFF, 0xFF, 0xFF); knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left; knob.Margin = new Thickness(3, 0, 3, 0); }
        Refresh();
        host.MouseLeftButtonUp += (_, e) => { e.Handled = true; set(!get()); Refresh(); QueueSave(); };
        return host;
    }

    private static Grid SettingRow(string label, FrameworkElement control, FrameworkElement extra = null)
    {
        var g = new Grid { Height = 27 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var t = Txt(label, 11.5, FontWeights.Normal, Dim);
        t.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(t);
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        if (extra != null) { extra.Margin = new Thickness(6, 0, 0, 0); Grid.SetColumn(extra, 2); g.Children.Add(extra); }
        return g;
    }

    private static TextBlock Kicker(string text, double top = 0)
    {
        var t = Txt(text, 10, FontWeights.SemiBold, Faint);
        t.Margin = new Thickness(0, top, 0, 3);
        return t;
    }

    private UIElement BuildSettings()
    {
        var back = RoundBtn(Glyph("\uE72B", 11, Brushes.White), 24, IslandUi.SubtleChipBg, IslandUi.SubtleChipHoverBg, () => SetSettings(false), "Voltar");
        var title = Txt("Configurações da Ilha", 13.5, FontWeights.SemiBold, Brushes.White);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = new Thickness(10, 0, 0, 0);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(back);
        header.Children.Add(title);

        // Left: focus timer + music
        var left = new StackPanel();
        left.Children.Add(Kicker("TEMPORIZADOR DE FOCO"));
        void Focus(string label, Func<int> get, Action<int> set, int min, int max, int step, string unit)
            => left.Children.Add(SettingRow(label, Stepper(get, v => { set(v); FocusTimerService.Instance.ApplySettings(); }, min, max, step, unit)));
        Focus("Foco", () => Cfg.PomodoroFocusMinutes, v => Cfg.PomodoroFocusMinutes = v, 1, 180, 5, "min");
        Focus("Pausa curta", () => Cfg.PomodoroShortBreakMinutes, v => Cfg.PomodoroShortBreakMinutes = v, 1, 60, 1, "min");
        Focus("Pausa longa", () => Cfg.PomodoroLongBreakMinutes, v => Cfg.PomodoroLongBreakMinutes = v, 1, 90, 5, "min");
        Focus("Sessões até a longa", () => Cfg.PomodoroSessionsBeforeLong, v => Cfg.PomodoroSessionsBeforeLong = v, 1, 12, 1, "");
        left.Children.Add(Kicker("MÚSICA", 8));
        left.Children.Add(SettingRow("Letras na barra", Switch(() => Cfg.OpenPixelLyricsEnabled, v => Cfg.OpenPixelLyricsEnabled = v)));
        left.Children.Add(SettingRow("Cor do álbum no fundo", Switch(() => Cfg.OpenPixelAlbumBackdrop, v => Cfg.OpenPixelAlbumBackdrop = v)));

        // Right: wellness reminders
        var right = new StackPanel();
        right.Children.Add(Kicker("LEMBRETES DE BEM-ESTAR"));
        var list = new StackPanel();
        void Rem(string label, string id, Func<int> get, Action<int> set)
        {
            var test = IslandUi.MakeCardActionPill("Testar", false, () => { FlushSave(); WellnessReminderService.Instance.TriggerNow(id); });
            test.Padding = new Thickness(8, 3, 8, 3);
            test.VerticalAlignment = VerticalAlignment.Center;
            ((TextBlock)test.Child).FontSize = 10.5;
            list.Children.Add(SettingRow(label, Stepper(get, set, 0, 180, 5, "min", "Desl."), test));
        }
        Rem("Água", "water", () => Cfg.WellnessWaterMinutes, v => Cfg.WellnessWaterMinutes = v);
        Rem("Postura", "posture", () => Cfg.WellnessPostureMinutes, v => Cfg.WellnessPostureMinutes = v);
        Rem("Olhos", "eyes", () => Cfg.WellnessEyesMinutes, v => Cfg.WellnessEyesMinutes = v);
        Rem("Alongar", "stretch", () => Cfg.WellnessStretchMinutes, v => Cfg.WellnessStretchMinutes = v);
        void Dim_() => list.Opacity = Cfg.WellnessRemindersEnabled ? 1 : 0.4;
        right.Children.Add(SettingRow("Lembretes ativos", Switch(() => Cfg.WellnessRemindersEnabled, v => { Cfg.WellnessRemindersEnabled = v; Dim_(); })));
        Dim_();
        right.Children.Add(list);
        right.Children.Add(Kicker("POSIÇÃO", 8));
        right.Children.Add(SettingRow("Ilha à direita da barra", Switch(() => Cfg.IslandOnRight, v => Cfg.IslandOnRight = v)));

        var cols = new Grid();
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.Children.Add(left);
        Grid.SetColumn(right, 2);
        cols.Children.Add(right);

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
        page.Children.Add(header);
        page.Children.Add(cols);
        return page;
    }

    // ---- UI helpers ----

    private static readonly Brush Dim = IslandUi.FrozenBrush(0xB4, 0xFF, 0xFF, 0xFF);
    private static readonly Brush Faint = IslandUi.FrozenBrush(0x80, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TrackBrush = IslandUi.FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);

    private static TextBlock Txt(string t, double size, FontWeight w, Brush fg) => new()
    {
        Text = t,
        FontSize = size,
        FontWeight = w,
        Foreground = fg,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static TextBlock Glyph(string g, double size, Brush fg)
    {
        var tb = new TextBlock { Text = g, FontSize = size, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        return tb;
    }

    private static Border RoundBtn(TextBlock glyph, double size, Brush bg, Brush hover, Action click, string tip = null)
    {
        var b = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = bg,
            Cursor = Cursors.Hand,
            Child = glyph,
            ToolTip = tip,
        };
        b.MouseEnter += (_, _) => b.Background = hover;
        b.MouseLeave += (_, _) => b.Background = bg;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private static string Fmt(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return $"{(int)t.TotalMinutes}:{t.Seconds:D2}";
    }

    // ---- Music ----

    private UIElement BuildMusic()
    {
        var note = Glyph("", 22, Dim);
        var art = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(art, BitmapScalingMode.HighQuality);
        var artBox = new Border
        {
            Width = 62,
            Height = 62,
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = IslandUi.SubtleChipBg,
            Child = new Grid { Children = { note, art } },
        };

        var title = Txt("OpenPixel · Pronto", 16, FontWeights.SemiBold, Brushes.White);
        var artist = Txt("Nenhuma mídia em reprodução", 12.5, FontWeights.Normal, Dim);
        artist.Margin = new Thickness(0, 2, 0, 0);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        texts.Children.Add(title);
        texts.Children.Add(artist);

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.Children.Add(artBox);
        Grid.SetColumn(texts, 1);
        top.Children.Add(texts);

        var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        var track = new Grid { Height = 4, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = TrackBrush });
        track.Children.Add(fill);
        var trackHit = new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 6, 0, 6), Child = track };
        trackHit.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            if (!_media.HasSession || !_media.CanSeek || _media.Duration <= TimeSpan.Zero) return;
            double f = Math.Clamp(e.GetPosition(track).X / Math.Max(1, track.ActualWidth), 0, 1);
            try { await OpenPixelMediaService.Instance.SeekAsync(TimeSpan.FromSeconds(_media.Duration.TotalSeconds * f)); } catch { }
            _ = PollMediaAsync();
        };
        var elapsed = Txt("0:00", 10.5, FontWeights.Normal, Faint);
        var remain = Txt("0:00", 10.5, FontWeights.Normal, Faint);
        elapsed.Margin = new Thickness(0, 0, 8, 0);
        remain.Margin = new Thickness(8, 0, 0, 0);
        var prog = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        prog.Children.Add(elapsed);
        Grid.SetColumn(trackHit, 1);
        prog.Children.Add(trackHit);
        Grid.SetColumn(remain, 2);
        prog.Children.Add(remain);

        var ppGlyph = Glyph("", 16, IslandUi.FrozenBrush(0xFF, 0x10, 0x10, 0x12));
        var prev = RoundBtn(Glyph("", 14, Brushes.White), 34, Brushes.Transparent, IslandUi.SubtleChipBg, () => { _ = OpenPixelMediaService.Instance.PreviousAsync(); DelayedPoll(); }, "Anterior");
        var play = RoundBtn(ppGlyph, 40, Brushes.White, IslandUi.FrozenBrush(0xFF, 0xE0, 0xE0, 0xE0), () => { _ = OpenPixelMediaService.Instance.PlayPauseAsync(); DelayedPoll(); }, "Reproduzir / pausar");
        var next = RoundBtn(Glyph("", 14, Brushes.White), 34, Brushes.Transparent, IslandUi.SubtleChipBg, () => { _ = OpenPixelMediaService.Instance.NextAsync(); DelayedPoll(); }, "Próxima");
        play.Margin = new Thickness(14, 0, 14, 0);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        controls.Children.Add(prev);
        controls.Children.Add(play);
        controls.Children.Add(next);

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(top);
        page.Children.Add(prog);
        page.Children.Add(controls);

        _refreshPage = () =>
        {
            var m = _media;
            if (!m.HasSession)
            {
                title.Text = "OpenPixel · Pronto";
                artist.Text = "Nenhuma mídia em reprodução";
                art.Source = null;
                note.Visibility = Visibility.Visible;
                ppGlyph.Text = "";
                fill.Width = 0;
                elapsed.Text = remain.Text = "0:00";
                return;
            }
            title.Text = string.IsNullOrWhiteSpace(m.Title) ? "Mídia" : m.Title;
            artist.Text = string.IsNullOrWhiteSpace(m.Artist) ? m.SourceAppName : m.Artist;
            art.Source = m.AlbumArt;
            note.Visibility = m.AlbumArt == null ? Visibility.Visible : Visibility.Collapsed;
            ppGlyph.Text = m.IsPlaying ? "" : "";
            var pos = m.Position;
            if (m.IsPlaying && m.TimelineUpdatedAt > DateTimeOffset.MinValue)
            {
                var age = DateTimeOffset.UtcNow - m.TimelineUpdatedAt;
                if (age > TimeSpan.Zero && age < TimeSpan.FromHours(6)) pos += age;
            }
            if (m.Duration > TimeSpan.Zero && pos > m.Duration) pos = m.Duration;
            elapsed.Text = Fmt(pos);
            remain.Text = m.Duration > TimeSpan.Zero ? "-" + Fmt(m.Duration - pos) : "--:--";
            double f = m.Duration > TimeSpan.Zero ? Math.Clamp(pos.TotalSeconds / m.Duration.TotalSeconds, 0, 1) : 0;
            fill.Width = Math.Max(0, track.ActualWidth * f);
        };
        return page;
    }

    private void DelayedPoll()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        t.Tick += (_, _) => { t.Stop(); _ = PollMediaAsync(); };
        t.Start();
    }

    private void OnMediaChanged() => Dispatcher.BeginInvoke(() => { if (!_closing) _ = PollMediaAsync(); });

    private async Task PollMediaAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var st = await OpenPixelMediaService.Instance.GetStateAsync();
            _media = st ?? new RichMediaState();
            if (_mode == PillMode.Music && !_closing) _refreshPage?.Invoke();
        }
        catch { }
        finally { _polling = false; }
    }

    // ---- Timer ----

    private void OnFocusTick() { if (_mode == PillMode.Pomodoro && !_closing) _refreshPage?.Invoke(); }

    private UIElement BuildTimer()
    {
        var clock = Txt("25:00", 50, FontWeights.SemiBold, Brushes.White);
        clock.HorizontalAlignment = HorizontalAlignment.Center;
        clock.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        var status = Txt("Pronto", 12, FontWeights.Normal, Dim);
        status.HorizontalAlignment = HorizontalAlignment.Center;

        var fill = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = IslandUi.CoralAccent, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        var track = new Grid { Height = 3, Margin = new Thickness(40, 8, 40, 0) };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(1.5), Background = TrackBrush });
        track.Children.Add(fill);

        var toggle = IslandUi.MakeCardActionPill("Iniciar", true, () =>
        {
            var svc = FocusTimerService.Instance;
            if (svc.IsRunning) svc.Pause();
            else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total) svc.Resume();
            else svc.Start(svc.Total);
        });
        toggle.Padding = new Thickness(22, 6, 22, 6);
        var reset = IslandUi.MakeCardActionPill("Reiniciar", false, () => FocusTimerService.Instance.Reset(FocusTimerService.Instance.Total));
        reset.Padding = new Thickness(16, 6, 16, 6);
        reset.Margin = new Thickness(0, 0, 10, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(reset);
        buttons.Children.Add(toggle);

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(clock);
        page.Children.Add(status);
        page.Children.Add(track);
        page.Children.Add(buttons);

        _refreshPage = () =>
        {
            var svc = FocusTimerService.Instance;
            clock.Text = $"{(int)svc.Remaining.TotalMinutes:D2}:{svc.Remaining.Seconds:D2}";
            string label;
            if (svc.IsRunning) label = "Focus";
            else if (svc.Remaining > TimeSpan.Zero && svc.Remaining < svc.Total) label = "Pausado";
            else label = "Pronto";
            status.Text = label;
            if (toggle.Child is TextBlock tb) tb.Text = svc.IsRunning ? "Pausar" : (label == "Pausado" ? "Continuar" : "Iniciar");
            double f = svc.Total > TimeSpan.Zero ? 1 - svc.Remaining.TotalSeconds / svc.Total.TotalSeconds : 0;
            fill.Width = Math.Max(0, track.ActualWidth * Math.Clamp(f, 0, 1));
        };
        return page;
    }

    // ---- Wellness ----

    private UIElement BuildWellness()
    {
        var circle = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(23), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Top };
        var glyph = Glyph("", 20, IslandUi.CyanAccent);
        circle.Child = glyph;

        var kicker = Txt("", 10.5, FontWeights.SemiBold, Faint);
        var title = Txt("", 16, FontWeights.SemiBold, Brushes.White);
        var sub = new TextBlock { FontSize = 12, Foreground = Dim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), MaxHeight = 34, TextTrimming = TextTrimming.CharacterEllipsis };
        var texts = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(kicker);
        texts.Children.Add(title);
        texts.Children.Add(sub);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(circle);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        string currentId = null;
        var done = IslandUi.MakeCardActionPill("Feito ✓", true, () =>
        {
            if (currentId != null) WellnessReminderService.Instance.MarkDone(currentId);
            _alert = null;
            _refreshPage?.Invoke();
            if (_autoSec > 0) Collapse();
        });
        var snooze = IslandUi.MakeCardActionPill("Adiar 10m", false, () =>
        {
            if (currentId != null) WellnessReminderService.Instance.Snooze(currentId, 10);
            _alert = null;
            _refreshPage?.Invoke();
            if (_autoSec > 0) Collapse();
        });
        snooze.Margin = new Thickness(8, 0, 0, 0);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(done);
        actions.Children.Add(snooze);

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(row);
        page.Children.Add(actions);

        _refreshPage = () =>
        {
            WellnessAlert a = _alert;
            string kick;
            if (a != null) kick = "LEMBRETE AGORA";
            else
            {
                var (next, remaining) = WellnessReminderService.Instance.GetNextUpcoming();
                a = next;
                kick = next == null ? "" : remaining.TotalMinutes >= 1
                    ? $"PRÓXIMO LEMBRETE · EM {(int)Math.Ceiling(remaining.TotalMinutes)} MIN"
                    : $"PRÓXIMO LEMBRETE · EM {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))} S";
            }
            if (a == null)
            {
                currentId = null;
                kicker.Text = "";
                title.Text = "Bem-estar pausado";
                sub.Text = "Ative os lembretes nas configurações do OpenPixel.";
                actions.Visibility = Visibility.Collapsed;
                return;
            }
            currentId = a.Id;
            var c = a.AccentColor;
            circle.Background = IslandUi.FrozenBrush(0x2E, c.R, c.G, c.B);
            circle.BorderBrush = IslandUi.FrozenBrush(0x66, c.R, c.G, c.B);
            glyph.Text = a.Glyph;
            glyph.Foreground = IslandUi.FrozenBrush(0xFF, c.R, c.G, c.B);
            kicker.Text = kick;
            title.Text = a.Title;
            sub.Text = a.Subtitle;
            actions.Visibility = Visibility.Visible;
        };
        return page;
    }

    // ---- Files ----

    private void OnShelfChanged() => Dispatcher.BeginInvoke(() => { if (_mode == PillMode.FileHub && !_closing) BuildPage(animate: false); });

    private UIElement BuildFiles()
    {
        var items = IslandShelfService.Instance.Items;
        var icon = Glyph("", 14, IslandUi.CyanAccent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        var header = Txt(items.Count > 0 ? $"{items.Count} arquivo(s) na Ilha · arraste para fora" : "Ilha de arquivos", 13, FontWeights.SemiBold, Brushes.White);
        header.VerticalAlignment = VerticalAlignment.Center;
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(icon);
        left.Children.Add(header);

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(left);
        if (items.Count > 0)
        {
            var clear = IslandUi.MakeCardActionPill("Limpar", false, () => IslandShelfService.Instance.Clear());
            clear.Padding = new Thickness(10, 3, 10, 3);
            Grid.SetColumn(clear, 1);
            head.Children.Add(clear);
        }

        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (items.Count == 0)
        {
            chips.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = IslandUi.FrozenBrush(0x38, 0x38, 0xBD, 0xF8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Background = IslandUi.FrozenBrush(0x14, 0x38, 0xBD, 0xF8),
                Child = Txt("Solte arquivos ou pastas na Ilha para guardar", 12, FontWeights.Normal, IslandUi.FrozenBrush(0xCC, 0xFF, 0xFF, 0xFF)),
            });
        }
        else
        {
            foreach (string p in items) chips.Children.Add(MakeChip(p));
        }

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 12, 0, 0),
            Content = chips,
        };
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if (chips.ActualWidth <= scroll.ViewportWidth) return;   // nothing to scroll: the wheel switches mode
            scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
            e.Handled = true;
        };

        var page = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        page.Children.Add(head);
        page.Children.Add(scroll);
        return page;
    }

    private Border MakeChip(string path)
    {
        string name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(name)) name = path;

        var icon = new Image { Width = 28, Height = 28, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        _ = IslandUi.LoadChipIconAsync(icon, path);
        var label = new TextBlock
        {
            Text = name,
            FontSize = 10.5,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 72,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var removeTb = new TextBlock
        {
            Text = "×",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = Faint,
            Padding = new Thickness(4, 0, 4, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Cursor = Cursors.Hand,
        };
        removeTb.MouseEnter += (_, _) => removeTb.Foreground = Brushes.White;
        removeTb.MouseLeave += (_, _) => removeTb.Foreground = Faint;
        removeTb.MouseLeftButtonUp += (_, e) => { e.Handled = true; IslandShelfService.Instance.RemoveFile(path); };

        var col = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        col.Children.Add(icon);
        col.Children.Add(label);

        var chip = new Border
        {
            Width = 86,
            CornerRadius = new CornerRadius(12),
            Background = IslandUi.SubtleChipBg,
            Padding = new Thickness(6, 4, 6, 8),
            Margin = new Thickness(0, 0, 8, 0),
            Cursor = Cursors.SizeAll,
            ToolTip = path,
            Child = new Grid { Children = { col, removeTb } },
        };
        chip.MouseEnter += (_, _) => chip.Background = IslandUi.SubtleChipHoverBg;
        chip.MouseLeave += (_, _) => chip.Background = IslandUi.SubtleChipBg;

        Point? dragStart = null;
        chip.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (IslandUi.IsDescendantOrSelf(e.OriginalSource as DependencyObject, removeTb)) return;
            dragStart = e.GetPosition(chip);
        };
        chip.PreviewMouseMove += (_, e) =>
        {
            if (dragStart == null || e.LeftButton != MouseButtonState.Pressed) return;
            var pt = e.GetPosition(chip);
            if (Math.Abs(pt.X - dragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pt.Y - dragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            dragStart = null;
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            _dragging = true;
            chip.Opacity = 0.5;
            try { DragDrop.DoDragDrop(chip, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy | DragDropEffects.Move); }
            catch { }
            finally { _dragging = false; chip.Opacity = 1; }
        };
        chip.PreviewMouseLeftButtonUp += (_, _) => dragStart = null;
        return chip;
    }
}
