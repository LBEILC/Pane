using System.Runtime.InteropServices;
using System.Text;

// 只注册本次测试独占的隐藏顶层窗口，在所属线程内销毁。
internal sealed class FakeArkeWindow : IDisposable
{
    internal enum Behavior { Reply, Silent, Slow, WrongTag, WrongProcess, Oversize, Delay }
    internal volatile Behavior Mode;
    internal volatile int Requests;
    internal nint LastReply, LastAccepted;
    internal bool ValidRequest = true;
    internal readonly ManualResetEventSlim Entered = new(), Release = new();
    internal const string Sample = """{"v":1,"windows":[{"hwnd":"0x123","tabs":[{"panes":[{"location":{"path":"D:\\TestArke","kind":"folder"}}]}]}]}""";
    readonly string className;
    readonly WndProc procedure;
    readonly Thread thread;
    readonly TaskCompletionSource<nint> ready = new();
    internal nint Window => ready.Task.GetAwaiter().GetResult();

    internal FakeArkeWindow(string name)
    {
        if (!name.StartsWith("PaneTestArke-", StringComparison.Ordinal)) throw new ArgumentException(nameof(name));
        className = name;
        procedure = Receive;
        thread = new Thread(Run) { IsBackground = true };
        thread.Start();
        _ = Window;
    }

    void Run()
    {
        var instance = GetModuleHandleW(null);
        var cls = new WindowClass { Procedure = Marshal.GetFunctionPointerForDelegate(procedure), Instance = instance, Name = className };
        if (RegisterClassW(ref cls) == 0) { ready.SetException(new Exception("注册假窗口失败")); return; }
        try
        {
            var hwnd = CreateWindowExW(0, className, null, 0, 0, 0, 0, 0, 0, 0, instance, 0);
            if (hwnd == 0) { ready.SetException(new Exception("创建假窗口失败")); return; }
            ready.SetResult(hwnd);
            while (GetMessageW(out var msg, 0, 0, 0) > 0) DispatchMessageW(ref msg);
            DestroyWindow(hwnd);
        }
        finally { UnregisterClassW(className, instance); }
    }

    nint Receive(nint hwnd, uint msg, nint sender, nint data)
    {
        if (msg == 0x10) { PostQuitMessage(0); return 0; }
        if (msg != 0x4A) return DefWindowProcW(hwnd, msg, sender, data);
        try
        {
            var request = Marshal.PtrToStructure<CopyData>(data);
            ValidRequest &= request.Tag == 0x454B5241 && Marshal.PtrToStringUTF8(request.Bytes, request.Size) == """{"v":1,"cmd":"state","selection":false}""";
            LastReply = sender;
            Interlocked.Increment(ref Requests);
            var mode = Mode;
            Entered.Set();
            if (mode == Behavior.Slow) { Thread.Sleep(180); return 0; }
            if (mode == Behavior.Silent) return 1;
            if (mode == Behavior.Delay && !Release.Wait(90)) return 0;
            var bytes = mode == Behavior.Oversize ? new byte[1024 * 1024 + 1] : Encoding.UTF8.GetBytes(Sample);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                var reply = new CopyData { Tag = mode == Behavior.WrongTag ? 1 : 0x454B5241, Size = bytes.Length, Bytes = pin.AddrOfPinnedObject() };
                SendMessageTimeoutW(sender, msg, mode == Behavior.WrongProcess ? GetDesktopWindow() : hwnd,
                    ref reply, 2, 100, out LastAccepted);
            }
            finally { pin.Free(); }
            return 1;
        }
        catch (Exception) { ValidRequest = false; return 0; }
    }

    public void Dispose()
    {
        PostMessageW(Window, 0x10, 0, 0);
        if (!thread.Join(3000)) throw new TimeoutException("假窗口没有退出");
        Entered.Dispose();
        Release.Dispose();
        GC.KeepAlive(procedure);
    }

    [StructLayout(LayoutKind.Sequential)] struct CopyData { internal nint Tag; internal int Size; internal nint Bytes; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct WindowClass
    {
        internal uint Style;
        internal nint Procedure;
        internal int ExtraClass, ExtraWindow;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu, Name;
    }
    [StructLayout(LayoutKind.Sequential)] struct Message
    {
        internal nint Window; internal uint Id; internal nint WParam, LParam;
        internal uint Time; internal int X, Y; internal uint Private;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate nint WndProc(nint hwnd, uint msg, nint sender, nint data);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern ushort RegisterClassW(ref WindowClass cls);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern bool UnregisterClassW(string name, nint instance);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint CreateWindowExW(int ex, string cls, string? title, int style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] static extern int GetMessageW(out Message msg, nint hwnd, uint first, uint last);
    [DllImport("user32")] static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32")] static extern nint DefWindowProcW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32")] static extern bool PostMessageW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32")] static extern void PostQuitMessage(int code);
    [DllImport("user32")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] static extern nint GetDesktopWindow();
    [DllImport("user32")] static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint sender, ref CopyData data, uint flags, uint timeout, out nint result);
}
