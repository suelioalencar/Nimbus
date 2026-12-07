using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Nimbus.Core;
using Nimbus.Native;

namespace Nimbus.WindowControls;

/// <summary>
/// Puts the macOS-style window buttons on every window of ordinary apps, not only the one in front.
///
/// Nimbus's own overlay (<see cref="TrafficLightsWindow"/>) can only follow the active window. To do better, the buttons have to
/// live inside the app, where a window can own them: they then sit above that window, hide when it minimises and move with it.
/// So this class loads <c>PearHook64.dll</c> (native/PearHook) into those apps with a per-thread WH_GETMESSAGE hook.
///
/// What is and is not touched:
///  - Only apps with a window of their own, one thread at a time. Never a global hook.
///  - Never games (store and launcher folders, game engine and anti-cheat files next to the program, borderless full-screen
///    windows), never apps you list in WindowControlsExcludedApps, never 32-bit apps, never apps running as administrator
///    unless Nimbus does too (Windows would not allow it), never Nimbus itself.
///  - The DLL checks again from the inside before it does anything, and removes everything when the feature is switched
///    off or Nimbus closes.
/// </summary>
public sealed class WindowHookInjector : IDisposable
{
    // The block Nimbus publishes for the DLL. (The identifiers below keep their original "PearUI" spelling: they are the wire protocol shared with the prebuilt PearHook64.dll.) Mirrors PearBlock in native/PearHook/Shared.h: keep them in step.
    private const string BlockName = @"Local\PearUI.WindowControls.v3";
    private const string RefreshMessage = "PearUI.WindowControls.Refresh";
    private const string LightsProp = "PearUI.Lights";
    private const string NewWindowProp = "PearUI.NewWindow";   // keep equal to the one in native/PearHook/PearHook.cpp (Attach)
    private const string AnimateMessage = "PearUI.WindowControls.Animate";   // PEAR_ANIMATE_MSG
    private const string OverlayTitle = "PearUI Window Buttons v23";   // keep equal to PEAR_OVERLAY_TITLE in native/PearHook/Shared.h
    private const int BlockSize = 1056, AnimHwndOffset = 1048, BlockVersion = 3, ExcludedChars = 512;
    private const int WH_GETMESSAGE = 3;

    private readonly IntPtr _module;
    private readonly IntPtr _proc;
    private readonly uint _refreshMsg;
    private readonly uint _animMsg;
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _block;
    private readonly System.Windows.Interop.HwndSource _animSource;      // message-only HWND receiving PEAR_ANIMATE_MSG
    private readonly Dictionary<uint, IntPtr> _hooks = new();           // UI thread id -> hook handle
    private readonly Dictionary<uint, bool> _processOk = new();          // process id -> may we hook it (cached)
    private readonly bool _selfElevated;
    private bool _on;
    private IntPtr _showHook, _uncloakHook;
    private Win32.WinEventDelegate _showProc;   // kept alive for as long as the hooks are installed

    /// <summary>False when the DLL is missing (a build without the native part) or could not be loaded.</summary>
    public bool Available { get; }

    public WindowHookInjector()
    {
        string source = Path.Combine(AppContext.BaseDirectory, "PearHook64.dll");
        if (!File.Exists(source)) return;
        try
        {
            // Apps keep the DLL loaded until they close. Running from a copy named after the file's content means an update
            // of Nimbus can replace its own files at any time, and the new version never collides with the old one.
            string copy = CopyForUse(source);
            _module = LoadLibraryW(copy);
            if (_module == IntPtr.Zero) return;
            _proc = GetProcAddress(_module, "GetMsgProc");
            if (_proc == IntPtr.Zero) return;

            _refreshMsg = Win32.RegisterWindowMessage(RefreshMessage);
            _file = MemoryMappedFile.CreateOrOpen(BlockName, BlockSize);
            _block = _file.CreateViewAccessor(0, BlockSize);
            _block.Write(0, BlockSize);
            _block.Write(4, BlockVersion);
            _block.Write(16, (uint)Environment.ProcessId);
            _selfElevated = IsElevated(System.Diagnostics.Process.GetCurrentProcess().Handle);

            // The in-app buttons send PEAR_ANIMATE_MSG to a dedicated message-only window instead of PostThreadMessage,
            // so modal loops never drop it and the DLL receives an immediate acknowledgement before skipping its own fallback.
            _animMsg = Win32.RegisterWindowMessage(AnimateMessage);
            var hp = new System.Windows.Interop.HwndSourceParameters("Nimbus.WindowControls.Receiver")
            {
                ParentWindow = new IntPtr(-3),   // HWND_MESSAGE
                WindowStyle = 0,
                Width = 0,
                Height = 0,
            };
            _animSource = new System.Windows.Interop.HwndSource(hp);
            _animSource.AddHook(OnAnimMessage);
            _block.Write(AnimHwndOffset, (ulong)_animSource.Handle.ToInt64());
            Available = true;
        }
        catch { /* no native part: Nimbus's own overlay carries on alone */ }
    }

    private IntPtr OnAnimMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_animMsg == 0 || (uint)msg != _animMsg) return IntPtr.Zero;
        handled = true;
        var target = wParam;
        if (!_on || !Win32.IsWindow(target) || !IsHandledByHook(target)) return IntPtr.Zero;   // not ours: no ACK, the DLL acts itself
        int button = (int)lParam;
        // Dispatch asynchronously so SendMessageTimeoutW in the target app returns immediately without stalling it.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null) return IntPtr.Zero;
        dispatcher.BeginInvoke(() =>
        {
            if (!Win32.IsWindow(target)) return;
            if (button == 0) WindowAnimator.Close(target);
            else WindowAnimator.Minimize(target);
        });
        return new IntPtr(1);
    }

    /// <summary>True when the window already has buttons from inside its app, so Nimbus's overlay must not draw a second set.</summary>
    public static bool IsHandledByHook(IntPtr hwnd) => hwnd != IntPtr.Zero && GetProp(hwnd, LightsProp) != IntPtr.Zero;

    // ---------- windows of programs that run as administrator
    private static readonly Lazy<bool> SelfAdmin = new(() => IsElevated(System.Diagnostics.Process.GetCurrentProcess().Handle));
    private static readonly Dictionary<uint, bool> AboveUsCache = new();

    /// <summary>
    /// True when the window belongs to a program running as administrator while Nimbus does not. Windows then refuses Nimbus's messages
    /// to it (a close, a minimise), so the buttons Nimbus draws cannot work there: see TrafficLightsWindow.
    /// </summary>
    public static bool IsAboveUs(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || SelfAdmin.Value) return false;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        lock (AboveUsCache)
        {
            if (AboveUsCache.TryGetValue(pid, out bool known)) return known;
            bool above = false;
            IntPtr h = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) above = true;   // cannot even look at it: it is above us
            else
            {
                try
                {
                    // Looking at an administrator's token from a normal program is refused ("access denied"): that is the answer.
                    if (!OpenProcessToken(h, 0x0008 /*TOKEN_QUERY*/, out IntPtr token)) above = Marshal.GetLastWin32Error() == 5;
                    else
                    {
                        try { int elevated = 0; above = GetTokenInformation(token, 20, ref elevated, sizeof(int), out _) && elevated != 0; }
                        finally { Win32.CloseHandle(token); }
                    }
                }
                finally { Win32.CloseHandle(h); }
            }
            AboveUsCache[pid] = above;
            return above;
        }
    }

    /// <summary>Reads the settings and turns the in-app buttons on or off.</summary>
    public void Apply()
    {
        var s = SettingsStore.Current;
        if (!Available) return;
        if (!(s.WindowControlsEnabled && s.InjectWindowControls)) { TurnOff(); return; }

        var excluded = new StringBuilder(";");
        // The DLL also reads this list: a copy already loaded in an app must let go of these even if the C# side
        // would no longer inject into them.
        foreach (var name in BuiltInExcluded) excluded.Append(name.ToLowerInvariant()).Append(';');
        foreach (var name in s.WindowControlsExcludedApps ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            // The hook compares the exact exe file name, but people write "Steam" as well as "steam.exe".
            string n = name.Trim().ToLowerInvariant();
            excluded.Append(n).Append(';');
            if (!n.EndsWith(".exe")) excluded.Append(n).Append(".exe;");
        }
        string list = excluded.Length > 1 ? excluded.ToString() : "";
        if (list.Length >= ExcludedChars) list = list[..(ExcludedChars - 1)];

        var chars = new char[ExcludedChars];
        list.CopyTo(0, chars, 0, list.Length);
        _block.WriteArray(20, chars, 0, ExcludedChars);
        _block.Write(12, s.WindowControlsPosition switch { "Left" => 0, "Right" => 1, _ => 2 });
        if (_animSource != null) _block.Write(AnimHwndOffset, (ulong)_animSource.Handle.ToInt64());
        _block.Write(8, 1);

        if (!_on)
        {
            _on = true;
            _processOk.Clear();
            WindowTracker.Instance.AppsChanged += Sweep;
            WatchNewWindows();
        }
        CloseStaleStrips();
        Sweep();
        // Windows already hooked: tell them to read the block again (position and exclusions may have changed).
        foreach (var tid in _hooks.Keys) PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// An app keeps every copy of the DLL it has ever loaded (Windows cannot swap a DLL that is in use), so after Nimbus is updated an
    /// old copy can still own the buttons of a window and keep it on the old behaviour. Its strip is recognised by its title, closed,
    /// and the window is released so the current copy takes over.
    /// </summary>
    private static void CloseStaleStrips()
    {
        EnumWindows((h, _) =>
        {
            var cls = new StringBuilder(32);
            if (GetClassName(h, cls, 32) == 0 || cls.ToString() != "PearUILights") return true;
            var title = new StringBuilder(64);
            SendMessageTimeout(h, 0x000D /*WM_GETTEXT*/, new IntPtr(64), title, 0x0002 /*SMTO_ABORTIFHUNG*/, 200, out _);
            if (title.ToString() == OverlayTitle) return true;
            IntPtr owner = GetWindow(h, 4 /*GW_OWNER*/);
            PostMessage(h, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            if (owner != IntPtr.Zero) RemoveProp(owner, LightsProp);
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>
    /// A window of an app that already has our hook gets its buttons as soon as it shows or is revealed, not when the window list next
    /// changes. A Windows app such as Calculator shows its window hidden ("cloaked") first and reveals it a moment later.
    /// </summary>
    private void WatchNewWindows()
    {
        if (_showHook != IntPtr.Zero) return;
        _showProc = (hook, ev, hwnd, idObject, idChild, thread, time) =>
        {
            if (!_on || idObject != Win32.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;
            if (Win32.GetAncestor(hwnd, 2 /*GA_ROOT*/) != hwnd) return;
            bool shown = ev == Win32.EVENT_OBJECT_SHOW;
            HookNewWindow(hwnd, shown);
            if (!shown) return;
            // The window may still be a small placeholder when it shows: look again once it has its real size.
            foreach (int ms in new[] { 120, 300 })
            {
                var again = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
                again.Tick += (_, _) => { again.Stop(); HookNewWindow(hwnd, true); };
                again.Start();
            }
        };
        // Two narrow hooks: the range between the two events holds every move and rename of every window.
        _showHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_SHOW, Win32.EVENT_OBJECT_SHOW, IntPtr.Zero, _showProc, 0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        _uncloakHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_UNCLOAKED, Win32.EVENT_OBJECT_UNCLOAKED, IntPtr.Zero, _showProc, 0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
    }

    private readonly Dictionary<uint, DateTime> _early = new();   // threads hooked ahead of the window list, and until when to keep them

    /// <summary>
    /// Hooks the thread of a Windows app's window the moment it shows, and tells the hook it is new (wParam 1), without waiting for the window
    /// list: Calculator and Settings make each window on a new thread and show it hidden ("cloaked"); the list does not take it until it
    /// is revealed, which is too late for its buttons to be ready. Windows of apps already hooked are also woken up. Everything else
    /// goes through the window list as before.
    /// </summary>
    private void HookNewWindow(IntPtr hwnd, bool isNew)
    {
        try
        {
            if (!_on || !Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd)) return;
            uint tid = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (tid == 0) return;
            if (isNew && Win32.GetClass(hwnd) == "ApplicationFrameWindow" && GetProp(hwnd, NewWindowProp) == IntPtr.Zero)
                SetProp(hwnd, NewWindowProp, new IntPtr(1));   // read by the hook when it makes the window's strip: hold it until the window is revealed
            if (!_hooks.ContainsKey(tid))
            {
                if (Win32.GetClass(hwnd) != "ApplicationFrameWindow") return;
                if (!Win32.GetWindowRect(hwnd, out var r) || r.Right - r.Left < 220 || r.Bottom - r.Top < 80) return;   // still a placeholder
                if (!MayHook(pid, hwnd, null)) return;
                IntPtr hk = SetWindowsHookEx(WH_GETMESSAGE, _proc, _module, tid);
                if (hk == IntPtr.Zero) return;
                _hooks[tid] = hk;
                _early[tid] = DateTime.UtcNow.AddSeconds(5);   // Sweep must not drop it before the window list has the window
            }
            PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    private void StopWatchingNewWindows()
    {
        if (_showHook != IntPtr.Zero) Win32.UnhookWinEvent(_showHook);
        if (_uncloakHook != IntPtr.Zero) Win32.UnhookWinEvent(_uncloakHook);
        _showHook = _uncloakHook = IntPtr.Zero;
        _showProc = null;
    }

    /// <summary>Hooks the UI thread of every app window that does not have one yet, and lets go of threads that are gone.</summary>
    private void Sweep()
    {
        if (!_on) return;
        var alive = new HashSet<uint>();
        foreach (var app in WindowTracker.Instance.Apps)
            foreach (var w in app.Windows)
            {
                uint tid = Win32.GetWindowThreadProcessId(w.Hwnd, out uint pid);
                if (tid == 0) continue;
                alive.Add(tid);
                if (_hooks.ContainsKey(tid) || !MayHook(pid, w.Hwnd, app.ExePath)) continue;

                IntPtr hook = SetWindowsHookEx(WH_GETMESSAGE, _proc, _module, tid);
                if (hook == IntPtr.Zero) { _processOk[pid] = false; continue; }   // not allowed (protected app): do not try again
                _hooks[tid] = hook;
                PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);   // wakes the hook so it attaches right away
            }

        foreach (var tid in _hooks.Keys.Where(t => !alive.Contains(t) && !(_early.TryGetValue(t, out var until) && until > DateTime.UtcNow)).ToList())
        {
            _early.Remove(tid);
            UnhookWindowsHookEx(_hooks[tid]);
            _hooks.Remove(tid);
        }

        // A window that was too small to take buttons (minimised, tucked away by Stage Manager) may have just been restored: apps that
        // draw with their own render loop (Steam, games engines) send no message the hook could notice, so ask every hooked thread.
        foreach (var tid in _hooks.Keys) PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);
    }

    private bool MayHook(uint pid, IntPtr hwnd, string exePath)
    {
        if (pid == (uint)Environment.ProcessId) return false;
        if (IsBorderlessFullScreen(hwnd)) return false;   // checked each time: the same process may open a game window later
        if (_processOk.TryGetValue(pid, out bool ok)) return ok;

        ok = ProcessIsOrdinaryApp(pid, exePath);
        _processOk[pid] = ok;
        return ok;
    }

    // Programs that never get window buttons, whatever the settings say: the capture overlay of Snipping Tool is not a window to control.
    private static readonly HashSet<string> BuiltInExcluded = new(StringComparer.OrdinalIgnoreCase) { "snippingtool.exe", "screenclippinghost.exe", "nimbus.exe", "revit.exe", "acad.exe", "revitworker.exe" };

    /// <summary>True for a program (file name, e.g. "snippingtool.exe") that is built-in excluded or listed in WindowControlsExcludedApps.</summary>
    public static bool IsExcludedExe(string exeName)
    {
        if (string.IsNullOrEmpty(exeName)) return false;
        if (BuiltInExcluded.Contains(exeName)) return true;
        var excluded = SettingsStore.Current.WindowControlsExcludedApps;
        if (excluded == null) return false;
        string stem = Path.GetFileNameWithoutExtension(exeName);
        // "steam" and "steam.exe" both name steam.exe
        return excluded.Any(e => { var n = e?.Trim(); return !string.IsNullOrEmpty(n) && (string.Equals(n, exeName, StringComparison.OrdinalIgnoreCase) || string.Equals(n, stem, StringComparison.OrdinalIgnoreCase)); });
    }

    /// <summary>Same check for a window, by its process.</summary>
    public static bool IsExcludedWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        string path = pid == 0 ? null : Win32.GetProcessPath(pid);
        return !string.IsNullOrEmpty(path) && IsExcludedExe(Path.GetFileName(path));
    }

    private bool ProcessIsOrdinaryApp(uint pid, string exePath)
    {
        exePath ??= Win32.GetProcessPath(pid);
        if (string.IsNullOrEmpty(exePath)) return false;

        string lower = exePath.ToLowerInvariant();
        string name = Path.GetFileName(lower);
        if (IsExcludedExe(name)) return false;
        // Store launchers sit in the same folders as the games they start (Epic: "Epic Games\<Game>" and "Epic Games\Launcher") and carry
        // the same SDK files. The launcher itself is an app like any other.
        bool launcher = lower.Contains(@"\epic games\launcher\");
        if (!launcher && GameDetector.IsGameExe(exePath)) return false;   // games are never touched

        IntPtr h = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (IsWow64Process(h, out bool is32Bit) && is32Bit) return false;   // the DLL is 64-bit
            if (IsElevated(h) && !_selfElevated) return false;                    // Windows would refuse the hook anyway
            return true;
        }
        finally { Win32.CloseHandle(h); }
    }

    /// <summary>A window with no title bar that covers its whole monitor: a game, a video, a presentation.</summary>
    private static bool IsBorderlessFullScreen(IntPtr hwnd)
    {
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        if ((style & 0x00C00000L) == 0x00C00000L || Win32.IsZoomed(hwnd)) return false;
        if (!Win32.GetWindowRect(hwnd, out var r)) return false;
        var m = Win32.GetMonitorInfoFor(hwnd).rcMonitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    private void TurnOff()
    {
        if (!_on) return;
        _on = false;
        WindowTracker.Instance.AppsChanged -= Sweep;
        StopWatchingNewWindows();
        try { _block.Write(AnimHwndOffset, 0ul); } catch { }
        _block.Write(8, 0);
        foreach (var tid in _hooks.Keys) PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);

        // The apps need a moment to take their buttons away. The hooks stay until then: without a hook they would not hear us.
        var hooks = _hooks.Values.ToList();
        _hooks.Clear();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { timer.Stop(); foreach (var h in hooks) UnhookWindowsHookEx(h); };
        timer.Start();
    }

    public void Dispose()
    {
        if (!Available) return;
        try { _block.Write(AnimHwndOffset, 0ul); } catch { }   // the in-app buttons act on their own again
        try { _animSource?.RemoveHook(OnAnimMessage); _animSource?.Dispose(); } catch { }
        if (_on)
        {
            _on = false;
            WindowTracker.Instance.AppsChanged -= Sweep;
        }
        StopWatchingNewWindows();
        try { _block.Write(8, 0); } catch { }
        foreach (var tid in _hooks.Keys) PostThreadMessage(tid, _refreshMsg, IntPtr.Zero, IntPtr.Zero);
        Thread.Sleep(300);   // closing: let responsive apps clean up first. Any that do not are hidden by the DLL's watchdog.
        foreach (var h in _hooks.Values) UnhookWindowsHookEx(h);
        _hooks.Clear();
    }

    // ---------- helpers
    private static string CopyForUse(string source)
    {
        // A packaged app's writes to %LOCALAPPDATA% go to a private store that other apps cannot see, so a copy there could not be
        // loaded into them. The package folder has a new path with every version, so the files never collide anyway.
        if (PackageIdentity.IsPackaged) return source;
        byte[] bytes = File.ReadAllBytes(source);
        string id = Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nimbus", "hook");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, $"PearHook64-{id}.dll");
        if (!File.Exists(target)) File.WriteAllBytes(target, bytes);
        return target;
    }

    private static bool IsElevated(IntPtr process)
    {
        if (!OpenProcessToken(process, 0x0008 /*TOKEN_QUERY*/, out IntPtr token)) return false;
        try
        {
            int elevated = 0, size = sizeof(int);
            return GetTokenInformation(token, 20 /*TokenElevation*/, ref elevated, size, out _) && elevated != 0;
        }
        finally { Win32.CloseHandle(token); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr process, out bool wow64);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, IntPtr proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr hwnd, string name, IntPtr data);
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, StringBuilder l, uint flags, uint timeout, out IntPtr result);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, ref int info, int length, out int returned);
}
