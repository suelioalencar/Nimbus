using System.Runtime.InteropServices;
using Nimbus.Core;

namespace Nimbus.Native;

/// <summary>
/// Reads and switches Windows 11's Energy Saver through the WNF state its Settings toggle uses. The rules, and why this
/// route, are in Core/EnergySaverState. Every call fails soft: any error reads as Unknown or "didn't take".
/// </summary>
internal static class EnergySaver
{
    [DllImport("ntdll.dll")]
    private static extern int NtQueryWnfStateData(ref ulong stateName, IntPtr typeId, IntPtr explicitScope,
        out uint changeStamp, out uint buffer, ref uint bufferSize);

    [DllImport("ntdll.dll")]
    private static extern int NtUpdateWnfStateData(ref ulong stateName, ref uint buffer, uint length, IntPtr typeId,
        IntPtr explicitScope, uint matchingChangeStamp, int checkStamp);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;   // 1 = Windows Energy Saver is actively engaged right now
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    public static SaverState Read()
    {
        try
        {
            ulong name = EnergySaverState.StateName;
            uint size = 4;
            int status = NtQueryWnfStateData(ref name, IntPtr.Zero, IntPtr.Zero, out _, out uint value, ref size);
            return EnergySaverState.Parse(status, size, value);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return SaverState.Unknown;
        }
    }

    /// <summary>
    /// Whether Windows Energy Saver is actually active right now (not merely armed for battery use).
    /// WNF_PO_ENERGY_SAVER_OVERRIDE_V2 can stay 1 while plugged in on AC, whereas GetSystemPowerStatus.SystemStatusFlag
    /// reflects whether Energy Saver is genuinely engaged.
    /// </summary>
    public static SaverState ReadEffective()
    {
        try
        {
            if (GetSystemPowerStatus(out var st))
                return st.SystemStatusFlag != 0 ? SaverState.On : SaverState.Off;
        }
        catch { }
        return Read();
    }

    /// <summary>Switches Energy Saver and reads it back; true only when Windows now reports the state asked for.</summary>
    public static bool TrySet(bool on)
    {
        try
        {
            ulong name = EnergySaverState.StateName;
            uint value = EnergySaverState.ValueFor(on);
            if (NtUpdateWnfStateData(ref name, ref value, 4, IntPtr.Zero, IntPtr.Zero, 0, 0) != 0) return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
        return EnergySaverState.Took(on ? SaverState.On : SaverState.Off, Read());
    }
}
