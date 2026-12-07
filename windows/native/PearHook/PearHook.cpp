// PearHook64.dll: the part of PearUI's window buttons that lives inside other apps.
//
// PearUI installs a WH_GETMESSAGE hook on the UI thread of each ordinary app (WindowHookInjector.cs). Windows then loads this
// DLL into that app, and the first message it sees runs OnMessage below, on the app's own thread. For every top-level window
// of the app that has a normal title bar we create a small layered pop-up that is OWNED by the window and draws the three
// buttons. Owned pop-ups always sit just above their owner, minimise, restore and hide with it, and follow it between
// virtual desktops, so (unlike PearUI's overlay for the foreground window) the buttons work on every window, not only the
// active one, and they cannot lag behind the window.
//
// Rules this file keeps:
//  - Games stay untouched: the DLL looks for game engines, store/launcher folders and anti-cheat modules, and refuses to do
//    anything in such a process. The user can add more apps to leave alone in PearUI's settings.
//  - Everything runs on the app's own thread, and it never waits on disk, the registry or the network. The only extra thread is
//    a tiny watchdog that hides the buttons while the app is frozen (otherwise they would be left behind, frozen too).
//  - The DLL is built without the C runtime (see build.ps1): it only needs kernel32, user32, gdi32, dwmapi and comctl32.
//    That keeps it small and avoids the false alarms antivirus tools raise for DLLs that statically link the runtime.
//  - Once the DLL has done something in a process it pins itself there: an unhook must never unload code that window
//    procedures still point to. "Off" therefore removes every overlay and subclass instead of unloading.
#include <windows.h>
#include <commctrl.h>
#include <dwmapi.h>
#include <emmintrin.h>
#include "Shared.h"
#include "TitleBarHeight.h"

#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "kernel32.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "comctl32.lib")

#ifndef DWMWA_EXTENDED_FRAME_BOUNDS
#define DWMWA_EXTENDED_FRAME_BOUNDS 9
#endif
#ifndef DWMWA_WINDOW_CORNER_PREFERENCE
#define DWMWA_WINDOW_CORNER_PREFERENCE 33
#endif
#ifndef DWMWA_TRANSITIONS_FORCEDISABLED
#define DWMWA_TRANSITIONS_FORCEDISABLED 3
#endif
#ifndef DWMWA_CAPTION_BUTTON_BOUNDS
#define DWMWA_CAPTION_BUTTON_BOUNDS 5
#endif
#ifndef DWMWA_CLOAK
#define DWMWA_CLOAK 13
#endif

// ---- the few runtime functions the compiler may ask for (no C runtime here) ----
extern "C" int _fltused = 0;
#pragma function(memset)
extern "C" void* memset(void* dst, int v, size_t n)
{
    BYTE* p = (BYTE*)dst;
    while (n--) *p++ = (BYTE)v;
    return dst;
}

namespace {

// ---------------------------------------------------------------- measurements (in DIPs; multiplied by the window's scale)
const float Dot = 14, Gap = 9, PadX = 12, BarH = 32;                 // the same as PearUI's own overlay
const float LeftW = PadX + Dot * 3 + Gap * 2 + 8;                     // strip on the left: just the buttons
const float RightW = 128, RightH = 31;                                // strip on the right: covers the Windows buttons (the symbols of 3 x 46 sit in its right 128; a wider one would cover a toolbar button next to them)
const float RightMargin = 16;                                         // gap between the buttons and the window edge there

// ---------------------------------------------------------------- state shared by every thread of the app
const int MaxWindows = 64;

struct Lights
{
    HWND  owner;       // the app window; nullptr = free slot
    HWND  overlay;
    DWORD tid;
    int   hover;       // -1 = pointer elsewhere, 0..2 = over that button
    int   down;        // button pressed, -1 = none
    bool  groupHover;  // pointer anywhere on the strip: macOS shows the symbols on all three buttons
    BYTE  bgR, bgG, bgB; // title-bar colour (used when the strip covers the Windows buttons)
    bool  right;       // the layout used the last time we drew
    bool  active;      // the window is the one in use: from WM_NCACTIVATE, which says so before the foreground window changes
    BYTE  rememberedActive[3], rememberedInactive[3]; // the last good title-bar colour for each state (R, G, B)
    bool  haveActive, haveInactive;
    int   extra;       // extra width (px) extending towards the title bar while the app moves its own caption buttons
    int   minW;        // narrowest the window has been since it last settled (px)
    bool  noTransitions; // Windows' maximise/minimise animation is switched off for this window (see Reposition)
    int   barH;        // height (px) of the app's own title bar, measured from the screen; 0 = not measured yet
    int   capH;        // visible height (px) of a title bar Windows draws (kind 1), from the window's geometry: shorter when maximised
    bool  sysStripped; // WS_SYSMENU was taken off this window so Windows draws no buttons of its own (restored when we let go)
    int   kind;        // 0 = not decided, 1 = Windows draws the title bar buttons (we take them away), 2 = the app draws its own (we cover them)
    bool  windowsFrame; // Explorer and Store frames have system caption cells inside custom title bars
    bool  appFrame;    // ApplicationFrameWindow can report no system caption bounds
    bool  probingCaption; // a window can re-enter its subclass while processing WM_NCHITTEST
    int   captionSide; // -1 = left, 0 = unknown, 1 = right
    int   captionW, captionH; // measured caption footprint, in screen pixels
    int   btnW;        // cover width in DIPs; 0 = standard
    bool  steam;       // Steam's window (SDL_app): its own buttons are taller than the strip would measure, see SampleTitleBar
    bool  hold;        // a new Windows-app window: its strip stays hidden until Windows has hidden ("cloaked") the window, see Reposition
    bool  wasCloaked;  // the window has been cloaked since we first saw it
    ULONGLONG born;    // GetTickCount64() when the strip was made
    ULONGLONG cloakedSince; // GetTickCount64() when the window was first seen cloaked (while holding)
};

HINSTANCE g_inst;
UINT g_refreshMsg;
UINT g_detachMsg;
PearBlock* g_block;
volatile LONG g_ownerGone;
ATOM g_class;
HANDLE g_watchdog;
SRWLOCK g_lock = SRWLOCK_INIT;
Lights g_slots[MaxWindows];
const UINT_PTR SubclassId = 0x50454152; // 'PEAR'
const UINT_PTR TimerResample = 1;
const UINT_PTR TimerPoll = 2;

// ---------------------------------------------------------------- tiny helpers
inline float Sqrt(float x) { return _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss(x))); }
inline float Abs(float v) { return v < 0 ? -v : v; }
inline float Clamp01(float v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
inline float Min(float a, float b) { return a < b ? a : b; }

wchar_t Lc(wchar_t c) { return (wchar_t)(UINT_PTR)CharLowerW((LPWSTR)(UINT_PTR)c); }

bool ContainsI(const wchar_t* text, const wchar_t* part)
{
    for (; *text; ++text)
    {
        const wchar_t* a = text; const wchar_t* b = part;
        while (*a && *b && Lc(*a) == Lc(*b)) { ++a; ++b; }
        if (!*b) return true;
    }
    return false;
}

void Lower(wchar_t* s) { CharLowerBuffW(s, (DWORD)lstrlenW(s)); }

// ---------------------------------------------------------------- the settings block PearUI publishes
bool OpenBlock()
{
    if (g_block) return true;
    HANDLE h = OpenFileMappingW(FILE_MAP_READ, FALSE, PEAR_BLOCK_NAME);
    if (!h) return false;
    void* v = MapViewOfFile(h, FILE_MAP_READ, 0, 0, sizeof(PearBlock));
    CloseHandle(h);   // the view keeps the mapping alive
    if (!v) return false;
    PearBlock* b = (PearBlock*)v;
    if (b->size != sizeof(PearBlock) || b->version != PEAR_BLOCK_VERSION) { UnmapViewOfFile(v); return false; }
    if (InterlockedCompareExchangePointer((PVOID volatile*)&g_block, v, nullptr) != nullptr) UnmapViewOfFile(v);
    return true;
}

bool Enabled() { return g_block && g_block->enabled && !g_ownerGone; }

// ---------------------------------------------------------------- is this process one we may touch?
void ProcessNames(wchar_t* path, wchar_t* name)
{
    GetModuleFileNameW(nullptr, path, 520);
    Lower(path);
    const wchar_t* base = path;
    for (const wchar_t* p = path; *p; ++p) if (*p == L'\\') base = p + 1;
    lstrcpynW(name, base, 260);
}

// Games must never be touched: a hook in a game can trip its anti-cheat and its window is not meant to have a title bar anyway.
bool LooksLikeGame(const wchar_t* path)
{
    // Store launchers live in the same folders as the games they start (Epic keeps games in "Epic Games\<Game>" and itself in
    // "Epic Games\Launcher"), and load the same SDK files. The launcher is an app like any other.
    if (ContainsI(path, L"\\epic games\\launcher\\")) return false;

    static const wchar_t* modules[] = {
        L"UnityPlayer.dll", L"GameAssembly.dll", L"steam_api64.dll", L"steam_api.dll", L"GameOverlayRenderer64.dll",
        L"EOSSDK-Win64-Shipping.dll", L"EasyAntiCheat.dll", L"EasyAntiCheat_x64.dll", L"EasyAntiCheat_EOS.dll",
        L"BEClient_x64.dll", L"BEClient.dll", L"Galaxy64.dll", L"discord_game_sdk.dll",
    };
    for (const wchar_t* m : modules) if (GetModuleHandleW(m)) return true;

    static const wchar_t* folders[] = {
        L"\\steamapps\\", L"\\epic games\\", L"\\xboxgames\\", L"\\gog galaxy\\games\\", L"\\gog games\\",
        L"\\riot games\\", L"\\ubisoft game launcher\\games\\", L"\\ea games\\", L"\\origin games\\", L"\\battle.net\\games\\",
    };
    for (const wchar_t* f : folders) if (ContainsI(path, f)) return true;
    return false;
}

// Parts of Windows that have windows with title bars but are not apps.
bool IsSystemProcess(const wchar_t* name)
{
    static const wchar_t* names[] = {
        L"nimbus.exe", L"pearui.exe", L"searchhost.exe", L"startmenuexperiencehost.exe",
        L"shellexperiencehost.exe", L"textinputhost.exe", L"lockapp.exe", L"logonui.exe", L"dwm.exe", L"csrss.exe",
        L"winlogon.exe", L"consent.exe", L"securityhealthsystray.exe", L"widgets.exe", L"sihost.exe",
    };
    for (const wchar_t* n : names) if (lstrcmpiW(name, n) == 0) return true;
    return false;
}

bool ProcessAllowed()
{
    wchar_t path[520], name[260];
    ProcessNames(path, name);
    if (IsSystemProcess(name)) return false;
    if (LooksLikeGame(path)) return false;
    if (g_block && g_block->excluded[0])
    {
        wchar_t needle[270];
        lstrcpyW(needle, L";");
        lstrcatW(needle, name);
        lstrcatW(needle, L";");
        if (ContainsI(g_block->excluded, needle)) return false;
    }
    return true;
}

// ---------------------------------------------------------------- which windows get buttons
bool Qualifies(HWND h)
{
    if (!IsWindow(h) || !IsWindowVisible(h)) return false;
    LONG_PTR st = GetWindowLongPtrW(h, GWL_STYLE), ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
    if (st & WS_CHILD) return false;
    if (ex & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) return false;
    // A normal title bar, or an app that draws its own but keeps a resizable frame (Chrome, VS Code…).
    if ((st & WS_CAPTION) != WS_CAPTION && !(st & WS_THICKFRAME)) return false;
    if (GetWindow(h, GW_OWNER)) return false;  // dialogs and pop-ups keep the title bar they have

    wchar_t cls[64];
    if (GetClassNameW(h, cls, 64))
    {
        static const wchar_t* skip[] = {
            L"Windows.UI.Core.CoreWindow", L"ConsoleWindowClass", L"Shell_TrayWnd",
            L"Shell_SecondaryTrayWnd", L"Progman", L"WorkerW", L"#32768", L"PearUILights",
        };
        for (const wchar_t* c : skip) if (lstrcmpW(cls, c) == 0) return false;
    }

    RECT r;
    GetWindowRect(h, &r);
    float s = (float)GetDpiForWindow(h) / 96.0f;
    if ((r.right - r.left) < 220 * s || (r.bottom - r.top) < 80 * s) return false;

    // Full-screen windows (video players, a browser in F11) are none of our business; a maximised window is not full-screen.
    if (!IsZoomed(h))
    {
        HMONITOR mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
        MONITORINFO mi = { sizeof(mi) };
        if (GetMonitorInfoW(mon, &mi) && r.left <= mi.rcMonitor.left && r.top <= mi.rcMonitor.top &&
            r.right >= mi.rcMonitor.right && r.bottom >= mi.rcMonitor.bottom) return false;
    }
    return true;
}

// ---------------------------------------------------------------- drawing
struct Rgb { float r, g, b; };

void Put(BYTE* p, Rgb c, float a)   // premultiplied "source over"
{
    float ia = 1.0f - a;
    p[0] = (BYTE)(c.b * a + p[0] * ia + 0.5f);
    p[1] = (BYTE)(c.g * a + p[1] * ia + 0.5f);
    p[2] = (BYTE)(c.r * a + p[2] * ia + 0.5f);
    p[3] = (BYTE)(255.0f * a + p[3] * ia + 0.5f);
}

// Distance from point to the segment a-b.
float SegDist(float px, float py, float ax, float ay, float bx, float by)
{
    float dx = bx - ax, dy = by - ay, t = ((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy);
    t = Clamp01(t);
    float qx = ax + t * dx - px, qy = ay + t * dy - py;
    return Sqrt(qx * qx + qy * qy);
}

int ReportedCaptionSide(const Lights* L, float scale, RECT& bounds)
{
    bool mirrored = (GetWindowLongPtrW(L->owner, GWL_EXSTYLE) & WS_EX_LAYOUTRTL) != 0;
    RECT window, buttons;
    if (SUCCEEDED(DwmGetWindowAttribute(L->owner, DWMWA_CAPTION_BUTTON_BOUNDS, &buttons, sizeof(buttons))) &&
        GetWindowRect(L->owner, &window) && buttons.right > buttons.left && buttons.left >= 0 &&
        buttons.right <= window.right - window.left && buttons.top >= 0 && buttons.bottom > buttons.top &&
        buttons.bottom <= 64 * scale && buttons.right - buttons.left < window.right - window.left)
    {
        int leftGap = buttons.left, rightGap = window.right - window.left - buttons.right;
        if ((leftGap > 24 * scale && rightGap > 24 * scale) || leftGap == rightGap) return 0;
        // DWM can return an unmirrored rectangle for WS_EX_LAYOUTRTL windows, even when the close button is visibly on the left.
        if (mirrored && rightGap < leftGap)
        {
            buttons.right = window.right - window.left - leftGap;
            buttons.left = rightGap;
        }
        bounds = { window.left + buttons.left, window.top + buttons.top, window.left + buttons.right, window.top + buttons.bottom };
        return !mirrored && rightGap < leftGap ? 1 : -1;
    }

    // An app frame can mirror its caption without setting the flag on the top-level window.
    if (L->appFrame) return mirrored ? -1 : 0;
    if (!mirrored) return 1;
    return L->kind == 1 || L->windowsFrame ? -1 : 0;
}

LRESULT CaptionHit(HWND owner, int x, int y)
{
    DWORD_PTR hit = 0;
    return SendMessageTimeoutW(owner, WM_NCHITTEST, 0, MAKELPARAM(x, y), SMTO_BLOCK | SMTO_ABORTIFHUNG, 25, &hit)
        ? (LRESULT)hit : HTERROR;
}

template <typename HitAt>
int CaptionExtent(int inside, int outside, HitAt hitAt)
{
    while (outside - inside > 1)
    {
        int mid = inside + (outside - inside) / 2;
        LRESULT hit = hitAt(mid);
        if (hit == HTCLOSE || hit == HTMINBUTTON || hit == HTMAXBUTTON) inside = mid;
        else outside = mid;
    }
    return outside;
}

int CaptionSide(const Lights* L, const RECT& frame, float scale, RECT& bounds)
{
    int reported = ReportedCaptionSide(L, scale, bounds);
    int inset = (int)(23 * scale + 0.5f), row = (int)(17 * scale + 0.5f), y = frame.top + row;
    bool left = CaptionHit(L->owner, frame.left + inset, y) == HTCLOSE;
    bool right = CaptionHit(L->owner, frame.right - inset, y) == HTCLOSE;
    if (left == right) return reported;

    int side = right ? 1 : -1;
    // An app may report default DWM bounds even though its actual caption is on the other edge.
    if (reported != side || bounds.right <= bounds.left)
    {
        int edge = right ? frame.right : frame.left, direction = right ? -1 : 1;
        int outer = edge + direction * inset;
        int maxWidth = (frame.right - frame.left) / 2, limit = (int)(180 * scale);
        int width = CaptionExtent(inset, maxWidth < limit ? maxWidth : limit,
            [&](int distance) { return CaptionHit(L->owner, edge + direction * distance, y); });
        int height = CaptionExtent(row, (int)(64 * scale),
            [&](int distance) { return CaptionHit(L->owner, outer, frame.top + distance); });
        bounds = { right ? edge - width : edge, frame.top, right ? edge : edge + width, frame.top + height };
    }
    return side;
}

// The strip covers custom-drawn buttons. A conventional title bar can have its buttons removed.
struct Layout { int w, h; float s; float firstX, cy; bool right, cover, replace, available; };

Layout LayoutFor(const Lights* L)
{
    Layout m;
    m.s = (float)GetDpiForWindow(L->owner) / 96.0f;
    LONG position = g_block ? g_block->position : 2;
    m.right = position == 1 || (position != 0 && L->captionSide > 0);
    m.available = L->captionSide != 0 && (position != 1 || L->captionSide > 0);
    m.replace = m.available && (position != 0 || L->captionSide < 0);
    m.cover = m.replace && L->kind == 2;
    if (m.right || m.cover)
    {
        int full = (int)(RightH * m.s + 0.5f);
        int coverW = (int)((L->btnW > 0 ? L->btnW : RightW) * m.s + 0.5f);
        if ((!m.right || L->windowsFrame) && L->captionW > coverW) coverW = L->captionW;
        m.w = m.cover ? coverW + L->extra : (int)(RightW * m.s + 0.5f);
        // As tall as the real bar, so the dots are centred in it on every app, DPI and window state. The strip starts 1 pixel down,
        // under the window's top border.
        m.h = full;
        if (m.cover && L->barH > 0) m.h = L->barH;
        else if (L->kind == 1 && L->capH > 1) m.h = L->capH - 1;
        else if (L->kind == 2 && L->barH > 0) m.h = L->barH;
        if (m.cover && (!m.right || L->windowsFrame) && L->captionH > m.h) m.h = L->captionH;
        m.firstX = m.right ? m.w - (RightMargin + Dot * 3 + Gap * 2) * m.s : PadX * m.s;
    }
    else
    {
        m.w = (int)(LeftW * m.s + 0.5f);
        m.h = (L->kind == 1 && L->capH > 0) ? L->capH
            : (L->kind == 2 && L->barH > 0) ? L->barH
            : (int)(BarH * m.s + 0.5f);
        m.firstX = PadX * m.s;
    }
    m.cy = m.h / 2.0f;
    return m;
}

// Where button b (0 close, 1 minimise, 2 zoom) sits in the row: red, yellow, green on the left like macOS;
// on the right green, yellow, red so that close is in the corner, where the Windows close button was.
int Slot(const Layout& m, int b) { return m.right ? 2 - b : b; }

bool OwnerIsActive(HWND owner)
{
    HWND fg = GetForegroundWindow();
    return fg && (fg == owner || GetAncestor(fg, GA_ROOTOWNER) == owner);
}

// Reads the colour of the title bar just inside the strip's inner edge.
// Three points one above the other, so a single glyph or tab edge does not decide the colour: the two that agree win.
// Returns true when the colour changed.
// The same look also measures how tall the app's title bar is: going down the column, the bar ends where the colour changes (the
// toolbar or page below it). The strip must not be taller than that, or it covers part of the app (Discord's bar is only ~22 DIPs).
bool SampleTitleBar(Lights* L, int innerEdge, int stripTop, float s, bool right)
{
    if (L->extra) return false;   // the strip covers the place we would look at while it is wide: the next look is after it settles
    int inset = (int)(2 * s);
    int x = innerEdge + (right ? -inset : inset);
    // Only read the screen where this window really is on top. The Alt+Tab switcher, a menu or another window in front of the title
    // bar would give us its colour (dimmed, blurred) instead, and the strip would keep it until the next change.
    POINT probe = { x, stripTop + (int)(8 * s) };
    HWND top = GetAncestor(WindowFromPoint(probe), GA_ROOT);
    if (top != L->owner) return false;

    // The top of the window can be under something else (PearUI's own menu bar covers the first rows of a maximised window): the
    // colour has to come from the first row that really is this window.
    int startRow = 0;
    const int maxStart = (int)(14 * s);
    for (; startRow < maxStart; ++startRow)
    {
        POINT p = { x, stripTop + startRow };
        if (GetAncestor(WindowFromPoint(p), GA_ROOT) == L->owner) break;
    }
    if (startRow >= maxStart) return false;

    const int rows = (int)(60 * s + 0.5f);
    const int width = (int)(56 * s) + 1;   // include columns farther into the title bar to avoid sampling a single glyph
    // Measure only the rows that really are this window. Another window in front of the lower part of the block (a normal window over a
    // maximised one) has edges of its own, and its top border would pass for the line under the bar. Both ends of the block are checked.
    const int farX = right ? x - (width - 1) : x + (width - 1);
    int visibleRows = startRow;
    for (; visibleRows < rows; ++visibleRows)
    {
        POINT a = { x, stripTop + visibleRows }, b = { farX, stripTop + visibleRows };
        if (GetAncestor(WindowFromPoint(a), GA_ROOT) != L->owner || GetAncestor(WindowFromPoint(b), GA_ROOT) != L->owner) break;
    }
    if (visibleRows <= startRow) return false;   // nothing of this window is left to measure
    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -rows;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    HDC screen = GetDC(nullptr);
    HDC mem = screen ? CreateCompatibleDC(screen) : nullptr;
    void* bits = nullptr;
    HBITMAP bmp = mem ? CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0) : nullptr;
    bool ok = false;
    if (bmp && bits)
    {
        HGDIOBJ old = SelectObject(mem, bmp);
        ok = BitBlt(mem, 0, 0, width, rows, screen, right ? x - (width - 1) : x, stripTop, SRCCOPY) != FALSE;
        SelectObject(mem, old);
    }
    if (!ok)
    {
        if (bmp) DeleteObject(bmp);
        if (mem) DeleteDC(mem);
        if (screen) ReleaseDC(nullptr, screen);
        return false;
    }
    const TitleBarPixels px = { (const BYTE*)bits, width, visibleRows, right };
    auto atc = [&](int c, int j) { return TitleBarPixel(px, c, j); };
    auto at = [&](int j) { return atc(width - 1, j); };   // the column next to the strip: the title-bar colour comes from here

    int refRow = startRow + (int)(3 * s);
    int barH = MeasureTitleBarHeight(px, startRow, s, (int)(RightH * s + 0.5f), L->steam);
    int columns[4];
    TitleBarColumns(width, s, columns);

    // The title-bar colour is what the very top of the bar looks like. Further down there can be a label, a button or a search box with a
    // colour of its own (Steam's account chip), but the top few rows are bar all the way. Several exact matches are needed; a noisy bar
    // (Mica) falls back to the nearest column.
    auto same = [&](const BYTE* a, const BYTE* b) { return a[0] == b[0] && a[1] == b[1] && a[2] == b[2]; };
    const BYTE* pick = at(refRow);
    int best = 0;
    const int fromRow = startRow + (int)(2 * s), toRow = startRow + (int)(5 * s) + 1;
    for (int c : columns)
        for (int j = fromRow; j < toRow; ++j)
        {
            const BYTE* cand = atc(c, j);
            int count = 0;
            for (int c2 : columns)
                for (int j2 = fromRow; j2 < toRow; ++j2)
                    if (same(cand, atc(c2, j2))) ++count;
            if (count > best) { best = count; pick = cand; }
        }
    if (best < 4) pick = at(refRow);
    BYTE r = pick[2], g = pick[1], b = pick[0];
    DeleteObject(bmp);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);

    BYTE* keep = L->active ? L->rememberedActive : L->rememberedInactive;
    keep[0] = r; keep[1] = g; keep[2] = b;
    (L->active ? L->haveActive : L->haveInactive) = true;
    bool changed = r != L->bgR || g != L->bgG || b != L->bgB || barH != L->barH;
    L->bgR = r; L->bgG = g; L->bgB = b;
    L->barH = barH;
    return changed;
}

void Paint(Lights* L, int x, int y)
{
    Layout m = LayoutFor(L);
    L->right = m.right;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = m.w;
    bi.bmiHeader.biHeight = -m.h;   // top-down
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    void* bits = nullptr;
    HDC mem = CreateCompatibleDC(nullptr);
    HBITMAP bmp = CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!mem || !bmp || !bits) { if (bmp) DeleteObject(bmp); if (mem) DeleteDC(mem); return; }
    HGDIOBJ old = SelectObject(mem, bmp);

    BYTE* px = (BYTE*)bits;
    int stride = m.w * 4;
    // Background: opaque in the title-bar colour when covering the Windows buttons; otherwise almost invisible, but not
    // fully, so the whole strip receives the pointer and the symbols can show while it is over any part of it.
    for (int j = 0; j < m.h; ++j)
        for (int i = 0; i < m.w; ++i)
        {
            BYTE* p = px + j * stride + i * 4;
            if (m.cover) { p[0] = L->bgB; p[1] = L->bgG; p[2] = L->bgR; p[3] = 255; }
            else { p[0] = p[1] = p[2] = 0; p[3] = 1; }
        }

    LONG_PTR st = GetWindowLongPtrW(L->owner, GWL_STYLE);
    bool active = L->active;
    bool dark = (L->bgR * 3 + L->bgG * 6 + L->bgB) / 10 < 110;
    bool can[3] = { true, (st & WS_MINIMIZEBOX) != 0, (st & WS_MAXIMIZEBOX) != 0 };

    static const Rgb live[3]  = { { 255, 95, 87 }, { 254, 188, 46 }, { 40, 200, 64 } };
    static const Rgb glyph[3] = { { 77, 0, 0 }, { 153, 87, 0 }, { 0, 101, 0 } };

    float r = Dot * m.s / 2;
    for (int b = 0; b < 3; ++b)
    {
        float cx = m.firstX + r + Slot(m, b) * (Dot + Gap) * m.s;
        Rgb fill = live[b];
        if (!active || !can[b])
            fill = dark ? Rgb{ 90, 90, 90 } : Rgb{ 198, 198, 198 };   // inactive or unavailable: grey, as on macOS
        if (L->down == b) { fill.r *= 0.78f; fill.g *= 0.78f; fill.b *= 0.78f; }
        bool symbol = L->groupHover && can[b] && active;

        int x0 = (int)(cx - r - 2), x1 = (int)(cx + r + 3), y0 = (int)(m.cy - r - 2), y1 = (int)(m.cy + r + 3);
        for (int j = y0 < 0 ? 0 : y0; j < y1 && j < m.h; ++j)
            for (int i = x0 < 0 ? 0 : x0; i < x1 && i < m.w; ++i)
            {
                float dx = i + 0.5f - cx, dy = j + 0.5f - m.cy;
                float d = Sqrt(dx * dx + dy * dy);
                float cov = Clamp01(r + 0.5f - d);
                if (cov <= 0) continue;
                Rgb c = fill;
                if (d > r - 0.9f * m.s) { c.r *= 0.88f; c.g *= 0.88f; c.b *= 0.88f; }   // thin darker rim, like the real ones
                BYTE* p = px + j * stride + i * 4;
                Put(p, c, cov);

                if (symbol)
                {
                    float u = dx / m.s, v = dy / m.s, g = 0;   // in DIPs from the centre
                    if (b == 0) g = Min(SegDist(u, v, -3.2f, -3.2f, 3.2f, 3.2f), SegDist(u, v, 3.2f, -3.2f, -3.2f, 3.2f));
                    else if (b == 1) g = SegDist(u, v, -3.4f, 0, 3.4f, 0);
                    if (b < 2) g = Clamp01(0.5f + (0.7f * 1.0f - g) * m.s);
                    else if (IsZoomed(L->owner))
                    {   // maximised: two small triangles pointing back in at the centre (macOS's "exit full screen")
                        float a1 = -(u + v) * 0.7071f, b1 = (v - u) * 0.7071f;
                        float m1 = Min(Min(3.6f - a1, a1 - 0.9f), (a1 - 0.9f) * 0.9f - Abs(b1));
                        float a2 = (u + v) * 0.7071f, b2 = (u - v) * 0.7071f;
                        float m2 = Min(Min(3.6f - a2, a2 - 0.9f), (a2 - 0.9f) * 0.9f - Abs(b2));
                        float in = m1 > m2 ? m1 : m2;
                        g = Clamp01(0.5f + in * m.s);
                    }
                    else
                    {   // two small triangles pointing at the corners
                        float t1 = Min(Min(u + 3.6f, v + 3.6f), -2.4f - (u + v)) * 0.7071f;
                        float t2 = Min(Min(3.6f - u, 3.6f - v), (u + v) - 2.4f) * 0.7071f;
                        float in = t1 > t2 ? t1 : t2;
                        g = Clamp01(0.5f + in * m.s);
                    }
                    if (g > 0) Put(p, glyph[b], g * cov);
                }
            }
    }

    // Match the window's rounded outer corner when the strip covers caption buttons, staying inside Windows 11's DWM border
    // (1px at 100% DPI, 2px at 150%/200% DPI, symmetric on top and side edges).
    int pref = 0;
    if (m.cover && !IsZoomed(L->owner) && SUCCEEDED(DwmGetWindowAttribute(L->owner, DWMWA_WINDOW_CORNER_PREFERENCE, &pref, sizeof(pref))) && pref != 1)
    {
        float rad = (pref == 3 ? 4.0f : 8.0f) * m.s;                  // 3 = the small curve some apps ask for
        int border = (int)(m.s + 0.5f);                               // 1px @100%, 2px @150%/200%
        if (border < 1) border = 1;
        float cutRad = rad - (float)border;                           // leave the native DWM corner border untouched
        float ccx = m.w - (rad - border), ccy = rad - border;         // the curve's centre, in the strip's own pixels
        for (int j = 0; j < (int)(rad + 2) && j < m.h; ++j)
            for (int i = (int)(ccx - 1); i < m.w; ++i)
            {
                if (i < 0) continue;
                float dx = i + 0.5f - ccx, dy = j + 0.5f - ccy;
                if (dx <= 0 || dy >= 0) continue;
                float cov = Clamp01(cutRad + 0.5f - Sqrt(dx * dx + dy * dy));
                if (cov >= 1) continue;
                int column = m.right ? i : m.w - 1 - i;
                BYTE* p = px + j * stride + column * 4;
                for (int c = 0; c < 4; ++c) p[c] = (BYTE)(p[c] * cov + 0.5f);
            }
    }

    POINT dst = { x, y }, src = { 0, 0 };
    SIZE size = { m.w, m.h };
    BLENDFUNCTION bf = { AC_SRC_OVER, 0, 255, AC_SRC_ALPHA };
    UpdateLayeredWindow(L->overlay, nullptr, &dst, &size, mem, &src, 0, &bf, ULW_ALPHA);

    SelectObject(mem, old);
    DeleteObject(bmp);
    DeleteDC(mem);
}

bool IsTopmost(HWND h) { return (GetWindowLongPtrW(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0; }

// The strip is an owned window, and Windows keeps owned windows above their owner. If an app moves its window with
// SWP_NOOWNERZORDER, the window goes over its own strip, and the app's own caption buttons show again until something else
// reorders the window. Put the strip back right above the window, in its band.
void KeepAboveOwner(Lights* L)
{
    const UINT flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
    bool ownerTop = IsTopmost(L->owner);
    if (IsTopmost(L->overlay) != ownerTop)
        SetWindowPos(L->overlay, ownerTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    HWND above = GetWindow(L->owner, GW_HWNDPREV);
    if (above == L->overlay) return;
    // Just below whatever is above the app's window, so the strip stays behind any window in front of the app. If that is a topmost
    // window and the app's is not, at the top of the non-topmost band.
    HWND after = above && IsTopmost(above) == ownerTop ? above : (ownerTop ? HWND_TOPMOST : HWND_TOP);
    SetWindowPos(L->overlay, after, 0, 0, 0, 0, flags);
}

// Puts the strip where it belongs for the window's current place, or hides it.
void Reposition(Lights* L, bool resample = false)
{
    if (!L->owner || !L->overlay || L->probingCaption) return;
    if (!Enabled() || !IsWindowVisible(L->owner) || IsIconic(L->owner) || !Qualifies(L->owner))
    {
        ShowWindow(L->overlay, SW_HIDE);
        return;
    }
    // A new window of a Windows app (Calculator, Settings) starts hidden ("cloaked") and is revealed a moment later. A strip shown with
    // it is hidden along with it and appears in the very same frame as the window, so its own Windows buttons are never seen. Before
    // Windows has hidden it (a few milliseconds after it shows) the window is still blank, and a strip shown then would float over the
    // desktop: wait for that, but only for a moment: a window that is not hidden at all (Settings) gets its strip at once.
    if (L->hold)
    {
        int cloaked = 0;
        DwmGetWindowAttribute(L->owner, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
        if (cloaked)
        {
            // Windows hides the strip along with its window, but a moment after: wait for that before showing it.
            if (!L->wasCloaked) { L->wasCloaked = true; L->cloakedSince = GetTickCount64(); }
            if (GetTickCount64() - L->cloakedSince < 60)
            {
                ShowWindow(L->overlay, SW_HIDE);
                SetTimer(L->overlay, TimerResample, 70, nullptr);
                return;
            }
        }
        else if (L->wasCloaked || GetTickCount64() - L->born > 120) L->hold = false;   // revealed, or it is not hidden at all (Settings): a window like any other
        else
        {
            ShowWindow(L->overlay, SW_HIDE);
            SetTimer(L->overlay, TimerResample, 20, nullptr);
            return;
        }
    }
    RECT fb;
    if (FAILED(DwmGetWindowAttribute(L->owner, DWMWA_EXTENDED_FRAME_BOUNDS, &fb, sizeof(fb)))) GetWindowRect(L->owner, &fb);
    // A maximised window shows only the part inside the work area, but some windows (Store and other app frames) report frame bounds
    // that still include the invisible border beyond it: the strip would sit 8 pixels above the real title bar. Keep to the work area.
    if (IsZoomed(L->owner))
    {
        MONITORINFO mi = { sizeof(mi) };
        if (GetMonitorInfoW(MonitorFromWindow(L->owner, MONITOR_DEFAULTTONEAREST), &mi))
        {
            if (fb.top < mi.rcWork.top) fb.top = mi.rcWork.top;
            if (fb.left < mi.rcWork.left) fb.left = mi.rcWork.left;
            if (fb.right > mi.rcWork.right) fb.right = mi.rcWork.right;
        }
    }

    // During a resize, custom captions can lag behind the frame. Extend the cover towards the interior until it settles.
    int curW = fb.right - fb.left;
    if (!L->minW || curW < L->minW) L->minW = curW;
    if (curW > L->minW)
    {
        float sc = (float)GetDpiForWindow(L->owner) / 96.0f;
        int e = curW - L->minW + (int)(8 * sc), cap = (int)(1200 * sc);
        L->extra = e > cap ? cap : e;
        SetTimer(L->overlay, TimerResample, 90, nullptr);
    }
    else if (L->extra) { L->extra = 0; }

    // Who draws the title bar buttons? A normal window has a title bar of its own (non-client area) above its client area, and Windows
    // draws the buttons in it. A browser or an Electron app removes that and draws its title bar and buttons inside its client area
    // (the style bits still say "title bar", so they cannot tell). So: how far below the top of the window does the client area start?
    // Decided once, before we change anything.
    float scale = (float)GetDpiForWindow(L->owner) / 96.0f;
    if (!L->kind)
    {
        POINT origin = { 0, 0 };
        ClientToScreen(L->owner, &origin);
        wchar_t className[32] = {};
        GetClassNameW(L->owner, className, 32);
        L->appFrame = lstrcmpW(className, L"ApplicationFrameWindow") == 0;
        L->windowsFrame = L->appFrame || lstrcmpW(className, L"CabinetWClass") == 0;
        L->kind = !L->appFrame && (origin.y - fb.top) >= (int)(20 * scale) ? 1 : 2;
        // Steam squeezes its three window buttons (about 30 DIPs each) and puts its Big Picture button right next to them, so the
        // standard width would cover that button. Only Steam is narrower; every other app keeps the standard width.
        if (L->kind == 2 && lstrcmpW(className, L"SDL_app") == 0) { L->btnW = 98; L->steam = true; }
        // File Explorer and Store apps have the buttons Windows draws itself: each one sits in a 46-wide cell with a faint background of its
        // own, so the strip has to cover all 3 x 46 or the edge of the first cell shows next to it. (Chromium apps have no such cells and
        // their toolbar buttons sit right against the three, so they keep the narrower standard strip.)
        if (L->kind == 2 && L->windowsFrame) L->btnW = 140;
    }

    // Keep the measured side while WS_SYSMENU is removed, since DWM may then report no caption buttons.
    if (!L->sysStripped)
    {
        RECT bounds = {};
        L->probingCaption = true;
        L->captionSide = CaptionSide(L, fb, scale, bounds);
        L->probingCaption = false;
        if (!L->owner || !L->overlay) return;
        L->captionW = bounds.right <= bounds.left ? 0 :
            (L->captionSide > 0 ? fb.right - bounds.left : bounds.right - fb.left);
        L->captionH = bounds.bottom > bounds.top ? bounds.bottom - fb.top - 1 : 0;
    }

    // A title bar Windows draws: its visible height is exact from the geometry (the client area starts right under it). A maximised
    // window's bar is shorter than a restored one's (part of the frame is off the screen), and it differs with DPI and theme, so it is
    // read every time rather than assumed.
    if (L->kind == 1)
    {
        POINT origin = { 0, 0 };
        ClientToScreen(L->owner, &origin);
        float sc1 = (float)GetDpiForWindow(L->owner) / 96.0f;
        int cap = origin.y - fb.top, hi = (int)(48 * sc1);
        L->capH = cap < 0 ? 0 : (cap > hi ? hi : cap);
    }

    Layout m = LayoutFor(L);
    // Windows animates maximise and restore, and nothing tells us where the window is during it, so the strip that covers the
    // app's own buttons could only jump ahead of the window or stay behind (the Windows buttons showed for a moment). With the
    // animation off for this window, the window and the strip change place together. Only where the strip covers buttons.
    if (m.replace != L->noTransitions)
    {
        BOOL off = m.replace;
        DwmSetWindowAttribute(L->owner, DWMWA_TRANSITIONS_FORCEDISABLED, &off, sizeof(off));
        L->noTransitions = m.replace;
    }
    // A window with a normal title bar needs no cover: take the Windows buttons off it (what clearing WS_SYSMENU does) and the bar
    // stays clean, with only our three dots on it. Put them back when we let go or the layout changes.
    LONG_PTR st = GetWindowLongPtrW(L->owner, GWL_STYLE);
    bool nativeBar = m.replace && !m.cover;
    if (nativeBar && (st & WS_SYSMENU) && !L->sysStripped)
    {
        L->sysStripped = true;
        SetWindowLongPtrW(L->owner, GWL_STYLE, st & ~(LONG_PTR)WS_SYSMENU);
        SetWindowPos(L->owner, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }
    else if (!nativeBar && L->sysStripped)
    {
        L->sysStripped = false;
        SetWindowLongPtrW(L->owner, GWL_STYLE, st | WS_SYSMENU);
        SetWindowPos(L->owner, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    if (!m.available)
    {
        ShowWindow(L->overlay, SW_HIDE);
        return;
    }
    bool zoomed = IsZoomed(L->owner);
    int border = (int)(m.s + 0.5f);
    if (border < 1) border = 1;
    int insetX = (!zoomed && m.cover) ? border : 0;
    int insetY = m.replace ? ((!zoomed && m.cover) ? border : 1) : 0;
    int x = m.right ? fb.right - m.w - insetX : fb.left + (m.cover ? insetX : 1);
    int y = fb.top + insetY;
    // An app that draws its own bar is measured on screen, whatever the layout: on the left too the strip has to be as tall as the bar,
    // or the dots sit below its middle (a compact bar such as Discord's is only ~22 DIPs). The look is next to the app's own buttons:
    // inside the strip's inner edge when it covers them, left of where they are when the strip is on the other side.
    if ((m.cover || L->kind == 2) && (resample || m.right != L->right || !L->barH))
    {
        if (m.cover) SampleTitleBar(L, m.right ? x : x + m.w, y, m.s, m.right);
        else SampleTitleBar(L, fb.right - (L->btnW > 0 ? (int)(L->btnW * m.s + 0.5f) : (int)(RightW * m.s + 0.5f)), fb.top + 1, m.s, true);
        m = LayoutFor(L);   // the bar's height may have just been measured
    }
    // Hardly any of the bar is on screen (its top is under something, or the window is mid-animation): dots there would hang over
    // the app's content.
    if (m.h < (int)(14 * m.s))
    {
        ShowWindow(L->overlay, SW_HIDE);
        return;
    }

    Paint(L, x, y);
    if (!IsWindowVisible(L->overlay)) ShowWindow(L->overlay, SW_SHOWNOACTIVATE);
    KeepAboveOwner(L);
}

// ---------------------------------------------------------------- the strip's own window
int ButtonAt(Lights* L, int mx, int my)
{
    Layout m = LayoutFor(L);
    float r = Dot * m.s / 2;
    for (int b = 0; b < 3; ++b)
    {
        float dx = mx - (m.firstX + r + Slot(m, b) * (Dot + Gap) * m.s), dy = my - m.cy;
        if (dx * dx + dy * dy <= (r + 2 * m.s) * (r + 2 * m.s)) return b;
    }
    return -1;
}

UINT g_animMsg;

// Hands a close / minimise to PearUI's message window so it can animate it.
// Uses SendMessageTimeoutW with an explicit acknowledgement (return value 1): if PearUI is busy, closing, or declines
// the request, the caller falls back immediately to WM_CLOSE / SW_MINIMIZE so a button click never silently drops.
bool AskPearToAnimate(HWND owner, int button)
{
    if (!g_block || g_ownerGone || !g_block->animHwnd) return false;
    HWND receiver = (HWND)(UINT_PTR)g_block->animHwnd;
    if (!IsWindow(receiver)) return false;
    if (!g_animMsg) g_animMsg = RegisterWindowMessageW(PEAR_ANIMATE_MSG);
    DWORD_PTR handled = 0;
    return g_animMsg &&
        SendMessageTimeoutW(receiver, g_animMsg, (WPARAM)owner, (LPARAM)button,
                            SMTO_ABORTIFHUNG | SMTO_NORMAL, 80, &handled) != 0 &&
        handled == 1;
}

void Press(Lights* L, int button)
{
    // WM_SYSCOMMAND would need the window's system menu, which we take away on windows with a normal title bar.
    LONG_PTR st = GetWindowLongPtrW(L->owner, GWL_STYLE);
    if (button == 0) { if (!AskPearToAnimate(L->owner, 0)) PostMessageW(L->owner, WM_CLOSE, 0, 0); }
    else if (button == 1 && (st & WS_MINIMIZEBOX)) { if (!AskPearToAnimate(L->owner, 1)) ShowWindow(L->owner, SW_MINIMIZE); }
    else if (button == 2 && (st & WS_MAXIMIZEBOX)) ShowWindow(L->owner, IsZoomed(L->owner) ? SW_RESTORE : SW_MAXIMIZE);
}

LRESULT CALLBACK OverlayProc(HWND h, UINT msg, WPARAM w, LPARAM l)
{
    if (msg == WM_NCCREATE)
    {
        SetWindowLongPtrW(h, GWLP_USERDATA, (LONG_PTR)((CREATESTRUCTW*)l)->lpCreateParams);
        // The strip paints and handles mouse coordinates in physical left-to-right order on either edge.
        LONG_PTR ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
        if (ex & WS_EX_LAYOUTRTL) SetWindowLongPtrW(h, GWL_EXSTYLE, ex & ~(LONG_PTR)WS_EX_LAYOUTRTL);
        return TRUE;
    }
    Lights* L = (Lights*)GetWindowLongPtrW(h, GWLP_USERDATA);
    if (!L) return DefWindowProcW(h, msg, w, l);

    auto repaint = [&] {
        RECT r; GetWindowRect(h, &r);
        Paint(L, r.left, r.top);
    };
    switch (msg)
    {
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE;   // clicking a button must not take the focus from the app
    case WM_MOUSEMOVE:
    {
        int b = ButtonAt(L, (short)LOWORD(l), (short)HIWORD(l));
        if (!L->groupHover)
        {
            TRACKMOUSEEVENT t = { sizeof(t), TME_LEAVE, h, 0 };
            TrackMouseEvent(&t);
            L->groupHover = true;
            L->hover = b;
            repaint();
        }
        else if (b != L->hover) { L->hover = b; repaint(); }
        return 0;
    }
    case WM_MOUSELEAVE:
        L->groupHover = false; L->hover = -1;
        repaint();
        return 0;
    case WM_LBUTTONDOWN:
        L->down = ButtonAt(L, (short)LOWORD(l), (short)HIWORD(l));
        SetCapture(h);
        repaint();
        return 0;
    case WM_LBUTTONUP:
    {
        int down = L->down;
        L->down = -1;
        if (GetCapture() == h) ReleaseCapture();
        repaint();
        if (down >= 0 && down == ButtonAt(L, (short)LOWORD(l), (short)HIWORD(l))) Press(L, down);
        return 0;
    }
    case WM_TIMER:
        if (w == TimerResample) { KillTimer(h, TimerResample); L->extra = 0; L->minW = 0; Reposition(L, true); }
        else if (w == TimerPoll)
        {
            Layout m = LayoutFor(L);
            if (!m.available && L->captionSide == 0 && !IsIconic(L->owner)) Reposition(L, true);
            if (!m.cover || !IsWindowVisible(h)) return 0;
            // The title bar can change colour with no message to us (a browser tab with a dark page, a theme change): look now and
            // then, and lay the strip out again only when the colour or the bar's height really differ.
            RECT r;
            GetWindowRect(h, &r);
            if (SampleTitleBar(L, m.right ? r.left : r.right, r.top, m.s, m.right)) Reposition(L);
        }
        return 0;
    }
    return DefWindowProcW(h, msg, w, l);
}

bool EnsureClass()
{
    if (g_class) return true;
    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = OverlayProc;
    wc.hInstance = g_inst;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.lpszClassName = L"PearUILights";
    g_class = RegisterClassExW(&wc);
    return g_class != 0;
}

// ---------------------------------------------------------------- attaching to and letting go of windows
LRESULT CALLBACK OwnerProc(HWND h, UINT msg, WPARAM w, LPARAM l, UINT_PTR, DWORD_PTR ref);

void DetachWindow(Lights* L)
{
    HWND owner = L->owner;
    if (!owner) return;
    if (L->noTransitions) { BOOL on = FALSE; DwmSetWindowAttribute(owner, DWMWA_TRANSITIONS_FORCEDISABLED, &on, sizeof(on)); }
    if (L->sysStripped)
    {
        L->sysStripped = false;
        SetWindowLongPtrW(owner, GWL_STYLE, GetWindowLongPtrW(owner, GWL_STYLE) | WS_SYSMENU);
        SetWindowPos(owner, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }
    RemoveWindowSubclass(owner, OwnerProc, SubclassId);
    RemovePropW(owner, PEAR_LIGHTS_PROP);
    if (L->overlay) { KillTimer(L->overlay, TimerResample); KillTimer(L->overlay, TimerPoll); DestroyWindow(L->overlay); }
    AcquireSRWLockExclusive(&g_lock);
    ZeroMemory(L, sizeof(*L));
    ReleaseSRWLockExclusive(&g_lock);
}

LRESULT CALLBACK OwnerProc(HWND h, UINT msg, WPARAM w, LPARAM l, UINT_PTR, DWORD_PTR ref)
{
    Lights* L = (Lights*)ref;
    if (g_detachMsg && msg == g_detachMsg) { DetachWindow(L); return 0; }
    if (msg == WM_NCDESTROY) { DetachWindow(L); return DefSubclassProc(h, msg, w, l); }

    LRESULT r = DefSubclassProc(h, msg, w, l);
    switch (msg)
    {
    case WM_WINDOWPOSCHANGED:
    case WM_SIZE:
    case WM_SHOWWINDOW:
    case WM_DPICHANGED:
    case WM_EXITSIZEMOVE:
        Reposition(L);
        // The title bar now has other things behind it (a Mica title bar takes its colour from the wallpaper): sample it again
        // once the window stops moving.
        if (L->overlay && (LayoutFor(L).cover || L->kind == 2)) SetTimer(L->overlay, TimerResample, 150, nullptr);
        break;
    case WM_NCACTIVATE:
        // wParam says whether the window is becoming the active one. GetForegroundWindow() still names the old window at this
        // point, so asking it here painted the wrong colours while switching apps.
        L->active = w != 0;
        // Use the colour this state had last time at once; the look that follows corrects it if it changed meanwhile.
        if (L->active ? L->haveActive : L->haveInactive)
        {
            const BYTE* keep = L->active ? L->rememberedActive : L->rememberedInactive;
            L->bgR = keep[0]; L->bgG = keep[1]; L->bgB = keep[2];
        }
        // Title bars fade to their new colour; look again once that has settled.
        if (L->overlay) SetTimer(L->overlay, TimerResample, 150, nullptr);
        Reposition(L);
        break;
    case WM_SETTINGCHANGE:
    case WM_DWMCOLORIZATIONCOLORCHANGED:
        if (L->overlay) SetTimer(L->overlay, TimerResample, 300, nullptr);
        break;
    }
    return r;
}

void Attach(HWND h)
{
    if (!g_detachMsg) g_detachMsg = RegisterWindowMessageW(PEAR_DETACH_MSG);
    if (GetPropW(h, PEAR_LIGHTS_PROP) || !Qualifies(h) || !EnsureClass()) return;

    Lights* slot = nullptr;
    AcquireSRWLockExclusive(&g_lock);
    for (int i = 0; i < MaxWindows; ++i)
        if (!g_slots[i].owner) { slot = &g_slots[i]; slot->owner = h; slot->tid = GetCurrentThreadId(); break; }
    ReleaseSRWLockExclusive(&g_lock);
    if (!slot) return;

    slot->hover = slot->down = -1;
    slot->active = OwnerIsActive(h);
    slot->born = GetTickCount64();
    {
        wchar_t cn[64];
        slot->hold = GetClassNameW(h, cn, 64) && lstrcmpW(cn, L"ApplicationFrameWindow") == 0 && GetPropW(h, L"PearUI.NewWindow") != nullptr;   // PearUI marks a window that has only just shown
    }
    // Until the title bar has been looked at (a hidden window cannot be): the colour of an app's title bar in the user's theme.
    DWORD light = 1, cb = sizeof(light);
    if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", L"AppsUseLightTheme", RRF_RT_REG_DWORD, nullptr, &light, &cb) != ERROR_SUCCESS) light = 1;
    slot->bgR = slot->bgG = slot->bgB = light ? 243 : 32;
    HWND overlay = CreateWindowExW(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, L"PearUILights", PEAR_OVERLAY_TITLE,
                                   WS_POPUP, 0, 0, 1, 1, h /* owner */, nullptr, g_inst, slot);
    if (!overlay) { AcquireSRWLockExclusive(&g_lock); ZeroMemory(slot, sizeof(*slot)); ReleaseSRWLockExclusive(&g_lock); return; }
    slot->overlay = overlay;
    SetTimer(overlay, TimerPoll, 250, nullptr);

    SetPropW(h, PEAR_LIGHTS_PROP, (HANDLE)1);
    SetWindowSubclass(h, OwnerProc, SubclassId, (DWORD_PTR)slot);
    Reposition(slot, true);
}

BOOL CALLBACK AttachProc(HWND h, LPARAM) { Attach(h); return TRUE; }

// ---------------------------------------------------------------- the watchdog
// A frozen app cannot repaint, move or close anything, and its overlay lives on the same thread, so it would stay behind
// on screen while Windows shows its ghost window. Cloaking a window is done by the window manager, so it works from here.
DWORD WINAPI Watchdog(LPVOID)
{
    for (int round = 0;; ++round)
    {
        Sleep(100);
        if (round % 7 == 0 && g_block && !g_ownerGone)
        {
            HANDLE p = OpenProcess(SYNCHRONIZE, FALSE, g_block->ownerPid);
            if (!p || WaitForSingleObject(p, 0) == WAIT_OBJECT_0) InterlockedExchange(&g_ownerGone, 1);
            if (p) CloseHandle(p);
        }
        bool off = !Enabled();
        AcquireSRWLockShared(&g_lock);
        for (int i = 0; i < MaxWindows; ++i)
        {
            Lights* L = &g_slots[i];
            if (!L->owner || !L->overlay) continue;
            BOOL hide = off || IsHungAppWindow(L->owner);
            DwmSetWindowAttribute(L->overlay, DWMWA_CLOAK, &hide, sizeof(hide));
            if (g_ownerGone && g_detachMsg) PostMessageW(L->owner, g_detachMsg, 0, 0);   // nobody will ever bring PearUI back to this copy
        }
        ReleaseSRWLockShared(&g_lock);
    }
}

void PinDll()
{
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN | GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)&Watchdog, &self);
}

// ---------------------------------------------------------------- what the hook does
// Looks at this thread's windows again: new ones get buttons, everything is dropped when the feature is off.
void RefreshThread()
{
    if (g_ownerGone && g_block)
    {   // PearUI was closed and started again: read the new block
        PVOID old = InterlockedExchangePointer((PVOID volatile*)&g_block, nullptr);
        if (old) UnmapViewOfFile(old);
        InterlockedExchange(&g_ownerGone, 0);
    }
    OpenBlock();

    DWORD tid = GetCurrentThreadId();
    for (int i = 0; i < MaxWindows; ++i)
    {
        Lights* L = &g_slots[i];
        if (L->owner && L->tid == tid)
        {
            if (!Enabled() || !ProcessAllowed()) DetachWindow(L);
            else Reposition(L, true);
        }
    }
    if (Enabled() && ProcessAllowed())
    {
        if (!g_watchdog)
        {
            PinDll();
            g_watchdog = CreateThread(nullptr, 0, Watchdog, nullptr, 0, nullptr);
        }
        EnumThreadWindows(tid, AttachProc, 0);
    }
}

void OnMessage(MSG* m)
{
    if (!g_refreshMsg) g_refreshMsg = RegisterWindowMessageW(PEAR_REFRESH_MSG);
    if (m->message == g_refreshMsg) { RefreshThread(); return; }

    // New windows of an app that is already hooked: look at the window a paint or activation message is for.
    if (!m->hwnd || !Enabled()) return;
    if (m->message != WM_PAINT && m->message != WM_ACTIVATE && m->message != WM_SETFOCUS) return;
    HWND top = GetAncestor(m->hwnd, GA_ROOT);
    if (top && !GetPropW(top, PEAR_LIGHTS_PROP) && ProcessAllowed()) Attach(top);
}

}  // namespace

extern "C" __declspec(dllexport) LRESULT CALLBACK GetMsgProc(int code, WPARAM w, LPARAM l)
{
    if (code == HC_ACTION && l) OnMessage((MSG*)l);
    return CallNextHookEx(nullptr, code, w, l);
}

extern "C" BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) { g_inst = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}
