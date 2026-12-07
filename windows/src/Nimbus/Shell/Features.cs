using Nimbus.Core;
using Nimbus.Native;

namespace Nimbus.Shell;

/// <summary>Named desktop actions shared by Hot Corners, menus and the Control Center.</summary>
public static class Features
{
    public static readonly string[] HotCornerActions =
    {
        "None", "Mission Control", "Desktop", "Notification Center", "All Apps", "Search",
        "Stage Manager", "Shelf", "Start Menu", "Lock Screen", "Put Display to Sleep",
    };

    /// <summary>A corner set to a custom shortcut is saved as "keys:" followed by the key combination, for example "keys:Ctrl+Alt+T".</summary>
    public const string KeysPrefix = "keys:";

    public static bool IsKeys(string action) => action != null && action.StartsWith(KeysPrefix, StringComparison.Ordinal);

    /// <summary>Presses a key combination such as "Ctrl+Alt+T" for the app in front, as if it had been typed.</summary>
    public static void PressShortcut(string spec)
    {
        if (!Shortcuts.IsSafe(spec) || !Shortcuts.TryParse(spec, out var mods, out int vk)) return;
        var keys = new List<byte>();
        if ((mods & KeyMods.Win) != 0) keys.Add(Win32.VK_LWIN);
        if ((mods & KeyMods.Ctrl) != 0) keys.Add(0x11);
        if ((mods & KeyMods.Alt) != 0) keys.Add(Win32.VK_MENU);
        if ((mods & KeyMods.Shift) != 0) keys.Add(0x10);
        keys.Add((byte)vk);
        Win32.PressKeys(keys.ToArray());
    }

    /// <summary>Overview of all open windows (Windows Task View).</summary>
    public static void MissionControl() => Win32.PressKeys(Win32.VK_LWIN, 0x09 /*Tab*/);

    public static void ShowDesktop() => Win32.PressKeys(Win32.VK_LWIN, (byte)'D');

    public static void NotificationCenter() => Win32.PressKeys(Win32.VK_LWIN, (byte)'N');

    public static void StartMenu() => Win32.PressKeys(Win32.VK_LWIN);

    public static void DisplaySleep()
    {
        // SC_MONITORPOWER, 2 = off
        Win32.PostMessage(new IntPtr(0xFFFF), Win32.WM_SYSCOMMAND, (IntPtr)0xF170, (IntPtr)2);
    }

    public static void Run(string action)
    {
        switch (action)
        {
            case "Mission Control": MissionControl(); break;
            case "Desktop": ShowDesktop(); break;
            case "Notification Center": NotificationCenter(); break;
            case "All Apps": App.Instance.ToggleAllApps(); break;
            case "Search": App.Instance.ToggleLauncher(); break;
            case "Stage Manager": StageManager.StageManager.Instance.Toggle(); break;
            case "Shelf": App.Instance.ToggleShelf(); break;
            case "Start Menu": StartMenu(); break;
            case "Lock Screen": Launch.Lock(); break;
            case "Put Display to Sleep": DisplaySleep(); break;
            default:
                if (IsKeys(action)) PressShortcut(action[KeysPrefix.Length..]);
                break;
        }
    }
}
