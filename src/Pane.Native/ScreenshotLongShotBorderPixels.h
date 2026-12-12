#pragma once
#include <windows.h>
#include <algorithm>

namespace pane::longshot {
// DIB 含选区和四周各 thickness 像素的外框。固定区域只在相邻框线上标成虚线。
inline void drawBorderPixels(DWORD* pixels,int width,int height,int thickness,int dash,
    int leading,int trailing,bool horizontal,DWORD color) {
    const DWORD ink=0xff000000u|color;
    for (int y=0;y<height;y++) {
        auto row=pixels+size_t(y)*width;
        bool cap=y<thickness || y>=height-thickness;
        std::fill(row,row+width,0u);
        auto stroke=[&](int first,int end) {
            for (int x=first;x<end;x++) {
                int axis=horizontal?x:y,extent=horizontal?width:height;
                bool fixed=axis>=thickness && axis<extent-thickness &&
                    (axis<thickness+leading || axis>=extent-thickness-trailing);
                if (!fixed || (x+y)%(2*dash)<dash) row[x]=ink;
            }
        };
        if (cap) stroke(0,width);
        else { stroke(0,thickness); stroke(width-thickness,width); }
    }
}
}
