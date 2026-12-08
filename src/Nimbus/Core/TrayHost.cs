using System.Runtime.InteropServices;
using System.Windows.Threading;
using Nimbus.Native;

namespace Nimbus.Core;

/// <summary>
/// Receives the notification-area (tray) icons of every app, the way alternative taskbars do (RetroBar / ManagedShell).
///
/// Programs add their tray icon with Shell_NotifyIcon, which sends WM_COPYDATA to the first top-level window of class "Shell_TrayWnd".
/// Nimbus registers its own invisible "Shell_TrayWnd" above Explorer's, reads each message, and passes every one of them on to Explorer,
/// so Explorer keeps working exactly as before. Knowing an icon's window, id and callback message lets Nimbus click it the way the
/// taskbar does: OneDrive then opens its own flyout instead of its folder, and asks Nimbus (Shell_NotifyIconGetRect) where to put it.
/// </summary>
public sealed class TrayHost
{
    public static TrayHost Instance { get; } = new();

    public sealed class Icon
    {
        public IntPtr Hwnd;
        public uint Id;
        public Guid Guid;
        public uint CallbackMessage;
        public uint Version;
        public string Tip = "";
        public uint Pid;
        public string ExePath;
        public bool Hidden;
    }

    private const int WM_COPYDATA = 0x004A;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 1, NIF_TIP = 4, NIF_STATE = 8, NIF_GUID = 0x20;
    private const uint NIS_HIDDEN = 1;
    private const int TrayMagic = 0x34753423;
    private const uint NIN_SELECT = 0x0400, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    // What Shell_NotifyIcon puts in the WM_COPYDATA: handles are 32-bit there, also from 64-bit programs.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA32
    {
        public uint cbSize, hWnd, uID, uFlags, uCallbackMessage, hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public uint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHELLTRAYDATA { public int dwMagic; public uint dwMessage; public NOTIFYICONDATA32 nid; }

    // Shell_NotifyIconGetRect's question (WM_COPYDATA with dwData = 3).
    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER_MSG { public int dwMagic; public int dwMessage; public int cbSize; public int dwPadding; public ulong hWnd; public uint uID; public Guid guidItem; }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private static readonly uint TaskbarCreated = Win32.RegisterWindowMessage("TaskbarCreated");

    private readonly WndProcDelegate _proc;
    private IntPtr _hwnd;
    private DispatcherTimer _keepFirst;
    private readonly List<Icon> _icons = new();
    private readonly object _lock = new();

    /// <summary>Where each program's icon sits on the bar (screen pixels), so its flyout opens under it.</summary>
    private readonly Dictionary<string, Win32.RECT> _anchors = new(StringComparer.OrdinalIgnoreCase);

    public event Action Changed;

    private TrayHost() => _proc = WndProc;

    public bool Running => _hwnd != IntPtr.Zero;

    public IReadOnlyList<Icon> Icons { get { lock (_lock) return _icons.ToList(); } }

    /// <summary>Explorer's own taskbar window (never ours), for code that hides the taskbar or asks for its state.</summary>
    public static IntPtr ExplorerTray()
    {
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, "Shell_TrayWnd", null)) != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(h, out uint pid);
            if (pid != (uint)Environment.ProcessId) return h;
        }
        return IntPtr.Zero;
    }

    public void Start()
    {
        if (_hwnd != IntPtr.Zero) return;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null), lpszClassName = "Shell_TrayWnd",
        };
        RegisterClassEx(ref wc);   // fails harmlessly if already registered in this process
        const uint WS_POPUP = 0x80000000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x08000000;
        _hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE, "Shell_TrayWnd", "", WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return;
        KeepFirst();

        // Programs keep a window that can be found first among the "Shell_TrayWnd"s; keep ours ahead of Explorer's.
        _keepFirst = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _keepFirst.Tick += (_, _) => KeepFirst();
        _keepFirst.Start();

        // Every program re-adds its tray icon when it hears "TaskbarCreated": that is how Nimbus learns the icons already there.
        AnnounceTaskbar();
    }

    /// <summary>
    /// "TaskbarCreated" to every top-level window, and also to the message-only windows: many tray icons (Phone Link, Electron apps…)
    /// belong to a message-only window, which a broadcast never reaches.
    /// </summary>
    private static void AnnounceTaskbar()
    {
        SendNotifyMessage(HWND_BROADCAST, TaskbarCreated, IntPtr.Zero, IntPtr.Zero);
        IntPtr h = IntPtr.Zero;
        int n = 0;
        while ((h = FindWindowEx(new IntPtr(-3) /*HWND_MESSAGE*/, h, null, null)) != IntPtr.Zero && n++ < 2000)
        {
            Win32.GetWindowThreadProcessId(h, out uint pid);
            if (pid != (uint)Environment.ProcessId) PostMessage(h, TaskbarCreated, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void Stop()
    {
        _keepFirst?.Stop();
        if (_hwnd == IntPtr.Zero) return;
        DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        lock (_lock) _icons.Clear();
        // Let every program register its icon with Explorer again (it already has them, so nothing changes for it).
        AnnounceTaskbar();
    }

    private void KeepFirst()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null) == _hwnd) return;
        Win32.SetWindowPos(_hwnd, new IntPtr(-1) /*HWND_TOPMOST*/, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /*NOSIZE|NOMOVE|NOACTIVATE*/);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
        {
            try
            {
                var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                long kind = cds.dwData.ToInt64();
                if (kind == 1 && cds.lpData != IntPtr.Zero && cds.cbData >= 32)
                {
                    // Older programs send a shorter structure: copy what they sent into a full-size, zeroed one before reading it.
                    int full = Marshal.SizeOf<SHELLTRAYDATA>();
                    IntPtr buf = Marshal.AllocHGlobal(full);
                    try
                    {
                        var zero = new byte[full];
                        Marshal.Copy(zero, 0, buf, full);
                        var bytes = new byte[Math.Min(cds.cbData, full)];
                        Marshal.Copy(cds.lpData, bytes, 0, bytes.Length);
                        Marshal.Copy(bytes, 0, buf, bytes.Length);
                        Record(buf);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                else if (kind == 3 && cds.lpData != IntPtr.Zero && cds.cbData >= Marshal.SizeOf<NOTIFYICONIDENTIFIER_MSG>()
                         && AnswerRect(cds.lpData, out IntPtr answer))
                    return answer;
            }
            catch { }
            return Forward(msg, wParam, lParam);
        }
        // Everything else meant for the taskbar (app bars, hot keys…) goes to Explorer too.
        if (msg >= 0x0400 && msg < 0xC000) return Forward(msg, wParam, lParam);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static IntPtr Forward(uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr explorer = ExplorerTray();
        if (explorer == IntPtr.Zero) return IntPtr.Zero;
        SendMessageTimeout(explorer, msg, wParam, lParam, 0x0002 /*SMTO_ABORTIFHUNG*/, 3000, out IntPtr result);
        return result;
    }

    private void Record(IntPtr data)
    {
        var d = Marshal.PtrToStructure<SHELLTRAYDATA>(data);
        if (d.dwMagic != TrayMagic) return;
        var n = d.nid;
        IntPtr owner = new((int)n.hWnd);
        bool byGuid = (n.uFlags & NIF_GUID) != 0 && n.guidItem != Guid.Empty;
        bool changed = false;
        lock (_lock)
        {
            var icon = _icons.FirstOrDefault(i => byGuid ? i.Guid == n.guidItem : i.Hwnd == owner && i.Id == n.uID);
            switch (d.dwMessage)
            {
                case NIM_ADD:
                case NIM_MODIFY:
                    if (icon == null)
                    {
                        icon = new Icon { Hwnd = owner, Id = n.uID, Guid = byGuid ? n.guidItem : Guid.Empty };
                        Win32.GetWindowThreadProcessId(owner, out icon.Pid);
                        icon.ExePath = Win32.GetProcessPath(icon.Pid);
                        _icons.Add(icon);
                    }
                    icon.Hwnd = owner;
                    if ((n.uFlags & NIF_MESSAGE) != 0) icon.CallbackMessage = n.uCallbackMessage;
                    if ((n.uFlags & NIF_TIP) != 0) icon.Tip = n.szTip ?? "";
                    if ((n.uFlags & NIF_STATE) != 0 && (n.dwStateMask & NIS_HIDDEN) != 0) icon.Hidden = (n.dwState & NIS_HIDDEN) != 0;
                    changed = true;
                    break;
                case NIM_DELETE:
                    if (icon != null) { _icons.Remove(icon); changed = true; }
                    break;
                case NIM_SETVERSION:
                    if (icon != null) icon.Version = n.uVersion;
                    break;
            }
            _icons.RemoveAll(i => !IsWindow(i.Hwnd));
        }
        if (changed) { Changed?.Invoke(); Dump(); }
    }

    /// <summary>Shell_NotifyIconGetRect: an icon pinned to the bar answers with its place on the bar; the rest is Explorer's business.</summary>
    private bool AnswerRect(IntPtr data, out IntPtr answer)
    {
        answer = IntPtr.Zero;
        var q = Marshal.PtrToStructure<NOTIFYICONIDENTIFIER_MSG>(data);
        if (q.dwMagic != TrayMagic) return false;
        Icon icon;
        lock (_lock)
            icon = _icons.FirstOrDefault(i => q.guidItem != Guid.Empty ? i.Guid == q.guidItem : (uint)i.Hwnd.ToInt64() == (uint)q.hWnd && i.Id == q.uID);
        if (icon?.ExePath == null) return false;
        Win32.RECT r;
        lock (_lock) if (!_anchors.TryGetValue(icon.ExePath, out r)) return false;
        answer = q.dwMessage == 1 ? MakeLong(r.Left, r.Top) : MakeLong(r.Right, r.Bottom);
        return true;
    }

    private static IntPtr MakeLong(int lo, int hi) => new((int)((ushort)lo | ((uint)(ushort)hi << 16)));

    /// <summary>The tray icon of the program at this path (a visible one first), or null when it has none.</summary>
    public Icon Find(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        lock (_lock)
        {
            var matches = _icons.Where(i => i.ExePath != null && TrayActivator.SameProgram(i.ExePath, exePath) && IsWindow(i.Hwnd)).ToList();
            return matches.FirstOrDefault(i => !i.Hidden) ?? matches.FirstOrDefault();
        }
    }

    /// <summary>
    /// Clicks the program's tray icon the way the taskbar does (left or right button), with its flyout anchored at
    /// <paramref name="anchor"/> (screen pixels, e.g. the icon on the bar). False when the program has no tray icon here.
    /// </summary>
    public bool Click(string exePath, Win32.RECT anchor, bool right = false) => Click(Find(exePath), anchor, right);

    /// <summary>The tray icon of a Store app, by its package family (e.g. Microsoft.YourPhone_8wekyb3d8bbwe): its programs live in
    /// ...\WindowsApps\Microsoft.YourPhone_&lt;version&gt;_&lt;arch&gt;__8wekyb3d8bbwe\.</summary>
    public Icon FindByFamily(string family)
    {
        if (string.IsNullOrEmpty(family)) return null;
        int cut = family.LastIndexOf('_');
        if (cut <= 0) return null;
        string name = family[..cut], publisher = family[(cut + 1)..];
        lock (_lock)
        {
            var matches = _icons.Where(i => i.ExePath != null && IsWindow(i.Hwnd)
                && i.ExePath.Contains(@"\WindowsApps\" + name + "_", StringComparison.OrdinalIgnoreCase)
                && i.ExePath.Contains("__" + publisher + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.FirstOrDefault(i => !i.Hidden) ?? matches.FirstOrDefault();
        }
    }

    public bool ClickFamily(string family, Win32.RECT anchor, bool right = false) => Click(FindByFamily(family), anchor, right);

    private static void Log(string line)
    {
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(SettingsStore.Folder, "tray-clicks.log"), $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
        catch { }
    }

    private bool Click(Icon icon, Win32.RECT anchor, bool right)
    {
        Log(icon == null ? "click: no tray icon" : $"click: {icon.ExePath} id={icon.Id} v={icon.Version} msg=0x{icon.CallbackMessage:X} hwndAlive={IsWindow(icon.Hwnd)} anchor={anchor.Left},{anchor.Top},{anchor.Right},{anchor.Bottom}");
        if (icon != null)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                IntPtr fg = Win32.GetForegroundWindow();
                Win32.GetWindowThreadProcessId(fg, out uint fp);
                Win32.GetWindowRect(fg, out var r);
                Log($"  after 0.7 s: foreground pid={fp} (icon pid={icon.Pid}) class={Win32.GetClass(fg)} rect={r.Left},{r.Top} {r.Width}x{r.Height}");
            };
            t.Start();
        }
        if (icon == null || icon.CallbackMessage == 0) return false;
        lock (_lock) _anchors[icon.ExePath] = anchor;
        try { Win32.AllowSetForegroundWindow((int)icon.Pid); } catch { }

        int x = (anchor.Left + anchor.Right) / 2, y = (anchor.Top + anchor.Bottom) / 2;
        if (icon.Version >= 4)
        {
            // NOTIFYICON_VERSION_4: wParam = where (x, y), lParam = event | icon id << 16.
            IntPtr where = MakeLong(x, y);
            IntPtr Ev(uint e) => new((int)((e & 0xFFFF) | (icon.Id << 16)));
            if (right)
            {
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(WM_RBUTTONDOWN));
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(WM_RBUTTONUP));
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(WM_CONTEXTMENU));
            }
            else
            {
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(WM_LBUTTONDOWN));
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(WM_LBUTTONUP));
                PostMessage(icon.Hwnd, icon.CallbackMessage, where, Ev(NIN_SELECT));
            }
        }
        else
        {
            // Older icons: wParam = icon id, lParam = the mouse message; the program reads the cursor position itself (it is on our icon).
            IntPtr id = new((int)icon.Id);
            PostMessage(icon.Hwnd, icon.CallbackMessage, id, new IntPtr(right ? WM_RBUTTONDOWN : WM_LBUTTONDOWN));
            PostMessage(icon.Hwnd, icon.CallbackMessage, id, new IntPtr(right ? WM_RBUTTONUP : WM_LBUTTONUP));
        }
        KeepFlyoutBelowBar(icon.Pid, anchor);
        return true;
    }

    /// <summary>
    /// Apps place their flyout as if the taskbar were at the bottom, so with the bar at the top it opened partly under the bar
    /// (OneDrive). For a moment after the click, the first window the app shows that reaches above the usable area is moved down to
    /// just below the bar, keeping its left edge.
    /// </summary>
    private static void KeepFlyoutBelowBar(uint pid, Win32.RECT anchor)
    {
        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if ((DateTime.UtcNow - started).TotalMilliseconds > 2500) { timer.Stop(); return; }
            IntPtr fg = Win32.GetForegroundWindow();
            Win32.GetWindowThreadProcessId(fg, out uint fpid);
            if (fpid != pid || !Win32.IsWindowVisible(fg) || !Win32.GetWindowRect(fg, out var r)) return;
            var work = Win32.GetMonitorInfoFor(fg).rcWork;
            if (r.Top >= work.Top) { timer.Stop(); return; }   // already clear of the bar
            if (r.Height > work.Height) { timer.Stop(); return; }   // a real window, not a flyout
            int y = work.Top + 6;
            int x = Math.Clamp(r.Left, work.Left, Math.Max(work.Left, work.Right - r.Width));
            Win32.SetWindowPos(fg, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010 /*NOSIZE|NOZORDER|NOACTIVATE*/);
            timer.Stop();
        };
        timer.Start();
    }

    /// <summary>For troubleshooting: the icons Nimbus knows, written to tray-icons.txt in the data folder.</summary>
    private void Dump()
    {
        try
        {
            var lines = Icons.Select(i => $"{i.ExePath} | id={i.Id} v={i.Version} msg=0x{i.CallbackMessage:X} hidden={i.Hidden} | {i.Tip}");
            System.IO.File.WriteAllLines(System.IO.Path.Combine(SettingsStore.Folder, "tray-icons.txt"), lines);
        }
        catch { }
    }
}
