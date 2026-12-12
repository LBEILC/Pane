using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Services;
using Pane.Settings;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace Pane;

public sealed partial class App
{
    [DllImport("user32",EntryPoint="SetParent",SetLastError=true)]
    static extern nint SetProbeParent(nint window,nint parent);

    static ScreenRect ProbeWindowRect(nint hwnd)
    {
        if (!Native.GetWindowRect(hwnd,out var r)) throw new InvalidOperationException("夹具窗口已关闭");
        return new(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top);
    }

    static async Task<ScreenshotImage> DecodeRecordingFrame(RecordingResult result,TimeSpan time)
    {
        var file=await StorageFile.GetFileFromPathAsync(result.Path);
        var movie=new MediaComposition();
        movie.Clips.Add(await MediaClip.CreateFromFileAsync(file));
        using var thumb=await movie.GetThumbnailAsync(time,result.Width,result.Height,VideoFramePrecision.NearestFrame);
        var decoder=await BitmapDecoder.CreateAsync(thumb);
        var data=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,new(),
            ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
        return new((int)decoder.PixelWidth,(int)decoder.PixelHeight,data.DetachPixelData());
    }

    async Task ProbeGlassRecording(ScreenshotService service,List<string> log,Action<bool,string> check)
    {
        var (work,scale)=MonitorAt(new ScreenRect(0,0,1,1));
        int x=work.Left+64,y=work.Top+80;
        var background=new SolidColorBrush(Windows.UI.Color.FromArgb(255,43,125,196));
        var backing=OpenScreenshotPin(new(x-20,y-20,(int)(480*scale)+120,(int)(240*scale)+80),_=>new Grid {Background=background});
        var panel=panels["launcher"];
        var root=(Grid)VisualTreeHelper.GetParent((UIElement)panel.View);
        var marker=new Border { Width=44,Height=36,HorizontalAlignment=HorizontalAlignment.Center,
            VerticalAlignment=VerticalAlignment.Center,Background=new SolidColorBrush(Windows.UI.Color.FromArgb(255,47,224,105)) };
        root.Children.Add(marker);
        var options=new RecordSettings(Folder:Path.Combine(Store.DirectoryPath,"video"),Countdown:0,Cursor:false);
        Store.Update(s=>s with {Screenshot=s.Screenshot with {Record=options}});
        async Task<ScreenshotImage> Reference(ScreenRect rect)
        {
            using var frozen=await service.FreezeAsync(default);
            var m=frozen.Monitors.Single(m=>m.Bounds.Contains(rect.X,rect.Y) && m.Bounds.Contains(rect.Right-1,rect.Bottom-1));
            byte[] crop=new byte[rect.Width*rect.Height*4];
            for(int row=0;row<rect.Height;row++)
                Buffer.BlockCopy(m.Image.Pixels,((rect.Y-m.Bounds.Y+row)*m.Image.Width+rect.X-m.Bounds.X)*4,crop,row*rect.Width*4,rect.Width*4);
            int center=(rect.Height/2*rect.Width+rect.Width/2)*4;
            check(Math.Abs(crop[center+1]-224)<8 && Math.Abs(crop[center+2]-47)<8,"整屏截图辨认出测试面板的绿色标记");
            return new(rect.Width,rect.Height,crop);
        }
        void Compare(ScreenshotImage actual,ScreenshotImage expected,string name)
        {
            long delta=0, lit=0;
            for(int row=0;row<actual.Height;row++) for(int col=0;col<actual.Width;col++)
            {
                int a=(row*actual.Width+col)*4;
                int b=((row*expected.Height/actual.Height)*expected.Width+col*expected.Width/actual.Width)*4;
                for(int k=0;k<3;k++) delta+=Math.Abs(actual.Pixels[a+k]-expected.Pixels[b+k]);
                if(Math.Max(actual.Pixels[a],Math.Max(actual.Pixels[a+1],actual.Pixels[a+2]))>25) lit++;
            }
            int count=actual.Width*actual.Height;
            double mean=delta/(3d*count);
            log.Add($"{name} RGB 平均绝对误差 {mean:F2}/255，非黑像素 {100d*lit/count:F1}%");
            check(mean<12 && lit>.85*count,name);
            bool Matches(int ax,int ay,int bx,int by) => Enumerable.Range(0,3).All(k=>
                Math.Abs(actual.Pixels[(ay*actual.Width+ax)*4+k]-expected.Pixels[(by*expected.Width+bx)*4+k])<20);
            check(Matches(2,2,2,2),name+"圆角外的背景");
            check(Matches(actual.Width/2,actual.Height/2,expected.Width/2,expected.Height/2),name+"中心的内容标记");
        }
        try {
            panel.Placement=PanelPlacement.Exact;
            panel.Show(true,x,y,activate:false);
            await Task.Delay(650);
            panel.SetBounds(x,y,320,160);
            await Task.Delay(300);
            var a=ProbeWindowRect(panel.Input);
            check(panel.MaterialAttached && ScreenshotRecordNative.PaneGlassPanelInput(panel.Visual)==panel.Input &&
                ScreenshotRecordNative.PaneGlassPanelInput(panel.Input)==panel.Input,"玻璃与内容句柄指向同一实际启动器");
            var before=await Reference(a);
            Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Open(panel.Input,ScreenshotLongShotNative.Rect(a),out var source));
            try {
                check(ScreenshotLongShotNative.ReadsScreen(source),"面板长截图从首帧起读取桌面");
                byte[] pixels=new byte[a.Width*a.Height*4];
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Read(source,pixels,true));
                Compare(new(a.Width,a.Height,pixels),before,"长截图首帧");
            } finally {ScreenshotLongShotNative.Close(source);}

            StartRecording(ProbeWindowRect(panel.Visual),panel.Visual);
            var session=recording??throw new InvalidOperationException("未启动窗口录制");
            RecordingResult result;
            ScreenshotImage moved;
            TimeSpan first,last;
            try {
                await Task.Delay(1100);
                check(recordBarPanel is {Shown:true} bar && GetWindowDisplayAffinity(bar.Input,out var i) && i==17 &&
                    GetWindowDisplayAffinity(bar.Visual,out var v) && v==17,"录制条两窗均排除");
                var borderBounds=new ScreenRect(a.X-2,a.Y-2,a.Width+4,a.Height+4);
                nint border=0;
                while((border=FindWindowExW(0,border,"STATIC",null))!=0) {
                    GetWindowThreadProcessId(border,out uint pid);
                    if(pid==Environment.ProcessId && ProbeWindowRect(border)==borderBounds) break;
                }
                check(border!=0 && GetWindowDisplayAffinity(border,out var affinity) && affinity==17,"录制边框排除");
                var controls=recordBarPanel!;
                controls.SetBounds(a.X+8,a.Y+8,controls.Width,controls.Height);
                await Task.Delay(650);
                first=session.Progress.Elapsed;
                panel.SetBounds(x+56,y+24,400,200);
                background.Color=Windows.UI.Color.FromArgb(255,199,104,63);
                await Task.Delay(850);
                var b=ProbeWindowRect(panel.Input);
                check(b.X!=a.X && b.Width>a.Width && session.Progress.Area==b,"录制范围跟随面板移动和改大小");
                moved=await Reference(b);
                await Task.Delay(450);
                last=session.Progress.Elapsed;
                // WDA 只接受顶层窗。临时把测试实例的控制条双窗移入同一可见父窗，
                // 让 USER32 真实拒绝排除请求，再走正常的控制条摆放和停止入口。
                check(controls.SetCaptureExclusion(false),"清除测试控制条原先的排除标记");
                nint visualParent=SetProbeParent(controls.Visual,backing.Handle);
                nint inputParent=SetProbeParent(controls.Input,backing.Handle);
                try {
                    check(!controls.SetCaptureExclusion(true),"Windows 拒绝子窗口的排除请求");
                    PlaceFloating(controls,recordBarView!.PreferredSize,b,beside:false);
                    check(controls.Shown && Native.IsWindowVisible(controls.Input),"排除失败后录制条仍显示");
                    StopRecording();
                    result=await session.StopAsync(default);
                } finally {
                    SetProbeParent(controls.Input,inputParent);
                    SetProbeParent(controls.Visual,visualParent);
                }
            } finally { EndRecording(session); }
            HideRecordResult();
            check(result.Width==(a.Width&~1) && result.Height==(a.Height&~1),"从玻璃窗选取仍使用内容尺寸");
            Compare(await DecodeRecordingFrame(result,first),before,"控制条重叠时的 MP4 帧");
            Compare(await DecodeRecordingFrame(result,last),moved,"面板移动改大小后的 MP4 帧");

            var b0=ProbeWindowRect(panel.Input);
            using(var crossing=service.StartRecording(new(b0,panel.Input,options))!) {
                await Task.Delay(950);
                check(Native.SetWindowPos(panel.Input,0,work.Left-b0.Width/2,b0.Y,0,0,0x15),"内容窗移出原显示器");
                for(int n=0;n<40 && crossing.Progress.Status==RecordingStatus.Recording;n++) await Task.Delay(50);
                check(crossing.Progress.Note==RecordingNote.Interrupted && (await crossing.StopAsync(default)).Partial,"跨出显示器时收尾并保留已有录像");
            }
            panel.HideImmediately();

            nint foreign=(nint)long.Parse(Environment.GetEnvironmentVariable("PANE_RECORD_TIMER")!);
            // 屏幕外创建的 GDI 窗口可能尚无 DWM 表面。让夹具先绘制，再用独立的背景窗口盖住它。
            check(ScreenshotRecordNative.PaneGlassPanelInput(foreign)==0 &&
                Native.SetWindowPos(foreign,-1,x,y,240,160,0x10),"外部测试窗口就绪");
            await Task.Delay(350);
            check(Native.SetWindowPos(foreign,backing.Handle,0,0,0,0,0x13),"用测试背景遮住外部窗口");
            using var external=service.StartRecording(new(ProbeWindowRect(foreign),foreign,options))!;
            await Task.Delay(1200);
            var third=await DecodeRecordingFrame(await external.StopAsync(default),TimeSpan.FromSeconds(.6));
            int sample=((third.Height-12)*third.Width+third.Width/2)*4;
            log.Add($"外部窗口蓝底 BGR {third.Pixels[sample]}/{third.Pixels[sample+1]}/{third.Pixels[sample+2]}");
            check(Math.Abs(third.Pixels[sample]-153)<12 && Math.Abs(third.Pixels[sample+2]-34)<12,"遮挡后仍录到外部窗口自身的蓝底");
        } finally { root.Children.Remove(marker);panel.HideImmediately();backing.Close(); }
    }
}
