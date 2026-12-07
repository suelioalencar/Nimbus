using System.Runtime.InteropServices;

namespace Nimbus.Native;

/// <summary>Master volume of the default playback device (Core Audio).</summary>
public static class AudioVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out uint count);
        int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(int access, out IPropertyStore props);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out uint count);
        int GetAt(uint index, out PropertyKey key);
        int GetValue(ref PropertyKey key, out PropVariant value);
        int SetValue(ref PropertyKey key, ref PropVariant value);
        int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort vt, r1, r2, r3; public IntPtr p; public IntPtr p2; }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant pv);

    // The undocumented (but long-stable) interface Windows' own sound settings use to switch the default device.
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient { }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(IntPtr a, IntPtr b);
        [PreserveSig] int GetDeviceFormat(IntPtr a, int b, IntPtr c);
        [PreserveSig] int ResetDeviceFormat(IntPtr a);
        [PreserveSig] int SetDeviceFormat(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int GetProcessingPeriod(IntPtr a, int b, IntPtr c, IntPtr d);
        [PreserveSig] int SetProcessingPeriod(IntPtr a, IntPtr b);
        [PreserveSig] int GetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int SetShareMode(IntPtr a, IntPtr b);
        [PreserveSig] int GetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetPropertyValue(IntPtr a, IntPtr b, IntPtr c);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }

    public sealed record OutputDevice(string Id, string Name, bool IsDefault);

    private static string FriendlyName(IMMDevice d)
    {
        try
        {
            d.OpenPropertyStore(0 /*STGM_READ*/, out var store);
            var key = new PropertyKey { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };   // PKEY_Device_FriendlyName
            store.GetValue(ref key, out var pv);
            string name = pv.vt == 31 /*VT_LPWSTR*/ && pv.p != IntPtr.Zero ? Marshal.PtrToStringUni(pv.p) : null;
            PropVariantClear(ref pv);
            return name;
        }
        catch { return null; }
    }

    /// <summary>Every playback device that is switched on (speakers, headset...), with the current default marked.</summary>
    public static List<OutputDevice> GetOutputs()
    {
        var list = new List<OutputDevice>();
        try
        {
            var enumerator = NewEnumerator();
            string defaultId = null;
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var def) == 0 && def != null) def.GetId(out defaultId);
            if (enumerator.EnumAudioEndpoints(0 /*playback*/, 1 /*active*/, out var devices) != 0 || devices == null) return list;
            devices.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                try
                {
                    devices.Item(i, out var d);
                    d.GetId(out string id);
                    list.Add(new OutputDevice(id, FriendlyName(d) ?? id, id == defaultId));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>Makes a playback device the default for apps, media and calls. Returns false when Windows refuses.</summary>
    public static bool SetDefaultOutput(string id)
    {
        try
        {
            var policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")));
            bool ok = true;
            for (int role = 0; role < 3; role++) ok &= policy.SetDefaultEndpoint(id, role) == 0;   // console, multimedia, communications
            return ok;
        }
        catch { return false; }
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint ch, float levelDb, ref Guid ctx);
        int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint ch, out float levelDb);
        int GetChannelVolumeLevelScalar(uint ch, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // Created through the CLSID rather than "new" on the ComImport class: inside the app that cast fails with an InvalidCastException.
    private static IMMDeviceEnumerator NewEnumerator() =>
        (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));

    private static void DBG(string m) { try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pear_audio.log"), $"[{DateTime.Now:HH:mm:ss.fff}] {m}{Environment.NewLine}"); } catch { } }

    private static IAudioEndpointVolume GetEndpoint(int dataFlow = 0, int role = 1)
    {
        try
        {
            var enumerator = NewEnumerator();
            int hr = enumerator.GetDefaultAudioEndpoint(dataFlow /*0 = playback, 1 = recording*/, role /*1 = multimedia, 0 = console*/, out var device);
            if (hr != 0 || device == null) { DBG($"GetDefaultAudioEndpoint hr=0x{hr:X} dev={(device == null ? "null" : "ok")} thread={Environment.CurrentManagedThreadId} apt={Thread.CurrentThread.GetApartmentState()}"); return null; }
            var iid = typeof(IAudioEndpointVolume).GUID;
            int hr2 = device.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out object o);
            if (hr2 != 0 || o is not IAudioEndpointVolume) DBG($"Activate hr=0x{hr2:X} o={o?.GetType().Name ?? "null"}");
            return o as IAudioEndpointVolume;
        }
        catch (Exception ex) { DBG("GetEndpoint threw " + ex); return null; }
    }

    /// <summary>0..1, or -1 when no output device exists.</summary>
    public static float GetVolume()
    {
        var ep = GetEndpoint();
        if (ep == null) return -1;
        ep.GetMasterVolumeLevelScalar(out float v);
        return v;
    }

    public static void SetVolume(float value)
    {
        var ep = GetEndpoint();
        if (ep == null) return;
        var g = Guid.Empty;
        ep.SetMasterVolumeLevelScalar(Math.Clamp(value, 0f, 1f), ref g);
        if (value > 0) ep.SetMute(false, ref g);
    }

    public static bool GetMute()
    {
        var ep = GetEndpoint();
        if (ep == null) return false;
        ep.GetMute(out bool m);
        return m;
    }

    /// <summary>Both in one visit to the device (the menu bar asks every few seconds): volume -1 when there is no output.</summary>
    public static (float Volume, bool Mute) GetVolumeAndMute()
    {
        var ep = GetEndpoint();
        if (ep == null) return (-1, false);
        ep.GetMasterVolumeLevelScalar(out float v);
        ep.GetMute(out bool m);
        return (v, m);
    }

    /// <summary>Every microphone Windows has switched on (apps may use any of them, not only the default one).</summary>
    private static List<IAudioEndpointVolume> Microphones()
    {
        var list = new List<IAudioEndpointVolume>();
        try
        {
            var enumerator = NewEnumerator();
            if (enumerator.EnumAudioEndpoints(1 /*recording*/, 1 /*active*/, out var devices) != 0 || devices == null) return list;
            devices.GetCount(out uint n);
            var iid = typeof(IAudioEndpointVolume).GUID;
            for (uint i = 0; i < n; i++)
            {
                try
                {
                    devices.Item(i, out var d);
                    d.Activate(ref iid, 23, IntPtr.Zero, out object o);
                    if (o is IAudioEndpointVolume ep) list.Add(ep);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>True when every microphone is muted.</summary>
    public static bool GetMicMute()
    {
        var eps = Microphones();
        if (eps.Count == 0) return false;
        foreach (var ep in eps) { ep.GetMute(out bool m); if (!m) return false; }
        return true;
    }

    /// <summary>Mutes or unmutes every microphone.</summary>
    public static void SetMicMute(bool mute)
    {
        var g = Guid.Empty;
        foreach (var ep in Microphones()) { try { ep.SetMute(mute, ref g); } catch { } }
    }

    public static void SetMute(bool mute)
    {
        var ep = GetEndpoint();
        if (ep == null) return;
        var g = Guid.Empty;
        ep.SetMute(mute, ref g);
    }
}
