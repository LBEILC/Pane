using System.ComponentModel;
using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services;

internal sealed class ScreenshotFrame : IScreenshotFrame
{
    internal sealed record Node(nint Handle, ScreenRect Bounds, List<Node> Children);
    readonly List<ScreenshotMonitor> monitors = [];
    readonly List<Node> windows = [];
    readonly Dictionary<(int,int), IReadOnlyList<ScreenshotElement>> cache = [];
    // 无响应的第三方 UIA 提供程序最多占用一个后台线程。
    static readonly SemaphoreSlim automation = new(1);
    volatile bool disposed;
    public IReadOnlyList<ScreenshotMonitor> Monitors => monitors;
    internal List<int> Backends { get; } = [];
    readonly Func<nint,int,int,Native.Rect[],int,int> elements;
    internal ScreenshotFrame(IEnumerable<Node> snapshot,Func<nint,int,int,Native.Rect[],int,int>? elements=null)
    {
        windows.AddRange(snapshot);
        this.elements=elements??PaneScreenshotElements;
    }

    internal static ScreenshotFrame Freeze(CancellationToken token)
    {
        var frame = new ScreenshotFrame(SnapshotWindows());
        List<nint> displays = [];
        if (!EnumDisplayMonitors(0,0,(monitor,_,_,_) => { displays.Add(monitor); return true; },0) || displays.Count==0)
            throw new Win32Exception();
        foreach (var monitor in displays)
        {
            token.ThrowIfCancellationRequested();
            MonitorInfo info = new() { Size=Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(monitor,ref info)) throw new Win32Exception();
            var bounds = Rect(info.Bounds);
            var pixels = new byte[checked(bounds.Width * bounds.Height * 4)];
            int backend = PaneScreenshot(monitor,bounds.X,bounds.Y,bounds.Width,bounds.Height,pixels);
            if (backend==0) throw new IOException("无法捕获显示器");
            frame.Backends.Add(backend);
            var scale = GetDpiForMonitor(monitor,0,out uint dpi,out _)==0 ? dpi/96d : 1d;
            frame.monitors.Add(new(new(bounds.Width,bounds.Height,pixels),bounds,scale,(info.Flags&1)!=0));
        }
        token.ThrowIfCancellationRequested();
        return frame;
    }

    internal static List<Node> SnapshotWindows()
    {
        List<Node> windows=[];
        EnumWindows((window, _) => { if (ReadNode(window,true) is {} node) windows.Add(node); return true; },0);
        return windows;
    }

    static Node? ReadNode(nint window,bool top)
    {
        if (!IsWindowVisible(window) || IsIconic(window)) return null;
        if (top && DwmGetWindowAttribute(window,14,out int cloaked,4)==0 && cloaked!=0) return null;
        Native.Rect rect=default;
        if (!top || DwmGetWindowAttribute(window,9,out rect,16)!=0 || rect.Right<=rect.Left || rect.Bottom<=rect.Top)
            if (!Native.GetWindowRect(window,out rect)) return null;
        var bounds=Rect(rect);
        if (bounds.Width<=0 || bounds.Height<=0) return null;
        if (top)
        {
            const int transparent=0x20, layered=0x80000, noActivate=0x08000000, toolWindow=0x80, topmost=8;
            int style=GetWindowLongW(window,-20);
            if ((style&transparent)!=0 || ((style&layered)!=0 &&
                GetLayeredWindowAttributes(window,out _,out byte alpha,out uint flags) && (flags&2)!=0 && alpha==0)) return null;
            // 某些桌面控制条拥有整屏大小的宿主；正常的全屏应用仍参与吸附。
            if ((style&(noActivate|toolWindow|topmost))==(noActivate|toolWindow|topmost))
            {
                var info=new MonitorInfo { Size=Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfoW(MonitorFromWindow(window,0),ref info) &&
                    rect.Left<=info.Bounds.Left && rect.Top<=info.Bounds.Top &&
                    rect.Right>=info.Bounds.Right && rect.Bottom>=info.Bounds.Bottom) return null;
            }
            var name=new System.Text.StringBuilder(64);
            GetClassNameW(window,name,name.Capacity);
            string windowClass=name.ToString();
            if (windowClass is "Progman" or "WorkerW") return null;
            if (windowClass.StartsWith(Hosting.ScreenshotWindow.OverlayClassPrefix,StringComparison.Ordinal))
            {
                GetWindowThreadProcessId(window,out uint pid);
                if(pid==Environment.ProcessId) return null;
            }
        }
        List<Node> children=[];
        for (var child=GetTopWindow(window);child!=0;child=GetWindow(child,2))
            if (ReadNode(child,false) is {} item) children.Add(item);
        return new(window,bounds,children);
    }

    public IReadOnlyList<ScreenshotElement> WindowsAt(int x,int y)
    {
        var node=windows.Find(w=>w.Bounds.Contains(x,y));
        if (node==null) return [];
        var root=node.Handle;
        List<ScreenshotElement> result=[];
        while (node!=null)
        {
            result.Add(new(node.Bounds,ScreenshotElementKind.Window,null,root));
            node=node.Children.Find(w=>w.Bounds.Contains(x,y));
        }
        result.Reverse();
        return result;
    }

    public async Task<IReadOnlyList<ScreenshotElement>> ElementsAtAsync(int x,int y,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fallback=WindowsAt(x,y);
        if (fallback.Count==0) return fallback;
        lock(cache) if(cache.TryGetValue((x,y),out var found)) return found;
        var root=fallback[^1].Window;
        if (!automation.Wait(0)) return fallback;
        var work=Task.Run(() =>
        {
            try
            {
                Native.Rect[] rects=new Native.Rect[64];
                int count=elements(root,x,y,rects,rects.Length);
                if (count==0) return fallback;
                List<ScreenshotElement> result=[];
                foreach(var raw in rects.AsSpan(0,count))
                {
                    var bounds=Rect(raw);
                    if (bounds!=fallback[^1].Bounds && !result.Any(e=>e.Bounds==bounds))
                        result.Add(new(bounds,ScreenshotElementKind.Control,null));
                }
                if (result.Count==0) return fallback;
                result.Add(fallback[^1]);
                lock(cache) if (!disposed) { if(cache.Count>=128) cache.Clear(); cache[(x,y)]=result; }
                return (IReadOnlyList<ScreenshotElement>)result;
            }
            finally { automation.Release(); }
        });
        try { return await work.WaitAsync(TimeSpan.FromMilliseconds(50),cancellationToken).ConfigureAwait(false); }
        catch(TimeoutException) { return fallback; }
    }

    public void Dispose() { disposed=true; monitors.Clear(); windows.Clear(); lock(cache) cache.Clear(); }
    static ScreenRect Rect(Native.Rect r)=>new(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top);
    [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public Native.Rect Bounds,Work; public uint Flags; }
    delegate bool MonitorCallback(nint monitor,nint dc,nint rect,nint data);
    delegate bool WindowCallback(nint hwnd,nint data);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(nint dc,nint clip,MonitorCallback callback,nint data);
    [DllImport("user32")] static extern bool GetMonitorInfoW(nint monitor,ref MonitorInfo info);
    [DllImport("shcore")] static extern int GetDpiForMonitor(nint monitor,int type,out uint x,out uint y);
    [DllImport("user32")] static extern bool EnumWindows(WindowCallback callback,nint data);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);
    [DllImport("user32")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetClassNameW(nint hwnd,System.Text.StringBuilder name,int count);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint hwnd,int attribute,out Native.Rect value,int size);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint hwnd,int attribute,out int value,int size);
    [DllImport("user32")] static extern int GetWindowLongW(nint hwnd,int index);
    [DllImport("user32")] static extern bool GetLayeredWindowAttributes(nint hwnd,out uint key,out byte alpha,out uint flags);
    [DllImport("user32")] static extern nint MonitorFromWindow(nint hwnd,uint fallback);
    [DllImport("user32")] static extern nint GetTopWindow(nint hwnd);
    [DllImport("user32")] static extern nint GetWindow(nint hwnd,uint relation);
    [DllImport("Pane.Screenshot.dll")] static extern int PaneScreenshot(nint monitor,int x,int y,int w,int h,[Out] byte[] pixels);
    [DllImport("Pane.Screenshot.dll")] static extern int PaneScreenshotElements(nint root,int x,int y,[Out] Native.Rect[] rects,int capacity);
}
