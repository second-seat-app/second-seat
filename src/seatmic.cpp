#include <freerdp/addin.h>
#include <freerdp/client/audin.h>
#include <freerdp/client/channels.h>
#include <winrt/base.h>
#include <audioclient.h>
#include <avrt.h>
#include <initguid.h>
#include <mmdeviceapi.h>
#include <functiondiscoverykeys_devpkey.h>
#include <shlwapi.h>
#include <thread>
#include <vector>
#include "seatmic.h"
using winrt::com_ptr;

static std::wstring wanted; static void (*say)(const std::string&);

static com_ptr<IMMDevice> microphone() {
    auto all = winrt::create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator)); com_ptr<IMMDeviceCollection> some; com_ptr<IMMDevice> found; UINT n = 0;
    winrt::check_hresult(all->EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, some.put())); some->GetCount(&n);
    for (UINT i = 0; i < n && !found; i++) {
        com_ptr<IMMDevice> d; com_ptr<IPropertyStore> about; PROPVARIANT name; PropVariantInit(&name); some->Item(i, d.put()); LPWSTR id = nullptr; d->GetId(&id); const bool exact = id && wanted == id; CoTaskMemFree(id); if (exact) return d;
        if (SUCCEEDED(d->OpenPropertyStore(STGM_READ, about.put())) && SUCCEEDED(about->GetValue(PKEY_Device_FriendlyName, &name)) && name.vt == VT_LPWSTR && StrStrIW(name.pwszVal, wanted.c_str())) found = d;
        PropVariantClear(&name);
    }
    return found;
}

struct Source {
    IAudinDevice face{}; WAVEFORMATEX shape{}; UINT32 piece = 0; AudinReceive give = nullptr; void* to = nullptr;
    winrt::handle stop{CreateEventW(nullptr, TRUE, FALSE, nullptr)}; std::thread work; bool missed = false;

    bool stopped(DWORD wait) { return WaitForSingleObject(stop.get(), wait) == WAIT_OBJECT_0; }

    void send(std::vector<BYTE>& sound) {
        AUDIO_FORMAT f{}; f.wFormatTag = shape.wFormatTag; f.nChannels = shape.nChannels; f.nSamplesPerSec = shape.nSamplesPerSec; f.nAvgBytesPerSec = shape.nAvgBytesPerSec; f.nBlockAlign = shape.nBlockAlign; f.wBitsPerSample = shape.wBitsPerSample;
        const size_t size = (size_t)piece * shape.nBlockAlign; size_t at = 0;
        for (; at + size <= sound.size(); at += size) give(&f, sound.data() + at, size, to);
        sound.erase(sound.begin(), sound.begin() + at);
    }

    void listen() {
        auto device = microphone(); if (!device) { if (!missed) say("the microphone is not plugged in"); missed = true; stopped(1000); return; } missed = false;
        com_ptr<IAudioClient> client; winrt::handle beat{CreateEventW(nullptr, FALSE, FALSE, nullptr)}; winrt::check_hresult(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, client.put_void()));
        winrt::check_hresult(client->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY | AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 0, 0, &shape, nullptr));
        winrt::check_hresult(client->SetEventHandle(beat.get())); auto ear = winrt::capture<IAudioCaptureClient>(client, &IAudioClient::GetService); winrt::check_hresult(client->Start()); say("microphone on");
        std::vector<BYTE> sound; HANDLE wait[] = {stop.get(), beat.get()};
        while (WaitForMultipleObjects(2, wait, FALSE, 1000) != WAIT_OBJECT_0) {
            UINT32 n; BYTE* data; DWORD flags;
            while (winrt::check_hresult(ear->GetNextPacketSize(&n)), n) {
                winrt::check_hresult(ear->GetBuffer(&data, &n, &flags, nullptr, nullptr)); size_t was = sound.size(), size = (size_t)n * shape.nBlockAlign;
                sound.resize(was + size); if (!(flags & AUDCLNT_BUFFERFLAGS_SILENT)) memcpy(sound.data() + was, data, size); winrt::check_hresult(ear->ReleaseBuffer(n));
            }
            send(sound);
        }
    }

    void run() {
        winrt::init_apartment(); DWORD n = 0; HANDLE task = AvSetMmThreadCharacteristicsW(L"Pro Audio", &n);
        while (!stopped(0)) try { listen(); } catch (winrt::hresult_error const& e) { char code[40]; sprintf_s(code, "microphone lost %08lx", (long)e.code()); say(code); stopped(500); }
        if (task) AvRevertMmThreadCharacteristics(task); winrt::uninit_apartment(); say("microphone off");
    }
};

static Source* of(IAudinDevice* d) { return CONTAINING_RECORD(d, Source, face); }

static UINT VCAPITYPE enter(PFREERDP_AUDIN_DEVICE_ENTRY_POINTS in) {
    auto m = new Source;
    m->face.FormatSupported = [](IAudinDevice*, const AUDIO_FORMAT* f) -> BOOL { return f->wFormatTag == WAVE_FORMAT_PCM && f->wBitsPerSample == 16; };
    m->face.SetFormat = [](IAudinDevice* d, const AUDIO_FORMAT* f, UINT32 frames) -> UINT {
        of(d)->shape = {WAVE_FORMAT_PCM, f->nChannels, f->nSamplesPerSec, f->nSamplesPerSec * f->nChannels * 2, (WORD)(f->nChannels * 2), 16, 0}; of(d)->piece = frames;
        say("microphone format: " + std::to_string(f->nSamplesPerSec) + " Hz, " + std::to_string(f->nChannels) + " channels, " + std::to_string(frames) + " samples in a packet"); return CHANNEL_RC_OK;
    };
    m->face.Open = [](IAudinDevice* d, AudinReceive give, void* to) -> UINT { auto m = of(d); m->give = give; m->to = to; ResetEvent(m->stop.get()); m->work = std::thread([m] { m->run(); }); return CHANNEL_RC_OK; };
    m->face.Close = [](IAudinDevice* d) -> UINT { SetEvent(of(d)->stop.get()); if (of(d)->work.joinable()) of(d)->work.join(); return CHANNEL_RC_OK; };
    m->face.Free = [](IAudinDevice* d) -> UINT { delete of(d); return CHANNEL_RC_OK; };
    return in->pRegisterAudinDevice(in->plugin, &m->face);
}

void offerMicrophone(const std::wstring& name, void (*tell)(const std::string&)) {
    wanted = name; say = tell;
    (void)freerdp_register_addin_provider([](LPCSTR channel, LPCSTR source, LPCSTR type, DWORD flags) -> PVIRTUALCHANNELENTRY {
        return channel && source && !strcmp(channel, AUDIN_CHANNEL_NAME) && !strcmp(source, "seat") ? (PVIRTUALCHANNELENTRY)(void*)enter : freerdp_channels_load_static_addin_entry(channel, source, type, flags);
    }, 0);
}
