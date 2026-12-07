namespace Nimbus.Core;

public enum SaverState { Unknown, Off, On }

/// <summary>
/// The rules for Windows 11's Energy Saver switch, kept free of P/Invoke so the tests project can compile them
/// (Native/EnergySaver does the reading and writing).
///
/// Windows has no public API to switch Energy Saver. Its own Settings toggle publishes the WNF state
/// WNF_PO_ENERGY_SAVER_OVERRIDE_V2 as a 4-byte value: 1 = on, 2 = off (0 until it is first set). That is
/// undocumented and could change in any Windows update, so anything outside those exact values reads as Unknown,
/// and a switch counts only when reading the state back gives what was written. Otherwise the battery menu falls
/// back to opening Windows Settings.
/// Checked on Windows 11 build 26300 as a standard user (2026-12-03): writing 2 then 1 turned Energy Saver off and
/// on again, as shown by Settings > System > Power &amp; battery.
/// </summary>
public static class EnergySaverState
{
    /// <summary>WNF_PO_ENERGY_SAVER_OVERRIDE_V2.</summary>
    public const ulong StateName = 0x41C6013DA3BC3075UL;

    public const uint OnValue = 1, OffValue = 2;

    /// <summary>Reads a query of the state: NTSTATUS, bytes returned and the value.</summary>
    public static SaverState Parse(int status, uint size, uint value)
    {
        if (status != 0 || size != 4) return SaverState.Unknown;
        return value switch
        {
            OnValue => SaverState.On,
            OffValue or 0 => SaverState.Off,
            _ => SaverState.Unknown,
        };
    }

    public static uint ValueFor(bool on) => on ? OnValue : OffValue;

    /// <summary>A switch took only when the state read back afterwards is the one that was asked for.</summary>
    public static bool Took(SaverState wanted, SaverState readBack) => wanted != SaverState.Unknown && wanted == readBack;
}
