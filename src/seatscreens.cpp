#include "seat.h"
#include <initguid.h>
#include <cfgmgr32.h>
#include <thread>

// Windows gives a child session one monitor, and only the clipboard program rdpclip.exe is told so. The display driver adds as many as it is asked for, in the undocumented order below.
DEFINE_GUID(Displays, 0x1ca05181, 0xa699, 0x450a, 0x9a, 0x0c, 0xde, 0x4f, 0xbe, 0x3d, 0xdd, 0x89);
#pragma pack(push, 4)
struct Head { UINT32 size, kind; };
struct Entry {
    Head whole{0x88, 1}; UINT32 zero[3]{}, index = 0;
    Head place{0x30, 2}; INT32 left = 0, top = 0; UINT32 width = 0, height = 0, flags = 0, turn = 0, hz = 32, per = 1, one = 1, two = 1;
    Head zoom{0x10, 3}; UINT32 desktop = 100, device = 100; Head paper{0x10, 4}; UINT32 wide = 0, high = 0; Head box{0x20, 8}; BYTE id[16]{}; UINT32 rest[2]{};
};
struct Order { UINT32 size, zero, code, more[3]; };
#pragma pack(pop)
static_assert(sizeof(Entry) == 0x88 && sizeof(Order) == 0x18);

static std::wstring driver() {
    ULONG n = 0; const ULONG present = CM_GET_DEVICE_INTERFACE_LIST_PRESENT; GUID kind = Displays; CM_Get_Device_Interface_List_SizeW(&n, &kind, nullptr, present);
    std::vector<wchar_t> all(n + 2); CM_Get_Device_Interface_ListW(&kind, nullptr, all.data(), n, present); DWORD session = 0; ProcessIdToSessionId(GetCurrentProcessId(), &session); wchar_t mine[64]; swprintf_s(mine, L"RdpIdd_IndirectDisplay&SessionId_%04lu", session);
    for (auto p = all.data(); *p; p += wcslen(p) + 1) if (StrStrIW(p, mine)) return p;
    return L"";
}

static void ask(const std::vector<Screen>& wanted) {
    std::vector<BYTE> body(sizeof(Order) + wanted.size() * sizeof(Entry)); const UINT32 SetMonitors = 10; Order order{(UINT32)body.size(), 0, SetMonitors}; memcpy(body.data(), &order, sizeof order);
    for (size_t i = 0; i < wanted.size(); i++) {
        auto& s = wanted[i]; Entry e; e.index = (UINT32)i; e.left = s.x; e.top = s.y; e.width = s.width; e.height = s.height; e.desktop = s.scale; memcpy(body.data() + sizeof order + i * sizeof e, &e, sizeof e);
    }
    winrt::file_handle door{CreateFileW(driver().c_str(), GENERIC_ALL, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0x800080, nullptr)}; DWORD done = 0, why = door ? 0 : GetLastError();
    if (door && !DeviceIoControl(door.get(), 0x80000044, body.data(), (DWORD)body.size(), nullptr, 0, &done, nullptr)) why = GetLastError();
    note("asked for %zu monitors: %lu", wanted.size(), why);
}

// Windows moves monitors that do not touch, and then it is not known which is which. Each one goes to the free edge nearest to its wanted place.
void pull(std::vector<Screen>& all) {
    for (size_t i = 1; i < all.size(); i++) {
        auto& s = all[i]; auto apart = [](int a, int aSize, int b, int bSize) { return a >= b + bSize || b >= a + aSize; }; auto between = [](int v, int low, int high) { return std::max(low, std::min(high, v)); };
        auto free = [&](POINT p) { return std::all_of(all.begin(), all.begin() + i, [&](auto& o) { return apart(p.x, s.width, o.x, o.width) || apart(p.y, s.height, o.y, o.height); }); };
        POINT best{}; long long least = LLONG_MAX;
        for (size_t k = 0; k < i; k++) {
            auto& o = all[k]; const int part = 100; int x = between(s.x, o.x - s.width + part, o.x + o.width - part), y = between(s.y, o.y - s.height + part, o.y + o.height - part);
            for (POINT p : {POINT{o.x + o.width, y}, POINT{o.x - s.width, y}, POINT{x, o.y + o.height}, POINT{x, o.y - s.height}}) { long long dx = p.x - s.x, dy = p.y - s.y, away = dx * dx + dy * dy; if (away < least && free(p)) { least = away; best = p; } }
        }
        s.x = best.x; s.y = best.y;
    }
}

static std::vector<RECT> present() {
    std::vector<RECT> all; EnumDisplayMonitors(nullptr, nullptr, [](HMONITOR, HDC, LPRECT at, LPARAM to) -> BOOL { ((std::vector<RECT>*)to)->push_back(*at); return TRUE; }, (LPARAM)&all); return all;
}

static bool arranged(const std::vector<Screen>& wanted, const std::vector<RECT>& now) {
    return now.size() == wanted.size() && std::all_of(wanted.begin(), wanted.end(), [&](auto& s) { RECT r{s.x, s.y, s.x + s.width, s.y + s.height}; return std::any_of(now.begin(), now.end(), [&](auto& n) { return EqualRect(&n, &r); }); });
}

// After a lost connection the driver starts with one monitor again. Every order makes the monitors blink, so a layout that Windows changes to its own taste is left alone.
void keepScreens(const std::vector<Screen>& wanted, ULONGLONG end) {
    std::thread([=] {
        int tries = 0; size_t count = 0;
        for (; GetTickCount64() < end; Sleep(1000)) {
            auto now = present(); if (arranged(wanted, now)) { if (tries || !count) note("%zu monitors", now.size()); tries = 0; count = now.size(); continue; }
            if (now.size() != count) tries = 0;
            count = now.size(); if (tries == 3) { note("Windows keeps %zu monitors", count); for (auto& r : now) note("  %ld,%ld %ldx%ld", r.left, r.top, r.right - r.left, r.bottom - r.top); }
            if (tries++ < 3) { ask(wanted); Sleep(2000); count = present().size(); }
        }
    }).detach();
}
