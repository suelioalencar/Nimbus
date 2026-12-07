using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using PearUI.Native;

namespace PearUI.Core;

public sealed class AppWindow
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; set; }
    public uint Pid { get; init; }
    public bool Minimized { get; set; }
}

public sealed class RunningApp
{
    /// <summary>Grouping key: the AUMID if the window has one, otherwise the lower-cased exe path.</summary>
    public string Key { get; init; }
    public string Name { get; set; }
    public string ExePath { get; init; }
    public string Aumid { get; init; }
    public List<AppWindow> Windows { get; } = new();
    /// <summary>Z-order rank of the app's top window (0 = frontmost). Used to seed recency.</summary>
    public int ZOrder { get; set; }
    /// <summary>
    /// Where the icon comes from: the Apps-list entry when Windows knows this app id (Store apps, most apps),
    /// otherwise the program file. Some apps (e.g. Steam: "Valve.Steam.Client") use ids Windows can't resolve.
    /// </summary>
    public string IconSource
    {
        get
        {
            if (Aumid != null && (ExePath == null || Aumid.Contains('!') || AppCatalog.Instance.FindByAumid(Aumid) != null))
                return @"shell:AppsFolder\" + Aumid;

            // A Store app whose window has no app id (e.g. WhatsApp): its exe sits in the protected WindowsApps folder and has
            // no icon of its own, so take the icon of the app-list entry from the same package.
            if (ExePath != null)
            {
                string family = WindowTracker.PackageFamilyFromPath(ExePath);
                if (family != null)
                {
                    var entry = AppCatalog.Instance.Apps.FirstOrDefault(a => a.Aumid.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase));
                    if (entry != null) return entry.IconSource;
                }
            }
            return ExePath;
        }
    }
}

/// <summary>
/// Keeps track of top-level application windows (the same set Alt+Tab shows) and of the
/// foreground app. All events are raised on the UI thread.
/// </summary>
public sealed class WindowTracker : IDisposable
{
    public static WindowTracker Instance { get; } = new();

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow",
    };

    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly ConcurrentDictionary<string, string> _nameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Win32.WinEventDelegate _winEventProc; // keep alive for the native hook
    private readonly List<IntPtr> _hooks = new();
    private DispatcherTimer _timer;
    private string _lastSignature = "";

    public IReadOnlyList<RunningApp> Apps { get; private set; } = Array.Empty<RunningApp>();

    /// <summary>The last foreground window that does not belong to PearUI.</summary>
    public IntPtr ForegroundWindow { get; private set; }
    public RunningApp ForegroundApp { get; private set; }

    public event Action AppsChanged;
    public event Action ForegroundChanged;
    /// <summary>Raised when the foreground window moves or resizes (used by window controls).</summary>
    public event Action<IntPtr> ForegroundMoved;

    private WindowTracker()
    {
        _winEventProc = OnWinEvent;
    }

    public void Start()
    {
        if (_timer != null) return;
        Hook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND);
        Hook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND);
        Hook(Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_HIDE);
        Hook(Win32.EVENT_OBJECT_CLOAKED, Win32.EVENT_OBJECT_UNCLOAKED);   // virtual desktop switches
        Hook(Win32.EVENT_OBJECT_LOCATIONCHANGE, Win32.EVENT_OBJECT_LOCATIONCHANGE);
        Hook(Win32.EVENT_OBJECT_NAMECHANGE, Win32.EVENT_OBJECT_NAMECHANGE);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Efficiency.Interval(Poll.WindowTracker) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Efficiency.Changed += () => _timer.Interval = Efficiency.Interval(Poll.WindowTracker);
        Refresh();
        UpdateForeground(Win32.GetForegroundWindow());
    }

    private void Hook(uint min, uint max)
    {
        var h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _winEventProc, 0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    private DispatcherOperation _pendingRefresh;

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != Win32.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;

        switch (ev)
        {
            case Win32.EVENT_SYSTEM_FOREGROUND:
                UpdateForeground(hwnd);
                QueueRefresh();
                break;
            case Win32.EVENT_OBJECT_LOCATIONCHANGE:
                if (hwnd == ForegroundWindow) ForegroundMoved?.Invoke(hwnd);
                break;
            case Win32.EVENT_OBJECT_NAMECHANGE:
                if (hwnd == ForegroundWindow) ForegroundChanged?.Invoke();
                break;
            default:
                // Only top-level windows matter; ignore the flood of child-window events.
                if (Win32.GetAncestor(hwnd, 2 /*GA_ROOT*/) == hwnd) QueueRefresh();
                break;
        }
    }

    private void QueueRefresh()
    {
        if (_pendingRefresh != null && _pendingRefresh.Status == DispatcherOperationStatus.Pending) return;
        _pendingRefresh = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
    }

    private void UpdateForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownPid && !_ownApps.ContainsKey(hwnd)) return; // menus / popups of PearUI must not change the "active app"

        string cls = Win32.GetClass(hwnd);
        if (cls is "Progman" or "WorkerW" || hwnd == Win32.GetShellWindow())
        {
            ForegroundWindow = IntPtr.Zero;
            ForegroundApp = null;
        }
        else if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow"
                 or "XamlExplorerHostIslandWindow" or "ForegroundStaging" or "MultitaskingViewFrame")
        {
            return; // Start menu, search, Alt+Tab, etc.: keep the previous app
        }
        else
        {
            ForegroundWindow = hwnd;
            ForegroundApp = Describe(hwnd, pid);
        }
        ForegroundChanged?.Invoke();
    }

    /// <summary>Re-enumerates windows; raises AppsChanged if anything relevant changed.</summary>
    public void Refresh()
    {
        // Rebuilding the Dock, Stage Manager and menu bar mid-animation makes it stutter; the animation asks for a refresh when it ends.
        if (PearUI.WindowControls.WindowAnimator.IsPlaying) return;

        var apps = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!IsAppWindow(hwnd, out uint pid)) return true;
            var info = Describe(hwnd, pid);
            if (info == null) return true;
            if (!apps.TryGetValue(info.Key, out var app))
            {
                app = info;
                app.ZOrder = order.Count;
                apps[info.Key] = app;
                order.Add(info.Key);
            }
            app.Windows.Add(new AppWindow { Hwnd = hwnd, Pid = pid, Title = Win32.GetTitle(hwnd), Minimized = Win32.IsIconic(hwnd) });
            return true;
        }, IntPtr.Zero);

        // Stable ordering: order of first appearance is Z-order; sort by name to avoid jumping icons.
        var list = order.Select(k => apps[k]).OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        // Window handles (sorted, so a change of Z-order alone is not a change) let the Dock's window tiles follow windows that come and go.
        string sig = string.Join("|", list.Select(a => a.Key + ":" + a.Windows.Count + ":" + a.Windows.Count(w => w.Minimized)
            + ":" + string.Join(",", a.Windows.Select(w => w.Hwnd.ToInt64()).OrderBy(h => h))));
        Apps = list;
        if (sig != _lastSignature)
        {
            _lastSignature = sig;
            AppsChanged?.Invoke();
        }
    }

    /// <summary>A real, full-fledged app window (not a popup, menu, tooltip, splash or tiny tool window).</summary>
    public bool IsStageWindow(IntPtr hwnd)
    {
        if (!IsAppWindow(hwnd, out _)) return false;
        if (!Win32.IsIconic(hwnd)) // a minimized window reports a tiny placeholder size
        {
            Win32.GetWindowRect(hwnd, out var r);
            if (r.Width < 160 || r.Height < 100) return false;
        }

        // Dialogs and progress windows (file copy/download, Save As, credentials...) are not apps.
        string cls = Win32.GetClass(hwnd);
        if (cls is "#32770" or "OperationStatusWindow" or "Credential Dialog Xaml Host" or "NativeHWNDHost") return false;
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        const long WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000;
        return (style & (WS_MINIMIZEBOX | WS_MAXIMIZEBOX)) != 0; // a window that cannot be minimized or maximized is a dialog
    }

    private bool IsAppWindow(IntPtr hwnd, out uint pid)
    {
        pid = 0;
        if (!Win32.IsWindowVisible(hwnd)) return false;
        if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero) return false;
        long ex = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((ex & Win32.WS_EX_TOOLWINDOW) != 0 && (ex & Win32.WS_EX_APPWINDOW) == 0) return false;
        if ((ex & Win32.WS_EX_NOACTIVATE) != 0) return false;
        if (Win32.GetWindowTextLength(hwnd) == 0) return false;
        if (Win32.IsCloaked(hwnd)) return false;
        if (IgnoredClasses.Contains(Win32.GetClass(hwnd))) return false;
        Win32.GetWindowThreadProcessId(hwnd, out pid);
        return pid != _ownPid || _ownApps.ContainsKey(hwnd);
    }

    // PearUI's own windows are not apps of the list (menus and popups must not count), except the ones that say they are: Finder.
    private readonly ConcurrentDictionary<IntPtr, (string Exe, string Name)> _ownApps = new();   // window -> the program and name it stands for

    /// <summary>
    /// Makes one of PearUI's own windows count as an app, standing for <paramref name="exePath"/> (Finder stands for File Explorer, so it
    /// shows as running on that Dock icon, in the Alt+Tab switcher and in Mission Control, and can be switched back to).
    /// </summary>
    public void RegisterOwnWindow(IntPtr hwnd, string exePath, string name = "Finder")
    {
        if (hwnd == IntPtr.Zero || string.IsNullOrEmpty(exePath)) return;
        _ownApps[hwnd] = (exePath, name);
        QueueRefresh();
    }

    /// <summary>
    /// The system's "foreground changed" events skip PearUI's own windows, so a window registered with <see cref="RegisterOwnWindow"/> says
    /// itself when it comes to the front: the menu bar then shows it as the app in front.
    /// </summary>
    public void NotifyOwnActivated(IntPtr hwnd)
    {
        if (!_ownApps.ContainsKey(hwnd)) return;
        UpdateForeground(hwnd);
        QueueRefresh();
    }

    public void UnregisterOwnWindow(IntPtr hwnd)
    {
        if (_ownApps.TryRemove(hwnd, out _)) QueueRefresh();
    }

    /// <summary>Builds a RunningApp (without windows) describing which app owns a window.</summary>
    private RunningApp Describe(IntPtr hwnd, uint pid)
    {
        if (pid == _ownPid && _ownApps.TryGetValue(hwnd, out var own))
            return new RunningApp { Key = own.Exe.ToLowerInvariant(), ExePath = own.Exe, Name = own.Name };

        string exe = Win32.GetProcessPath(pid);
        string aumid = WindowProps.GetAppUserModelId(hwnd);

        // Store apps are hosted by ApplicationFrameHost: find the real app process inside the frame.
        if (exe != null && exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            uint childPid = 0;
            Win32.EnumChildWindows(hwnd, (child, _) =>
            {
                Win32.GetWindowThreadProcessId(child, out uint p);
                if (p != pid) { childPid = p; return false; }
                return true;
            }, IntPtr.Zero);
            if (childPid != 0) exe = Win32.GetProcessPath(childPid) ?? exe;
        }

        // Apps whose windows live in a helper process (Steam's steamwebhelper.exe, other CEF/Electron
        // helpers): use the program that started the helper for the icon, the name and Dock matching.
        exe = MainProgramFor(exe, pid);

        if (exe == null && aumid == null) return null;

        // One program = one app. Browsers (and other Chromium/Electron apps) give popups and installed web apps
        // their own app id although they run in the same program; keying by app id would make Stage Manager hide
        // the browser when you click a popup, and would show extra Dock icons. Only when the real program couldn't
        // be found (an unresolved Store-app frame) is the app id the identity.
        bool unresolvedFrame = exe == null || exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
        string key = !unresolvedFrame ? exe.ToLowerInvariant() : (aumid ?? exe.ToLowerInvariant());
        return new RunningApp { Key = key, ExePath = exe, Aumid = aumid, Name = ResolveName(aumid, exe) };
    }

    private readonly ConcurrentDictionary<uint, string> _mainProgramCache = new();

    private static bool IsHelper(string exe) =>
        exe != null && System.IO.Path.GetFileNameWithoutExtension(exe).Contains("helper", StringComparison.OrdinalIgnoreCase);

    /// <summary>For a helper process, walks up to the program that launched it (at most a few levels).</summary>
    private string MainProgramFor(string exe, uint pid)
    {
        if (!IsHelper(exe)) return exe;
        return _mainProgramCache.GetOrAdd(pid, _ =>
        {
            string current = exe;
            uint p = pid;
            for (int i = 0; i < 4 && IsHelper(current); i++)
            {
                p = Win32.GetParentPid(p);
                if (p == 0) break;
                string parent = Win32.GetProcessPath(p);
                if (parent == null || parent.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
            return IsHelper(current) ? exe : current;
        });
    }

    private string ResolveName(string aumid, string exe)
    {
        string cacheKey = aumid ?? exe;
        return _nameCache.GetOrAdd(cacheKey, _ =>
        {
            if (aumid != null)
            {
                var entry = AppCatalog.Instance.FindByAumid(aumid);
                if (entry != null) return entry.Name;
            }
            if (exe != null)
            {
                string file = Path.GetFileName(exe);
                if (file.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return "File Explorer";
                if (file.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase) ||
                    file.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase)) return "Terminal";
                var byExe = AppCatalog.Instance.FindByExe(exe);
                if (byExe != null) return byExe.Name;
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                    if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
                }
                catch { }
                return Path.GetFileNameWithoutExtension(exe);
            }
            return aumid;
        });
    }

    /// <summary>Does a running app belong to a pinned dock item?</summary>
    public static bool Matches(PinnedApp pin, RunningApp app)
    {
        if (pin == null || app == null) return false;
        if (app.Aumid != null && pin.Target != null &&
            pin.Target.Equals(@"shell:AppsFolder\" + app.Aumid, StringComparison.OrdinalIgnoreCase)) return true;

        string pinExe = pin.ExePath ?? (pin.Target != null && pin.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? pin.Target : null);
        if (pinExe != null && app.ExePath != null && string.Equals(Path.GetFullPath(pinExe), app.ExePath, StringComparison.OrdinalIgnoreCase))
            return true;

        // Store app pinned by AUMID, running window without AUMID: compare package family names.
        if (pin.Target != null && pin.Target.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase) && app.ExePath != null)
        {
            string aumid = pin.Target.Substring(@"shell:AppsFolder\".Length);
            int bang = aumid.IndexOf('!');
            string family = bang > 0 ? aumid[..bang] : null;
            string appFamily = PackageFamilyFromPath(app.ExePath);
            if (family != null && appFamily != null && family.Equals(appFamily, StringComparison.OrdinalIgnoreCase)) return true;

            // Desktop apps listed in AppsFolder by exe path or known-folder-relative path.
            string resolved = AppCatalog.ResolveAppsFolderPath(aumid);
            if (resolved != null && string.Equals(resolved, app.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Every running program (paths and Store package families), including ones with no visible window.</summary>
    public sealed class ProcessSnapshot
    {
        public readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Families = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Programs that own at least one (possibly hidden) titled window: tray apps that were "closed".</summary>
        public readonly HashSet<string> WindowedPaths = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> WindowedFamilies = new(StringComparer.OrdinalIgnoreCase);
    }

    public static ProcessSnapshot SnapshotProcesses()
    {
        var snap = new ProcessSnapshot();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                string path = Win32.GetProcessPath((uint)p.Id);
                if (path == null) continue;
                snap.Paths.Add(path);
                string family = PackageFamilyFromPath(path);
                if (family != null) snap.Families.Add(family);
            }
            catch { }
            finally { p.Dispose(); }
        }

        // Which processes still own a window (hidden is fine: that is how a tray app looks when it is "closed").
        var windowedPids = new HashSet<uint>();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero || Win32.GetWindowTextLength(hwnd) == 0) return true;
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            windowedPids.Add(pid);
            return true;
        }, IntPtr.Zero);
        foreach (uint pid in windowedPids)
        {
            string path = Win32.GetProcessPath(pid);
            if (path == null) continue;
            snap.WindowedPaths.Add(path);
            string family = PackageFamilyFromPath(path);
            if (family != null) snap.WindowedFamilies.Add(family);
        }
        return snap;
    }

    /// <summary>
    /// Installed apps that are running in the background (closed to the tray) and have no visible window,
    /// so the Dock can still show them, like macOS does.
    /// </summary>
    public static List<AppEntry> BackgroundApps(ProcessSnapshot snap, IReadOnlyList<RunningApp> running, IReadOnlyList<PinnedApp> pins)
    {
        var result = new List<AppEntry>();
        if (snap == null) return result;
        string own = Environment.ProcessPath;
        foreach (var a in AppCatalog.Instance.Apps)
        {
            try
            {
                if (a.Aumid.Contains("://")) continue;
                string aumidPath = AppCatalog.ResolveAppsFolderPath(a.Aumid);
                string exe = a.ExePath ?? aumidPath;
                if (exe != null && (exe.Equals(own, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(exe).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))) continue;

                int bang = a.Aumid.IndexOf('!');
                string family = bang > 0 ? a.Aumid[..bang] : null;
                bool windowed = (exe != null && snap.WindowedPaths.Contains(exe)) || (family != null && snap.WindowedFamilies.Contains(family));
                if (!windowed) continue;

                var probe = new PinnedApp { Name = a.Name, Target = a.Target, ExePath = exe };
                if (running.Any(r => Matches(probe, r))) continue;                  // it has a window: shown as a normal running app
                if (pins.Any(p => p.Target != null && (p.Target.Equals(a.Target, StringComparison.OrdinalIgnoreCase)
                        || Matches(p, new RunningApp { ExePath = exe, Aumid = a.Aumid })))) continue; // pinned: handled there
                result.Add(a);
            }
            catch { }
        }
        return result;
    }

    /// <summary>Is a pinned app running without any window (closed to the tray, like WhatsApp or Spotify)?</summary>
    public static bool IsRunningInBackground(PinnedApp pin, ProcessSnapshot snap)
    {
        if (pin == null || snap == null) return false;
        try
        {
            string pinExe = pin.ExePath ?? (pin.Target != null && pin.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? pin.Target : null);
            if (pinExe != null && snap.Paths.Contains(Path.GetFullPath(pinExe))) return true;

            const string prefix = @"shell:AppsFolder\";
            if (pin.Target != null && pin.Target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string aumid = pin.Target[prefix.Length..];
                int bang = aumid.IndexOf('!');
                if (bang > 0 && snap.Families.Contains(aumid[..bang])) return true;
                string resolved = AppCatalog.ResolveAppsFolderPath(aumid);
                if (resolved != null && snap.Paths.Contains(resolved)) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>C:\Program Files\WindowsApps\Name_1.2.3.0_x64__hash\app.exe → Name_hash</summary>
    public static string PackageFamilyFromPath(string exe)
    {
        const string marker = @"\WindowsApps\";
        int i = exe.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        string rest = exe[(i + marker.Length)..];
        int slash = rest.IndexOf('\\');
        if (slash < 0) return null;
        string folder = rest[..slash];
        int dbl = folder.IndexOf("__", StringComparison.Ordinal);
        int first = folder.IndexOf('_');
        if (dbl < 0 || first < 0) return null;
        return folder[..first] + "_" + folder[(dbl + 2)..];
    }

    /// <summary>True when the foreground window covers the whole monitor (games, videos, presentations).</summary>
    public bool IsFullScreenOn(Win32.RECT monitor) => FullScreenWindow(monitor) != IntPtr.Zero;

    /// <summary>The window that covers the whole monitor, or zero. The caller can tell a game from a video or a browser in F11.</summary>
    public IntPtr FullScreenWindow(Win32.RECT monitor)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Win32.GetShellWindow()) return IntPtr.Zero;
        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _ownPid) return IntPtr.Zero;
        string cls = Win32.GetClass(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd") return IntPtr.Zero;
        if (FullScreenGuard.IsCaptureOverlay(fg)) return IntPtr.Zero;   // a screenshot tool picking a region
        // A game in front counts as full screen whatever its window size is right now: it resizes several times on the way into full screen,
        // and anything of ours left on top at that moment makes it minimise itself.
        if (!Win32.IsIconic(fg) && GameDetector.IsGameProcess(fg)) return fg;
        // A window with a normal title bar is just a big window (WindowFitter shrinks it), not full screen.
        long style = Win32.GetWindowLongPtr(fg, Win32.GWL_STYLE).ToInt64();
        if ((style & 0x00C00000L) == 0x00C00000L) return IntPtr.Zero;
        Win32.GetWindowRect(fg, out var r);
        bool covers = r.Left <= monitor.Left && r.Top <= monitor.Top && r.Right >= monitor.Right && r.Bottom >= monitor.Bottom;
        return covers ? fg : IntPtr.Zero;
    }

    // ---------- window actions ----------
    public static void Close(IntPtr hwnd) => Win32.PostMessage(hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    // ShowWindow works even when the window has no system menu / caption buttons (see CaptionButtonHider).
    public static void Minimize(IntPtr hwnd) => Win32.ShowWindowAsync(hwnd, Win32.SW_MINIMIZE);
    public static void ToggleZoom(IntPtr hwnd) =>
        Win32.ShowWindowAsync(hwnd, Win32.IsZoomed(hwnd) ? Win32.SW_RESTORE : Win32.SW_MAXIMIZE);

    public static void QuitApp(RunningApp app)
    {
        foreach (var w in app.Windows) Close(w.Hwnd);
    }

    /// <summary>Ends the app's processes immediately, without asking it to close (for apps that hang).</summary>
    public static void ForceQuitApp(RunningApp app)
    {
        foreach (var pid in app.Windows.Select(w => w.Pid).Distinct())
        {
            if (pid == (uint)Environment.ProcessId) continue;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); p.Kill(entireProcessTree: true); }
            catch { /* already gone, or access denied (elevated app) */ }
        }
    }

    public static void ActivateApp(RunningApp app)
    {
        if (app.Windows.Count == 0) return;
        // EnumWindows returns Z-order, so the first window is the most recently used one.
        Win32.ActivateWindow(app.Windows[0].Hwnd);
    }

    public void Dispose()
    {
        foreach (var h in _hooks) Win32.UnhookWinEvent(h);
        _hooks.Clear();
        _timer?.Stop();
    }
}
