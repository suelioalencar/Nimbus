using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Nimbus.Core;

/// <summary>
/// Keeps Nimbus's memory footprint small while it sits in the background: a few seconds after start-up (once the icons
/// and windows have been built) and then every few minutes, it compacts the managed heap and hands memory that is no
/// longer in use back to Windows. Pages that are needed again are simply faulted back in.
/// </summary>
public static class MemoryTrimmer
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    private static DispatcherTimer _timer;

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(45) };
        _timer.Tick += (_, _) =>
        {
            TrimNow();
            _timer.Interval = TimeSpan.FromMinutes(5);
        };
        _timer.Start();
    }

    public static void TrimNow()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }
}
