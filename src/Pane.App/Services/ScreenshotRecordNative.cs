using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services;

internal interface IRecordFrameSource : IDisposable
{
    int Read(byte[] pixels,ref ScreenshotRecordNative.Bounds area);
}

internal sealed class RecordFrameSource : IRecordFrameSource
{
    nint capture;
    internal RecordFrameSource(RecordRequest request,int width,int height,bool followPanel=false) =>
        Marshal.ThrowExceptionForHR(followPanel
            ? ScreenshotRecordNative.PaneRecordPanelCaptureOpen(request.Window,width,height,request.Options.Cursor?1:0,out capture)
            : ScreenshotRecordNative.PaneRecordCaptureOpen(request.Window,new(request.Area),width,height,request.Options.Cursor?1:0,out capture));
    public int Read(byte[] pixels,ref ScreenshotRecordNative.Bounds area) => ScreenshotRecordNative.PaneRecordRead(capture,pixels,ref area);
    public void Dispose()
    {
        if(capture!=0) ScreenshotRecordNative.PaneRecordCaptureClose(capture);
        capture=0;
    }
}

internal static class ScreenshotRecordNative
{
    const string Dll = "Pane.Screenshot.dll";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Bounds
    {
        public int Left, Top, Right, Bottom;
        internal Bounds(ScreenRect r) => (Left, Top, Right, Bottom) = (r.X, r.Y, checked(r.X+r.Width), checked(r.Y+r.Height));
        internal readonly ScreenRect Area => new(Left, Top, Right-Left, Bottom-Top);
    }

    [DllImport(Dll)] internal static extern RecordSupport PaneRecordSupport();
    [DllImport(Dll)] internal static extern RecordSupport PaneRecordAudioSupport();
    [DllImport(Dll, CharSet=CharSet.Unicode, ExactSpelling=true)]
    internal static extern int PaneRecordEncoderOpen(string path, [MarshalAs(UnmanagedType.I1)] bool gif, int width, int height, int fps, [MarshalAs(UnmanagedType.I1)] bool audio, out nint encoder);
    [DllImport(Dll)] internal static extern int PaneRecordAudioOpen([MarshalAs(UnmanagedType.I1)] bool microphone, out nint input);
    [DllImport(Dll)] internal static extern int PaneRecordAudioCollect(nint input);
    [DllImport(Dll)] internal static extern void PaneRecordAudioMix(nint input, [In,Out] int[] sum, long start, int count);
    [DllImport(Dll)] internal static extern void PaneRecordAudioClose(nint input);
    [DllImport(Dll)] internal static extern int PaneRecordWriteAudio(nint encoder, short[] pcm, int count, long firstFrame);
    [DllImport(Dll)] internal static extern int PaneRecordWrite(nint encoder, byte[] pixels, long time, long duration);
    [DllImport(Dll)] internal static extern int PaneRecordFinalize(nint encoder);
    [DllImport(Dll)] internal static extern void PaneRecordEncoderClose(nint encoder);
    [DllImport(Dll)] internal static extern nint PaneGlassPanelInput(nint window);
    [DllImport(Dll)] internal static extern int PaneRecordPanelCaptureOpen(nint input,int width,int height,int cursor,out nint capture);
    [DllImport(Dll)] internal static extern int PaneRecordCaptureOpen(nint window, Bounds area, int width, int height, int cursor, out nint capture);
    [DllImport(Dll)] internal static extern int PaneRecordRead(nint capture, [Out] byte[] pixels, ref Bounds area);
    [DllImport(Dll)] internal static extern void PaneRecordCaptureClose(nint capture);
    [DllImport(Dll)] internal static extern int PaneRecordOverlayOpen(int show, uint accent, uint danger, out nint overlay);
    [DllImport(Dll)] internal static extern int PaneRecordOverlayState(nint overlay, Bounds area, RecordingStatus status);
    [DllImport(Dll)] internal static extern uint PaneRecordCombo(nint overlay);
    [DllImport(Dll)] internal static extern int PaneRecordDisplayChanged(nint overlay);
    [DllImport(Dll)] internal static extern ulong PaneRecordEchoRevision(nint overlay);
    [DllImport("combase")] internal static extern int RoInitialize(int apartment);
    [DllImport("combase")] internal static extern void RoUninitialize();
    [DllImport(Dll, CharSet=CharSet.Unicode, ExactSpelling=true)] internal static extern int PaneRecordAnimate(nint overlay, string? keys);
    [DllImport(Dll)] internal static extern void PaneRecordBlend(nint overlay, [In,Out] byte[] pixels, int w, int h, Bounds area);
    [DllImport(Dll)] internal static extern void PaneRecordOverlayClose(nint overlay);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] internal static extern bool GetDiskFreeSpaceExW(string folder,out ulong available,out ulong total,out ulong free);
    [DllImport("user32")] internal static extern nint MonitorFromRect(ref Bounds area,uint flags);
    [DllImport("user32")] internal static extern bool IsWindow(nint hwnd);
}
