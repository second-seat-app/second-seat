#include <windows.h>
#include <dwmapi.h>
#include <mmsystem.h>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

static FILE* out;
static std::map<std::string, int> tally;
static long relX, relY;
static int sdl; // SDL asks Windows about Num Lock when its window gets the focus, then counts the presses itself, but only those with the extended flag: without it scan 45 is Pause
struct Seen { long long at; long x; bool absolute, device; }; static std::vector<Seen> seen; static std::string typed; static long wheel;
static long long now() { LARGE_INTEGER c; QueryPerformanceCounter(&c); return c.QuadPart; }

static void count(const std::string& what) { if (tally[what]++ < 3) { SYSTEMTIME t; GetLocalTime(&t); fprintf(out, "%02u:%02u:%02u.%03u %s\n", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds, what.c_str()); fflush(out); } }

static std::string deviceName(HANDLE h) {
    if (!h) return "no device"; char name[512]{}; UINT n = sizeof(name); GetRawInputDeviceInfoA(h, RIDI_DEVICENAME, name, &n); return name;
}

static LRESULT CALLBACK mouseHook(int code, WPARAM w, LPARAM l) {
    auto m = (MSLLHOOKSTRUCT*)l; if (code >= 0 && w == WM_MOUSEWHEEL) wheel += (short)HIWORD(m->mouseData); if (code >= 0) count(std::string("hook mouse ") + (w == WM_MOUSEMOVE ? "move" : "button/wheel") + ((m->flags & LLMHF_INJECTED) ? " INJECTED" : " real"));
    return CallNextHookEx(nullptr, code, w, l);
}

static LRESULT CALLBACK keyHook(int code, WPARAM w, LPARAM l) {
    auto k = (KBDLLHOOKSTRUCT*)l; if (code >= 0) { char t[80]; sprintf(t, "hook key vk %02lx scan %02lx%s", k->vkCode, k->scanCode, (k->flags & LLKHF_INJECTED) ? " INJECTED" : " real"); count(t); }
    return CallNextHookEx(nullptr, code, w, l);
}

static LRESULT CALLBACK proc(HWND h, UINT msg, WPARAM w, LPARAM l) {
    if (msg == WM_INPUT) {
        RAWINPUT r{}; UINT n = sizeof(r); GetRawInputData((HRAWINPUT)l, RID_INPUT, &r, &n, sizeof(RAWINPUTHEADER)); auto from = deviceName(r.header.hDevice);
        if (r.header.dwType == RIM_TYPEMOUSE) {
            auto& m = r.data.mouse; bool absolute = m.usFlags & MOUSE_MOVE_ABSOLUTE;
            if (m.lLastX || m.lLastY) { seen.push_back({now(), m.lLastX, absolute, r.header.hDevice != nullptr}); count(std::string("raw mouse ") + (absolute ? "ABSOLUTE " : "relative ") + from); if (!absolute) { relX += m.lLastX; relY += m.lLastY; } }
            if (m.usButtonFlags) count("raw mouse button " + from);
        } else if (r.header.dwType == RIM_TYPEKEYBOARD) count("raw key " + from);
    }
    if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && w != VK_SHIFT && w != VK_CONTROL) { if (GetKeyState(VK_CONTROL) < 0) typed += '^'; if (GetKeyState(VK_SHIFT) < 0) typed += '+'; if (w >= 'A' && w <= 'Z') typed += (char)w; else { char t[16]; sprintf(t, "<%02x>", (int)w); typed += t; } }
    if (msg == WM_SETFOCUS) { sdl = GetKeyState(VK_NUMLOCK) & 1; fprintf(out, "num: focus, Windows %d\n", sdl); fflush(out); }
    if ((msg == WM_KEYDOWN || msg == WM_KEYUP) && (w == VK_NUMLOCK || (l >> 16 & 0xff) == 0x4f)) { if (msg == WM_KEYDOWN && w == VK_NUMLOCK && l >> 24 & 1) sdl ^= 1; SYSTEMTIME t; GetLocalTime(&t); fprintf(out, "%02u:%02u.%03u num: %s %s scan %s%02x%s, Windows %d, game %d\n", t.wMinute, t.wSecond, t.wMilliseconds, w == VK_NUMLOCK ? "NumLock" : w == VK_NUMPAD1 ? "digit" : w == VK_END ? "End" : "?", msg == WM_KEYDOWN ? "down" : "up", l >> 24 & 1 ? "e0" : "", (int)(l >> 16 & 0xff), l >> 30 & 1 && msg == WM_KEYDOWN ? " again" : "", GetKeyState(VK_NUMLOCK) & 1, sdl); fflush(out); }
    if (msg == WM_MOUSEWHEEL) typed += (short)HIWORD(w) > 0 ? "<wheel up>" : "<wheel down>";
    if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_XBUTTONDOWN) { char t[20]; sprintf(t, "<button %d>", msg == WM_LBUTTONDOWN ? 1 : msg == WM_RBUTTONDOWN ? 2 : msg == WM_MBUTTONDOWN ? 3 : 3 + GET_XBUTTON_WPARAM(w)); typed += t; }
    return DefWindowProcA(h, msg, w, l);
}

static DWORD WINAPI dance(void*) {
    HWND w = CreateWindowExA(WS_EX_TOPMOST | WS_EX_NOACTIVATE, "Eye", "dance", WS_POPUP | WS_VISIBLE, 60, 60, 900, 120, nullptr, nullptr, nullptr, nullptr); HDC dc = GetDC(w);
    for (int x = 0;; x = (x + 12) % 900) { MSG m; while (PeekMessageA(&m, nullptr, 0, 0, PM_REMOVE)) DispatchMessageA(&m); RECT bar{x, 0, x + 60, 120}, all{0, 0, 900, 120}; FillRect(dc, &all, (HBRUSH)GetStockObject(WHITE_BRUSH)); FillRect(dc, &bar, (HBRUSH)GetStockObject(BLACK_BRUSH)); GdiFlush(); DwmFlush(); }
}

static DWORD WINAPI scenery(void* window) {
    const int w = GetSystemMetrics(SM_CXSCREEN), h = GetSystemMetrics(SM_CYSCREEN); HDC dc = GetDC((HWND)window), world = CreateCompatibleDC(dc); BITMAPINFO b{}; b.bmiHeader = {sizeof(BITMAPINFOHEADER), w, 2 * h, 1, 32, BI_RGB}; DWORD* p; SelectObject(world, CreateDIBSection(dc, &b, DIB_RGB_COLORS, (void**)&p, nullptr, 0));
    for (int y = 0; y < 2 * h; y++) for (int x = 0; x < w; x++) p[y * w + x] = ((x * 255 / w) << 16) + ((y * 255 / 2 / h) << 8) + (rand() & 0x3f3f3f);
    for (int y = 0;; y = (y + 7) % h) { BitBlt(dc, 0, 0, w, h, world, 0, y, SRCCOPY); GdiFlush(); DwmFlush(); }
}

static DWORD WINAPI tone(void*) {
    static short wave[48000 * 2]; for (int i = 0; i < 48000; i++) wave[2 * i] = wave[2 * i + 1] = (short)(900 * sin(i * 6.283185307 * 440 / 48000));
    WAVEFORMATEX f{WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0}; HWAVEOUT o; if (waveOutOpen(&o, WAVE_MAPPER, &f, 0, 0, CALLBACK_NULL)) { count("no sound"); return 1; }
    static WAVEHDR h; h.lpData = (char*)wave; h.dwBufferLength = sizeof(wave); h.dwLoops = 0xffff; h.dwFlags = WHDR_BEGINLOOP | WHDR_ENDLOOP; waveOutPrepareHeader(o, &h, sizeof(h)); h.dwFlags |= WHDR_BEGINLOOP | WHDR_ENDLOOP; waveOutWrite(o, &h, sizeof(h)); count("tone"); return 0;
}

int main(int argc, char** argv) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    out = fopen(argv[1], "w"); int seconds = argc > 2 ? atoi(argv[2]) : 15; DWORD session; ProcessIdToSessionId(GetCurrentProcessId(), &session); fprintf(out, "session %lu, remote %d\n", session, GetSystemMetrics(SM_REMOTESESSION));
    WNDCLASSA c{}; c.lpfnWndProc = proc; c.lpszClassName = "Eye"; RegisterClassA(&c); HWND w = CreateWindowExA(WS_EX_TOPMOST, "Eye", "eye", WS_POPUP | WS_VISIBLE, 0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN), nullptr, nullptr, nullptr, nullptr); SetForegroundWindow(w); SetFocus(w);
    if (argc > 3) { CreateThread(nullptr, 0, scenery, w, 0, nullptr); CreateThread(nullptr, 0, tone, nullptr, 0, nullptr); } else CreateThread(nullptr, 0, dance, nullptr, 0, nullptr); POINT middle{GetSystemMetrics(SM_CXSCREEN) / 2, GetSystemMetrics(SM_CYSCREEN) / 2}; SetCursorPos(middle.x, middle.y);
    RAWINPUTDEVICE rid[] = {{1, 2, RIDEV_INPUTSINK, w}, {1, 6, RIDEV_INPUTSINK, w}}; RegisterRawInputDevices(rid, 2, sizeof(RAWINPUTDEVICE));
    SetWindowsHookExA(WH_MOUSE_LL, mouseHook, GetModuleHandleA(nullptr), 0); SetWindowsHookExA(WH_KEYBOARD_LL, keyHook, GetModuleHandleA(nullptr), 0); SetTimer(w, 1, 200, nullptr);
    POINT p; GetCursorPos(&p); fprintf(out, "cursor %ld,%ld\n", p.x, p.y); fflush(out); ULONGLONG end = GetTickCount64() + seconds * 1000ull;
    for (MSG m; GetTickCount64() < end && GetMessageA(&m, nullptr, 0, 0) > 0;) DispatchMessageA(&m);
    GetCursorPos(&p); fprintf(out, "cursor %ld,%ld; relative total %ld,%ld; wheel %ld\n", p.x, p.y, relX, relY, wheel); for (auto& t : tally) fprintf(out, "%6d %s\n", t.second, t.first.c_str()); fprintf(out, "screen %dx%d dpi %u\ntyped %s\n", GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN), GetDpiForSystem(), typed.c_str()); long long f; QueryPerformanceFrequency((LARGE_INTEGER*)&f); fprintf(out, "frequency %lld\n", f); for (auto& e : seen) fprintf(out, "seen %lld %ld %d %d\n", e.at, e.x, e.absolute, e.device); fprintf(out, "end\n"); fclose(out); return 0;
}
