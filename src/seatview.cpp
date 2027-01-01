#include "seat.h"
#include <sddl.h>
#include <d3dcompiler.h>
#include <dwmapi.h>
#include <map>
#include <thread>

constexpr auto Frame = L"Global\\SeatViewFrame", Ready = L"Global\\SeatViewReady", Renewed = L"Global\\SeatViewRenewed";
constexpr DWORD Access = DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE;

struct AnySeat {
    SECURITY_ATTRIBUTES sa{sizeof(sa)};
    AnySeat() { winrt::check_bool(ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;OW)(A;;GA;;;IU)", SDDL_REVISION_1, &sa.lpSecurityDescriptor, nullptr)); }
    ~AnySeat() { LocalFree(sa.lpSecurityDescriptor); }
};

struct Meter {
    const char* name; ULONGLONG due = GetTickCount64() + 1000; int moved = 0, skipped = 0;
    void tick() { if (GetTickCount64() >= due) { note("%s %d skipped %d", name, moved, skipped); moved = skipped = 0; due = GetTickCount64() + 1000; } }
};

template <class F> bool eachAdapter(F&& use) {
    com_ptr<IDXGIFactory1> f; winrt::check_hresult(CreateDXGIFactory1(IID_PPV_ARGS(f.put()))); com_ptr<IDXGIAdapter1> a;
    for (UINT i = 0; f->EnumAdapters1(i, a.put()) == S_OK; i++, a = nullptr) if (use(a)) return true;
    return false;
}

com_ptr<ID3D11Device> deviceOn(com_ptr<IDXGIAdapter1> const& a) {
    com_ptr<ID3D11Device> dev;
    winrt::check_hresult(D3D11CreateDevice(a.get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, dev.put(), nullptr, nullptr));
    return dev;
}

void describe(const char* what, com_ptr<IDXGIAdapter1> const& a) { DXGI_ADAPTER_DESC1 d{}; a->GetDesc1(&d); note("%s on %ls luid %lx", what, d.Description, d.AdapterLuid.LowPart); }

struct Desktop { com_ptr<ID3D11Device> dev; com_ptr<IDXGIOutputDuplication> dup; };

// A monitor is known by its corner. Those that Windows has settled elsewhere are told apart by their order from the left.
HRESULT duplicate(Desktop& d, const std::vector<Screen>& all, int screen, bool settled) {
    HRESULT last = DXGI_ERROR_NOT_FOUND; d = {}; using Corner = std::pair<LONG, LONG>; const Corner wanted{all[screen].x, all[screen].y};
    eachAdapter([&](com_ptr<IDXGIAdapter1> const& a) {
        std::map<Corner, com_ptr<IDXGIOutput1>> found; com_ptr<IDXGIOutput> o; DXGI_OUTPUT_DESC at;
        for (UINT i = 0; a->EnumOutputs(i, o.put()) == S_OK; i++, o = nullptr) if (SUCCEEDED(o->GetDesc(&at))) found[{at.DesktopCoordinates.left, at.DesktopCoordinates.top}] = o.as<IDXGIOutput1>();
        auto mine = found.find(wanted);
        if (mine == found.end()) {
            if (!settled || found.size() != all.size()) return false;
            std::ptrdiff_t before = 0; for (auto& s : all) { const Corner c{s.x, s.y}; if (!found.erase(c) && c < wanted) before++; }
            mine = std::next(found.begin(), before);
        }
        auto dev = deviceOn(a); if (FAILED(last = mine->second->DuplicateOutput(dev.get(), d.dup.put()))) return false;
        d.dev = dev; describe("desktop", a); return true;
    });
    return d.dup ? S_OK : last;
}

class Pointer {
    com_ptr<ID3D11Device> dev; com_ptr<ID3D11DeviceContext> ctx; com_ptr<ID3D11VertexShader> vs; com_ptr<ID3D11PixelShader> ps; com_ptr<ID3D11Buffer> box; com_ptr<ID3D11BlendState> blend;
    com_ptr<ID3D11ShaderResourceView> shape; int w = 0, h = 0; POINT at{}; bool visible = false;

    static com_ptr<ID3DBlob> compile(const char* entry, const char* target) {
        static const char code[] = "float4 box:register(b0);Texture2D t:register(t0);struct V{float4 p:SV_Position;float2 u:T;};"
            "V vs(uint i:SV_VertexID){V v;v.u=float2(i&1,i>>1);v.p=float4(box.xy+v.u*box.zw,0,1);return v;}"
            "float4 ps(V v):SV_Target{uint w,h;t.GetDimensions(w,h);return t.Load(int3(v.u*float2(w,h),0));}";
        com_ptr<ID3DBlob> b; winrt::check_hresult(D3DCompile(code, sizeof code - 1, nullptr, nullptr, nullptr, entry, target, 0, 0, b.put(), nullptr)); return b;
    }

    void reshape(std::vector<BYTE> const& raw, DXGI_OUTDUPL_POINTER_SHAPE_INFO const& i) {
        bool mono = i.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME, masked = i.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR;
        w = i.Width; h = mono ? i.Height / 2 : i.Height; std::vector<UINT32> px(w * h);
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) {
            UINT32& out = px[y * w + x];
            if (mono) {
                auto bit = [&](int row) { return raw[row * i.Pitch + x / 8] >> (7 - x % 8) & 1; };
                bool keep = bit(y), flip = bit(y + h); out = keep ? flip ? 0xff000000 : 0 : flip ? 0xffffffff : 0xff000000;
            } else {
                memcpy(&out, &raw[y * i.Pitch + x * 4], 4);
                if (masked) out = out >> 24 ? out & 0xffffff ? 0xff000000 : 0 : out | 0xff000000;
            }
        }
        D3D11_TEXTURE2D_DESC td{}; td.Width = w; td.Height = h; td.MipLevels = td.ArraySize = td.SampleDesc.Count = 1; td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA data{px.data(), (UINT)w * 4, 0}; com_ptr<ID3D11Texture2D> t; winrt::check_hresult(dev->CreateTexture2D(&td, &data, t.put()));
        shape = nullptr; winrt::check_hresult(dev->CreateShaderResourceView(t.get(), nullptr, shape.put()));
    }

public:
    Pointer(com_ptr<ID3D11Device> const& d, com_ptr<ID3D11DeviceContext> const& c) : dev(d), ctx(c) {
        auto v = compile("vs", "vs_4_0"), p = compile("ps", "ps_4_0");
        winrt::check_hresult(dev->CreateVertexShader(v->GetBufferPointer(), v->GetBufferSize(), nullptr, vs.put())); winrt::check_hresult(dev->CreatePixelShader(p->GetBufferPointer(), p->GetBufferSize(), nullptr, ps.put()));
        D3D11_BUFFER_DESC bd{16, D3D11_USAGE_DEFAULT, D3D11_BIND_CONSTANT_BUFFER}; winrt::check_hresult(dev->CreateBuffer(&bd, nullptr, box.put()));
        D3D11_BLEND_DESC b{}; b.RenderTarget[0] = {TRUE, D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_INV_SRC_ALPHA, D3D11_BLEND_OP_ADD, D3D11_BLEND_ONE, D3D11_BLEND_ZERO, D3D11_BLEND_OP_ADD, D3D11_COLOR_WRITE_ENABLE_ALL};
        winrt::check_hresult(dev->CreateBlendState(&b, blend.put()));
    }

    void follow(IDXGIOutputDuplication* dup, DXGI_OUTDUPL_FRAME_INFO const& info) {
        if (info.LastMouseUpdateTime.QuadPart) { visible = info.PointerPosition.Visible; if (visible) at = info.PointerPosition.Position; }
        if (!info.PointerShapeBufferSize) return;
        std::vector<BYTE> raw(info.PointerShapeBufferSize); UINT need; DXGI_OUTDUPL_POINTER_SHAPE_INFO i{};
        winrt::check_hresult(dup->GetFramePointerShape((UINT)raw.size(), raw.data(), &need, &i)); reshape(raw, i); note("pointer %dx%d type %u", w, h, i.Type);
    }

    void draw(ID3D11RenderTargetView* to, float width, float height) {
        if (!visible || !shape) return;
        float b[] = {at.x / width * 2 - 1, 1 - at.y / height * 2, w / width * 2, -h / height * 2}; ctx->UpdateSubresource(box.get(), 0, nullptr, b, 0, 0);
        D3D11_VIEWPORT vp{0, 0, width, height, 0, 1}; auto cb = box.get(); auto tex = shape.get();
        ctx->RSSetViewports(1, &vp); ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP); ctx->VSSetShader(vs.get(), nullptr, 0); ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetShader(ps.get(), nullptr, 0); ctx->PSSetShaderResources(0, 1, &tex); ctx->OMSetBlendState(blend.get(), nullptr, ~0u); ctx->OMSetRenderTargets(1, &to, nullptr); ctx->Draw(4, 0);
        ID3D11RenderTargetView* none = nullptr; ctx->OMSetRenderTargets(1, &none, nullptr);
    }
};

std::wstring numbered(const wchar_t* name, int screen) { return screen ? name + std::to_wstring(screen + 1) : name; }
winrt::handle signal(const wchar_t* name, int screen, AnySeat& owner) { winrt::handle h{CreateEventW(&owner.sa, FALSE, FALSE, numbered(name, screen).c_str())}; winrt::check_bool((bool)h); return h; }

// Logs which window came to the front: there is no other way to learn what covered the game for a second.
void watchFront() {
    std::thread([] {
        auto tell = [](HWINEVENTHOOK, DWORD what, HWND w, LONG object, LONG, DWORD, DWORD) {
            if (!w || object != OBJID_WINDOW) return;
            wchar_t kind[80] = L"", path[MAX_PATH] = L"?"; DWORD pid = 0, n = MAX_PATH; GetClassNameW(w, kind, 80); GetWindowThreadProcessId(w, &pid);
            winrt::handle p{OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid)}; if (p) QueryFullProcessImageNameW(p.get(), 0, path, &n);
            note("%s %ls [%ls]", what == EVENT_SYSTEM_FOREGROUND ? "front" : what == EVENT_SYSTEM_MINIMIZESTART ? "minimized" : "restored", PathFindFileNameW(path), kind);
        };
        SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, nullptr, tell, 0, 0, WINEVENT_OUTOFCONTEXT); SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, nullptr, tell, 0, 0, WINEVENT_OUTOFCONTEXT);
        for (MSG m; GetMessageW(&m, nullptr, 0, 0) > 0;) DispatchMessageW(&m);
    }).detach();
}

void send(ULONGLONG end, int screen, const std::vector<Screen>& screens) {
    if (screen == 0) { watchFront(); if (screens.size() > 1) keepScreens(screens, end); }
    AnySeat owner; auto ready = signal(Ready, screen, owner), renewed = signal(Renewed, screen, owner); Meter meter{"sent"}; constexpr ULONGLONG Pace = 8;
    while (GetTickCount64() < end) try {
        Desktop desk; HRESULT hr;
        const auto since = GetTickCount64(); while (FAILED(hr = duplicate(desk, screens, screen, GetTickCount64() - since > 15000)) && GetTickCount64() < end) Sleep(100);
        winrt::check_hresult(hr);
        com_ptr<ID3D11DeviceContext> ctx; desk.dev->GetImmediateContext(ctx.put());
        DXGI_OUTDUPL_DESC od{}; desk.dup->GetDesc(&od);

        D3D11_TEXTURE2D_DESC td{}; td.Width = od.ModeDesc.Width; td.Height = od.ModeDesc.Height; td.MipLevels = td.ArraySize = td.SampleDesc.Count = 1; td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE; td.MiscFlags = D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
        com_ptr<ID3D11Texture2D> shared; winrt::check_hresult(desk.dev->CreateTexture2D(&td, nullptr, shared.put())); auto key = shared.as<IDXGIKeyedMutex>();
        auto plain = td; plain.MiscFlags = 0; com_ptr<ID3D11Texture2D> clean; winrt::check_hresult(desk.dev->CreateTexture2D(&plain, nullptr, clean.put()));
        com_ptr<ID3D11RenderTargetView> target; winrt::check_hresult(desk.dev->CreateRenderTargetView(shared.get(), nullptr, target.put())); Pointer pointer(desk.dev, ctx);
        winrt::handle name; winrt::check_hresult(shared.as<IDXGIResource1>()->CreateSharedHandle(&owner.sa, Access, numbered(Frame, screen).c_str(), name.put()));
        SetEvent(renewed.get()); note("sharing %ux%u format %d", td.Width, td.Height, od.ModeDesc.Format);

        bool stale = false; ULONGLONG published = 0;
        auto publish = [&] {
            published = GetTickCount64(); stale = false;
            if (key->AcquireSync(0, 8) != S_OK) { meter.skipped++; return; }
            ctx->CopyResource(shared.get(), clean.get()); pointer.draw(target.get(), (float)td.Width, (float)td.Height); key->ReleaseSync(0); ctx->Flush(); SetEvent(ready.get()); meter.moved++;
        };
        while (GetTickCount64() < end) {
            meter.tick(); DXGI_OUTDUPL_FRAME_INFO info{}; com_ptr<IDXGIResource> frame;
            hr = desk.dup->AcquireNextFrame(stale ? (UINT)Pace : 200, &info, frame.put());
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) { if (stale) publish(); continue; }
            winrt::check_hresult(hr);
            pointer.follow(desk.dup.get(), info); bool drawn = info.LastPresentTime.QuadPart != 0;
            if (drawn) ctx->CopyResource(clean.get(), frame.as<ID3D11Texture2D>().get());
            desk.dup->ReleaseFrame();
            stale |= info.LastMouseUpdateTime.QuadPart != 0;
            if (drawn || stale && GetTickCount64() - published >= Pace) publish();
        }
    } catch (winrt::hresult_error const& e) { note("desktop lost %08lx, starting over", (long)e.code()); Sleep(200); }
}

struct Wanted { const wchar_t* name; RECT at{}; };

RECT monitor(const wchar_t* name) {
    Wanted wanted{name};
    EnumDisplayMonitors(nullptr, nullptr, [](HMONITOR m, HDC, LPRECT, LPARAM out) -> BOOL {
        MONITORINFOEXW i{}; i.cbSize = sizeof(i); GetMonitorInfoW(m, &i); auto w = (Wanted*)out;
        if (wcscmp(i.szDevice, w->name)) return TRUE;
        w->at = i.rcMonitor; return FALSE;
    }, (LPARAM)&wanted);
    return wanted.at;
}

struct Layout {
    std::vector<DISPLAYCONFIG_PATH_INFO> paths; std::vector<DISPLAYCONFIG_MODE_INFO> modes;
    explicit Layout(UINT32 which) {
        UINT32 p = 0, m = 0; LONG r;
        do { GetDisplayConfigBufferSizes(which, &p, &m); paths.resize(p); modes.resize(m); r = QueryDisplayConfig(which, &p, paths.data(), &m, modes.data(), nullptr); } while (r == ERROR_INSUFFICIENT_BUFFER);
        paths.resize(p); modes.resize(m);
    }
};

template <class T> T ask(DISPLAYCONFIG_DEVICE_INFO_TYPE type, LUID card, UINT32 id) { T t{}; t.header = {type, sizeof(T), card, id}; DisplayConfigGetDeviceInfo(&t.header); return t; }
bool same(const DISPLAYCONFIG_PATH_SOURCE_INFO& a, const DISPLAYCONFIG_PATH_SOURCE_INFO& b) { return a.id == b.id && !memcmp(&a.adapterId, &b.adapterId, sizeof(LUID)); }
std::wstring screenOf(const DISPLAYCONFIG_PATH_INFO& p) { return ask<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, p.sourceInfo.adapterId, p.sourceInfo.id).viewGdiDeviceName; }
bool shows(const DISPLAYCONFIG_PATH_INFO& p, const std::wstring& wanted) {
    std::wstring model = ask<DISPLAYCONFIG_TARGET_DEVICE_NAME>(DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, p.targetInfo.adapterId, p.targetInfo.id).monitorDevicePath;
    return screenOf(p) == wanted || StrStrIW(model.c_str(), wanted.c_str());
}

enum { Apart = 0, Moved = 1, Refused = 4, NoneLeft = 5, NotFound = 10 };

int place(const std::vector<std::wstring>& wanted) {
    Layout now(QDC_ONLY_ACTIVE_PATHS), all(QDC_ALL_PATHS); std::vector<DISPLAYCONFIG_PATH_INFO> result, own; std::vector<std::vector<DISPLAYCONFIG_PATH_INFO>> active(wanted.size()); bool moved = false;
    for (auto& p : now.paths) { auto w = std::find_if(wanted.begin(), wanted.end(), [&](auto& w) { return shows(p, w); }); (w == wanted.end() ? result : active[w - wanted.begin()]).push_back(p); }
    if (result.empty()) { note("no monitor is left for the owner"); return NoneLeft; }
    auto uses = [](auto& paths, auto& s) { return std::any_of(paths.begin(), paths.end(), [&](auto& p) { return same(p.sourceInfo, s); }); };
    auto screen = [&](auto& p) -> DISPLAYCONFIG_SOURCE_MODE& { return now.modes[p.sourceInfo.modeInfoIdx].sourceMode; }; auto end = [&](auto& p) { auto& s = screen(p); return POINTL{s.position.x + (LONG)s.width, s.position.y + (LONG)s.height}; };

    // The main monitor is the one at 0,0. If it goes to the seat, the owner's nearest one takes its place.
    auto away = [&](auto& p) { auto at = screen(p).position; return std::abs(at.x) + std::abs(at.y); }; auto zero = screen(*std::min_element(result.begin(), result.end(), [&](auto& a, auto& b) { return away(a) < away(b); })).position;
    std::vector<DISPLAYCONFIG_PATH_INFO> shifted; for (auto& p : result) if (!uses(shifted, p.sourceInfo)) { screen(p).position.x -= zero.x; screen(p).position.y -= zero.y; shifted.push_back(p); }
    auto corner = end(*std::max_element(result.begin(), result.end(), [&](auto& a, auto& b) { auto p = end(a), q = end(b); return p.x < q.x || p.x == q.x && p.y < q.y; }));

    for (size_t i = 0; i < wanted.size(); i++) {
        auto name = wanted[i].c_str(); if (active[i].size() > 1) { note("%ls: %zu monitors", name, active[i].size()); return NotFound + (int)i; }
        auto taken = [&](auto& s) { return uses(result, s) || std::any_of(active.begin() + i + 1, active.end(), [&](auto& later) { return uses(later, s); }); };
        if (!active[i].empty() && !taken(active[i][0].sourceInfo)) own = active[i];
        else {
            auto free = std::find_if(all.paths.begin(), all.paths.end(), [&](auto& p) { return p.targetInfo.targetAvailable && !taken(p.sourceInfo) && shows(p, wanted[i]); });
            if (free == all.paths.end()) { note("%ls: no monitor or no free screen", name); return NotFound + (int)i; }
            auto best = ask<DISPLAYCONFIG_TARGET_PREFERRED_MODE>(DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_PREFERRED_MODE, free->targetInfo.adapterId, free->targetInfo.id);
            DISPLAYCONFIG_MODE_INFO mode{}; mode.infoType = DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE; mode.id = free->sourceInfo.id; mode.adapterId = free->sourceInfo.adapterId; mode.sourceMode = {best.width, best.height, DISPLAYCONFIG_PIXELFORMAT_32BPP, {LONG_MIN, 0}};
            own.assign(1, *free); own[0].flags = DISPLAYCONFIG_PATH_ACTIVE; own[0].sourceInfo.modeInfoIdx = (UINT32)now.modes.size(); own[0].targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID; now.modes.push_back(mode);
        }
        auto& at = screen(own[0]).position; if (at.x == corner.x && at.y == corner.y) note("%ls apart at %ld,%ld as %ls", name, at.x, at.y, screenOf(own[0]).c_str()); else { at = corner; moved = true; }
        corner = end(own[0]); result.push_back(own[0]);
    }
    if (!moved) return Apart;
    LONG r = SetDisplayConfig((UINT32)result.size(), result.data(), (UINT32)now.modes.size(), now.modes.data(), SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);
    note("layout: %ld", r); return r ? Refused : Moved;
}

// Gives the seat's monitors screens of their own, even if they were duplicates or switched off. They stand corner to corner, where the owner's mouse cannot get.
// Windows closes the gaps between the owner's monitors, and that moves the corner. The layout is not saved: putBack or a reboot brings the old one back.
int setApart(const std::vector<std::wstring>& wanted) {
    for (int i = 0; i < 4; i++) if (int r = place(wanted); r != Moved) return r;
    note("Windows keeps moving the monitors"); return Apart;
}

std::wstring screenFor(const std::wstring& wanted) { for (auto& p : Layout(QDC_ONLY_ACTIVE_PATHS).paths) if (shows(p, wanted)) return screenOf(p); return L""; }

void putBack() { note("layout back: %ld", SetDisplayConfig(0, nullptr, 0, nullptr, SDC_APPLY | SDC_USE_DATABASE_CURRENT)); }

bool within(const std::vector<RECT>& seat, POINT p) { return std::any_of(seat.begin(), seat.end(), [&](auto& r) { return PtInRect(&r, p); }); }

// The mouse cannot leave the corner by itself, so a cursor thrown there by a program is returned to where it was.
struct Herd {
    POINT last{}; bool known = false;
    void operator()(const std::vector<RECT>& seat) {
        POINT now; if (!GetCursorPos(&now)) return;
        if (!within(seat, now)) { last = now; known = true; return; }
        if (!known) { MONITORINFO main{sizeof(main)}; GetMonitorInfoW(MonitorFromPoint({}, MONITOR_DEFAULTTOPRIMARY), &main); last = {(main.rcMonitor.left + main.rcMonitor.right) / 2, (main.rcMonitor.top + main.rcMonitor.bottom) / 2}; }
        SetCursorPos(last.x, last.y); note("cursor back from %ld,%ld to %ld,%ld", now.x, now.y, last.x, last.y);
    }
};

// A window under the picture is out of its owner's sight, so the one they switch to comes to the screen with their mouse. Windows run as administrator stay: Windows forbids moving them.
class Rescue {
    HWND lost{}; ULONGLONG since = 0; int tries = 0;
    static LONG area(const RECT& r) { return (r.right - r.left) * (r.bottom - r.top); }
    static bool hidden(HWND w, const std::vector<RECT>& seat) {
        const LONG framed = WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX; RECT r, part;
        if (!w || !(GetWindowLongW(w, GWL_STYLE) & framed) || !IsWindowVisible(w) || IsIconic(w) || !GetWindowRect(w, &r) || std::none_of(seat.begin(), seat.end(), [&](auto& s) { return IntersectRect(&part, &r, &s); })) return false;
        struct Seen { RECT window; const std::vector<RECT>& seat; LONG area; } seen{r, seat, 0};
        EnumDisplayMonitors(nullptr, nullptr, [](HMONITOR, HDC, LPRECT at, LPARAM to) -> BOOL { auto s = (Seen*)to; RECT both; if (!within(s->seat, {at->left, at->top}) && IntersectRect(&both, at, &s->window)) s->area += area(both); return TRUE; }, (LPARAM)&seen);
        return seen.area < area(r) / 10;
    }
public:
    void operator()(const std::vector<RECT>& seat) {
        HWND w = GetAncestor(GetForegroundWindow(), GA_ROOT); if (!hidden(w, seat)) { lost = nullptr; return; }
        ULONGLONG now = GetTickCount64(); if (w != lost) { lost = w; since = now; tries = 0; return; }
        // A window that is still being restored goes back to its old place, so it gets time to settle and more than one try.
        POINT mouse; if (tries == 5 || now - since < 150 || !GetCursorPos(&mouse) || within(seat, mouse)) return;
        since = now; tries++; MONITORINFO to{sizeof(to)}; GetMonitorInfoW(MonitorFromPoint(mouse, MONITOR_DEFAULTTONEAREST), &to); const RECT& free = to.rcWork;
        WINDOWPLACEMENT place{sizeof(place)}; GetWindowPlacement(w, &place); bool large = IsZoomed(w); RECT r = place.rcNormalPosition; if (!large) GetWindowRect(w, &r);
        int width = std::min(r.right - r.left, free.right - free.left), height = std::min(r.bottom - r.top, free.bottom - free.top);
        if (large) ShowWindowAsync(w, SW_RESTORE);
        BOOL moved = SetWindowPos(w, nullptr, (free.left + free.right - width) / 2, (free.top + free.bottom - height) / 2, width, height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS); DWORD why = moved ? 0 : GetLastError();
        if (large) ShowWindowAsync(w, SW_MAXIMIZE);
        wchar_t name[64] = L""; GetClassNameW(w, name, 64); note("%ls was under the picture, moved: %lu", name, why);
    }
};

// Topmost windows across the whole desktop (the Snipping Tool's dimming) must not cover the neighbour's game.
class Uncovered {
    static inline HWND seat;
    HWINEVENTHOOK shown = watch(EVENT_OBJECT_SHOW), front = watch(EVENT_SYSTEM_FOREGROUND), order = watch(EVENT_OBJECT_REORDER);
    static HWINEVENTHOOK watch(DWORD event) { return SetWinEventHook(event, event, nullptr, changed, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS); }
    static void CALLBACK changed(HWINEVENTHOOK, DWORD, HWND, LONG, LONG, DWORD, DWORD) { if (HWND over = cover()) { wchar_t name[64] = L""; GetClassNameW(over, name, 64); note("covered by %ls", name); raise(); } }
    static HWND cover() {
        RECT mine, theirs, both; GetWindowRect(seat, &mine);
        for (HWND w = GetWindow(seat, GW_HWNDPREV); w; w = GetWindow(w, GW_HWNDPREV)) {
            DWORD cloaked = 0; DwmGetWindowAttribute(w, DWMWA_CLOAKED, &cloaked, sizeof cloaked);
            if (IsWindowVisible(w) && !cloaked && GetWindowRect(w, &theirs) && IntersectRect(&both, &mine, &theirs)) return w;
        }
        return nullptr;
    }
    static void raise() { SetWindowPos(seat, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
public:
    explicit Uncovered(HWND w) { seat = w; }
    ~Uncovered() { for (auto h : {shown, front, order}) UnhookWinEvent(h); }
};

void show(ULONGLONG end, int screen, const std::vector<std::wstring>& wanted) {
    std::vector<std::wstring> names; for (auto& w : wanted) names.push_back(screenFor(w)); auto name = names[screen].c_str(); std::vector<RECT> seat;
    auto look = [&] { seat.clear(); for (auto& n : names) if (RECT at = monitor(n.c_str()); !IsRectEmpty(&at)) seat.push_back(at); }; look();
    RECT r = monitor(name); ULONGLONG placed = 0; if (IsRectEmpty(&r)) { note("error: no monitor %ls", wanted[screen].c_str()); return; }
    WNDCLASSW wc{}; wc.lpfnWndProc = DefWindowProcW; wc.lpszClassName = L"SeatView"; RegisterClassW(&wc);
    HWND w = CreateWindowExW(WS_EX_TOPMOST | WS_EX_NOACTIVATE, L"SeatView", L"Seat view", WS_POPUP, r.left, r.top, r.right - r.left, r.bottom - r.top, nullptr, nullptr, nullptr, nullptr);
    BOOL stay = TRUE; DwmSetWindowAttribute(w, DWMWA_EXCLUDED_FROM_PEEK, &stay, sizeof stay);
    ShowWindow(w, SW_SHOWNOACTIVATE); Uncovered uncovered(w);
    AnySeat owner; auto ready = signal(Ready, screen, owner), renewed = signal(Renewed, screen, owner); HANDLE wait[] = {renewed.get(), ready.get()}; Meter meter{"shown"}; Herd herd; Rescue rescue; auto guard = [&] { if (screen == 0) { herd(seat); rescue(seat); } };
    while (GetTickCount64() < end) try {
        com_ptr<ID3D11Device> dev; com_ptr<ID3D11Texture2D> shared;
        auto attach = [&](com_ptr<IDXGIAdapter1> const& a) {
            auto d = deviceOn(a); if (FAILED(d.as<ID3D11Device1>()->OpenSharedResourceByName(numbered(Frame, screen).c_str(), Access, IID_PPV_ARGS(shared.put())))) return false;
            dev = d; describe("view", a); return true;
        };
        while (!eachAdapter(attach) && GetTickCount64() < end) { pump(); guard(); Sleep(100); }
        if (!shared) return;
        auto key = shared.as<IDXGIKeyedMutex>(); com_ptr<ID3D11DeviceContext> ctx; dev->GetImmediateContext(ctx.put());
        D3D11_TEXTURE2D_DESC td{}; shared->GetDesc(&td); note("showing %ux%u at %ld,%ld", td.Width, td.Height, r.left, r.top);

        com_ptr<IDXGIAdapter> ad; dev.as<IDXGIDevice>()->GetAdapter(ad.put()); com_ptr<IDXGIFactory2> f; winrt::check_hresult(ad->GetParent(IID_PPV_ARGS(f.put())));
        DXGI_SWAP_CHAIN_DESC1 d{}; d.Width = td.Width; d.Height = td.Height; d.Format = td.Format; d.SampleDesc.Count = 1; d.BufferCount = 3; d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        com_ptr<IDXGISwapChain1> sc; winrt::check_hresult(f->CreateSwapChainForHwnd(dev.get(), w, &d, nullptr, nullptr, sc.put()));
        dev.as<IDXGIDevice1>()->SetMaximumFrameLatency(1);
        SetEvent(ready.get());
        while (GetTickCount64() < end) {
            DWORD what = MsgWaitForMultipleObjects(2, wait, FALSE, 50, QS_ALLINPUT); pump(); guard(); meter.tick();
            if (GetTickCount64() - placed > 1000) {
                placed = GetTickCount64(); look(); RECT now = monitor(name);
                if (!IsRectEmpty(&now) && !EqualRect(&now, &r)) { r = now; SetWindowPos(w, HWND_TOPMOST, r.left, r.top, r.right - r.left, r.bottom - r.top, SWP_NOACTIVATE); note("monitor moved to %ld,%ld", r.left, r.top); }
            }
            if (what == WAIT_OBJECT_0) break;
            if (what != WAIT_OBJECT_0 + 1) continue;
            HRESULT got = key->AcquireSync(0, 8);
            if (got == WAIT_TIMEOUT) { meter.skipped++; continue; }
            if (got != S_OK) break;
            com_ptr<ID3D11Texture2D> bb; winrt::check_hresult(sc->GetBuffer(0, IID_PPV_ARGS(bb.put())));
            ctx->CopyResource(bb.get(), shared.get()); key->ReleaseSync(0);
            winrt::check_hresult(sc->Present(0, 0)); meter.moved++;
        }
        ctx->ClearState(); ctx->Flush();
    } catch (winrt::hresult_error const& e) { note("view lost %08lx, starting over", (long)e.code()); Sleep(200); }
}

int wmain(int argc, wchar_t** argv) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); timeBeginPeriod(1); SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
    if (argc < 4 || !(logfile = _wfsopen(argv[2], L"w", _SH_DENYWR))) return 2;
    ULONGLONG end = GetTickCount64() + _wtoi(argv[3]) * 1000ull;
    std::wstring what = argv[1]; auto where = argc > 4 ? argv[4] : L""; int screen = _wtoi(where); std::vector<Screen> screens; std::vector<std::wstring> names;
    try {
        if (what == L"send") { for (int i = 5; i + 4 < argc; i += 5) screens.push_back({_wtoi(argv[i]), _wtoi(argv[i + 1]), _wtoi(argv[i + 2]), _wtoi(argv[i + 3]), _wtoi(argv[i + 4])}); if (screen >= (int)screens.size()) return 2; pull(screens); send(end, screen, screens); }
        else if (what == L"show") { for (int i = 5; i < argc; i++) names.push_back(argv[i]); if (screen >= (int)names.size()) return 2; show(end, screen, names); }
        else if (what == L"apart") { for (int i = 4; i < argc; i++) names.push_back(argv[i]); return names.empty() ? 2 : setApart(names); }
        else if (what == L"hear") hear(end, where); else if (what == L"speak") { for (int i = 4; i < argc; i++) names.push_back(argv[i]); speak(end, names); } else if (what == L"back") putBack(); else return 2;
    }
    catch (winrt::hresult_error const& e) { note("error %08lx %ls", (long)e.code(), e.message().c_str()); return 1; }
    note("finished"); return 0;
}
