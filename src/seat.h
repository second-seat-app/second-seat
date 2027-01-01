#pragma once
#define NOMINMAX
#include <windows.h>
#include <share.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <algorithm>
#include <cstdio>
#include <mutex>
#include <shlwapi.h>
#include <string>
#include <vector>
using winrt::com_ptr;
namespace cap = winrt::Windows::Graphics::Capture;
namespace d3 = winrt::Windows::Graphics::DirectX::Direct3D11;


inline FILE* logfile;

template <class... A> void note(const char* fmt, A... a) {
    static std::mutex one; std::lock_guard<std::mutex> in(one); SYSTEMTIME t; GetLocalTime(&t);
    fprintf(logfile, "%02u:%02u:%02u.%03u ", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds);
    fprintf(logfile, fmt, a...); fputc('\n', logfile); fflush(logfile);
}

inline UINT32 ticks() {
    LARGE_INTEGER f, c; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&c);
    return (UINT32)(c.QuadPart / (f.QuadPart / 10000));
}

inline com_ptr<ID3D11Device> device(UINT vendor) {
    com_ptr<IDXGIFactory1> f; winrt::check_hresult(CreateDXGIFactory1(IID_PPV_ARGS(f.put())));
    com_ptr<IDXGIAdapter1> pick, a;
    for (UINT i = 0; f->EnumAdapters1(i, a.put()) == S_OK; i++, a = nullptr) {
        DXGI_ADAPTER_DESC1 d{}; a->GetDesc1(&d); note("adapter %u: %ls", i, d.Description);
        if (!pick || d.VendorId == vendor) pick = a;
    }
    com_ptr<ID3D11Device> dev;
    winrt::check_hresult(D3D11CreateDevice(pick.get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, dev.put(), nullptr, nullptr));
    DXGI_ADAPTER_DESC1 d{}; pick->GetDesc1(&d); note("using %ls", d.Description);
    return dev;
}

struct Screen { int width, height, x, y, scale; };
void pull(std::vector<Screen>& all);
void keepScreens(const std::vector<Screen>& wanted, ULONGLONG end);
void hear(ULONGLONG end, const wchar_t* from);
void speak(ULONGLONG end, const std::vector<std::wstring>& to);

inline void pump() { for (MSG m; PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE);) DispatchMessageW(&m); }

