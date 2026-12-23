using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Settings;

namespace Pane.Services;

internal sealed partial class ScreenshotService
{
    Hotkey? delayKey;
    string? delayHotkeyProblem;
    DispatcherQueueTimer? countdownTimer;
    ScreenRect countdownMonitor;
    ScreenRect? countdownArea;
    nint countdownBorder;
    ScreenshotSource countdownSource;
    long deadline;
    int remaining;
    bool escapeBound, sessionNotification;
    nint powerNotification;
    internal Func<nint,int,uint,uint,bool> BindShortcut { get; init; } = Native.RegisterHotKey;
    internal Func<nint,int,bool> UnbindShortcut { get; init; } = Native.UnregisterHotKey;
    public event EventHandler<ScreenshotCountdown>? Countdown;
    public bool DelayAreaSupported => true;
    public event EventHandler? DelayRequested;

    public string? ProblemOf(ScreenshotHotkey which) => which switch {
        ScreenshotHotkey.Capture => HotkeyProblem, ScreenshotHotkey.Pin => PinHotkeyProblem,
        ScreenshotHotkey.Delay => delayHotkeyProblem,
        >= ScreenshotHotkey.PinsToggle and <= ScreenshotHotkey.ExtractText => managementProblems[(int)which-(int)ScreenshotHotkey.PinsToggle],
        _ => null
    };

    public void RequestDelayed(ScreenshotSource source) => StartCountdown(source,null);
    public void RequestDelayed(ScreenshotSource source, ScreenRect area) => StartCountdown(source,area);

    void StartCountdown(ScreenshotSource source,ScreenRect? area)
    {
        if (!queue.HasThreadAccess) { queue.TryEnqueue(()=>StartCountdown(source,area)); return; }
        if (disposed) return;
        if (countdownTimer!=null) { CancelDelayed(); return; }
        if (CaptureActive || recording) return;
        nint monitor;
        if (area is {} selected)
        {
            if (selected.Width<=0 || selected.Height<=0) return;
            var bounds=new ScreenshotRecordNative.Bounds(selected);
            monitor=ScreenshotRecordNative.MonitorFromRect(ref bounds,0);
        }
        else
        {
            Native.GetCursorPos(out var cursor);
            monitor=GlassPanel.MonitorFromPoint(new GlassPanel.Point { X=cursor.X,Y=cursor.Y },2);
        }
        var info=new GlassPanel.MonitorInfo { Size=Marshal.SizeOf<GlassPanel.MonitorInfo>() };
        if (!GlassPanel.GetMonitorInfoW(monitor,ref info)) return;
        var rect=info.Monitor;
        if (area is {} region && (region.X<rect.Left || region.Y<rect.Top || region.Right>rect.Right || region.Bottom>rect.Bottom)) return;
        countdownMonitor=new(rect.Left,rect.Top,rect.Right-rect.Left,rect.Bottom-rect.Top);
        countdownArea=area;
        countdownSource=source;
        remaining=settings.EffectiveDelay;
        deadline=Stopwatch.GetTimestamp()+remaining*Stopwatch.Frequency;
        countdownTimer=queue.CreateTimer();
        try
        {
            if (area is {} frame)
            {
                var bounds=ScreenshotLongShotNative.Rect(frame);
                uint accent=((App)Microsoft.UI.Xaml.Application.Current).ScreenshotAccent;
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.BorderOpen(bounds,0,out countdownBorder,countdown:true));
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Draw(countdownBorder,bounds,0,0,0,accent,accent));
            }
            if (window!=0)
            {
                escapeBound=BindShortcut(window,4,0x4000,0x1b);
                sessionNotification=WTSRegisterSessionNotification(window,0);
                powerNotification=RegisterSuspendResumeNotification(window,0);
            }
            countdownTimer.IsRepeating=false;
            countdownTimer.Tick+=TickCountdown;
            ScheduleTick();
            Countdown?.Invoke(this,new(remaining,countdownMonitor,countdownArea));
        }
        catch { EndCountdown(-1); throw; }
    }
    void ScheduleTick()
    {
        double seconds=(deadline-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency;
        countdownTimer!.Interval=TimeSpan.FromSeconds(Math.Max(.001,seconds-(remaining-1)));
        countdownTimer.Start();
    }
    void TickCountdown(DispatcherQueueTimer timer,object args)
    {
        if (timer!=countdownTimer) return;
        int next=(int)Math.Ceiling((deadline-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency);
        if (next<=0) { Request(countdownSource); return; }
        bool changed=next!=remaining;
        remaining=next;
        ScheduleTick();
        if(changed) Countdown?.Invoke(this,new(remaining,countdownMonitor,countdownArea));
    }
    public void CancelDelayed()
    {
        if (!queue.HasThreadAccess) { queue.TryEnqueue(CancelDelayed); return; }
        EndCountdown(-1);
    }
    void EndCountdown(int value)
    {
        if (countdownTimer==null) return;
        countdownTimer.Stop();
        countdownTimer.Tick-=TickCountdown;
        countdownTimer=null;
        if (countdownBorder!=0)
        {
            ScreenshotLongShotNative.ShowBorder(countdownBorder,false);
            ScreenshotLongShotNative.BorderClose(countdownBorder);
            countdownBorder=0;
        }
        if (escapeBound) UnbindShortcut(window,4);
        if (sessionNotification) WTSUnRegisterSessionNotification(window);
        if (powerNotification!=0) UnregisterSuspendResumeNotification(powerNotification);
        escapeBound=sessionNotification=false;
        powerNotification=0;
        var ended=new ScreenshotCountdown(value,countdownMonitor,countdownArea);
        countdownArea=null;
        // 同步通知宿主收起倒计时条的两个窗口，再等桌面合成完成，Request 随后才触发冻结。
        if (!disposed) Countdown?.Invoke(this,ended);
        if (value==0) DwmFlush();
    }
    [DllImport("wtsapi32")] static extern bool WTSRegisterSessionNotification(nint hwnd,uint flags);
    [DllImport("wtsapi32")] static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    [DllImport("user32")] static extern nint RegisterSuspendResumeNotification(nint recipient,uint flags);
    [DllImport("user32")] static extern bool UnregisterSuspendResumeNotification(nint handle);
    [DllImport("dwmapi")] static extern int DwmFlush();
}
