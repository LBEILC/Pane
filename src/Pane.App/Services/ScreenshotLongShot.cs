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
    byte[]? spare;
    ScreenshotImage observed;
    bool inRead, stopped, disposed, automatic, dirty, advanced, awaitingWheel, fallback;
    int emptySteps, manualAttempts, nextInterval = 160;
    long lastRead, changedAt, sentAt, nextWheel, lastNotified, lastManual;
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
            scratch = GC.AllocateUninitializedArray<byte>(first.Length);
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
            var interval=TimeSpan.FromMilliseconds(activity>0 || automatic || dirty || manualAttempts>0 ? 67 : 180);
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
            if (!automatic && down>0) { manualAttempts += (int)Math.Min(down,3u); lastManual=now; }
            if (hwnd!=0 && activity==0 && !dirty && !automatic && manualAttempts==0 && now-lastRead<2000) { Notify(); return; }
            if (now-lastRead<67) return;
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
                result=await Task.Run(()=>Read(handle,scratch,false));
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
            if (changed)
            {
                var previous=observed;
                if (!dirty || !MinorChange(previous.Pixels,scratch)) changedAt=now;
                observed=new(area.Width,area.Height,scratch);
                if (ReferenceEquals(previous,document.Tail))
                {
                    scratch=spare ?? GC.AllocateUninitializedArray<byte>(scratch.Length);
                    spare=null;
                }
                else scratch=previous.Pixels;
                dirty=true;
                if (now-changedAt<120) return;
            }
            if (dirty && (result==0 || now-changedAt>=120))
            {
                dirty=false;
                var previousTail=document.Tail;
                int added=document.Accept(observed,automatic);
                if (!ReferenceEquals(previousTail,document.Tail)) spare=previousTail.Pixels;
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
