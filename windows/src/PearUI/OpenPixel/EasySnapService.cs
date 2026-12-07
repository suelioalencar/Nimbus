using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PearUI.Core;
using PearUI.Native;
using PearUI.Themes;
using Forms = System.Windows.Forms;

namespace PearUI.OpenPixel;

/// <summary>
/// PowerToys FancyZones-style per-monitor window snapping on Shift + Drag.
/// Uses Win32 WinEvent hooks so idle CPU usage is zero.
/// </summary>
public sealed class EasySnapService : IDisposable
{
    public static EasySnapService Instance { get; } = new();

    public static readonly string[] Presets =
    {
        "PriorityGrid", "Columns2", "Columns3", "Grid2x2", "FocusCenter", "Rows2",
    };

    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const int VK_SHIFT = 0x10;
    private const double ZoneGapDip = 10.0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly Win32.WinEventDelegate _winEventProc;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    private IntPtr _hook;
    private DispatcherTimer _pollTimer;
    private DispatcherTimer _snapAnimTimer;
    private EasySnapOverlayWindow _overlay;

    private IntPtr _draggingHwnd;
    private string _activeMonitorDevice;
    private string _activeOverlayPreset;
    private Win32.RECT _activeWorkArea;
    private double _activeScale = 1.0;
    private List<Win32.RECT> _currentZones = new();
    private int _hoveredZoneIndex = -1;

    /// <summary>Active layout preset name (one of <see cref="Presets"/>).</summary>
    public string ActivePreset
    {
        get => NormalizePreset(SettingsStore.Current.OpenPixelEasySnapPreset);
        set
        {
            string norm = NormalizePreset(value);
            if (string.Equals(SettingsStore.Current.OpenPixelEasySnapPreset, norm, StringComparison.Ordinal)) return;
            SettingsStore.Current.OpenPixelEasySnapPreset = norm;
            SettingsStore.Save();
        }
    }

    private EasySnapService()
    {
        _winEventProc = OnWinEvent;
    }

    public void Start()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Start);
            return;
        }

        if (_hook != IntPtr.Zero) return;

        _pollTimer ??= new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _pollTimer.Tick -= OnPollTick;
        _pollTimer.Tick += OnPollTick;

        _hook = Win32.SetWinEventHook(
            EVENT_SYSTEM_MOVESIZESTART,
            EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
    }

    public void Stop()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Stop);
            return;
        }

        if (_hook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }

        _pollTimer?.Stop();
        _snapAnimTimer?.Stop();
        _draggingHwnd = IntPtr.Zero;
        _hoveredZoneIndex = -1;
        HideOverlay();
        try { _overlay?.Close(); } catch { }
        _overlay = null;
    }

    public void Dispose() => Stop();

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != Win32.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero)
            return;

        if (eventType == EVENT_SYSTEM_MOVESIZESTART)
        {
            if (!IsSnappableWindow(hwnd)) return;
            _snapAnimTimer?.Stop();
            _draggingHwnd = hwnd;
            _hoveredZoneIndex = -1;
            _activeMonitorDevice = null;
            _pollTimer?.Start();
        }
        else if (eventType == EVENT_SYSTEM_MOVESIZEEND)
        {
            if (_draggingHwnd == IntPtr.Zero) return;
            if (hwnd != _draggingHwnd && !Win32.IsWindow(_draggingHwnd))
            {
                ResetDragState();
                return;
            }
            if (hwnd != _draggingHwnd) return;

            _pollTimer?.Stop();

            bool shouldSnap = _overlay != null
                && _overlay.IsVisible
                && _hoveredZoneIndex >= 0
                && _hoveredZoneIndex < _currentZones.Count
                && IsShiftHeld()
                && SettingsStore.Current.OpenPixelEasySnapEnabled;

            Win32.RECT targetZone = shouldSnap ? _currentZones[_hoveredZoneIndex] : default;
            IntPtr targetHwnd = _draggingHwnd;

            ResetDragState();

            if (shouldSnap)
                SnapWindowSmoothly(targetHwnd, targetZone);
        }
    }

    private void OnPollTick(object sender, EventArgs e)
    {
        if (_draggingHwnd == IntPtr.Zero || !Win32.IsWindow(_draggingHwnd))
        {
            ResetDragState();
            return;
        }

        if (!SettingsStore.Current.OpenPixelEasySnapEnabled || !IsShiftHeld())
        {
            _hoveredZoneIndex = -1;
            HideOverlay();
            return;
        }

        if (!Win32.GetCursorPos(out var pt))
            return;

        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        string preset = NormalizePreset(ActivePreset);

        if (_overlay == null || !_overlay.IsLoaded)
            _overlay = new EasySnapOverlayWindow();

        if (!string.Equals(_activeMonitorDevice, screen.DeviceName, StringComparison.Ordinal) ||
            !string.Equals(_activeOverlayPreset, preset, StringComparison.Ordinal) ||
            !_overlay.IsVisible)
        {
            _activeMonitorDevice = screen.DeviceName;
            _activeOverlayPreset = preset;
            _activeScale = Win32.GetScaleForScreen(screen);
            var wa = screen.WorkingArea;
            _activeWorkArea = new Win32.RECT(wa.Left, wa.Top, wa.Right, wa.Bottom);
            _currentZones = ComputeZones(_activeWorkArea, _activeScale, preset);
            _hoveredZoneIndex = -1;
            _overlay.ShowZones(_activeWorkArea, _activeScale, _currentZones, _hoveredZoneIndex);
        }

        int hit = HitTestZone(pt.X, pt.Y, _currentZones);
        if (hit != _hoveredZoneIndex)
        {
            _hoveredZoneIndex = hit;
            _overlay.SetHighlight(_hoveredZoneIndex);
        }
    }

    private void ResetDragState()
    {
        _pollTimer?.Stop();
        _draggingHwnd = IntPtr.Zero;
        _hoveredZoneIndex = -1;
        _activeMonitorDevice = null;
        HideOverlay();
    }

    private void HideOverlay()
    {
        if (_overlay != null && _overlay.IsVisible)
            _overlay.Hide();
    }

    private static bool IsShiftHeld() => (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

    private bool IsSnappableWindow(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd)) return false;
        if (hwnd == Win32.GetShellWindow()) return false;
        if (Win32.IsCloaked(hwnd)) return false;

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownPid) return false;

        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        if ((style & Win32.WS_CHILD) != 0) return false;

        string cls = Win32.GetClass(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        if (!Win32.GetWindowRect(hwnd, out var r) || r.Width <= 40 || r.Height <= 40)
            return false;

        return true;
    }

    private static string NormalizePreset(string preset)
    {
        foreach (string p in Presets)
            if (string.Equals(p, preset, StringComparison.OrdinalIgnoreCase))
                return p;
        return Presets[0];
    }

    private static List<Win32.RECT> ComputeZones(Win32.RECT wa, double scale, string preset)
    {
        int gap = Math.Max(4, (int)Math.Round(ZoneGapDip * scale));
        int x0 = wa.Left + gap;
        int y0 = wa.Top + gap;
        int availW = Math.Max(100, wa.Width - gap * 2);
        int availH = Math.Max(100, wa.Height - gap * 2);

        var zones = new List<Win32.RECT>();

        switch (preset)
        {
            case "Columns2":
                AddVerticalColumns(zones, x0, y0, availW, availH, gap, 0.5, 0.5);
                break;

            case "Columns3":
                AddVerticalColumns(zones, x0, y0, availW, availH, gap, 1.0 / 3, 1.0 / 3, 1.0 / 3);
                break;

            case "FocusCenter":
                AddVerticalColumns(zones, x0, y0, availW, availH, gap, 0.20, 0.60, 0.20);
                break;

            case "Rows2":
            {
                int rowH = (availH - gap) / 2;
                zones.Add(new Win32.RECT(x0, y0, x0 + availW, y0 + rowH));
                zones.Add(new Win32.RECT(x0, y0 + rowH + gap, x0 + availW, y0 + availH));
                break;
            }

            case "Grid2x2":
            {
                int colW = (availW - gap) / 2;
                int rowH = (availH - gap) / 2;
                int x1 = x0 + colW + gap;
                int y1 = y0 + rowH + gap;
                zones.Add(new Win32.RECT(x0, y0, x0 + colW, y0 + rowH));
                zones.Add(new Win32.RECT(x1, y0, x0 + availW, y0 + rowH));
                zones.Add(new Win32.RECT(x0, y1, x0 + colW, y0 + availH));
                zones.Add(new Win32.RECT(x1, y1, x0 + availW, y0 + availH));
                break;
            }

            case "PriorityGrid":
            default:
                AddVerticalColumns(zones, x0, y0, availW, availH, gap, 0.25, 0.50, 0.25);
                break;
        }

        return zones;
    }

    private static void AddVerticalColumns(List<Win32.RECT> zones, int x0, int y0, int availW, int availH, int gap, params double[] weights)
    {
        int totalInnerGap = gap * Math.Max(0, weights.Length - 1);
        int usableW = Math.Max(weights.Length * 40, availW - totalInnerGap);
        int curX = x0;
        for (int i = 0; i < weights.Length; i++)
        {
            int w = (i == weights.Length - 1)
                ? (x0 + availW) - curX
                : (int)Math.Round(usableW * weights[i]);
            zones.Add(new Win32.RECT(curX, y0, curX + w, y0 + availH));
            curX += w + gap;
        }
    }

    private static int HitTestZone(int px, int py, List<Win32.RECT> zones)
    {
        for (int i = 0; i < zones.Count; i++)
        {
            var r = zones[i];
            if (px >= r.Left && px <= r.Right && py >= r.Top && py <= r.Bottom)
                return i;
        }

        // If cursor sits in a gap between zones, snap to the closest zone center
        int best = -1;
        double bestDist = double.MaxValue;
        for (int i = 0; i < zones.Count; i++)
        {
            var r = zones[i];
            double cx = (r.Left + r.Right) * 0.5;
            double cy = (r.Top + r.Bottom) * 0.5;
            double dx = px - cx;
            double dy = py - cy;
            double d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    private void SnapWindowSmoothly(IntPtr hwnd, Win32.RECT targetFrame)
    {
        if (!Win32.IsWindow(hwnd)) return;
        if (Win32.IsZoomed(hwnd))
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

        Win32.GetWindowRect(hwnd, out var winRect);
        var startFrame = Win32.GetFrameBounds(hwnd);

        int insetL = Math.Max(0, startFrame.Left - winRect.Left);
        int insetT = Math.Max(0, startFrame.Top - winRect.Top);
        int insetR = Math.Max(0, winRect.Right - startFrame.Right);
        int insetB = Math.Max(0, winRect.Bottom - startFrame.Bottom);

        int endX = targetFrame.Left - insetL;
        int endY = targetFrame.Top - insetT;
        int endW = Math.Max(120, targetFrame.Width + insetL + insetR);
        int endH = Math.Max(80, targetFrame.Height + insetT + insetB);

        int startX = winRect.Left;
        int startY = winRect.Top;
        int startW = winRect.Width;
        int startH = winRect.Height;

        _snapAnimTimer?.Stop();

        const int totalSteps = 7;
        int step = 0;
        _snapAnimTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(14),
        };
        _snapAnimTimer.Tick += (_, _) =>
        {
            if (!Win32.IsWindow(hwnd))
            {
                _snapAnimTimer.Stop();
                return;
            }

            step++;
            double t = Math.Clamp((double)step / totalSteps, 0, 1);
            double ease = 1.0 - Math.Pow(1.0 - t, 3);

            int curX = (int)Math.Round(startX + (endX - startX) * ease);
            int curY = (int)Math.Round(startY + (endY - startY) * ease);
            int curW = (int)Math.Round(startW + (endW - startW) * ease);
            int curH = (int)Math.Round(startH + (endH - startH) * ease);

            Win32.SetWindowPos(hwnd, IntPtr.Zero, curX, curY, curW, curH, Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);

            if (step >= totalSteps)
                _snapAnimTimer.Stop();
        };
        _snapAnimTimer.Start();
    }

    private sealed class EasySnapOverlayWindow : Window
    {
        private readonly Canvas _canvas = new();
        private readonly List<(Border Box, TextBlock Badge)> _zoneBoxes = new();

        public EasySnapOverlayWindow()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            IsHitTestVisible = false;
            Content = _canvas;
        }

        private IntPtr Handle => new WindowInteropHelper(this).Handle;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Win32.AddExStyle(Handle, Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW);
        }

        public void ShowZones(Win32.RECT workArea, double scale, List<Win32.RECT> zones, int highlightIdx)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = workArea.Left / scale;
            Top = workArea.Top / scale;
            Width = workArea.Width / scale;
            Height = workArea.Height / scale;

            _canvas.Children.Clear();
            _zoneBoxes.Clear();

            for (int i = 0; i < zones.Count; i++)
            {
                var z = zones[i];
                var badge = new TextBlock
                {
                    Text = (i + 1).ToString(),
                    FontSize = 20,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var badgePill = new Border
                {
                    Width = 42,
                    Height = 42,
                    CornerRadius = new CornerRadius(21),
                    Background = new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = badge,
                };
                var box = new Border
                {
                    Width = Math.Max(10, z.Width / scale),
                    Height = Math.Max(10, z.Height / scale),
                    CornerRadius = new CornerRadius(14),
                    Child = badgePill,
                };

                Canvas.SetLeft(box, (z.Left - workArea.Left) / scale);
                Canvas.SetTop(box, (z.Top - workArea.Top) / scale);
                _canvas.Children.Add(box);
                _zoneBoxes.Add((box, badge));
            }

            SetHighlight(highlightIdx);

            if (!IsVisible) Show();
            if (Handle != IntPtr.Zero)
            {
                Win32.SetWindowPos(
                    Handle,
                    Win32.HWND_TOPMOST,
                    workArea.Left,
                    workArea.Top,
                    workArea.Width,
                    workArea.Height,
                    Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
            }
        }

        public void SetHighlight(int highlightIdx)
        {
            Color accent = ThemeManager.Accent;
            var normalBg = new SolidColorBrush(Color.FromArgb(0x46, 0x16, 0x1A, 0x24));
            var normalBorder = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            var activeBg = new SolidColorBrush(Color.FromArgb(0x58, accent.R, accent.G, accent.B));

            for (int i = 0; i < _zoneBoxes.Count; i++)
            {
                bool active = i == highlightIdx;
                var (box, badge) = _zoneBoxes[i];
                if (active)
                {
                    box.Background = activeBg;
                    box.SetResourceReference(Border.BorderBrushProperty, "Brush.Accent");
                    box.BorderThickness = new Thickness(2.5);
                    badge.Opacity = 1.0;
                }
                else
                {
                    box.Background = normalBg;
                    box.BorderBrush = normalBorder;
                    box.BorderThickness = new Thickness(1.5);
                    badge.Opacity = 0.72;
                }
            }
        }
    }
}
