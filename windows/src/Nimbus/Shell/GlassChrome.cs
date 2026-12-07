using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nimbus.Shell;

/// <summary>Native Windows 11 caption buttons and drag-to-move shared by Nimbus's own windows.</summary>
internal static class GlassChrome
{
    private static readonly SolidColorBrush CloseHoverBrush = CreateCloseHoverBrush();

    private static SolidColorBrush CreateCloseHoverBrush()
    {
        var b = new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23));
        b.Freeze();
        return b;
    }

    /// <summary>Close, minimise and, when <paramref name="toggleMaximize"/> is given, maximise/restore.</summary>
    public static void AddCaptionButtons(Panel host, Window window, Action toggleMaximize = null) =>
        AddTrafficLights(host, canMinimize: true, toggleMaximize, window.Close);

    /// <summary>Only the close button is shown.</summary>
    public static void AddCloseButton(Panel host, Action close) => AddTrafficLights(host, canMinimize: false, null, close);

    /// <summary>
    /// Places native Windows 11 caption buttons (Minimize, Maximize/Restore, Close) aligned to the top-right of <paramref name="host"/>.
    /// </summary>
    public static void AddTrafficLights(Panel host, bool canMinimize, Action toggleMaximize, Action close)
    {
        host.HorizontalAlignment = HorizontalAlignment.Right;
        host.VerticalAlignment = VerticalAlignment.Top;
        host.Margin = new Thickness(0, 6, 6, 0);
        if (host is StackPanel sp) sp.Orientation = Orientation.Horizontal;
        host.Background = Brushes.Transparent;

        if (canMinimize)
        {
            host.Children.Add(CreateCaptionButton("\uE921", isClose: false, () =>
            {
                var w = Window.GetWindow(host);
                if (w != null) w.WindowState = WindowState.Minimized;
            }));
        }

        if (toggleMaximize != null)
        {
            host.Children.Add(CreateCaptionButton("\uE922", isClose: false, toggleMaximize));
        }

        if (close != null)
        {
            host.Children.Add(CreateCaptionButton("\uE8BB", isClose: true, close));
        }
    }

    private static Border CreateCaptionButton(string glyphText, bool isClose, Action click)
    {
        var glyph = new TextBlock
        {
            Text = glyphText,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var button = new Border
        {
            Width = 34,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Tag = "nodrag",
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = glyph,
        };

        button.MouseEnter += (_, _) =>
        {
            if (isClose)
            {
                button.Background = CloseHoverBrush;
                glyph.Foreground = Brushes.White;
            }
            else
            {
                button.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            }
        };

        button.MouseLeave += (_, _) =>
        {
            button.Background = Brushes.Transparent;
            if (isClose) glyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        };

        bool pressed = false;
        button.MouseLeftButtonDown += (_, e) =>
        {
            pressed = true;
            button.CaptureMouse();
            e.Handled = true;
        };

        button.MouseLeftButtonUp += (_, e) =>
        {
            Point p = e.GetPosition(button);
            bool inside = p.X >= 0 && p.Y >= 0 && p.X <= button.ActualWidth && p.Y <= button.ActualHeight;
            bool fire = pressed && inside;
            pressed = false;
            if (button.IsMouseCaptured) button.ReleaseMouseCapture();
            e.Handled = true;
            if (fire) click();
        };

        return button;
    }

    /// <summary>Lets the window be dragged by the empty parts of <paramref name="area"/>.</summary>
    public static void EnableDrag(Window window, FrameworkElement area, Action doubleClick = null)
    {
        area.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is not DependencyObject d || IsInteractive(d)) return;
            if (e.ClickCount == 2 && doubleClick != null) { doubleClick(); return; }
            try { window.DragMove(); } catch { }
        };
    }

    private static bool IsInteractive(DependencyObject d)
    {
        while (d != null)
        {
            if (d is ListBoxItem || d is Button || d is TextBox || (d is FrameworkElement fe && fe.Tag as string == "nodrag")) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }
}
