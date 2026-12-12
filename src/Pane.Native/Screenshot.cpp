#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <roapi.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <winrt/Windows.Foundation.h>
#include <UIAutomation.h>
#include <d2d1.h>
#include <dwrite.h>
#include <wincodec.h>
#include <cmath>
#pragma comment(lib,"d2d1.lib")
#pragma comment(lib,"dwrite.lib")
#pragma comment(lib,"windowscodecs.lib")
#include <chrono>
#include <algorithm>
#include "ScreenshotBackend.h"
#include "LivePinChrome.h"
#include "ScreenshotLongShotFrame.h"

extern "C" __declspec(dllimport) LONG NTAPI RtlGetVersion(OSVERSIONINFOW*);
#pragma comment(lib,"ntdll.lib")

using namespace winrt;
using namespace winrt::Windows::Graphics;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using namespace std::chrono_literals;

#include "ScreenshotRecordEncoder.h"
#include "ScreenshotRecordCapture.h"
#include "ScreenshotLongShot.h"
#include "ScreenshotRecordOverlay.h"

// 仅渲染字形遮罩。DirectWrite 按系统字体回落，整个选区无需往返图形设备。
extern "C" __declspec(dllexport) HRESULT PaneScreenshotGlyphs(const wchar_t* text, float size, int maxWidth,
        BYTE** mask, int* width, int* height) noexcept {
    if (!text || !mask || !width || !height || !(size>0) || maxWidth<1) return E_INVALIDARG;
    *mask=nullptr;
    try {
        com_ptr<IDWriteFactory> write;
        check_hresult(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED,__uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(write.put())));
        com_ptr<IDWriteTextFormat> format;
        check_hresult(write->CreateTextFormat(L"Segoe UI Variable",nullptr,DWRITE_FONT_WEIGHT_SEMI_BOLD,
            DWRITE_FONT_STYLE_NORMAL,DWRITE_FONT_STRETCH_NORMAL,size,L"zh-CN",format.put()));
        check_hresult(format->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP));
        com_ptr<IDWriteTextLayout> layout;
        check_hresult(write->CreateTextLayout(text,static_cast<UINT32>(wcslen(text)),format.get(),
            static_cast<float>(maxWidth),size*3,layout.put()));
        DWRITE_TEXT_METRICS metrics{};
        check_hresult(layout->GetMetrics(&metrics));
        *width=std::clamp(static_cast<int>(ceil(metrics.width))+2,1,maxWidth);
        *height=std::max(1,static_cast<int>(ceil(metrics.height))+2);
        com_ptr<IWICImagingFactory> wic;
        check_hresult(CoCreateInstance(CLSID_WICImagingFactory,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(wic.put())));
        com_ptr<IWICBitmap> bitmap;
        check_hresult(wic->CreateBitmap(*width,*height,GUID_WICPixelFormat32bppPBGRA,WICBitmapCacheOnLoad,bitmap.put()));
        com_ptr<ID2D1Factory> factory;
        check_hresult(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED,factory.put()));
        com_ptr<ID2D1RenderTarget> target;
        auto properties=D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM,D2D1_ALPHA_MODE_PREMULTIPLIED),96,96);
        check_hresult(factory->CreateWicBitmapRenderTarget(bitmap.get(),properties,target.put()));
        com_ptr<ID2D1SolidColorBrush> brush;
        check_hresult(target->CreateSolidColorBrush(D2D1::ColorF(D2D1::ColorF::White),brush.put()));
        target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        target->BeginDraw();
        target->Clear(D2D1::ColorF(0,0.0f));
        target->DrawTextLayout(D2D1::Point2F(1,1),layout.get(),brush.get());
        check_hresult(target->EndDraw());
        com_ptr<IWICBitmapLock> lock;
        WICRect rect{0,0,*width,*height};
        check_hresult(bitmap->Lock(&rect,WICBitmapLockRead,lock.put()));
        UINT stride,length; BYTE* data;
        check_hresult(lock->GetStride(&stride));
        check_hresult(lock->GetDataPointer(&length,&data));
        *mask=static_cast<BYTE*>(CoTaskMemAlloc(size_t(*width)*(*height)));
        if (!*mask) return E_OUTOFMEMORY;
        for (int y=0;y<*height;y++)
            for (int x=0;x<*width;x++) (*mask)[y*(*width)+x]=data[y*stride+x*4+3];
        return S_OK;
    } catch (...) { return to_hresult(); }
}

static bool capture(HMONITOR monitor, int width, int height, BYTE* pixels) {
    auto item = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem target{nullptr};
    check_hresult(item->CreateForMonitor(monitor, guid_of<GraphicsCaptureItem>(), put_abi(target)));
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, device.put(), nullptr, context.put()));
    com_ptr<IInspectable> inspectable;
    check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device.as<IDXGIDevice>().get(), inspectable.put()));
    auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(inspectable.as<IDirect3DDevice>(),
        DirectXPixelFormat::B8G8R8A8UIntNormalized, 1, {width,height});
    auto session = pool.CreateCaptureSession(target);
    session.IsCursorCaptureEnabled(false);
    session.StartCapture();
    auto end = std::chrono::steady_clock::now() + 80ms;
    while (std::chrono::steady_clock::now() < end) {
        auto frame = pool.TryGetNextFrame();
        if (!frame) { Sleep(1); continue; }
        if (frame.ContentSize().Width != width || frame.ContentSize().Height != height) break;
        com_ptr<ID3D11Texture2D> source;
        check_hresult(frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>()
            ->GetInterface(__uuidof(ID3D11Texture2D), source.put_void()));
        D3D11_TEXTURE2D_DESC desc{};
        source->GetDesc(&desc);
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.BindFlags = desc.MiscFlags = 0;
        com_ptr<ID3D11Texture2D> staging;
        check_hresult(device->CreateTexture2D(&desc, nullptr, staging.put()));
        context->CopyResource(staging.get(), source.get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check_hresult(context->Map(staging.get(), 0, D3D11_MAP_READ, 0, &map));
        for (int y = 0; y < height; ++y)
            memcpy(pixels + size_t(y)*width*4, static_cast<BYTE*>(map.pData) + size_t(y)*map.RowPitch, size_t(width)*4);
        context->Unmap(staging.get(), 0);
        session.Close();
        pool.Close();
        return true;
    }
    session.Close();
    pool.Close();
    return false;
}

static bool captureWgc(HMONITOR monitor, int w, int h, BYTE* pixels) {
    bool captured = false;
    HRESULT apartment = RoInitialize(RO_INIT_MULTITHREADED);
    try { captured = capture(monitor,w,h,pixels); } catch (...) {}
    if (SUCCEEDED(apartment)) RoUninitialize();
    return captured;
}

static bool captureGdi(int x, int y, int w, int h, BYTE* pixels) {
    bool captured = false;
    HDC screen = GetDC(nullptr), dc = CreateCompatibleDC(screen);
    BITMAPINFO info{};
    info.bmiHeader = {sizeof(BITMAPINFOHEADER), w, -h, 1, 32, BI_RGB};
    void* bits = nullptr;
    HBITMAP bitmap = CreateDIBSection(screen,&info,DIB_RGB_COLORS,&bits,nullptr,0);
    if (screen && dc && bitmap) {
        auto previous = SelectObject(dc,bitmap);
        captured = BitBlt(dc,0,0,w,h,screen,x,y,SRCCOPY|CAPTUREBLT) != FALSE;
        if (captured) { GdiFlush(); memcpy(pixels,bits,size_t(w)*h*4); }
        SelectObject(dc,previous);
    }
    if (bitmap) DeleteObject(bitmap);
    if (dc) DeleteDC(dc);
    if (screen) ReleaseDC(nullptr,screen);
    return captured;
}

extern "C" __declspec(dllexport) int PaneScreenshot(HMONITOR monitor, int x, int y, int w, int h, BYTE* pixels) {
    static const DWORD build = [] {
        OSVERSIONINFOW version{};
        version.dwOSVersionInfoSize = sizeof(version);
        return RtlGetVersion(&version) >= 0 ? version.dwBuildNumber : 0UL;
    }();
    int backend = captureForBuild(build, [&]{ return captureWgc(monitor,w,h,pixels); },
        [&]{ return captureGdi(x,y,w,h,pixels); });
    if (!backend) return 0;
    for (size_t i=3; i<size_t(w)*h*4; i+=4) pixels[i]=255;
    return backend;
}

// 覆盖层处于前台时，点命中自身。沿冻结的顶层 HWND 的 UIA 子树重新定位。
extern "C" __declspec(dllexport) int PaneScreenshotElements(HWND root, int x, int y, RECT* result, int capacity) {
    HRESULT apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    int count = 0;
    try {
        auto automation = create_instance<IUIAutomation>(__uuidof(CUIAutomation));
        com_ptr<IUIAutomationTreeWalker> walker;
        check_hresult(automation->get_ControlViewWalker(walker.put()));
        com_ptr<IUIAutomationElement> element;
        POINT point{x,y};
        DWORD targetPid{};
        GetWindowThreadProcessId(root,&targetPid);
        bool matchedRoot = false;
        if (SUCCEEDED(automation->ElementFromPoint(point,element.put()))) {
            for (int depth=0; element && depth<64; ++depth) {
                UIA_HWND window{};
                if (SUCCEEDED(element->get_CurrentNativeWindowHandle(&window)) && window==root) {
                    matchedRoot=true;
                    break;
                }
                int pid{};
                if (FAILED(element->get_CurrentProcessId(&pid)) || DWORD(pid)!=targetPid) break;
                RECT bounds{};
                if (SUCCEEDED(element->get_CurrentBoundingRectangle(&bounds)) && PtInRect(&bounds,point) && count<capacity)
                    result[count++] = bounds;
                com_ptr<IUIAutomationElement> parent;
                if (FAILED(walker->GetParentElement(element.get(),parent.put()))) break;
                element = std::move(parent);
            }
        }
        // 截图层和贴图属于同一进程，仍要从冻结时的窗口向下查找。
        if (!matchedRoot) {
            count=0;
            element = nullptr;
            check_hresult(automation->ElementFromHandle(root,element.put()));
            for (int depth=0; depth<capacity; ++depth) {
                com_ptr<IUIAutomationElement> child;
                check_hresult(walker->GetFirstChildElement(element.get(),child.put()));
                while (child) {
                    RECT bounds{};
                    if (SUCCEEDED(child->get_CurrentBoundingRectangle(&bounds)) && PtInRect(&bounds,point)) {
                        result[count++] = bounds;
                        element = std::move(child);
                        break;
                    }
                    com_ptr<IUIAutomationElement> next;
                    check_hresult(walker->GetNextSiblingElement(child.get(),next.put()));
                    child = std::move(next);
                }
                if (count == depth) break;
            }
            std::reverse(result,result+count);
        }
    } catch (...) { count=0; }
    if (SUCCEEDED(apartment)) CoUninitialize();
    return count;
}
