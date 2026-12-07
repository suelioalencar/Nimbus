using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.Native;
using PearUI.Shell;
using Forms = System.Windows.Forms;

namespace PearUI.MenuBar;

/// <summary>The look of one notification, shared by the banner that slides in and by the list in the menu bar popup.</summary>
internal static class NotificationCards
{
    public static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalSeconds < 45) return Loc.T("now");
        if (d.TotalMinutes < 60) return Loc.T((int)Math.Max(1, d.TotalMinutes) + "m ago");
        if (d.TotalHours < 24) return Loc.T((int)d.TotalHours + "h ago");
        return t.ToString("d MMM");
    }

    /// <summary>Opens the app a notification came from.</summary>
    public static void OpenApp(NotificationItem n)
    {
        if (string.IsNullOrEmpty(n.Aumid)) return;

        // A chat app running in the tray keeps its main window hidden. Starting it again would open a second copy and
        // a login screen that says "already logged in", so wake the window it already has first.
        string exe = AppCatalog.Instance.FindByAumid(n.Aumid)?.ExePath
                     ?? AppCatalog.ResolveAppsFolderPath(n.Aumid);
        if (string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(n.AppName))
            exe = AppCatalog.Instance.Apps
                .FirstOrDefault(a => string.Equals(a.Name, n.AppName, StringComparison.CurrentCultureIgnoreCase))?.ExePath;
        if (string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(n.AppName))
            exe = WindowTracker.Instance.Apps
                .FirstOrDefault(a => string.Equals(a.Name, n.AppName, StringComparison.CurrentCultureIgnoreCase))?.ExePath;
        if (string.IsNullOrEmpty(exe) && !string.IsNullOrEmpty(n.AppName))
        {
            try
            {
                foreach (var process in System.Diagnostics.Process.GetProcessesByName(n.AppName))
                {
                    try { exe ??= Win32.GetProcessPath((uint)process.Id); }
                    finally { process.Dispose(); }
                }
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(exe))
        {
            if (TrayActivator.TryWakeMainWindow(exe)) return;
            if (TrayActivator.RestoreOrFallback(exe, () => Launch.Open(@"shell:AppsFolder\" + n.Aumid))) return;
        }

        Launch.Open(@"shell:AppsFolder\" + n.Aumid);
    }

    private static Color CardGlassColor(bool hover)
    {
        bool dark = Themes.ThemeManager.IsDark;
        return dark
            ? (hover ? Color.FromArgb(0xB4, 0x38, 0x38, 0x3F) : Color.FromArgb(0x8E, 0x2C, 0x2C, 0x31))
            : (hover ? Color.FromArgb(0xE2, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xBC, 0xFF, 0xFF, 0xFF));
    }

    private static Color CardBorderColor() =>
        Themes.ThemeManager.IsDark ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00);

    private static Color PillColor(bool hover)
    {
        bool dark = Themes.ThemeManager.IsDark;
        return dark
            ? (hover ? Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF))
            : (hover ? Color.FromArgb(0x28, 0x00, 0x00, 0x00) : Color.FromArgb(0x14, 0x00, 0x00, 0x00));
    }

    private static Border MakeCloseCircle(double size, Action onClick, string tooltip)
    {
        bool dark = Themes.ThemeManager.IsDark;
        Color normalBg = dark ? Color.FromArgb(0xE0, 0x3A, 0x3A, 0x42) : Color.FromArgb(0xEC, 0xE8, 0xE8, 0xEE);
        Color hoverBg = dark ? Color.FromArgb(0xF5, 0x4E, 0x4E, 0x58) : Color.FromArgb(0xFF, 0xDC, 0xDC, 0xE4);

        var glyph = new TextBlock
        {
            Text = "✕",
            FontSize = Math.Round(size * 0.46, 1),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 0.5),
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var btn = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(normalBg),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = glyph,
        };
        btn.SetResourceReference(Border.BorderBrushProperty, "Brush.PopupBorder");
        btn.MouseEnter += (_, _) => btn.Background = new SolidColorBrush(hoverBg);
        btn.MouseLeave += (_, _) => btn.Background = new SolidColorBrush(normalBg);
        btn.MouseLeftButtonDown += (_, e) => e.Handled = true;
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    /// <summary>
    /// Builds either a single WacOS-style notification card, a collapsed stack with physical peek cards behind the newest item,
    /// or an expanded group with an app header ("Show less" + clear) and individual cards below.
    /// </summary>
    public static UIElement BuildStack(
        string appKey,
        string appName,
        List<NotificationItem> notes,
        bool expanded,
        Action onExpand,
        Action onCollapse,
        Action onClearGroup,
        Action<NotificationItem> onDismissOne,
        Action<NotificationItem> onOpen)
    {
        if (notes == null || notes.Count == 0)
            return new Border();

        if (notes.Count == 1)
        {
            var single = notes[0];
            return BuildCard(single, () => onOpen(single), () => onDismissOne(single));
        }

        if (!expanded)
        {
            int layers = Math.Min(2, notes.Count - 1);
            var stackGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            for (int k = layers; k >= 1; k--)
            {
                var peek = new Border
                {
                    CornerRadius = new CornerRadius(15),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(10 * k, 7 * k, 10 * k, 7 * (layers - k)),
                    Opacity = k == 1 ? 0.82 : 0.62,
                    Background = new SolidColorBrush(CardGlassColor(false)),
                    IsHitTestVisible = false,
                };
                peek.SetResourceReference(Border.BorderBrushProperty, "Brush.PopupBorder");
                stackGrid.Children.Add(peek);
            }

            var topCard = BuildCard(
                notes[0],
                onExpand,
                onClearGroup,
                stackCount: notes.Count,
                cardMargin: new Thickness(0, 0, 0, 7 * layers));
            stackGrid.Children.Add(topCard);
            return stackGrid;
        }

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        var header = new DockPanel { Margin = new Thickness(4, 4, 4, 6) };
        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var showLessText = new TextBlock
        {
            Text = "Show less",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        showLessText.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var showLessPill = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            Background = new SolidColorBrush(PillColor(false)),
            BorderThickness = new Thickness(1),
            Child = showLessText,
        };
        showLessPill.SetResourceReference(Border.BorderBrushProperty, "Brush.Separator");
        showLessPill.MouseEnter += (_, _) => showLessPill.Background = new SolidColorBrush(PillColor(true));
        showLessPill.MouseLeave += (_, _) => showLessPill.Background = new SolidColorBrush(PillColor(false));
        showLessPill.MouseLeftButtonDown += (_, e) => e.Handled = true;
        showLessPill.MouseLeftButtonUp += (_, e) => { e.Handled = true; onCollapse(); };

        var clearGroupBtn = MakeCloseCircle(22, onClearGroup, $"Clear all from {appName}");
        rightControls.Children.Add(showLessPill);
        rightControls.Children.Add(clearGroupBtn);
        DockPanel.SetDock(rightControls, System.Windows.Controls.Dock.Right);
        header.Children.Add(rightControls);

        var headerTitle = new TextBlock
        {
            Text = appName,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0),
        };
        header.Children.Add(headerTitle);
        panel.Children.Add(header);

        foreach (var n in notes.Take(20))
        {
            var item = n;
            panel.Children.Add(BuildCard(item, () => onOpen(item), () => onDismissOne(item), cardMargin: new Thickness(0, 0, 0, 6)));
        }

        if (notes.Count > 20)
        {
            int extra = notes.Count - 20;
            panel.Children.Add(new TextBlock
            {
                Text = extra == 1 ? "1 older notification" : $"{extra} older notifications",
                FontSize = 11.5,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 4),
            });
        }

        return panel;
    }

    /// <summary>
    /// One notification card. A click opens its app; the x (or a swipe to the right) dismisses it. When <paramref name="swipe"/> is given it
    /// moves the card itself (the banner moves its whole window); otherwise the card slides within its list.
    /// </summary>
    public static UIElement Build(NotificationItem n, Action click, Action close, Action<double, bool> swipe = null, bool modern = false) =>
        BuildCard(n, click, close, swipe, modern);

    internal static UIElement BuildCard(
        NotificationItem n,
        Action click,
        Action close,
        Action<double, bool> swipe = null,
        bool modern = false,
        int stackCount = 0,
        bool isBanner = false,
        Thickness? cardMargin = null)
    {
        double iconSize = (isBanner && modern) ? 32 : 34;
        var icon = new Image { Width = iconSize, Height = iconSize };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        if (!string.IsNullOrEmpty(n.IconSource) && (n.IconSource.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(n.IconSource)))
            ShellIcons.LoadInto(icon, n.IconSource, 96);

        var app = new TextBlock { Text = n.AppName, FontSize = 11.5, Opacity = 0.62, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var head = new DockPanel();

        if (!modern || stackCount > 1)
        {
            var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            if (!modern)
                meta.Children.Add(new TextBlock { Text = Ago(n.Arrived), FontSize = 11, Opacity = 0.52, VerticalAlignment = VerticalAlignment.Center });
            if (stackCount > 1)
            {
                var countText = new TextBlock
                {
                    Text = $"+{stackCount - 1}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0.85,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var countPill = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(6, 1, 6, 1),
                    Margin = new Thickness(modern ? 0 : 6, 0, 0, 0),
                    Background = new SolidColorBrush(PillColor(false)),
                    ToolTip = $"{stackCount} notifications",
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = countText,
                };
                meta.Children.Add(countPill);
            }
            DockPanel.SetDock(meta, System.Windows.Controls.Dock.Right);
            head.Children.Add(meta);
        }
        head.Children.Add(app);

        var title = new TextBlock { Text = n.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        var body = new TextBlock { Text = n.Body, FontSize = 12.5, Opacity = 0.85, TextWrapping = TextWrapping.Wrap, MaxHeight = (isBanner && modern) ? 36 : 54, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
        body.Visibility = n.Body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The app's icon; a tile with its first letter shows until (or unless) the icon is there.
        var letter = new TextBlock { Text = (n.AppName ?? "?").Trim().Length > 0 ? n.AppName.Trim()[..1].ToUpperInvariant() : "?", FontWeight = FontWeights.SemiBold, FontSize = 15, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var tile = new Border { Width = iconSize, Height = iconSize, CornerRadius = new CornerRadius(9), Child = letter };
        tile.SetResourceReference(Border.BackgroundProperty, "Brush.Accent");
        var iconHost = new Grid { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        iconHost.Children.Add(tile);
        iconHost.Children.Add(icon);
        var tileRef = tile;
        var dp = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        dp.AddValueChanged(icon, (_, _) => { if (icon.Source != null) tileRef.Visibility = Visibility.Collapsed; });
        if (icon.Source != null) tileRef.Visibility = Visibility.Collapsed;
        var col = new StackPanel();
        col.Children.Add(head); col.Children.Add(title); col.Children.Add(body);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(iconHost);
        Grid.SetColumn(col, 1);
        grid.Children.Add(col);

        var card = new Border
        {
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 10, 12, 10),
            Background = isBanner ? Brushes.Transparent : new SolidColorBrush(CardGlassColor(false)),
            BorderThickness = new Thickness(isBanner ? 0 : 1),
            BorderBrush = isBanner ? Brushes.Transparent : new SolidColorBrush(CardBorderColor()),
            Cursor = Cursors.Hand,
            Child = grid,
        };

        var closeBtn = MakeCloseCircle(20, close, stackCount > 1 ? $"Clear all from {n.AppName}" : "Close");
        closeBtn.HorizontalAlignment = HorizontalAlignment.Left;
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        closeBtn.Margin = new Thickness(4, 4, 0, 0);
        closeBtn.Visibility = Visibility.Collapsed;

        var host = new Grid
        {
            Margin = cardMargin ?? (isBanner ? new Thickness(0) : new Thickness(0, 0, 0, 6)),
        };
        host.Children.Add(card);
        host.Children.Add(closeBtn);

        host.MouseEnter += (_, _) =>
        {
            if (!isBanner) card.Background = new SolidColorBrush(CardGlassColor(true));
            closeBtn.Visibility = Visibility.Visible;
        };
        host.MouseLeave += (_, _) =>
        {
            if (!isBanner) card.Background = new SolidColorBrush(CardGlassColor(false));
            closeBtn.Visibility = Visibility.Collapsed;
        };

        // ---- press, drag right to dismiss, release: a short press is a click ----
        var slide = new TranslateTransform();
        if (swipe == null) host.RenderTransform = slide;
        double startX = 0, lastDx = 0;
        bool dragging = false, pressed = false;
        double Dpi() => VisualTreeHelper.GetDpi(card).DpiScaleX;
        double CursorX() { Win32.GetCursorPos(out var pt); return pt.X / Dpi(); }

        card.MouseLeftButtonDown += (_, e) =>
        {
            pressed = true; dragging = false; lastDx = 0; startX = CursorX();
            card.CaptureMouse();
        };
        card.MouseMove += (_, e) =>
        {
            if (!pressed || e.LeftButton != MouseButtonState.Pressed) return;
            double dx = CursorX() - startX;
            if (!dragging && Math.Abs(dx) < 6) return;
            dragging = true;
            lastDx = dx;
            if (swipe != null) swipe(dx, false);
            else { slide.X = Math.Max(-20, dx); host.Opacity = Math.Clamp(1 - Math.Max(0, dx) / 320, 0.25, 1); }
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            card.ReleaseMouseCapture();
            if (!dragging) { click(); return; }
            e.Handled = true;
            if (swipe != null) { swipe(lastDx, true); return; }
            if (lastDx > 90)
            {
                var gone = new DoubleAnimation(slide.X, 420, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
                gone.Completed += (_, _) => close();
                slide.BeginAnimation(TranslateTransform.XProperty, gone);
                host.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(host.Opacity, 0, TimeSpan.FromMilliseconds(170)));
            }
            else
            {
                var back = new DoubleAnimation(slide.X, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } };
                back.Completed += (_, _) => { slide.BeginAnimation(TranslateTransform.XProperty, null); slide.X = 0; };
                slide.BeginAnimation(TranslateTransform.XProperty, back);
                host.BeginAnimation(UIElement.OpacityProperty, null);
                host.Opacity = 1;
            }
        };
        return host;
    }
}

/// <summary>PearUI's own notification pop-ups: they slide in at the top right under the menu bar, and leave after a few seconds.</summary>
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
                bool dark = PearUI.Themes.ThemeManager.IsDark;
                // Frosted material: the wallpaper, blurred by PearUI (Windows' own blur cannot have corners this round), under the same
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
