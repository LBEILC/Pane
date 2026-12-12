#define NOMINMAX
#include "../../src/Pane.Native/ProcessErrorMode.h"
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <winrt/base.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <filesystem>
#include <stdexcept>
#include <vector>
#include "../../src/Pane.Native/ScreenshotRecordAudio.h"

using namespace winrt;
namespace fs = std::filesystem;
static int checks;
static void check(bool condition, const char* name) {
    if (!condition) throw std::runtime_error(name);
    ++checks;
}
static void deviceChanges() {
    auto render = make_self<pane_record::EndpointWatch>(eRender, L"render-a");
    render->OnDefaultDeviceChanged(eCapture, eConsole, L"mic-b");
    render->OnDefaultDeviceChanged(eRender, eCommunications, L"render-b");
    render->OnDeviceRemoved(L"render-b");
    check(!render->lost, "unrelated endpoint changes ignored");
    render->OnDefaultDeviceChanged(eRender, eConsole, L"render-b");
    render->OnDefaultDeviceChanged(eRender, eConsole, L"render-a");
    check(render->lost, "default switch remains latched");
    auto mic = make_self<pane_record::EndpointWatch>(eCapture, L"mic-a");
    mic->OnDeviceRemoved(L"mic-a");
    check(mic->lost, "selected microphone removed");
}
static auto reader(const fs::path& path) {
    com_ptr<IMFSourceReader> r;
    check_hresult(MFCreateSourceReaderFromURL(path.c_str(), nullptr, r.put()));
    return r;
}
static void decodeAs(IMFSourceReader* r, DWORD stream, GUID major, GUID subtype) {
    check_hresult(r->SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, FALSE));
    check_hresult(r->SetStreamSelection(stream, TRUE));
    com_ptr<IMFMediaType> t;
    check_hresult(MFCreateMediaType(t.put()));
    check_hresult(t->SetGUID(MF_MT_MAJOR_TYPE, major));
    check_hresult(t->SetGUID(MF_MT_SUBTYPE, subtype));
    check_hresult(r->SetCurrentMediaType(stream, nullptr, t.get()));
}
// 每条流独立读到末尾，比较实际样本时间，避免容器总时长掩盖较短的流。
template<class F>
double readSamples(IMFSourceReader* r, DWORD stream, F consume) {
    LONGLONG end = 0;
    for (;;) {
        DWORD flags;
        LONGLONG stamp;
        com_ptr<IMFSample> sample;
        check_hresult(r->ReadSample(stream, 0, nullptr, &flags, &stamp, sample.put()));
        if (sample) {
            LONGLONG duration;
            check_hresult(sample->GetSampleDuration(&duration));
            end = std::max(end, stamp + duration);
            com_ptr<IMFMediaBuffer> buffer;
            check_hresult(sample->ConvertToContiguousBuffer(buffer.put()));
            BYTE* data;
            DWORD length;
            check_hresult(buffer->Lock(&data, nullptr, &length));
            consume(stamp / 1e7, data, length);
            check_hresult(buffer->Unlock());
        }
        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) return end / 1e7;
    }
}

// 在 20 ms 窗中测指定频率的正交分量，两种测试音都恰好包含整数个周期。
static double amplitude(const std::vector<short>& mono, size_t base, double hz) {
    double sine = 0, cosine = 0;
    for (int i = 0; i < 960; ++i) {
        double phase = i * hz * 6.283185307179586 / 48000;
        sine += mono[base+i] * std::sin(phase);
        cosine += mono[base+i] * std::cos(phase);
    }
    return std::hypot(sine, cosine) / 480;
}
static void inspect(const fs::path& folder, const wchar_t* name, bool marker, bool silent) {
    fs::path path = folder / name;
    auto video = reader(path);
    decodeAs(video.get(), MF_SOURCE_READER_FIRST_VIDEO_STREAM, MFMediaType_Video, MFVideoFormat_NV12);
    double light = -1;
    auto videoEnd = readSamples(video.get(), MF_SOURCE_READER_FIRST_VIDEO_STREAM, [&](double t, BYTE* p, DWORD size) {
        if (size && p[0] > 160 && light < 0) light = t;
    });
    auto audio = reader(path);
    com_ptr<IMFMediaType> type;
    check_hresult(audio->GetNativeMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, type.put()));
    GUID codec;
    check_hresult(type->GetGUID(MF_MT_SUBTYPE, &codec));
    check(codec == MFAudioFormat_AAC && MFGetAttributeUINT32(type.get(), MF_MT_AUDIO_SAMPLES_PER_SECOND, 0) == 48000
        && MFGetAttributeUINT32(type.get(), MF_MT_AUDIO_NUM_CHANNELS, 0) == 2, "AAC 48k stereo");
    auto bitrate = 8 * MFGetAttributeUINT32(type.get(), MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 0);
    std::wprintf(L"%ls reported AAC bitrate %u\n", name, bitrate);
    decodeAs(audio.get(), MF_SOURCE_READER_FIRST_AUDIO_STREAM, MFMediaType_Audio, MFAudioFormat_PCM);
    std::vector<short> mono;
    double first = 0, expected = 0, largestGap = 0;
    auto audioEnd = readSamples(audio.get(), MF_SOURCE_READER_FIRST_AUDIO_STREAM, [&](double t, BYTE* p, DWORD size) {
        if (mono.empty()) first = t;
        else largestGap = std::max(largestGap, std::abs(t - expected));
        auto pcm = reinterpret_cast<const short*>(p);
        for (DWORD i = 0; i < size / 4; ++i) mono.push_back(pcm[i*2]);
        expected = t + size / 192000.0;
    });
    std::wprintf(L"%ls audio %.4f video %.4f first %.4f largest-gap %.4f\n", name, audioEnd, videoEnd, first, largestGap);
    check(!mono.empty() && std::abs(first) < .1 && largestGap < .025, "continuous decoded samples");
    check(videoEnd > 1 && std::abs(audioEnd-videoEnd) < .1, "audio and video end within 100 ms");
    if (silent) {
        check(std::all_of(mono.begin(), mono.end(), [](int s) { return std::abs(s) <= 2; }), "silence");
        return;
    }
    double onset = -1, peak1000 = 0, peak600 = 0;
    unsigned toneWindows = 0;
    for (size_t i = 0; i+960 <= mono.size(); i += 960) {
        double a = amplitude(mono, i, 1000), b = amplitude(mono, i, 600);
        peak1000 = std::max(peak1000, a); peak600 = std::max(peak600, b);
        if (a > 8 && a > 5*amplitude(mono, i, 1300)) ++toneWindows;
        if (marker && a > 500 && b > 500 && onset < 0) onset = first + i / 48000.;
    }
    std::wprintf(L"1k peak %.1f, 600 peak %.1f, tone %.2fs, audio marker %.4f, video marker %.4f\n",
        peak1000, peak600, toneWindows*.02, onset, light);
    if (marker) {
        check(peak1000 > 1000 && peak600 > 1000 && toneWindows >= 35, "both sources survive mixing");
        check(videoEnd < 2.3 && light > .65 && light < 1.25, "one second pause removed");
        check(onset > 0 && std::abs(light-onset) < .1, "audio and video marker within 100 ms");
    } else check(toneWindows >= 75, "loopback contains at least 1.5 seconds at 1 kHz");
}
int wmain(int argc, wchar_t** argv) {
    pane::diagnostics::Initialize();
    try {
        if (argc != 2) return 2;
        init_apartment();
        deviceChanges();
        check_hresult(MFStartup(MF_VERSION));
        fs::path folder(argv[1]);
        com_ptr<IMFMediaType> type;
        auto off = reader(folder / L"off.mp4");
        check(off->GetNativeMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, type.put()) == MF_E_INVALIDSTREAMNUMBER,
            "no audio stream when disabled");
        off = nullptr;
        inspect(folder, L"silent.mp4", false, true);
        inspect(folder, L"marker.mp4", true, false);
        inspect(folder, L"loopback.mp4", false, false);
        check_hresult(MFShutdown());
        std::wprintf(L"PASS decoded assertions=%d\n", checks);
        return 0;
    } catch (const hresult_error& e) {
        std::fprintf(stderr, "MF error 0x%08X\n", unsigned(e.code().value));
    } catch (const std::exception& e) { std::fprintf(stderr, "FAIL %s\n", e.what()); }
    return 1;
}
