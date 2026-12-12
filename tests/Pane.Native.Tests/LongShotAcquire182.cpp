#include "../../src/Pane.Native/ScreenshotLongShotAcquire.h"
#include "../../src/Pane.Native/ScreenshotLongShotBorderPixels.h"
#include <cstdio>
#include <vector>

struct Frame { DWORD elapsed; LONGLONG present; HRESULT result=S_OK; };

static bool sequence(bool first,std::vector<Frame> frames,std::vector<DWORD> waits,HRESULT expected,
    unsigned releases,unsigned copies) {
    ULONGLONG clock=100;
    size_t next=0;
    unsigned released=0,copied=0;
    bool held=false;
    auto result=pane::longshot::readPresentedFrame(first,300,[&]{return clock;},
        [&](DWORD wait,DXGI_OUTDUPL_FRAME_INFO& info)->HRESULT {
            if (held || next>=frames.size() || wait!=waits.at(next)) return E_UNEXPECTED;
            auto f=frames[next++];
            clock+=f.elapsed;
            info.LastPresentTime.QuadPart=f.present;
            held=SUCCEEDED(f.result);
            return f.result;
        },[&]{held=false;++released;},[&](const DXGI_OUTDUPL_FRAME_INFO& info) {
            ++copied;
            return held && info.LastPresentTime.QuadPart?S_OK:E_UNEXPECTED;
        });
    return result==expected && next==frames.size() && !held && released==releases && copied==copies;
}

int main() {
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOGPFAULTERRORBOX);
    bool ok=sequence(true,{{90,0},{100,0},{10,1}},{300,210,110},S_OK,3,1)
        && sequence(true,{{300,0}},{300},DXGI_ERROR_WAIT_TIMEOUT,1,0)
        && sequence(true,{{15,0},{285,0,DXGI_ERROR_WAIT_TIMEOUT}},{300,285},DXGI_ERROR_WAIT_TIMEOUT,1,0)
        && sequence(false,{{0,0}},{0},S_FALSE,1,0)
        && sequence(false,{{0,1}},{0},S_OK,1,1)
        && sequence(true,{{0,0,DXGI_ERROR_ACCESS_LOST}},{300},DXGI_ERROR_ACCESS_LOST,0,0);
    std::fprintf(ok?stdout:stderr,"%s DXGI frame sequences\n",ok?"PASS 6":"FAIL");
    // 选区之外及上一帧都含颜色。各次成功渲染只写最后一行的一个通道。
    DWORD source[4]={1,1,1,1},pixels[2]{};
    auto print=[&](DWORD pixel,bool wrote,bool success) {
        return pane::longshot::readPrintedArea(reinterpret_cast<BYTE*>(source+1),8,
            reinterpret_cast<BYTE*>(pixels),4,2,[&]{if (wrote) source[3]=pixel; return success;});
    };
    bool printed=!print(0,false,true) && source[0]==1 && source[2]==1
        && print(1,true,true) && pixels[1]==1
        && !print(0,false,true)
        && print(0xff000000,true,true) && pixels[1]==0xff000000
        && !print(0xff000000,true,false);
    std::fprintf(printed?stdout:stderr,"%s PrintWindow BGRA cases\n",printed?"PASS 5":"FAIL");
    // 初始化为不透明，核对整块选区每个像素（含固定区），并确认四条框都有可见墨迹。
    bool border=true;
    for (int t : {2,3,4}) for (bool horizontal : {false,true}) {
        constexpr int w=80,h=60;
        std::vector<DWORD> canvas(w*h,0xffffffffu);
        pane::longshot::drawBorderPixels(canvas.data(),w,h,t,6,12,10,horizontal,0x123456);
        for (int y=t;y<h-t;y++) for (int x=t;x<w-t;x++) border &= canvas[y*w+x]==0;
        for (int index : {w/2,(h-1)*w+w/2,(h/2)*w,(h/2)*w+w-1}) border &= canvas[index]==0xff123456u;
    }
    std::fprintf(border?stdout:stderr,"%s border pixel cases\n",border?"PASS 6":"FAIL");
    ok=ok && printed && border;
    return ok?0:1;
}
