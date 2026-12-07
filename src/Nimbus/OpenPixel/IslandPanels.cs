using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Nimbus.MenuBar;
using Nimbus.Native;
using Nimbus.Shell;
using Forms = System.Windows.Forms;

namespace Nimbus.OpenPixel;

/// <summary>Brushes and small controls shared by the island's pill and the panels that open under it.</summary>
internal static class IslandUi
{
    public static readonly Brush ObsidianFill = FrozenBrush(0xFF, 0x00, 0x00, 0x00);
    /// <summary>The highlighted rim that marks the island against the bar.</summary>
    public static readonly Brush RimBrush = FrozenBrush(0x5C, 0xFF, 0xFF, 0xFF);
    /// <summary>The menu bar's dark glass colour, made opaque so the open island reads over any wallpaper.</summary>
    public static Brush BarColourFill => FrozenBrush(0xF2, 0x1F, 0x1F, 0x23);
    public static readonly Brush PanelFill = FrozenBrush(0xF4, 0x0B, 0x0B, 0x0E);
    public static readonly Brush DefaultRim = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
    public static readonly Brush DragRim = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    public static readonly Brush CyanAccent = FrozenBrush(0xFF, 0x38, 0xBD, 0xF8);
    public static readonly Brush CoralAccent = FrozenBrush(0xFF, 0xFF, 0x6B, 0x6B);
    public static readonly Brush SubtleChipBg = FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
    public static readonly Brush SubtleChipHoverBg = FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
    public static readonly Brush SubtleBorder = FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);

    public static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    public static bool IsInteractiveSource(DependencyObject d)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && Equals(fe.Tag, "interactive"))
                return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    public static bool IsDescendantOrSelf(DependencyObject d, DependencyObject ancestor)
    {
        while (d != null)
        {
            if (ReferenceEquals(d, ancestor)) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    public static Border MakeTrayPill(string text, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Background = SubtleChipBg,
            Cursor = Cursors.Hand,
            Tag = "interactive",
            Child = tb,
        };
        b.MouseEnter += (_, _) => b.Background = SubtleChipHoverBg;
        b.MouseLeave += (_, _) => b.Background = SubtleChipBg;
        b.PreviewMouseLeftButtonDown += (_, e) => e.Handled = true;
        b.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return b;
    }

    public static Border MakeCardActionPill(string text, bool isPrimary, Action onClick)
    {
        var fg = isPrimary ? FrozenBrush(0xFF, 0x11, 0x11, 0x13) : Brushes.White;
        var bg = isPrimary ? Brushes.White : SubtleChipBg;
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 5, 12, 5),
            Background = bg,
            Cursor = Cursors.Hand,
            Child = tb,
        };
        b.MouseEnter += (_, _) =>
        {
            if (isPrimary) b.Opacity = 0.88;
            else b.Background = SubtleChipHoverBg;
        };
        b.MouseLeave += (_, _) =>
        {
            if (isPrimary) b.Opacity = 1.0;
            else b.Background = SubtleChipBg;
        };
        b.MouseLeftButtonUp += (_, _) => onClick();
        return b;
    }

    public static async Task LoadChipIconAsync(Image target, string path)
    {
        try
        {
            var img = await ShellIcons.GetAsync(path, 32);
            if (img != null) target.Source = img;
        }
        catch { }
    }
}
