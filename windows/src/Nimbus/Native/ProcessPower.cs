using System.Runtime.InteropServices;

namespace Nimbus.Native;

/// <summary>
/// EcoQoS and memory priority for Nimbus's own process (SetProcessInformation, Windows 8 and later; EcoQoS proper
/// on Windows 11). EcoQoS asks Windows to run Nimbus on its most power-efficient cores and frequencies; a low memory
/// priority lets Windows trim Nimbus's pages before other apps' when memory runs short.
/// </summary>
internal static class ProcessPower
{
    private const int ProcessMemoryPriority = 0, ProcessPowerThrottling = 4;   // PROCESS_INFORMATION_CLASS
    private const uint ThrottlingVersion = 1, ExecutionSpeed = 0x1;            // PROCESS_POWER_THROTTLING_*
    private const uint MemoryPriorityLow = 2, MemoryPriorityNormal = 5;        // MEMORY_PRIORITY_*

    [StructLayout(LayoutKind.Sequential)]
    private struct ThrottlingState { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref ThrottlingState info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(IntPtr process, int infoClass, ref ThrottlingState info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref uint info, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    /// <summary>On: EcoQoS and low memory priority. Off: Windows decides again, and memory priority is normal.</summary>
    public static bool SetEfficient(bool on)
    {
        try
        {
            var state = new ThrottlingState
            {
                Version = ThrottlingVersion,
                ControlMask = on ? ExecutionSpeed : 0,   // 0 hands the decision back to Windows
                StateMask = on ? ExecutionSpeed : 0,
            };
            bool ok = SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<ThrottlingState>());
            uint priority = on ? MemoryPriorityLow : MemoryPriorityNormal;
            SetProcessInformation(GetCurrentProcess(), ProcessMemoryPriority, ref priority, sizeof(uint));
            return ok;
        }
        catch { return false; }   // older Windows: nothing to change
    }

    /// <summary>True while Nimbus has asked for EcoQoS (read back from Windows).</summary>
    public static bool IsEfficient()
    {
        try
        {
            var state = new ThrottlingState { Version = ThrottlingVersion };
            return GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<ThrottlingState>())
                   && (state.ControlMask & state.StateMask & ExecutionSpeed) != 0;
        }
        catch { return false; }
    }
}
