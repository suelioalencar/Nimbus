using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PearUI.Core;
using PearUI.Shell;

namespace PearUI.MenuBar;

/// <summary>Arranging the status items on the right: drag them into any order, or hide them behind a button (like the background apps arrow).</summary>
public partial class MenuBarWindow
{
    private sealed record StatusItem(string Key, Button Button, string Name, string Glyph, Action Open);

    private static event Action ItemsChanged;

    private List<StatusItem> _statusItems;
    private Button _overflowButton;
    private StatusItem _dragCandidate;
    private Point _dragStart;
    private bool _dragMoved;

    private static AppSettings S => SettingsStore.Current;

    private void InitStatusItems()
    {
        _statusItems = new()
        {
            new("clipboard", ClipboardButton, "Clipboard history", "", () => Clipboard_Click(ClipboardButton, null)),
            new("media", MediaButton, "Now playing", "", () => Media_Click(MediaButton, null)),
            new("mic", MicButton, "Microphone", "", () => Mic_Click(MicButton, null)),
            new("camera", CameraButton, "Camera", "", () => Camera_Click(CameraButton, null)),
            new("disks", DisksButton, "Disks", "", () => Disks_Click(DisksButton, null)),
            new("brightness", BrightnessButton, "Brightness", "", () => Brightness_Click(BrightnessButton, null)),
            new("battery", BatteryButton, "Battery", "", () => Battery_Click(BatteryButton, null)),
            new("wifi", WifiButton, "Wi‑Fi", "", () => Wifi_Click(WifiButton, null)),
            new("bluetooth", BluetoothButton, "Bluetooth", "", () => Bluetooth_Click(BluetoothButton, null)),
            new("volume", VolumeButton, "Sound", "", () => Volume_Click(VolumeButton, null)),
            new("notifications", NotificationsButton, "Notifications", "", () => Notifications_Click(NotificationsButton, null)),
            new("input", InputButton, "Input method", "", () => Input_Click(InputButton, null)),
            new("search", SearchButton, "Search", "", () => Search_Click(SearchButton, null)),
            new("widgets", WidgetCenterButton, "Widget Center", "", () => WidgetCenter_Click(WidgetCenterButton, null)),
            new("controlcenter", ControlCenterButton, "Control Center", "", () => ControlCenter_Click(ControlCenterButton, null)),
        };

        var icon = new TextBlock { Text = "", FontSize = 14 };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icons");
        _overflowButton = new Button { Style = (Style)FindResource("BarButton"), Content = icon, Visibility = Visibility.Collapsed, ToolTip = "Hidden items" };
        _overflowButton.Click += (_, _) => ToggleBarPopup(_overflowButton, () => new HiddenItemsPopup(HiddenNow(), Show));

        foreach (var item in _statusItems) WireStatusItem(item);
        InitSnowAirItems();
        InitGlintWidgets();
        ItemsChanged += ApplyItemLayout;
        ApplyItemLayout();
    }

    private void WireStatusItem(StatusItem it)
    {
        it.Button.PreviewMouseLeftButtonDown += (_, e) => { _dragCandidate = it; _dragStart = e.GetPosition(RightPanel); _dragMoved = false; };
        it.Button.PreviewMouseMove += (_, e) => DragMove(it, e);
        it.Button.PreviewMouseLeftButtonUp += (_, e) => DragEnd(it, e);
        it.Button.LostMouseCapture += (_, _) => { if (_dragMoved && _dragCandidate == it) DragEnd(it, null); };
        if (it.Key == "input")
        {
            // Only the input chip needs this: defer opening past the right-click message cycle and debounce duplicate right-button-up
            // events (a Precision Touchpad two-finger tap can fire twice ~60ms apart, immediately closing the menu it just opened).
            it.Button.PreviewMouseRightButtonDown += (_, e) => e.Handled = true;
            it.Button.ContextMenuOpening += (_, e) => e.Handled = true;
            it.Button.PreviewMouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                long now = Environment.TickCount64;
                if (now - _lastRightClickTick < 200) return;
                _lastRightClickTick = now;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => OpenMenu(it.Button, ItemMenu(it)));
            };
        }
        else it.Button.PreviewMouseRightButtonUp += (_, e) => { e.Handled = true; OpenMenu(it.Button, ItemMenu(it)); };
    }

    private long _lastRightClickTick;

    private List<GlassMenu.Entry> ItemMenu(StatusItem item)
    {
        if (IsSnowAirToolItem(item)) return SnowAirToolMenu(item);
        if (item.Key.StartsWith("glint:", StringComparison.Ordinal))
            return Menu(
                Item("Unpin from the Menu Bar", () => GlintMetricsService.SetPinned(item.Key.Substring(6), false)),
                null,
                Item("Move Left", () => MoveBy(item, -1)),
                Item("Move Right", () => MoveBy(item, 1)));
        var entries = new List<GlassMenu.Entry>();
        if (item.Key == "input")
        {
            entries.AddRange(BuildInputMenuEntries());
            entries.Add(null);
        }
        entries.Add(Item("Move Left", () => MoveBy(item, -1)));
        entries.Add(Item("Move Right", () => MoveBy(item, 1)));
        entries.Add(null);
        entries.Add(Item("Hide in Menu Bar", () => Hide(item.Key)));
        return entries;
    }

    private List<StatusItem> Visible() => _statusItems.Where(i => RightPanel.Children.Contains(i.Button)).OrderBy(i => RightPanel.Children.IndexOf(i.Button)).ToList();

    private void ApplyItemLayout()
    {
        var hidden = new HashSet<string>(S.MenuBarHidden ?? new());
        var order = S.MenuBarOrder ?? new();
        var ordered = _statusItems.OrderBy(i =>
        {
            double k = order.IndexOf(i.Key);
            // The Widget Center button, not yet in a saved order, goes just before the Control Center.
            if (k < 0 && i.Key == "widgets") { int cc = order.IndexOf("controlcenter"); if (cc >= 0) return cc - 0.5; }
            return k < 0 ? 1000 + _statusItems.IndexOf(i) : k;
        }).ToList();

        var panel = RightPanel.Children;
        foreach (var i in _statusItems) panel.Remove(i.Button);
        panel.Remove(_overflowButton);
        int pos = panel.IndexOf(BackgroundButton) + 1;
        panel.Insert(pos++, _overflowButton);
        foreach (var i in ordered) if (!hidden.Contains(i.Key)) panel.Insert(pos++, i.Button);
        UpdateOverflowButton();
    }

    /// <summary>The button for the hidden items shows only while one of them has something to show (a microphone item, say, only exists while it is in use).</summary>
    private void UpdateOverflowButton()
    {
        if (_overflowButton == null) return;
        _overflowButton.Visibility = HiddenNow().Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<(string Key, string Name, string Glyph, Action Open)> HiddenNow()
    {
        var hidden = S.MenuBarHidden ?? new();
        return _statusItems.Where(i => hidden.Contains(i.Key) && i.Button.Visibility == Visibility.Visible)
            .Select(i => (i.Key, i.Name, i.Glyph, i.Open)).ToList();
    }

    private void SaveLayout()
    {
        var hidden = S.MenuBarHidden ?? new();
        S.MenuBarOrder = Visible().Select(i => i.Key).Concat(_statusItems.Where(i => hidden.Contains(i.Key)).Select(i => i.Key)).ToList();
        SettingsStore.Save(raiseEvent: false);
        ItemsChanged?.Invoke();
    }

    private void Hide(string key)
    {
        var list = new List<string>(S.MenuBarHidden ?? new());
        if (!list.Contains(key)) list.Add(key);
        S.MenuBarHidden = list;
        SaveLayout();
    }

    private void Show(string key)
    {
        S.MenuBarHidden = (S.MenuBarHidden ?? new()).Where(k => k != key).ToList();
        SaveLayout();
    }

    private void MoveBy(StatusItem item, int delta)
    {
        var list = Visible();
        int i = list.IndexOf(item), j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count) return;
        var panel = RightPanel.Children;
        int target = panel.IndexOf(list[j].Button);
        panel.Remove(item.Button);
        panel.Insert(target, item.Button);
        SaveLayout();
    }

    // ---------- dragging ----------
    private void DragMove(StatusItem item, MouseEventArgs e)
    {
        if (_dragCandidate != item || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(RightPanel);
        if (!_dragMoved)
        {
            if (Math.Abs(p.X - _dragStart.X) < 6) return;
            _dragMoved = true;
            _popup?.CloseMenu();
            _openMenu?.CloseMenu();
            item.Button.CaptureMouse();
            item.Button.Opacity = 0.55;
        }

        var panel = RightPanel.Children;
        var others = Visible().Where(i => i != item && i.Button.Visibility == Visibility.Visible).ToList();
        int before = others.Count(o => o.Button.TranslatePoint(new Point(o.Button.ActualWidth / 2, 0), RightPanel).X < p.X);
        // past the last item: before the clock, or at the end while the clock sits in the middle of the bar
        int target = before < others.Count ? panel.IndexOf(others[before].Button)
            : panel.Contains(ClockButton) ? panel.IndexOf(ClockButton) : panel.Count;
        int cur = panel.IndexOf(item.Button);
        if (target > cur) target--;
        if (target == cur) return;
        panel.Remove(item.Button);
        panel.Insert(target, item.Button);
        RightPanel.UpdateLayout();
    }

    private void DragEnd(StatusItem item, MouseButtonEventArgs e)
    {
        bool moved = _dragMoved && _dragCandidate == item;
        _dragCandidate = null;
        _dragMoved = false;
        if (!moved) return;
        item.Button.Opacity = 1;
        item.Button.ReleaseMouseCapture();
        if (e != null) e.Handled = true;
        SaveLayout();
    }

    private Point AnchorPoint(Button owner)
    {
        var anchor = PresentationSource.FromVisual(owner) != null ? owner : _overflowButton;
        return anchor.PointToScreen(new Point(0, ActualHeight));
    }
}
