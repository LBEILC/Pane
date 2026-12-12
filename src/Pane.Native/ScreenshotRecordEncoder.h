#pragma once
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mfreadwrite.h>
#include <codecapi.h>
#include <strmif.h>
#include <memory>
#include <vector>
#include "ScreenshotRecordPalette.h"
#include "ScreenshotRecordAudio.h"
#pragma comment(lib,"mfplat.lib")
#pragma comment(lib,"mfreadwrite.lib")
#pragma comment(lib,"mfuuid.lib")
#pragma comment(lib,"delayimp.lib")
#pragma comment(linker,"/delayload:mfplat.dll")
#pragma comment(linker,"/delayload:mfreadwrite.dll")

namespace pane_record {
using namespace winrt;

// N 版可以单独加载截图和 GIF。第一次使用 MP4 前确认系统组件存在。
struct MediaRuntime {
    MediaRuntime() {
        for (auto dll : {L"mfplat.dll", L"mfreadwrite.dll"}) {
            auto module = LoadLibraryExW(dll, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (!module) throw_last_error();
            FreeLibrary(module);
        }
        check_hresult(MFStartup(MF_VERSION));
    }
    ~MediaRuntime() { MFShutdown(); }
};

inline bool hasH264() {
    MediaRuntime runtime;
    MFT_REGISTER_TYPE_INFO type{MFMediaType_Video, MFVideoFormat_H264};
    IMFActivate** encoders = nullptr;
    UINT32 count = 0;
    check_hresult(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_ALL, nullptr, &type, &encoders, &count));
    bool available=false;
    for (UINT32 i = 0; i < count; ++i) {
        if (!available) {
            com_ptr<IMFTransform> transform;
            available=SUCCEEDED(encoders[i]->ActivateObject(IID_PPV_ARGS(transform.put())));
            if (available) encoders[i]->ShutdownObject();
        }
        encoders[i]->Release();
    }
    CoTaskMemFree(encoders);
    return available;
}

struct Encoder {
    int width, height;
    Encoder(int w, int h) : width(w), height(h) {}
    virtual void frame(BYTE* pixels, LONGLONG time, LONGLONG duration) = 0;
    virtual void finish() = 0;
    virtual ~Encoder() = default;
};

struct Mp4Encoder final : Encoder {
    MediaRuntime runtime;
    com_ptr<IMFSinkWriter> writer;
    DWORD stream = 0, audioStream = 0;
    void addAudio() {
        auto type = [](GUID subtype) {
            com_ptr<IMFMediaType> t;
            check_hresult(MFCreateMediaType(t.put()));
            check_hresult(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio));
            check_hresult(t->SetGUID(MF_MT_SUBTYPE, subtype));
            check_hresult(t->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audioRate));
            check_hresult(t->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, 2));
            check_hresult(t->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
            return t;
        };
        auto out = type(MFAudioFormat_AAC);
        check_hresult(out->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 20000));
        check_hresult(writer->AddStream(out.get(), &audioStream));
        auto input = type(MFAudioFormat_PCM);
        check_hresult(input->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, 4));
        check_hresult(input->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, audioRate * 4));
        check_hresult(writer->SetInputMediaType(audioStream, input.get(), nullptr));
    }
    Mp4Encoder(const wchar_t* path, int w, int h, int fps, bool audio) : Encoder(w,h) {
        auto makeType = [&](GUID subtype) {
            com_ptr<IMFMediaType> type;
            check_hresult(MFCreateMediaType(type.put()));
            check_hresult(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
            check_hresult(type->SetGUID(MF_MT_SUBTYPE, subtype));
            check_hresult(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
            check_hresult(MFSetAttributeSize(type.get(), MF_MT_FRAME_SIZE, w, h));
            check_hresult(MFSetAttributeRatio(type.get(), MF_MT_FRAME_RATE, fps, 1));
            check_hresult(MFSetAttributeRatio(type.get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
            return type;
        };
        auto out = makeType(MFVideoFormat_H264);
        check_hresult(out->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(
            std::clamp(8000000.0*w*h*fps/(1920.*1080.*30.), 350000., 80000000.))));
        auto input = makeType(MFVideoFormat_RGB32);
        check_hresult(input->SetUINT32(MF_MT_DEFAULT_STRIDE, w*4));
        auto open = [&](bool hardware) {
            com_ptr<IMFAttributes> attributes;
            check_hresult(MFCreateAttributes(attributes.put(), 2));
            check_hresult(attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware));
            check_hresult(attributes->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE));
            check_hresult(MFCreateSinkWriterFromURL(path, nullptr, attributes.get(), writer.put()));
            check_hresult(writer->AddStream(out.get(), &stream));
            check_hresult(writer->SetInputMediaType(stream, input.get(), nullptr));
            if (audio) addAudio();
            // 编码器支持时设置两秒关键帧间隔，其余实现采用自身默认值。
            com_ptr<ICodecAPI> codec;
            if (SUCCEEDED(writer->GetServiceForStream(stream, GUID_NULL, IID_PPV_ARGS(codec.put())))) {
                VARIANT size{}; size.vt=VT_UI4; size.ulVal=fps*2;
                codec->SetValue(&CODECAPI_AVEncMPVGOPSize, &size);
            }
            check_hresult(writer->BeginWriting());
        };
        try { open(true); }
        catch (const hresult_error&) { writer=nullptr; open(false); }
    }
    void frame(BYTE* pixels, LONGLONG time, LONGLONG duration) override {
        write(stream, pixels, width*height*4, time, duration);
    }
    void write(DWORD index, const void* data, DWORD size, LONGLONG time, LONGLONG duration) {
        com_ptr<IMFMediaBuffer> buffer;
        check_hresult(MFCreateMemoryBuffer(size, buffer.put()));
        BYTE* bytes=nullptr;
        check_hresult(buffer->Lock(&bytes,nullptr,nullptr));
        memcpy(bytes,data,size);
        check_hresult(buffer->Unlock());
        check_hresult(buffer->SetCurrentLength(size));
        com_ptr<IMFSample> sample;
        check_hresult(MFCreateSample(sample.put()));
        check_hresult(sample->AddBuffer(buffer.get()));
        check_hresult(sample->SetSampleTime(time));
        check_hresult(sample->SetSampleDuration(duration));
        check_hresult(writer->WriteSample(index,sample.get()));
    }
    void finish() override { check_hresult(writer->Finalize()); }
};

struct GifEncoder final : Encoder {
    com_ptr<IWICImagingFactory> wic=create_instance<IWICImagingFactory>(CLSID_WICImagingFactory);
    com_ptr<IWICStream> stream;
    com_ptr<IWICBitmapEncoder> encoder;
    std::vector<BYTE> previous, indices;
    GifPalette quantizer;
    GifEncoder(const wchar_t* path,int w,int h) : Encoder(w,h), indices(size_t(w)*h) {
        check_hresult(wic->CreateStream(stream.put()));
        check_hresult(stream->InitializeFromFilename(path, GENERIC_WRITE));
        check_hresult(wic->CreateEncoder(GUID_ContainerFormatGif,nullptr,encoder.put()));
        check_hresult(encoder->Initialize(stream.get(),WICBitmapEncoderNoCache));
        com_ptr<IWICMetadataQueryWriter> meta;
        check_hresult(encoder->GetMetadataQueryWriter(meta.put()));
        auto bytes=[&](const wchar_t* name,BYTE* data,ULONG count) {
            PROPVARIANT v{}; v.vt=VT_UI1|VT_VECTOR; v.caub={count,data};
            check_hresult(meta->SetMetadataByName(name,&v));
        };
        BYTE app[]="NETSCAPE2.0", loop[]={3,1,0,0};
        bytes(L"/appext/application",app,11);
        bytes(L"/appext/data",loop,sizeof(loop));
    }
    void frame(BYTE* pixels,LONGLONG time,LONGLONG duration) override {
        UINT stride=width*4, size=stride*height;
        WICColor table[256]{};
        UINT colors=quantizer.quantize(pixels,indices.size(),previous.empty()?nullptr:previous.data(),indices.data(),table);
        com_ptr<IWICPalette> palette;
        check_hresult(wic->CreatePalette(palette.put()));
        check_hresult(palette->InitializeCustom(table,colors));
        com_ptr<IWICBitmapFrameEncode> output;
        check_hresult(encoder->CreateNewFrame(output.put(),nullptr));
        check_hresult(output->Initialize(nullptr));
        check_hresult(output->SetSize(width,height));
        WICPixelFormatGUID format=GUID_WICPixelFormat8bppIndexed;
        check_hresult(output->SetPixelFormat(&format));
        check_hresult(output->SetPalette(palette.get()));
        com_ptr<IWICMetadataQueryWriter> meta;
        check_hresult(output->GetMetadataQueryWriter(meta.put()));
        PROPVARIANT v{}; v.vt=VT_UI2;
        v.uiVal=static_cast<USHORT>(std::max(1LL,(time+duration+50000)/100000-(time+50000)/100000));
        check_hresult(meta->SetMetadataByName(L"/grctlext/Delay",&v));
        v.vt=VT_UI1; v.bVal=1;
        check_hresult(meta->SetMetadataByName(L"/grctlext/Disposal",&v));
        v.bVal=static_cast<BYTE>(colors-1);
        check_hresult(meta->SetMetadataByName(L"/grctlext/TransparentColorIndex",&v));
        v.vt=VT_BOOL; v.boolVal=VARIANT_TRUE;
        check_hresult(meta->SetMetadataByName(L"/grctlext/TransparencyFlag",&v));
        check_hresult(output->WritePixels(height,width,static_cast<UINT>(indices.size()),indices.data()));
        check_hresult(output->Commit());
        previous.assign(pixels,pixels+size);
    }
    void finish() override { check_hresult(encoder->Commit()); }
};
}

#define RECORD_API extern "C" __declspec(dllexport)
RECORD_API int PaneRecordSupport() noexcept {
    int flags=0;
    try { if (!GraphicsCaptureSession::IsSupported()) return 0; } catch (...) { return 0; }
    try {
        auto wic=create_instance<IWICImagingFactory>(CLSID_WICImagingFactory);
        com_ptr<IWICBitmapEncoder> encoder;
        if (SUCCEEDED(wic->CreateEncoder(GUID_ContainerFormatGif,nullptr,encoder.put()))) flags|=2;
    } catch (...) {}
    try { if (pane_record::hasH264()) flags|=1; } catch (...) {}
    return flags;
}

RECORD_API HRESULT PaneRecordEncoderOpen(const wchar_t* path,bool gif,int w,int h,int fps,bool audio,pane_record::Encoder** result) noexcept {
    try {
        if (w<=0 || h<=0 || int64_t(w)*h>INT_MAX/4 || fps<=0) return E_INVALIDARG;
        if (gif) *result=new pane_record::GifEncoder(path,w,h);
        else *result=new pane_record::Mp4Encoder(path,w,h,fps,audio);
        return S_OK;
    } catch (...) { return to_hresult(); }
}
RECORD_API HRESULT PaneRecordWriteAudio(pane_record::Mp4Encoder* encoder, short* pcm, int count, LONGLONG first) noexcept {
    try {
        auto ticks = [](LONGLONG frame) { return frame * 10000000 / pane_record::audioRate; };
        encoder->write(encoder->audioStream, pcm, count * 4, ticks(first), ticks(first + count) - ticks(first));
        return S_OK;
    } catch (...) { return to_hresult(); }
}
RECORD_API HRESULT PaneRecordWrite(pane_record::Encoder* encoder,BYTE* pixels,LONGLONG time,LONGLONG duration) noexcept {
    try { encoder->frame(pixels,time,duration); return S_OK; } catch (...) { return to_hresult(); }
}
RECORD_API HRESULT PaneRecordFinalize(pane_record::Encoder* encoder) noexcept {
    try { encoder->finish(); return S_OK; } catch (...) { return to_hresult(); }
}
RECORD_API void PaneRecordEncoderClose(pane_record::Encoder* encoder) noexcept { delete encoder; }
