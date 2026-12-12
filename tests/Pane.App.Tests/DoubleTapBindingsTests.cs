using System.Text.Json;
using Pane.Hosting;
using Pane.Settings;
static class DoubleTapBindingsTests
{
    internal static int Run()
    {
        int checks=0;void Check(bool ok,string name){checks++;if(!ok)throw new Exception(name);}
        var chord=new Hotkey(KeyModifiers.Alt,32);
        var left=new Hotkey(KeyModifiers.None,0xA2){DoubleTap=true};
        var right=new Hotkey(KeyModifiers.None,0xA3){DoubleTap=true};
        foreach(var (text,key) in new[]{("2xLShift",0xA0),("2xRShift",0xA1),("2xLCtrl",0xA2),("2xRCtrl",0xA3),("2xLAlt",0xA4),("2xRAlt",0xA5)})
            Check(ShellHotkeyBindings.ParseOverride(text)==new Hotkey(KeyModifiers.None,(ushort)key){DoubleTap=true},"six override names");
        Check(ShellHotkeyBindings.ParseOverride("Ctrl+Alt+Space")==new Hotkey(KeyModifiers.Ctrl|KeyModifiers.Alt,32),"chord override preserved");
        Check(ShellHotkeyBindings.DoubleTapKeys(chord,chord,true,false)==(0u,0u),"no double tap");
        Check(ShellHotkeyBindings.DoubleTapKeys(left,right,true,false)==(0xA2u,0xA3u),"two distinct keys");
        Check(ShellHotkeyBindings.DoubleTapKeys(left,left,true,false)==(0xA2u,0u),"duplicate launcher wins");
        Check(ShellHotkeyBindings.DoubleTapKeys(chord,right,false,false)==(0u,0u),"disabled clipboard");
        Check(ShellHotkeyBindings.DoubleTapKeys(left,right,true,true)==(0u,0u),"recording suspension");
        foreach(var invalid in new[]{left with{Modifiers=KeyModifiers.Ctrl},left with{VirtualKey=65}}){
            Check(!invalid.IsValidDoubleTap&&ShellHotkeyBindings.DoubleTapKeys(invalid,chord,true,false)==(0u,0u),"invalid double tap no hook");
            List<int> registered=[1,2,3],removed=[],requested=[];
            ShellHotkeyBindings.Rebind(registered,removed.Add,(id,_,_)=>requested.Add(id),invalid,right,true,false);
            Check(removed.SequenceEqual([1,2,3])&&requested.SequenceEqual([1]),"invalid dispatched to conflict path; valid double tap not registered");
        }
        Check(ShellHotkeyBindings.Command(1)=="hotkey-launcher"&&ShellHotkeyBindings.Command(2)=="hotkey-clipboard"&&ShellHotkeyBindings.Command(3)=="hotkey-clipboard","commands preserved");
        Check(ShellHotkeyBindings.Command(4)=="hotkey-words","words command");
        // 代替开始菜单（2026-11-28）：开着才挂，录热键时、启动器停用时都不挂；两项（单按 Win、开始按钮）总是一起
        foreach(bool on in new[]{false,true})foreach(bool suspended in new[]{false,true})foreach(bool launcherOn in new[]{false,true})
            Check(ShellHotkeyBindings.StartKeyFlags(on,suspended,launcherOn)==(on&&!suspended&&launcherOn?3:0),"start key flags");
        var jsonType=SettingsJson.Default.LauncherSettings;
        var legacy=JsonSerializer.Deserialize("""{"Hotkey":{"Modifiers":"Alt","VirtualKey":32}}""",jsonType)!;
        Check(!legacy.StartKey&&!legacy.StartOnly,"old settings default both options to off");
        foreach(bool start in new[]{false,true})foreach(bool only in new[]{false,true})
        {
            var configured=legacy with { StartKey=start, StartOnly=only };
            var loaded=JsonSerializer.Deserialize(JsonSerializer.Serialize(configured,jsonType),jsonType)!;
            Check(loaded.StartKey==start&&loaded.StartOnly==only,"start settings round trip");
            foreach(bool launcherOn in new[]{false,true})
                Check(ShellHotkeyBindings.LauncherHotkeyOn(launcherOn,start,only)==(launcherOn&&!(start&&only)),"start only gates launcher hotkey");
        }
        {
            List<int> registered=[],removed=[],requested=[];
            ShellHotkeyBindings.Rebind(registered,removed.Add,(id,_,_)=>requested.Add(id),chord,chord,false,false,ShellHotkeyBindings.LauncherHotkeyOn(true,true,true));
            Check(!requested.Contains(1),"start only leaves launcher chord unregistered");
            Check(ShellHotkeyBindings.DoubleTapKeys(left,chord,false,false,ShellHotkeyBindings.LauncherHotkeyOn(true,true,true)).Launcher==0,"start only leaves launcher double tap unhooked");
            bool fallback=ShellHotkeyBindings.LauncherHotkeyOn(true,true,true,startKeyActive:false);
            Check(fallback,"failed start hook restores launcher hotkey");
            ShellHotkeyBindings.Rebind(registered,removed.Add,(id,_,_)=>requested.Add(id),chord,chord,false,false,false,launcherFallback:_=>fallback);
            Check(requested.SequenceEqual([1]),"failed start hook registers launcher chord as id 1");
        }
        foreach(bool enabled in new[]{false,true})foreach(bool suspended in new[]{false,true})foreach(var key in new Hotkey?[]{null,chord,left})
        {
            List<int> registered=[4],removed=[],requested=[];
            ShellHotkeyBindings.Rebind(registered,removed.Add,(id,_,_)=>requested.Add(id),chord,chord,false,suspended,false,words:key,wordsEnabled:enabled);
            Check(removed.SequenceEqual([4])&&requested.Contains(4)==(enabled&&!suspended&&key==chord),"words registration lifetime");
        }
        var oldMemo=JsonSerializer.Deserialize("""{"Hotkey":{"Modifiers":"Alt","VirtualKey":32}}""",SettingsJson.Default.MemoSettings)!;
        Check(oldMemo.Hotkey==chord && oldMemo.OpenHotkey==null,"旧备忘录热键只用于新建");
        var other = new Hotkey(KeyModifiers.Ctrl,77);
        foreach (var (create,open) in new (Hotkey?,Hotkey?)[]{(oldMemo.Hotkey,null),(null,other),(chord,other),(chord,chord),(left,right)})
        {
            HashSet<Hotkey> accepted=[];
            var results=new Dictionary<string,(string? Command,int Error)>();
            ShellHotkeyBindings.Rebind([], _=>{}, (id,name,key)=>{
                int error=ShellHotkeyBindings.ChordError(null,accepted,key);
                if(error==0)accepted.Add(key);
                results.Add(name,(ShellHotkeyBindings.Command((nuint)id),error));
            },chord,chord,false,false,false,memo:create,memoOpen:open);
            Check(results.ContainsKey("memo")==(create?.IsValidDoubleTap==false) &&
                results.ContainsKey("memo-open")==(open?.IsValidDoubleTap==false),"两个组合键独立注册，双敲交给钩子");
            if(results.TryGetValue("memo",out var first))Check(first==("hotkey-memo",0),"新建命令");
            if(results.TryGetValue("memo-open",out var second))Check(second==("hotkey-memo-open",open==create?1409:0),"打开命令和重复注册错误");
        }
        return checks;
    }
}
