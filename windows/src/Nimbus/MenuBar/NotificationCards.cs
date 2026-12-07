using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Nimbus.Themes;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;
using Forms = System.Windows.Forms;

namespace Nimbus.MenuBar;

/// <summary>
/// A piece of frosted glass the shape of a rounded rectangle: the blurred wallpaper that is behind it, under a tint, with a hairline rim.
/// Windows' own blur cannot give each card of a transparent window its own rounded shape, so the part of the blurred wallpaper that lies
/// behind the card is shown instead (and follows the card when the list scrolls or the window moves).
/// </summary>
internal sealed class FrostCard : Border
{
    private readonly ImageBrush _image;
    private readonly Border _tint = new();
    private readonly double _radius;
    private bool _hot;
    private int _lastW, _lastH;
    private Rect _lastView;

    public FrostCard(double radius)
    {
        _radius = radius;
        CornerRadius = new CornerRadius(radius);
        _tint.CornerRadius = new CornerRadius(Math.Max(0, radius - 1));
        BorderThickness = new Thickness(1);
        BorderBrush = new SolidColorBrush(Rim());
        base.Child = _tint;

        var screen = Forms.Screen.PrimaryScreen;
        var blurred = WallpaperBlur.ForMonitor(screen.Bounds.Width, screen.Bounds.Height);
        if (blurred != null)
        {
            _lastW = screen.Bounds.Width; _lastH = screen.Bounds.Height;
            _image = new ImageBrush(blurred) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox };
            Background = _image;
        }
        else Background = new SolidColorBrush(ThemeManager.IsDark ? Color.FromArgb(0xE0, 0x2A, 0x2A, 0x2F) : Color.FromArgb(0xEE, 0xF1, 0xF1, 0xF5));
        ApplyTint();

        Loaded += (_, _) => { LayoutUpdated += OnLayoutUpdated; UpdateFrost(); };
        Unloaded += (_, _) => LayoutUpdated -= OnLayoutUpdated;
    }

    /// <summary>What is on the card.</summary>
    public new UIElement Child { get => _tint.Child; set => _tint.Child = value; }

    public bool Hot { get => _hot; set { if (_hot == value) return; _hot = value; ApplyTint(); } }

    private static Color Rim() => ThemeManager.IsDark ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0x00, 0x00, 0x00);

    private void ApplyTint()
    {
        bool dark = ThemeManager.IsDark;
        Color c;
        if (_image == null) c = Colors.Transparent;
        else if (dark) c = _hot ? Color.FromArgb(0xA6, 0x30, 0x30, 0x36) : Color.FromArgb(0x84, 0x1E, 0x1E, 0x22);
        else c = _hot ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xA8, 0xF8, 0xF8, 0xFA);
        _tint.Background = new SolidColorBrush(c);
    }

    private void OnLayoutUpdated(object sender, EventArgs e) => UpdateFrost();

    private void UpdateFrost()
    {
        if (_image == null || !IsVisible || ActualWidth <= 0 || ActualHeight <= 0) return;
        try
        {
            var p = PointToScreen(new Point(0, 0));
            var scr = Forms.Screen.FromPoint(new System.Drawing.Point((int)p.X, (int)p.Y));
            int mw = scr.Bounds.Width, mh = scr.Bounds.Height;
            if (mw != _lastW || mh != _lastH)
            {
                var img = WallpaperBlur.ForMonitor(mw, mh);
                if (img != null) _image.ImageSource = img;
                _lastW = mw; _lastH = mh;
            }
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double vw = Math.Min(1, ActualWidth * dpi / mw), vh = Math.Min(1, ActualHeight * dpi / mh);
            double vx = Math.Clamp((p.X - scr.Bounds.Left) / mw, 0, 1 - vw), vy = Math.Clamp((p.Y - scr.Bounds.Top) / mh, 0, 1 - vh);
            var view = new Rect(vx, vy, vw, vh);
            if (Math.Abs(view.X - _lastView.X) < 0.0002 && Math.Abs(view.Y - _lastView.Y) < 0.0002 && Math.Abs(view.Width - _lastView.Width) < 0.0002 && Math.Abs(view.Height - _lastView.Height) < 0.0002) return;
            _lastView = view;
            _image.Viewbox = view;
        }
        catch { }
    }
}

/// <summary>The look of one notification, shared by the banner that slides in and by the list in the menu bar popup. It follows WacOS's notification center.</summary>
internal static class NotificationCards
{
    // ---- measures from WacOS (notificacoes.cpp), in DIPs ----
    public const double CardWidth = 344, CardRadius = 18, IconSize = 34, IconLeft = 13, IconGap = 10;
    public const double PadV = 11, PadRight = 14, MinHeight = 55, TitleH = 17, LineH = 16, MaxLines = 3;
    public const double Gap = 8, GroupGap = 10, Peek = 7, PeekInset = 10, HeaderH = 26, PillH = 24, Circle = 24;
    public const int MaxOpen = 20;

    /// <summary>Cards that open a group fade and slide in. The test harness turns it off to render a still picture.</summary>
    public static bool Animate = true;

    public static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalSeconds < 45) return Loc.T("now");
        if (d.TotalMinutes < 60) return Loc.T((int)Math.Max(1, d.TotalMinutes) + "m ago");
        int days = (int)(DateTime.Now.Date - t.Date).TotalDays;
        if (days <= 0) return t.ToString("t");
        if (days == 1) return Loc.F("Yesterday, {0}", t.ToString("t"));
        if (days < 7) return Loc.F("{0} days ago", days);
        return t.ToString("dd/MM");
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

    // ---- colors (the reference's palette) ----
    private static bool Dark => ThemeManager.IsDark;
    public static Color TextColor => Dark ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE0, 0x00, 0x00, 0x00);
    public static Color TextColor2 => Dark ? Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8C, 0x00, 0x00, 0x00);
    private static Color CloseFill => Dark ? Color.FromArgb(0xFA, 0x3D, 0x3D, 0x40) : Color.FromArgb(0xFA, 0xFA, 0xFA, 0xFA);
    private static Color CloseGlyph => Dark ? Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x00, 0x00, 0x00);

    private static Brush Solid(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>A cross drawn with two round-capped strokes.</summary>
    public static UIElement XGlyph(double arm, double stroke, Color color)
    {
        double d = arm * 2;
        return new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse($"M0,0 L{d.ToString(System.Globalization.CultureInfo.InvariantCulture)},{d.ToString(System.Globalization.CultureInfo.InvariantCulture)} M0,{d.ToString(System.Globalization.CultureInfo.InvariantCulture)} L{d.ToString(System.Globalization.CultureInfo.InvariantCulture)},0"),
            Stroke = Solid(color),
            StrokeThickness = stroke,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = d, Height = d,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    /// <summary>The little round x that shows in the corner of a card under the pointer.</summary>
    private static Border MakeCornerClose(Action onClick, string tooltip)
    {
        var glyph = (System.Windows.Shapes.Path)XGlyph(3.2, 1.5, CloseGlyph);
        var btn = new Border
        {
            Width = 19, Height = 19,
            CornerRadius = new CornerRadius(9.5),
            Background = Solid(CloseFill),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = glyph,
            Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 0.5, Direction = 270, Opacity = Dark ? 0.35 : 0.22, Color = Colors.Black },
        };
        btn.MouseEnter += (_, _) => glyph.Stroke = Solid(TextColor);
        btn.MouseLeave += (_, _) => glyph.Stroke = Solid(CloseGlyph);
        btn.MouseLeftButtonDown += (_, e) => e.Handled = true;
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    /// <summary>A round glass button with an x (clears a whole group or the whole list).</summary>
    public static UIElement MakeCircleX(Action onClick, string tooltip)
    {
        var card = new FrostCard(Circle / 2) { Width = Circle, Height = Circle, Cursor = Cursors.Hand, ToolTip = tooltip };
        card.Child = XGlyph(3.6, 1.6, TextColor);
        card.MouseEnter += (_, _) => card.Hot = true;
        card.MouseLeave += (_, _) => card.Hot = false;
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return card;
    }

    /// <summary>A glass capsule with a short label ("Mostrar menos", "Limpar").</summary>
    public static FrostCard MakePill(string text, Action onClick)
    {
        var label = new TextBlock
        {
            Text = Loc.T(text),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = Solid(TextColor),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(13, 0, 13, 1),
        };
        var card = new FrostCard(PillH / 2) { Height = PillH, Cursor = Cursors.Hand, Child = label };
        card.MouseEnter += (_, _) => card.Hot = true;
        card.MouseLeave += (_, _) => card.Hot = false;
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return card;
    }

    private static TextBlock Floating(string text, double size, FontWeight weight, Color color, bool shadow = true)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, Foreground = Solid(color), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        // Text that sits straight on the desktop gets a soft halo of the opposite color, so it reads on any wallpaper.
        if (shadow) t.Effect = new DropShadowEffect { BlurRadius = 7, ShadowDepth = 0, Opacity = 0.55, Color = Dark ? Colors.Black : Colors.White };
        return t;
    }

    /// <summary>Text drawn straight on the desktop (the list's title, the name of an open group, a note such as "3 older notifications").</summary>
    public static TextBlock FloatingText(string text, double size, FontWeight weight) => Floating(text, size, weight, Dark ? Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xDA, 0x00, 0x00, 0x00));

    /// <summary>
    /// Builds either a single card, a collapsed stack with cards peeking out underneath the newest one, or an open group: the app's name
    /// big, "Mostrar menos" and an x that clears the group, and the notifications one under the other.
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
        Action<NotificationItem> onOpen,
        bool animateIn = false)
    {
        if (notes == null || notes.Count == 0)
            return new Border();

        if (notes.Count == 1)
        {
            var single = notes[0];
            return BuildCard(single, () => onOpen(single), () => onDismissOne(single), cardMargin: new Thickness(0, 0, 0, GroupGap));
        }

        if (!expanded)
        {
            int layers = Math.Min(2, notes.Count - 1);
            var top = BuildCard(notes[0], onExpand, onClearGroup, stackCount: notes.Count, cardMargin: new Thickness(0));

            // The cards hidden behind the newest one: each is as tall as it, inset on both sides, and only the strip that sticks out
            // below the card in front of it shows (so the glass of the front card never shows another card through it).
            var peekRow = new Grid { Height = Peek * layers };
            for (int k = layers; k >= 1; k--)
            {
                var under = new FrostCard(CardRadius) { VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false };
                under.SetBinding(FrameworkElement.HeightProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualHeight)) { Source = top });
                var strip = new Border
                {
                    Margin = new Thickness(PeekInset * k, Peek * (k - 1) - 0.5, PeekInset * k, 0),
                    Height = Peek + 0.5,
                    VerticalAlignment = VerticalAlignment.Top,
                    ClipToBounds = true,
                    Background = Brushes.Transparent,
                    Opacity = k == 1 ? 0.9 : 0.7,
                    Cursor = Cursors.Hand,
                    Child = under,
                };
                strip.MouseLeftButtonUp += (_, e) => { e.Handled = true; onExpand(); };
                peekRow.Children.Add(strip);
            }
            var col = new StackPanel { Margin = new Thickness(0, 0, 0, GroupGap) };
            col.Children.Add(top);
            col.Children.Add(peekRow);
            return col;
        }

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, GroupGap) };

        var header = new Grid { Height = HeaderH, Margin = new Thickness(2, 0, 0, Gap) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerTitle = FloatingText(appName, 21, FontWeights.Bold);
        headerTitle.Margin = new Thickness(0, 0, 8, 0);
        header.Children.Add(headerTitle);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var less = MakePill("Show less", onCollapse);
        less.Margin = new Thickness(0, 0, 8, 0);
        right.Children.Add(less);
        right.Children.Add(MakeCircleX(onClearGroup, Loc.F("Clear all from {0}", appName)));
        Grid.SetColumn(right, 1);
        header.Children.Add(right);
        panel.Children.Add(header);

        int shown = Math.Min(notes.Count, MaxOpen);
        for (int i = 0; i < shown; i++)
        {
            var item = notes[i];
            var card = BuildCard(item, () => onOpen(item), () => onDismissOne(item), cardMargin: new Thickness(0, 0, 0, Gap));
            if (animateIn && Animate)
            {
                var slide = new TranslateTransform(0, -10);
                card.RenderTransform = slide;
                card.Opacity = 0;
                var delay = TimeSpan.FromMilliseconds(i * 24);
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { BeginTime = delay, EasingFunction = ease });
                slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(220)) { BeginTime = delay, EasingFunction = ease });
            }
            panel.Children.Add(card);
        }

        if (notes.Count > shown)
        {
            int extra = notes.Count - shown;
            var more = FloatingText(extra == 1 ? Loc.T("1 older notification") : Loc.F("{0} older notifications", extra), 12, FontWeights.Medium);
            more.HorizontalAlignment = HorizontalAlignment.Center;
            more.Margin = new Thickness(0, 0, 0, Gap);
            panel.Children.Add(more);
        }
        return panel;
    }

    /// <summary>
    /// One notification card. A click opens its app; the x (or a swipe to the right) dismisses it. When <paramref name="swipe"/> is given it
    /// moves the card itself (the banner moves its whole window); otherwise the card slides within its list.
    /// </summary>
    public static UIElement Build(NotificationItem n, Action click, Action close, Action<double, bool> swipe = null, bool modern = false) =>
        BuildCard(n, click, close, swipe, modern);

    private static void LoadIcon(Image icon, NotificationItem n)
    {
        string src = n.IconSource;
        bool usable = !string.IsNullOrEmpty(src) && (src.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(src));
        if (!usable && !string.IsNullOrEmpty(n.Aumid)) { src = @"shell:AppsFolder\" + n.Aumid; usable = true; }
        if (usable) ShellIcons.LoadInto(icon, src, 96);
    }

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
        bool bannerModern = isBanner && modern;

        // ---- the app's icon, vertically centered; a gray tile with a bell shows until (or unless) the real icon is there ----
        var icon = new Image { Width = IconSize, Height = IconSize };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        LoadIcon(icon, n);
        var bell = new TextBlock
        {
            Text = "",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 17,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var tile = new Border { Width = IconSize, Height = IconSize, CornerRadius = new CornerRadius(IconSize * 0.2), Background = Solid(Color.FromRgb(0x8C, 0x8C, 0x94)), Child = bell };
        var iconHost = new Grid { Width = IconSize, Height = IconSize, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(IconLeft, 0, IconGap, 0) };
        iconHost.Children.Add(tile);
        iconHost.Children.Add(icon);
        var dp = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        dp.AddValueChanged(icon, (_, _) => { if (icon.Source != null) tile.Visibility = Visibility.Collapsed; });
        if (icon.Source != null) tile.Visibility = Visibility.Collapsed;

        // ---- bold title with the time at the right, and up to three lines of text under it ----
        var title = new TextBlock
        {
            Text = n.Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            LineHeight = TitleH,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Solid(TextColor),
        };
        var row = new DockPanel();
        if (!bannerModern)
        {
            var time = new TextBlock
            {
                Text = Ago(n.Arrived),
                FontSize = 12,
                LineHeight = TitleH,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = Solid(TextColor2),
                Margin = new Thickness(8, 0, 0, 0),
            };
            DockPanel.SetDock(time, System.Windows.Controls.Dock.Right);
            row.Children.Add(time);
        }
        row.Children.Add(title);

        var body = new TextBlock
        {
            Text = n.Body ?? "",
            FontSize = 13,
            LineHeight = LineH,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = LineH * MaxLines,
            Foreground = Solid(TextColor),
            Visibility = string.IsNullOrEmpty(n.Body) ? Visibility.Collapsed : Visibility.Visible,
        };
        var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, PadV, PadRight, PadV) };
        col.Children.Add(row);
        col.Children.Add(body);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(iconHost);
        Grid.SetColumn(col, 1);
        grid.Children.Add(col);

        FrameworkElement card;
        FrostCard frost = null;
        if (isBanner)
            card = new Border { CornerRadius = new CornerRadius(16), Background = Brushes.Transparent, MinHeight = MinHeight, Cursor = Cursors.Hand, Child = grid };
        else
        {
            frost = new FrostCard(CardRadius) { MinHeight = MinHeight, Cursor = Cursors.Hand, Child = grid };
            card = frost;
        }

        // ---- the x in the top left corner, over the card's edge, while the pointer is on the card ----
        var closeBtn = MakeCornerClose(close, stackCount > 1 ? Loc.F("Clear all from {0}", n.AppName) : Loc.T("Close"));
        closeBtn.HorizontalAlignment = HorizontalAlignment.Left;
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        closeBtn.Margin = isBanner ? new Thickness(4, 4, 0, 0) : new Thickness(-5.5, -5.5, 0, 0);
        closeBtn.Visibility = Visibility.Collapsed;

        var host = new Grid { Margin = cardMargin ?? (isBanner ? new Thickness(0) : new Thickness(0, 0, 0, Gap)) };
        host.Children.Add(card);
        host.Children.Add(closeBtn);

        host.MouseEnter += (_, _) => { if (frost != null) frost.Hot = true; closeBtn.Visibility = Visibility.Visible; };
        host.MouseLeave += (_, _) => { if (frost != null) frost.Hot = false; closeBtn.Visibility = Visibility.Collapsed; };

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
