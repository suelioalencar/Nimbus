using Microsoft.Win32;

namespace Nimbus.Core;

/// <summary>Which apps are using the microphone or the camera right now (Windows keeps this for its own privacy indicators).</summary>
internal static class PrivacyUsage
{
    private const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    /// <summary>What the consent store said last time, read again only after Windows writes to it (or every 30 seconds).</summary>
    private sealed class Consent
    {
        public readonly ChangeGate Gate = new(TimeSpan.FromSeconds(30));
        public Nimbus.Native.RegistryWatcher Watcher;
        public List<string> Apps = new();
        public bool Denied;
    }

    private static readonly Dictionary<string, Consent> Cache = new();
    private static readonly object CacheLock = new();

    private static Consent Read(string capability)
    {
        Consent c;
        lock (CacheLock)
        {
            if (!Cache.TryGetValue(capability, out c))
            {
                Cache[capability] = c = new Consent();
                var gate = c.Gate;
                c.Watcher = new Nimbus.Native.RegistryWatcher(Registry.CurrentUser, Store + capability, gate.Changed);
            }
            if (c.Watcher?.Watching != true || c.Gate.ShouldRead(DateTime.UtcNow))   // without a watch, read every time as before
            {
                var token = c.Gate.BeginRead();
                c.Apps = ReadApps(capability);
                c.Denied = ReadDenied(capability);
                c.Gate.EndRead(token, DateTime.UtcNow);
            }
        }
        return c;
    }

    /// <summary>Names of the apps using the device ("microphone" or "webcam"), empty when none is.</summary>
    public static List<string> InUse(string capability)
    {
        var apps = new List<string>(Read(capability).Apps);
        // The microphone is also reported by the audio system itself, which is the most reliable sign that something is recording.
        if (capability == "microphone") { try { apps.AddRange(Nimbus.Native.AppAudio.ActiveRecorders()); } catch { } }
        if (capability == "webcam") { try { apps.AddRange(Nimbus.Native.CameraActivity.ActiveApps()); } catch { } }   // Windows' own camera activity report
        return apps.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ReadApps(string capability)
    {
        var apps = new List<string>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Store + capability);
            if (root == null) return apps;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name);
                if (name.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var sub in k.GetSubKeyNames())
                    {
                        using var s = k.OpenSubKey(sub);
                        if (IsRunning(s)) apps.Add(System.IO.Path.GetFileNameWithoutExtension(sub.Replace('#', '\\')));
                    }
                }
                else if (IsRunning(k)) apps.Add(name.Split('_')[0].Split('.').Last());
            }
        }
        catch { }
        return apps;
    }

    /// <summary>Started using it and has not stopped (Windows writes a stop time of 0 while it is in use).</summary>
    private static bool IsRunning(RegistryKey k)
    {
        if (k == null) return false;
        long start = k.GetValue("LastUsedTimeStart") is long a ? a : 0;
        long stop = k.GetValue("LastUsedTimeStop") is long b ? b : 0;
        return start > 0 && stop <= start;
    }

    /// <summary>True when access for every app is switched off in Windows' privacy settings.</summary>
    public static bool AccessOff(string capability) => Read(capability).Denied;

    private static bool ReadDenied(string capability)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Store + capability);
            return string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void SetAccess(string capability, bool allow)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Store + capability);
            k.SetValue("Value", allow ? "Allow" : "Deny", RegistryValueKind.String);
        }
        catch { }
        lock (CacheLock) if (Cache.TryGetValue(capability, out var c)) c.Gate.Changed();   // read it fresh next time, without waiting for the notification
    }
}
