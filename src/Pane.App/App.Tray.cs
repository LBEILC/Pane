using Pane.Localization;
// 托盘菜单（设计负责人，2026-10-30）：右键托盘图标弹出玻璃小菜单，替代 Windows 原生菜单。原型 prototype/tray.html。
// 托盘线程在右键那一刻取鼠标位置，连同命令「tray-menu x,y」交过来；菜单第一次用到时才建，之后复用。
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views;
using Pane.Views.Controls;
namespace Pane;
public sealed partial class App
{
    TrayMenuView? trayView;
    GlassPanel? trayPanel;
    void ShowTrayMenu(string point)
    {
        var parts=point.Split(',');
        if(parts.Length!=2||!int.TryParse(parts[0],out var x)||!int.TryParse(parts[1],out var y))return;
        if(trayPanel==null)
        {
            trayView=new TrayMenuView();trayView.Invoked+=(_,id)=>TrayInvoked(id);
            trayView.PinGroupToggled+=(_,g)=>{TogglePinGroup(g);trayView.Apply(TrayState());};   /* 贴图分组显隐（PANE-28）：菜单不收起 */
            trayPanel=new GlassPanel(Strings.Tray_Title,trayView,trayView,Glass){Placement=PanelPlacement.Tray};
            WatchFrames(trayPanel);trayPanel.Prepare();panels.Add("tray",trayPanel);
        }
        trayView!.Apply(TrayState());
        foreach(var other in panels.Values)if(other!=trayPanel&&!KeepPinned(other))other.Hide();
        current=trayPanel;
        trayPanel.Show(true,x,y,!demo);
    }
    TrayMenuState TrayState()
    {
        var u=Updates;
        var pause=gestureService!=null?GestureConfig.Settings.PauseHotkey:null;
        var s=Store.Current;
        var selected=s.General.TrayItems ?? Settings.PaneFeatureIds.Default;
        IReadOnlyList<string> Keys(string id)
        {
            if (id=="pause") return pause is {} k ? HotkeyBox.Names(new Settings.Hotkey((Settings.KeyModifiers)(int)k.Modifiers,k.VirtualKey)).ToArray() : [];
            if (id=="clipboard" && Settings.HotkeyPolicy.Effective(s,id)==null) return [];
            if (id=="clipboard" && shell?.OriginalClipboardHotkeySuppressed==true) return ["Win","V"];
            if (id=="launcher" && s.Launcher.StartKey && s.Launcher.StartOnly && shell?.KeyboardHookActive==true &&
                !(s.Launcher.StartTarget==Settings.StartTarget.AppLibrary && Modules.IsActive(ModuleIds.AppLibrary))) return [];
            if (id=="memo") id="memo-open";   /* 198：托盘「打开备忘录」只打开，显示「打开备忘录」热键 */
            if (id is "rename" or "timer")
            {
                id=id=="timer" ? "power:panel" : "rename";
                if(AppHotkeys?.State(id)!=AppHotkeyState.Active)return [];
            }
            ScreenshotHotkey? shot=id switch { "screenshot"=>ScreenshotHotkey.Capture, "delay-screenshot"=>ScreenshotHotkey.Delay,
                "record"=>ScreenshotHotkey.Record, _=>null };
            if(shot is {} which && Screenshot?.ProblemOf(which)!=null)return [];
            if(shell?.Conflicts.Any(c=>c.Target==id)==true)return [];
            return Settings.HotkeyPolicy.Effective(s,id) is {} key ? HotkeyBox.Names(key).ToArray() : [];
        }
        bool Available(string id) => id switch {
            "screenshot" or "delay-screenshot" => Screenshot!=null,
            "record" => Screenshot!=null && CanRecord,
            "timer" => Modules.IsActive(ModuleIds.PowerTimer) && PowerTimer!=null,
            "pause" => Modules.IsActive(ModuleIds.Gestures),
            _ => Modules.IsActive(id)
        };
        return new TrayMenuState(
            u is {State:UpdateState.Ready,Latest:{} r}?r.Version:null,
            Keys("launcher"),
            Keys("clipboard"),
            Modules.IsActive(ModuleIds.Gestures),gestureService?.IsPaused??false,
            pause is {} k?HotkeyBox.Names(new Settings.Hotkey((Settings.KeyModifiers)(int)k.Modifiers,k.VirtualKey)).ToList():[],
            Modules.IsActive(ModuleIds.Clipboard),Modules.IsActive(ModuleIds.Launcher),
            Modules.IsActive(ModuleIds.Rename)&&selected.Contains("rename"),   /* 055：按能力列菜单项 */
            Modules.IsActive(ModuleIds.PowerTimer)&&PowerTimer!=null,
            PowerTimer?.Current is {} timer?string.Format(Strings.Tray_TimerStatus,(object?)PowerTimerText.State(timer),(object?)PowerTimerText.Span(timer.At-DateTimeOffset.Now)):null,   /* 058 */
            Screenshot!=null?Keys("screenshot"):null,   /* 截图（165） */
            Screenshot!=null?(Settings.HotkeyPolicy.Effective(Store.Current,"delay-screenshot") is {} delay?HotkeyBox.Names(delay).ToList():[]):null,   /* 延时截图（PANE-26） */
            Screenshot!=null?new TrayPins(PinCount,PinsHidden,PinGroups,AnyPinPassThrough,CanRestorePins,CanManagePins):null,   /* 贴图段（PANE-28） */
            Screenshot!=null&&CanRecord?(Settings.HotkeyPolicy.Effective(Store.Current,"record") is {} record?HotkeyBox.Names(record).ToList():[]):null,   /* 录屏（PANE-29） */
            RecordingTimeText, selected.Where(Available).Select(id=>new TrayItem(id,Keys(id))).ToArray());
    }
    void TrayInvoked(string id)
    {
        switch(id)
        {
            case "update":Updates?.InstallAndRestart();break;
            case "launcher":Command("show-launcher");break;
            case "app-library":Command("show-app-library");break;
            case "memo":Command("show-memo");break;   /* 198：只打开、不新建，也不因窗口在前台而收起 */
            case "screenshot":Screenshot?.Request(ScreenshotSource.Tray);break;
            case "delay-screenshot":RequestDelay(ScreenshotSource.Tray);break;   /* PANE-26；任务 194 起以延时模式打开截图层 */
            case "record":RequestRecord(ScreenshotSource.Tray);break;   /* PANE-29 */
            case "stop-recording":StopRecording();break;
            case "pins-toggle":TogglePins();break;   /* PANE-28 */
            case "pins-through":ReleasePassThrough();break;
            case "pins-restore":RestorePins();break;
            case "pins-close":CloseAllPins();break;
            case "clipboard":Command("show-clipboard");break;
            case "rename":ShowRename([],0);break;
            case "timer":ShowTimer();break;   /* 058 */
            case "timer-cancel":PowerTimer?.Cancel();break;   /* 055：启动器和超级面板都停用时的入口，空窗口里拖文件进来 */
            case "settings":Command("show-settings");break;
            case "pause":Command("pause-gestures");break;
            case "exit":Command("exit");break;
        }
    }
}
