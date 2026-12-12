using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Pane.Settings;

static class RestrictedHotkeyTests
{
    [DllImport("user32", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern nint CreateDesktopW(string name, nint device, nint devmode, uint flags, uint access, nint security);
    [DllImport("user32", SetLastError=true)] static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] static extern nint GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", SetLastError=true)] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32", SetLastError=true)] static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint vk);
    [DllImport("user32", SetLastError=true)] static extern bool UnregisterHotKey(nint window, int id);

    internal static int Run(PaneSettings defaults, bool registerHotkeys)
    {
        int count=0;
        void Check(bool ok, string name) { count++; if (!ok) throw new Exception(name); }
        for (ushort vk=0; vk<=256; vk++) {
            var key=new Hotkey(KeyModifiers.None, vk);
            Check(HotkeyPolicy.Allows(key, HotkeyUse.GlobalRestricted) == (vk is 4 or 5 or 6 or >=112 and <=122 or >=124 and <=135), $"受限主键 {vk}");
            Check(!HotkeyPolicy.Allows(key, HotkeyUse.GlobalKeyboard), $"原组合字段 {vk}");
        }
        foreach (var vk in new ushort[]{1,2,4,5,6,255,256}) {
            Check(!HotkeyPolicy.Allows(new(KeyModifiers.Alt,vk),HotkeyUse.GlobalRestricted),"鼠标或无效主键");
            Check(HotkeyPolicy.IsMouseCandidate("screenshot",new(KeyModifiers.None,vk)) == (vk is 4 or 5 or 6),"鼠标预留");
        }
        Check(!HotkeyPolicy.ValidStoredBindings(defaults with {Launcher=defaults.Launcher with {
            AppHotkeys=[new("launcher","",new(KeyModifiers.Alt,65))]
        }}),"损坏的应用标识不能编辑内置动作");
        Check(!HotkeyPolicy.IsMouseCandidate("gesture-pause",new(KeyModifiers.None,4)),"鼠标用途隔离");
        Check(!HotkeyPolicy.Allows(new((KeyModifiers)16,112),HotkeyUse.GlobalRestricted),"未知修饰位");
        Check(HotkeyPolicy.Allows(new(KeyModifiers.None,9),HotkeyUse.LocalPanelKey),"局部 Tab");
        Check(HotkeyPolicy.Allows(new(KeyModifiers.None,116),HotkeyUse.SendKeysAction),"发送 F5");
        Check(HotkeyPolicy.Allows(new(KeyModifiers.None,162){DoubleTap=true},HotkeyUse.DoubleTap),"修饰键双敲");

        var middle=new Hotkey(KeyModifiers.None,4);
        var back=new Hotkey(KeyModifiers.None,5);
        var side=new Hotkey(KeyModifiers.None,6);
        var memoMouse=HotkeyPolicy.SetOverride(defaults,"memo-open",side);
        Check(HotkeyPolicy.MouseBindings(memoMouse,0,id=>HotkeyPolicy.ModuleFor(id)=="memo").GetValueOrDefault(8)=="memo-open",
            "备忘录模块分派打开侧键");
        var function=new Hotkey(KeyModifiers.None,0x78);
        Check(HotkeyPolicy.Effective(HotkeyPolicy.SetOverride(defaults,"memo-open",function),"memo-open")==function,
            "打开备忘录使用本机功能键");
        foreach(var key in new[]{middle with { DoubleTap=true },middle with { Modifiers=KeyModifiers.Alt },
            back with { Modifiers=KeyModifiers.Alt },side with { Modifiers=KeyModifiers.Alt }})
            Check(!HotkeyPolicy.Allows(key,HotkeyUse.GlobalRestricted)&&!HotkeyPolicy.IsMouseCandidate("pin",key),
                "双击中键与带修饰键的鼠标点击不可录入");
        Check(defaults.Screenshot.SelectionMiddlePin,"选区内中键贴图默认开启");
        foreach(bool enabled in new[]{false,true}){
            var settings=defaults with {Screenshot=defaults.Screenshot with {SelectionMiddlePin=enabled}};
            Check(HotkeyPolicy.Screenshot(settings).SelectionMiddlePin==enabled,"截图策略沿用中键贴图开关");
            var json=JsonSerializer.Serialize(settings,SettingsJson.Default.PaneSettings);
            Check(JsonSerializer.Deserialize(json,SettingsJson.Default.PaneSettings)!.Screenshot.SelectionMiddlePin==enabled,
                "中键贴图设置往返");
        }
        var oldScreenshot=JsonSerializer.SerializeToNode(defaults.Screenshot,SettingsJson.Default.ScreenshotSettings)!.AsObject();
        oldScreenshot.Remove(nameof(ScreenshotSettings.SelectionMiddlePin));
        Check(oldScreenshot.Deserialize(SettingsJson.Default.ScreenshotSettings)!.SelectionMiddlePin,"旧设置缺少中键贴图字段时默认开启");
        Check(HotkeyPolicy.MouseButton(middle)==2&&HotkeyPolicy.MouseButton(back)==4&&HotkeyPolicy.MouseButton(side)==8,"VK 与手势掩码");
        var local=HotkeyPolicy.SetOverride(defaults,"screenshot",middle);
        local=local with { Modules=new(){["gestures"]=false,["super-panel"]=false,["screenshot"]=false} };
        Check(HotkeyPolicy.MouseConflicts(local,2,"pin",middle).SequenceEqual(["gestures","screenshot"]),"停用手势与全局动作保留占位");
        Check(HotkeyPolicy.MouseConflicts(local,4,"pin",back).SequenceEqual(["gestures","super-panel"]),"手势和面板共享同键");
        Check(HotkeyPolicy.MouseOwners(local,2).Single()=="screenshot","反向指定全局所有者");
        var collision=HotkeyPolicy.SetOverride(local,"pin",middle);
        Check(HotkeyPolicy.MouseConflicts(collision,0,"pin",middle).Single()=="screenshot" &&
            HotkeyPolicy.MouseConflicts(collision,0,"screenshot",middle).Single()=="pin" && collision.LocalHotkeys.Count==2,"批量互撞两项均保留待改");
        Check(HotkeyPolicy.MouseBindings(collision,0,_=>true).Count==0 && HotkeyPolicy.MouseBindings(local,2,_=>true).Count==0,
            "批量冲突均不发布");
        Check(HotkeyPolicy.MouseBindings(local,0,id=>id=="screenshot").GetValueOrDefault(2)=="screenshot" &&
            HotkeyPolicy.MouseBindings(local,0,_=>false).Count==0,"仅截图能力开启时独立保活，动作停用时卸载");
        Check(!HotkeyPolicy.MouseConflicts(local,0,"screenshot",middle).Any(),"释放触发键后自动恢复");

        Check(HotkeyPolicy.RegistrationModifiers(KeyModifiers.None)==0x4000 &&
            HotkeyPolicy.RegistrationModifiers(KeyModifiers.Ctrl)==0x4002 && HotkeyPolicy.RegistrationModifiers(KeyModifiers.Alt)==0x4001,"Win32 注册标志");

        if (registerHotkeys) CheckRegistration(defaults, Check);
        else Console.WriteLine("SKIP private desktop F1 registration (--no-global-hotkeys)");

        // 真钩子只挂在未切换的隔离桌面，整个过程不投递输入。
        CheckMouseOnly(Check);
        Console.WriteLine($"PASS restricted hotkeys assertions={count}, isolated mouse-only hook started and released");
        return count;
    }

    static void CheckRegistration(PaneSettings defaults, Action<bool,string> Check)
    {
        // 不切换输入桌面。新线程在创建任何窗口或消息队列前进入私有桌面。
        Exception? error=null;
        var thread=new Thread(() => {
            try {
                var original=GetThreadDesktop(GetCurrentThreadId());
                var desktop=CreateDesktopW("PaneHotkey"+Guid.NewGuid().ToString("N"),0,0,0,0x1ff,0);
                if (desktop==0) throw new Win32Exception();
                try {
                    if (!SetThreadDesktop(desktop)) throw new Win32Exception();
                    try {
                        Check(RegisterHotKey(0,1,0x4000,112),"隔离桌面注册 F1");
                        try {
                            var store=new SettingsStore(Path.Combine(Path.GetTempPath(),"restricted"),defaults);
                            var oldKey=new Hotkey(KeyModifiers.None,113);
                            var f1=new Hotkey(KeyModifiers.None,112);
                            bool bound=false;
                            int code=0;
                            void Apply(object? sender, EventArgs e) {
                                if (bound) Check(UnregisterHotKey(0,2),"释放原绑定");
                                var key=HotkeyPolicy.Effective(store.Current,"screenshot")!;
                                bound=RegisterHotKey(0,2,HotkeyPolicy.RegistrationModifiers(key.Modifiers),key.VirtualKey);
                                if (!bound) code=Marshal.GetLastWin32Error();
                            }
                            store.Changed+=Apply;
                            try {
                                store.Save(HotkeyPolicy.SetOverride(defaults,"screenshot",oldKey));
                                Check(bound,"原绑定已注册");
                                var rejected=store.ChangeHotkeyAsync("screenshot",f1,false,()=>Task.FromResult(bound)).GetAwaiter().GetResult();
                                Check(rejected==f1 && code==1409,"实际竞争返回候选");
                                Check(bound && HotkeyPolicy.Effective(store.Current,"screenshot")==oldKey,"原绑定已恢复注册");
                                store.Changed-=Apply;
                                store.Load();
                                Check(store.Current.LocalHotkeys["screenshot"]==oldKey,"磁盘已回滚");
                            } finally { store.Changed-=Apply; if (bound) Check(UnregisterHotKey(0,2),"注销回滚绑定"); }
                        } finally { Check(UnregisterHotKey(0,1),"注销 F1"); }
                        Check(RegisterHotKey(0,2,0x4000,112),"释放后重新注册");
                        Check(UnregisterHotKey(0,2),"注销第二个 F1");
                    } finally { if (!SetThreadDesktop(original)) throw new Win32Exception(); }
                } finally { if (!CloseDesktop(desktop)) throw new Win32Exception(); }
            } catch(Exception ex) { error=ex; }
        });
        thread.Start(); thread.Join();
        if (error!=null) throw new Exception("私有桌面注册测试失败",error);

    }

    static void CheckMouseOnly(Action<bool,string> Check)
    {
        var dir=Directory.CreateTempSubdirectory("PaneMouse-");
        var env=new Dictionary<string,string?>{["PANE_TEST_GESTURES"]="1",["PANE_VERIFY"]="1",
            ["PANE_DATA_DIR"]=dir.FullName,["PANE_INSTANCE"]=Guid.NewGuid().ToString("N")};
        var previous=env.Keys.ToDictionary(k=>k,Environment.GetEnvironmentVariable);
        try {
            foreach(var (name,v) in env)Environment.SetEnvironmentVariable(name,v);
            var service=new Pane.Gestures.GestureService(Pane.Gestures.GestureConfigStore.Defaults,false,dir.FullName);
            try {
                service.SetRecognitionEnabled(false);service.ConfigureSuperPanel(0,400,true,[]);
                service.ConfigureMouse(2,1,0,true);service.Start();
                service.Ready.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                service.SetPaused(true);service.FlushPolicyAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(service.HookActive&&!service.RecognitionEnabled&&service.RegisteredHotkeyCount==0,"仅鼠标短按保活，不注册暂停键");
                service.ConfigureMouse(0,2,0,false);
                Check(!service.MouseCurrent(1,0),"撤销后旧代立即失效");
            } finally { service.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Check(!service.HookActive&&service.Statistics().UnhookSucceeded==1,"退出释放真实隔离钩子");
        } finally {
            foreach(var (name,v) in previous)Environment.SetEnvironmentVariable(name,v);
            dir.Delete(true);
        }
    }
}
