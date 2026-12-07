using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Nimbus.Native;

/// <summary>
/// Which apps are using a camera right now. Windows has a service for exactly this (the one behind its own camera indicator):
/// Media Foundation's sensor activity monitor reports every process that is streaming from a camera.
/// </summary>
internal static class CameraActivity
{
    [ComImport, Guid("D0CEF145-B3F4-4340-A2E5-7A5080CA05CB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSensorActivityMonitor
    {
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
    }

    [ComImport, Guid("DE5072EE-DBE3-46DC-8A87-B6F631194751"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSensorActivitiesReportCallback
    {
        [PreserveSig] int OnActivitiesReport(IMFSensorActivitiesReport report);
    }

    [ComImport, Guid("683F7A5E-4A19-43CD-B1A9-DBF4AB3F7777"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSensorActivitiesReport
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetActivityReport(uint index, out IMFSensorActivityReport report);
        [PreserveSig] int GetActivityReportByDeviceName([MarshalAs(UnmanagedType.LPWStr)] string name, out IMFSensorActivityReport report);
    }

    [ComImport, Guid("3E8C4BE1-A8C2-4528-90DE-2851BDE5FEAD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSensorActivityReport
    {
        [PreserveSig] int GetFriendlyName(IntPtr buffer, uint cch, out uint written);
        [PreserveSig] int GetSymbolicLink(IntPtr buffer, uint cch, out uint written);
        [PreserveSig] int GetProcessCount(out uint count);
        [PreserveSig] int GetProcessActivity(uint index, out IMFSensorProcessActivity activity);
    }

    [ComImport, Guid("39DC7F4A-B141-4719-813C-A7F46162A2B8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSensorProcessActivity
    {
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int GetStreamingState([MarshalAs(UnmanagedType.Bool)] out bool streaming);
        [PreserveSig] int GetStreamingMode(out int mode);
        [PreserveSig] int GetReportTime(out long fileTime);
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfsensorgroup.dll")] private static extern int MFCreateSensorActivityMonitor(IMFSensorActivitiesReportCallback callback, out IMFSensorActivityMonitor monitor);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Callback : IMFSensorActivitiesReportCallback
    {
        public int OnActivitiesReport(IMFSensorActivitiesReport report)
        {
            try
            {
                var pids = new HashSet<uint>();
                if (report.GetCount(out uint n) == 0)
                    for (uint i = 0; i < n; i++)
                    {
                        if (report.GetActivityReport(i, out var dev) != 0 || dev == null) continue;
                        if (dev.GetProcessCount(out uint pc) != 0) continue;
                        for (uint p = 0; p < pc; p++)
                        {
                            if (dev.GetProcessActivity(p, out var act) != 0 || act == null) continue;
                            act.GetStreamingState(out bool streaming);
                            if (streaming && act.GetProcessId(out uint pid) == 0) pids.Add(pid);
                        }
                    }
                lock (Gate) _pids = pids;
            }
            catch { }
            return 0;
        }
    }

    private static readonly object Gate = new();
    private static HashSet<uint> _pids = new();
    private static int _started;
    private static IMFSensorActivityMonitor _monitor;   // kept alive
    private static Callback _callback;

    private static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var t = new Thread(() =>
        {
            try
            {
                MFStartup(0x20070, 0);
                _callback = new Callback();
                if (MFCreateSensorActivityMonitor(_callback, out _monitor) == 0 && _monitor != null) _monitor.Start();
                Thread.Sleep(Timeout.Infinite);   // the reports arrive on Windows' own threads; this one just keeps things alive
            }
            catch { }
        }) { IsBackground = true, Name = "Nimbus.CameraActivity" };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
    }

    /// <summary>Names of the apps streaming from a camera now (empty when none is, or when Windows can't say).</summary>
    public static List<string> ActiveApps()
    {
        EnsureStarted();
        List<uint> pids;
        lock (Gate) pids = _pids.ToList();
        var names = new List<string>();
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                string name = null;
                try { string exe = p.MainModule?.FileName; if (exe != null) name = FileVersionInfo.GetVersionInfo(exe).FileDescription; } catch { }
                names.Add(string.IsNullOrWhiteSpace(name) ? p.ProcessName : name);
            }
            catch { }
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
