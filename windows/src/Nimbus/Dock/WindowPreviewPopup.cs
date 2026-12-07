using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;

namespace Nimbus.Dock;

/// <summary>
/// Live hover preview popup (WacOS previa.rs style): live DWM thumbnail, title below,
/// and circular hover close button for each open window of a Dock app.
/// </summary>
internal sealed class WindowPreviewPopup : OverlayWindow
{
    private const double CardW = 210, ThumbH = 128, Pad = 10, Gap = 10;

    private sealed class Card
    {
        public Border Frame, Thumb;
        public AppWindow Window;
        public IntPtr Handle;
    }

    private readonly List<Card> _cards = new();
    private readonly Border _root;

    public string AppKey { get; }

    public WindowPreviewPopup(RunningApp app, string fallbackName) : base(SurfaceKind.Popup, noActivate: true)
    {
        AppKey = app.Key;
        Title = "Nimbus Window Preview";
        FallbackCornerRadius = 12;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowActivated = false;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var windows = app.Windows.Take(8).ToList();
        for (int i = 0; i < windows.Count; i++)
        {
            var card = MakeCard(windows[i], fallbackName);
            if (i > 0 && card is FrameworkElement fe)
                fe.Margin = new Thickness(Gap, 0, 0, 0);
            row.Children.Add(card);
        }

        _root = new Border
        {
            Padding = new Thickness(Pad),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            Child = row,
        };
        Content = _root;
        Closed += (_, _) => ReleaseThumbs();
    }

    private UIElement MakeCard(AppWindow w, string fallbackName)
    {
        string title = string.IsNullOrWhiteSpace(w.Title) ? fallbackName : w.Title;
        var hwnd = w.Hwnd;
        bool minimized = Win32.IsIconic(hwnd);

        var thumb = new Border
        {
            Height = ThumbH,
            CornerRadius = new CornerRadius(6),
            Background = minimized
                ? new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
        };

        var label = new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 6, 2, 0),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var stack = new StackPanel();
        stack.Children.Add(thumb);
        stack.Children.Add(label);

        var closeDefaultBg = new SolidColorBrush(Color.FromArgb(0xD8, 0x2A, 0x2A, 0x2E));
        var closeHoverBg = new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23));
        var closeIcon = new TextBlock
        {
            Text = "✕",
            FontSize = 10,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var closeBtn = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = closeDefaultBg,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 4, 0),
            Opacity = 0,
            Cursor = Cursors.Hand,
            Child = closeIcon,
        };

        var grid = new Grid();
        grid.Children.Add(stack);
        grid.Children.Add(closeBtn);

        var frame = new Border
        {
            Width = CardW,
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = grid,
        };
        _cards.Add(new Card { Frame = frame, Thumb = thumb, Window = w });

        frame.MouseEnter += (_, _) =>
        {
            frame.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            closeBtn.Opacity = 1;
        };
        frame.MouseLeave += (_, _) =>
        {
            frame.Background = Brushes.Transparent;
            closeBtn.Opacity = 0;
        };
        closeBtn.MouseEnter += (_, _) => closeBtn.Background = closeHoverBg;
        closeBtn.MouseLeave += (_, _) => closeBtn.Background = closeDefaultBg;
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            WindowTracker.Close(hwnd);
            Close();
        };
        frame.MouseLeftButtonUp += (_, _) =>
        {
            if (Win32.IsIconic(hwnd)) Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
            Win32.ActivateWindow(hwnd);
            Close();
        };
        return frame;
    }

    /// <summary>Shows the popup centred above <paramref name="centerXPx"/>, its bottom edge at <paramref name="bottomPx"/>.</summary>
    public void ShowAbove(int centerXPx, int bottomPx, System.Windows.Forms.Screen screen)
    {
        ShowAt(screen, (w, h, work, bounds) =>
        {
            int minX = bounds.Left + 8;
            int maxX = Math.Max(minX, bounds.Right - w - 8);
            int minY = Math.Max(bounds.Top, work.Top) + 8;
            int maxY = Math.Max(minY, bounds.Bottom - h - 8);
            int x = Math.Clamp(centerXPx - w / 2, minX, maxX);
            int y = Math.Clamp(bottomPx - h, minY, maxY);
            return (x, y);
        });
    }

    /// <summary>Shows the popup to the left of <paramref name="rightPx"/>, vertically centred on <paramref name="centerYPx"/>.</summary>
    public void ShowLeftOf(int rightPx, int centerYPx, System.Windows.Forms.Screen screen)
    {
        ShowAt(screen, (w, h, work, bounds) =>
        {
            int minX = bounds.Left + 8;
            int maxX = Math.Max(minX, bounds.Right - w - 8);
            int minY = Math.Max(bounds.Top, work.Top) + 8;
            int maxY = Math.Max(minY, Math.Min(bounds.Bottom, work.Bottom) - h - 8);
            int x = Math.Clamp(rightPx - w, minX, maxX);
            int y = Math.Clamp(centerYPx - h / 2, minY, maxY);
            return (x, y);
        });
    }

    /// <summary>Shows the popup to the right of <paramref name="leftPx"/>, vertically centred on <paramref name="centerYPx"/>.</summary>
    public void ShowRightOf(int leftPx, int centerYPx, System.Windows.Forms.Screen screen)
    {
        ShowAt(screen, (w, h, work, bounds) =>
        {
            int minX = bounds.Left + 8;
            int maxX = Math.Max(minX, bounds.Right - w - 8);
            int minY = Math.Max(bounds.Top, work.Top) + 8;
            int maxY = Math.Max(minY, Math.Min(bounds.Bottom, work.Bottom) - h - 8);
            int x = Math.Clamp(leftPx, minX, maxX);
            int y = Math.Clamp(centerYPx - h / 2, minY, maxY);
            return (x, y);
        });
    }

    private void ShowAt(
        System.Windows.Forms.Screen screen,
        Func<int, int, System.Drawing.Rectangle, System.Drawing.Rectangle, (int X, int Y)> computePos)
    {
        _root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double wDip = Math.Max(CardW + Pad * 2, Math.Ceiling(_root.DesiredSize.Width));
        double hDip = Math.Max(ThumbH + 46, Math.Ceiling(_root.DesiredSize.Height));

        double s = Win32.GetScaleForScreen(screen);
        int w = (int)Math.Ceiling(wDip * s);
        int h = (int)Math.Ceiling(hDip * s);
        var (x, y) = computePos(w, h, screen.WorkingArea, screen.Bounds);

        SizeToContent = SizeToContent.Manual;
        Width = wDip;
        Height = hDip;

        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        helper.EnsureHandle();
        PlacePx(x, y, w, h);

        _root.Opacity = 0;
        if (!IsGlass) Opacity = 0;
        Show();
        PlacePx(x, y, w, h);
        UpdateLayout();
        AttachThumbs(s);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            UpdateLayout();
            AttachThumbs(DpiScale);
        });

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        _root.BeginAnimation(OpacityProperty, fade);
        if (!IsGlass) BeginAnimation(OpacityProperty, fade);
    }

    private void AttachThumbs(double scale)
    {
        if (Handle == IntPtr.Zero) return;
        foreach (var c in _cards)
        {
            try
            {
                if (c.Thumb.ActualWidth <= 0 || c.Thumb.ActualHeight <= 0) continue;
                if (c.Handle == IntPtr.Zero &&
                    (Win32.DwmRegisterThumbnail(Handle, c.Window.Hwnd, out c.Handle) != 0 || c.Handle == IntPtr.Zero))
                    continue;
                Win32.DwmQueryThumbnailSourceSize(c.Handle, out var src);
                if (src.X <= 0 || src.Y <= 0) continue;

                var origin = c.Thumb.TransformToAncestor(this).Transform(new Point(0, 0));
                double bw = c.Thumb.ActualWidth * scale, bh = c.Thumb.ActualHeight * scale;
                double k = Math.Min(bw / src.X, bh / src.Y);
                int tw = Math.Max(1, (int)(src.X * k)), th = Math.Max(1, (int)(src.Y * k));
                int left = (int)(origin.X * scale + (bw - tw) / 2), top = (int)(origin.Y * scale + (bh - th) / 2);

                var props = new Win32.DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = Win32.DWM_TNP_RECTDESTINATION | Win32.DWM_TNP_VISIBLE | Win32.DWM_TNP_OPACITY,
                    rcDestination = new Win32.RECT { Left = left, Top = top, Right = left + tw, Bottom = top + th },
                    opacity = 255,
                    fVisible = true,
                };
                Win32.DwmUpdateThumbnailProperties(c.Handle, ref props);
            }
            catch { }
        }
    }

    private void ReleaseThumbs()
    {
        foreach (var c in _cards)
            if (c.Handle != IntPtr.Zero) { try { Win32.DwmUnregisterThumbnail(c.Handle); } catch { } c.Handle = IntPtr.Zero; }
    }
}
