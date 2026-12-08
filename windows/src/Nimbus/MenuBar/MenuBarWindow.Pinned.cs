using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Nimbus.Core;
using Nimbus.Native;
using Nimbus.Shell;

namespace Nimbus.MenuBar;

/// <summary>
/// Background/tray apps pinned to the bar (like pinning a tray icon on the Windows taskbar). They are not status items:
/// they are not in _statusItems, so the hide/reorder logic ignores them. They sit just before the clock.
/// </summary>
public partial class MenuBarWindow
{
    private readonly List<(string Key, Button Button)> _pinnedTray = new();

    private void OnPinnedTrayChanged() => Dispatcher.BeginInvoke(RebuildPinnedTrayButtons);

    private void RebuildPinnedTrayButtons()
    {
        foreach (var (_, b) in _pinnedTray) RightPanel.Children.Remove(b);
        _pinnedTray.Clear();
        foreach (var p in (SettingsStore.Current.PinnedTrayApps ?? new()).ToList())
        {
            var app = BackgroundAppManager.ToApp(p);
            var icon = new Image { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            ShellIcons.LoadInto(icon, app.Target != null ? AppCatalog.Instance.IconFor(app.Target) ?? app.IconSource : app.IconSource, 32);
            var button = new Button { Style = (Style)FindResource("BarButton"), Content = icon, ToolTip = app.Name + Environment.NewLine + "Shift+right-click: Unpin" };
            button.Click += (_, _) =>
            {
                // The button's place on screen (pixels): the app's flyout opens right under it.
                var tl = button.PointToScreen(new Point(0, 0));
                var br = button.PointToScreen(new Point(button.ActualWidth, button.ActualHeight));
                BackgroundAppManager.Open(app, new Win32.RECT((int)tl.X, (int)tl.Y, (int)br.X, (int)br.Y));
            };
            button.PreviewMouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                // Right-click shows the app's own tray menu, as on the Windows taskbar. Shift+right-click (or an app with no tray
                // icon right now) shows Nimbus's menu: Unpin, Quit.
                if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 && TrayHost.Instance.Running)
                {
                    var tl = button.PointToScreen(new Point(0, 0));
                    var br = button.PointToScreen(new Point(button.ActualWidth, button.ActualHeight));
                    var rect = new Win32.RECT((int)tl.X, (int)tl.Y, (int)br.X, (int)br.Y);
                    if (TrayHost.Instance.Click(app.ExePath, rect, right: true) || TrayHost.Instance.ClickFamily(app.Family, rect, right: true)) return;
                }
                OpenMenu(button, PinnedTrayMenu(app));
            };
            _pinnedTray.Add((BackgroundAppManager.KeyOf(app), button));
        }
        PlacePinnedTrayButtons();
    }

    /// <summary>Puts the pinned buttons right before the clock (or at the end while the clock is in the middle of the bar).</summary>
    private void PlacePinnedTrayButtons()
    {
        var panel = RightPanel.Children;
        foreach (var (_, b) in _pinnedTray) panel.Remove(b);
        int pos = panel.Contains(ClockButton) ? panel.IndexOf(ClockButton) : panel.Count;
        foreach (var (_, b) in _pinnedTray) panel.Insert(pos++, b);
    }

    private List<GlassMenu.Entry> PinnedTrayMenu(BackgroundApp app)
    {
        var entries = new List<GlassMenu.Entry>();
        string key = BackgroundAppManager.KeyOf(app);
        var live = BackgroundAppService.Instance.Apps.FirstOrDefault(a => BackgroundAppManager.KeyOf(a) == key);
        entries.Add(Item("Unpin from Menu Bar", () => BackgroundAppManager.SetPinned(app, false)));
        if (live != null)
            entries.Add(Item("Quit", () => _ = Task.Run(() =>
            {
                BackgroundAppManager.Quit(live);
                Thread.Sleep(400);
                BackgroundAppService.Instance.RefreshNow();
            })));
        return entries;
    }
}
