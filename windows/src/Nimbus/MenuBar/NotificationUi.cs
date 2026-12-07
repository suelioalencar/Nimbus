using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Forms = System.Windows.Forms;

namespace Nimbus.MenuBar;

/// <summary>Nimbus's own notification pop-ups: they slide in at the top right under the menu bar, and leave after a few seconds.</summary>
internal static class NotificationBanners
{
    private sealed class Banner : OverlayWindow
    {
        public readonly NotificationItem Item;
        public bool Hovered;
        public DateTime Until = DateTime.Now.AddSeconds(7);
        public double HeightPx;
        public double BaseLeft;   // where it rests (DIPs)

        private ImageBrush _blur;

        /// <summary>Shows the part of the blurred wallpaper that is behind the banner, so the frosted fill moves with the card.</summary>
        public void UpdateBlur()
        {
            if (_blur == null || ActualWidth <= 0 || ActualHeight <= 0) return;
            var screen = Forms.Screen.PrimaryScreen;
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double mw = screen.Bounds.Width, mh = screen.Bounds.Height;
            _blur.Viewbox = new Rect((Left * dpi - screen.Bounds.Left) / mw, (Top * dpi - screen.Bounds.Top) / mh, ActualWidth * dpi / mw, ActualHeight * dpi / mh);
        }

        private static bool Modern => !string.Equals(SettingsStore.Current.NotificationStyle, "BigSur", StringComparison.OrdinalIgnoreCase);

        public Banner(NotificationItem n, Action<Banner, bool> done, Action<Banner, double, bool> swipe)
            // The modern banner is a layered window that WPF draws: Windows' own blur only rounds a window's corners by about 8 DIP, and
            // the modern look has about 20. The older banner keeps the real blur.
            : base(Modern ? SurfaceKind.Transparent : SurfaceKind.Popup, noActivate: true)
        {
            Item = n;
            FallbackCornerRadius = 16;
            Width = Modern ? 344 : 350;
            ShowActivated = false;
            ShowInTaskbar = false;
            Topmost = true;
            var card = NotificationCards.BuildCard(n, () => done(this, true), () => done(this, false), (dx, final) => swipe(this, dx, final), Modern, isBanner: true);
            if (Modern)
            {
                bool dark = Nimbus.Themes.ThemeManager.IsDark;
                // Frosted material: the wallpaper, blurred by Nimbus (Windows' own blur cannot have corners this round), under the same
                // tint Finder's sidebar has. If the wallpaper can't be read, a plain translucent gradient is used instead.
                var screen = Forms.Screen.PrimaryScreen;
                var blurred = WallpaperBlur.ForMonitor(screen.Bounds.Width, screen.Bounds.Height);
                Brush fill;
                if (blurred != null)
                {
                    _blur = new ImageBrush(blurred) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
                    fill = _blur;
                }
                else
                {
                    var g = new LinearGradientBrush(
                        dark ? Color.FromArgb(0xD2, 0x34, 0x34, 0x3A) : Color.FromArgb(0xD8, 0xFB, 0xFB, 0xFD),
                        dark ? Color.FromArgb(0xCC, 0x26, 0x26, 0x2B) : Color.FromArgb(0xD0, 0xEE, 0xEE, 0xF2),
                        new Point(0.5, 0), new Point(0.5, 1));
                    g.Freeze();
                    fill = g;
                }
                var tint = new Border
                {
                    CornerRadius = new CornerRadius(15),
                    Background = _blur == null ? Brushes.Transparent : new SolidColorBrush(dark ? Color.FromArgb(0x82, 0x1C, 0x1C, 0x20) : Color.FromArgb(0xA6, 0xF7, 0xF7, 0xF9)),
                };
                var layers = new Grid { Margin = new Thickness(0) };
                layers.Children.Add(tint);
                layers.Children.Add(new Border { Padding = new Thickness(2), Child = card });
                Content = new Border
                {
                    CornerRadius = new CornerRadius(16),
                    Background = fill,
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
                    Child = layers,
                };
                LocationChanged += (_, _) => UpdateBlur();
                SizeChanged += (_, _) => UpdateBlur();
                Loaded += (_, _) => UpdateBlur();
            }
            else Content = new Border { Padding = new Thickness(4), Child = card };
            MouseEnter += (_, _) => Hovered = true;
            MouseLeave += (_, _) => { Hovered = false; Until = DateTime.Now.AddSeconds(3); };
        }
    }

    private static readonly List<Banner> Open = new();
    // The same mail (or a notification row rewritten by the app) can arrive again with another database id. A short
    // content memory stops it from popping the same banner over and over; it still appears in the list.
    private static readonly Dictionary<string, DateTime> Recent = new(StringComparer.Ordinal);
    private static readonly DispatcherTimer Tick = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private static bool _started;

    public static void Start()
    {
        if (_started) return;
        _started = true;
        NotificationService.Instance.Arrived += Show;
        Tick.Tick += (_, _) =>
        {
            foreach (var b in Open.ToList())
            {
                if (b.Hovered) { b.Until = DateTime.Now.AddSeconds(3); continue; }
                if (DateTime.Now > b.Until) Remove(b, false);
            }
        };
        Tick.Start();
    }

    public static void Stop()
    {
        if (!_started) return;
        _started = false;
        NotificationService.Instance.Arrived -= Show;
        Tick.Stop();
        foreach (var b in Open.ToList()) { try { b.Close(); } catch { } }
        Open.Clear();
    }

    private static void Show(NotificationItem n)
    {
        if (SystemStatus.GetDoNotDisturb() || !SettingsStore.Current.CustomNotifications) return;   // Focus: nothing pops up (it is still in the list)
        if (GameDetector.IsGameInFront()) return;   // never over a game; it stays in the list
        var now = DateTime.UtcNow;
        foreach (var key in Recent.Where(p => (now - p.Value).TotalSeconds > 3).Select(p => p.Key).ToList()) Recent.Remove(key);
        string signature = n.Aumid + "\n" + n.Title + "\n" + n.Body;
        if (Recent.TryGetValue(signature, out var shown) && (now - shown).TotalSeconds < 3) return;
        Recent[signature] = now;
        var b = new Banner(n, (banner, clicked) =>
        {
            if (clicked) { NotificationCards.OpenApp(n); NotificationService.Instance.Dismiss(n.Id); }
            Remove(banner, clicked);
        }, Swipe);
        Open.Insert(0, b);
        while (Open.Count > 3) Remove(Open[^1], false);

        b.Opacity = 0;
        b.Show();
        b.UpdateLayout();
        Layout(newest: b);
    }

    /// <summary>Dragging a banner to the right: it follows the pointer and fades; let go past a short distance and it flies off, otherwise it springs back.</summary>
    private static void Swipe(Banner b, double dx, bool final)
    {
        if (!final)
        {
            b.Hovered = true;
            b.BeginAnimation(Window.LeftProperty, null);
            b.BeginAnimation(Window.OpacityProperty, null);
            b.Left = b.BaseLeft + Math.Max(-24, dx);
            b.Opacity = Math.Clamp(1 - Math.Max(0, dx) / 320, 0.25, 1);
            return;
        }
        if (dx > 90)
        {
            Open.Remove(b);
            var fly = new DoubleAnimation(b.Left, b.BaseLeft + 420, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            var fade = new DoubleAnimation(b.Opacity, 0, TimeSpan.FromMilliseconds(170));
            fade.Completed += (_, _) => { try { b.Close(); } catch { } };
            b.BeginAnimation(Window.LeftProperty, fly);
            b.BeginAnimation(Window.OpacityProperty, fade);
            Layout(null);   // the ones below move up
        }
        else
        {
            double from = b.Left;
            var back = new DoubleAnimation(from, b.BaseLeft, TimeSpan.FromMilliseconds(200)) { EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } };
            back.Completed += (_, _) => { b.BeginAnimation(Window.LeftProperty, null); b.Left = b.BaseLeft; };
            b.BeginAnimation(Window.LeftProperty, back);
            b.BeginAnimation(Window.OpacityProperty, null);
            b.Opacity = 1;
            b.Hovered = false;
            b.Until = DateTime.Now.AddSeconds(3);
        }
    }

    private static void Remove(Banner b, bool _)
    {
        if (!Open.Remove(b)) return;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => { try { b.Close(); } catch { } };
        b.BeginAnimation(Window.OpacityProperty, fade);
        Layout(null);
    }

    /// <summary>Stacks the banners under the menu bar at the right edge; the newest one slides in.</summary>
    private static void Layout(Banner newest)
    {
        var screen = Forms.Screen.PrimaryScreen;
        var wa = screen.WorkingArea;
        double s = Win32.GetScaleForScreen(screen);
        int gap = (int)(8 * s);
        int y = wa.Top + gap;
        foreach (var b in Open)
        {
            if (b.Content is FrameworkElement fe)
            {
                fe.Measure(new Size(b.Width, double.PositiveInfinity));
                b.Height = Math.Ceiling(fe.DesiredSize.Height);
            }
            int w = (int)Math.Ceiling(b.Width * s), h = (int)Math.Ceiling(b.Height * s);
            int x = wa.Right - w - (int)(12 * s);
            b.PlacePx(x, y, w, h);
            b.BaseLeft = x / s;
            if (b == newest)
            {
                var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                fade.Completed += (_, _) => { b.BeginAnimation(Window.OpacityProperty, null); b.Opacity = 1; };
                b.BeginAnimation(Window.OpacityProperty, fade);
                double left = x / s;
                var slide = new DoubleAnimation(left + 40, left, TimeSpan.FromMilliseconds(260)) { EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } };
                slide.Completed += (_, _) => { b.BeginAnimation(Window.LeftProperty, null); b.Left = left; };
                b.BeginAnimation(Window.LeftProperty, slide);
            }
            y += h + gap;
        }
    }
}
