#pragma once
#include <audioclient.h>
#include <mmdeviceapi.h>
#include <atomic>
#include <memory>
#include <vector>

namespace pane_record {
using namespace winrt;
constexpr int audioRate = 48000;

inline auto audioDevices() {
    return create_instance<IMMDeviceEnumerator>(__uuidof(MMDeviceEnumerator));
}
inline com_ptr<IMMDevice> defaultDevice(IMMDeviceEnumerator* devices, EDataFlow flow) {
    com_ptr<IMMDevice> device;
    check_hresult(devices->GetDefaultAudioEndpoint(flow, eConsole, device.put()));
    return device;
}
inline auto deviceId(IMMDevice* device) {
    LPWSTR id = nullptr;
    check_hresult(device->GetId(&id));
    return std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)>(id, CoTaskMemFree);
}

// 回调只标记失效。停止、注销和释放采集接口都留在创建它们的线程上。
struct EndpointWatch : implements<EndpointWatch, IMMNotificationClient> {
    EDataFlow flow;
    std::wstring id;
    std::atomic<bool> lost{false};
    EndpointWatch(EDataFlow flow, LPCWSTR id) : flow(flow), id(id) {}
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow changed, ERole role, LPCWSTR next) noexcept override {
        if (changed == flow && role == eConsole && (!next || id != next)) lost = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR device, DWORD state) noexcept override {
        if (state != DEVICE_STATE_ACTIVE && device && device == id) lost = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR device) noexcept override {
        return OnDeviceStateChanged(device, DEVICE_STATE_NOTPRESENT);
    }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) noexcept override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) noexcept override { return S_OK; }
};

// 保存最近一秒，以 QPC 对应的绝对采样帧为下标。缺包、静默和未启动的部分均为零。
struct AudioInput {
    com_ptr<IMMDeviceEnumerator> devices = audioDevices();
    com_ptr<EndpointWatch> watch;
    com_ptr<IAudioClient> client;
    com_ptr<IAudioCaptureClient> capture;
    std::vector<short> samples = std::vector<short>(audioRate * 2);
    int64_t end = 0;
    bool registered = false;

    void open(EDataFlow flow) {
        auto device = defaultDevice(devices.get(), flow);
        watch = make_self<EndpointWatch>(flow, deviceId(device.get()).get());
        check_hresult(devices->RegisterEndpointNotificationCallback(watch.get()));
        registered = true;
        if (watch->id != deviceId(defaultDevice(devices.get(), flow).get()).get())
            throw_hresult(AUDCLNT_E_DEVICE_INVALIDATED);
        check_hresult(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, client.put_void()));
        WAVEFORMATEX format{WAVE_FORMAT_PCM, 2, audioRate, audioRate * 4, 4, 16, 0};
        DWORD flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        if (flow == eRender) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;
        check_hresult(client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 10000000, 0, &format, nullptr));
        check_hresult(client->GetService(IID_PPV_ARGS(capture.put())));
        check_hresult(client->Start());
    }
    ~AudioInput() {
        if (client) client->Stop();
        if (registered) devices->UnregisterEndpointNotificationCallback(watch.get());
    }
    void store(int64_t start, UINT32 count, const short* data) {
        while (count) {
            int pos = int(start % audioRate);
            UINT32 part = std::min(count, UINT32(audioRate - pos));
            auto dest = samples.data() + pos * 2;
            if (data) { std::copy_n(data, part * 2, dest); data += part * 2; }
            else std::fill_n(dest, part * 2, short{});
            start += part;
            count -= part;
        }
    }
    HRESULT collect() {
        if (watch->lost) return AUDCLNT_E_DEVICE_INVALIDATED;
        for (;;) {
            BYTE* data;
            DWORD flags;
            UINT32 count;
            UINT64 qpc;
            HRESULT hr = capture->GetBuffer(&data, &count, &flags, nullptr, &qpc);
            if (hr == AUDCLNT_S_BUFFER_EMPTY) return S_OK;
            if (FAILED(hr)) return hr;
            int64_t start = int64_t(qpc / 10000000 * audioRate + qpc % 10000000 * audioRate / 10000000);
            // 无可靠时间戳时只延续连续的包；首次或已断流时保留静音。
            bool badTime = (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0;
            if (!badTime || (end && !(flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY))) {
                if (badTime || (end && std::abs(start - end) <= 2)) start = end;
                auto gap = std::clamp<int64_t>(start - end, 0, audioRate);
                store(start - gap, UINT32(gap), nullptr);
                store(start, count, flags & AUDCLNT_BUFFERFLAGS_SILENT ? nullptr : reinterpret_cast<short*>(data));
                end = start + count;
            }
            hr = capture->ReleaseBuffer(count);
            if (FAILED(hr)) return hr;
        }
    }
    void mix(int* sum, int64_t start, int count) const {
        auto first = std::max(start, end - audioRate);
        auto last = std::min(start + count, end);
        while (first < last) {
            int pos = int(first % audioRate);
            int part = int(std::min<int64_t>(last - first, audioRate - pos));
            auto dest = sum + (first - start) * 2;
            for (int i = 0; i < part * 2; ++i) dest[i] += samples[pos * 2 + i];
            first += part;
        }
    }
};
}

extern "C" __declspec(dllexport) int PaneRecordAudioSupport() noexcept {
    int flags = 0;
    try {
        auto devices = pane_record::audioDevices();
        winrt::com_ptr<IMMDevice> playback;
        if (SUCCEEDED(devices->GetDefaultAudioEndpoint(eRender, eConsole, playback.put()))) flags |= 4;
        winrt::com_ptr<IMMDeviceCollection> inputs;
        UINT count = 0;
        if (SUCCEEDED(devices->EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, inputs.put())) &&
            SUCCEEDED(inputs->GetCount(&count)) && count != 0) flags |= 8;
    } catch (...) {}
    return flags;
}
extern "C" __declspec(dllexport) HRESULT PaneRecordAudioOpen(bool microphone, pane_record::AudioInput** result) noexcept {
    try {
        auto input = std::make_unique<pane_record::AudioInput>();
        input->open(microphone ? eCapture : eRender);
        *result = input.release();
        return S_OK;
    } catch (...) { return winrt::to_hresult(); }
}
extern "C" __declspec(dllexport) HRESULT PaneRecordAudioCollect(pane_record::AudioInput* input) noexcept {
    return input->collect();
}
extern "C" __declspec(dllexport) void PaneRecordAudioMix(pane_record::AudioInput* input, int* sum, int64_t start, int count) noexcept {
    input->mix(sum, start, count);
}
extern "C" __declspec(dllexport) void PaneRecordAudioClose(pane_record::AudioInput* input) noexcept { delete input; }
