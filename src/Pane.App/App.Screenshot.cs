using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.System;

namespace Pane;

public sealed partial class App
{
    ScreenshotService? screenshot;
    public IScreenshotService? Screenshot=>screenshot;
    public Func<IScreenshotFrame,ScreenshotMonitor,UIElement>? CreateScreenshotView { get; set; }
    readonly List<ScreenshotWindow> screenshotWindows=[];
    readonly HashSet<ScreenshotWindow> pins=[];
    IScreenshotFrame? screenshotFrame;
    CancellationTokenSource? screenshotSession;
    Task<IScreenshotFrame>? freezing;
    bool closingScreenshot;
    [System.Runtime.InteropServices.DllImport("dwmapi")] static extern int DwmFlush();
    partial void OnFrameFrozen();

    sealed class ScreenshotModule(App app):Capability(app,ModuleIds.Screenshot,ModuleCategory.System,"scissors")
    {
        public override Task StartAsync(CancellationToken token)
        {
            var service=new ScreenshotService(App.Store.DirectoryPath,!App.demo,store:App.Store) {
                DuplicateLocalKey=key=>Settings.HotkeyPolicy.DuplicateLocalKey(App.Store.Current,key) };
            service.SetRecording(App.recordingHotkey);
            try { service.Apply(Settings.HotkeyPolicy.Screenshot(App.Store.Current)); }
            catch { service.Dispose(); throw; }
            service.Requested+=App.OnScreenshot;
            service.RecordRequested+=App.OnRecordRequested;
            service.ExtractRequested+=App.OnExtractRequested;
            service.DelayRequested+=App.OnDelayRequested;
            service.Countdown+=App.OnScreenshotCountdown;
            service.PinRequested+=App.OnPinRequested;
            service.PinInCapture+=App.OnPinInCapture;
            service.PinsToggleRequested+=App.OnPinsToggleRequested;
            service.PinRestoreRequested+=App.OnPinRestoreRequested;
            service.PinPassThroughOffRequested+=App.OnPinPassThroughOffRequested;
            App.screenshot=service;
            Services.Launcher.CommandSource.RecordingAvailable=App.CanRecord;
            return Task.CompletedTask;
        }
        public override async Task StopAsync(CancellationToken token)
        {
            if(App.screenshot is {} service)
            {
                var pending=App.freezing;
                service.CancelDelayed();
                service.Requested-=App.OnScreenshot;
                service.RecordRequested-=App.OnRecordRequested;
                service.ExtractRequested-=App.OnExtractRequested;
                service.DelayRequested-=App.OnDelayRequested;
                Services.Launcher.CommandSource.RecordingAvailable=false;
                service.Countdown-=App.OnScreenshotCountdown;
                service.PinRequested-=App.OnPinRequested;
                service.PinInCapture-=App.OnPinInCapture;
                service.PinsToggleRequested-=App.OnPinsToggleRequested;
                service.PinRestoreRequested-=App.OnPinRestoreRequested;
                service.PinPassThroughOffRequested-=App.OnPinPassThroughOffRequested;
                App.CloseScreenshot();
                foreach(var pin in App.pins.ToArray()) pin.Close();
                App.ForgetScreenshotState();
                service.Dispose();
                App.screenshot=null;
                if(pending!=null)
                    try { (await pending).Dispose(); } catch(OperationCanceledException) { }
            }
        }
    }
    void OnPinRequested(object? sender, EventArgs args) => PinFromClipboard();
    void OnPinInCapture(object? sender, EventArgs args) => PinFromCapture();
    async void OnScreenshot(object? sender,ScreenshotSource source)
    {
        if(closing || sender is not ScreenshotService service || service.CaptureActive) return;
        using var session=CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        screenshotSession=session;
        service.OverlayActive=true;
        try
        {
            string? origin=source switch {
                ScreenshotSource.Launcher=>"launcher", ScreenshotSource.SuperPanel=>"super",
                ScreenshotSource.Tray=>"tray", _=>null };
            if(origin!=null)
            {
                if(panels.TryGetValue(origin,out var panel)) panel.HideImmediately();
                System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(DwmFlush());
            }
            RefreshShortcutSuspension();
            gestureService?.SetRecognitionEnabled(false);
            ApplySuperSettings();
            folderJump?.Apply(Store.Current.FolderJump with {Enabled=false});
            // 设计预览（只在演示模式）：用假屏幕代替真实冻结，见 App.ScreenshotDesign.cs
            var pending=DesignFreeze?.Invoke(session.Token)??service.FreezeAsync(session.Token);
            freezing=pending;
            IScreenshotFrame frame;
            try { frame=await pending; }
            finally { if(freezing==pending) freezing=null; }
            if(session.IsCancellationRequested) { frame.Dispose(); return; }
            screenshotFrame=frame;
            OnFrameFrozen();
            Native.GetCursorPos(out var point);
            ScreenshotWindow? focus=null;
            foreach(var monitor in frame.Monitors)
            {
                var host=new ScreenshotWindow(monitor.Bounds,false);
                screenshotWindows.Add(host);
                var root=new Grid {IsTabStop=true};
                var bitmap=new WriteableBitmap(monitor.Image.Width,monitor.Image.Height);
                using(var buffer=bitmap.PixelBuffer.AsStream()) buffer.Write(monitor.Image.Pixels);
                bitmap.Invalidate();
                root.Children.Add(new Image {Source=bitmap,Stretch=Stretch.Fill});
                if(CreateScreenshotView?.Invoke(frame,monitor) is {} controls) root.Children.Add(controls);
                root.AddHandler(UIElement.KeyDownEvent,new KeyEventHandler((_,e)=>{
                    if(e.Key==VirtualKey.Escape) {e.Handled=true;CloseScreenshot();}
                }),false);
                host.SetContent(root);
                host.Closed+=()=>{screenshotWindows.Remove(host);CloseScreenshot();};
                if(monitor.Bounds.Contains(point.X,point.Y)) focus=host;
            }
            foreach(var host in screenshotWindows) if(host!=focus) host.Show(false);
            (focus??screenshotWindows[0]).Show(!demo);   // 演示模式不抢前台（截图核对时不打扰正在用的电脑）
            // 取消源随窗口存活；等待关闭或能力停用。
            await Task.Delay(Timeout.Infinite,session.Token);
        }
        catch(OperationCanceledException) when(session.IsCancellationRequested) { }
        catch(Exception error) { ReportFailure(Pane.Localization.Strings.Screenshot_Title,error); }   // 提示写「截图失败：原因」
        finally { if(screenshotSession==session) CloseScreenshot(); }
    }

    public void CloseScreenshot()
    {
        if(closingScreenshot || screenshotSession==null) return;
        closingScreenshot=true;
        try
        {
            screenshotSession.Cancel();
            screenshotSession=null;
            foreach(var host in screenshotWindows.ToArray()) host.Close();
            screenshotWindows.Clear();
            screenshotFrame?.Dispose();
            screenshotFrame=null;
            if(screenshot!=null) screenshot.OverlayActive=false;
            if(closing) return;
            RefreshShortcutSuspension();
            gestureService?.SetRecognitionEnabled(gestureModule);
            ApplySuperSettings();
            folderJump?.Apply(Store.Current.FolderJump);
        }
        finally { closingScreenshot=false; }
    }
    public ScreenshotWindow OpenScreenshotPin(ScreenRect bounds,Func<ScreenshotWindow,UIElement> createView)
    {
        if(screenshot==null) throw new InvalidOperationException("截图能力已停用");
        var host=new ScreenshotWindow(bounds,true);
        try
        {
            host.SetContent(createView(host));
            host.Closed+=()=>pins.Remove(host);
            pins.Add(host);
            host.Show(false);
            return host;
        }
        catch { host.Close(); throw; }
    }
}
