using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;
using Forms = System.Windows.Forms;

namespace Nimbus.Shell;

/// <summary>
/// The macOS app switcher in place of the Windows Alt+Tab.
///
/// Hold Alt and press Tab: a row of app icons appears in the middle of the screen with the next app selected. Keep pressing Tab
/// (Shift+Tab goes back) or use the arrow keys to move the selection; letting go of Alt switches to that app. While it is open,
/// Q quits the selected app, H hides it, and Esc closes the switcher without switching. A quick tap of Alt+Tab goes straight to
/// the app you used before, without the switcher appearing at all.
///
/// Like the Mac, it lists apps, not windows: an app with several windows is one icon (use Alt+` ... or the Dock to pick a window).
///
/// How: a low-level keyboard hook swallows Alt+Tab before Windows sees it. The hook only decides "mine or not" and hands the real
/// work to the UI thread, because Windows removes a hook that answers too slowly. Turned off: Alt+Tab is Windows' own again.
/// </summary>
public sealed class AppSwitcher : IDisposable
{
    public static AppSwitcher Instance { get; } = new();

    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
    private const uint VK_TAB = 0x09, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_ESCAPE = 0x1B, VK_LEFT = 0x25, VK_RIGHT = 0x27,
                       VK_H = 0x48, VK_Q = 0x51, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_MUTE_KEY = 0xE8;
    private const uint LLKHF_INJECTED = 0x10, LLKHF_ALTDOWN = 0x20;
    private static readonly UIntPtr OurKeys = new(0x50454152);   // 'PEAR': marks the keys we send ourselves, so the hook ignores them

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr extra; }

    /// <summary>For automated tests only: NIMBUS_TEST_INPUT=1 lets simulated key presses count as real ones.</summary>
    private static readonly bool TestInput = Environment.GetEnvironmentVariable("NIMBUS_TEST_INPUT") == "1";

    private readonly HookProc _proc;
    private IntPtr _hook;
    private volatile bool _active;                 // a switch is going on: Alt has been held since the first Tab
    private readonly DispatcherTimer _showTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private List<RunningApp> _apps = new();
    private int _index;
    private AppSwitcherWindow _window;

    private AppSwitcher()
    {
        _proc = Callback;
        _showTimer.Tick += (_, _) => { _showTimer.Stop(); ShowWindow(); };
    }

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = InputHookThread.Install(WH_KEYBOARD_LL, _proc);
    }

    public void Stop()
    {
        if (_hook != IntPtr.Zero) { InputHookThread.Uninstall(_hook); _hook = IntPtr.Zero; }
        _active = false;
        Application.Current?.Dispatcher.BeginInvoke(Close);
    }

    public void Dispose() => Stop();

    // ---------------------------------------------------------------- the keyboard hook
    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            bool ours = k.extra == OurKeys;
            bool simulated = (k.flags & LLKHF_INJECTED) != 0 && !TestInput;   // sent by another program: never ours to handle
            if (!ours && !simulated)
            {
                int msg = wParam.ToInt32();
                bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN, up = msg is WM_KEYUP or WM_SYSKEYUP;
                try { if (Handle(k, down, up)) return (IntPtr)1; } catch { }
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>Runs inside the keyboard hook: only cheap tests here. Returns true to swallow the key.</summary>
    private bool Handle(KBDLLHOOKSTRUCT k, bool down, bool up)
    {
        uint vk = k.vkCode;

        if (_active)
        {
            if (vk is VK_MENU or VK_LMENU or VK_RMENU)
            {
                if (up) { _active = false; Post(Commit); }   // Alt let go: switch. The key itself goes through to Windows as usual.
                return false;
            }
            if (vk is VK_TAB or VK_LEFT or VK_RIGHT)
            {
                if (down)
                {
                    int step = vk == VK_LEFT || (vk == VK_TAB && GetAsyncKeyState((int)VK_SHIFT) < 0) ? -1 : 1;
                    Post(() => Move(step));
                }
                return true;   // both the press and the release: the app in front must not see a Tab
            }
            if (vk is VK_Q or VK_H or VK_ESCAPE)
            {
                if (down)
                {
                    if (vk == VK_ESCAPE) { _active = false; Post(Cancel); }
                    else if (vk == VK_Q) Post(QuitSelected);
                    else Post(HideSelected);
                }
                return true;
            }
            return false;
        }

        // Ctrl+Shift+Esc opens Activity Monitor instead of the Windows Task Manager.
        if (vk == VK_ESCAPE && down && SettingsStore.Current.ActivityMonitorForTaskManager
            && GetAsyncKeyState((int)VK_CONTROL) < 0 && GetAsyncKeyState((int)VK_SHIFT) < 0 && GetAsyncKeyState((int)VK_MENU) >= 0)
        {
            Post(Nimbus.ActivityMonitor.ActivityMonitorWindow.ShowWindow);
            return true;
        }

        if (vk == VK_TAB && down && (k.flags & LLKHF_ALTDOWN) != 0
            && GetAsyncKeyState((int)VK_CONTROL) >= 0 && GetAsyncKeyState((int)VK_LWIN) >= 0 && GetAsyncKeyState((int)VK_RWIN) >= 0
            && SettingsStore.Current.MacAppSwitcher && !GameInFront())
        {
            _active = true;
            // Alt was already passed to the app in front. Releasing it alone would open that app's menu, so tell it Alt was used
            // with another key: a key that does nothing (0xE8), pressed and released while Alt is down.
            Win32.keybd_event((byte)VK_MUTE_KEY, 0, 0, OurKeys);
            Win32.keybd_event((byte)VK_MUTE_KEY, 0, Win32.KEYEVENTF_KEYUP, OurKeys);
            bool back = GetAsyncKeyState((int)VK_SHIFT) < 0;
            Post(() => Begin(back));
            return true;
        }
        return false;
    }

    private static void Post(Action a) => Application.Current?.Dispatcher.BeginInvoke(a);

    /// <summary>A full-screen window with no title bar (a game, a video): its keyboard is its own, so Alt+Tab stays Windows'.</summary>
    private static bool GameInFront()
    {
        try
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            long style = Win32.GetWindowLongPtr(fg, Win32.GWL_STYLE).ToInt64();
            if ((style & 0x00C00000L) == 0x00C00000L) return false;   // has a title bar
            if (!Win32.GetWindowRect(fg, out var r)) return false;
            var m = Win32.GetMonitorInfoFor(fg).rcMonitor;
            return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom
                   && !Win32.IsZoomed(fg) && Win32.GetClass(fg) is not ("Progman" or "WorkerW");
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- the switch (UI thread)
    private void Begin(bool back)
    {
        WindowTracker.Instance.Refresh();
        // Most recently used first: the order of the windows from front to back. The app in front is always first.
        var apps = WindowTracker.Instance.Apps.OrderBy(a => a.ZOrder).ToList();
        var front = WindowTracker.Instance.ForegroundApp;
        if (front != null)
        {
            int at = apps.FindIndex(a => a.Key == front.Key);
            if (at > 0) { var f = apps[at]; apps.RemoveAt(at); apps.Insert(0, f); }
        }
        if (apps.Count < 2) { _active = false; return; }   // nothing to switch to: leave the keys alone from here on

        _apps = apps;
        _index = back ? apps.Count - 1 : 1;
        // A quick tap of Alt+Tab goes straight to the other app: the switcher only shows if Alt is still down a moment later.
        _showTimer.Stop();
        _showTimer.Start();
    }

    private void Move(int step)
    {
        if (_apps.Count == 0) return;
        _index = ((_index + step) % _apps.Count + _apps.Count) % _apps.Count;
        if (_window == null && _showTimer.IsEnabled) { _showTimer.Stop(); ShowWindow(); }   // a second Tab: show it now
        _window?.Select(_index);
    }

    private void ShowWindow()
    {
        if (!_active || _apps.Count == 0) return;
        _window?.Close();
        _window = new AppSwitcherWindow(_apps, _index, ChooseByClick);
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }

    private void Commit()
    {
        _showTimer.Stop();
        var app = _index >= 0 && _index < _apps.Count ? _apps[_index] : null;
        Close();
        if (app != null) WindowTracker.ActivateApp(app);
    }

    private void Cancel()
    {
        _showTimer.Stop();
        Close();
    }

    private void ChooseByClick(int index)
    {
        _index = index;
        _active = false;   // Alt is still down, but the choice is made
        Commit();
    }

    private void QuitSelected()
    {
        if (_index < 0 || _index >= _apps.Count) return;
        WindowTracker.QuitApp(_apps[_index]);
        _apps.RemoveAt(_index);
        AfterRemoval();
    }

    private void HideSelected()
    {
        if (_index < 0 || _index >= _apps.Count) return;
        foreach (var w in _apps[_index].Windows) WindowTracker.Minimize(w.Hwnd);
    }

    private void AfterRemoval()
    {
        if (_apps.Count < 2) { _active = false; Cancel(); return; }
        if (_index >= _apps.Count) _index = _apps.Count - 1;
        _window?.Rebuild(_apps, _index);
    }

    private void Close()
    {
        try { _window?.Close(); } catch { }
        _window = null;
    }
}

/// <summary>The row of app icons in the middle of the screen.</summary>
internal sealed class AppSwitcherWindow : OverlayWindow
{
    private const double Tile = 92, Icon = 64;
    private readonly Action<int> _choose;
    private readonly WrapPanel _row = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _name = new() { FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly List<Border> _tiles = new();
    private int _selected;

    public AppSwitcherWindow(List<RunningApp> apps, int selected, Action<int> choose) : base(SurfaceKind.Popup, noActivate: true)
    {
        Title = "Nimbus App Switcher";
        FallbackCornerRadius = 22;
        SizeToContent = SizeToContent.WidthAndHeight;
        _choose = choose;
        _name.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        double s = Win32.GetScaleForScreen(screen);
        _row.MaxWidth = Math.Max(Tile * 4, screen.WorkingArea.Width / s * 0.86 - 40);

        var stack = new StackPanel { Margin = new Thickness(20, 18, 20, 14) };
        stack.Children.Add(_row);
        stack.Children.Add(_name);
        Content = stack;
        Rebuild(apps, selected);

        Loaded += (_, _) =>
        {
            double sc = DpiScale;
            int w = (int)Math.Ceiling(ActualWidth * sc), h = (int)Math.Ceiling(ActualHeight * sc);
            PlacePx(screen.WorkingArea.Left + (screen.WorkingArea.Width - w) / 2, screen.WorkingArea.Top + (screen.WorkingArea.Height - h) / 2, w, h);
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90)));
        };
    }

    public void Rebuild(List<RunningApp> apps, int selected)
    {
        _row.Children.Clear();
        _tiles.Clear();
        for (int i = 0; i < apps.Count; i++)
        {
            int index = i;
            var img = new Image { Width = Icon, Height = Icon, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            ShellIcons.LoadInto(img, AppCatalog.Instance.IconFor(apps[i].IconSource), ShellIcons.PixelsFor(Icon * 1.5));
            var tile = new Border
            {
                Width = Tile, Height = Tile, CornerRadius = new CornerRadius(16), Margin = new Thickness(2), Child = img,
                Background = Brushes.Transparent, Cursor = Cursors.Hand,
            };
            tile.MouseLeftButtonUp += (_, _) => _choose(index);
            _tiles.Add(tile);
            _row.Children.Add(tile);
        }
        Names = apps.Select(a => a.Name).ToList();
        Select(selected);
    }

    private List<string> Names = new();

    public void Select(int index)
    {
        _selected = index;
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (i == index) _tiles[i].SetResourceReference(Border.BackgroundProperty, "Brush.Hover");
            else _tiles[i].Background = Brushes.Transparent;
            _tiles[i].BorderThickness = new Thickness(i == index ? 1.5 : 0);
            if (i == index) _tiles[i].BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        }
        _name.Text = index >= 0 && index < Names.Count ? Names[index] : "";
    }
}
