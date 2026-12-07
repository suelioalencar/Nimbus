using System.Globalization;
using System.Runtime.InteropServices;
using Nimbus.Core;

namespace Nimbus.Native;

/// <summary>What the menu bar's input-method chip shows: the keyboard layout of the window in front and, for Chinese, Japanese and Korean, the IME's mode.</summary>
internal readonly record struct InputSourceState(string Text, string Name, bool CanSwitchMode);

/// <summary>
/// Reads the input method of another program's window. The IME's mode lives in that program, so it is asked through the IME's own window
/// (WM_IME_CONTROL), which works from another process; ImmGetContext only answers for windows of the calling program.
/// Every call fails soft: when anything is missing the chip shows the layout's language.
/// </summary>
internal static class InputSource
{
    private const uint WM_IME_CONTROL = 0x0283;
    private static readonly IntPtr IMC_GETCONVERSIONMODE = new(0x0001), IMC_SETCONVERSIONMODE = new(0x0002);
    private const int IME_CMODE_NATIVE = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint threadId);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("imm32.dll")] private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    public static InputSourceState Read(IntPtr hwnd)
    {
        try
        {
            uint thread = hwnd == IntPtr.Zero ? 0 : GetWindowThreadProcessId(hwnd, out _);
            int langId = (int)((long)GetKeyboardLayout(thread) & 0xFFFF);
            int primary = langId & 0x3FF;

            bool native = true, canSwitch = false;
            if (InputSourceLabel.HasModeSwitch(primary) && TryGetMode(hwnd, out int mode))
            {
                native = (mode & IME_CMODE_NATIVE) != 0;
                canSwitch = true;
            }

            string code = "?", name = "";
            try
            {
                var culture = new CultureInfo(langId);
                code = culture.TwoLetterISOLanguageName;
                name = culture.DisplayName;
            }
            catch { }
            return new InputSourceState(InputSourceLabel.For(primary, native, code), name, canSwitch);
        }
        catch { return new InputSourceState("?", "", false); }
    }

    /// <summary>Switches the IME of the window between its native mode and plain letters (what Shift does in Microsoft Pinyin).</summary>
    public static void ToggleMode(IntPtr hwnd)
    {
        try
        {
            if (!TryGetMode(hwnd, out int mode)) return;
            IntPtr ime = ImmGetDefaultIMEWnd(hwnd);
            SendMessageTimeout(ime, WM_IME_CONTROL, IMC_SETCONVERSIONMODE, new IntPtr(mode ^ IME_CMODE_NATIVE), SMTO_ABORTIFHUNG, 150, out _);
        }
        catch { }
    }

    private static bool TryGetMode(IntPtr hwnd, out int mode)
    {
        mode = 0;
        if (hwnd == IntPtr.Zero) return false;
        IntPtr ime = ImmGetDefaultIMEWnd(hwnd);
        if (ime == IntPtr.Zero) return false;
        if (SendMessageTimeout(ime, WM_IME_CONTROL, IMC_GETCONVERSIONMODE, IntPtr.Zero, SMTO_ABORTIFHUNG, 150, out IntPtr result) == IntPtr.Zero) return false;
        mode = (int)result;
        return true;
    }
}
