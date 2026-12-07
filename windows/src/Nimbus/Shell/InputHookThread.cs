using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Nimbus.Shell;

/// <summary>
/// One background thread that owns every global low-level keyboard and mouse hook (WH_KEYBOARD_LL, WH_MOUSE_LL).
///
/// Why: Windows calls a low-level hook on the thread that installed it, and holds back that key press or mouse event,
/// for every app on the PC, until the hook answers (or LowLevelHooksTimeout runs out). When the hooks lived on the UI
/// thread, any moment the UI thread was busy (rebuilding the menu bar, a Stage Manager preview, a big layout pass)
/// froze the mouse and keyboard system-wide, which showed up in games as input dropping out for a second or more
/// while the picture kept moving (#23). This thread does nothing but pump messages, so hooks always answer at once.
///
/// The hook callbacks therefore run here, not on the UI thread: they must stay cheap and hand real work to the
/// dispatcher with BeginInvoke (never Invoke, which would bring the stall back).
/// </summary>
internal static class InputHookThread
{
    private const uint WM_APP_RUN = 0x8000 + 0x2A;   // WM_APP + n: run the queued work items

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, IntPtr proc, IntPtr hMod, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<Action> Work = new();
    private static uint _threadId;

    /// <summary>
    /// Installs a global low-level hook (WH_KEYBOARD_LL or WH_MOUSE_LL) on the hook thread and returns its handle (zero on failure).
    /// The caller must keep <paramref name="proc"/> alive for as long as the hook is installed (a field is enough).
    /// </summary>
    public static IntPtr Install(int hookId, Delegate proc)
    {
        IntPtr fn = Marshal.GetFunctionPointerForDelegate(proc);
        return Run(() =>
        {
            using var module = System.Diagnostics.Process.GetCurrentProcess().MainModule;
            return SetWindowsHookEx(hookId, fn, GetModuleHandle(module?.ModuleName), 0);
        });
    }

    /// <summary>Removes a hook made by <see cref="Install"/>.</summary>
    public static void Uninstall(IntPtr hook)
    {
        if (hook == IntPtr.Zero) return;
        Run(() => { UnhookWindowsHookEx(hook); return IntPtr.Zero; });
    }

    /// <summary>Runs <paramref name="f"/> on the hook thread and waits for its result.</summary>
    private static IntPtr Run(Func<IntPtr> f)
    {
        uint tid = EnsureThread();
        if (tid == GetCurrentThreadId()) return f();

        IntPtr result = IntPtr.Zero;
        using var done = new ManualResetEventSlim(false);
        Work.Enqueue(() =>
        {
            try { result = f(); }
            finally { done.Set(); }
        });
        if (!PostThreadMessage(tid, WM_APP_RUN, IntPtr.Zero, IntPtr.Zero)) return IntPtr.Zero;
        done.Wait(TimeSpan.FromSeconds(5));
        return result;
    }

    private static uint EnsureThread()
    {
        lock (Gate)
        {
            if (_threadId != 0) return _threadId;
            using var ready = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                PeekMessage(out _, IntPtr.Zero, 0, 0, 0);   // makes sure this thread has a message queue before anyone posts to it
                _threadId = GetCurrentThreadId();
                ready.Set();
                Loop();
            })
            {
                IsBackground = true,
                Name = "Nimbus.InputHooks",
                // A game can keep every core busy. The hook must still get a turn straight away, or input stalls just the same.
                Priority = ThreadPriority.Highest,
            };
            t.Start();
            ready.Wait();
            return _threadId;
        }
    }

    private static void Loop()
    {
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.hwnd == IntPtr.Zero && msg.message == WM_APP_RUN)
            {
                while (Work.TryDequeue(out var a)) { try { a(); } catch { } }
                continue;
            }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }
}
