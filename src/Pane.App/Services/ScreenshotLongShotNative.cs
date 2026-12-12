using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services;

internal static class ScreenshotLongShotNative
{
    const string Library = "Pane.Screenshot.dll";
    internal static Native.Rect Rect(ScreenRect r) => new() { Left=r.X,Top=r.Y,Right=r.Right,Bottom=r.Bottom };

    [DllImport(Library, EntryPoint="PaneLongOpen")] internal static extern int Open(nint hwnd, Native.Rect area, out nint source);
    [DllImport(Library, EntryPoint="PaneLongReadsScreen")] internal static extern bool ReadsScreen(nint source);
    [DllImport(Library, EntryPoint="PaneLongInsideBorder")] internal static extern bool InsideBorder(nint border);
    [DllImport(Library, EntryPoint="PaneLongShowBorder")] internal static extern void ShowBorder(nint border,bool show);
    [DllImport(Library, EntryPoint="PaneLongSetPanel")] internal static extern void SetPanelWindow(nint source,nint visual);
    [DllImport(Library, EntryPoint="PaneLongRead")] internal static extern int Read(nint source, [Out] byte[] pixels, [MarshalAs(UnmanagedType.I1)] bool first);
    [DllImport(Library, EntryPoint="PaneLongClose")] internal static extern void Close(nint source);
    [DllImport(Library, EntryPoint="PaneLongBorderOpen")] internal static extern int BorderOpen(Native.Rect area, nint sourceWindow, out nint border, bool countdown=false);
    [DllImport(Library, EntryPoint="PaneLongBorderDraw")] internal static extern int Draw(nint border, Native.Rect area, int top, int bottom, int direction, uint color, uint accent);
    [DllImport(Library, EntryPoint="PaneLongActivity")] internal static extern int Activity(nint border, out uint down);
    [DllImport(Library, EntryPoint="PaneLongBorderClose")] internal static extern void BorderClose(nint border);
    [DllImport(Library, EntryPoint="PaneLongWheel")] internal static extern bool Wheel([MarshalAs(UnmanagedType.Bool)] bool horizontal,int delta);
    [DllImport("user32", EntryPoint="PostMessageW")] static extern bool PostMessage(nint hwnd,uint message,nuint wparam,nint lparam);
    // 仅给目标窗口这条滚轮消息附上 MK_SHIFT，不按下或释放用户键盘上的 Shift。
    internal static bool ShiftWheel(nint target,Native.Point center,int delta) =>
        PostMessage(target,0x020a,unchecked((uint)(delta << 16)) | 4u,unchecked((center.Y << 16) | (center.X & 0xffff)));
    [DllImport("user32")] internal static extern bool SetCursorPos(int x,int y);
    [DllImport("user32")] internal static extern nint WindowFromPoint(Native.Point point);
    [DllImport("user32")] internal static extern nint GetAncestor(nint hwnd,uint flags);
    [DllImport("user32")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] internal static extern bool GetScrollInfo(nint hwnd,int bar,ref ScrollInfo info);
    [DllImport("user32")] static extern bool SystemParametersInfoW(uint action,uint param,out uint value,uint flags);
    internal static bool PointerWheelRouting() => SystemParametersInfoW(0x201c,0,out uint routing,0) && routing==2;
    [StructLayout(LayoutKind.Sequential)]
    internal struct ScrollInfo { public uint Size,Mask; public int Min,Max; public uint Page; public int Pos,Track; }

    [DllImport(Library, EntryPoint="PaneLongPngOpen", CharSet=CharSet.Unicode, ExactSpelling=true)]
    internal static extern int PngOpen(string path,int width,int height,out nint png);
    [DllImport(Library, EntryPoint="PaneLongPngRows")] internal static extern int PngRows(nint png,byte[] data,int rows,int stride);
    [DllImport(Library, EntryPoint="PaneLongPngCommit")] internal static extern int PngCommit(nint png);
    [DllImport(Library, EntryPoint="PaneLongPngClose")] internal static extern void PngClose(nint png);
}
