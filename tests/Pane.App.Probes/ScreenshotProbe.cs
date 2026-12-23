using Pane.Contracts;
using Pane.Services;
using Pane.Settings;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.Composition;

namespace Pane;

public sealed partial class App
{
    [DllImport("user32",SetLastError=true)] static extern bool GetWindowDisplayAffinity(nint window,out uint affinity);
    readonly Stopwatch freezeClock=new();
    partial void OnFrameFrozen()=>freezeClock.Stop();
    [DllImport("user32")] static extern int GetWindowLongW(nint window,int index);
    [DllImport("user32")] static extern bool GetLayeredWindowAttributes(nint window,out uint key,out byte alpha,out uint flags);
    [DllImport("user32")] static extern nint SetActiveWindow(nint window);
    [DllImport("user32")] static extern nint SendMessageW(nint window,uint message,nint w,nint l);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern nint FindWindowExW(nint parent,nint after,string? cls,string? title);
    static nint ScreenshotMessageWindow()
    {
        var name=new System.Text.StringBuilder(128);
        for(nint h=FindWindowExW(-3,0,null,null);h!=0;h=FindWindowExW(-3,h,null,null))
        {
            GetWindowThreadProcessId(h,out uint pid);
            if(pid!=Environment.ProcessId) continue;
            SelectionNative.GetClassName(h,name,name.Capacity);
            if(name.ToString().StartsWith("PaneScreenshot",StringComparison.Ordinal)) return h;
        }
        throw new InvalidOperationException("找不到测试热键窗口");
    }
    [DllImport("user32")] static extern nint GetTopWindow(nint window);
    [DllImport("user32")] static extern nint SetCapture(nint window);
    [DllImport("user32")] static extern nint GetCapture();
    [DllImport("user32")] static extern bool ReleaseCapture();
    [DllImport("user32")] static extern nint GetDC(nint window);
    [DllImport("user32")] static extern int ReleaseDC(nint window,nint dc);
    [DllImport("gdi32")] static extern uint GetPixel(nint dc,int x,int y);

    static void ProbePinMove(Hosting.ScreenshotWindow pin,Hosting.ScreenshotWindow other,Action<bool,string> check)
    {
        IPinWindowHost host=pin;
        nint buffer=Marshal.AllocHGlobal(16);
        bool Bounds(int x,int y)=>Native.GetWindowRect(pin.Handle,out var r) &&
            r.Left==x && r.Top==y && r.Right-r.Left==110 && r.Bottom-r.Top==90;
        try
        {
            host.MoveTo(-380,72);
            check(Bounds(-380,72),"向左拖到负坐标且尺寸不变");
            host.MoveTo(123,-45);
            check(Bounds(123,-45),"向上拖到负坐标且尺寸不变");
            check(SendMessageW(pin.Handle,0x2e4,192,buffer)==1 && Marshal.ReadInt32(buffer)==110 &&
                Marshal.ReadInt32(buffer,4)==90,"DPI 协商保持像素尺寸");
            Marshal.StructureToPtr(new Native.Rect {Left=34,Top=29,Right=254,Bottom=209},buffer,false);
            SendMessageW(pin.Handle,0x2e0,(192<<16)|192,buffer);
            check(Bounds(123,-45),"DPI 消息不会拉回建议矩形");
            host.SetVisible(false);
            check(!Native.IsWindowVisible(pin.Handle),"贴图隐藏");
            nint focus=Native.GetForegroundWindow();
            host.SetVisible(true);
            check(Native.IsWindowVisible(pin.Handle) && Native.GetForegroundWindow()==focus,"显示贴图不抢前台");
            Native.GetWindowRect(other.Handle,out var below);
            host.MoveTo(below.Left,below.Top);
            Native.SetWindowPos(pin.Handle,-1,0,0,0,0,0x13);
            var point=new Native.Point {X=below.Left+10,Y=below.Top+10};
            bool Hit(nint window)
            {
                nint hit=PinWindowFromPoint(point);
                return hit==window || Native.IsChild(window,hit);
            }
            check(Hit(pin.Handle),"岛接受普通命中");
            SetCapture(GetTopWindow(pin.Handle));
            pin.SetOpacity(0.6);
            host.SetClickThrough(true);
            check(GetCapture()==0 && Hit(other.Handle),"释放岛捕获，穿透命中下层");
            check(GetLayeredWindowAttributes(pin.Handle,out _,out byte alpha,out _) && alpha==153,"穿透保留透明度");
            host.SetClickThrough(false);
            check(Hit(pin.Handle),"关闭穿透恢复岛命中");
        }
        finally { ReleaseCapture(); Marshal.FreeHGlobal(buffer); }
    }
    [DllImport("user32",EntryPoint="WindowFromPoint")] static extern nint PinWindowFromPoint(Native.Point point);

    // 只在演示桌面的夹具内部采样；两张贴图均不抢焦点。
    async Task ProbePinPixels(List<string> log,Action<bool,string> check)
    {
        static Grid Box(byte gray)=>new() {Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(255,gray,gray,gray))};
        static uint Pixel(int x,int y)
        {
            nint dc=GetDC(0);
            try {return GetPixel(dc,x,y);}
            finally {ReleaseDC(0,dc);}
        }
        var back=OpenScreenshotPin(new(20,20,180,150),_=>Box(240));
        try
        {
            await Task.Delay(350);
            check(Pixel(90,80)==0xf0f0f0 && Pixel(102,101)==0xf0f0f0,"底图岛显示测试底色");
            var pin=OpenScreenshotPin(new(60,50,80,50),_=>Box(32));
            try
            {
                await Task.Delay(300);
                check(Pixel(60,50)==0x202020 && Pixel(139,99)==0x202020,"贴图直角和岛内容");
                var edge=Pixel(102,101);
                log.Add($"贴图底边外第二像素 {edge:X6}，背景 F0F0F0");
                pin.SetOpacity(0.6);
                await Task.Delay(200);
                var gray=Pixel(90,80);
                log.Add($"六成透明度中心像素 {gray:X6}");
                check(gray is >0x202020 and <0xf0f0f0,"透明度改变岛的实际合成像素");
            }
            finally {pin.Close();}
        }
        finally {back.Close();}
    }
    async Task ProbePins175(nint source,List<string> log,Action<bool,string> check)
    {
        bool pixels=Environment.GetEnvironmentVariable("PANE_VERIFY_LIVE_PIXELS")=="1";
        Dictionary<int,uint> bindings=[];
        // 隔离桌面交给系统实际注册；可见桌面只检查分发，避免占用用户组合键。
        using var service=new ScreenshotService(Store.DirectoryPath,true) {
            BindShortcut=(h,id,mods,vk)=>(id<5 || (pixels ? vk!=0x86 : Native.RegisterHotKey(h,id,mods,vk))) &&
                bindings.TryAdd(id,vk),
            UnbindShortcut=(h,id)=>(id<5 || pixels || Native.UnregisterHotKey(h,id)) && bindings.Remove(id)
        };
        int changes=0;
        service.ProblemChanged+=(_,_)=>changes++;
        int[] received=new int[4];
        service.ExtractRequested+=(_,_)=>received[3]++;
        service.PinsToggleRequested+=(_,_)=>received[0]++;
        service.PinRestoreRequested+=(_,_)=>received[1]++;
        service.PinPassThroughOffRequested+=(_,_)=>received[2]++;
        var key=new Hotkey(KeyModifiers.Ctrl|KeyModifiers.Alt|KeyModifiers.Shift,0x86);
        var settings=new ScreenshotSettings(PinsToggleHotkey:key,PinRestoreHotkey:key,PinPassThroughHotkey:key,ExtractHotkey:key);
        if(!pixels && !Native.RegisterHotKey(0,175,7,0x86)) throw new InvalidOperationException("无法预占测试组合键");
        try { service.Apply(settings); }
        finally { if(!pixels) Native.UnregisterHotKey(0,175); }
        ScreenshotHotkey[] keys=[ScreenshotHotkey.PinsToggle,ScreenshotHotkey.PinRestore,ScreenshotHotkey.PinPassThroughOff,ScreenshotHotkey.ExtractText];
        check(keys.All(k=>service.ProblemOf(k)!=null) && changes==1,"四个管理键报告占用");
        settings=settings with { PinsToggleHotkey=key with{VirtualKey=0x80},PinRestoreHotkey=key with{VirtualKey=0x81},
            PinPassThroughHotkey=key with{VirtualKey=0x82},ExtractHotkey=key with{VirtualKey=0x83} };
        service.Apply(settings);
        nint message=ScreenshotMessageWindow();
        check(keys.All(k=>service.ProblemOf(k)==null) && changes==2 && bindings[5]==0x80 && bindings[6]==0x81 && bindings[7]==0x82 && bindings[9]==0x83,"改键后占用清除");
        service.OverlayActive=true;
        void Press() { for(int id=5;id<=9;id++) if(id!=8) SendMessageW(message,0x312,id,0); }
        Press();
        check(received.SequenceEqual([1,1,1,1]),"截图层开着时四个管理事件均送达");
        service.SetRecording(true);
        Press();
        check(received.SequenceEqual([1,1,1,1]) && bindings.Count==0,"录键期间释放注册并忽略旧消息");
        service.SetRecording(false);
        Press();
        check(received.SequenceEqual([2,2,2,2]),"录键结束后恢复");
        service.Apply(new());
        Press();
        check(received.SequenceEqual([2,2,2,2]) && !bindings.Keys.Any(id=>id>=5),"清除四个管理键");

        var folder=Path.Combine(Store.DirectoryPath,"gif");
        service.Apply(new(SaveFolder:folder));
        byte[] gif=Convert.FromBase64String("R0lGODlhAQABAIAAAP///wAAACwAAAAAAQABAAACAkQBADs=");
        var files=await Task.WhenAll(service.SaveAnimationAsync(gif,null,default),service.SaveAnimationAsync(gif,folder,default));
        check(files[0]!=files[1] && files.All(f=>Path.GetDirectoryName(f)==folder && Path.GetExtension(f)==".gif" &&
            File.ReadAllBytes(f).SequenceEqual(gif)),"并发保存原始 GIF 到设置目录");

        check(Native.GetWindowRect(source,out var sourceRect),"测试进程的窗口存在");
        var crop=new ScreenRect(sourceRect.Left+10,sourceRect.Top+10,120,80);
        var at=crop with {X=pixels ? sourceRect.Right-100 : 360,Y=pixels ? sourceRect.Top+12 : 100};
        if(pixels)
        {
            var pin=OpenScreenshotPin(at,_=>new Grid { Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black) });
            try
            {
                var hit=new Native.Point {X=at.X+30,Y=at.Y+30};
                pin.SetOpacity(0.6);
                pin.SetClickThrough(true);
                check(PinWindowFromPoint(hit)==source,"岛在六成透明度下穿透到外进程");
                pin.SetClickThrough(false);
                nint target=PinWindowFromPoint(hit);
                check(target==pin.Handle || Native.IsChild(pin.Handle,target),"外进程之上的岛恢复命中");
            }
            finally { pin.Close(); }
        }
        check(service.OpenLivePin(message,crop,at)==null,"本进程的窗口不可作为缩略图源");
        var first=service.OpenLivePin(source,crop,at)??throw new InvalidOperationException("外部测试窗口贴图失败");
        first.Visible=false;
        first.GroupColor=0x60ba88;
        first.Opacity=0.6;
        first.ClickThrough=true;
        first.Folded=true;
        first.MenuOpen=true;
        first.Visible=true;
        check(first.Visible && first.Opacity==0.6 && first.Folded && first.MenuOpen && first.ClickThrough,"隐藏时修改状态、显示时重新注册");
        first.ClickThrough=false;
        first.Folded=false;
        first.ResetSize();
        first.MenuOpen=false;
        first.Opacity=1;
        static uint Pixel(int x,int y)
        {
            nint dc=GetDC(0);
            try { return GetPixel(dc,x,y); } finally { ReleaseDC(0,dc); }
        }
        await Task.Delay(200);
        uint before=pixels ? Pixel(at.X+40,at.Y+30) : 0;
        SendMessageW(source,0x8007,0,0);
        await Task.Delay(200);
        if(pixels)
        {
            uint after=Pixel(at.X+40,at.Y+30);
            log.Add($"DWM 目标点 COLORREF {before:X6} → {after:X6}，期望 2740D1 → 55AA22");
            check(before==0x2740d1 && after==0x55aa22,"DWM 确实显示源窗口的两次变色");
            var center=new Native.Point {X=at.X+40,Y=at.Y+30};
            nint handle=PinWindowFromPoint(center);
            int dot=(int)Math.Round(10*Native.GetDpiForWindow(handle)/96d);
            check(Pixel(at.X+dot,at.Y+dot)==0x88ba60,"分组点位于 DWM 图像上方");
            first.Folded=true;
            int thumb=(int)Math.Round(64*Native.GetDpiForWindow(handle)/96d);
            check(Native.GetWindowRect(handle,out var folded) && folded.Right-folded.Left==thumb && folded.Bottom-folded.Top==thumb,
                "实时缩略图的实际窗口尺寸为 64 DIP");
            first.Folded=false;
            SendMessageW(handle,0x20a,120<<16,0);
            check(Native.GetWindowRect(handle,out var enlarged) && enlarged.Right-enlarged.Left==132 && enlarged.Bottom-enlarged.Top==88,
                "一格滚轮使物理尺寸增大一成");
            first.ResetSize();
            first.ClickThrough=true;
            await Task.Delay(100);
            uint dash=Pixel(at.X+28,at.Y),gap=Pixel(at.X+33,at.Y);
            check(dash!=gap && gap==0x55aa22,"穿透虚线留出源画面间隙");
            first.Opacity=0.6;
            await Task.Delay(200);
            var mixed=Pixel(at.X+40,at.Y+30);
            log.Add($"实时贴图六成绿叠白 COLORREF {mixed:X6}");
            check(Math.Abs((mixed&255)-122d)<=3 && Math.Abs((mixed>>8&255)-204d)<=3 &&
                Math.Abs((mixed>>16&255)-153d)<=3,"实时内容的不透明度与底色合成");
            check(PinWindowFromPoint(new(){X=at.X+40,Y=at.Y+30})==source,"实时贴图穿透到外进程");
            first.ClickThrough=false;
            first.Opacity=1;
            SendMessageW(source,0x8008,0,0);
            await Task.Delay(350);
            log.Add($"源最小化后的同一目标点 COLORREF {Pixel(at.X+40,at.Y+30):X6}");
            check(first.Visible && service.OpenLivePin(source,crop,at)==null,"已有贴图保留且拒绝新贴最小化窗口");
            SendMessageW(source,0x8009,0,0);
        }
        first.Close();

        // 演示宿主的 8 ms 文件命令轮询只用于测试控制，正式版空闲时没有这项工作。
        timer?.Stop();
        using var process=Process.GetCurrentProcess();
        await Task.Delay(600);
        process.Refresh();
        long baseline=process.WorkingSet64;
        List<ILivePin> ten=[];
        int closed=0;
        for(int n=0;n<10;n++)
        {
            var pin=service.OpenLivePin(source,crop,at with {X=360+(n%5)*126,Y=100+(n/5)*86}) ??
                throw new InvalidOperationException("并发实时贴图创建失败");
            pin.Closed+=(_,_)=>closed++;
            ten.Add(pin);
        }
        await Task.Delay(750);
        process.Refresh();
        long working=process.WorkingSet64;
        var cpu=process.TotalProcessorTime;
        var clock=Stopwatch.StartNew();
        await Task.Delay(3500);
        process.Refresh();
        log.Add($"10 张 120×80 工作集 {baseline} → {working} 字节；{clock.Elapsed.TotalSeconds:F2} 秒 CPU "+
            $"{(process.TotalProcessorTime-cpu).TotalMilliseconds:F1} ms；逻辑处理器 {Environment.ProcessorCount}");
        SendMessageW(source,0x10,0,0);
        await Task.Delay(1400);
        check(closed==10 && ten.All(p=>!p.Visible),"关闭外部源后十张均注销且通知一次");
        check(service.OpenLivePin(source,crop,at)==null,"已关闭的源返回空");
    }
    static void ProbeGlassCompatibility(Action<bool,string> check)
    {
        List<(nint Window,int Attribute)> calls=[];
        bool rejectBackdrop=false;
        int Set(nint window,int attribute,ref int value,int size)
        {
            calls.Add((window,attribute));
            return rejectBackdrop && attribute==17 ? unchecked((int)0x80070057) : 0;
        }
        foreach(int build in new[]{19041,19045,21999,22000})
        {
            calls.Clear();
            bool enabled=Hosting.GlassPanel.WindowPair.ConfigureDwm(build,1,2,Set,false);
            check(enabled==(build>=22000),$"build {build} 主机背景可用性");
            (nint,int)[] expected=build>=22000 ? [(1,33),(1,34),(1,3),(2,33),(2,34),(2,3),(1,17)] : [(1,3),(2,3)];
            check(calls.SequenceEqual(expected),$"build {build} 双窗口 DWM 属性与顺序");
        }
        rejectBackdrop=true;
        check(!Hosting.GlassPanel.WindowPair.ConfigureDwm(22000,1,2,Set,false),"DWM 拒绝背景时回退");
        using var compositor=new Compositor();
        int attempts=0;
        CompositionBrush Reject(Compositor c,float saturation,float blur)
        {
            attempts++;
            throw new COMException("模拟效果工厂或主机画刷失败");
        }
        foreach(bool supported in new[]{false,true})
        {
            using var scene=new SceneB(compositor,false,false,supported);
            foreach(bool dark in new[]{false,true})
            {
                check(scene.ApplyMaterial(dark,false,1,0,Reject),"效果不可用时使用实底");
                var color=dark ? Windows.UI.Color.FromArgb(255,22,22,25) : Windows.UI.Color.FromArgb(255,249,249,250);
                check(scene.Root.Children.OfType<SpriteVisual>().Any(v=>v.Brush is CompositionColorBrush brush && brush.Color==color),"降级后安装当前主题的实底画刷");
            }
            check(attempts==(supported?2:0),"无主机背景时跳过效果创建");
        }
        if(OperatingSystem.IsWindowsVersionAtLeast(10,0,22000))
        {
            using var scene=new SceneB(compositor,false,false,true);
            foreach(float blur in new[]{0f,4f})
            {
                check(!scene.ApplyMaterial(false,false,1.6f,blur),"新版系统使用真实效果工厂");
                check(scene.Root.Children.OfType<SpriteVisual>().Any(v=>v.Brush is CompositionEffectBrush),"材质挂载合成效果画刷");
            }
            check(scene.ApplyMaterial(false,true,1.6f,0,Reject) && attempts==2,"关闭透明时不创建效果");
        }
    }
    async Task ProbeDelay194(Action<bool,string> check)
    {
        Diagnostics.SetupProbe.RequireHiddenDesktop();
        nint messageWindow=0;
        using var service=new ScreenshotService(Store.DirectoryPath,true) {
            BindShortcut=(hwnd,_,_,_)=>{messageWindow=hwnd; return true;},
            UnbindShortcut=(_,_)=>true
        };
        service.Apply(new(DelayHotkey:new(KeyModifiers.Ctrl,0x86)));
        check(((IScreenshotService)service).DelayAreaSupported,"服务支持选区延时截图");
        using var sample=await DesignData.ScreenshotSample.CreateAsync(null,cancellation.Token);
        Native.GetCursorPos(out var cursor);
        var monitor=sample.Monitors.OrderBy(m=>m.Bounds.Contains(cursor.X,cursor.Y)).First().Bounds;
        var area=new ScreenRect(monitor.X+24,monitor.Y+32,96,64);
        List<ScreenshotCountdown> ticks=[];
        List<ScreenshotSource> requests=[];
        int intents=0;
        bool borderVisible=true, borderDestroyed=true, barReady=true, cleanAtRequest=true;
        var completed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string borderClass="PaneLongShotBorder";
        nint border=0;
        service.DelayRequested+=(_,_)=>intents++;
        service.Countdown+=(_,e)=>{
            ticks.Add(e);
            if (e.Area==null) return;
            if (e.Remaining>0) {
                border=FindWindowExW(0,0,borderClass,null);
                borderVisible &= border!=0 && Native.IsWindowVisible(border);
            } else {
                borderDestroyed &= border!=0 && !ScreenshotRecordNative.IsWindow(border) && FindWindowExW(0,0,borderClass,null)==0;
            }
            if (delayArea!=null) OnScreenshotCountdown(service,e);
        };
        service.Requested+=(_,source)=>{
            requests.Add(source);
            cleanAtRequest &= ticks[^1].Remaining==0 && borderDestroyed && delayBarPanel is {} bar &&
                !Native.IsWindowVisible(bar.Visual) && !Native.IsWindowVisible(bar.Input);
            completed.TrySetResult();
        };

        void Hotkey(int id)=>SendMessageW(messageWindow,0x312,id,0);
        Hotkey(3);
        service.OverlayActive=true;
        Hotkey(3);
        service.RequestDelayed(ScreenshotSource.Tray,area);
        service.OverlayActive=false;
        check(intents==2 && ticks.Count==0 && requests.Count==0,"空闲及截图层打开时延时键都发模式请求，截图层打开时不能启动倒计时");

        // 宿主在开始前记下选区。关闭捕获排除，直接观察归零后倒计时条两个 HWND 的可见性。
        delayArea=area;
        service.RequestDelayed(ScreenshotSource.Launcher,area);
        barReady=delayBarPanel is {} bar && Native.IsWindowVisible(bar.Visual) && Native.IsWindowVisible(bar.Input);
        delayBarPanel?.SetCaptureExclusion(false);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        check(ticks.Select(t=>t.Remaining).SequenceEqual([3,2,1,0]) && ticks.All(t=>t.Monitor==monitor && t.Area==area),
            "每次通知带原选区和选区所在屏，按 3、2、1、0 结束");
        check(requests.SequenceEqual([ScreenshotSource.Launcher]) && barReady && cleanAtRequest,
            "归零后才请求重新冻结，来源正确，倒计时条的输入窗和视觉窗已隐藏");

        ticks.Clear();
        service.RequestDelayed(ScreenshotSource.Tray,area);
        service.Request(ScreenshotSource.Hotkey);
        check(ticks.Select(t=>t.Remaining).SequenceEqual([3,0]) && requests.SequenceEqual([ScreenshotSource.Launcher,ScreenshotSource.Hotkey]) &&
            cleanAtRequest,"截图请求让选区倒计时立即归零再冻结");
        foreach(var (name,cancel) in new (string,Action)[] {
            ("再调选区",()=>service.RequestDelayed(ScreenshotSource.Tray,area)),
            ("再调整屏",()=>service.RequestDelayed(ScreenshotSource.Tray)),
            ("临时 Esc",()=>Hotkey(4)), ("显式取消",service.CancelDelayed), ("延时热键",()=>Hotkey(3)) })
        {
            ticks.Clear();
            service.RequestDelayed(ScreenshotSource.Tray,area);
            cancel();
            check(ticks.SequenceEqual([new(3,monitor,area),new(-1,monitor,area)]) && requests.Count==2 && intents==2,
                name+"取消选区倒计时，只发 -1");
        }
        check(borderVisible && borderDestroyed,"每次选区倒计时都显示真实边框，0 和 -1 通知时窗口均已销毁");
        ticks.Clear();
        service.RequestDelayed(ScreenshotSource.Tray);
        service.RequestDelayed(ScreenshotSource.Tray,area);
        check(ticks.Select(t=>t.Remaining).SequenceEqual([3,-1]) && ticks.All(t=>t.Area==null) && requests.Count==2,
            "整屏兼容入口保留空选区，选区请求可取消整屏倒计时");
    }

    async Task ProbeScreenshot174(string fixture,List<string> log,Action<bool,string> check)
    {
        var token=cancellation.Token;
        var bindings=new Dictionary<int,uint>();
        var esc=new List<string>();
        bool escapeAvailable=true;
        using var service=new ScreenshotService(Store.DirectoryPath,true) {
            BindShortcut=(_,id,_,vk)=>{
                if(id==4) esc.Add("+");
                return vk!=0x85 && (id!=4 || escapeAvailable) && bindings.TryAdd(id,vk);
            },
            UnbindShortcut=(_,id)=>{ if(id==4) esc.Add("-"); return bindings.Remove(id); }
        };
        int changes=0;
        service.ProblemChanged+=(_,_)=>changes++;
        var key=new Hotkey(KeyModifiers.Ctrl,0x85);
        service.Apply(new(DelayHotkey:key));
        check(service.ProblemOf(ScreenshotHotkey.Delay)!=null && changes==1,"延时键占用");
        service.Apply(new(DelayHotkey:key with { VirtualKey=0x86 }));
        check(bindings[3]==0x86 && changes==2 && service.ProblemOf(ScreenshotHotkey.Delay)==null,"延时键改键");
        service.SetRecording(true);
        check(bindings.Count==0,"录键释放延时快捷键");
        service.SetRecording(false);
        check(bindings.ContainsKey(3),"录键结束重新绑定");
        service.Apply(new());
        check(!bindings.ContainsKey(3) && esc.Count==0,"清除延时键且空闲不绑定 Esc");
        List<int> sequence=[];
        List<ScreenshotSource> requests=[];
        var requested=new TaskCompletionSource();
        service.Countdown+=(_,e)=>{sequence.Add(e.Remaining);check(e.Monitor.Width>0,"倒计时定位显示器");};
        service.Requested+=(_,e)=>{requests.Add(e);requested.TrySetResult();};
        service.RequestDelayed(ScreenshotSource.Tray);
        check(sequence.SequenceEqual([3]) && bindings.ContainsKey(4),"倒计时立即通知并注册 Esc");
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(6));
        check(sequence.SequenceEqual([3,2,1,0]) && requests.SequenceEqual([ScreenshotSource.Tray]),"自然结束顺序及来源");
        sequence.Clear();
        service.RequestDelayed(ScreenshotSource.Launcher);
        service.RequestDelayed(ScreenshotSource.Tray);
        check(sequence.SequenceEqual([3,-1]) && requests.Count==1,"再次延时取消");
        sequence.Clear();
        service.RequestDelayed(ScreenshotSource.Tray);
        service.Request(ScreenshotSource.Hotkey);
        check(sequence.SequenceEqual([3,0]) && requests[^1]==ScreenshotSource.Hotkey,"立即截图优先");
        service.RequestDelayed(ScreenshotSource.Tray);
        SendMessageW(ScreenshotMessageWindow(),0x312,4,0);
        check(sequence[^1]==-1 && esc.SequenceEqual(["+","-","+","-","+","-","+","-"]),"Esc 全程配对释放");
        service.OverlayActive=true;
        service.RequestDelayed(ScreenshotSource.Tray);
        check(esc.Count==8,"截图打开时忽略延时");
        service.OverlayActive=false;
        escapeAvailable=false;
        service.RequestDelayed(ScreenshotSource.Tray);
        check(sequence[^1]==3 && !bindings.ContainsKey(4),"Esc 已占用时继续倒计时");
        service.CancelDelayed();
        check(sequence[^1]==-1 && esc[^1]=="+","取消不注销其他程序的 Esc");
        escapeAvailable=true;
        foreach(var (message,reason) in new (uint,int)[]{(0x218,4),(0x2b1,7),(0x2b1,2)})
        {
            service.RequestDelayed(ScreenshotSource.Tray);
            SendMessageW(ScreenshotMessageWindow(),message,reason,0);
            check(sequence[^1]==-1 && !bindings.ContainsKey(4),"休眠、锁屏或会话断开取消 "+reason);
        }
        ProbeColors174(service,check);
        static ScreenshotImage Solid(int w,int h,byte value=255)
        {
            var data=new byte[w*h*4];
            Array.Fill(data,value);
            for(int i=3;i<data.Length;i+=4) data[i]=255;
            return new(w,h,data);
        }
        async Task<ScreenshotImage> ReadPng(string file)
        {
            using var bytes=File.OpenRead(file);
            using var stream=bytes.AsRandomAccessStream();
            var decoder=await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            var data=await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Straight,new(),Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            return new((int)decoder.PixelWidth,(int)decoder.PixelHeight,data.DetachPixelData(),true);
        }
        var watch=new Stopwatch();
        var mixed=await ReadPng(fixture);
        log.Add("OCR languages="+string.Join(",",Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages.Select(l=>l.LanguageTag)));
        watch.Restart();
        string? recognized=await service.RecognizeTextAsync(mixed,token);
        log.Add($"OCR 1920x1080 {watch.Elapsed.TotalMilliseconds:F2} ms, characters={recognized?.Length}");
        check(recognized!=null && recognized.Contains("截图测试") && recognized.Contains("Hello Pane"),"混排本机 OCR");
        using(var absent=new ScreenshotService(Store.DirectoryPath,false){CreateRecognizer=()=>null})
            check(await absent.RecognizeTextAsync(mixed,token)==null,"无本机识别语言");
        check(await service.RecognizeTextAsync(Solid(224,64),token)=="","空白图片识别为空文本");

        // 自制版本 1-L 的四个矩阵，从左上开始按行压位。依次为默认 UTF-8、ECI 26、
        // ECI 20 和未声明编码的 Latin-1。探针不依赖二维码编码器或联网服务。
        string[] matrices=[
            "/iv8EFBuqLt0FdulrsE5B/qv4BQA764ibqrt1d+I+yLrcIBhE/sicFBCuuqd0qiurdsFu6/vc4A=",
            "/vv8EpBumLt05duirsENB/qv4B8A2moJqlIloLYY4kX2dYBsz/g8kEuwutvl1s6uiLcFDQ/pAAA=",
            "/nv8EpBukLt15durrsEVB/qv4A8Ax0jGrFRarTzAQUT+IYB/A/ss0FOZumk100SukJ8FAj/rXQA=",
            "/vv8EpBumLt05duirsENB/qv4B8A2moKy1UQ+a7ZoHO4JYBsu/g+EEu5uttd1sYumI8FDX/tAgA=",
            "/iv8EFBuqLt0FdukrsE5B/qv4BYA764mwT1kqaKquiknSoBRu/o3cFrvuqml0oMutyMF2V/uv4A="];
        void DrawQr(ScreenshotImage image,int id,int left,int top,int cell)
        {
            byte[] bits=Convert.FromBase64String(matrices[id]);
            for(int y=0;y<21*cell;y++)
                for(int x=0;x<21*cell;x++)
                {
                    int bit=y/cell*21+x/cell;
                    if((bits[bit/8] & (128>>(bit%8)))==0) continue;
                    int i=((y+top)*image.Width+left+x)*4;
                    Array.Clear(image.Pixels,i,3);
                }
        }
        string[] expected=["Pane","截图","東京","café"];
        var grid=Solid(600,400);
        check((await service.ScanQrAsync(grid,token)).Count==0,"无码返回空");
        var random=new Random(128);
        for(int trial=0;trial<12;trial++)
        {
            var texture=Solid(192,128);
            int tileWidth=random.Next(2,17), tileHeight=random.Next(2,17);
            var tile=new byte[tileWidth*tileHeight];
            random.NextBytes(tile);
            for(int y=0;y<texture.Height;y++)
                for(int x=0;x<texture.Width;x++)
                    Array.Fill(texture.Pixels,tile[(y%tileHeight)*tileWidth+x%tileWidth],
                        (y*texture.Width+x)*4,3);
            check((await service.ScanQrAsync(texture,token)).Count==0,"随机周期纹理返回空 "+trial);
        }
        for(int n=0;n<4;n++)
        {
            DrawQr(grid,n,30+n%2*260,30+n/2*180,5);
            if(n==2) continue;
            var codes=await service.ScanQrAsync(grid,token);
            check(codes.Select(c=>c.Text).SequenceEqual(expected.Take(n+1)),"扫码编码及顺序 "+(n+1));
            check(codes.Select((c,i)=>c.Bounds.Contains(80+i%2*260,80+i/2*180)).All(v=>v),"二维码边界 "+(n+1));
        }
        var mixedEci=Solid(170,170);
        DrawQr(mixedEci,4,20,20,6);
        check((await service.ScanQrAsync(mixedEci,token)).Single().Text=="中日é","同一码按段切换 UTF-8、Shift-JIS、Latin-1");
        var large=Solid(4000,3000);
        DrawQr(large,1,3680,2640,4);
        check((await service.ScanQrAsync(large,token)).Single().Bounds.Contains(3722,2682),"降采样发现小码并在原图定位");
        using(var stop=new CancellationTokenSource())
        {
            var pending=service.ScanQrAsync(large,stop.Token);
            stop.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); check(false,"扫码未响应取消"); }
            catch(OperationCanceledException) { check(true,"扫码取消"); }
        }
        var full=Solid(2560,1440);
        DrawQr(full,0,24,24,20);
        watch.Restart();
        var corner=await service.ScanQrAsync(full,token);
        log.Add($"QR 2560x1440 420x420 {watch.Elapsed.TotalMilliseconds:F2} ms");
        check(corner.Single().Text=="Pane","角落 4.8% 面积二维码");

        var sample=Solid(320,160,36);
        check(ReferenceEquals(sample,await service.BeautifyAsync(sample,new(),1,token)),"美化关闭时返回原对象");
        var rounded=await service.BeautifyAsync(sample,new(Rounded:true),1,token);
        check(rounded.Alpha && rounded.Pixels[3]==0 && rounded.Pixels[4*160+3]==255,"透明圆角");
        var saved=await ReadPng(await service.SaveAsync(rounded,Store.DirectoryPath,token));
        check(saved.Pixels.SequenceEqual(rounded.Pixels),"PNG 保留直通透明");
        var shade=await service.BeautifyAsync(sample,new(Rounded:true,Shadow:true),1,token);
        int AlphaAt(ScreenshotImage image,int x,int y)=>image.Pixels[(y*image.Width+x)*4+3];
        check(AlphaAt(shade,shade.Width/2,shade.Height-16)<AlphaAt(shade,shade.Width/2,shade.Height-33) &&
            AlphaAt(shade,shade.Width/2,shade.Height-25)>0,"阴影边缘向外衰减");
        var bg=await service.BeautifyAsync(sample,new(Background:1),1.5,token);
        check(bg.Width==464 && bg.Height==304 && !bg.Alpha && bg.Pixels.Take(4).SequenceEqual(new byte[]{232,166,142,255}) &&
            bg.Pixels.TakeLast(4).SequenceEqual(new byte[]{240,184,201,255}),"背景渐变端点与 DPI 边距");
        var stamp=await service.BeautifyAsync(sample,new(Watermark:true,WatermarkText:"Pane 水印"),1,token);
        check(Enumerable.Range(0,320*160).Where(i=>stamp.Pixels[i*4]!=36).ToArray() is { Length:>0 } ink &&
            ink.All(i=>i%320>200 && i/320>115),"右下单个水印");
        watch.Restart();
        var pretty=await service.BeautifyAsync(full,new(true,true,1,true,"Pane 水印",true),1,token);
        double elapsed=watch.Elapsed.TotalMilliseconds;
        log.Add($"beautify 2560x1440 rounded shadow gradient tiled {elapsed:F2} ms");
        check(pretty.Width==2656 && pretty.Height==1536,"全图美化输出尺寸");
        // 两个错行网格里都应有灰色字，不能把恰好穿过字间空隙的一条竖线当作整行。
        bool MarkInCell(int top)=>Enumerable.Range(top,96).Any(y=>Enumerable.Range(600,180)
            .Any(x=>pretty.Pixels[((y+48)*pretty.Width+x+48)*4]<250));
        check(MarkInCell(480) && MarkInCell(576),"相邻两行均有平铺水印");
        log.Add("PASS screenshot-174");
    }

    static void ProbeColors174(ScreenshotService service,Action<bool,string> check)
    {
        var before=System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture=System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            foreach(var (r,g,b,hex,rgb,hsl,lab) in new (byte,byte,byte,string,string,string,string)[]{
                (0,0,0,"#000000","rgb(0, 0, 0)","hsl(0, 0%, 0%)","oklab(0.000 0.000 0.000)"),
                (255,255,255,"#FFFFFF","rgb(255, 255, 255)","hsl(0, 0%, 100%)","oklab(1.000 0.000 0.000)"),
                (255,0,0,"#FF0000","rgb(255, 0, 0)","hsl(0, 100%, 50%)","oklab(0.628 0.225 0.126)"),
                (88,116,201,"#5874C9","rgb(88, 116, 201)","hsl(225, 51%, 57%)","oklab(0.578 -0.004 -0.135)")})
            {
                foreach(var (format,expected) in new[]{(ColorFormat.Hex,hex),(ColorFormat.Rgb,rgb),(ColorFormat.Hsl,hsl),(ColorFormat.Oklab,lab)})
                    check(service.FormatColor(r,g,b,format,null)==expected,hex+" "+format);
            }
            const string tmpl="{{{R}{G}{B}}} {r} {g} {b} {h} {s} {l} {L} {a} {bb}";
            check(service.CheckColorTemplate(tmpl)==null && service.FormatColor(88,116,201,ColorFormat.Custom,tmpl)==
                "{5874C9} 88 116 201 225 51 57 0.578 -0.004 -0.135","模板格式和转义");
            check(service.CheckColorTemplate("{z}")==string.Format(Localization.Strings.Settings_Screenshot_TemplateUnknown,"z"),"未知占位符");
            foreach(string invalid in new[]{"{r","r}","{r{b}"})
                check(service.CheckColorTemplate(invalid)==Localization.Strings.Settings_Screenshot_TemplateUnclosed,"未配对 "+invalid);
            check(service.FormatColor(1,2,3,ColorFormat.Custom,"{z}")=="#010203","无效模板回退");
        }
        finally { System.Globalization.CultureInfo.CurrentCulture=before; }
    }

    sealed class FixtureWheel(nint hwnd) : ScreenshotLongShotInput
    {
        internal Native.Point Cursor;
        internal nint? Hit, Active;
        internal int Moves, Wheels;
        internal uint ManualWheel;
        internal override bool Move(Native.Point p) { Cursor=p; Moves++; return true; }
        internal override bool Position(out Native.Point p) { p=Cursor; return true; }
        internal override nint At(Native.Point p) => Hit ?? hwnd;
        internal override nint Foreground => Active ?? hwnd;
        internal override bool SendWheel(nint target,Native.Point center,bool horizontal,int delta,bool fallback)
        {
            if(target!=hwnd) throw new InvalidOperationException("滚轮目标超出夹具");
            Wheels++;
            if(fallback) return ScreenshotLongShotNative.ShiftWheel(hwnd,center,-delta);
            SendMessageW(hwnd,horizontal ? 0x20eu : 0x20au,delta<<16,0);
            return true;
        }
        internal override int ReadActivity(nint border,out uint down)
        {
            int activity=base.ReadActivity(border,out down);
            down+=ManualWheel;
            ManualWheel=0;
            return activity;
        }
    }

    static async Task<ScreenshotImage> ReadLongShotPng(string file)
    {
        using var bytes=File.OpenRead(file);
        using var stream=bytes.AsRandomAccessStream();
        var decoder=await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var data=await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Straight,new(),Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        return new((int)decoder.PixelWidth,(int)decoder.PixelHeight,data.DetachPixelData());
    }

    async Task ProbeLongShotBrowser(nint hwnd,List<string> log,Action<bool,string> check)
    {
        log.Add("WebView2 DPR / GPU " + Environment.GetEnvironmentVariable("PANE_VERIFY_BROWSER_RENDERER"));
        using var service=new ScreenshotService(Store.DirectoryPath,false) { ScrollInput=new FixtureWheel(hwnd) };
        service.Apply(new(null,LongShotTrim:false));
        Native.GetWindowRect(hwnd,out var r);
        var area=new ScreenRect(r.Left+20,r.Top+12,80,60);
        async Task Scroll(int offset)
        {
            SendMessageW(hwnd,0x8001,offset,0);
            var watch=Stopwatch.StartNew();
            while (SendMessageW(hwnd,0x8002,0,0)!=offset) {
                if (watch.ElapsedMilliseconds>4000) throw new TimeoutException("浏览器滚动");
                await Task.Delay(20);
            }
        }
        bool Matches(ScreenshotImage? image,int top,int rows)
        {
            if (image==null || image.Width!=area.Width || image.Height!=rows) return false;
            for(int y=0;y<rows;y++) for(int x=0;x<area.Width;x++) {
                int i=(y*area.Width+x)*4, sx=x+20, sy=y+top;
                if(image.Pixels[i]!=(byte)(17*sy+5*sx+3) || image.Pixels[i+1]!=(byte)(3*sx+17) ||
                    image.Pixels[i+2]!=(byte)(7*sy+41) || image.Pixels[i+3]!=255) return false;
            }
            return true;
        }
        var view=new Views.Screenshot.LongShotView();
        bool PreviewMatches(LongShotProgress progress,int top)
        {
            view.Apply(progress,false,1);
            var image=(Image)view.FindName("PreviewImage");
            var bitmap=(Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap)image.Source;
            return Matches(new(bitmap.PixelWidth,bitmap.PixelHeight,bitmap.PixelBuffer.ToArray()),top,60);
        }
        foreach(nint target in new nint[]{0,hwnd}) {
            string name=target==0?"自由选区":"吸附窗口";
            await Scroll(0);
            // 用实际截图宿主盖住夹具内的选区，调用产品的关窗路径。窗口采集时保持遮挡。
            using var session=new CancellationTokenSource();
            var cover=new Hosting.ScreenshotWindow(area,false);
            screenshotSession=session;
            screenshotWindows.Add(cover);
            try {
                cover.SetContent(new Grid { Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Magenta) });
                cover.Show(false);
                uint color=0;
                var painted=Stopwatch.StartNew();
                while(color!=0x00ff00ff && painted.ElapsedMilliseconds<3000) {
                    await Task.Delay(20);
                    var dc=GetDC(0);
                    try {color=GetPixel(dc,area.X+40,area.Y+30);}
                    finally {ReleaseDC(0,dc);}
                }
                check(color==0x00ff00ff,name+"选区内已显示测试遮罩");
                if (target==0) CloseScreenshot();
                using var shot=service.StartLongShot(area,target,80,60)!;
                check(PreviewMatches(shot.Progress,12),name+"面板首帧位图逐像素匹配浏览器");
                await Scroll(24);
                var watch=Stopwatch.StartNew();
                while(shot.Progress.Height==60 && watch.ElapsedMilliseconds<6000) await Task.Delay(30);
                check(shot.Progress.Height==84 && PreviewMatches(shot.Progress,36),name+"滚动追加和面板预览");
                check(Matches(await shot.ComposeAsync(default),12,84),name+"合成逐像素匹配整页");
                var png=await shot.SaveAsync(Store.DirectoryPath,default);
                check(Matches(await ReadLongShotPng(png),12,84),name+"保存后解码逐像素匹配整页");
            } finally {CloseScreenshot();}
            var black=area with {X=r.Left+2,Width=8};
            using var dark=service.StartLongShot(black,target,8,60)!;
            var pixels=(await dark.ComposeAsync(default)).Pixels;
            check(pixels.Length==8*60*4 && pixels.Select((b,i)=>b==(i%4==3?255:0)).All(ok=>ok),name+"保留不透明纯黑内容");
        }
    }

    enum Scene185 { Plain, Chat, Columns, Popup, Rounded, Arrows, Floating, Inset, Blink, Frozen }

    // 先按完整文档的坐标绘制正文。屏幕装饰独立在视口坐标绘制，参考图只保留首次露出的像素。
    sealed class Page185(LongShotDirection direction, Scene185 scene, int step)
    {
        internal bool Horizontal => direction is LongShotDirection.Left or LongShotDirection.Right;
        internal bool Reverse => direction is LongShotDirection.Up or LongShotDirection.Left;
        internal int Axis => Horizontal ? 240 : 120;
        int Cross => Horizontal ? 120 : 240;
        internal int Top => scene is Scene185.Frozen or Scene185.Popup ? 9 : 0;
        internal int Bottom => scene is Scene185.Frozen or Scene185.Popup ? 7 : 0;
        int Left => scene is Scene185.Chat or Scene185.Columns or Scene185.Popup ? Cross / 4 : 0;
        int Right => scene is Scene185.Columns or Scene185.Popup ? Cross / 6 : 0;
        const uint Ground = 0xff374251;
        static uint Ink(int a,int c)
        {
            uint n = unchecked((uint)(a + 97) * 2654435761u ^ (uint)(c + 31) * 2246822519u);
            return 0xff000000 | (n ^ (n >> 15)) & 0xffffff;
        }
        uint Content(int m,int c,int local,int frame)
        {
            uint color=Ink(m,c);
            int x=c-(Cross-(scene==Scene185.Inset ? 41 : 12)), y=local-(14+frame*8);
            if(scene==Scene185.Blink && c>=20 && c<38 && local>=14 && local<28) return Ink(frame,0);
            if(scene==Scene185.Arrows && x>=0 && x<10 &&
                (local<9 && Math.Abs(x-5)<=local/2 || local>=Axis-9 && Math.Abs(x-5)<=(Axis-local)/2)) return Ground;
            if(scene is Scene185.Rounded or Scene185.Arrows or Scene185.Floating or Scene185.Inset &&
                x>=0 && x<10 && y>=0 && y<29)
            {
                int round=Math.Max(0,Math.Abs(x-5)-2)+Math.Max(0,Math.Abs(y-14)-10);
                if(round>5) return color;
                int alpha=scene==Scene185.Floating ? (frame%3)*(x+1)*9 : 255-round*24;
                uint result=0xff000000;
                for(int shift=0;shift<24;shift+=8)
                    result|=(uint)((((color>>shift)&255)*(255-alpha)+168*alpha)/255)<<shift;
                return result;
            }
            return color;
        }
        static uint Side(int m,int c,int axis,int breadth) =>
            m==0 || m==axis-1 || c==0 || c==breadth-1 ? Ground : Ink(m+10003,c);
        internal ScreenshotImage Draw(int frames,bool golden=false,bool trim=false,int orthogonal=0)
        {
            int travel=frames*step;
            int axis=Axis+(golden ? travel : 0), skip=trim ? Left : 0, breadth=Cross-(trim ? Left+Right : 0);
            int w=Horizontal ? axis : breadth, h=Horizontal ? breadth : axis;
            byte[] bytes=new byte[w*h*4];
            var p=MemoryMarshal.Cast<byte,uint>(bytes.AsSpan());
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
            {
                int m=Horizontal ? x : y, c=(Horizontal ? y : x)+skip;
                int source=golden ? m : m+(Reverse ? 3*step-travel : travel);
                // 倒向金样的物理左/上端对应当前视口起点。
                if(golden && Reverse) source+=3*step-travel;
                int seed=golden && Reverse ? m-travel : m;
                uint color;
                if(c<Left || c>=Cross-Right)
                {
                    color=seed>=0 && seed<Axis ? Side(seed,c,Axis,Cross) : Ground;
                    // 分栏外框有自己连续的线色，延伸时仍能与只保留一份的侧栏图区分。
                    if(scene==Scene185.Columns && (c==1 || c==Cross-2)) color=0xff809080;
                }
                else if(m<Top)
                {
                    int tick=scene==Scene185.Frozen && m==2 && c<7 && (!golden || Reverse) ? frames : 0;
                    color=Ink(m+5000+tick,c);
                }
                else if(m>=axis-Bottom)
                {
                    int tick=scene==Scene185.Frozen && m==axis-3 && c<7 && (!golden || !Reverse) ? frames : 0;
                    color=Ink(m-axis+8000+tick,c);
                }
                else
                {
                    int f=frames, local=m;
                    if(golden)
                    {
                        int beyond=Reverse ? travel+Top-m : m-(Axis-Bottom)+1;
                        f=Math.Max(0,(beyond+step-1)/step);
                        local=Reverse ? m-(frames-f)*step : m-f*step;
                    }
                    color=Content(source,c+orthogonal,local,f);
                }
                p[y*w+x]=color;
            }
            return new(w,h,bytes);
        }
    }

    async Task ProbeFourWay(nint hwnd,List<string> log,Action<bool,string> check)
    {
        Native.GetWindowRect(hwnd,out var r);
        var area=new ScreenRect(r.Left,r.Top,240,120);
        var input=new FixtureWheel(hwnd);
        using var service=new ScreenshotService(Store.DirectoryPath,false) { ScrollInput=input };
        service.Apply(new());
        string prefix=output+"-page.png.";
        void Put(int i,ScreenshotImage image)=>File.WriteAllBytes(prefix+i,image.Pixels);
        void Show(int i)=>SendMessageW(hwnd,0x8003,i,0);
        bool Equal(ScreenshotImage actual,ScreenshotImage expected)=>actual.Width==expected.Width && actual.Height==expected.Height &&
            actual.Pixels.AsSpan().SequenceEqual(expected.Pixels);
        async Task Until(Func<bool> condition,string label)
        {
            var clock=Stopwatch.StartNew();
            while(!condition() && clock.ElapsedMilliseconds<5500) await Task.Delay(20);
            check(condition(),label);
        }
        var footerGolden=await ReadLongShotPng(output+"-footer-4.png");
        var footerFrames=new List<ScreenshotImage>();
        for(int i=0;i<4;i++)
        {
            var frame=await ReadLongShotPng(output+"-footer-"+i+".png");
            footerFrames.Add(frame);
            Put(i,frame);
        }
        Show(0);
        SendMessageW(hwnd,0x8004,(int)LongShotDirection.Down,0);
        using(var automatic=service.StartLongShot(area,hwnd,48,24,54,18)!)
        {
            automatic.AutoScroll=true;
            await Until(()=>automatic.Progress.Status==LongShotStatus.Bottom,"固定输入栏与悬浮按钮自动滚到底");
            check(Equal(await automatic.ComposeAsync(default),footerGolden),"自动拼接逐像素保留正文、两侧留白及一份底栏");
            var png=await automatic.SaveAsync(Store.DirectoryPath,default);
            check(Equal(await ReadLongShotPng(png),footerGolden),"默认保存 PNG 完整保留留白与细边框");
        }
        using(var doc=new ScreenshotLongShotDocument(footerFrames[0],48,24))
        {
            check(doc.Accept(footerFrames[1],true)==17 && doc.Accept(footerFrames[3],true)==34,
                "带悬浮按钮的正文以不同步长连续滚动");
            var trimmed=doc.Compose(true,default);
            check(trimmed.Width==200 && trimmed.Height==footerGolden.Height,"开启裁剪时移除两侧各 20 像素留白");
            for(int y=0;y<trimmed.Height;y++)
                if(!trimmed.Pixels.AsSpan(y*800,800).SequenceEqual(footerGolden.Pixels.AsSpan((y*240+20)*4,800)))
                    throw new InvalidOperationException("固定输入栏裁边后第 "+y+" 行不符");
        }
        foreach(var invalid in new[]{area with {Width=32769,Height=1},area with {Width=1,Height=32769}})
        {
            try { using var invalidShot=service.StartLongShot(invalid,hwnd,7,5,9,3); check(false,"超限选区"); }
            catch(ArgumentOutOfRangeException){check(true,"拒绝超限选区");}
        }
        // 窗口路径采集每次绘制的同一张图，再把原始 BGRA 送进产品文档。
        Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Open(hwnd,ScreenshotLongShotNative.Rect(area),out var handle));
        ScreenshotImage Capture(int index,ScreenshotImage expected)
        {
            Put(index,expected);
            Show(index);
            var buffer=new byte[expected.Pixels.Length];
            var clock=Stopwatch.StartNew();
            do
            {
                int hr=ScreenshotLongShotNative.Read(handle,buffer,true);
                Marshal.ThrowExceptionForHR(hr);
                if(hr==0 && buffer.AsSpan().SequenceEqual(expected.Pixels)) return new(240,120,buffer);
                Thread.Sleep(8);
            } while(clock.ElapsedMilliseconds<2500);
            throw new InvalidOperationException("隐藏窗口采集未取得指定帧 "+index);
        }
        try
        {
            // 稀疏文字、纯色固定栏，2% 闪烁恰好盖住左边的定位纹理。
            var legacy=await ReadLongShotPng(output+"-page.png");
            ScreenshotImage LegacyFrame(int offset,int height,bool blink)
            {
                byte[] pixels=new byte[240*height*4];
                for(int y=0;y<height;y++)
                {
                    int line=y<8 ? y : y>=height-6 ? legacy.Height-height+y : y+offset;
                    Array.Copy(legacy.Pixels,line*960,pixels,y*960,960);
                    if(blink && y<48)
                        for(int x=0;x<12;x++) Array.Fill<byte>(pixels,111,(y*240+x)*4,3);
                }
                return new(240,height,pixels);
            }
            using(var sparse=new ScreenshotLongShotDocument(Capture(0,LegacyFrame(0,120,false)),120,72))
            {
                var initial=sparse.Progress.Preview;
                check(sparse.Accept(Capture(1,LegacyFrame(0,120,true)),false)==0 &&
                    sparse.Progress.Status==LongShotStatus.Ready && ReferenceEquals(initial,sparse.Progress.Preview),"单独闪烁不锁定");
                check(sparse.Accept(Capture(1,LegacyFrame(32,120,true)),false)==32 && sparse.Progress.FixedTop==8 &&
                    sparse.Progress.FixedBottom==6 && Equal(sparse.Compose(false,default),LegacyFrame(0,152,false)),
                    "闪烁覆盖稀疏正文与固定栏交界仍逐像素一致");
            }
            foreach(var dir in Enum.GetValues<LongShotDirection>())
            foreach(var scene in Enum.GetValues<Scene185>())
            foreach(int step in (dir is LongShotDirection.Left or LongShotDirection.Right ? new[]{48,80,144} : new[]{24,40,72}))
            {
                var page=new Page185(dir,scene,step);
                string name=$"{dir}/{scene}/{step}";
                using var doc=new ScreenshotLongShotDocument(Capture(0,page.Draw(0)),240,93,153,120);
                check(doc.Progress.Direction==LongShotDirection.Down && doc.Progress.Status==LongShotStatus.Ready,name+" 首帧");
                for(int i=1;i<=3;i++)
                {
                    int added=doc.Accept(Capture(i,page.Draw(i)),false);
                    var p=doc.Progress;
                    check(added==step && p.Direction==dir && p.FixedTop==page.Top && p.FixedBottom==page.Bottom,
                        $"{name} 第{i}步 位移={added} 固定区={p.FixedTop}/{p.FixedBottom} 状态={p.Status}");
                    var whole=page.Draw(i,true);
                    int length=page.Horizontal ? 153 : 93;
                    int origin=page.Reverse ? 0 : page.Axis+i*step-length;
                    var preview=p.Preview!;
                    check(preview.Width==(page.Horizontal ? length : 240) && preview.Height==(page.Horizontal ? 120 : length) &&
                        p.Appended==Math.Min(step,length),name+" 预览尺寸");
                    for(int y=0;y<preview.Height;y++)
                    {
                        int at=((y+(page.Horizontal ? 0 : origin))*whole.Width+(page.Horizontal ? origin : 0))*4;
                        if(!whole.Pixels.AsSpan(at,preview.Width*4).SequenceEqual(preview.Pixels.AsSpan(y*preview.Width*4,preview.Width*4)))
                            throw new InvalidOperationException($"{name} 第{i}步预览第{y}行不符");
                    }
                    var seams=Enumerable.Range(0,i).Select(n=>(page.Reverse ? page.Top+(i-n)*step : page.Axis-page.Bottom+n*step)-origin)
                        .Where(n=>n>=0 && n<length).Order().ToArray();
                    check(p.Seams.SequenceEqual(seams),name+" 拼缝");
                }
                foreach(bool trim in new[]{false,true})
                {
                    var expected=page.Draw(3,true,trim);
                    check(Equal(doc.Compose(trim,default),expected),name+" 合成 trim="+trim);
                    string file=prefix+"save.png";
                    doc.WritePng(file,trim,default);
                    check(Equal(await ReadLongShotPng(file),expected),name+" PNG trim="+trim);
                }
            }
        }
        finally { ScreenshotLongShotNative.Close(handle); }
        foreach(var dir in Enum.GetValues<LongShotDirection>())
        {
            bool horizontal=dir is LongShotDirection.Right or LongShotDirection.Left;
            int step=horizontal ? 48 : 24;
            var page=new Page185(dir,Scene185.Plain,step);
            using(var doc=new ScreenshotLongShotDocument(page.Draw(0),48,24))
            {
                check(doc.Accept(page.Draw(1),false)==step,"首步锁定 "+dir);
                var preview=doc.Progress.Preview;
                check(doc.Accept(page.Draw(5),false)==0 && doc.Progress.Status==LongShotStatus.TooFast &&
                    ReferenceEquals(preview,doc.Progress.Preview),"过快保留锚点 "+dir);
                check(doc.Accept(page.Draw(2),false)==step && doc.Progress.Status==LongShotStatus.Stitching,"回到有效重叠 "+dir);
                check(doc.Accept(page.Draw(2,orthogonal:17),false)==0 && doc.Progress.Direction==dir,"正交滚动不写入 "+dir);
                check(Equal(doc.Compose(false,default),page.Draw(2,true)),"恢复后逐像素一致 "+dir);
            }
            for(int i=0;i<=3;i++) Put(i,page.Draw(i));
            Show(0);
            using(var manual=service.StartLongShot(area,hwnd,48,24,54,18)!)
            {
                List<long> changes=[];
                manual.Changed+=(_,p)=>{ if(p.Status==LongShotStatus.Stitching && p.Appended>0) changes.Add(Environment.TickCount64); };
                for(int i=1;i<=3;i++)
                {
                    Show(i);
                    int extent=page.Axis+i*step;
                    await Until(()=>(horizontal ? manual.Progress.Width : manual.Progress.Height)==extent,"手动拼接 "+dir);
                }
                input.ManualWheel=3;
                await Until(()=>manual.Progress.Status==LongShotStatus.Bottom,"手动到达边界 "+dir);
                check(changes.Count>=2 && changes.Zip(changes.Skip(1),(a,b)=>b-a).All(ms=>ms>=100),"拼接回调相隔至少 100 ms "+dir);
                int wheels=input.Wheels;
                foreach(int takeover in new[]{0,1,2})
                {
                    manual.AutoScroll=true;
                    if(takeover==0) input.Cursor.Y+=7;
                    else if(takeover==1) input.Hit=0;
                    else input.Active=0;
                    await Until(()=>manual.Progress.Status==LongShotStatus.AutoPaused,"用户接管 "+dir);
                    input.Hit=input.Active=null;
                }
                check(input.Wheels==wheels,"接管后未发送任何输入 "+dir);
            }
            foreach(int mode in horizontal ? new[]{0,1,2} : new[]{0})
            {
                Show(0);
                SendMessageW(hwnd,0x8004,(int)dir,mode);
                using var shot=service.StartLongShot(area,hwnd,48,24,54,18)!;
                if(dir!=LongShotDirection.Down)
                {
                    Show(1);
                    await Until(()=>shot.Progress.Direction==dir,"手动锁定 "+dir);
                }
                shot.AutoScroll=true;
                await Until(()=>shot.Progress.Status==(mode==2 ? LongShotStatus.AutoBlocked : LongShotStatus.Bottom),
                    $"{dir} 自动滚动 mode={mode} 到达终态");
                check(!shot.AutoScroll && Equal(await shot.ComposeAsync(default),page.Draw(mode==2 ? 1 : 3,true)),
                    $"{dir} 自动滚动逐像素 mode={mode}");
            }
        }
        foreach(var name in Enumerable.Range(0,6).Select(i=>prefix+i).Append(prefix+"save.png")) File.Delete(name);
    }

    static void Probe185Performance(string directory,bool horizontal,List<string> log,Action<bool,string> check)
    {
        static ScreenshotImage Frame(int w,int h,int dx,int dy,byte[] buffer)
        {
            var pixels=MemoryMarshal.Cast<byte,uint>(buffer.AsSpan());
            for(int y=0;y<h;y++)
                for(int x=0;x<w;x++) pixels[y*w+x]=0xff000000u |
                    ((uint)(x+dx)*2654435761u ^ (uint)(y+dy)*2246822519u)&0xffffff;
            return new(w,h,buffer);
        }
        {
            const int w=1920,h=1080;
            var a=Frame(w,h,0,0,new byte[w*h*4]);
            var b=Frame(w,h,horizontal ? 384 : 0,horizontal ? 0 : 216,new byte[w*h*4]);
            var match=ScreenshotLongShotMatch.Find(a,b,null,out _);
            check(match is { } m && m.Horizontal==horizontal && m.Shift==(horizontal ? 384 : 216),"1080p 位移");
            double maximum=0,total=0;
            for(int i=0;i<20;i++)
            {
                var start=Stopwatch.GetTimestamp();
                ScreenshotLongShotMatch.Find(a,b,i%2==0 ? null : match,out _);
                double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                maximum=Math.Max(maximum,ms); total+=ms;
            }
            log.Add($"1080p {(horizontal ? "Right" : "Down")} 匹配 20 帧平均 {total/20:F2} ms，最大 {maximum:F2} ms");
            check(maximum<=30,"1920×1080 匹配不超过 30 ms");
        }
        {
            const int w=1280,h=1080;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            using var proc=Process.GetCurrentProcess();
            long baseline=proc.WorkingSet64,peak=baseline;
            byte[] next=new byte[w*h*4];
            using var doc=new ScreenshotLongShotDocument(Frame(w,h,0,0,new byte[w*h*4]),120,90,150,70);
            int step=(horizontal ? w : h)/2;
            for(int n=1;n<=38;n++)
            {
                var previous=doc.Tail.Pixels;
                int added=doc.Accept(Frame(w,h,horizontal ? step*n : 0,horizontal ? 0 : step*n,next),false);
                if(added!=step) throw new InvalidOperationException("20 屏性能样本中断");
                next=previous;
                proc.Refresh(); peak=Math.Max(peak,proc.WorkingSet64);
            }
            var spill=new FileInfo(doc.BackingFile!);
            log.Add($"20 屏 {(horizontal ? "Right" : "Down")} {doc.Progress.Width}×{doc.Progress.Height}，进程峰值 {proc.PeakWorkingSet64/1048576d:F1} MiB，逐步采样峰值 {peak/1048576d:F1} MiB，较起点增加 {(peak-baseline)/1048576d:F1} MiB，临时文件 {spill.Length/1048576d:F1} MiB");
            check(spill.Length>0 && doc.Progress.Width*doc.Progress.Height==w*h*20,"20 屏落盘和尺寸");
            if(horizontal)
            {
                for(int n=39;doc.Progress.Status!=LongShotStatus.Limit;n++)
                {
                    var previous=doc.Tail.Pixels;
                    if(doc.Accept(Frame(w,h,n*step,0,next),false)<=0) throw new InvalidOperationException("横向上限前中断");
                    next=previous;
                }
                check(doc.Progress.Width==LongShotLimits.MaxExtent,"最后一条只写剩余宽度");
                bool refused=false;
                try { doc.Compose(false,default); } catch(InvalidOperationException){refused=true;}
                check(refused,"超过复制上限的横图仍走流式 PNG");
                string file=Path.Combine(directory,"Pane-longshot-"+Guid.NewGuid().ToString("N")+".png");
                try
                {
                    doc.WritePng(file,false,default);
                    using var fs=File.OpenRead(file);
                    using var stream=fs.AsRandomAccessStream();
                    var decoder=Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
                    check(decoder.PixelWidth==doc.Progress.Width && decoder.PixelHeight==h,"横向落盘 PNG 尺寸");
                    foreach(uint y in new uint[]{0,h/2,h-1})
                    {
                        var transform=new Windows.Graphics.Imaging.BitmapTransform {Bounds=new(){X=0,Y=y,Width=decoder.PixelWidth,Height=1}};
                        var data=decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                            Windows.Graphics.Imaging.BitmapAlphaMode.Straight,transform,Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult().DetachPixelData();
                        for(int x=0;x<doc.Progress.Width;x++)
                        {
                            uint expected=0xff000000u | ((uint)x*2654435761u ^ y*2246822519u)&0xffffff;
                            if(BitConverter.ToUInt32(data,x*4)!=expected) throw new InvalidOperationException("横向落盘 PNG 像素不符");
                        }
                    }
                }
                finally { File.Delete(file); }
            }
        }
    }

    void ProbeCaptureShortcuts(ScreenshotService capturing,Action<bool,string> check)
    {
        var previous=screenshot;
        screenshot=capturing;
        try
        {
            foreach(var id in new[]{"launcher","clipboard"})
            {
                Command("hotkey-"+id,0);
                check(panels[id].Shown,"后台采集时热键打开 "+id);
                panels[id].HideImmediately();
            }
            Command("hotkey-memo",0);
            check(secondaries.TryGetValue(SecondaryId.Memo,out var memo) && memo.Shown,"后台采集时热键打开备忘录");
            memo?.HideImmediately();
        }
        finally { screenshot=previous; }
    }

    async Task ProbeLongShot(nint hwnd,List<string> log,Action<bool,string> check)
    {
        static async Task Until(Func<bool> predicate,string name)
        {
            var watch=Stopwatch.StartNew();
            while (!predicate() && watch.ElapsedMilliseconds<4000) await Task.Delay(30);
            if (!predicate()) throw new TimeoutException(name);
        }
        var input=new FixtureWheel(hwnd);
        using var service=new ScreenshotService(Store.DirectoryPath,true) { ScrollInput=input };
        service.Apply(new(new(KeyModifiers.Ctrl|KeyModifiers.Shift|KeyModifiers.Alt,0x83),LongShotTrim:false));
        check(service.HotkeyProblem==null,"隔离桌面注册截图组合键");
        Native.GetWindowRect(hwnd,out var r);
        var area=new ScreenRect(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top);
        check(area.Width==240 && area.Height==120,"夹具物理视口");
        StartLongShot(area,hwnd);
        try
        {
            var frame=FindWindowExW(0,0,"PaneLongShotBorder",null);
            check(longShotPanel!=null && longShot!=null && GetWindowDisplayAffinity(longShotPanel.Input,out uint i) && i==0 &&
                GetWindowDisplayAffinity(longShotPanel.Visual,out uint v) && v==0 && Native.GetWindowRect(longShotPanel.Visual,out var visual) &&
                visual.Left>=area.Right,"选区外的玻璃与内容不遮挡采集、远端可见");
            check(frame!=0 && GetWindowDisplayAffinity(frame,out uint f) && f==0 && (GetWindowLongW(frame,-20)&0x08080028)==0x08080028,
                "框置顶、分层、穿透、不激活且可被远程桌面捕获");
        }
        finally { EndLongShot(); }
        // 整屏没有外沿可画，验证原始尺寸、内框暂隐与恢复，不触碰当前交互桌面。
        var monitor=Hosting.GlassPanel.MonitorFromPoint(new(){X=r.Left,Y=r.Top},2);
        var info=new Hosting.GlassPanel.MonitorInfo { Size=Marshal.SizeOf<Hosting.GlassPanel.MonitorInfo>() };
        check(Hosting.GlassPanel.GetMonitorInfoW(monitor,ref info),"整屏夹具显示器");
        var full=info.Monitor;
        Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Open(0,full,out var screen));
        try
        {
            int w=full.Right-full.Left,h=full.Bottom-full.Top;
            var before=new byte[checked(w*h*4)];
            var after=new byte[before.Length];
            Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Read(screen,before,true));
            Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.BorderOpen(full,0,out var border));
            try
            {
                int pixel=w/2*4;
                uint ink=(BitConverter.ToUInt32(before,pixel)^0xffffffu)&0xffffffu;
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Draw(border,full,8,6,0,ink,0));
                var frame=FindWindowExW(0,0,"PaneLongShotBorder",null);
                check(ScreenshotLongShotNative.InsideBorder(border) && Native.IsWindowVisible(frame) &&
                    Native.GetWindowRect(frame,out var b) && b.Left==full.Left && b.Right==full.Right,"整屏内框位于显示器内");
                ScreenshotLongShotNative.ShowBorder(border,false);
                check(!Native.IsWindowVisible(frame) && ScreenshotLongShotNative.ReadsScreen(screen),"整屏回读前隐藏框");
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.Read(screen,after,false));
                ScreenshotLongShotNative.ShowBorder(border,true);
                check(Native.IsWindowVisible(frame) && after[pixel+3]==255 && (BitConverter.ToUInt32(after,pixel)&0xffffffu)!=ink,
                    "原尺寸首行未采入框色，随后恢复边框");
            }
            finally { ScreenshotLongShotNative.BorderClose(border); }
        }
        finally { ScreenshotLongShotNative.Close(screen); }
        ILongShot Start()=>service.StartLongShot(area,hwnd,120,72)??throw new InvalidOperationException();
        void MoveTo(int y)=>SendMessageW(hwnd,0x8001,y,0);
        var expected=await ReadLongShotPng(output+"-page.png");
        int requests=0;
        service.Requested+=(_,_)=>requests++;
        var message=ScreenshotMessageWindow();
        using var process=Process.GetCurrentProcess();
        await Task.Delay(700);
        var idleBefore=process.TotalProcessorTime;
        var baselineClock=Stopwatch.StartNew();
        await Task.Delay(2500);
        double baselineCpu=(process.TotalProcessorTime-idleBefore).TotalMilliseconds/baselineClock.Elapsed.TotalSeconds;
        using(var shot=Start())
        {
            int cancel=0,finish=0;
            shot.CancelRequested+=(_,_)=>cancel++;
            shot.FinishRequested+=(_,_)=>finish++;
            SendMessageW(message,0x312,176,0); SendMessageW(message,0x312,1,0);
            check(cancel==1 && finish==1 && requests==0,"会话期间 Esc 和截图热键分流");
            ProbeCaptureShortcuts(service,check);
            check(!service.OverlayActive && service.StartLongShot(area,hwnd,120,72)==null,"长截图释放独占交互并拒绝第二个会话");
            var initial=shot.Progress.Preview;
            idleBefore=process.TotalProcessorTime;
            var idle=Stopwatch.StartNew(); await Task.Delay(2500);
            log.Add($"同进程开启前 CPU {baselineCpu:F1} ms/s，长截图空闲 {idle.Elapsed.TotalMilliseconds:F0} ms，进程 CPU {(process.TotalProcessorTime-idleBefore).TotalMilliseconds:F1} ms");
            check(ReferenceEquals(initial,shot.Progress.Preview),"空闲保留预览引用");
            input.ManualWheel=3;
            await Until(()=>shot.Progress.Status==LongShotStatus.Bottom,"手动到底");
            var cover=OpenScreenshotPin(area,_=>new Grid { Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black) });
            try
            {
                Native.SetWindowPos(hwnd,0,r.Left+9,r.Top+5,0,0,0x15);
                MoveTo(32);
                await Until(()=>shot.Progress.Height==152,"移动并遮挡源窗口");
            }
            finally { cover.Close(); Native.SetWindowPos(hwnd,0,r.Left,r.Top,0,0,0x15); }
            check(shot.Progress.FixedTop==8 && shot.Progress.FixedBottom==6,"上下固定区像素");
            check(shot.Progress.Status==LongShotStatus.Stitching,"到底后手动出现新内容可继续");
            check(shot.Progress.Preview is { Width:120,Height:72 } && shot.Progress.Appended==16 && shot.Progress.Seams.Count==1,"底部预览、拼缝和新增高度");
            var good=shot.Progress.Preview;
            MoveTo(116);
            await Until(()=>shot.Progress.Status==LongShotStatus.TooFast,"过快状态");
            check(shot.Progress.Height==152 && ReferenceEquals(good,shot.Progress.Preview),"过快没有写入");
            MoveTo(32);
            await Until(()=>shot.Progress.Status==LongShotStatus.Stitching,"回滚恢复");
            foreach(int offset in new[]{80,144,192})
            {
                MoveTo(offset);
                await Until(()=>shot.Progress.Height==120+offset,"接续滚动");
            }
            var image=await shot.ComposeAsync(default);
            check(image.Width==expected.Width && image.Height==expected.Height && image.Pixels.SequenceEqual(expected.Pixels),"文字、图案、色块和固定区整页逐像素一致");
            string saved=await shot.SaveAsync(Path.Combine(Store.DirectoryPath,"long"),default);
            var png=await ReadLongShotPng(saved);
            check(png.Width==image.Width && png.Height==image.Height && png.Pixels.SequenceEqual(image.Pixels),"WIC 回读 PNG 与复制图一致");
        }
        SendMessageW(message,0x312,1,0);
        check(requests==1 && Native.RegisterHotKey(0,176,0x4000,0x1b),"结束后截图恢复且 Esc 可重新注册");
        Native.UnregisterHotKey(0,176);
        MoveTo(0);
        using(var shot=Start())
        {
            shot.AutoScroll=true;
            await Until(()=>shot.Progress.Status==LongShotStatus.Bottom,"自动滚动到底");
            check(!shot.AutoScroll && input.Moves==1 && input.Wheels==9 && shot.Progress.Height==312,"每步停稳后再滚，到底停下");
            shot.AutoScroll=true; input.Cursor.X+=7;
            await Until(()=>shot.Progress.Status==LongShotStatus.AutoPaused,"移动暂停");
            check(!shot.AutoScroll,"用户接管后立即停滚");
            MoveTo(0);
        }
        MoveTo(0);
        using(var shot=Start())
        {
            // 192 像素是视口的 1.6 倍，全程每 40 ms 走 12 像素，中途不停。
            bool slipped=false, live=false;
            shot.Changed+=(_,p)=>slipped|=p.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch;
            for(int offset=12;offset<=192;offset+=12)
            {
                MoveTo(offset);
                await Task.Delay(40);
                live|=offset<192 && shot.Progress.Height>120;
            }
            await Until(()=>shot.Progress.Height==312,"连续快速滚动接到末尾");
            var image=await shot.ComposeAsync(default);
            check(live && !slipped,"滚动途中已开始拼接，未提示过快");
            check(image.Height==expected.Height && image.Pixels.SequenceEqual(expected.Pixels),"连续快速滚动整页逐像素一致");
        }
        MoveTo(0);
        using(var shot=Start())
        {
            SendMessageW(hwnd,0x8002,1,0);
            int before=input.Wheels;
            shot.AutoScroll=true;
            await Until(()=>shot.Progress.Status==LongShotStatus.AutoBlocked,"拦截滚轮");
            check(input.Wheels-before==5 && !shot.AutoScroll,"窗口吞五格后回到手动");
            SendMessageW(hwnd,0x10,0,0);
            await Until(()=>shot.Progress.Status==LongShotStatus.SourceLost,"关窗");
            check((await shot.ComposeAsync(default)).Height==120,"源消失后可合成");
        }
        await Task.Run(()=>ProbeLongShotStream(check));
        await Task.Run(()=>ProbeLongShotStrips(Store.DirectoryPath,log,check));
    }

    // 滚动中的帧逐个送入，只有最后一帧按停稳处理。
    static void ProbeLongShotStream(Action<bool,string> check)
    {
        static bool Same(ScreenshotImage a,ScreenshotImage b)=>a.Width==b.Width && a.Height==b.Height && a.Pixels.AsSpan().SequenceEqual(b.Pixels);
        static void Moving(ScreenshotLongShotDocument doc,ScreenshotImage frame)=>doc.Apply(doc.Plan(frame,false),false);
        foreach(var dir in Enum.GetValues<LongShotDirection>())
        foreach(var scene in new[]{Scene185.Plain,Scene185.Columns,Scene185.Frozen})
        {
            bool horizontal=dir is LongShotDirection.Left or LongShotDirection.Right;
            var page=new Page185(dir,scene,horizontal ? 22 : 11);
            string name=$"连续滚动 {dir}/{scene}";
            using var doc=new ScreenshotLongShotDocument(page.Draw(0),48,24);
            bool slipped=false;
            for(int i=1;i<=30;i++)
            {
                // 每隔几帧丢一帧，其中一次连丢四帧，相邻两帧仍有重叠。
                if(i%7==3 || i is >=18 and <22) continue;
                Moving(doc,page.Draw(i));
                slipped|=doc.Progress.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch;
            }
            doc.Accept(page.Draw(30),false);
            check(!slipped && doc.Progress.Direction==dir && doc.Progress.Status==LongShotStatus.Stitching,name+" 状态");
            check(Same(doc.Compose(false,default),page.Draw(30,true)),name+" 逐像素一致");
        }
        {
            // 24 像素一步，视口 120。第 3 帧下半截还没画出来，不能进图。
            var page=new Page185(LongShotDirection.Down,Scene185.Plain,24);
            using var doc=new ScreenshotLongShotDocument(page.Draw(0),48,24);
            Moving(doc,page.Draw(1));
            Moving(doc,page.Draw(2));
            var torn=page.Draw(3);
            torn.Pixels.AsSpan(torn.Pixels.Length/2).Fill(255);
            Moving(doc,torn);
            check(doc.Progress.Status is LongShotStatus.Ready or LongShotStatus.Stitching,"单帧拼不上时跳过，不改提示");
            Moving(doc,page.Draw(4));
            doc.Accept(page.Draw(5),false);
            check(Same(doc.Compose(false,default),page.Draw(5,true)),"跳过坏帧后接续且逐像素一致");
        }
        {
            // 整段都没采到时照旧提示，回到有重叠的位置后继续。
            var page=new Page185(LongShotDirection.Down,Scene185.Plain,24);
            using var doc=new ScreenshotLongShotDocument(page.Draw(0),48,24);
            Moving(doc,page.Draw(2));
            Moving(doc,page.Draw(9));
            check(doc.Accept(page.Draw(9),false)==0 && doc.Progress.Status==LongShotStatus.TooFast || doc.Progress.Status==LongShotStatus.Mismatch,"缺口过大仍停写");
            check(doc.Progress.Height==120,"缺口过大没有写入");
            doc.Accept(page.Draw(4),false);
            check(doc.Progress.Status==LongShotStatus.Stitching && Same(doc.Compose(false,default),page.Draw(4,true)),"从候选帧接回，不必滚回起点");
        }
    }

    static void ProbeLongShotStrips(string dir,List<string> log,Action<bool,string> check)
    {
        static ScreenshotImage Page(int w,int h,int offset,bool edges=false,bool repeat=false,byte[]? reuse=null)
        {
            byte[] pixels=reuse??new byte[w*h*4];
            var rows=MemoryMarshal.Cast<byte,uint>(pixels.AsSpan());
            for (int y=0;y<h;y++)
            {
                int line=repeat?(offset+y)%8:offset+y;
                uint color=0xff000000 | unchecked((uint)line*2654435761u)&0xffffff;
                var row=rows.Slice(y*w,w);
                row.Fill(color);
                if (edges)
                {
                    row[..4].Fill(0xffffffff);
                    row[(w-10)..].Fill(0xffeeeeee);
                    if (y>=5+offset/8 && y<25+offset/8) row.Slice(w-7,5).Fill(0xff555555);
                }
            }
            return new(w,h,pixels);
        }
        using(var doc=new ScreenshotLongShotDocument(Page(120,100,0,true),60,32))
        {
            check(doc.Accept(Page(120,100,27,true),false)==27,"滚动条滑块移动时仍能匹配");
            check(doc.Crop(true,default)==(4,106) && doc.Compose(false,default).Width==120,"裁两侧空白和滚动条，关掉保留原宽");
        }
        using(var doc=new ScreenshotLongShotDocument(Page(96,96,0,repeat:true),48,32))
        {
            check(doc.Accept(Page(96,96,3,repeat:true),false)==0 && doc.Progress.Status==LongShotStatus.Mismatch && doc.Progress.Height==96,"重复表格多解拒绝写入");
        }
        using var proc=Process.GetCurrentProcess();
        long baseline=proc.WorkingSet64;
        var cpu=proc.TotalProcessorTime;
        var elapsed=Stopwatch.StartNew();
        const int w=1152,h=384;
        using var tall=new ScreenshotLongShotDocument(Page(w,h,0),48,16);
        byte[] next=new byte[w*h*4];
        int AddPage(int y)
        {
            var previous=tall.Tail.Pixels;
            int added=tall.Accept(Page(w,h,y,reuse:next),false);
            next=previous;
            return added;
        }
        int offset=0;
        while (tall.Progress.Height<30000)
        {
            offset+=Math.Min(240,30000-tall.Progress.Height);
            if (AddPage(offset)<=0) throw new InvalidOperationException("高图拼接中断");
        }
        string file=Path.Combine(dir,"longshot-test-"+Guid.NewGuid().ToString("N")+".png");
        try
        {
            proc.Refresh();
            log.Add($"拼接 {w} × 30000 用时 {elapsed.ElapsedMilliseconds} ms，进程 CPU {(proc.TotalProcessorTime-cpu).TotalMilliseconds:F1} ms，工作集增量 {(proc.WorkingSet64-baseline)/1048576.0:F1} MiB");
            var spill=tall.BackingFile;
            check(spill!=null && File.Exists(spill),"超出常驻预算的历史条带已落盘");
            bool rejected=false;
            try { tall.Compose(false,default); } catch(InvalidOperationException) { rejected=true; }
            check(rejected,"超过复制上限时仍可以流式保存");
            tall.WritePng(file,false,default);
            proc.Refresh();
            log.Add($"保存 30000 行后进程工作集峰值 {proc.PeakWorkingSet64/1048576.0:F1} MiB");
            using var fs=File.OpenRead(file);
            using var stream=fs.AsRandomAccessStream();
            var decoder=Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
            check(decoder.PixelWidth==w && decoder.PixelHeight==30000,"WIC 打开溢写条带的大图");
            foreach (int y in new[]{0,18000,29999})
            {
                var transform=new Windows.Graphics.Imaging.BitmapTransform { Bounds=new() { X=0,Y=(uint)y,Width=1,Height=1 } };
                var sample=decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
                    transform,Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage)
                    .AsTask().GetAwaiter().GetResult().DetachPixelData();
                check(sample.SequenceEqual(Page(1,1,y).Pixels),$"第 {y+1} 行编码像素");
            }
            while (tall.Progress.Status!=LongShotStatus.Limit)
            {
                offset+=240;
                if (AddPage(offset)<=0) throw new InvalidOperationException("高度上限前中断");
            }
            check(tall.Progress.Height==LongShotLimits.MaxHeight,"最后一步只写入剩余高度");
            tall.Dispose();
            check(!File.Exists(spill),"结束后删除临时条带");
        }
        finally { File.Delete(file); }
        const int wide=4800;
        using var pixelLimit=new ScreenshotLongShotDocument(Page(wide,h,0),48,12);
        byte[] buffer=new byte[wide*h*4];
        for (int y=240;pixelLimit.Progress.Status!=LongShotStatus.Limit;y+=240)
        {
            var previous=pixelLimit.Tail.Pixels;
            if (pixelLimit.Accept(Page(wide,h,y,reuse:buffer),false)<=0) throw new InvalidOperationException("像素上限前中断");
            buffer=previous;
        }
        check((long)wide*pixelLimit.Progress.Height==LongShotLimits.MaxPixels,"宽选区先到像素上限");
    }

    // 夹具只在独立桌面运行。合成帧覆盖编码器和状态机，自建窗口单独覆盖 WGC。
    sealed class RecordFixture(ScreenRect rect,int width,int height,bool animate) : IRecordFrameSource
    {
        int frame;
        public int Read(byte[] pixels,ref ScreenshotRecordNative.Bounds area)
        {
            area=new(rect);
            if(!animate && frame!=0) return 1;
            var rgb=MemoryMarshal.Cast<byte,uint>(pixels.AsSpan());
            rgb.Fill(0xff226699);
            int x=(frame++*7)%Math.Max(1,width-32);
            for(int y=0;y<Math.Min(30,height);y++) rgb.Slice(y*width+x,Math.Min(32,width-x)).Fill(0xffddaa22);
            return 0;
        }
        public void Dispose() {}
    }

    [DllImport("Pane.Screenshot.dll")] static extern void PaneRecordEchoKey(nint overlay,uint vk,uint modifiers);
    [DllImport("user32")] static extern int GetSystemMetrics(int index);

    async Task ProbeRecording177(string suite,List<string> log,Action<bool,string> check)
    {
        bool offscreen=Environment.GetEnvironmentVariable("PANE_RECORD_OFFSCREEN")=="1";
        int x=offscreen?GetSystemMetrics(76)-2300:32;
        var a=suite=="177-perf"?new ScreenRect(x,32,1920,1080):new ScreenRect(x,32,320,180);
        string folder=Path.Combine(Store.DirectoryPath,"video");
        var text=new TextBlock {FontSize=30};
        var grid=new Grid {Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255,34,102,153))};
        grid.Children.Add(text);
        var source=suite=="177-perf"?null:OpenScreenshotPin(a,_=>grid);
        nint target=source?.Handle??(nint)long.Parse(Environment.GetEnvironmentVariable("PANE_RECORD_TIMER")!);
        bool synthetic=suite=="177",animate=true;
        var animation=queue.CreateTimer();animation.Interval=TimeSpan.FromMilliseconds(80);
        int counter=0;
        animation.Tick+=(_,_)=>{if(animate) text.Text=(++counter).ToString();};
        if(source!=null) animation.Start();
        ScreenshotService Service(TimeSpan? limit=null) => new(Store.DirectoryPath,synthetic) {
            OpenRecordSource=(r,w,h)=>synthetic?new RecordFixture(a,w,h,animate):new RecordFrameSource(r,w,h),
            RecordLimitForTest=limit
        };
        using var service=Service();
        var hotkey=new Hotkey(KeyModifiers.Ctrl|KeyModifiers.Shift|KeyModifiers.Alt,0x86);
        service.Apply(new ScreenshotSettings(hotkey with {VirtualKey=0x85},RecordHotkey:hotkey));
        var hwnd=synthetic?ScreenshotMessageWindow():0;
        RecordRequest Request(RecordFormat f,int cd=0) => new(a,target,new(Format:f,Countdown:cd,Folder:folder,Cursor:false));
        async Task<RecordingResult> Take(RecordFormat f,int milliseconds,bool pause=false)
        {
            using var session=service.StartRecording(Request(f))!;
            check(service.StartRecording(Request(f))==null,"录制期间互斥");
            await Task.Delay(milliseconds/2);
            if(session.Progress.Status is RecordingStatus.Ending or RecordingStatus.Failed) await session.StopAsync(default);
            if(pause) {
                session.Pause();var elapsed=session.Progress.Elapsed;
                await Task.Delay(1000);check(session.Progress.Status==RecordingStatus.Paused && session.Progress.Elapsed==elapsed,"暂停一秒时间轴冻结");
                session.Resume();
            }
            await Task.Delay(milliseconds-milliseconds/2);
            var task=session.StopAsync(default);
            var result=await task;
            check(ReferenceEquals(task,session.StopAsync(default)) && ReferenceEquals(result,await task),"重复停止取得同一个结果");
            session.Dispose();
            check(File.Exists(result.Path) && result.Poster is {Width:<=560},"保存后释放保留文件和封面");
            return result;
        }
        async Task Verify(RecordingResult result,double expected)
        {
            var file=await Windows.Storage.StorageFile.GetFileFromPathAsync(result.Path);
            if(result.Format==RecordFormat.Gif) {
                using var stream=await file.OpenReadAsync();
                var gif=await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
                check(gif.FrameCount>1 && gif.PixelWidth<=960,"WIC 读到多帧和标准画质尺寸");
                double seconds=0;
                for(uint i=0;i<gif.FrameCount;i++){
                    var f=await gif.GetFrameAsync(i);
                    var data=await f.BitmapProperties.GetPropertiesAsync(new List<string>{"/grctlext/Delay","/grctlext/TransparencyFlag"});
                    seconds+=Convert.ToInt32(data["/grctlext/Delay"].Value)/100d;
                    if(i==1) {
                        check((bool)data["/grctlext/TransparencyFlag"].Value,"GIF 差分帧设置透明索引");
                        var raw=(await f.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                            Windows.Graphics.Imaging.BitmapAlphaMode.Straight,new(),Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                            Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage)).DetachPixelData();
                        check(Enumerable.Range(0,raw.Length/4).Any(j=>raw[j*4+3]==0),"GIF 解码后未变像素透明");
                    }
                }
                check(Math.Abs(seconds-expected)<.6,"GIF 解码帧延时之和");
                log.Add($"GIF 帧数 {gif.FrameCount}，时长 {seconds:F2} 秒，文件 {result.Bytes} 字节");
            } else {
                var props=await file.Properties.GetVideoPropertiesAsync();
                var clip=await Windows.Media.Editing.MediaClip.CreateFromFileAsync(file);
                var video=clip.GetVideoEncodingProperties();
                check(props.Width==result.Width && props.Height==result.Height && video.FrameRate.Numerator==30*video.FrameRate.Denominator,"Media Foundation 解码 MP4 尺寸和 30 fps");
                check(Math.Abs(clip.OriginalDuration.TotalSeconds-expected)<.6,"MP4 容器时长扣掉暂停");
                log.Add($"MP4 {props.Width}×{props.Height}，帧率 {video.FrameRate.Numerator}/{video.FrameRate.Denominator}，时长 {clip.OriginalDuration.TotalSeconds:F2} 秒，文件 {result.Bytes} 字节");
            }
        }
        try {
            check(!Request(RecordFormat.Mp4).Options.SystemAudio && !Request(RecordFormat.Mp4).Options.Microphone,"默认无声录制");
            check(service.RecordSupport.HasFlag(RecordSupport.Gif),"WIC GIF 编码能力");
            if(suite=="177-perf") {
                using var p=Process.GetCurrentProcess();
                foreach(var (format,seconds) in new[]{(RecordFormat.Mp4,60),(RecordFormat.Gif,30)}) {
                    var before=p.TotalProcessorTime;var watch=Stopwatch.StartNew();long peak=0;
                    using var r=service.StartRecording(Request(format))!;
                    while(watch.Elapsed.TotalSeconds<seconds){await Task.Delay(200);p.Refresh();peak=Math.Max(peak,p.WorkingSet64);
                        if(r.Progress.Status==RecordingStatus.Ending) break;}
                    var result=await r.StopAsync(default);
                    double cpu=(p.TotalProcessorTime-before).TotalSeconds/watch.Elapsed.TotalSeconds/Environment.ProcessorCount*100;
                    await Task.Delay(1500);p.Refresh();
                    log.Add($"{format}，录制 {result.Duration.TotalSeconds:F1} 秒，总 CPU {cpu:F2}%，工作集峰值 {peak/1048576d:F1} MiB，停止后 {p.WorkingSet64/1048576d:F1} MiB");
                }
                return;
            }
            if(synthetic){
                using(var panel=FloatingPanel("测试",new Views.Screenshot.RecordResultView())) {
                    check(panel.SetCaptureExclusion(true) && GetWindowDisplayAffinity(panel.Visual,out var v) && v==0x11 &&
                        GetWindowDisplayAffinity(panel.Input,out var i) && i==0x11,"透明面板的两个窗口均设置采集排除");
                }
                int signals=0;service.RecordRequested+=(_,_)=>signals++;
                using(var collision=Service()) {
                    collision.Apply(new(hotkey with {VirtualKey=0x84},RecordHotkey:hotkey));
                    check(collision.ProblemOf(ScreenshotHotkey.Record)!=null,"录屏热键冲突");
                    collision.Apply(new(hotkey with {VirtualKey=0x84},RecordHotkey:hotkey with {VirtualKey=0x83}));
                    check(collision.ProblemOf(ScreenshotHotkey.Record)==null,"录屏热键改键");
                    collision.Apply(new(hotkey with {VirtualKey=0x84}));
                }
                service.OverlayActive=true;SendMessageW(hwnd,0x312,8,0);service.OverlayActive=false;
                check(signals==1,"截图层打开仍触发录屏");
                using(var cd=service.StartRecording(Request(RecordFormat.Gif,3))!) {
                    var counts=new List<int>{cd.Progress.Countdown};int escapes=0;
                    cd.CancelRequested+=(_,_)=>escapes++;
                    cd.Changed+=(_,p)=>{if(p.Status==RecordingStatus.Countdown) counts.Add(p.Countdown);};
                    SendMessageW(hwnd,0x312,177,0);await Task.Delay(2200);
                    check(counts.SequenceEqual([3,2,1]) && escapes==1,"倒计时 3、2、1 和 Esc");
                    try {await cd.StopAsync(default);check(false,"倒计时应当取消");}catch(OperationCanceledException){}
                    check(cd.Progress.Status==RecordingStatus.Cancelled && !Directory.EnumerateFiles(folder).Any(),"取消倒计时没有文件");
                }
                using(var discard=service.StartRecording(Request(RecordFormat.Gif))!) {
                    ProbeCaptureShortcuts(service,check);
                    int captures=0;
                    service.Requested+=(_,_)=>captures++;
                    service.Request(ScreenshotSource.Hotkey);
                    service.RequestDelayed(ScreenshotSource.Hotkey);
                    check(!service.OverlayActive && captures==0 && service.StartRecording(Request(RecordFormat.Gif))==null &&
                        service.StartLongShot(a,0,20,20)==null,"录制释放独占交互但保持采集互斥");
                    SendMessageW(hwnd,0x312,8,0);await Task.Delay(400);discard.Dispose();
                    check(signals==2 && !Directory.EnumerateFiles(folder).Any(),"录制中响应热键，放弃清理暂存文件");
                }
                Marshal.ThrowExceptionForHR(ScreenshotRecordNative.PaneRecordOverlayOpen(1,0x5874c9,0xe5484d,out nint echo));
                try {
                    Marshal.ThrowExceptionForHR(ScreenshotRecordNative.PaneRecordOverlayState(echo,new(a),RecordingStatus.Recording));
                    PaneRecordEchoKey(echo,0x53,5);
                    check(ScreenshotRecordNative.PaneRecordCombo(echo)==0x50053,"显示 Ctrl+Shift+S");
                    PaneRecordEchoKey(echo,0x41,0);PaneRecordEchoKey(echo,0x42,4);
                    check(ScreenshotRecordNative.PaneRecordCombo(echo)==0,"忽略普通字母和 Shift 字母");
                    Marshal.ThrowExceptionForHR(ScreenshotRecordNative.PaneRecordAnimate(echo,"Ctrl\tShift\tS"));
                    byte[] copy=new byte[a.Width*a.Height*4];
                    ScreenshotRecordNative.PaneRecordBlend(echo,copy,a.Width,a.Height,new(a));
                    check(copy.Any(x=>x!=0),"窗口帧包含组合键键帽");
                    await Task.Delay(1340);
                    Marshal.ThrowExceptionForHR(ScreenshotRecordNative.PaneRecordAnimate(echo,null));
                    byte[] fading=new byte[copy.Length];
                    ScreenshotRecordNative.PaneRecordBlend(echo,fading,a.Width,a.Height,new(a));
                    int peak=copy.Max(), remaining=fading.Max();
                    check(remaining>0 && remaining<peak && copy.Select((b,i)=>
                        Math.Abs(fading[i]-b*remaining/(double)peak)<=2).All(ok=>ok),
                        "淡出时字形边缘、键帽和底色按相同比例衰减");
                } finally {ScreenshotRecordNative.PaneRecordOverlayClose(echo);}
            }
            if(service.RecordSupport.HasFlag(RecordSupport.Mp4)) {
                await Verify(await Take(RecordFormat.Mp4,3000,true),3);
                if(synthetic){
                    animate=false;var still=await Take(RecordFormat.Mp4,10000);
                    animate=true;var moving=await Take(RecordFormat.Mp4,10000);
                    check(still.Bytes*2<moving.Bytes,"十秒静止画面文件小于动态的一半");
                    log.Add($"十秒静止 {still.Bytes} 字节，动态 {moving.Bytes} 字节");
                }
            }
            await Verify(await Take(RecordFormat.Gif,3000),3);
            if(synthetic) {
                using var limited=Service(TimeSpan.FromSeconds(1));
                using var shot=limited.StartRecording(Request(RecordFormat.Gif))!;
                var ended=new TaskCompletionSource<RecordingProgress>();
                shot.Changed+=(_,p)=>{if(p.Status==RecordingStatus.Ending) ended.TrySetResult(p);};
                check((await ended.Task.WaitAsync(TimeSpan.FromSeconds(5))).Note==RecordingNote.LimitReached,"GIF 上限触发 Ending");
                await shot.StopAsync(default);
                using var shutdown=Service();
                using var last=shutdown.StartRecording(Request(RecordFormat.Gif))!;
                await Task.Delay(600);shutdown.Dispose();
                var result=await last.StopAsync(default);
                check(File.Exists(result.Path) && !Directory.EnumerateFiles(folder,"*.tmp.*").Any(),"能力停用保存并清理暂存文件");
                using var interrupted=service.StartRecording(Request(RecordFormat.Gif))!;
                await Task.Delay(600);SendMessageW(hwnd,0x2b1,7,0);
                check(interrupted.Progress is {Status:RecordingStatus.Ending,Note:RecordingNote.Interrupted},"锁屏转入 Ending");
                check((await interrupted.StopAsync(default)).Partial,"中断只保存完整帧并标记 Partial");
            } else {
                using var r=service.StartRecording(Request(RecordFormat.Gif))!;
                await Task.Delay(500);source!.MoveTo(a.X+48,80);source.Resize(a.Width*2,a.Height);await Task.Delay(500);
                check(r.Progress.Area.X==a.X+48 && r.Progress.Area.Y==80 && r.Progress.Area.Width==a.Width*2,"WGC 移动与缩放更新窗口区域");
                var ended=new TaskCompletionSource<RecordingProgress>();
                r.Changed+=(_,p)=>{if(p.Status==RecordingStatus.Ending) ended.TrySetResult(p);};
                source.Close();
                check((await ended.Task.WaitAsync(TimeSpan.FromSeconds(5))).Note==RecordingNote.SourceClosed,"源窗口关闭触发收尾");
                var result=await r.StopAsync(default);check(File.Exists(result.Path) && !result.Partial &&
                    result.Width==a.Width && result.Height==a.Height,"源关闭保存初始尺寸的完整文件");
            }
        } finally {animation.Stop();source?.Close();}
    }

    sealed class AudioMarkerFrame(Func<bool> bright) : IRecordFrameSource
    {
        public int Read(byte[] pixels,ref ScreenshotRecordNative.Bounds area)
        {
            MemoryMarshal.Cast<byte,uint>(pixels.AsSpan()).Fill(bright()?0xffeeeeee:0xff222222);
            return 0;
        }
        public void Dispose() {}
    }
    sealed class ToneInput(int frequency,Func<long,int> gain,Func<bool> available) : IRecordAudioInput
    {
        readonly double[] cycle=Enumerable.Range(0,480).Select(i=>Math.Sin(2*Math.PI*i*frequency/48000)).ToArray();
        public bool Collect()=>available();
        public void Mix(int[] sum,long first,int count) {
            for(int i=0;i<count;i++) {
                var frame=first+i;
                int sample=(int)(cycle[frame%cycle.Length]*gain(frame));
                sum[i*2]+=sample;sum[i*2+1]+=sample;
            }
        }
        public void Dispose() {}
    }
    [DllImport("winmm", CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool PlaySoundW(string? file,nint module,uint flags);
    static void WriteTestTone(string file)
    {
        const int count=48000*2;
        using var w=new BinaryWriter(File.Create(file));
        w.Write("RIFF"u8);w.Write(36+count*2);w.Write("WAVEfmt "u8);w.Write(16);
        w.Write((short)1);w.Write((short)1);w.Write(48000);w.Write(96000);w.Write((short)2);w.Write((short)16);
        w.Write("data"u8);w.Write(count*2);
        for(int i=0;i<count;i++) w.Write((short)(Math.Sin(2*Math.PI*i/48)*1024));
    }
    async Task ProbeRecording181(List<string> log,Action<bool,string> check)
    {
        Diagnostics.SetupProbe.RequireHiddenDesktop();
        var area=new ScreenRect(32,32,320,180);
        string folder=Path.Combine(Store.DirectoryPath,"audio181");
        Directory.CreateDirectory(folder);
        int opens=0;
        bool bright=false;
        Func<bool,IRecordAudioInput?> input=_=>throw new InvalidOperationException("不应打开音频设备");
        using var service=new ScreenshotService(Store.DirectoryPath,false) {
            OpenRecordSource=(_,_,_)=>new AudioMarkerFrame(()=>Volatile.Read(ref bright)),
            OpenRecordAudio=mic=>{Interlocked.Increment(ref opens);return input(mic);}
        };
        var support=service.RecordSupport;
        log.Add($"设备能力 {support}");
        async Task Take(string name, RecordFormat format, bool system, bool mic, Func<IScreenRecording,Task> run) {
            var options=new RecordSettings(Format:format,Countdown:0,Cursor:false,Folder:folder,SystemAudio:system,Microphone:mic);
            using var r=service.StartRecording(new(area,0,options))!;
            await run(r);
            var result=await r.StopAsync(default);
            check(!result.Partial && result.Bytes>0,name+" 录像完整保存");
            File.Move(result.Path,Path.Combine(folder,name+Path.GetExtension(result.Path)));
        }
        await Take("gif",RecordFormat.Gif,true,true,_=>Task.Delay(450));
        await Take("off",RecordFormat.Mp4,false,false,_=>Task.Delay(750));
        check(opens==0,"GIF 和两个开关都关的 MP4 不打开设备");

        int missing=0,lost=0;
        bool attached=true;
        input=mic=>mic?null:new ToneInput(1000,_=>0,()=>Volatile.Read(ref attached));
        await Take("silent",RecordFormat.Mp4,true,true,async r=>{
            r.Changed+=(_,p)=>{
                if(p.Note==RecordingNote.MicrophoneUnavailable) missing++;
                if(p.Note==RecordingNote.SystemAudioUnavailable) lost++;
            };
            await Task.Delay(650);Volatile.Write(ref attached,false);await Task.Delay(650);
            check(r.Progress.Status==RecordingStatus.Recording && missing==1 && lost==1,"麦克风拒绝和系统设备中途失效各通知一次，继续录像");
        });
        check(missing==1 && lost==1,"收尾不重复通知");

        long resumeFrame=long.MaxValue;
        static long WallFrame() {
            long t=Stopwatch.GetTimestamp(),f=Stopwatch.Frequency;
            return t/f*48000+t%f*48000/f;
        }
        input=mic=>new ToneInput(mic?600:1000,frame=>frame>=Volatile.Read(ref resumeFrame)?1800:0,()=>true);
        await Take("marker",RecordFormat.Mp4,true,true,async r=>{
            await Task.Delay(900);r.Pause();var frozen=r.Progress.Elapsed;
            await Task.Delay(1000);
            check(r.Progress.Status==RecordingStatus.Paused && r.Progress.Elapsed==frozen,"暂停一秒冻结共同时间轴");
            Volatile.Write(ref resumeFrame,WallFrame());Volatile.Write(ref bright,true);r.Resume();
            await Task.Delay(1000);
        });
        string tone=Path.Combine(folder,"tone.wav");
        WriteTestTone(tone);
        input=mic=>mic?throw new InvalidOperationException("真实麦克风禁止用于探针"):WasapiRecordInput.Open(false);
        try {
            await Take("loopback",RecordFormat.Mp4,true,false,async r=>{
                bool failed=false;r.Changed+=(_,p)=>failed|=p.Note==RecordingNote.SystemAudioUnavailable;
                await Task.Delay(600);
                check(PlaySoundW(tone,0,0x20003),"默认播放设备播放两秒自造 1 kHz");
                await Task.Delay(2400);
                check(!failed,"共享回环持续可用");
            });
        } finally {PlaySoundW(null,0,0);File.Delete(tone);}

        // 对照组和双路组共用相同的静态画面与时长。系统路实际采集，麦克风路只返回自造音。
        input=mic=>mic?new ToneInput(600,_=>1200,()=>true):WasapiRecordInput.Open(false);
        foreach(bool both in new[]{false,true}) {
            using var process=Process.GetCurrentProcess();
            await Take(both?"perf-both":"perf-off",RecordFormat.Mp4,both,both,async r=>{
                await Task.Delay(600);process.Refresh();
                var cpu=process.TotalProcessorTime;var watch=Stopwatch.StartNew();long peak=0;
                for(int i=0;i<25;i++) {await Task.Delay(200);process.Refresh();peak=Math.Max(peak,process.WorkingSet64);}
                double percent=(process.TotalProcessorTime-cpu).TotalSeconds/watch.Elapsed.TotalSeconds/Environment.ProcessorCount*100;
                log.Add($"双路={both}，采样 {watch.Elapsed.TotalSeconds:F2} 秒，CPU {percent:F3}%，工作集峰值 {peak/1048576d:F2} MiB");
            });
        }
        log.Add("PASS screenshot-181");
    }

    async Task RunScreenshotProbe()
    {
        int checks=0;
        List<string> log=[];
        bool recordProbe=Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_SUITE")?.StartsWith("177",StringComparison.Ordinal)==true;
        void Check(bool condition,string name)
        {
            if(!condition) {
                if(recordProbe) log.Add("断言失败 "+name);
                throw new InvalidOperationException(name);
            }
            checks++;
            log.Add("通过 "+name);
        }
        try
        {
            if(demo && Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_SUITE") is "185-Down" or "185-Right")
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                bool horizontal=Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_SUITE")=="185-Right";
                await Task.Run(()=>Probe185Performance(Store.DirectoryPath,horizontal,log,Check));
                log.Add("PASS screenshot-185");
                return;
            }
            if (demo && long.TryParse(Environment.GetEnvironmentVariable("PANE_VERIFY_BROWSER_WINDOW"),out var browserWindow)) {
                await ProbeLongShotBrowser((nint)browserWindow,log,Check);
                log.Add("PASS screenshot-182");
                return;
            }
            if (demo && long.TryParse(Environment.GetEnvironmentVariable("PANE_VERIFY_LONG_WINDOW"),out long longWindow))
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if(Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_SUITE")=="185")
                {
                    await ProbeFourWay((nint)longWindow,log,Check);
                    log.Add("PASS screenshot-185");
                    return;
                }
                await ProbeLongShot((nint)longWindow,log,Check);
                log.Add("PASS screenshot-176");
                return;
            }
            if(demo && Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_174") is { Length:>0 } fixture)
            {
                await ProbeScreenshot174(fixture,log,Check);
                return;
            }
            if(demo && Environment.GetEnvironmentVariable("PANE_VERIFY_LIVE_PIXELS")=="1" &&
                long.TryParse(Environment.GetEnvironmentVariable("PANE_VERIFY_LIVE_SOURCE"),out var visibleSource))
            {
                await ProbePins175((nint)visibleSource,log,Check);
                log.Add("PASS screenshot-175");
                return;
            }
            if(demo && (Environment.GetEnvironmentVariable("PANE_VERIFY_PIN_MOVE")=="1" || Environment.GetEnvironmentVariable("PANE_VERIFY_LIVE_SOURCE")!=null))
            {
                var pinFixture=OpenScreenshotPin(new(20,20,100,80),_=>new Grid());
                var neighbor=OpenScreenshotPin(new(150,20,40,40),_=>new Grid());
                try
                {
                    pinFixture.Resize(110,90);
                    ProbePinMove(pinFixture,neighbor,Check);
                }
                finally { neighbor.Close(); pinFixture.Close(); }
                if(long.TryParse(Environment.GetEnvironmentVariable("PANE_VERIFY_LIVE_SOURCE"),out var source))
                {
                    await ProbePins175((nint)source,log,Check);
                    log.Add("PASS screenshot-175");
                }
                log.Add("PASS pin-drag");
                return;
            }
            if(demo && Environment.GetEnvironmentVariable("PANE_VERIFY_PIN_PIXELS")=="1")
            {
                await ProbePinPixels(log,Check);
                return;
            }
            var service=screenshot??throw new InvalidOperationException("截图模块未启动");
            var token=cancellation.Token;
            string? suite=Environment.GetEnvironmentVariable("PANE_VERIFY_SCREENSHOT_SUITE");
            if(demo && suite=="glass-record") { await ProbeGlassRecording(service,log,Check); log.Add("PASS glass-record"); }
            if(demo && suite=="194") { await ProbeDelay194(Check); log.Add("PASS screenshot-194"); }
            if(demo && suite=="181") await ProbeRecording181(log,Check);
            if(demo && suite is ("177" or "177-wgc" or "177-perf")) await ProbeRecording177(suite,log,Check);
            if(suite is null or "173") ProbeScreenshotHotkeys(Check);
            if(suite is null or "165") await ProbeScreenshotEngine(service,token,log,Check);
            if(suite is null or "166") await ProbeScreenshotHost(service,token,log,Check);
        }
        catch(Exception ex) {
            string message=recordProbe?$"{ex.GetType().Name}（0x{ex.HResult:X8}）":ex.ToString();
            log.Add(message); Environment.ExitCode=1; Console.Error.WriteLine(message);
        }
        finally
        {
            log.Add($"assertions={checks}");
            File.WriteAllLines(output+".screenshot-result",log);
            Shutdown();
        }
    }
    void ProbeScreenshotHotkeys(Action<bool,string> Check)
    {
        ProbeGlassCompatibility(Check);
        using(var binding=new ScreenshotService(Store.DirectoryPath,true))
        {
            var key=new Hotkey(KeyModifiers.Ctrl|KeyModifiers.Shift|KeyModifiers.Alt,0x86);
            var pinKey = key with { VirtualKey=0x85 };
            var otherKey = key with { VirtualKey=0x84 };
            binding.Apply(new(key, PinHotkey:pinKey));
            Check(binding.HotkeyProblem==null,"测试组合键注册");
            nint target=ScreenshotMessageWindow();
            int fromClipboard=0,fromCapture=0;
            binding.PinRequested+=(_,_)=>fromClipboard++;
            binding.PinInCapture+=(_,_)=>fromCapture++;
            SendMessageW(target,0x312,2,0);
            binding.OverlayActive=true;
            SendMessageW(target,0x312,2,0);
            binding.OverlayActive=false;
            Check(fromClipboard==1 && fromCapture==1,"按截图状态分别路由贴图热键");
            using var collision=new ScreenshotService(Store.DirectoryPath,true);
            collision.Apply(new(key));
            Check(collision.HotkeyProblem!=null,"冲突报告");
            int changes = 0;
            collision.ProblemChanged += (_, _) => changes++;
            collision.Apply(new(otherKey, PinHotkey:pinKey));
            Check(binding.PinHotkeyProblem==null && collision.HotkeyProblem==null &&
                collision.PinHotkeyProblem!=null && changes==1,"贴图热键注册与单独占用通知");
            binding.SetRecording(true);
            collision.Apply(new(otherKey, PinHotkey:pinKey));
            Check(collision.PinHotkeyProblem==null,"录键释放贴图组合");
            collision.Apply(new(otherKey, PinHotkey:key));
            binding.SetRecording(false);
            Check(binding.HotkeyProblem!=null && binding.PinHotkeyProblem==null,"改键释放原组合，录键结束重新注册");
            collision.Apply(new(otherKey));
            binding.Apply(new(key, PinHotkey:pinKey));
            Check(binding.HotkeyProblem==null,"清除贴图组合后允许重新注册");
            binding.Dispose();
            collision.Apply(new(key));
            Check(collision.HotkeyProblem==null,"注销和重绑");
        }
    }

    static async Task ProbeOverlaySnap(CancellationToken token,Action<bool,string> check)
    {
        var monitor=Hosting.GlassPanel.MonitorFromPoint(new(),2);
        var info=new Hosting.GlassPanel.MonitorInfo { Size=Marshal.SizeOf<Hosting.GlassPanel.MonitorInfo>() };
        check(Hosting.GlassPanel.GetMonitorInfoW(monitor,ref info),"覆盖窗夹具显示器");
        var r=info.Monitor;
        int x=r.Left+100,y=r.Top+100;
        nint app=Native.CreateWindowExW(8,"STATIC","目标",0x90000000,x,y,200,150,0,0,0,0);
        try
        {
            var button=Native.CreateWindowExW(0,"BUTTON","按钮",0x50000000,10,10,90,50,app,0,0,0);
            check(app!=0 && button!=0,"实际窗口与子控件");
            foreach(uint style in new uint[]{0x28,0x80008,0x08000088})
            {
                var cover=Native.CreateWindowExW(style,"STATIC","覆盖层",0x80000000,r.Left,r.Top,
                    r.Right-r.Left,r.Bottom-r.Top,0,0,0,0);
                try
                {
                    check(cover!=0,"创建覆盖层");
                    if ((style&0x80000)!=0) check(Native.SetLayeredWindowAttributes(cover,0,0,2),"全透明分层窗");
                    Native.SetWindowPos(cover,-1,0,0,0,0,0x53);
                    var snapshot=ScreenshotFrame.SnapshotWindows();
                    check(snapshot.All(n=>n.Handle!=cover),"冻结时跳过顶层遮罩 "+style);
                    using var frame=new ScreenshotFrame(snapshot);
                    var windows=frame.WindowsAt(x+45,y+35);
                    check(windows.Count==2 && windows.All(e=>e.Window==app),"吸附遮罩下的窗口与按钮");
                    var elements=await frame.ElementsAtAsync(x+45,y+35,token);
                    check(elements[^1].Window==app && elements[0].Bounds==windows[0].Bounds,"控件探测保留底层按钮");
                    // 第一次查 UIA 可能超出交互路径的 50ms 预算；后台完成后应能拿到该按钮。
                    for (int n=0;n<30 && elements[0].Kind!=ScreenshotElementKind.Control;n++)
                    {
                        await Task.Delay(40,token);
                        elements=await frame.ElementsAtAsync(x+45,y+35,token);
                    }
                    check(elements[0].Kind==ScreenshotElementKind.Control && elements[0].Bounds==windows[0].Bounds,
                        "UIA 从冻结目标查回真实按钮 "+style);
                }
                finally { if(cover!=0) Native.DestroyWindow(cover); }
            }
        }
        finally { if(app!=0) Native.DestroyWindow(app); }
    }

    async Task ProbeScreenshotEngine(ScreenshotService service,CancellationToken token,List<string> log,Action<bool,string> Check)
    {
        await ProbeOverlaySnap(token,Check);
        var leaf=new ScreenshotFrame.Node(3,new(10,10,10,10),[]);
        var child=new ScreenshotFrame.Node(2,new(5,5,30,30),[leaf]);
        var parent=new ScreenshotFrame.Node(1,new(-10,-10,80,80),[child]);
        using(var tree=new ScreenshotFrame([parent],(_,_,_,rects,_)=>{
            rects[0]=new() {Left=11,Top=11,Right=18,Bottom=18};
            rects[1]=new() {Left=5,Top=5,Right=35,Bottom=35};
            return 2;
        }))
        {
            Check(tree.WindowsAt(12,12).Select(e=>e.Bounds).SequenceEqual([leaf.Bounds,child.Bounds,parent.Bounds]),"子窗口内外顺序");
            var elements=await tree.ElementsAtAsync(12,12,token);
            Check(elements.Count==3 && elements[0].Kind==ScreenshotElementKind.Control && elements[^1].Bounds==parent.Bounds
                && elements[^1].Window==parent.Handle && tree.WindowsAt(12,12).All(e=>e.Window==parent.Handle),"控件到顶层顺序和所属窗口句柄");
            Check(ReferenceEquals(elements,await tree.ElementsAtAsync(12,12,token)),"命中缓存");
            Check(tree.WindowsAt(99,99).Count==0,"桌面返回空");
        }
        using(var gate=new ManualResetEventSlim())
        using(var tree=new ScreenshotFrame([parent],(_,_,_,_,_)=>{gate.Wait(1000);return 0;}))
        {
            var elapsed=Stopwatch.StartNew();
            var fallback=await tree.ElementsAtAsync(12,12,token);
            gate.Set();
            Check(elapsed.ElapsedMilliseconds<500 && fallback[^1].Bounds==parent.Bounds,"UIA 超时返回窗口");
            log.Add($"超时返回 {elapsed.Elapsed.TotalMilliseconds:F1} ms");
        }
        var image=new ScreenshotImage(2,1,[1,2,3,255,4,5,6,255]);
        string pictures=Path.Combine(Store.DirectoryPath,"fixture-pictures");
        using(var defaults=new ScreenshotService(Store.DirectoryPath,false,()=>pictures))
        {
            var path=await defaults.SaveAsync(image,null,token);
            Check(Path.GetDirectoryName(path)==Path.Combine(pictures,"Pane 截图") && File.Exists(path),"默认图片子目录自动创建");
        }
        string directory=Path.Combine(Store.DirectoryPath,"save");
        service.Apply(new(SaveFolder:directory));
        string[] paths=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>service.SaveAsync(image,null,token)));
        Check(paths.Distinct().Count()==4 && paths.All(File.Exists),"设置目录创建与并发保存");
        Check(paths.Any(p=>System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(p),@"^Pane 截图 \d{4}-\d\d-\d\d \d{6} \(2\)\.png$")),"文件名和重名编号");
        string old=await service.SaveTempAsync(image,token);
        File.SetLastWriteTimeUtc(old,DateTime.UtcNow.AddDays(-2));
        string fresh=await service.SaveTempAsync(image,token);
        Check(!File.Exists(old) && File.Exists(fresh),"临时文件清理");
        var watch=Stopwatch.StartNew();
        using(var frame=(ScreenshotFrame)await service.FreezeAsync(token))
        {
            watch.Stop();
            foreach(var (m,backend) in frame.Monitors.Zip(frame.Backends))
            {
                log.Add($"屏幕 {m.Bounds} 比例 {m.Scale} 后端 {backend} 冻结 {watch.Elapsed.TotalMilliseconds:F1} ms");
                if(Environment.OSVersion.Version.Build<22000) Check(backend==2,"旧版系统实际冻结后端为 GDI");
                Check(m.Image.Width==m.Bounds.Width && m.Image.Height==m.Bounds.Height && m.Image.Pixels.Length==m.Image.Width*m.Image.Height*4,"物理像素尺寸");
                Check(Enumerable.Range(0,m.Image.Width*m.Image.Height).All(i=>m.Image.Pixels[i*4+3]==255),"像素不透明");
            }
        }
    }

    async Task ProbeScreenshotHost(ScreenshotService service,CancellationToken token,List<string> log,Action<bool,string> Check)
    {
        bool DefaultAffinity(nint window)
        {
            bool ok=GetWindowDisplayAffinity(window,out uint value);
            if(!ok) log.Add($"亲和性查询失败 hwnd={window:X} error={Marshal.GetLastWin32Error()}");
            return ok && value==0;
        }
        var pin=OpenScreenshotPin(new(20,20,100,80),_=>new Grid());
        pin.Resize(110,90);
        Check(pins.Count==1,"贴图宿主");
        pin.SetOpacity(0.6);
        Check((GetWindowLongW(pin.Handle,-20)&0x80000)!=0 &&
            GetLayeredWindowAttributes(pin.Handle,out _,out byte alpha,out uint flags) &&
            alpha==153 && flags==2,"贴图整窗透明度");
        List<bool> active=[];
        var other=OpenScreenshotPin(new(150,20,40,40),_=>new Grid());
        SetActiveWindow(other.Handle);
        // 从岛窗口查询客户区左键的系统激活决定，不移动用户鼠标。
        var mouseActivation=SendMessageW(GetTopWindow(pin.Handle),0x21,pin.Handle,(0x201<<16)|1);
        Check(mouseActivation==1,"客户区左键允许激活并传递给岛");
        pin.ActiveChanged+=active.Add;
        SetActiveWindow(pin.Handle);
        Check(Native.IsChild(pin.Handle,Native.GetFocus()),"激活后焦点在贴图岛内");
        SetActiveWindow(other.Handle);
        log.Add("贴图激活事件 "+string.Join(",",active));
        Check(active.SequenceEqual([true,false]),"贴图激活和失活各一次");
        other.Close();
        Check(DefaultAffinity(pin.Handle),"贴图 WDA_NONE");

        foreach(var (source,command,key,hide) in new[] {
            (ScreenshotSource.SuperPanel,"show-super","super",true),
            (ScreenshotSource.Tray,"tray-menu 400,400","tray",true),
            (ScreenshotSource.Hotkey,"show-launcher","launcher",false),
            (ScreenshotSource.Gesture,"show-launcher","launcher",false)})
        {
            Command(command);
            await Task.Delay(350);
            var origin=panels[key];
            Check(origin.Shown && Native.IsWindowVisible(origin.Input),$"{source} 请求前面板可见");
            service.Request(source);
            Check(origin.Shown!=hide && Native.IsWindowVisible(origin.Input)!=hide &&
                Native.IsWindowVisible(origin.Visual)!=hide,$"{source} 发起时面板可见性");
            for(int i=0;i<200 && screenshotWindows.Count==0 && service.OverlayActive;i++) await Task.Delay(10);
            Check(screenshotFrame!=null,$"{source} 冻结完成");
            CloseScreenshot();
            origin.HideImmediately();
        }
        // WGC 在某些机器上返回活动显示器，即使调用方在隐藏桌面。先用本探针独有的
        // 两块实色确认画面包含测试启动器，才可将前后像素变化归因于这个窗口。
        var launcher=panels["launcher"];
        var content=(Grid)((UserControl)launcher.View).Content;
        const uint markerA=0xff31d48c, markerB=0xffd4328c;
        var marker=new StackPanel {Orientation=Orientation.Horizontal, IsHitTestVisible=false,
            HorizontalAlignment=Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment=Microsoft.UI.Xaml.VerticalAlignment.Center};
        foreach(uint argb in new[]{markerA,markerB})
            marker.Children.Add(new Border {Width=18, Height=18, Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(255,(byte)(argb>>16),(byte)(argb>>8),(byte)argb))});
        content.Children.Add(marker);
        using var baseline=await service.FreezeAsync(token);
        Command("show-launcher");
        await Task.Delay(600);
        Check(marker.ActualWidth>0 && marker.ActualHeight>0,"测试色块已排版");
        Check(launcher.Shown && Native.IsWindowVisible(launcher.Input),"启动器已显示");
        foreach(var panel in panels.Values)
        {
            Check(DefaultAffinity(panel.Visual),"视觉窗 WDA_NONE");
            Check(DefaultAffinity(panel.Input),"内容窗 WDA_NONE");
        }
        using var visible=await service.FreezeAsync(token);
        Native.GetWindowRect(launcher.Input,out var rect);
        freezeClock.Restart();
        service.Request(ScreenshotSource.Launcher);
        Check(!launcher.Shown && !Native.IsWindowVisible(launcher.Input) && !Native.IsWindowVisible(launcher.Visual),"启动器双窗口同步隐藏");
        for(int i=0;i<200 && screenshotWindows.Count==0 && service.OverlayActive;i++) await Task.Delay(10);
        Check(screenshotFrame!=null && screenshotWindows.Count==screenshotFrame.Monitors.Count,"每屏一个截图层");
        foreach(var overlay in screenshotWindows) Check(DefaultAffinity(overlay.Handle),"截图层 WDA_NONE");
        log.Add($"Request(Launcher) 到冻结完成 {freezeClock.Elapsed.TotalMilliseconds:F1} ms");
        var saved=screenshotFrame!;
        var m0=baseline.Monitors.First(m=>m.Primary);
        var m1=visible.Monitors.First(m=>m.Primary);
        var m2=saved.Monitors.First(m=>m.Primary);
        int changed=0,restored=0,colorA=0,colorB=0;
        for(int y=Math.Max(rect.Top,m0.Bounds.Y);y<Math.Min(rect.Bottom,m0.Bounds.Bottom);y++)
            for(int x=Math.Max(rect.Left,m0.Bounds.X);x<Math.Min(rect.Right,m0.Bounds.Right);x++)
            {
                int offset=((y-m0.Bounds.Y)*m0.Image.Width+x-m0.Bounds.X)*4;
                int before=BitConverter.ToInt32(m0.Image.Pixels,offset);
                int shown=BitConverter.ToInt32(m1.Image.Pixels,offset);
                if(before==shown) continue;
                if((uint)shown==markerA) colorA++;
                if((uint)shown==markerB) colorB++;
                changed++;
                if(before==BitConverter.ToInt32(m2.Image.Pixels,offset)) restored++;
            }
        log.Add($"启动器范围内显示前后改变 {changed} 像素，请求后恢复 {restored}");
        content.Children.Remove(marker);
        if(colorA>0 && colorB>0) Check(restored==changed,"启动器像素已恢复");
        else log.Add($"冻结画面未辨认出测试启动器（两种色块像素 {colorA}/{colorB}），像素恢复待实机核验");
        Check(saved.WindowsAt(60,50).Any(e=>e.Bounds==new ScreenRect(20,20,110,90)),"窗口表收录贴图");
        int requests=0;
        service.Requested+=(_,_)=>requests++;
        service.Request(ScreenshotSource.Launcher);
        Check(requests==0,"截图期间去重");
        await Modules.ApplyAsync(Modules.Preview(ModuleIds.Screenshot,false),token);
        Check(Screenshot==null && pins.Count==0 && screenshotWindows.Count==0 && saved.Monitors.Count==0,"停用清理窗口和位图");
    }

}
