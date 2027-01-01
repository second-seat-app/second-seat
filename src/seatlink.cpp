#include <freerdp/freerdp.h>
#include <freerdp/client.h>
#include <freerdp/client/cmdline.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/channels/rdpgfx.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/event.h>
#include <freerdp/input.h>
#include <share.h>
#include <mmsystem.h>
#include <mutex>
#include <string>
#include "seatmic.h"

static FILE* journal; static rdpContext* link; static std::mutex sending; static volatile LONG live; static LONGLONG slowest; static std::string tune; static HANDLE over;

template <class... A> static void note(const char* f, A... a) { SYSTEMTIME t; GetLocalTime(&t); fprintf(journal, "%02u:%02u:%02u.%03u ", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds); fprintf(journal, f, a...); fputc('\n', journal); fflush(journal); }

static long long clock_us() { LARGE_INTEGER c, f; QueryPerformanceCounter(&c); QueryPerformanceFrequency(&f); return c.QuadPart * 1000000 / f.QuadPart; }

static int knob(const char* name, int otherwise) { auto at = tune.find(std::string(name) + "="); return at == std::string::npos ? otherwise : atoi(tune.c_str() + at + strlen(name) + 1); }

static std::string utf8(const wchar_t* w) { int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr); std::string s(n, 0); WideCharToMultiByte(CP_UTF8, 0, w, -1, s.data(), n, nullptr, nullptr); s.resize(n - 1); return s; }

static UINT mute(RdpgfxClientContext*, BOOL*, BOOL* acknowledge) { *acknowledge = knob("ack", 1); return CHANNEL_RC_OK; }

static void opened(void*, const ChannelConnectedEventArgs* e) {
    note("channel %s", e->name); if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME)) return;
    auto pictures = (RdpgfxClientContext*)e->pInterface; if (knob("see", 0)) gdi_graphics_pipeline_init(link->gdi, pictures); else pictures->OnOpen = mute;
}

static DWORD WINAPI ledger(void*) {
    UINT64 in = 0, out = 0;
    while (WaitForSingleObject(over, 1000) == WAIT_TIMEOUT) { UINT64 i, o; freerdp_get_stats(link->rdp, &i, &o, nullptr, nullptr); auto worst = InterlockedExchange64(&slowest, 0); note("in %llu KB out %llu KB, slowest send %lld us", (i - in) / 1024, (o - out) / 1024, worst); in = i; out = o; }
    return 0;
}

struct Timed { std::lock_guard<std::mutex> one{sending}; long long began = clock_us(); ~Timed() { auto took = clock_us() - began; if (took > slowest) slowest = took; } };

typedef void(__stdcall* Lights)(int flags); static Lights lights;

static BOOL ready(freerdp* i) {
    if (!gdi_init(i, PIXEL_FORMAT_BGRX32)) return FALSE;
    auto c = i->context; freerdp_settings_set_bool(c->settings, FreeRDP_DeactivateClientDecoding, !knob("see", 0));
    c->update->DesktopResize = [](rdpContext* c) -> BOOL { return gdi_resize(c->gdi, freerdp_settings_get_uint32(c->settings, FreeRDP_DesktopWidth), freerdp_settings_get_uint32(c->settings, FreeRDP_DesktopHeight)); };
    c->update->SetKeyboardIndicators = [](rdpContext*, UINT16 flags) -> BOOL { note("lights %x", flags); if (lights) lights(flags); return TRUE; };
    note("connected, relative mouse %d", freerdp_settings_get_bool(c->settings, FreeRDP_HasRelativeMouseEvent)); return TRUE;
}

#define API extern "C" __declspec(dllexport)

API int LinkOpen(const wchar_t* log, const wchar_t* user, const wchar_t* password, int width, int height, int scale, const wchar_t* sound, const wchar_t* mic, const wchar_t* tuning) {
    tune = utf8(tuning); if (knob("log", 0)) SetEnvironmentVariableW(L"WLOG_FILTER", L"com.freerdp.channels.rdpsnd.client:DEBUG");
    if (!journal) journal = _wfsopen(log, L"w", _SH_DENYWR); std::wstring folder = log; folder.resize(folder.find_last_of(L'\\'));
    SetEnvironmentVariableW(L"WLOG_APPENDER", L"FILE"); SetEnvironmentVariableW(L"WLOG_LEVEL", L"WARN"); SetEnvironmentVariableW(L"WLOG_FILEAPPENDER_OUTPUT_FILE_PATH", folder.c_str()); SetEnvironmentVariableW(L"WLOG_FILEAPPENDER_OUTPUT_FILE_NAME", L"freerdp.log");
    RDP_CLIENT_ENTRY_POINTS e{}; e.Version = RDP_CLIENT_INTERFACE_VERSION; e.Size = sizeof(RDP_CLIENT_ENTRY_POINTS_V1); e.ContextSize = sizeof(rdpClientContext);
    e.ClientNew = [](freerdp* i, rdpContext*) -> BOOL { i->PreConnect = [](freerdp*) -> BOOL { return TRUE; }; i->PostConnect = ready; i->PostDisconnect = [](freerdp* i) { gdi_free(i); }; i->VerifyCertificateEx = [](freerdp*, const char*, UINT16, const char*, const char*, const char*, const char*, DWORD) -> DWORD { return 2; }; return TRUE; };
    e.ClientFree = [](freerdp*, rdpContext*) {}; if (link) freerdp_client_context_free(link); link = freerdp_client_context_new(&e); auto s = link->settings; PubSub_SubscribeChannelConnected(link->pubSub, opened); char pc[64]; DWORD n = sizeof(pc); GetComputerNameA(pc, &n);
    auto text = [&](FreeRDP_Settings_Keys_String k, const std::string& v) { freerdp_settings_set_string(s, k, v.c_str()); }; auto flag = [&](FreeRDP_Settings_Keys_Bool k, bool v) { freerdp_settings_set_bool(s, k, v); }; auto number = [&](FreeRDP_Settings_Keys_UInt32 k, UINT32 v) { freerdp_settings_set_uint32(s, k, v); };

    text(FreeRDP_ServerHostname, "localhost"); text(FreeRDP_ClientAddress, "0.0.0.0"); text(FreeRDP_AuthenticationServiceClass, "vs-debug"); text(FreeRDP_AuthenticationPackageList, "ntlm");
    flag(FreeRDP_ConnectChildSession, true); flag(FreeRDP_VmConnectMode, true); flag(FreeRDP_NegotiateSecurityLayer, false); flag(FreeRDP_NlaSecurity, true); number(FreeRDP_AuthenticationLevel, 0);
    flag(FreeRDP_ExtSecurity, false); // a child session never sends the Early User Authorization result, and the logon hangs
    text(FreeRDP_Domain, pc); text(FreeRDP_Username, utf8(user)); text(FreeRDP_Password, utf8(password)); flag(FreeRDP_AutoLogonEnabled, true);

    freerdp_set_connection_type(s, CONNECTION_TYPE_LAN); freerdp_performance_flags_make(s); flag(FreeRDP_NetworkAutoDetect, true); number(FreeRDP_ColorDepth, knob("depth", 32)); flag(FreeRDP_SupportGraphicsPipeline, knob("gfx", 1));
    if (knob("thin", 1)) { flag(FreeRDP_GfxThinClient, true); const UINT32 only_versions_8 = ~3u; number(FreeRDP_GfxCapsFilter, only_versions_8); } // otherwise TermService uses the Progressive encoder and crashes in it
    number(FreeRDP_DesktopWidth, width); number(FreeRDP_DesktopHeight, height); number(FreeRDP_DesktopScaleFactor, scale); number(FreeRDP_DeviceScaleFactor, 100);
    flag(FreeRDP_FastPathInput, true); flag(FreeRDP_HasRelativeMouseEvent, true); flag(FreeRDP_UnicodeInput, true); flag(FreeRDP_RedirectClipboard, false);
    std::string target = "dev:" + utf8(sound), delay = "latency:" + std::to_string(knob("latency", 100)); bool own = knob("ear", 1); const char* player[] = {"rdpsnd", own ? "sys:fake" : "sys:winmm", target.c_str(), delay.c_str()}; if (own || waveOutGetNumDevs()) { flag(FreeRDP_AudioPlayback, true); freerdp_client_add_static_channel(s, 4, player); freerdp_client_add_dynamic_channel(s, 4, player); }

    if (*mic) { offerMicrophone(mic, [](const std::string& what) { note("%s", what.c_str()); }); const char* source[] = {"audin", "sys:seat"}; flag(FreeRDP_AudioCapture, true); freerdp_client_add_dynamic_channel(s, 2, source); }

    note("connecting as %s\\%s, tune: %s", pc, utf8(user).c_str(), tune.c_str()); if (!freerdp_connect(link->instance)) { note("FAILED %08x %s", freerdp_get_last_error(link), freerdp_get_last_error_string(freerdp_get_last_error(link))); return (int)freerdp_get_last_error(link); }
    InterlockedExchange(&live, 1); over = CreateEventW(nullptr, TRUE, FALSE, nullptr); if (knob("log", 0)) CreateThread(nullptr, 0, ledger, nullptr, 0, nullptr); return 0;
}

API void LinkType(const wchar_t* text) { for (; *text; text++) for (UINT16 way : {0, KBD_FLAGS_RELEASE}) { std::lock_guard<std::mutex> one(sending); freerdp_input_send_unicode_keyboard_event(link->input, way, *text); } }

API int LinkSee(const wchar_t* path) {
    auto g = link->gdi; if (!live || !knob("see", 0) || !g || !g->primary_buffer) return 0;
    BITMAPINFOHEADER about{sizeof(about), g->width, -g->height, 1, 32, BI_RGB, g->stride * (DWORD)g->height}; BITMAPFILEHEADER head{0x4d42, (DWORD)(sizeof(head) + sizeof(about) + about.biSizeImage), 0, 0, sizeof(head) + sizeof(about)};
    FILE* f = _wfopen(path, L"wb"); if (!f) return 0;
    fwrite(&head, sizeof(head), 1, f); fwrite(&about, sizeof(about), 1, f); fwrite(g->primary_buffer, about.biSizeImage, 1, f); fclose(f); return 1;
}

API void LinkRun() {
    HANDLE h[64];
    while (!freerdp_shall_disconnect_context(link)) { DWORD n = freerdp_get_event_handles(link, h, 64); if (!n || WaitForMultipleObjects(n, h, FALSE, 1000) == WAIT_FAILED || !freerdp_check_event_handles(link)) break; }
    InterlockedExchange(&live, 0); SetEvent(over); note("over %08x %s", freerdp_get_last_error(link), freerdp_get_last_error_string(freerdp_get_last_error(link)));
}

API void LinkLights(Lights tell) { lights = tell; }
API int LinkLocks(int flags) { if (!live) return 0; Timed t; return freerdp_input_send_synchronize_event(link->input, (UINT32)flags); }
API int LinkMouse(int flags, int x, int y) { if (!live) return 0; Timed t; return freerdp_input_send_rel_mouse_event(link->input, (UINT16)flags, (INT16)x, (INT16)y); }
API int LinkWheel(int flags) { if (!live) return 0; Timed t; return freerdp_input_send_mouse_event(link->input, (UINT16)flags, 0, 0); }
API int LinkKey(int scan, int down, int repeat) { if (!live) return 0; Timed t; return freerdp_input_send_keyboard_event_ex(link->input, down != 0, repeat != 0, (UINT32)scan); }
