using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Pane.Contracts;
using static Pane.Services.ScreenshotLongShotNative;

namespace Pane.Services;

internal sealed partial class ScreenshotService
{
    const int LongEscapeId = 176;
    ScreenshotLongShot? activeLongShot;
    internal ScreenshotLongShotInput ScrollInput { get; init; } = new();
    public bool LongShotSupported => true;

    public ILongShot? StartLongShot(ScreenRect area, nint window, int previewWidth, int previewHeight) =>
        StartLongShot(area, window, previewWidth, previewHeight, previewHeight, previewWidth);

    public ILongShot? StartLongShot(ScreenRect area, nint window, int previewWidth, int previewHeight, int stripWidth, int stripHeight)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if (CaptureActive || recording) return null;
        if (area.Width <= 0 || area.Height <= 0 || area.Width > LongShotLimits.MaxExtent || area.Height > LongShotLimits.MaxExtent ||
            (long)area.Width * area.Height > LongShotLimits.MaxPixels) throw new ArgumentOutOfRangeException(nameof(area));
        EndCountdown(-1);
        bool escape = bind && this.window != 0;
        if (escape && !BindShortcut(this.window,LongEscapeId,0x4000,0x1b)) throw new Win32Exception();
        void Release()
        {
            if (escape) UnbindShortcut(this.window,LongEscapeId);
            activeLongShot = null;
        }
        try
        {
            if (window==0) DwmFlush();
            var app = (App)Microsoft.UI.Xaml.Application.Current;
            var warning = (Windows.UI.Color)app.Resources["PaneWarningColor"];
            uint orange = (uint)warning.R << 16 | (uint)warning.G << 8 | warning.B;
            return activeLongShot = new ScreenshotLongShot(area, window, previewWidth, previewHeight, stripWidth, stripHeight,
                app.ScreenshotAccent,orange,queue,settings.LongShotTrim,SaveFolder,Release,ScrollInput);
        }
        catch { Release(); throw; }
    }

    internal static string PublishLongShot(string staging, string folder, CancellationToken ct) =>
        FinishSave(staging,folder,SaveStem(),".png",ct);
}

// 输入与取图分开，隔离桌面的探针可以把滚轮直接送到自己的窗口。
internal class ScreenshotLongShotInput
{
    internal virtual bool Move(Native.Point p) => SetCursorPos(p.X,p.Y);
    internal virtual bool Position(out Native.Point p) => Native.GetCursorPos(out p);
    internal virtual nint At(Native.Point p) => WindowFromPoint(p);
    internal virtual nint Foreground => Native.GetForegroundWindow();
    internal bool Scroll(nint target, Native.Point center, LongShotDirection direction, bool fallback)
    {
        bool horizontal = direction is LongShotDirection.Left or LongShotDirection.Right;
        int delta = direction is LongShotDirection.Up or LongShotDirection.Right ? 120 : -120;
        return SendWheel(target, center, horizontal, delta, fallback);
    }

    internal virtual bool SendWheel(nint target, Native.Point center, bool horizontal, int delta, bool fallback) =>
        fallback ? ShiftWheel(target, center, -delta) : Wheel(horizontal, delta);
    internal bool CanRoute(nint hit,nint active) => GetAncestor(hit,2)==GetAncestor(active,2) ||
        ScreenshotLongShotNative.PointerWheelRouting();
    internal virtual int ReadActivity(nint border,out uint down) => Activity(border,out down);
}

internal sealed class ScreenshotLongShot : ILongShot
{
    readonly nint hwnd;
    readonly ScreenRect initialArea;
    readonly Native.Rect initialWindow;
    readonly uint accent, warning;
    readonly DispatcherQueueTimer timer;
    readonly bool trim;
    readonly Func<string?,string> saveFolder;
    readonly Action release;
    readonly ScreenshotLongShotInput input;
    readonly nint scrollRoot;
    readonly CancellationTokenSource lifetime = new();
    readonly object outputGate = new();
    readonly ScreenshotLongShotDocument document;
    nint source, border, target, foreground;
    ScreenRect area;
    Native.Point center;
    byte[] scratch;
    readonly List<byte[]> buffers = [];
    TimeSpan readCost;
    ScreenshotImage observed;
    // 滚动输入停了这么久画面还在大片变化（视频之类），按停住处理一次，不无限等下去。
    const int Restless = 1500;
    // 页面有循环动画时一次对不上，先再看这么久的动画，仍对不上才提示。
    const int Patience = 1000;
    bool inRead, stopped, disposed, automatic, dirty, advanced, awaitingWheel, fallback, scrolled;
    int emptySteps, manualAttempts, nextInterval = 160;
    long lastRead, changedAt, sentAt, nextWheel, lastNotified, lastManual, lastActive;
    LongShotProgress notified;

    internal ScreenshotLongShot(ScreenRect area, nint hwnd, int pw, int ph, int sw, int sh, uint accent, uint warning,
        DispatcherQueue queue, bool trim, Func<string?,string> folder, Action release, ScreenshotLongShotInput input)
    {
        initialArea = this.area = area;
        this.hwnd = hwnd;
        this.accent = accent;
        this.warning = warning;
        this.trim = trim;
        saveFolder = folder;
        this.release = release;
        this.input = input;
        scrollRoot=hwnd!=0 ? hwnd : GetAncestor(input.At(new() { X=area.X+area.Width/2,Y=area.Y+area.Height/2 }),2);
        if (hwnd != 0 && !Native.GetWindowRect(hwnd,out initialWindow)) throw new Win32Exception();
        timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(67);
        try
        {
            Marshal.ThrowExceptionForHR(Open(hwnd,Rect(area),out source));
            byte[] first = new byte[checked(area.Width*area.Height*4)];
            Marshal.ThrowExceptionForHR(Read(source,first,true));
            observed = new(area.Width,area.Height,first);
            document = new(observed,pw,ph,sw,sh);
            notified = document.Progress;
            buffers.Add(first);
            scratch = FreeBuffer();
            Marshal.ThrowExceptionForHR(BorderOpen(Rect(area),hwnd,out border));
            DrawBorder();
            timer.Tick += Tick;
            if (Progress.Status==LongShotStatus.Limit) Stop();
            else timer.Start();
        }
        catch
        {
            if (border!=0) BorderClose(border);
            if (source!=0) Close(source);
            document?.Dispose();
            throw;
        }
    }

    internal ScreenRect Area => area;
    internal void SetPanel(nint visual)
    {
        if (source!=0) SetPanelWindow(source,visual);
    }
    public LongShotProgress Progress => document.Progress;
    public event EventHandler<LongShotProgress>? Changed;
    public event EventHandler? FinishRequested;
    public event EventHandler? CancelRequested;
    internal void Finish() => FinishRequested?.Invoke(this,EventArgs.Empty);
    internal void Cancel() => CancelRequested?.Invoke(this,EventArgs.Empty);

    public bool AutoScroll
    {
        get => automatic;
        set
        {
            if (stopped || value==automatic) return;
            if (!value)
            {
                automatic = awaitingWheel = false;
                SetStatus(LongShotStatus.Stitching);
                return;
            }
            if (Progress.Status is LongShotStatus.Mismatch or LongShotStatus.TooFast) return;
            center = new() { X=area.X+area.Width/2,Y=area.Y+area.Height/2 };
            foreground = input.Foreground;
            target = input.At(center);
            if (target==0 || GetAncestor(target,2)!=scrollRoot) { SetStatus(LongShotStatus.AutoPaused); return; }
            if (!input.CanRoute(target,foreground)) { SetStatus(LongShotStatus.AutoBlocked); return; }
            if (!input.Move(center)) { SetStatus(LongShotStatus.AutoBlocked); return; }
            automatic = true;
            advanced = fallback = false;
            emptySteps = manualAttempts = 0;
            nextWheel = 0;
            SetStatus(LongShotStatus.AutoScrolling);
        }
    }

    bool TargetUnchanged() => input.Position(out var p) &&
        (long)(p.X-center.X)*(p.X-center.X)+(long)(p.Y-center.Y)*(p.Y-center.Y)<=36 &&
        input.At(p)==target && input.Foreground==foreground;

    bool KnownBottom()
    {
        // 原生滚动条可以在首次滚动前就证明位于底端。
        for (nint w=target; w!=0; w=NativeParent(w))
        {
            var info = new ScrollInfo { Size=(uint)Marshal.SizeOf<ScrollInfo>(), Mask=7 };
            if (GetScrollInfo(w,Progress.Horizontal ? 0 : 1,ref info) && info.Max>info.Min)
                return Progress.Direction is LongShotDirection.Up or LongShotDirection.Left
                    ? info.Pos <= info.Min : info.Pos >= info.Max-Math.Max(0,(int)info.Page-1);
        }
        return advanced;
    }

    static nint NativeParent(nint w) => GetAncestor(w,1);

    async void Tick(DispatcherQueueTimer sender, object args)
    {
        if (stopped || inRead) return;
        try
        {
            int activity = input.ReadActivity(border,out uint down);
            if (activity<0) { Lost(); return; }
            bool active=activity>0 || dirty || manualAttempts>0;
            // 手动滚动时加密采样，相邻两帧才有足够重叠。内框每次回读都要暂隐、回读慢的窗口也不加密。
            bool dense=active && !automatic && readCost<TimeSpan.FromMilliseconds(16) && !InsideBorder(border);
            var interval=TimeSpan.FromMilliseconds(dense ? 33 : active || automatic ? 67 : 180);
            if (timer.Interval!=interval) timer.Interval=interval;
            if (hwnd!=0)
            {
                if (!Native.GetWindowRect(hwnd,out var bounds) || IsIconic(hwnd)) { Lost(); return; }
                var moved = initialArea with { X=initialArea.X+bounds.Left-initialWindow.Left,Y=initialArea.Y+bounds.Top-initialWindow.Top };
                if (area!=moved)
                {
                    area=moved;
                    DrawBorder();
                    Changed?.Invoke(this,Progress);
                }
            }
            if (automatic && !TargetUnchanged()) EndAuto(LongShotStatus.AutoPaused);
            if (stopped) return;
            long now = Environment.TickCount64;
            if (activity>0) { lastActive=now; scrolled=true; }
            if (!automatic && down>0) { manualAttempts += (int)Math.Min(down,3u); lastManual=now; }
            if (hwnd!=0 && activity==0 && !dirty && !automatic && manualAttempts==0 && now-lastRead<2000) { Notify(); return; }
            if (now-lastRead<(dense ? 30 : 67)) return;
            lastRead=now;
            inRead=true;
            var handle=source;
            bool inside=InsideBorder(border);
            bool hideFrame=inside && ReadsScreen(handle);
            int result;
            try
            {
                // 整屏的内框仅在屏幕回读时暂隐，窗口独立采集照常画框。
                if (hideFrame) ShowBorder(border,false);
                long started=System.Diagnostics.Stopwatch.GetTimestamp();
                result=await Task.Run(()=>Read(handle,scratch,false));
                readCost=System.Diagnostics.Stopwatch.GetElapsedTime(started);
                // 本帧中途由窗口采集降级到屏幕时，下次去框后再接纳画面。
                if (result==0 && inside && !hideFrame && ReadsScreen(handle)) result=1;
            }
            finally
            {
                if (!stopped && hideFrame) ShowBorder(border,true);
                inRead=false;
                if (stopped && source!=0) { Close(source); source=0; }
            }
            if (stopped) return;
            Marshal.ThrowExceptionForHR(result);
            now=Environment.TickCount64;
            bool changed=result==0 && !scratch.AsSpan().SequenceEqual(observed.Pixels);
            bool moving=false;
            if (changed)
            {
                var previous=observed;
                observed=new(area.Width,area.Height,scratch);
                bool scrolling=automatic ? awaitingWheel && now-sentAt<650 : activity>0;
                inRead=true;
                try { moving=await Task.Run(()=>document.Watch(previous,observed,scrolling,MinorChange(previous.Pixels,observed.Pixels))); }
                finally { Returned(); }
                if (stopped) return;
                if (!dirty || moving) changedAt=now;
                scratch=FreeBuffer();
                dirty=true;
            }
            // 自动滚动一步一停，两次读到同一画面即算停稳。手动滚动按时间判断，快滚途中的短暂停顿不当成停稳。
            bool settled=dirty && (now-changedAt>=120 || automatic && !changed && result==0);
            // 自动滚动发出一格、或手动滚过之后，画面一直停不下来：到点也判断一次。
            bool forced=!settled && dirty && (automatic ? awaitingWheel && now-sentAt>=Restless : scrolled && now-lastActive>=Restless);
            if (settled || forced || moving && !automatic)
            {
                LongShotStep step;
                bool final=settled || forced;
                inRead=true;
                try { step=await Task.Run(()=>document.Plan(observed,final)); }
                finally { Returned(); }
                if (stopped) return;
                // 动画还没看全时先不下结论，接着看几帧。
                if (settled && step.Unmatched && document.Lively && now-changedAt<Patience) { Notify(); return; }
                if (final) { dirty=false; if (activity==0) scrolled=false; }
                int added=document.Apply(step,automatic);
                if (added>0)
                {
                    manualAttempts=emptySteps=0;
                    advanced=true;
                    awaitingWheel=false;
                    nextInterval=Math.Clamp(240-added*2,80,240);
                    nextWheel=Math.Max(now,sentAt+nextInterval);
                }
                if (automatic && fallback && Progress.Status==LongShotStatus.Mismatch) EndAuto(LongShotStatus.AutoBlocked);
                else if (Progress.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch) automatic=awaitingWheel=false;
                if (Progress.Status==LongShotStatus.Limit) Stop();
                DrawBorder();
            }
            if (automatic && awaitingWheel && !dirty && now-sentAt>=Math.Max(nextInterval,220))
            {
                awaitingWheel=false;
                emptySteps++;
                if (emptySteps>=3 && KnownBottom()) EndAuto(LongShotStatus.Bottom);
                else if (emptySteps>=5) EndAuto(LongShotStatus.AutoBlocked);
                else if (emptySteps>=2 && Progress.Horizontal && !advanced) fallback=true;
            }
            if (automatic && !dirty && !awaitingWheel && now>=nextWheel)
            {
                // 取图返回界面线程后再次核对目标，避免把这一格送给刚刚接管鼠标的窗口。
                if (!TargetUnchanged()) EndAuto(LongShotStatus.AutoPaused);
                else if (!input.Scroll(target,center,Progress.Direction,fallback)) EndAuto(LongShotStatus.AutoBlocked);
                else { awaitingWheel=true; sentAt=now; }
            }
            if (!automatic && manualAttempts>=3 && !dirty && now-lastManual>=120 && Progress.Status is not
                (LongShotStatus.Mismatch or LongShotStatus.TooFast or LongShotStatus.Limit))
            {
                manualAttempts=0;
                document.Status(LongShotStatus.Bottom);
            }
            Notify();
        }
        catch (Exception) when (!disposed) { Lost(); }
        catch (Exception) when (disposed) { }
    }

    // 后台比对结束。期间已经停止的，这时才关闭采集。
    void Returned()
    {
        inRead=false;
        if (stopped && source!=0) { Close(source); source=0; }
    }

    // 末帧、候选帧和刚读到的帧各占一块，其余循环使用。
    byte[] FreeBuffer()
    {
        foreach (var buffer in buffers)
            if (!ReferenceEquals(buffer,observed.Pixels) && !document.Holds(buffer)) return buffer;
        var added=GC.AllocateUninitializedArray<byte>(observed.Pixels.Length);
        buffers.Add(added);
        return added;
    }

    // 小光标和悬浮控件的动画不应让已经停稳的正文永远等不到匹配。
    static bool MinorChange(byte[] previous, byte[] current)
    {
        var a=MemoryMarshal.Cast<byte,uint>(previous);
        var b=MemoryMarshal.Cast<byte,uint>(current);
        int step=Math.Max(1,a.Length/8192), changed=0, limit=(a.Length/step)/50;
        for (int i=0;i<a.Length;i+=step)
            if (a[i]!=b[i] && ++changed>limit) return false;
        return true;
    }

    void EndAuto(LongShotStatus status)
    {
        automatic=awaitingWheel=false;
        manualAttempts=0;
        SetStatus(status);
    }

    void SetStatus(LongShotStatus status) { document.Status(status); Notify(); }

    void Notify()
    {
        var p=Progress;
        long now=Environment.TickCount64;
        if (ReferenceEquals(p,notified) || p.Status==notified.Status && now-lastNotified<100) return;
        notified=p;
        lastNotified=now;
        Changed?.Invoke(this,p);
    }

    void DrawBorder()
    {
        if (border==0) return;
        var p=Progress;
        uint color=p.Status is LongShotStatus.Mismatch or LongShotStatus.TooFast ? warning : accent;
        Marshal.ThrowExceptionForHR(Draw(border,Rect(area),p.FixedTop,p.FixedBottom,(int)p.Direction,color,accent));
    }
    void Lost() { Stop(); SetStatus(LongShotStatus.SourceLost); }
    void Stop()
    {
        if (stopped) return;
        stopped=true;
        automatic=awaitingWheel=false;
        timer.Stop();
        timer.Tick-=Tick;
        if (border!=0) { BorderClose(border); border=0; }
        if (!inRead && source!=0) { Close(source); source=0; }
    }

    public Task<ScreenshotImage> ComposeAsync(CancellationToken ct) => Output(token=>document.Compose(trim,token),ct);
    public Task<string> SaveAsync(string? folder,CancellationToken ct)
    {
        string dir=saveFolder(folder);
        return Output(token=>
        {
            Directory.CreateDirectory(dir);
            string staging=Path.Combine(dir,Path.GetRandomFileName());
            using (new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
            try
            {
                document.WritePng(staging,trim,token);
                return ScreenshotService.PublishLongShot(staging,dir,token);
            }
            finally { File.Delete(staging); }
        },ct);
    }

    async Task<T> Output<T>(Func<CancellationToken,T> make,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        Stop();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        return await Task.Run(()=>
        {
            lock (outputGate)
            {
                linked.Token.ThrowIfCancellationRequested();
                return make(linked.Token);
            }
        },linked.Token);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        Stop();
        lifetime.Cancel();
        release();
        lock (outputGate) document.Dispose();
        lifetime.Dispose();
    }
}
