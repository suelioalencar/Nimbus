using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace PearUI.Core;

/// <summary>
/// Brightness of external monitors over DDC/CI (dxva2). The laptop panel keeps using WMI in SystemStatus.
/// </summary>
public static class MonitorBrightness
{
    public sealed class Display
    {
        public string Name;
        public IntPtr HMonitor;
        public int Index;     // physical monitor index within the HMONITOR
        public int Min, Max, Current;
        public int Percent => Max > Min ? (int)Math.Round((Current - Min) * 100.0 / (Max - Min)) : Current;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);
    [DllImport("dxva2.dll", CharSet = CharSet.Unicode)] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint value);

    private static List<IntPtr> MonitorHandles()
    {
        var list = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) => { list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    private static T WithPhysical<T>(IntPtr hMon, Func<PHYSICAL_MONITOR[], T> body, T fallback)
    {
        try
        {
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint n) || n == 0) return fallback;
            var arr = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, n, arr)) return fallback;
            try { return body(arr); }
            finally { DestroyPhysicalMonitors(n, arr); }
        }
        catch { return fallback; }
    }

    /// <summary>External monitors that answer DDC/CI brightness. Slow (tens of ms per monitor): call off the UI thread.</summary>
    public static List<Display> List()
    {
        lock (Gate) return ListLocked();
    }

    // DDC/CI is a slow serial link: overlapping reads and writes make monitors flicker or drop commands, so everything goes through one gate.
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (Display d, int pct)> Pending = new();
    private static bool _worker;

    /// <summary>Last time a value was sent; readers skip refreshing the sliders right after, so a drag isn't fought by stale reads.</summary>
    public static DateTime LastWriteUtc { get; private set; }

    public static string Key(Display d) => d.HMonitor.ToInt64() + ":" + d.Index;

    /// <summary>Queues a brightness change while dragging: only the newest value per monitor is sent, one command at a time.</summary>
    public static void SetLatest(Display d, int percent)
    {
        lock (Pending)
        {
            Pending[Key(d)] = (d, percent);
            LastWriteUtc = DateTime.UtcNow;
            if (_worker) return;
            _worker = true;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            while (true)
            {
                (Display d, int pct)[] batch;
                lock (Pending)
                {
                    if (Pending.Count == 0) { _worker = false; return; }
                    batch = new (Display, int)[Pending.Count];
                    Pending.Values.CopyTo(batch, 0);
                    Pending.Clear();
                }
                foreach (var (dd, pct) in batch) Set(dd, pct);
                System.Threading.Thread.Sleep(40);
            }
        });
    }

    private static List<Display> ListLocked()
    {
        var result = new List<Display>();
        foreach (var h in MonitorHandles())
        {
            WithPhysical(h, arr =>
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    if (!GetMonitorBrightness(arr[i].hPhysicalMonitor, out uint min, out uint cur, out uint max)) continue;
                    string name = string.IsNullOrWhiteSpace(arr[i].szPhysicalMonitorDescription) || arr[i].szPhysicalMonitorDescription.Contains("Generic", StringComparison.OrdinalIgnoreCase)
                        ? $"Monitor {result.Count + 1}" : arr[i].szPhysicalMonitorDescription;
                    result.Add(new Display { Name = name, HMonitor = h, Index = i, Min = (int)min, Max = (int)max, Current = (int)cur });
                }
                return true;
            }, false);
        }
        return result;
    }

    /// <summary>Sets one monitor's brightness in percent. Slow: call off the UI thread.</summary>
    public static void Set(Display d, int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        uint value = (uint)Math.Round(d.Min + (d.Max - d.Min) * percent / 100.0);
        lock (Gate) WithPhysical(d.HMonitor, arr =>
        {
            if (d.Index < arr.Length) SetMonitorBrightness(arr[d.Index].hPhysicalMonitor, value);
            return true;
        }, false);
        d.Current = (int)value;
    }
}
