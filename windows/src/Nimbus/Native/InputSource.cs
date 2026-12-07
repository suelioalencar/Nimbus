using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Nimbus.Core;

namespace Nimbus.Native;

/// <summary>An enabled Windows input method or keyboard layout discovered via TSF.</summary>
internal readonly record struct InputProfile(
    uint ProfileType,
    ushort LangId,
    Guid Clsid,
    Guid GuidProfile,
    IntPtr Hkl,
    string DisplayName,
    string ShortTag,
    bool IsActive)
{
    public int PrimaryLanguage => LangId & 0x3FF;
    public bool IsIme => ProfileType == InputSource.TF_PROFILETYPE_INPUTPROCESSOR;

    public bool Matches(InputProfile other) =>
        ProfileType == other.ProfileType
        && LangId == other.LangId
        && (IsIme ? (Clsid == other.Clsid && GuidProfile == other.GuidProfile) : Hkl == other.Hkl);
}

/// <summary>What the menu bar's input-method chip shows: the active input method, mode, Caps Lock state, and tooltip info.</summary>
internal readonly record struct InputSourceState(
    string Text,
    string Name,
    bool CanSwitchMode,
    bool IsNativeMode,
    bool CapsLock);

/// <summary>
/// Reads and switches Windows input methods using both TSF (ITfInputProcessorProfileMgr) and IMM32 (WM_IME_CONTROL).
/// TSF distinguishes multiple IMEs sharing the same language (e.g. Microsoft Pinyin vs Weasel/Rime, or US vs UK English),
/// while IMM32 queries the foreground focus window's real open + conversion mode so Shift-switched English is detected accurately.
/// </summary>
internal static class InputSource
{
    internal const uint TF_PROFILETYPE_INPUTPROCESSOR = 0x0001;
    internal const uint TF_PROFILETYPE_KEYBOARDLAYOUT = 0x0002;
    private const uint TF_IPP_FLAG_ACTIVE = 0x00000001;
    private const uint TF_IPP_FLAG_ENABLED = 0x00000002;
    private const uint TF_IPPMF_ENABLEPROFILE = 0x00000001;
    private const uint TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE = 0x00000004;
    private const uint TF_IPPMF_FORSESSION = 0x20000000;

    private static readonly Guid CLSID_TF_InputProcessorProfiles = new("33C53A50-F456-4884-B049-85FD643ECFED");
    private static readonly Guid GUID_TFCAT_TIP_KEYBOARD = new("34745C63-B2F0-4784-8B67-5E12C8701A31");

    private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
    private const uint WM_IME_CONTROL = 0x0283;
    private static readonly IntPtr IMC_GETCONVERSIONMODE = new(0x0001);
    private static readonly IntPtr IMC_SETCONVERSIONMODE = new(0x0002);
    private static readonly IntPtr IMC_GETOPENSTATUS = new(0x0005);
    private static readonly IntPtr IMC_SETOPENSTATUS = new(0x0006);
    private const int IME_CMODE_NATIVE = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int VK_CAPITAL = 0x14;

    [StructLayout(LayoutKind.Sequential)]
    private struct TF_INPUTPROCESSORPROFILE
    {
        public uint dwProfileType;
        public ushort langid;
        public Guid clsid;
        public Guid guidProfile;
        public Guid catid;
        public IntPtr hklSubstitute;
        public uint dwCaps;
        public IntPtr hkl;
        public uint dwFlags;
    }

    [ComImport, Guid("71C6E74D-0F28-11D8-A82A-00065B84435C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumTfInputProcessorProfiles
    {
        void Clone(out IEnumTfInputProcessorProfiles ppEnum);
        [PreserveSig]
        int Next(uint ulCount, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] TF_INPUTPROCESSORPROFILE[] pProfile, out uint pcFetch);
        void Reset();
        void Skip(uint ulCount);
    }

    [ComImport, Guid("71C6E74C-0F28-11D8-A82A-00065B84435C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfInputProcessorProfileMgr
    {
        [PreserveSig]
        int ActivateProfile(uint dwProfileType, ushort langid, ref Guid clsid, ref Guid guidProfile, IntPtr hkl, uint dwFlags);
        [PreserveSig]
        int DeactivateProfile(uint dwProfileType, ushort langid, ref Guid clsid, ref Guid guidProfile, IntPtr hkl, uint dwFlags);
        [PreserveSig]
        int GetProfile(uint dwProfileType, ushort langid, ref Guid clsid, ref Guid guidProfile, IntPtr hkl, out TF_INPUTPROCESSORPROFILE pProfile);
        [PreserveSig]
        int EnumProfiles(ushort langid, out IEnumTfInputProcessorProfiles ppEnum);
        [PreserveSig]
        int ReleaseInputProcessor(ref Guid rclsid, uint dwFlags);
        [PreserveSig]
        int RegisterProfile(ref Guid rclsid, ushort langid, ref Guid guidProfile, [MarshalAs(UnmanagedType.LPWStr)] string pchDesc, uint cchDesc, [MarshalAs(UnmanagedType.LPWStr)] string pchIconFile, uint cchFile, uint uIconIndex, IntPtr hklSubstitute, uint dwPreferredLayout, bool bEnabledByDefault, uint dwFlags);
        [PreserveSig]
        int UnregisterProfile(ref Guid rclsid, ushort langid, ref Guid guidProfile, uint dwFlags);
        [PreserveSig]
        int GetActiveProfile(ref Guid catid, out TF_INPUTPROCESSORPROFILE pProfile);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Win32.RECT rcCaret;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint threadId);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("imm32.dll")] private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);

    private static readonly Dictionary<string, string> NameCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the active input source for <paramref name="hwnd"/>. Must be safe to call from a background thread;
    /// TSF snapshots are captured via <see cref="SnapshotTsf"/> on an STA thread (e.g. WPF Dispatcher).
    /// </summary>
    public static InputSourceState Read(IntPtr hwnd, TsfSnapshot tsf)
    {
        try
        {
            uint focusThread = 0;
            IntPtr focusHwnd = hwnd != IntPtr.Zero ? ResolveFocusWindow(hwnd, out focusThread) : IntPtr.Zero;
            IntPtr hkl = focusHwnd != IntPtr.Zero && focusThread != 0 ? GetKeyboardLayout(focusThread) : IntPtr.Zero;
            int focusLangId = hkl != IntPtr.Zero ? (int)((long)hkl & 0xFFFF) : 0;
            int langId = focusLangId != 0 ? focusLangId : tsf.Active?.LangId ?? 0;
            int primary = langId & 0x3FF;

            // Match the foreground window's layout against TSF's enabled profiles so per-window layouts stay accurate
            // while same-language IMEs (e.g. Microsoft Pinyin vs Weasel) use TSF's active profile.
            InputProfile? matched = MatchProfile(tsf, langId, hkl);
            bool multipleInLang = tsf.CountForPrimary(primary) > 1;
            string profileName = matched?.DisplayName ?? "";

            bool native = true, canSwitch = false;
            if (focusHwnd != IntPtr.Zero && InputSourceLabel.HasModeSwitch(primary))
            {
                if (TryGetMode(focusHwnd, out bool openStatus, out int convMode))
                {
                    native = openStatus && (convMode & IME_CMODE_NATIVE) != 0;
                    canSwitch = true;
                }
            }

            bool capsLock = tsf.CapsLock;

            string code = "?", fallbackName = "";
            try
            {
                if (langId != 0)
                {
                    var culture = new CultureInfo(langId);
                    code = culture.TwoLetterISOLanguageName;
                    fallbackName = culture.DisplayName;
                }
            }
            catch { }

            string label = InputSourceLabel.ForProfile(primary, langId, native, code, profileName, multipleInLang, capsLock);
            string displayName = !string.IsNullOrWhiteSpace(profileName) ? profileName : fallbackName;
            if (canSwitch)
                displayName = string.IsNullOrEmpty(displayName)
                    ? (native ? "中文" : "英文")
                    : $"{displayName} ({(native ? "中文" : "英文")})";
            if (capsLock)
                displayName = string.IsNullOrEmpty(displayName) ? "Caps Lock" : $"{displayName} · Caps Lock";

            return new InputSourceState(label, displayName, canSwitch, native, capsLock);
        }
        catch { return new InputSourceState("?", "", false, false, false); }
    }

    /// <summary>Captures the TSF active profile and enabled profile list. Call from an STA thread (e.g. WPF UI thread).</summary>
    public static TsfSnapshot SnapshotTsf(bool forceRefresh = false)
    {
        bool capsLock = (GetKeyState(VK_CAPITAL) & 1) != 0;
        try
        {
            // The profile manager and the enabled-profile list (registry reads, enumeration) are cached: the 250ms poll only asks which
            // profile is active. The list is rebuilt when forced (menu open, foreground change) or every few seconds. UI (STA) thread only.
            _mgr ??= Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles)) as ITfInputProcessorProfileMgr;
            if (_mgr == null) return new TsfSnapshot(Array.Empty<InputProfile>(), null, capsLock);
            var cat = GUID_TFCAT_TIP_KEYBOARD;
            bool hasActive = _mgr.GetActiveProfile(ref cat, out var activeRaw) == 0 && activeRaw.langid != 0;

            if (forceRefresh || _cachedProfiles == null || Environment.TickCount64 - _cachedAt > 5000)
            {
                _cachedProfiles = EnumerateProfiles(_mgr);
                _cachedAt = Environment.TickCount64;
            }

            var list = new List<InputProfile>(_cachedProfiles.Count);
            InputProfile? active = null;
            foreach (var p0 in _cachedProfiles)
            {
                bool isActive = hasActive && SameRaw(p0, activeRaw);
                var p = p0 with { IsActive = isActive };
                list.Add(p);
                if (isActive) active ??= p;
            }
            if (active == null && hasActive)
                active = new InputProfile(activeRaw.dwProfileType, activeRaw.langid, activeRaw.clsid, activeRaw.guidProfile, activeRaw.hkl, ResolveProfileName(activeRaw), "", true);

            return new TsfSnapshot(list, active, capsLock);
        }
        catch { _mgr = null; _cachedProfiles = null; return new TsfSnapshot(Array.Empty<InputProfile>(), null, capsLock); }
    }

    private static ITfInputProcessorProfileMgr _mgr;
    private static List<InputProfile> _cachedProfiles;
    private static long _cachedAt;

    private static List<InputProfile> EnumerateProfiles(ITfInputProcessorProfileMgr mgr)
    {
        var list = new List<InputProfile>();
        if (mgr.EnumProfiles(0, out var enumerator) == 0 && enumerator != null)
        {
            try
            {
                var buf = new TF_INPUTPROCESSORPROFILE[16];
                while (enumerator.Next((uint)buf.Length, buf, out uint fetched) == 0 && fetched > 0)
                {
                    for (int i = 0; i < fetched; i++)
                    {
                        var p = buf[i];
                        if ((p.dwFlags & TF_IPP_FLAG_ENABLED) == 0) continue;
                        if (p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR && p.catid != GUID_TFCAT_TIP_KEYBOARD) continue;
                        if (p.dwProfileType != TF_PROFILETYPE_INPUTPROCESSOR && p.dwProfileType != TF_PROFILETYPE_KEYBOARDLAYOUT) continue;
                        var item = new InputProfile(p.dwProfileType, p.langid, p.clsid, p.guidProfile, p.hkl, ResolveProfileName(p), "", false);
                        if (!list.Any(existing => existing.Matches(item))) list.Add(item);
                    }
                }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }

        // Short badge tags, once we know how many profiles share each primary language.
        var counts = list.GroupBy(p => p.PrimaryLanguage).ToDictionary(g => g.Key, g => g.Count());
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            list[i] = p with
            {
                ShortTag = InputSourceLabel.ForProfile(p.PrimaryLanguage, p.LangId, native: true, LangCode(p.LangId), p.DisplayName,
                    multipleInLanguage: counts.GetValueOrDefault(p.PrimaryLanguage) > 1, capsLock: false)
            };
        }
        return list;
    }

    private static bool SameRaw(InputProfile a, TF_INPUTPROCESSORPROFILE b) =>
        a.ProfileType == b.dwProfileType && a.LangId == b.langid
        && (a.IsIme ? (a.Clsid == b.clsid && a.GuidProfile == b.guidProfile) : a.Hkl == b.hkl);

    /// <summary>Activates the chosen input profile for the current session (and posts a layout request for keyboard layouts). Call on an STA thread.</summary>
    public static bool ActivateProfile(InputProfile profile, IntPtr targetHwnd)
    {
        object comObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles);
            if (type == null) return false;
            comObj = Activator.CreateInstance(type);
            if (comObj is not ITfInputProcessorProfileMgr mgr) return false;
            Guid clsid = profile.Clsid;
            Guid guidProfile = profile.GuidProfile;
            int hr = mgr.ActivateProfile(
                profile.ProfileType,
                profile.LangId,
                ref clsid,
                ref guidProfile,
                profile.Hkl,
                TF_IPPMF_FORSESSION | TF_IPPMF_ENABLEPROFILE | TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE);

            if (profile.ProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT && targetHwnd != IntPtr.Zero && profile.Hkl != IntPtr.Zero)
            {
                IntPtr focusHwnd = ResolveFocusWindow(targetHwnd, out _);
                Win32.PostMessage(focusHwnd != IntPtr.Zero ? focusHwnd : targetHwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, profile.Hkl);
            }
            return hr == 0;
        }
        catch { return false; }
        finally { if (comObj != null) Marshal.ReleaseComObject(comObj); }
    }

    /// <summary>Switches the IME of the focus window between its native mode and plain letters (compatible with both OpenStatus and ConversionMode engines).</summary>
    public static void ToggleMode(IntPtr hwnd)
    {
        try
        {
            IntPtr focusHwnd = ResolveFocusWindow(hwnd, out _);
            if (!TryGetMode(focusHwnd, out bool openStatus, out int convMode)) return;
            IntPtr ime = ImmGetDefaultIMEWnd(focusHwnd);
            if (ime == IntPtr.Zero) return;

            bool currentlyNative = openStatus && (convMode & IME_CMODE_NATIVE) != 0;
            if (currentlyNative)
            {
                SendMessageTimeout(ime, WM_IME_CONTROL, IMC_SETCONVERSIONMODE, new IntPtr(convMode & ~IME_CMODE_NATIVE), SMTO_ABORTIFHUNG, 150, out _);
                // Some modern TSF engines track English mode via OpenStatus instead of IME_CMODE_NATIVE.
                System.Threading.Thread.Sleep(20);
                if (TryGetMode(focusHwnd, out bool stillOpen, out int afterMode) && stillOpen && (afterMode & IME_CMODE_NATIVE) != 0)
                    SendMessageTimeout(ime, WM_IME_CONTROL, IMC_SETOPENSTATUS, IntPtr.Zero, SMTO_ABORTIFHUNG, 150, out _);
            }
            else
            {
                if (!openStatus)
                    SendMessageTimeout(ime, WM_IME_CONTROL, IMC_SETOPENSTATUS, new IntPtr(1), SMTO_ABORTIFHUNG, 150, out _);
                SendMessageTimeout(ime, WM_IME_CONTROL, IMC_SETCONVERSIONMODE, new IntPtr(convMode | IME_CMODE_NATIVE), SMTO_ABORTIFHUNG, 150, out _);
            }
        }
        catch { }
    }

    private static InputProfile? MatchProfile(TsfSnapshot tsf, int langId, IntPtr hkl)
    {
        if (tsf.Active is InputProfile active && (langId == 0 || active.LangId == langId))
            return active;
        foreach (var p in tsf.Profiles)
        {
            if (hkl != IntPtr.Zero && p.Hkl == hkl) return p;
        }
        foreach (var p in tsf.Profiles)
        {
            if (p.LangId == langId) return p;
        }
        return tsf.Active;
    }

    private static IntPtr ResolveFocusWindow(IntPtr hwnd, out uint threadId)
    {
        threadId = 0;
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;

        // Penetrate UWP ApplicationFrameWindow to the real CoreWindow child.
        if (Win32.GetClass(hwnd) == "ApplicationFrameWindow")
        {
            IntPtr core = IntPtr.Zero;
            Win32.EnumChildWindows(hwnd, (child, _) =>
            {
                if (Win32.GetClass(child) == "Windows.UI.Core.CoreWindow") { core = child; return false; }
                return true;
            }, IntPtr.Zero);
            if (core != IntPtr.Zero) hwnd = core;
        }

        threadId = GetWindowThreadProcessId(hwnd, out _);
        if (threadId != 0)
        {
            var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo(threadId, ref gti))
            {
                IntPtr focus = gti.hwndFocus != IntPtr.Zero ? gti.hwndFocus : gti.hwndActive;
                if (focus != IntPtr.Zero)
                {
                    uint ft = GetWindowThreadProcessId(focus, out _);
                    if (ft != 0) threadId = ft;
                    return focus;
                }
            }
        }
        return hwnd;
    }

    private static bool TryGetMode(IntPtr hwnd, out bool openStatus, out int convMode)
    {
        openStatus = true;
        convMode = 0;
        if (hwnd == IntPtr.Zero) return false;
        IntPtr ime = ImmGetDefaultIMEWnd(hwnd);
        if (ime == IntPtr.Zero) return false;

        if (SendMessageTimeout(ime, WM_IME_CONTROL, IMC_GETCONVERSIONMODE, IntPtr.Zero, SMTO_ABORTIFHUNG, 150, out IntPtr modeRes) == IntPtr.Zero)
            return false;
        convMode = (int)modeRes;

        if (SendMessageTimeout(ime, WM_IME_CONTROL, IMC_GETOPENSTATUS, IntPtr.Zero, SMTO_ABORTIFHUNG, 150, out IntPtr openRes) != IntPtr.Zero)
            openStatus = openRes != IntPtr.Zero;

        return true;
    }

    private static bool SameRaw(TF_INPUTPROCESSORPROFILE a, TF_INPUTPROCESSORPROFILE b) =>
        a.dwProfileType == b.dwProfileType
        && a.langid == b.langid
        && (a.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR
            ? (a.clsid == b.clsid && a.guidProfile == b.guidProfile)
            : a.hkl == b.hkl);

    private static string ResolveProfileName(TF_INPUTPROCESSORPROFILE p)
    {
        string cacheKey = p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR
            ? $"TIP:{p.clsid:B}:{p.langid:X4}:{p.guidProfile:B}"
            : $"KL:{p.langid:X4}:{(long)p.hkl:X}";
        lock (NameCache)
        {
            if (NameCache.TryGetValue(cacheKey, out var cached)) return cached;
        }

        string name = p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR
            ? ReadTipRegistryName(p.clsid, p.langid, p.guidProfile)
            : ReadKeyboardLayoutName(p.langid, p.hkl);

        if (string.IsNullOrWhiteSpace(name))
        {
            try { name = new CultureInfo(p.langid).DisplayName; }
            catch { name = $"0x{p.langid:X4}"; }
        }

        lock (NameCache) NameCache[cacheKey] = name;
        return name;
    }

    private static string ReadTipRegistryName(Guid clsid, ushort langid, Guid guidProfile)
    {
        try
        {
            string subKey = $@"SOFTWARE\Microsoft\CTF\TIP\{clsid:B}\LanguageProfile\0x{langid:X8}\{guidProfile:B}";
            using var key = Registry.LocalMachine.OpenSubKey(subKey);
            if (key == null) return null;

            string display = key.GetValue("Display Description") as string;
            if (!string.IsNullOrWhiteSpace(display))
            {
                if (display.StartsWith("@", StringComparison.Ordinal))
                {
                    var sb = new StringBuilder(256);
                    if (SHLoadIndirectString(display, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                        return sb.ToString();
                }
                else
                {
                    return display;
                }
            }
            return key.GetValue("Description") as string;
        }
        catch { return null; }
    }

    private static string ReadKeyboardLayoutName(ushort langid, IntPtr hkl)
    {
        try
        {
            string cultureName = new CultureInfo(langid).DisplayName;
            uint layoutId = (uint)(((ulong)hkl.ToInt64() >> 16) & 0xFFFF);
            if (layoutId != 0 && layoutId != langid)
            {
                string klid = layoutId.ToString("X8");
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts\{klid}");
                string layoutText = key?.GetValue("Layout Text") as string;
                if (!string.IsNullOrWhiteSpace(layoutText))
                    return $"{cultureName} - {layoutText}";
            }
            return cultureName;
        }
        catch { return null; }
    }

    private static string LangCode(int langId)
    {
        try { return new CultureInfo(langId).TwoLetterISOLanguageName; }
        catch { return "?"; }
    }
}

internal sealed class TsfSnapshot
{
    public static readonly TsfSnapshot Empty = new(Array.Empty<InputProfile>(), null, false);
    public IReadOnlyList<InputProfile> Profiles { get; }
    public InputProfile? Active { get; }
    public bool CapsLock { get; }

    public TsfSnapshot(IReadOnlyList<InputProfile> profiles, InputProfile? active, bool capsLock)
    {
        Profiles = profiles;
        Active = active;
        CapsLock = capsLock;
    }

    public int CountForPrimary(int primaryLanguage)
    {
        int count = 0;
        for (int i = 0; i < Profiles.Count; i++)
            if (Profiles[i].PrimaryLanguage == primaryLanguage) count++;
        return count;
    }
}
