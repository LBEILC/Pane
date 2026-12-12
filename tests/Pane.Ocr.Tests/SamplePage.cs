using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Ocr.Tests;

// 合成测试像素只在内存中保存。调用 GDI 以便同一输入也能在 NativeAOT 探针中生成。
internal static class SamplePage
{
    [StructLayout(LayoutKind.Sequential)] struct BitmapInfo {
        internal int Size,Width,Height;
        internal ushort Planes,Bits;
        internal uint Compression,ImageSize;
        internal int Xppm,Yppm;
        internal uint Colors,Important,Palette;
    }
    [DllImport("gdi32")]static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")]static extern nint CreateDIBSection(nint dc,ref BitmapInfo info,uint usage,out nint bits,nint section,uint offset);
    [DllImport("gdi32",CharSet=CharSet.Unicode)]static extern nint CreateFontW(int height,int width,int escapement,int orientation,int weight,
        uint italic,uint underline,uint strike,uint charset,uint precision,uint clip,uint quality,uint pitch,string name);
    [DllImport("gdi32")]static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32")]static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")]static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")]static extern int SetBkMode(nint dc,int mode);
    [DllImport("gdi32")]static extern uint SetTextColor(nint dc,uint color);
    [DllImport("gdi32",CharSet=CharSet.Unicode)]static extern bool TextOutW(nint dc,int x,int y,string text,int length);
    [DllImport("gdi32")]static extern bool GdiFlush();
    internal static ScreenshotImage Draw(int width,int height,int px,bool dark,IEnumerable<string> lines)
    {
        nint dc=CreateCompatibleDC(0);
        var info=new BitmapInfo{Size=40,Width=width,Height=-height,Planes=1,Bits=32};
        nint bitmap=CreateDIBSection(dc,ref info,0,out var pixels,0,0);
        nint font=CreateFontW(-px,0,0,0,400,0,0,0,1,0,0,4,0,"Microsoft YaHei");
        nint oldBitmap=SelectObject(dc,bitmap),oldFont=SelectObject(dc,font);
        try {
            if(bitmap==0 || font==0 || pixels==0 || dc==0)throw new InvalidOperationException("GDI");
            byte[] data=new byte[width*height*4];Array.Fill(data,dark?(byte)32:(byte)255);
            Marshal.Copy(data,0,pixels,data.Length);
            SetBkMode(dc,1);SetTextColor(dc,dark?0xffffffu:0);
            int index=0;
            foreach(string text in lines){
                int x=28+(width>=1920?index%2*width/2:0);
                int y=16+(height>=1080?index/2*height/3:index*(px*2+8));
                if(!TextOutW(dc,x,y,text,text.Length))throw new InvalidOperationException("GDI");
                index++;
            }
            GdiFlush();Marshal.Copy(pixels,data,0,data.Length);
            return new(width,height,data);
        }finally{SelectObject(dc,oldFont);SelectObject(dc,oldBitmap);DeleteObject(font);DeleteObject(bitmap);DeleteDC(dc);}
    }
}
