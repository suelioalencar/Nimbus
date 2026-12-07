using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nimbus.MenuBar;

/// <summary>The menu bar items you hid, like the hidden-icons flyout of the Windows taskbar. Click one to use it; right-click to bring it back to the bar.</summary>
public sealed class HiddenItemsPopup : BarPopup
{
    private const double TileW = 84, TileH = 76;

    internal HiddenItemsPopup(IReadOnlyList<(string Key, string Name, string Glyph, Action Open)> items, Action<string> show) : base(4 * TileW + 20 + 8)
    {
        FallbackCornerRadius = 12;

        var title = new TextBlock { Text = "Hidden items", FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(16, 14, 16, 2) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var hint = new TextBlock { Text = "Click to open. Right-click to show in the menu bar.", FontSize = 11.5, Margin = new Thickness(16, 0, 16, 6) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.SecondaryText");

        var grid = new WrapPanel { Margin = new Thickness(10, 2, 10, 10) };
        foreach (var item in items)
        {
            var glyph = new TextBlock { Text = item.Glyph, FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            var name = new TextBlock { Text = item.Name, FontSize = 11.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxHeight = 32, Margin = new Thickness(4, 8, 4, 0) };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(glyph);
            stack.Children.Add(name);

            var tile = new Border { Width = TileW, Height = TileH, CornerRadius = new CornerRadius(10), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = stack };
            tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
            var open = item.Open;
            tile.MouseLeftButtonUp += (_, _) =>
            {
                CloseMenu();
                Dispatcher.BeginInvoke(open, System.Windows.Threading.DispatcherPriority.Background);
            };

            var menu = new ContextMenu();
            var back = new MenuItem { Header = "Show in Menu Bar" };
            string key = item.Key;
            back.Click += (_, _) => { show(key); CloseMenu(); };
            menu.Items.Add(back);
            tile.ContextMenu = menu;
            grid.Children.Add(tile);
        }

        var root = new StackPanel();
        root.Children.Add(title);
        root.Children.Add(hint);
        root.Children.Add(grid);
        Content = root;
    }
}
