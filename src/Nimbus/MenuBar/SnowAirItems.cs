using System.Windows;
using System.Windows.Controls;
using Nimbus.Core;
using Nimbus.Shell;
using ShapePath = System.Windows.Shapes.Path;
using WpfShape = System.Windows.Shapes.Shape;

namespace Nimbus.MenuBar;

public partial class MenuBarWindow
{
    private const string SnowAirMenuKey = "snowair";
    private const string SnowAirToolPrefix = "snowair:";

    private StatusItem _snowAirMenuItem;
    private readonly Dictionary<string, StatusItem> _snowAirToolItems = new(StringComparer.OrdinalIgnoreCase);

    private void InitSnowAirItems()
    {
        var path = new ShapePath
        {
            Data = SnowAirBridge.CreateLogoGeometry()
        };
        path.SetResourceReference(WpfShape.FillProperty, "Brush.Text");

        var canvas = new Canvas { Width = 16, Height = 16 };
        canvas.Children.Add(path);

        var viewbox = new Viewbox
        {
            Width = 14,
            Height = 14,
            Child = canvas
        };

        var btn = new Button
        {
            Style = (Style)FindResource("BarButton"),
            ToolTip = "SnowAir tools",
            Content = viewbox
        };
        btn.Click += (_, _) => SnowAirMenu_Click(btn, null);

        _snowAirMenuItem = new StatusItem(SnowAirMenuKey, btn, "SnowAir", "\uE71D", () => SnowAirMenu_Click(btn, null));
        WireStatusItem(_snowAirMenuItem);
        _statusItems.Add(_snowAirMenuItem);

        SnowAirBridge.StateChanged += OnSnowAirStateChanged;
        UpdateSnowAirItems();
    }

    private void SnowAirMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
            ToggleBarPopup(btn, () => new SnowAirPopup());
    }

    private void OnSnowAirStateChanged() =>
        Dispatcher.BeginInvoke(() => { UpdateSnowAirItems(); UpdateOverflowButton(); });

    private void DisposeSnowAirItems() =>
        SnowAirBridge.StateChanged -= OnSnowAirStateChanged;

    private void UpdateSnowAirItems()
    {
        if (_statusItems == null || _snowAirMenuItem == null) return;

        _snowAirMenuItem.Button.Visibility = S.SnowAirEnabled && S.SnowAirShowMenuButton
            ? Visibility.Visible
            : Visibility.Collapsed;

        var desired = new List<string>();
        if (S.SnowAirEnabled)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawId in S.SnowAirPinnedTools ?? new())
            {
                var tool = SnowAirBridge.FindTool(rawId);
                if (tool != null && seen.Add(tool.Id))
                    desired.Add(tool.Id);
            }
        }

        var desiredSet = new HashSet<string>(desired, StringComparer.OrdinalIgnoreCase);
        bool layoutChanged = false;

        foreach (var existingId in _snowAirToolItems.Keys.Where(id => !desiredSet.Contains(id)).ToList())
        {
            var oldItem = _snowAirToolItems[existingId];
            RightPanel.Children.Remove(oldItem.Button);
            _statusItems.Remove(oldItem);
            _snowAirToolItems.Remove(existingId);
            layoutChanged = true;
        }

        foreach (var id in desired)
        {
            var tool = SnowAirBridge.FindTool(id);
            if (tool == null) continue;

            if (!_snowAirToolItems.TryGetValue(tool.Id, out var item))
            {
                var icon = new TextBlock
                {
                    Text = tool.Glyph,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");

                var button = new Button
                {
                    Style = (Style)FindResource("BarButton"),
                    Content = icon
                };
                string capturedId = tool.Id;
                button.Click += (_, _) => _ = LaunchPinnedSnowAirToolAsync(capturedId, button);

                item = new StatusItem(
                    SnowAirToolPrefix + tool.Id,
                    button,
                    $"SnowAir: {tool.Name}",
                    tool.Glyph,
                    () => _ = LaunchPinnedSnowAirToolAsync(capturedId, button));

                WireStatusItem(item);
                _statusItems.Add(item);
                _snowAirToolItems[tool.Id] = item;
                layoutChanged = true;
            }

            string chord = SnowAirBridge.GetConfiguredShortcut(tool);
            item.Button.ToolTip = string.IsNullOrWhiteSpace(chord)
                ? $"SnowAir — {tool.Name}"
                : $"SnowAir — {tool.Name} ({chord})";
            item.Button.Visibility = Visibility.Visible;
        }

        if (layoutChanged) ApplyItemLayout();
    }

    private async Task LaunchPinnedSnowAirToolAsync(string toolId, Button anchor)
    {
        bool ok = await SnowAirBridge.LaunchToolAsync(toolId, S.SnowAirExecutablePath, preCaptureDelayMs: 60);
        if (!ok)
        {
            var target = _snowAirMenuItem?.Button ?? anchor;
            if (target != null)
                ToggleBarPopup(target, () => new SnowAirPopup());
        }
    }

    private bool IsSnowAirToolItem(StatusItem item) =>
        item.Key.StartsWith(SnowAirToolPrefix, StringComparison.OrdinalIgnoreCase);

    private List<GlassMenu.Entry> SnowAirToolMenu(StatusItem item)
    {
        string toolId = item.Key[SnowAirToolPrefix.Length..];
        return Menu(
            Item("Move Left", () => MoveBy(item, -1)),
            Item("Move Right", () => MoveBy(item, 1)),
            null,
            Item("Unpin from Menu Bar", () => SnowAirBridge.ToggleToolPinned(toolId)),
            Item("Open SnowAir Menu", () =>
            {
                if (_snowAirMenuItem != null)
                    ToggleBarPopup(_snowAirMenuItem.Button, () => new SnowAirPopup());
            }),
            null,
            Item("Hide in Menu Bar", () => Hide(item.Key)));
    }
}
