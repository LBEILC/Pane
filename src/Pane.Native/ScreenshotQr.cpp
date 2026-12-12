#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <cmath>
#include <memory>
#include <vector>
#include "quirc/quirc.h"

namespace {
struct Area { int x, y, w, h; };
struct Result { Area bounds; int length; wchar_t text[4096]; };
using Reader = std::unique_ptr<quirc, decltype(&quirc_destroy)>;

bool cancelled(volatile LONG* flag) { return InterlockedCompareExchange(flag, 0, 0) != 0; }

Reader locate(const BYTE* bgra, int stride, Area area, int w, int h, volatile LONG* flag)
{
    Reader reader(quirc_new(), quirc_destroy);
    if (!reader || quirc_resize(reader.get(), w, h) < 0) return {nullptr, quirc_destroy};
    auto gray = quirc_begin(reader.get(), nullptr, nullptr);
    for (int y = 0; y < h; ++y) {
        if (cancelled(flag)) return {nullptr, quirc_destroy};
        const auto row = bgra + size_t(area.y + static_cast<int>(int64_t(y)*area.h/h))*stride;
        for (int x = 0; x < w; ++x) {
            const auto p = row + (area.x + static_cast<int>(int64_t(x)*area.w/w))*4;
            gray[size_t(y)*w+x] = static_cast<BYTE>((77*p[2]+150*p[1]+29*p[0]+128)>>8);
        }
    }
    quirc_end(reader.get());
    return reader;
}

bool extractCandidate(const quirc* reader, int index, quirc_code& code)
{
    quirc_extract(reader,index,&code);
    return code.size > 17 && quirc_bitmap_size_valid(code.size);
}

Area bounds(const quirc_code& code, Area area, int w, int h)
{
    int left=w, top=h, right=0, bottom=0;
    for (auto p : code.corners) {
        left=std::min(left,p.x); right=std::max(right,p.x);
        top=std::min(top,p.y); bottom=std::max(bottom,p.y);
    }
    int x=static_cast<int>(int64_t(std::clamp(left,0,w))*area.w/w);
    int y=static_cast<int>(int64_t(std::clamp(top,0,h))*area.h/h);
    int endX=static_cast<int>((int64_t(std::clamp(right,0,w))*area.w+w-1)/w);
    int endY=static_cast<int>((int64_t(std::clamp(bottom,0,h))*area.h+h-1)/h);
    return {area.x+x,area.y+y,endX-x,endY-y};
}

bool decode(quirc_code code, Result& result)
{
    quirc_data data{};
    uint32_t encoding[QUIRC_MAX_PAYLOAD];
    if (quirc_decode_eci(&code,&data,encoding)!=QUIRC_SUCCESS) {
        quirc_flip(&code);
        if (quirc_decode_eci(&code,&data,encoding)!=QUIRC_SUCCESS) return false;
    }
    result.length=0;
    for (int start=0;start<data.payload_len && result.length<4096;) {
        const uint32_t eci=encoding[start];
        int end=start+1;
        while (end<data.payload_len && encoding[end]==eci) ++end;
        UINT cp=CP_UTF8;
        if (eci==QUIRC_ECI_SHIFT_JIS) cp=932;
        if (eci==QUIRC_ECI_ISO_8859_1 || eci==3) cp=28591;
        const auto bytes=reinterpret_cast<const char*>(data.payload+start);
        wchar_t buffer[QUIRC_MAX_PAYLOAD];
        int n=MultiByteToWideChar(cp,cp==CP_UTF8 ? MB_ERR_INVALID_CHARS : 0,bytes,end-start,buffer,QUIRC_MAX_PAYLOAD);
        if (!n && eci==0) n=MultiByteToWideChar(28591,0,bytes,end-start,buffer,QUIRC_MAX_PAYLOAD);
        if (!n) return false;
        int take=std::min(n,4096-result.length);
        std::copy_n(buffer,take,result.text+result.length);
        result.length+=take;
        start=end;
    }
    if (result.length && IS_HIGH_SURROGATE(result.text[result.length-1])) --result.length;
    return result.length>0;
}

bool refine(const BYTE* bgra, int width, int height, Area target, volatile LONG* flag, Result& result)
{
    // 包含静区。相邻码也可能落入裁区，只接受与目标中心最近的候选。
    int margin=std::max(8,std::max(target.w,target.h)/4);
    int x=std::max(0,target.x-margin), y=std::max(0,target.y-margin);
    Area roi{x,y,std::min(width,target.x+target.w+margin)-x,std::min(height,target.y+target.h+margin)-y};
    auto reader=locate(bgra,width*4,roi,roi.w,roi.h,flag);
    if (!reader) return false;
    quirc_code nearest{};
    Area best{};
    double distance=1e30;
    for (int i=0;i<quirc_count(reader.get());++i) {
        if (cancelled(flag)) return false;
        quirc_code candidate{};
        if (!extractCandidate(reader.get(),i,candidate)) continue;
        auto box=bounds(candidate,roi,roi.w,roi.h);
        double dx=box.x-target.x+(box.w-target.w)*0.5, dy=box.y-target.y+(box.h-target.h)*0.5;
        if (std::abs(dx)>target.w/3.0 || std::abs(dy)>target.h/3.0) continue;
        if (dx*dx+dy*dy<distance) { distance=dx*dx+dy*dy; nearest=candidate; best=box; }
    }
    if (!nearest.size || !decode(nearest,result)) return false;
    result.bounds=best;
    return true;
}
}

extern "C" __declspec(dllexport) int PaneQrScan(const BYTE* pixels,int width,int height,Result* output,volatile LONG* flag) noexcept
{
    if (!pixels || !output || !flag || width<=0 || height<=0 || int64_t(width)*height>INT_MAX/4) return 0;
    try {
        int longEdge=std::max(width,height);
        double scale=std::min(1.0,2048.0/longEdge);
        int w=std::max(1,static_cast<int>(std::round(width*scale)));
        int h=std::max(1,static_cast<int>(std::round(height*scale)));
        Area full{0,0,width,height};
        auto reader=locate(pixels,width*4,full,w,h,flag);
        if (!reader) return 0;
        std::vector<std::pair<Area,int>> candidates;
        for (int i=0;i<quirc_count(reader.get());++i) {
            if (cancelled(flag)) return 0;
            quirc_code code{};
            if (!extractCandidate(reader.get(),i,code)) continue;
            auto box=bounds(code,full,w,h);
            if (box.w && box.h) candidates.emplace_back(box,i);
        }
        std::sort(candidates.begin(),candidates.end(),[](const auto& a,const auto& b){
            return std::tie(a.first.y,a.first.x)<std::tie(b.first.y,b.first.x);
        });
        int count=0;
        for (const auto& [box,index]:candidates) {
            if (cancelled(flag)) return 0;
            auto& result=output[count];
            if (scale==1 || !refine(pixels,width,height,box,flag,result)) {
                if (cancelled(flag)) return 0;
                quirc_code code{};
                if (!extractCandidate(reader.get(),index,code)) continue;
                if (!decode(code,result)) continue;
                result.bounds=box;
            }
            if (++count==4) break;
        }
        return count;
    } catch (...) { return 0; }
}
