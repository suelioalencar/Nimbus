using System.IO;
using Nimbus.Core;
using Nimbus.Shell;
using K = Nimbus.Shell.Keys;

namespace Nimbus.MenuBar;

/// <summary>
/// Ready-made menus for common apps. The menu bar shows the menus that suit the app in front (a browser has History and Bookmarks,
/// File Explorer has Go, VS Code has Selection and Terminal…). Each item sends the app's own keyboard shortcut to it.
/// Apps without a profile keep the general File, Edit, View, Window and Help menus.
/// </summary>
public partial class MenuBarWindow
{
    private enum Profile { Generic, Browser, Explorer, Code, Finder }

    private Profile _profile = Profile.Generic;

    private static Profile ProfileFor(RunningApp app)
    {
        string exe = Path.GetFileNameWithoutExtension(app?.ExePath ?? "").ToLowerInvariant();
        // Nimbus's own Finder stands for File Explorer in the app list (same icon and Dock item), but has menus of its own.
        if (exe == "explorer" && app?.Name == "Finder") return Profile.Finder;
        return exe switch
        {
            "chrome" or "brave" or "msedge" or "vivaldi" or "opera" or "firefox" or "arc" or "chromium" => Profile.Browser,
            "explorer" => Profile.Explorer,
            "code" or "code - insiders" or "cursor" or "vscodium" or "windsurf" => Profile.Code,
            _ => Profile.Generic,
        };
    }

    private static string[] TitlesFor(Profile p) => p switch
    {
        Profile.Browser => new[] { "File", "Edit", "View", "History", "Bookmarks", "Window", "Help" },
        Profile.Explorer or Profile.Finder => new[] { "File", "Edit", "View", "Go", "Window", "Help" },
        Profile.Code => new[] { "File", "Edit", "Selection", "View", "Go", "Terminal", "Window", "Help" },
        _ => new[] { "File", "Edit", "View", "Window", "Help" },
    };

    /// <summary>Shows the menu titles of the app in front (rebuilt only when the kind of app changes).</summary>
    private void UpdateMenuProfile(RunningApp app)
    {
        var p = ProfileFor(app);
        if (p == _profile) return;
        _profile = p;
        BuildMenuTitles();
    }

    /// <summary>The ready-made menu of this profile, or null to use the general one.</summary>
    private List<GlassMenu.Entry> ProfileMenu(string title)
    {
        IntPtr t() => _menuTarget;
        const byte C = K.Ctrl, S = K.Shift, A = K.Alt;
        GlassMenu.Entry Key(string label, string gesture, params byte[] keys) => Item(label, () => K.SendTo(t(), keys), gesture);
        GlassMenu.Entry Shell(string label, string folder) => Item(label, () => Launch.Open(folder));
        const byte Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28, F2 = 0x71, F5 = 0x74, F11 = 0x7A, F12 = 0x7B, Del = 0x2E, Slash = 0xBF, Tick = 0xC0;

        switch (_profile)
        {
            case Profile.Browser:
                return title switch
                {
                    "File" => Menu(
                        Key("New Tab", "Ctrl+T", C, (byte)'T'),
                        Key("New Window", "Ctrl+N", C, (byte)'N'),
                        Key("New Private Window", "Ctrl+Shift+N", C, S, (byte)'N'),
                        Key("Open File…", "Ctrl+O", C, (byte)'O'),
                        null,
                        Key("Close Tab", "Ctrl+W", C, (byte)'W'),
                        Key("Close Window", "Ctrl+Shift+W", C, S, (byte)'W'),
                        Key("Reopen Closed Tab", "Ctrl+Shift+T", C, S, (byte)'T'),
                        null,
                        Key("Save Page As…", "Ctrl+S", C, (byte)'S'),
                        Key("Print…", "Ctrl+P", C, (byte)'P')),
                    "Edit" => Menu(
                        Key("Undo", "Ctrl+Z", C, (byte)'Z'),
                        Key("Redo", "Ctrl+Shift+Z", C, S, (byte)'Z'),
                        null,
                        Key("Cut", "Ctrl+X", C, (byte)'X'),
                        Key("Copy", "Ctrl+C", C, (byte)'C'),
                        Key("Paste", "Ctrl+V", C, (byte)'V'),
                        Key("Paste and Match Style", "Ctrl+Shift+V", C, S, (byte)'V'),
                        Key("Select All", "Ctrl+A", C, (byte)'A'),
                        null,
                        Key("Find…", "Ctrl+F", C, (byte)'F'),
                        Key("Find Next", "Ctrl+G", C, (byte)'G'),
                        Key("Find Previous", "Ctrl+Shift+G", C, S, (byte)'G'),
                        null,
                        Key("Emoji & Symbols", "Win+.", K.Win, 0xBE)),
                    "View" => Menu(
                        Key("Reload This Page", "Ctrl+R", C, (byte)'R'),
                        Key("Hard Reload", "Ctrl+Shift+R", C, S, (byte)'R'),
                        Key("Stop", "Esc", 0x1B),
                        null,
                        Key("Enter Full Screen", "F11", F11),
                        Key("Actual Size", "Ctrl+0", C, (byte)'0'),
                        Key("Zoom In", "Ctrl++", C, 0xBB),
                        Key("Zoom Out", "Ctrl+-", C, 0xBD),
                        null,
                        Key("View Source", "Ctrl+U", C, (byte)'U'),
                        Key("Developer Tools", "F12", F12)),
                    "History" => Menu(
                        Key("Back", "Alt+←", A, Left),
                        Key("Forward", "Alt+→", A, Right),
                        Key("Home", "Alt+Home", A, 0x24),
                        null,
                        Key("Reopen Closed Tab", "Ctrl+Shift+T", C, S, (byte)'T'),
                        Key("Show Full History", "Ctrl+H", C, (byte)'H'),
                        Key("Clear Browsing Data…", "Ctrl+Shift+Del", C, S, Del)),
                    "Bookmarks" => Menu(
                        Key("Bookmark This Tab…", "Ctrl+D", C, (byte)'D'),
                        null,
                        Key("Show Bookmarks", "Ctrl+Shift+O", C, S, (byte)'O'),
                        Key("Show or Hide Bookmarks Bar", "Ctrl+Shift+B", C, S, (byte)'B'),
                        null,
                        Key("Downloads", "Ctrl+J", C, (byte)'J')),
                    _ => null,
                };

            case Profile.Explorer:
                return title switch
                {
                    "File" => Menu(
                        Key("New Window", "Ctrl+N", C, (byte)'N'),
                        Key("New Folder", "Ctrl+Shift+N", C, S, (byte)'N'),
                        null,
                        Key("Get Info", "Alt+Enter", A, 0x0D),
                        null,
                        Key("Close Window", "Ctrl+W", C, (byte)'W')),
                    "Edit" => Menu(
                        Key("Cut", "Ctrl+X", C, (byte)'X'),
                        Key("Copy", "Ctrl+C", C, (byte)'C'),
                        Key("Paste", "Ctrl+V", C, (byte)'V'),
                        Key("Copy as Path", "Ctrl+Shift+C", C, S, (byte)'C'),
                        null,
                        Key("Select All", "Ctrl+A", C, (byte)'A'),
                        null,
                        Key("Rename", "F2", F2),
                        Key("Move to Trash", "Del", Del),
                        Key("Delete Permanently", "Shift+Del", S, Del),
                        null,
                        Key("Find…", "Ctrl+F", C, (byte)'F')),
                    "View" => Menu(
                        Key("as Icons", "Ctrl+Shift+2", C, S, (byte)'2'),
                        Key("as List", "Ctrl+Shift+5", C, S, (byte)'5'),
                        Key("as Details", "Ctrl+Shift+6", C, S, (byte)'6'),
                        Key("as Tiles", "Ctrl+Shift+7", C, S, (byte)'7'),
                        Key("as Content", "Ctrl+Shift+8", C, S, (byte)'8'),
                        null,
                        Key("Show Preview", "Alt+P", A, (byte)'P'),
                        Key("Show Details Pane", "Alt+Shift+P", A, S, (byte)'P'),
                        null,
                        Key("Refresh", "F5", F5),
                        Key("Enter Full Screen", "F11", F11)),
                    "Go" => Menu(
                        Key("Back", "Alt+←", A, Left),
                        Key("Forward", "Alt+→", A, Right),
                        Key("Enclosing Folder", "Alt+↑", A, Up),
                        null,
                        Shell("This PC", "shell:MyComputerFolder"),
                        Shell("Desktop", "shell:Desktop"),
                        Shell("Documents", "shell:Personal"),
                        Shell("Downloads", "shell:Downloads"),
                        Shell("Pictures", "shell:My Pictures"),
                        Shell("Recent Files", "shell:recent"),
                        null,
                        Key("Go to Address Bar", "Ctrl+L", C, (byte)'L'),
                        Key("Search", "Ctrl+E", C, (byte)'E')),
                    _ => null,
                };

            case Profile.Finder:
                // Finder's own menus: they act on the Finder window directly, no keystrokes involved.
                GlassMenu.Entry F(string label, string command, string gesture = null) => Item(label, () => Nimbus.Finder.FinderWindow.Do(command), gesture);
                string Known(Environment.SpecialFolder f, string leaf) { var d = Environment.GetFolderPath(f); return string.IsNullOrEmpty(d) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), leaf) : d; }
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return title switch
                {
                    "File" => Menu(
                        F("New Folder", "newfolder", "Ctrl+Shift+N"),
                        F("Open", "open", "Enter"),
                        F("Quick Look", "quicklook", "Space"),
                        F("Compress", "compress"),
                        null,
                        F("Get Info", "info"),
                        null,
                        F("Close Window", "close", "Ctrl+W")),
                    "Edit" => Menu(
                        F("Copy", "copy", "Ctrl+C"),
                        F("Paste", "paste", "Ctrl+V"),
                        F("Copy as Path", "copypath"),
                        null,
                        F("Select All", "selectall", "Ctrl+A"),
                        null,
                        F("Rename", "rename", "F2"),
                        F("Move to Trash", "trash", "Delete"),
                        null,
                        F("Find…", "find", "Ctrl+F")),
                    "View" => Menu(
                        F("as Icons", "icons", "Ctrl+1"),
                        F("as List", "list", "Ctrl+2"),
                        null,
                        F("Sort by Name", "sort:Name"),
                        F("Sort by Date Modified", "sort:Modified"),
                        F("Sort by Size", "sort:Size"),
                        F("Sort by Kind", "sort:Kind"),
                        null,
                        F("Show Hidden Files", "hidden", "Ctrl+Shift+."),
                        F("Refresh", "refresh", "F5")),
                    "Go" => Menu(
                        F("Back", "back", "Alt+←"),
                        F("Forward", "forward", "Alt+→"),
                        F("Enclosing Folder", "up", "Alt+↑"),
                        null,
                        F("Home", "go:" + home),
                        F("Desktop", "go:" + Known(Environment.SpecialFolder.DesktopDirectory, "Desktop")),
                        F("Documents", "go:" + Known(Environment.SpecialFolder.MyDocuments, "Documents")),
                        F("Downloads", "go:" + Path.Combine(home, "Downloads")),
                        F("Pictures", "go:" + Known(Environment.SpecialFolder.MyPictures, "Pictures")),
                        F("Music", "go:" + Known(Environment.SpecialFolder.MyMusic, "Music")),
                        null,
                        F("This PC", "thispc"),
                        F("Recycle Bin", "trashbin")),
                    _ => null,
                };

            case Profile.Code:
                return title switch
                {
                    "File" => Menu(
                        Key("New File", "Ctrl+N", C, (byte)'N'),
                        Key("New Window", "Ctrl+Shift+N", C, S, (byte)'N'),
                        null,
                        Key("Open File…", "Ctrl+O", C, (byte)'O'),
                        Key("Open Recent…", "Ctrl+R", C, (byte)'R'),
                        null,
                        Key("Save", "Ctrl+S", C, (byte)'S'),
                        Key("Save As…", "Ctrl+Shift+S", C, S, (byte)'S'),
                        null,
                        Key("Close Editor", "Ctrl+W", C, (byte)'W'),
                        Key("Close Window", "Ctrl+Shift+W", C, S, (byte)'W')),
                    "Edit" => Menu(
                        Key("Undo", "Ctrl+Z", C, (byte)'Z'),
                        Key("Redo", "Ctrl+Y", C, (byte)'Y'),
                        null,
                        Key("Cut", "Ctrl+X", C, (byte)'X'),
                        Key("Copy", "Ctrl+C", C, (byte)'C'),
                        Key("Paste", "Ctrl+V", C, (byte)'V'),
                        null,
                        Key("Find", "Ctrl+F", C, (byte)'F'),
                        Key("Replace", "Ctrl+H", C, (byte)'H'),
                        Key("Find in Files", "Ctrl+Shift+F", C, S, (byte)'F'),
                        null,
                        Key("Toggle Line Comment", "Ctrl+/", C, Slash),
                        Key("Toggle Block Comment", "Shift+Alt+A", S, A, (byte)'A')),
                    "Selection" => Menu(
                        Key("Select All", "Ctrl+A", C, (byte)'A'),
                        Key("Expand Selection", "Shift+Alt+→", S, A, Right),
                        Key("Shrink Selection", "Shift+Alt+←", S, A, Left),
                        null,
                        Key("Copy Line Up", "Shift+Alt+↑", S, A, Up),
                        Key("Copy Line Down", "Shift+Alt+↓", S, A, Down),
                        Key("Move Line Up", "Alt+↑", A, Up),
                        Key("Move Line Down", "Alt+↓", A, Down),
                        null,
                        Key("Add Cursor Above", "Ctrl+Alt+↑", C, A, Up),
                        Key("Add Cursor Below", "Ctrl+Alt+↓", C, A, Down),
                        Key("Select All Occurrences", "Ctrl+Shift+L", C, S, (byte)'L')),
                    "View" => Menu(
                        Key("Command Palette…", "Ctrl+Shift+P", C, S, (byte)'P'),
                        null,
                        Key("Explorer", "Ctrl+Shift+E", C, S, (byte)'E'),
                        Key("Search", "Ctrl+Shift+F", C, S, (byte)'F'),
                        Key("Source Control", "Ctrl+Shift+G", C, S, (byte)'G'),
                        Key("Run and Debug", "Ctrl+Shift+D", C, S, (byte)'D'),
                        Key("Extensions", "Ctrl+Shift+X", C, S, (byte)'X'),
                        null,
                        Key("Problems", "Ctrl+Shift+M", C, S, (byte)'M'),
                        Key("Output", "Ctrl+Shift+U", C, S, (byte)'U'),
                        Key("Terminal", "Ctrl+`", C, Tick),
                        null,
                        Key("Show or Hide Side Bar", "Ctrl+B", C, (byte)'B'),
                        Key("Enter Full Screen", "F11", F11),
                        Key("Zoom In", "Ctrl++", C, 0xBB),
                        Key("Zoom Out", "Ctrl+-", C, 0xBD)),
                    "Go" => Menu(
                        Key("Back", "Alt+←", A, Left),
                        Key("Forward", "Alt+→", A, Right),
                        null,
                        Key("Go to File…", "Ctrl+P", C, (byte)'P'),
                        Key("Go to Symbol in Editor…", "Ctrl+Shift+O", C, S, (byte)'O'),
                        Key("Go to Line…", "Ctrl+G", C, (byte)'G'),
                        null,
                        Key("Go to Definition", "F12", F12),
                        Key("Go to References", "Shift+F12", S, F12)),
                    "Terminal" => Menu(
                        Key("New Terminal", "Ctrl+Shift+`", C, S, Tick),
                        Key("Show or Hide Terminal", "Ctrl+`", C, Tick),
                        Key("Split Terminal", "Ctrl+Shift+5", C, S, (byte)'5'),
                        null,
                        Key("Run Build Task…", "Ctrl+Shift+B", C, S, (byte)'B')),
                    _ => null,
                };

            default:
                return null;
        }
    }
}
