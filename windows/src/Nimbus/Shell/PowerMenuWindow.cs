using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Nimbus.AllApps;
using Nimbus.Core;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.Shell;

public enum PowerAction { Sleep, Restart, ShutDown, LogOut, Lock }

/// <summary>
/// A full-screen power menu, like KDE's: the wallpaper blurred as in All Apps, with Sleep, Restart, Shut Down, Log Out and Lock in
/// the middle. Opened from a menu entry, that action counts down (30 seconds for Restart and Shut Down, 10 for the rest) and then happens by itself (click it again to go right away).
/// </summary>
public sealed class PowerMenuWindow : OverlayWindow
{
    private const int ShortCountdown = 10, LongCountdown = 30;

    private readonly Grid _backdrop = new() { IsHitTestVisible = false };
    private readonly Grid _content = new();
    private readonly TextBlock _status = new() { FontSize = 18, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 34, 0, 0), MinHeight = 26 };
    private readonly Dictionary<PowerAction, Border> _circles = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PowerAction? _pending;
    private int _left;
    private bool _closing;

    public PowerMenuWindow() : base(SurfaceKind.Fullscreen, noActivate: false)
    {
        Title = "Nimbus Power";
        Content = BuildUi();
        _timer.Tick += (_, _) => Tick();
        Deactivated += (_, _) => { if (IsVisible && !_closing) CloseMenu(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { if (_pending != null) Cancel(); else CloseMenu(); e.Handled = true; }
            else if (e.Key is Key.Enter or Key.Return && _pending is PowerAction a) { Run(a); e.Handled = true; }
        };
    }

    private static readonly (PowerAction Action, string Label, string Glyph)[] Buttons =
    {
        (PowerAction.Sleep, "Sleep", ""),
        (PowerAction.Restart, "Restart", ""),
        (PowerAction.ShutDown, "Shut Down", ""),
        (PowerAction.LogOut, "Log Out", null),
        (PowerAction.Lock, "Lock Screen", ""),
    };

    private UIElement BuildUi()
    {
        var root = new Grid { Background = Brushes.Transparent };
        root.MouseLeftButtonUp += (_, e) => { if (!e.Handled) CloseMenu(); };
        root.Children.Add(_backdrop);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (action, label, glyph) in Buttons) row.Children.Add(MakeButton(action, label, glyph));

        var cancel = new Border
        {
            CornerRadius = new CornerRadius(17), Padding = new Thickness(26, 8, 26, 9), Margin = new Thickness(0, 26, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), Cursor = Cursors.Hand,
            Child = new TextBlock { Text = "Cancel", FontSize = 14, Foreground = Brushes.White },
        };
        cancel.MouseEnter += (_, _) => cancel.Background = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF));
        cancel.MouseLeave += (_, _) => cancel.Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        cancel.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (_pending != null) Cancel(); else CloseMenu(); };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(row);
        stack.Children.Add(_status);
        stack.Children.Add(cancel);
        _content.Children.Add(stack);
        root.Children.Add(_content);
        return root;
    }

    private UIElement MakeButton(PowerAction action, string label, string glyph)
    {
        UIElement icon;
        if (glyph != null)
        {
            var t = new TextBlock { Text = glyph, FontSize = 34, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            icon = t;
        }
        else
        {
            // a door with an arrow going out
            icon = new Path
            {
                Data = Geometry.Parse("M4,2 H13 V4 H6 V20 H13 V22 H4 Z M14,7 L21,12 L14,17 V13.5 H8 V10.5 H14 Z"),
                Fill = Brushes.White, Stretch = Stretch.Uniform, Width = 30, Height = 30,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var circle = new Border
        {
            Width = 92, Height = 92, CornerRadius = new CornerRadius(46), Child = icon,
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
        };
        _circles[action] = circle;

        var text = new TextBlock { Text = label, FontSize = 14, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        var column = new StackPanel { Margin = new Thickness(18, 0, 18, 0), Cursor = Cursors.Hand };
        column.Children.Add(circle);
        column.Children.Add(text);
        var host = new Border { Background = Brushes.Transparent, Child = column };

        host.MouseEnter += (_, _) => { if (_pending != action) circle.Background = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)); };
        host.MouseLeave += (_, _) => Highlight();
        host.MouseLeftButtonUp += (_, e) => { e.Handled = true; Choose(action); };
        return host;
    }

    private void Highlight()
    {
        foreach (var (action, circle) in _circles)
        {
            bool on = _pending == action;
            circle.Background = new SolidColorBrush(Color.FromArgb(on ? (byte)0x66 : (byte)0x26, 0xFF, 0xFF, 0xFF));
            circle.BorderBrush = new SolidColorBrush(Color.FromArgb(on ? (byte)0xB0 : (byte)0x30, 0xFF, 0xFF, 0xFF));
        }
    }

    // ===================== choosing =====================
    private void Choose(PowerAction action, bool countDown = false)
    {
        if (_pending == action || (!countDown && action is PowerAction.Sleep or PowerAction.Lock)) { Run(action); return; }
        _pending = action;
        _left = action is PowerAction.Restart or PowerAction.ShutDown ? LongCountdown : ShortCountdown;
        Highlight();
        ShowStatus();
        _timer.Start();
    }

    private void Cancel()
    {
        _timer.Stop();
        _pending = null;
        _status.Text = "";
        Highlight();
    }

    private void Tick()
    {
        if (_pending is not PowerAction action) { _timer.Stop(); return; }
        if (--_left <= 0) { Run(action); return; }
        ShowStatus();
    }

    private void ShowStatus()
    {
        string pattern = _pending switch
        {
            PowerAction.Restart => "Restarting in {0} seconds",
            PowerAction.ShutDown => "Shutting down in {0} seconds",
            PowerAction.LogOut => "Logging out in {0} seconds",
            PowerAction.Sleep => "Going to sleep in {0} seconds",
            PowerAction.Lock => "Locking in {0} seconds",
            _ => "",
        };
        _status.Text = pattern.Length == 0 ? "" : Loc.F(pattern, _left);
    }

    private void Run(PowerAction action)
    {
        _timer.Stop();
        _pending = null;
        CloseMenu(then: () =>
        {
            switch (action)
            {
                case PowerAction.Sleep: Launch.Sleep(); break;
                case PowerAction.Lock: Launch.Lock(); break;
                case PowerAction.Restart: Launch.RestartNow(); break;
                case PowerAction.ShutDown: Launch.ShutDownNow(); break;
                case PowerAction.LogOut: Launch.LogOutNow(); break;
            }
        });
    }

    // ===================== show / hide =====================
    public void Open(PowerAction? preselect)
    {
        Win32.GetCursorPos(out var p);
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
        double s = Win32.GetScaleForScreen(screen);
        var b = screen.Bounds;
        Width = b.Width / s;
        Height = b.Height / s;
        BuildBackdrop(b.Width / s, b.Height / s);

        _closing = false;
        _content.Opacity = 0;
        _backdrop.Opacity = 0;
        Show();
        PlacePx(b.Left, b.Top, b.Width, b.Height);
        Activate();
        Win32.ActivateWindow(Handle);
        Focus();

        var ease = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
        _backdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        _content.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (preselect is PowerAction a) Choose(a, countDown: true);
    }

    /// <summary>The wallpaper, blurred and a little darker, exactly as behind All Apps. Without a wallpaper, the window's own glass shows.</summary>
    private void BuildBackdrop(double w, double h)
    {
        _backdrop.Children.Clear();
        string path = AllAppsWindow.WallpaperPath();
        if (path == null) return;
        try
        {
            _backdrop.Children.Add(new Image { Source = AllAppsWindow.RenderBlurred(path, w / h), Stretch = Stretch.Fill });
            _backdrop.Children.Add(new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(0x48, 0, 0, 0)) });
        }
        catch { _backdrop.Children.Clear(); }
    }

    private void CloseMenu(Action then = null)
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150));
        fade.Completed += (_, _) => { Close(); then?.Invoke(); };
        _content.BeginAnimation(OpacityProperty, fade);
        _backdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150)));
    }
}
