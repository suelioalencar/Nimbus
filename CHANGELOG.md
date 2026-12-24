# Changelog

All notable changes to PearUI are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Changed
- **PearUI is now Nimbus.** New name, executable (Nimbus.exe), installer (Nimbus-Setup) and install folder (`%LOCALAPPDATA%\Nimbus\app`). Based on PearUI by Guru Swarupa (MIT). The first start copies `%APPDATA%\PearUI` to `%APPDATA%\Nimbus` and moves start-with-Windows over to Nimbus; the installer removes an installed PearUI first.
- **SnowAir Lite is bundled** (`SnowAir\SnowAir-Lite.exe`) and Nimbus always uses that copy: another SnowAir that is running is closed and SnowAir's own start-up entry is removed.
- The Screenshot tile in Control Center starts SnowAir's area capture, and the clipboard shortcut (`Win` + `Shift` + `V`) opens SnowAir's clipboard.

### Removed
- PearUI's own clipboard history (menu bar button, popup and its settings): SnowAir does this better.
- The OpenPixel colour picker (`Win` + `Shift` + `C`).

### Fixed
- **The search box calculator read "2,5*2" as 25*2.** A comma is the decimal mark now (or the thousands mark, where the Windows region writes numbers that way), large products and percentages work, and the result shows how the expression was read.
- **File search ignores accents:** "relatorio" finds "Relatório.pdf", and the other way round. Nimbus's own file index is rebuilt once.

## [1.7.4] - 2026-12-24

### Added
- **Linux: choose which side the window buttons are on.** Settings, Desktop & Stage, Windows, Window buttons: Left or Right.

### Fixed
- **Linux: the menu bar and panel icons showed as empty boxes on a clean install.** The package now installs the icon font where the system can find it.
- **Linux: snapped windows lost their rounded corners.** Only a maximized or full-screen window is square now.
- **Linux (Fedora): the Hindi and Hebrew buttons in the welcome tour showed as boxes.** The package now brings in the fonts for them.
- The `apt`, `dnf` and `pacman` repositories are live, so the install commands in the README work.

The Windows app itself is the same as 1.7.3.

## [1.7.3] - 2026-12-23

### Added
- **Linux: a much fuller desktop.**
  - **Windows:** resize by dragging any edge or corner, snap to the edges and corners with a glass preview, snap layouts (rest on the green button, or Super+Z) and Snap Assist for the free half, drag the menu bar to move a window, and windows that ask for full screen get it.
  - **Mission Control and virtual desktops** (Super+Tab, Ctrl+Up, F3, a hot corner) and **Activity Monitor** (Ctrl+Shift+Esc).
  - **A lock screen** (Super+L), a **login screen**, and a **boot animation** (a white pear with a progress bar). `sudo pearui-boot-setup` turns the login screen and the boot animation on.
  - **Per-app menus** in the menu bar, **desktop widgets** (Clock, Calendar, Date, Battery, Stats, Storage, Uptime, Weather, Year, Network, Speed Test) and **the Shelf**.
  - **Accent colours**, **Efficiency mode**, a Dock that bounces apps as they start, and **ten icon packs** in Settings (WhiteSur, McMojave Circle, Tela, Tela Circle, Colloid, Qogir, Fluent, Vimix, Reversal, Papirus).
  - **Settings pages finished:** Language, Frosted glass, Dynamic wallpaper and Slideshow, rebinding the Search and All Apps shortcuts, your own shortcuts, window animations, and more menu bar items (removable disks, keyboard layout, microphone and camera dots).

The Windows app itself is the same as 1.7.2.

## [1.7.2] - 2026-12-23

### Added
- **Every release now has the Linux packages too.** One tag (`v1.7.2`) builds the Windows installer and the Linux packages (`.deb` for Debian and Ubuntu, `.rpm` for Fedora, `.pkg.tar.zst` for Arch) and puts them on the same release. The Linux packages are published as apt, dnf and pacman repositories as well, so they update with the rest of the system. See the README for the install commands.

### Changed
- **The Linux "Check for Updates"** recognises a release that carries Linux packages, whatever its tag, so Windows and Linux share one version number from here on.

The Windows app itself is the same as 1.7.1.

## [1.7.1] - 2026-12-22

### Added
- **PearUI for Linux** (#110). The same menu bar, Dock, search, All Apps, Finder, Terminal, Control Center and settings, built as a complete desktop session for Debian, Ubuntu, Fedora and Arch, with its own Wayland compositor. It is a separate edition with its own packages and releases (tags that start with `linux-v`); nothing in the Windows app changes because of it. See the README and `linux/`.

### Changed
- **The Windows source now lives in `windows/`** (the app, the installer, the Store package and the native helper moved there; the Linux edition is in `linux/`). The build, the installer and the release workflow follow the new paths. If you build PearUI yourself, use `windows/src/PearUI`, and `install.ps1` still works from the repository root.
- **The README covers both editions**, with install steps for Windows and Linux.

The Windows app itself is the same as 1.7.0.

## [1.7.0] - 2026-12-21

### Added
- **Pin background apps to the menu bar** (#100, #107). Right-click an app in Background apps and choose "Pin to Menu Bar" to give it an icon of its own next to the arrow. Click opens the app; right-click offers Open, Quit, Move Left, Move Right and Unpin. A pinned icon shows only while the app is running, like a tray icon.
- **Excluded apps list for the Mac window buttons** (#102, #105). Settings → General → Mac window buttons → "Excluded apps" lists the programs that never get the buttons, each with a Remove button. Add one from the apps running now, by typing a name (`slack` or `slack.exe`), or by browsing for an `.exe`. Useful for apps that draw their own title bar (Electron, Flutter, Qt, chat and meeting apps).
- **Choose the input method from the menu bar** (#103, thanks to FlozeIII). Right-click the input chip, or click it where the layout has no Chinese/English mode, to pick from your enabled input methods and keyboard layouts. With several input methods of one language the chip tells them apart (拼 and 狼 for Microsoft Pinyin and Weasel, US and UK for English layouts), and a ⇪ in front shows that Caps Lock is on.
- **Right-click the Wi-Fi and Bluetooth tiles in Control Center** (#104, thanks to FlozeIII) to pick a network or connect a paired device, the same menus as the menu bar icons.
- **SHA-256 hashes with every release** (#99, #106). The release notes list the hash of the installer and of the Store package, and `SHA256SUMS.txt` is attached, so a download can be checked against what the release workflow built (`Get-FileHash <file>` in PowerShell).

### Changed
- **The input chip is a bordered badge** and follows the window in front more closely: it reads the real focus window, sees English mode switched with Shift in browsers and Electron apps, and checks twice as often (every 250 ms), only while the menu bar is showing.

### Fixed
- **A right-click on the input chip no longer opens its menu and closes it again at once** on a Precision Touchpad (a two-finger tap can fire twice).

## [1.6.9] - 2026-12-11

### Added
- **Temperature unit for the Weather widget** (#92). Settings → Desktop → Widgets → "Temperature unit": *Automatic (by region)*, *Celsius* or *Fahrenheit*. Automatic is the old behaviour.
- **Custom menu bar clock format** (#68). Settings → Menu Bar → Clock → "Custom format" takes a .NET date and time format such as `yyyy/MM/dd HH:mm` or `ddd MMM dd HH:mm:ss`, with a live preview under the box. Empty, or a format that is not valid, uses the options above it.
- **Stage Manager can keep other windows open** (#91). Settings → Desktop → Stage Manager → "Keep other windows open when I switch apps" (off by default) stops it minimizing the previous app, so two windows can stay side by side. The strip still lists them.
- **Sign in to the network from the Wi-Fi menu** (#88, thanks to FlozeIII). The menu has a "Sign in to the network…" entry that opens the sign-in page of a captive portal (campus, hotel), or says you are online. It asks in the background and never holds the menu back for more than a third of a second.
- **Icon picker for local .icns and .png files** without an API key, also in the Dock menu (#84, thanks to FlozeIII).

### Changed
- **Animations stay in step on high refresh rate displays** (Motion, the cursor finder and the Stage Manager strip).

### Fixed
- **Duplicate notification banners** (#89, #94, thanks to FlozeIII). A notification that fell out of the list but stayed in Windows' database was shown again on the next check, so the same banner could appear several times. Rows already seen are now remembered, and an identical banner is not shown twice within 3 seconds. It still appears in the list.
- **Clicking a notification, or an app in Background apps, wakes an app that is hidden in the tray** (#89) instead of starting a second copy that opens on a login screen.
- **The window buttons no longer flicker, clip or sit in the wrong place** (#90, thanks to FlozeIII). The overlay is placed before it is shown, so it no longer flashes at the previous window's spot. On a maximized window the dots stay inside the visible title bar, and they are hidden for a window that is covered or hidden. The strip over an app's own buttons is painted with the title bar's top, middle and bottom colours instead of one flat colour. The dots no longer stay behind when their window closes.
- **A crash in the window buttons** ("The root Visual of a VisualTarget cannot have a parent", #95). A window event arriving while the overlay was being shown started a second `Show()`. A call made during one is now retried a moment later.
- **The menu bar clock keeps the time together next to a right-to-left date** (#87, thanks to NetanelHarris).
- **Efficiency mode is no longer switched on by mistake on AC power** when Windows' Energy Saver override is armed (#82, thanks to FlozeIII).
- **In-app window buttons answer animation requests reliably** and the border inset is the same on both sides (#83, thanks to FlozeIII).

## [1.6.8] - 2026-12-06

### Added
- **Mission Control button in the Dock** (#74). Settings → Dock → "Show a Mission Control button in the Dock" (off by default) adds a button next to All Apps that opens Windows Task View, the same as Win+Tab. Right-click it to remove it.
- **Status items from other programs** (#73). Settings → Menu Bar → "Show status items from other programs" (off by default). A program writes a small JSON file to `%LOCALAPPDATA%\PearUI\widgets` and its text appears in the menu bar, like SwiftBar or Waybar: `{ "id": "metor", "text": "¥41.41", "tooltip": "AI Quota Monitor", "status": "ok", "onClickCommand": "metor://toggle" }`. `status` is `ok`, `warn` or `error`. The folder is re-read every few seconds. Clicking opens `onClickCommand`, which must be a URI (`app://…` or `https://…`); program paths, command lines and `file:` links are refused because any program can write to that folder. Items can be moved, dragged and hidden like the built-in ones. Up to 20 files, 16 KB each, text cut at 40 characters. The setting has an **Open folder** button, a **Create example script** button (a PowerShell script that shows the CPU load), and a `sample.json` template that is placed in the folder (it stays hidden until its text is filled in).
- **Weather widget.** Add it from Settings → Desktop → Widgets, then type a city in "Weather widget city". Shows the temperature, conditions and today's high and low; Medium adds the next three days. Click it to refresh. Data comes from Open-Meteo (no account or key); only the city name is sent, at most every 20 minutes and only while the widget is on the desktop. Fahrenheit is used where the region is not metric.
- **Control Center quick tiles.** A row of tiles for Screenshot, Record, Airplane mode, Hotspot, Location and Night Light. "Edit Controls" adds, removes and reorders them, and the choice is saved in settings. Airplane mode turns the radios off and back on, Hotspot uses Windows' tethering, and Location and Night Light open their Settings pages.

### Changed
- **Buttons have capsule corners** in Settings and the other windows (#80, #81), like macOS 26 buttons. The Dock's "Capsule" and "Default" corner buttons now match.
- **Control Center has a floating macOS 26 look**: rounder glass cards with a bright edge and soft shadows, with no panel behind them.
- **Shake to find cursor is off by default** for new installs (turn it on in Settings), and the pointer grows to 2.4 times its size instead of 3.6 (#72). Settings you already saved are kept.

### Fixed
- The Settings window no longer opens taller than the screen, which left its title bar out of reach on small or high-DPI displays (#66).
- **Apps that close to the tray (such as QQ) now come back with one click in Background apps** instead of opening a second copy after 3 seconds (#76, thanks to FlozeIII; follow-up to #51). PearUI now sends the click Electron actually listens for, tries more tray icon numbers, and sends a double-click if no window shows within about a second.
- **The window buttons fit the title bar of apps like Discord** whose bar and page share a colour and are split by a thin line: the strip that covers the app's own buttons is now measured down to that line (#69, thanks to speed-spin).
- **The strip over an app's own window buttons stays in front** when the app reorders its window (#70, thanks to speed-spin).
- **The green button shows "restore" (arrows pointing in) on a maximized window** and "expand" on one that can still grow (#71).

## [1.6.7] - 2026-12-04

### Added
- **Efficiency mode.** Settings → General → "Efficiency mode": *With Energy Saver* (the default), *Always* or *Off*. While it is on, PearUI refreshes the menu bar every 15 seconds instead of 3, checks windows, the Dock edge and Hot Corners less often, refreshes widgets at most every 10 seconds, skips window animations, treats motion as reduced, and asks Windows to run it as an efficient background process (EcoQoS, low memory priority). With Energy Saver it follows Windows' own Energy Saver switch, also while plugged in. *Measured* on one laptop over 30 seconds of idle desktop: PearUI used 37% fewer CPU cycles with the mode on, and drew 22 frames instead of 96. The setting is `EfficiencyMode` (`Auto`, `On`, `Off`) in settings.json.
- The Efficiency mode text is translated into the same 15 languages as other recent additions (unreviewed by native speakers).

### Changed
- **PearUI does less work while the desktop is idle**, with or without Efficiency mode. *Why:* a per-task profile showed the idle cost came from a few checks that repeated work whose answer had not changed. *What changed:*
  - Hot Corners skip their check while the pointer has not moved, and read the display layout once (again when it changes) instead of on every tick (6% of PearUI's idle CPU to under 1%).
  - The microphone and camera indicator reads Windows' privacy settings only when they change, watched through the registry, with a re-read every 30 seconds in case a change is missed (2% to 0.2%).
  - The menu bar's network icon is updated when Windows reports a network change, with the same 30-second safety re-read (3% to 0.4%). Control Center and About This PC still read the network directly.
  - The volume icon asks the sound device once per refresh instead of twice (1.2% to 0.7%).
- **PearUI goes back to normal priority after start-up.** It still starts at high priority so the desktop is ready quickly, and drops to normal 30 seconds later, once start-up work is done.

### Fixed
- **One failing start-up step no longer leaves PearUI running with no menu bar or Dock.** *Why:* an error in any part of start-up (a hook, a widget, a setting) stopped everything after it, so the process stayed alive with nothing on screen (issue #63). Each step now runs on its own, and a failing one is written to `error.log` with its name.
- **The auto-hide Dock appears when you push the pointer to the bottom edge, also over a window's resize border.** *Why:* the reveal band was 2 pixels thick and the resize border of a window at the bottom of the screen took the pointer first (#65). The band is now 8 DIP.
- **The excluded apps list (Window controls) matches names the way you type them.** `notepad`, `Notepad` and `notepad.exe` all exclude Notepad, in the overlay buttons and in the buttons added inside apps. *Not changed:* buttons are still drawn on maximized windows (#54).
- **Widgets stay under your apps and keep their place.** After Show Desktop a widget no longer stays on top of the next app you open, and widgets no longer shift under the menu bar after a restart or when the display layout changes; they are placed again once Windows has settled.
- **The minimize and restore genie plays for windows that did not start with it.** *Why:* the effect needs a picture of the window, and a minimized window cannot be photographed, so windows minimized another way (or never in front) just flashed back. PearUI now keeps a picture of up to 8 recent windows while they are visible, and keeps it after a restore.
- **Finder has the genie too.** The yellow button, a click on its Dock icon and the first opening from the Dock all play it. Clicking the Finder Dock icon while Finder is in front now minimizes it into the Dock; clicking again brings it back. Opening Finder in other ways (Win+E) shows it without the effect.
- **About This PC → Network no longer lists filter drivers as adapters.** *Why:* with USB tethering, Windows lists each filter bound to the phone's adapter (WFP, QoS Packet Scheduler, Native MAC Layer) as its own interface, which filled the tab with duplicate "Ethernet connection" cards.
- **Opening PearUI again while it is running shows Settings.** *Why:* the running copy was asked to open Settings, but the call failed (`TargetParameterCountException` in the error log) and nothing appeared. A test now catches this kind of call.

## [1.6.6] - 2026-12-03

### Added
- **An input method chip in the menu bar (中 / 英 / EN…).** Settings → Menu Bar → "Input method" (off by default) adds a chip that shows the keyboard of the window you are typing in: 中 or 英 for the Chinese IME, あ or A for Japanese, 한 or A for Korean, and the language code (EN, DE, FR…) for other layouts. It follows the window in front and is checked twice a second. Click it to switch an IME between its native mode and letters (what Shift does in Microsoft Pinyin); on other layouts it opens Windows' keyboard settings. Like the other status items it can be moved or hidden with a right-click. *Why:* with the Windows taskbar hidden there is no other sign of the IME's mode. Requested by @FlozeIII (#53).
- **Background apps are split into "Apps" and "Background services", and tray apps come back with one click.** Apps you know (they have a Start menu entry or a tray icon of their own: Discord, Telegram, Steam…) are listed first; helpers and services (compilers, overlay renderers, the Windows Security icon) below. For Electron apps (QQ, Discord, Slack), clicking a tile sends the click their tray icon would get, so their window comes back even with the Windows taskbar hidden; if no window shows up within three seconds, PearUI starts the app the old way. The Dock does the same. Windows offers no way to list or click the tray icons of other apps. Requested by @FlozeIII (#52).
- **A corner radius for the Dock.** Settings → Dock has a new "Corner radius" slider (0 to 50), a "Capsule" button for a pill-shaped Dock that stays round at any icon size, and "Default" to go back to the usual look. *Why:* the plate had one fixed radius, so a tall Dock looked like a rounded rectangle. *Note:* Windows only rounds the blur behind the Dock a little, so choosing a radius draws the Dock without the blur behind it (the same look at every value); Default keeps the blur. Suggested by @FlozeIII (#49).
- **The clock can sit in the middle of the menu bar**, as in elementary OS. Turn on "Show the clock in the middle of the menu bar" in Settings → Menu Bar; it is off by default. The status items stay on the right and the app menus stop short of the clock. When the items on the right would reach the clock, it moves back to the right end until there is room again, and a playing song's name is hidden first so the clock can stay in the middle. Its calendar opens centred under it. (#56)
- **Battery saver switch in the battery menu.** One click turns Windows' Energy Saver on or off. *How:* Windows has no public API for this, so PearUI writes the same internal setting the Windows Settings toggle uses, then reads it back; the switch only flips when Windows reports the change. If the setting can't be read, or a future Windows update ignores the change, the row opens Windows' battery saver page instead, so it never shows a state that isn't real. No administrator rights are needed. (#57)
- The clock and battery saver text is translated into the same 15 languages as other recent additions (unreviewed by native speakers).

### Changed
- **The Shelf opens when you rest the pointer on its edge tab.** The tab is the thin strip at the right edge of the screen. The Shelf slides out after a quarter of a second without taking the keyboard focus from the app in front, and goes away again half a second after the pointer leaves it (click it, or press a key in it, to keep it open). Dragging files onto the tab works as before.
- **Documents on the Shelf show their file icon instead of a grey tile.** A PDF's preview is a page with the file-type badge on it, which looked like a smudge at this size. Pictures and videos still show a preview. The hide button is a clear chevron instead of a faint symbol, and Clear and hide are the same height.
- **Notification banners look like current macOS (Sonoma).** The banner has rounder corners (20 instead of 12), a frosted material, a smaller icon, two lines of text at most and no time on the card, and it is a little narrower. Settings → Menu Bar has "Modern banner style" to go back to the older look (`NotificationStyle`: `Sonoma` or `BigSur`). *Note:* Windows' own blur can only round a window's corners a little, so the modern banner is drawn by PearUI: it shows your wallpaper blurred behind it under a light tint (windows open behind it do not show through). Suggested by @FlozeIII (#50).
- **The Stage Manager strip now comes only when you push the pointer to the left edge.** Before, it also showed by itself whenever the window in front did not reach it: on the empty desktop, or when you pressed the pear button (the menu is the window in front then), and its thumbnails were drawn over the menu. Settings → Desktop & Stage Manager has "Show the strip only when the pointer is at the left edge" (on by default); turn it off for the old behaviour. The strip also stays under any PearUI menu or popup that overlaps it.

### Fixed
- **The window buttons fit each window's real title bar.** *Why:* they were clipped at the end of the bar (the strip was 1 DIP too narrow for three dots), were carried off-screen when a window moved past a monitor edge, overhung a shorter title bar or reached into the app when its bar sat under the menu bar, flickered while a window was dragged, were sometimes painted in the previous window's colour on dark apps and had the wrong height on maximised windows. PearUI now measures each window's visible title-bar height, keeps the buttons and the cover inside the work area, takes the cover's colour from several points, and holds colour and height while a window is dragged. PearUI is also built for x64 only, so a build with a 32-bit SDK can no longer produce a 32-bit PearUI that never shows. The Snipping Tool is left alone. Thanks to @2cp (#55).
- **No duplicate window buttons in right-to-left title bars (Hebrew).** The window buttons now follow the side the app's own caption buttons are on, window by window, instead of always the right (`WindowControlsPosition` in settings.json now defaults to `Auto`; `Left` and `Right` still fix the side, and an earlier `Right` becomes `Auto`). The strip covers the app's own buttons on whichever side they are. Thanks to @NetanelHarris (#46, fixes #45).
- **The Stage Manager strip, notification banners and other pop-ups no longer vanish while the desktop is in front.** *Why:* after Win+D or a click on the desktop, the desktop window counted as a full-screen game (it covers the whole display with no title bar), so PearUI kept its surfaces hidden "over a game".
- **The Stage Manager strip no longer covers the pear menu (and other popups at the left edge).** *Why:* the strip put itself on top of all other topmost windows every time it was placed or revealed, so when you pressed the pear button at the left edge it slid in above the menu that had just opened. It now stays directly under any PearUI menu or popup that overlaps it.
- **The Dock no longer stays hidden at the bottom edge behind another window.** *Why:* a normal window (a maximised browser, for example) could end up above the Dock in the stacking order even though the Dock is a topmost window, so when you pushed the pointer to the bottom edge the Dock slid up behind it. Only a switch of virtual desktop raised it again. PearUI now checks every couple of seconds, and when the Dock is revealed, whether a visible normal window is above it, and puts the Dock back on top if so.
- **Apps that close to the tray can be brought back while the taskbar is hidden, and are no longer started twice.** *Why:* with "Hide the Windows taskbar" on, the tray icon of an app such as QQ cannot be clicked, and its only window is parked off-screen, so the Dock and Background apps started the program again (QQ then showed its login screen, "already logged in"). Now, for Electron apps (QQ, Discord, Slack, WhatsApp…), PearUI sends the click its tray icon would have received instead of starting a second copy. Other programs open as before. Settings → General also explains that tray apps are opened from the Dock or Background apps. Reported by @FlozeIII (#51).

## [1.6.5] - 2026-12-03

### Changed
- **PearUI now runs on .NET 10** (it was .NET 8). Building from source needs the .NET 10 SDK; the installer and `install.ps1` fetch the matching runtime.
- **Restarting PearUI no longer goes through `cmd.exe`.** *Why:* the old restart ran `cmd /c ping … & start …`, a pattern antivirus programs often take for malware, and Windows Defender flagged PearUI as `Trojan:Win32/Wacatac.B!ml` because of it. *What changed:* PearUI starts the new copy directly, and that copy waits for the old one to let go of the single-instance lock.

### Fixed
- **Settings, About This PC and Activity Monitor no longer seem to vanish.** *Why:* with the Windows taskbar hidden, these windows were not in the Dock, Alt+Tab or Mission Control, so once another app came in front there was nothing to bring them back with. *What changed:* they now count as apps and appear in all three. They also have a minimize button now (still not resizable), because Stage Manager only takes windows that can be minimized.

## [1.6.4] - 2026-12-02

### Added
- **Hebrew (עברית)** is now a built-in language, bringing PearUI to 17 languages. Choose it in Settings → General or onboarding; "System" picks it on a Hebrew Windows. Text is laid out right to left, and the Settings pages and Finder (sidebar, icon grid and path bar) are mirrored. Texts added after this release's Hebrew table, such as the Shelf, widgets and clipboard filters, stay in English for now. Thanks to Netanel Harris (@NetanelHarris). (#39, #40)
- **Clipboard history filters, and copied images if you want them.** Filter the history by All, Text, Links or Images. Settings → Menu Bar has "Keep copied images", off by default because screenshots can be private: when it's on, images copied without any text (up to 8 megapixels, the 30 most recent unpinned ones) are kept encrypted for your Windows account on this PC. Turning it off stops saving new images; saved ones stay until you delete them or clear the history.
- **The Shelf**, a place to hold files while you gather them. Drop files on it (or on the thin tab at the right edge of the screen), switch apps, then drag them all out together. It keeps links only, so nothing is copied or moved, and it remembers them between restarts. Open it from a hot corner or a keyboard shortcut ("Show or hide the Shelf"); it works fully from the keyboard (`Ctrl` + `V` adds copied files, `Enter` opens, `Delete` removes, `Esc` hides). Turn it on in Settings → Desktop & Stage. Like clipboard history, its saved list is never overwritten when it can't be read.
- **Desktop widgets:** Clock, Calendar, Battery and System Stats, each in a small or medium size. They sit behind your windows, never take the keyboard focus, and pause while the PC is locked or a full-screen app is in front. Add and resize them in Settings → Desktop & Stage, drag one to move it, or right-click it for its size. A keyboard shortcut ("Show or hide widgets") can turn them all on or off.
- The new text is translated into the 15 languages that existed before Hebrew (unreviewed by native speakers, like the earlier ones).

### Changed
- **Vietnamese translations updated** for 1.6.2 and 1.6.3, including the new Sound output list and the Hot Corner shortcut message, and more of About This PC (its tabs and hardware labels) is now translated. Thanks to Khánh Đăng Đỗ Trần (@0908-kd). (#47)

### Fixed
- **About This PC no longer breaks on Vietnamese and other languages that write a decimal comma.** *Why:* the Wi-Fi icon's shape was written with the language's own number format, so a comma in the numbers made the shape unreadable and the Overview and Network tabs failed. *What changed:* it is always written the same way. Thanks to Khánh Đăng Đỗ Trần (@0908-kd). (#47)
- **Clipboard history is never wiped by a file PearUI couldn't read.** If the saved history can't be read when PearUI starts (the file is locked or damaged, for example), PearUI now leaves it untouched for that session and tries again at the next start. It used to save an empty history over it.
- **Events from calendar links show their real length.** They used to end the moment they started, so an event lasting several days showed only on its first day.

### Security
- **Clipboard history respects both ways Windows lets an app opt out.** Content an app marks as "don't keep in clipboard history" through either Windows clipboard format is now skipped; before, only one of the two formats was checked. If the clipboard changes while PearUI is reading it, that capture is dropped rather than mixing two copies.
- **A calendar link can no longer stall or flood the calendar.** A calendar larger than 10 MB is refused with a clear message. A repeating event that never happens, or one that repeats every minute or second, is left out with a note instead of freezing the calendar popup, and reading a calendar gives up after 10 seconds.

## [1.6.3] - 2026-12-02

### Added
- **Choose your sound output from the menu bar.** The Sound popup now lists your playback devices (speakers, headset…) under "Output", with a check on the current one. Click another to make it the default for apps, media and calls. It only shows when Windows has two or more active devices.

### Changed
- **Less space between Control Center and the date and time** in the menu bar.

### Fixed
- **Mouse and keyboard no longer drop out for a second or two while gaming.** *Why:* PearUI's global keyboard and mouse hooks ran on the UI thread, and Windows holds every key press and click, in every app, until a hook answers, so a busy PearUI froze input system-wide. *What changed:* the hooks now run on their own high-priority thread that does nothing but answer them. Thanks to rgourley (@rgourley). (#23, #35)
- **The Sound popup and the volume icon showed "muted" when the sound was on.** *Why:* the call that finds your audio device failed every time inside PearUI, so the volume read as "none". *What changed:* the device is now found the same way the app volume mixer already does it.

## [1.6.2] - 2026-12-01

### Added
- **Tab cycles through your search results.** In All Apps and in Spotlight search, Tab moves to the next result and Shift+Tab to the previous one, wrapping around at the ends. All Apps now highlights the selected app while you search, and Enter opens that app (it used to open the first app on the page, with nothing showing which one that was).
- **A custom keyboard shortcut for each Hot Corner.** Choose "Custom Shortcut…" in a corner's list in Settings, record the keys, and PearUI presses them when the pointer rests in that corner, for example Win+Shift+S for a screenshot. The shortcut needs Ctrl, Alt, Shift or the Windows key (function keys can stand alone), and like the other corners it stays quiet over a game or a full-screen app. Thanks to Glladios (@Glladios) for the idea. (#20)

### Changed
- **PearUI uses less memory while it sits in the background.** A few seconds after start-up, and then every few minutes, it hands memory it no longer needs back to Windows, and it runs with a leaner garbage collector.
- **Vietnamese translations polished** for the 1.6.1 features, with the remaining Finder and disk texts translated. Thanks to Khánh Đăng Đỗ Trần (@0908-kd). (#30)
- **The last Finder texts are translated in every language:** "Removable Disk" and the two messages shown when an archive cannot be opened or unpacked (unreviewed by native speakers, like the earlier ones).

### Fixed
- **About This PC shows more of your hardware correctly.** The battery's design and full capacity and its charge cycles now appear on laptops where Windows only lets administrators read them. Virtualization shows as on when Hyper-V or Core Isolation hides the BIOS setting. Cache sizes under 10 MB keep their decimals, and under 1 MB show in KB (512 KB no longer reads as 1 MB). Memory makers are recognised from the long 12-character codes some laptops report (Samsung, SK hynix and others). Drives are listed even when Windows' storage query returns nothing, and a laptop's own screen is named "Built-in Display" when Windows gives it no name. Thanks to Khánh Đăng Đỗ Trần (@0908-kd). (#33)
- **The auto-hiding menu bar comes back while All Apps is open.** *Why:* the check that keeps the bar away from full-screen games also counted All Apps, a window that covers the whole screen, so moving the pointer to the top edge did nothing while it was open. *What changed:* PearUI's own windows are no longer mistaken for a game, and real games and full-screen apps are still left alone.

## [1.6.1] - 2026-12-01

### Added
- **Finder**, PearUI's own file browser in the style of the Mac one, opened with `Win` + `E` in place of File Explorer (press it again while Finder is in front to hide it; it keeps its place). Settings → General has "Win+E opens Finder instead of File Explorer" to get File Explorer back, and the Dock's File Explorer icon follows it.
  - A frosted window with a see-through sidebar (Favorites, OneDrive, This PC, your drives, Recycle Bin), back and forward, icon and list views, sorting, search, a path bar, and the red, yellow and green buttons.
  - Pictures, videos, PDFs and documents show a real preview instead of a generic icon.
  - Opening a zip unpacks it next to itself, as Finder does (a folder named after the archive, or the single item inside it); tar, gz, 7z and rar work too. Compress in the right-click menu makes a zip.
  - **Recycle Bin** in Finder's own look, over the real bin, so anything deleted anywhere shows up: Put Back, Delete Immediately and Empty. The Dock's Trash icon opens it.
  - **This PC** shows each drive as a card with a bar of how full it is and "x free of y", C: first.
  - Space shows Quick Look; Enter opens; F2 renames; Delete moves to the Recycle Bin; Ctrl+Shift+N makes a folder; copy, paste and drag and drop work. Dragging the window to the top edge zooms it below the menu bar.
  - Finder shows as running on the Dock icon, in Alt+Tab and in Mission Control, and the menu bar reads "Finder" with its own File, Edit, View and Go menus.

- The Downloads stack's button reads "Open in Finder" and opens Finder at Downloads (File Explorer when Win+E is set to it). Its file thumbnails show real previews, the right way up.
- The Dock's Trash icon and its right-click Open open Finder's Recycle Bin (Windows' own when Finder is turned off).
- The new Finder text is translated into all 15 languages (unreviewed by native speakers, like the earlier ones).

- **Every language is brought up to date.** The 1.5.8 to 1.6.0 features were still in English in most languages: Activity Monitor, the Alt+Tab switcher, the Mac window-button, Dock and Reveal delay settings, the power-menu countdowns, the winget command descriptions, the Performance and Debloat pages, the context menus and the menu bar extras. About 2,800 translations were added across the 14 other languages; Simplified Chinese had the most missing (it was reported with a list of the gaps) and now has them all. Like the earlier ones, they were written for this release and haven't all been reviewed by native speakers, so corrections are welcome. The Dutch "Print…" menu item now reads "Afdrukken…".

### Fixed
- **Windows apps no longer show their own minimize, maximize and close buttons when they open.** Calculator, Settings and other Windows (Store) apps create their window hidden and reveal it a moment later, and PearUI only gave them their red, yellow and green buttons after that, so Windows' buttons showed for a blink first. The buttons are now made while the window is still hidden and appear in the same frame as the window. This needs the helper inside the app (Settings → General → "Put them inside each app").

## [1.6.0] - 2026-11-30

### Added
- **Mac-style window animations.** The red button fades the window out. The yellow button pulls it into its Dock icon with the genie effect, narrowing to a thin neck at the icon, and clicking that icon opens it back out of the Dock. A click on a Dock icon now toggles: the app in front minimizes into the icon, a minimized app opens out of it. It works for the buttons on every window (including the ones inside other apps) and for Window → Close / Minimize in the menu bar. Hold Shift while minimizing or restoring for slow motion. Windows that PearUI did not minimize itself, and games, are restored as before without the animation. It plays whatever the "Animation effects" switch in Windows says; turn it off with "Animate closing and minimizing" in Settings → General.
- **Reveal delay and ignored corners for the auto-hiding menu bar.** With "Automatically hide and show the menu bar" on, two new sliders in Settings → Menu Bar set how long the pointer must stay at the top edge before the bar appears (0–2000 ms, 120 ms as before) and how much of each top corner is ignored (0–400 px, off by default), so the bar stops popping up by accident. Thanks to Nikhil (@FNXDOOM). (#27)

### Changed
- **Vietnamese translations updated** for the 1.5.8 and 1.5.9 features (Activity Monitor, the Alt+Tab switcher, Mac window buttons, Stage Manager, Hot Corners, Performance and Terminal commands, and more). Right-click menus in the Dock, All Apps and Background Apps are now translated too, and the Hot Corners choices are translated while the saved value stays the same. Thanks to Khánh Đăng Đỗ Trần (@0908-kd). (#24)

### Fixed
- **Games that run in full screen no longer drop out of full screen while PearUI is running.** *Why:* a full-screen game gives up and minimizes itself as soon as another window appears on top of it, and PearUI had several ways of doing that. The main one: when a game enters full screen, Windows changes the display mode, and PearUI answered by rebuilding the menu bar and the Dock about two seconds later, which put new windows over the game every time. Smaller ones: the menu bar and the Dock could stay on top; the menu bar kept 28 pixels of the screen reserved, so the game saw a desktop too small to switch to full screen; "shake to find the pointer" drew a big pointer over the game when the mouse moved around its menus; Stage Manager could minimize the game's own window while it started; and notification banners could pop up over it. Many games also run full screen in a window with a title bar, which PearUI did not recognize as full screen. Windowed games were never affected. *What changed:* PearUI now recognizes a game (by where it is installed, or a game engine or anti-cheat next to it) and any full-screen window. While one is in front, nothing is rebuilt or shown over it, the menu bar and the Dock hide at once and return only after it has gone, the reserved screen space is given back, and shake to find the pointer, Stage Manager and notification banners stay off it. A game is also brought back the way Alt+Tab does it, and the in-app window buttons follow the same rules.

## [1.5.9] - 2026-11-30

### Fixed
- **Mac window buttons were off, and on the left, after updating.** A new default only reached people with no settings file, so everyone upgrading kept the old saved values (off, left). PearUI now carries out a one-time settings migration on the first start of this version that turns the buttons on and puts them on the right, in place of the Windows buttons. The same one-time migration also turns on the Dock and hides the Windows taskbar while PearUI runs (the taskbar comes back when you quit), which are now the defaults. After that, your own choices in Settings are never overridden.

## [1.5.8] - 2026-11-30

### Added
- **Activity Monitor**, styled after the Mac app, opens in place of the Windows Task Manager. Press `Ctrl` + `Shift` + `Esc`, choose Force Quit… in the pear menu, or search for "Activity Monitor". Tabs for CPU, GPU, Memory, Energy, Disk and Network list every process, with a live graph and totals under the list, a search box, and a button to quit the selected process (Quit asks it to close, Force Quit ends it at once). Without administrator rights Windows gives no per-process network traffic, so the Network tab graphs the whole machine. Turn the shortcut off in Settings → General to get the Windows Task Manager back.
- **Mac window buttons on every window.** Windows get red, yellow and green buttons at the top right in place of the Windows minimize, maximize and close buttons. On by default; turn it off in Settings → General ("Mac window buttons"). A second checkbox, "Put them inside each app" (on by default), loads a small DLL (`PearHook64.dll`) into ordinary apps so every window has the buttons, not only the one in front. Apps that draw their own title bar (Brave, VS Code, Discord, Steam, File Explorer, Store apps) get a matching strip over it. Games, 32-bit apps, apps running as administrator and programs listed in `WindowControlsExcludedApps` are never touched. If an app freezes its buttons hide until it answers, and everything comes out of the apps when you switch it off or quit PearUI.
- **Traffic lights in PearUI's own windows** (Settings, About This PC, Activity Monitor, Terminal, the update window and the Welcome tour), in the same order and on the same side as the ones on other apps. They show their symbols on hover and go grey while the window is not in use.
- **Mac app switcher on Alt+Tab.** Hold Alt and press Tab for a row of app icons (one per app, most recently used first); keep pressing Tab or use the arrow keys to move, and let go of Alt to switch. While it is open, Q quits the selected app, H hides it and Esc closes the switcher. A quick tap goes straight to the previous app, and it leaves Alt+Tab to Windows while a game is in front. Turn it off in Settings → General.
- **Vietnamese (Tiếng Việt)** is now a built-in language, bringing PearUI to 16 languages. Thanks to Khánh Đăng Đỗ Trần. (#21)

### Changed
- **Dock magnification** follows the pointer more closely and feels more like macOS: the icon under the pointer always reaches full size, even near the ends of the Dock, neighbouring icons make room smoothly instead of overlapping, and the spring reacts faster while you hover and settles gently when you leave. Thanks to Khánh Đăng Đỗ Trần. (#22)
- A new File Explorer icon in the default icon set.

## [1.5.7] - 2026-11-29

### Added
- **Languages.** PearUI now follows the language of Windows and ships with 15 languages built in: English, Português (Brasil), Español, Français, Deutsch, Italiano, 日本語, 한국어, 简体中文, Русский, हिन्दी, Türkçe, Nederlands, Polski and Bahasa Indonesia. The Welcome tour starts with a language step (like macOS Setup), and you can change it later in Settings → General (restart PearUI to apply). Anything without a translation stays in English. Translations were written for this release and haven't all been reviewed by native speakers, so corrections are welcome. To add a language, copy `src/PearUI/Core/LocPtBr.cs`, translate the values and add one line to `Loc.Languages`. (#12)
- **Move and snap windows from the menu bar.** The empty part of the menu bar works like the title bar of the window in front: drag to move it (a maximized window is restored first) and double-click to maximize or restore. Near the edges of the screen the window snaps, with a glass outline showing where it will go: maximize at the top, halves at the left and right, quarters in the corners. Hold it at the far left or right edge to carry it to the next virtual desktop.
- **Arrange the menu bar status items.** Drag the items on the right of the menu bar into the order you like, or hide them behind a button, like the hidden icons of the Windows taskbar. Click a hidden item to use it; right-click it to bring it back to the bar.
- **A full-screen power menu**, like KDE's: the blurred wallpaper with Sleep, Restart, Shut Down, Log Out and Lock in the middle. Restart, Shut Down and Log Out count down (30 seconds for Restart and Shut Down, 10 for Log Out) and then happen by themselves; click the action again to go right away.
- **Force Quit** in the right-click menu of a running app in the Dock, below Quit. It ends the app right away, without asking it to close, for apps that have stopped responding. Unsaved work in that app is lost. (#14)
- **Accessibility statement** (`ACCESSIBILITY.md`): what PearUI aims for, what is known not to work yet, and how to report a barrier.
- **GitHub Discussions** for questions, ideas and showing your setup.

### Changed
- The arrow of the background-apps button turns to point down while its popup is open (#11).
- The song in the menu bar shows its name only while there is room: when the app menus and the items on the right would run into each other, only the play or pause icon is left.
- The pear menu has **Restart PearUI**.
- Restart, Shut Down and Log Out no longer ask "Are you sure?" in a box; the power menu's countdown replaces it.

### Fixed
- Stage Manager shows the window itself in its strip instead of just the app icon, even for windows you minimized yourself or that were open before it started (it no longer needs the window to be opened first). Those previews are live and flat; windows it tucked away itself keep their tilted picture.
- The sound item in the menu bar no longer disappears and comes back now and then: it is only hidden when there really is no sound device, not when Windows misses one answer.
- **Sleep** on PCs that only have Modern Standby (many laptops) now works: PearUI locks the PC and Windows goes to sleep by itself after the idle time set in Windows, instead of the command silently doing nothing.
- Notifications you dismiss or clear in PearUI are now removed from Windows' own list too, so they don't come back.

## [1.5.6] - 2026-11-29

### Added
- **Notifications in PearUI's own look.** Windows notifications slide in at the top right as PearUI banners: click one to open its app, press the x to close it, or swipe it to the right to throw it away. The bell in the menu bar lists the same notifications (swipe one to clear it, or use Clear All) and has the Do Not Disturb switch. Windows' own pop-up banners are turned off for your apps while this is on (the notifications still reach the list) and come back when PearUI quits or you switch it off in Settings → Menu Bar. PearUI only reads the notifications Windows already stores on your PC.
- **More menu bar items**, each one switchable in Settings → Menu Bar:
  - **Disks**: how full each drive is; click one to open it.
  - **Brightness**: a slider, shown when the screen supports it.
  - **Microphone and Camera**: always there, orange or green with the names of the apps while one is using it. From there you can turn the microphone or the camera off for every app. Windows' own Settings page applies the change, out of sight for a second or two, and you are taken back to the window you were in. The icon is slashed while it is off.
- **Menus that suit the app in front.** The menu bar shows ready-made menus for common apps instead of the same five for everything: browsers (Chrome, Brave, Edge, Firefox, Vivaldi, Opera) get History and Bookmarks, File Explorer gets a Finder-style Go menu and view modes, and VS Code gets Selection, Go and Terminal. Every item sends the app's own keyboard shortcut.
- **Calendar.** Click the clock for a calendar and your agenda. Add your Google, Outlook or iCloud calendar with its private iCal link (kept encrypted for your Windows account).
- **Drop-down Terminal** (Settings → General, off by default), like Yakuake: `Win` + `T` slides PearUI Terminal in from the top of the screen to the middle, and the same key slides it back up and away. It keeps its size and its tabs, and can also slide away when you click somewhere else.
- **Your own order in All Apps.** Press and hold an app and drag it: drop it on the edge of another tile (a bar shows where it will go) to place it there, or on the middle of a tile to make a folder. You can also right-click an app or folder and choose Move Earlier, Move Later or Move to Start, and "Sort Alphabetically" puts everything back. Folders come first unless you switch that off in Settings → Desktop & Stage. The background-apps flyout can be ordered too (right-click an app).
- **Run as Administrator** in the right-click menu of an app in All Apps, in the Dock and in the background-apps flyout.

### Changed
- **Control Center** has a new look, closer to macOS Big Sur: one card for Wi-Fi, Bluetooth and Dark Mode, a Focus card, Stage Manager and Screen Mirroring as square tiles, then Display, Sound and now-playing, all in one frosted-glass panel. The row of shortcut buttons and the right-click lists on Wi-Fi and Bluetooth are gone.
- **Rearranging Dock icons** is animated like macOS: the icon you drag lifts and follows the pointer, the others slide out of its way, and it settles into place when you let go.
- The **update window** is frosted glass like Settings and About This PC.

### Fixed
- **Focus** (Control Center) now really silences notifications. Windows only reads that setting when its notification service starts, so PearUI restarts the service when you turn Focus on or off. Before, banners from apps such as WhatsApp kept popping up until the next sign-in.

### Removed
- Apps that live in the system tray no longer show in the Dock. It shows only apps that have a window, plus the ones you pinned. The menu bar's background-apps flyout still lists and quits tray apps.

## [1.5.5] - 2026-11-28

### Added
- **App icon styles** (Settings → Dock → App Icons). Choose how every app icon looks:
  - **Original**: the apps' own icons.
  - **Big Sur**: each icon on a soft rounded-square tile, like macOS.
  - **WhiteSur**: icons from the free, open-source WhiteSur macOS icon theme, fetched on your PC for the apps that have a match (apps without one get a Big Sur tile). Newly installed apps are picked up when PearUI starts.
- **Per-app icons.** Right-click an app in All Apps and choose **Icon** to give just that app the original icon, a Big Sur tile or a WhiteSur icon. A change in All Apps also applies to the same app in the Dock, and the other way round.
- **Real macOS icons** (optional). Paste your own free API key from macosicons.com (50 searches a month) in Settings, then choose **Icon → macOS Icon…** to pick one from the community library, with the artist's name shown. Only the icons you pick are saved, on your PC. They belong to their artists and are for personal use.
- The Dock's **Downloads**, **All Apps** and **Recycle Bin** follow the icon style too, and each has the same **Icon** choices in its right-click menu. WhiteSur even has a separate picture for a full Recycle Bin.

### Changed
- Icons from every style are trimmed and sized alike, so Big Sur tiles, WhiteSur icons and macOS icons all look the same size.
- Choosing an icon style in Settings applies to every app and drops earlier per-app choices.
- The macOS icon picker waits for you to press **Search** instead of searching as soon as it opens, so you can edit the name first and save your monthly searches. It starts from the macOS name of the app (for example "Trash" for the Recycle Bin and "Finder" for File Explorer).

### Fixed
- A different macOSicons API key now starts with a fresh search count instead of inheriting the old key's.

## [1.5.4] - 2026-11-28

### Added
- **About This PC** (pear menu): a detailed look at your computer in a frosted-glass window styled after About This Mac, with your wallpaper in a circle, the system name in large type and the essentials beneath. Tabs for Overview, Processor, Memory (type, speed, usage and every memory slot with its module size, speed, maker, part number and serial number, plus empty slots), Graphics (every GPU with video memory and driver, and every display with resolution and refresh rate), Storage (every drive with type, health and capacity, and volumes with used and free space), Battery (health and cycles) and Network. Each part has its own illustration (processor, memory stick, graphics card, hard disk and SSD, a battery showing your real charge, a monitor, a Wi-Fi router and a Bluetooth adapter). Left and Right arrows move between tabs; "Copy Details" copies a summary; "System Report…" and "Software Update…" open Windows' own tools.

### Changed
- PearUI Settings has the same frosted-glass look: a translucent window with the pages as a segmented bar along the top, Windows-style minimize and close buttons, and softer, see-through cards. Up and Down arrows scroll the pages (and the wallpaper grid).
- Drop-down lists are modern: a rounded field with a chevron and a rounded floating list with soft selection.
- The hot corners picture in Settings shows your own wallpaper, and the Wallpaper page no longer sits inside an extra box.
- The welcome tour is a frosted-glass window like Settings and About This PC, instead of a full-screen overlay, and the Skip button is gone (the close button, Esc and Get Started still finish it).
- PearUI Terminal has the same top bar: no system title bar, the tabs as a segmented bar in the middle (or just the title with one tab), the shell and history buttons at the left, and Windows-style minimize, maximize and close buttons at the right.

### Fixed
- The Mac-style right-click menu now works on files in File Explorer's Details view (the columns of a row were treated as a text box, so the normal Windows menu appeared instead).
- Settings, About This PC, the welcome tour and the Terminal are readable in the light theme: their frosted glass uses a slightly stronger light tint, so dark text no longer gets lost against a dark wallpaper while the window stays see-through.
- The `info` command is easier to read on a light terminal: deeper greens for the labels, pear and bars, and darker greys.
- The window buttons and the Terminal's toolbar icons are white on the dark theme and dark on the light theme.

## [1.5.3] - 2026-11-28

### Added
- **Quick Look.** Select a file in File Explorer or on the desktop and press `Space` to preview it without opening it. Shows images, text and code, PDFs (every page, scrollable), video and audio, and a large thumbnail for other files. Folders open inside the preview, so you can browse into subfolders and files with the arrow keys or the mouse and go back with `Left` or `Backspace`. `Space` or `Esc` closes it. Turn it off in Settings → General.
- **Mac-style right-click menu** in File Explorer and on the desktop: Open, Open With, Quick Look, Move to Trash, Get Info, Rename, Compress, Duplicate, Copy, Copy as Path, New Folder, New Text Document, Paste, Open in Terminal and more. "Show More Options" (or `Shift` + right-click) opens the full Windows menu, and anywhere it does not recognise (the sidebar, column headers, the address bar) still gets the normal Windows menu. Turn it off in Settings → General.
- **Shake to find the pointer.** Wiggle the mouse and the pointer grows to a large, sharp copy that follows it, then shrinks back smoothly. Turn it off in Settings → General.
- **Auto-hide menu bar** (Settings → Menu Bar, off by default). The bar slides away and comes back when the pointer touches the top edge. While it is on, windows and All Apps use the full screen height.
- **File Explorer options** in Settings → Desktop: hide Gallery and OneDrive from the sidebar, hide file extensions, no recent files or frequent folders, and open File Explorer to This PC. Each one can be switched back off.
- **Terminal commands** (PearUI Terminal, every shell): `wg` with short winget commands (`wg l`, `wg i`, `wg r`, `wg s`, `wg su`, `wg u`, `wg ua` and more; type `wg` to see them all), and `update` to run Windows Update quietly in the background (`update all` also installs optional updates such as preview updates and drivers). The full list is in Settings → Shortcuts.
- `Win` + `E` opens File Explorer, or switches to the one that is already open, instead of opening another window. It is an ordinary shortcut you can change in Settings → Shortcuts.
- Settings → About: a Privacy Policy section and link.

### Changed
- "Open in Terminal" starts in the folder you chose, and adds a new tab when the Terminal is already open.
- Clicking outside a Dock right-click menu now closes it (the click also reaches whatever you clicked).
- The Downloads stack opens straight above its icon instead of appearing elsewhere and jumping into place.
- The menu bar clock reserves its width, so the items beside it no longer shift as the seconds change.
- Media popup: the controls are centered and previous and next sit closer to play/pause, and the buttons respond anywhere on them (shuffle was removed).
- The Terminal's history button closes the panel again.
- New app icons.

### Fixed
- The menu bar stays on top after `Win` + `D` (Show desktop) instead of disappearing behind the wallpaper.
- All Apps and the Welcome window fill the screen when the menu bar is auto-hidden.
- Quick Look no longer raises an error when it closes.

## [1.5.2] - 2026-11-27

### Added
- Virtual desktop shortcuts: `Win` + `1` … `0` switch desktops and `Win` + `Shift` + `1` … `0` move the window in front to that desktop, creating desktops as needed.
- Window number shortcuts: `Alt` + `1` … `0` jump to the numbered windows of the current desktop, in Dock order.

### Removed
- Translucent app windows, and the settings for them.

## [1.5.1] - 2026-11-27

### Added
- Wallpaper picker (Settings → Wallpaper) with an online catalog of default wallpapers from macOS, Windows and Linux, previews saved on your PC and the full image downloaded only when you pick it.

## [1.5.0] - 2026-11-27

### Added
- Menu bar popups: a now-playing card with cover art, a seek bar and controls; a volume popup with a per-app mixer; and Wi-Fi and Bluetooth menus.
- Background apps: pinned apps that run without a window show as running in the Dock.

### Changed
- Stage Manager handles windows better and animates more smoothly.
- The Dock reacts faster and more smoothly when icons grow under the pointer.

## [1.4.0] - 2026-11-26

### Added
- Clipboard history: a menu bar icon and `Win` + `Shift` + `V` open a searchable list of what you copied. Pin entries, delete them one at a time, and clear the rest. History is kept until you clear it and is saved encrypted for your Windows account. Turn it off in Settings.

## [1.3.0] - 2026-11-26

### Added
- Settings → About: "More apps by Guru Swarupa" (Launch, VRTrack, LinuxTV and LinuxTV Remote), read from the repository so it can grow without a release.
- Settings → Support: a UPI QR code (drawn on your PC) and copyable UPI ID, plus ways to fund the project (read live from the repository's `.github/FUNDING.yml`), other ways to help, and all contributors with their pictures.
- Updates over the air: PearUI checks its GitHub releases a few times a day and offers to update. One click downloads the installer, checks it against its published checksum, installs it quietly and restarts PearUI on the new version, keeping your settings. Also in Settings → About and the pear menu (Check for Updates…).
- Custom keyboard shortcuts (Settings → Shortcuts): bind any key combination, including the Windows key, to tiling and moving windows, opening apps, running commands, run-or-raise, PearUI features, volume, media and brightness.
- `info` command in PearUI Terminal: a system summary beside the app icon.
- Hover previews: live thumbnails and titles of an app's windows above its Dock icon.
- Window picker when clicking a Dock icon of an app with several windows.
- `Win` + `T` hides the Terminal when it is already in front. The Terminal's own keys (tabs, copy, paste, zoom, history…) can be changed in Settings → Shortcuts.
- PearUI Terminal shells: starts with Bash (Linux-style), finds zsh, fish, sh, dash, ksh, Nushell, PowerShell and WSL, has a shell picker, and remembers the shell you choose or type.
- PearUI Terminal (`Win` + `T`): a translucent, frosted-glass terminal with tabs, Command Prompt and PowerShell, and a command history that is kept between sessions (Up arrow and a searchable panel).
- `Win` + `S` opens PearUI search.
- Performance page with optional services and privacy and bloat tweaks that can each be reversed.
- The `Win` key and Hot Corners stay quiet while a full-screen app (a game or a movie) is in front.

### Changed
- PearUI Terminal is readable in the light theme, and `info` uses deeper colors and a deeper-green pear on a light terminal.
- Smoother, quicker animations: they run at your screen's full refresh rate (120, 144, 240 Hz) instead of 60, All Apps opens and closes faster without skipping its first frames, page swipes follow your fingers and settle with a spring that keeps the speed of your flick, and the Dock's zoom feels the same at any frame rate.
- The version now comes from the release tag alone: the app, the installer and the GitHub release always show the same number.
- A sharper app icon, drawn at every size Windows asks for.
- Project renamed to PearUI throughout.

## [1.0.0] - 2026-11-25

First release: menu bar, Dock, search, All Apps with folders, Control Center, Stage Manager, Hot Corners, Mac-style Terminal with Linux commands, welcome tour, and an installer.
