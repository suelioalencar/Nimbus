using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Nimbus.ActivityMonitor;

/// <summary>What Windows says about one process at one moment.</summary>
internal sealed class ProcSample
{
    public int Pid;
    public string Name = "";
    public int Threads, Handles;
    public long WorkingSet, PrivateWs, Commit;
    public long Cpu100ns;                       // user + kernel time, in 100 ns units
    public long ReadBytes, WriteBytes, ReadOps, WriteOps;
}

internal readonly record struct MemoryInfo(long PhysicalTotal, long PhysicalAvailable, long Cached, long CommitTotal, long CommitLimit,
                                           int Processes, int Threads, int Handles);

internal readonly record struct NetTotals(long BytesIn, long BytesOut, long PacketsIn, long PacketsOut);

/// <summary>
/// Reads every process in one call (NtQuerySystemInformation), which is far cheaper than asking each process on its own, plus the
/// machine-wide numbers the bottom panel shows.
/// </summary>
internal static class SystemProcesses
{
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("psapi.dll")] private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION info, int size);

    [DllImport("iphlpapi.dll")] private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, int reserved);

    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    /// <summary>Every process. Offsets are those of SYSTEM_PROCESS_INFORMATION on 64-bit Windows 10 and 11.</summary>
    public static List<ProcSample> Read()
    {
        var list = new List<ProcSample>(400);
        int size = 1 << 20;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            int status;
            while ((status = NtQuerySystemInformation(5 /*SystemProcessInformation*/, buf, size, out int need)) == StatusInfoLengthMismatch)
            {
                Marshal.FreeHGlobal(buf);
                size = Math.Max(size * 2, need + 65536);
                buf = Marshal.AllocHGlobal(size);
            }
            if (status < 0) return list;

            long off = 0;
            while (true)
            {
                IntPtr p = buf + (int)off;
                int next = Marshal.ReadInt32(p);
                int nameLen = (ushort)Marshal.ReadInt16(p, 56);
                IntPtr nameBuf = Marshal.ReadIntPtr(p, 64);
                int pid = (int)Marshal.ReadInt64(p, 80);
                list.Add(new ProcSample
                {
                    Pid = pid,
                    Name = nameLen > 0 && nameBuf != IntPtr.Zero ? Marshal.PtrToStringUni(nameBuf, nameLen / 2) : pid == 0 ? "System Idle Process" : "System",
                    Threads = Marshal.ReadInt32(p, 4),
                    PrivateWs = Marshal.ReadInt64(p, 8),
                    Cpu100ns = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                    Handles = Marshal.ReadInt32(p, 96),
                    WorkingSet = Marshal.ReadInt64(p, 144),
                    Commit = Marshal.ReadInt64(p, 184),
                    ReadOps = Marshal.ReadInt64(p, 208),
                    WriteOps = Marshal.ReadInt64(p, 216),
                    ReadBytes = Marshal.ReadInt64(p, 232),
                    WriteBytes = Marshal.ReadInt64(p, 240),
                });
                if (next == 0) break;
                off += next;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    /// <summary>Idle, kernel (which includes idle) and user time of the whole machine, in 100 ns units.</summary>
    public static (long Idle, long Kernel, long User) CpuTimes() =>
        GetSystemTimes(out long idle, out long kernel, out long user) ? (idle, kernel, user) : (0, 0, 0);

    public static MemoryInfo Memory()
    {
        var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        if (!GetPerformanceInfo(out pi, (int)pi.cb)) return default;
        long page = (long)pi.PageSize;
        return new MemoryInfo((long)pi.PhysicalTotal * page, (long)pi.PhysicalAvailable * page, (long)pi.SystemCache * page,
                              (long)pi.CommitTotal * page, (long)pi.CommitLimit * page, (int)pi.ProcessCount, (int)pi.ThreadCount, (int)pi.HandleCount);
    }

    /// <summary>Bytes and packets that went through the network adapters since they came up.</summary>
    public static NetTotals Network()
    {
        long bi = 0, bo = 0, pi = 0, po = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var s = nic.GetIPv4Statistics();
                bi += s.BytesReceived; bo += s.BytesSent;
                pi += s.UnicastPacketsReceived + s.NonUnicastPacketsReceived;
                po += s.UnicastPacketsSent + s.NonUnicastPacketsSent;
            }
        }
        catch { }
        return new NetTotals(bi, bo, pi, po);
    }

    /// <summary>For each process: how many TCP connections it has open and how many ports it listens on.</summary>
    public static Dictionary<int, (int Established, int Listening)> TcpByProcess()
    {
        var result = new Dictionary<int, (int, int)>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2 /*AF_INET*/, 5 /*TCP_TABLE_OWNER_PID_ALL*/, 0);
        if (size <= 0) return result;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, 2, 5, 0) != 0) return result;
            int rows = Marshal.ReadInt32(buf);
            for (int i = 0; i < rows; i++)
            {
                IntPtr row = buf + 4 + i * 24;   // MIB_TCPROW_OWNER_PID: state, local addr, local port, remote addr, remote port, pid
                int state = Marshal.ReadInt32(row), pid = Marshal.ReadInt32(row, 20);
                result.TryGetValue(pid, out var c);
                if (state == 5) c.Item1++;        // established
                else if (state == 2) c.Item2++;   // listening
                result[pid] = c;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return result;
    }
}

/// <summary>What the graphics card is doing: per process and as a whole.</summary>
internal sealed class GpuInfo
{
    /// <summary>Per process: how busy its busiest engine (3D, video, compute…) is, in percent, and which engine that is.</summary>
    public Dictionary<int, (double Percent, string Engine)> Busy = new();
    /// <summary>Per process: dedicated and shared graphics memory in bytes.</summary>
    public Dictionary<int, (long Dedicated, long Shared)> Memory = new();
    /// <summary>The busiest engine of the whole card, in percent (what Task Manager shows as "GPU").</summary>
    public double Total;
    public long DedicatedUsed, SharedUsed;
}

/// <summary>
/// Reads Windows' "GPU Engine" and "GPU Process Memory" performance counters, which every graphics driver that supports WDDM 2 fills in.
/// The load counters are rates, so a value needs two readings; the first call returns zeros.
/// </summary>
internal sealed class GpuSampler
{
    private readonly System.Diagnostics.PerformanceCounterCategory _engine = new("GPU Engine");
    private readonly System.Diagnostics.PerformanceCounterCategory _processMemory = new("GPU Process Memory");
    private readonly System.Diagnostics.PerformanceCounterCategory _adapterMemory = new("GPU Adapter Memory");
    private Dictionary<string, System.Diagnostics.CounterSample> _previous = new();
    private bool _broken;

    public GpuInfo Read()
    {
        var info = new GpuInfo();
        if (_broken) return info;
        try
        {
            var data = _engine.ReadCategory();
            if (!data.Contains("Utilization Percentage")) { _broken = true; return info; }
            var current = new Dictionary<string, System.Diagnostics.CounterSample>();
            var perEngine = new Dictionary<string, double>();   // adapter + engine → load of all processes together
            foreach (System.Collections.DictionaryEntry e in data["Utilization Percentage"])
            {
                string name = (string)e.Key;
                var sample = ((System.Diagnostics.InstanceData)e.Value).Sample;
                current[name] = sample;
                if (!_previous.TryGetValue(name, out var before)) continue;
                double pct = System.Diagnostics.CounterSample.Calculate(before, sample);
                if (double.IsNaN(pct) || pct <= 0) continue;

                // pid_1234_luid_0x…_0x…_phys_0_eng_3_engtype_3D
                int pidAt = name.IndexOf("pid_", StringComparison.Ordinal), luidAt = name.IndexOf("_luid_", StringComparison.Ordinal);
                int typeAt = name.IndexOf("_engtype_", StringComparison.Ordinal), engAt = name.IndexOf("_eng_", StringComparison.Ordinal);
                if (pidAt < 0 || luidAt < 0 || typeAt < 0 || !int.TryParse(name.AsSpan(pidAt + 4, luidAt - pidAt - 4), out int pid)) continue;
                string type = name[(typeAt + 9)..];
                string engineKey = name[(luidAt + 1)..typeAt] + "_" + type;   // the same engine of the same card, whichever process uses it
                perEngine[engineKey] = perEngine.GetValueOrDefault(engineKey) + pct;
                if (!info.Busy.TryGetValue(pid, out var busy) || pct > busy.Percent) info.Busy[pid] = (pct, type.Length == 0 ? "GPU" : type);
            }
            _previous = current;
            info.Total = Math.Min(100, perEngine.Values.DefaultIfEmpty(0).Max());

            var memory = _processMemory.ReadCategory();
            foreach (var counter in new[] { "Dedicated Usage", "Shared Usage" })
            {
                if (!memory.Contains(counter)) continue;
                foreach (System.Collections.DictionaryEntry e in memory[counter])
                {
                    string name = (string)e.Key;
                    int luidAt = name.IndexOf("_luid_", StringComparison.Ordinal);
                    if (!name.StartsWith("pid_") || luidAt < 0 || !int.TryParse(name.AsSpan(4, luidAt - 4), out int pid)) continue;
                    long value = ((System.Diagnostics.InstanceData)e.Value).RawValue;
                    info.Memory.TryGetValue(pid, out var m);
                    info.Memory[pid] = counter == "Dedicated Usage" ? (m.Dedicated + value, m.Shared) : (m.Dedicated, m.Shared + value);
                }
            }

            var adapters = _adapterMemory.ReadCategory();
            if (adapters.Contains("Dedicated Usage")) foreach (System.Collections.DictionaryEntry e in adapters["Dedicated Usage"]) info.DedicatedUsed += ((System.Diagnostics.InstanceData)e.Value).RawValue;
            if (adapters.Contains("Shared Usage")) foreach (System.Collections.DictionaryEntry e in adapters["Shared Usage"]) info.SharedUsed += ((System.Diagnostics.InstanceData)e.Value).RawValue;
        }
        catch { _broken = true; }   // no such counters on this PC (an old driver, a virtual machine): the GPU tab stays empty
        return info;
    }
}
