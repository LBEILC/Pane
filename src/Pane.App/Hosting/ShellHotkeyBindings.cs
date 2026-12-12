using Pane.Settings;
namespace Pane.Hosting;

internal static class ShellHotkeyBindings
{
    internal const uint NoRepeat=HotkeyPolicy.NoRepeat;
    internal static string? Command(nuint id)=>id switch{1=>"hotkey-launcher",2 or 3=>"hotkey-clipboard",4=>"hotkey-words",0xbffd=>"hotkey-memo-open",0xbffe=>"hotkey-app-library",0xbfff=>"hotkey-memo",_=>null};
    // Shown 表示动画的目标状态；收起过程中再次按下应重新显示。
    internal static bool ShouldHide(bool shown,bool foreground)=>shown&&foreground;
    internal static (uint Launcher,uint Clipboard) DoubleTapKeys(Hotkey launcher,Hotkey clipboard,bool enabled,bool suspended,bool launcherEnabled=true)
    {
        if(suspended)return (0,0);
        uint a=launcherEnabled&&launcher.IsValidDoubleTap?launcher.VirtualKey:0u;
        uint b=enabled&&clipboard.IsValidDoubleTap?clipboard.VirtualKey:0u;
        return (a,b==a?0:b);
    }
    // 代替开始菜单（2026-11-28）：1 = 单按 Win，2 = 开始按钮；录热键时暂停，启动器停用时不挂
    internal static int StartKeyFlags(bool on,bool suspended,bool launcherEnabled)=>on&&!suspended&&launcherEnabled?3:0;
    // 只用开始键时，键盘钩子挂上后才停用原热键。
    internal static bool LauncherHotkeyOn(bool launcherEnabled,bool startKey,bool startOnly,bool startKeyActive=true)
        =>launcherEnabled&&!(startKey&&startOnly&&startKeyActive);
    internal static bool KeepClipboardHotkey(bool enabled,bool suspended,bool keepHotkeyWithWinV,bool winVRegistered)
        =>enabled&&!suspended&&(keepHotkeyWithWinV||!winVRegistered);
    internal static int ChordError(PaneSettings? settings,IReadOnlySet<Hotkey> registered,Hotkey key)
    {
        if (HotkeyPolicy.IsMouse(key) || !HotkeyPolicy.Allows(key,HotkeyUse.GlobalRestricted)) return 87;
        return registered.Contains(key) || settings != null && HotkeyPolicy.DuplicateLocalKey(settings,key) ? 1409 : 0;
    }
    internal static Hotkey ParseOverride(string text)
    {
        if(text.StartsWith("2x",StringComparison.OrdinalIgnoreCase)){
            ushort vk=text[2..].ToLowerInvariant() switch{"lshift"=>0xA0,"rshift"=>0xA1,"lctrl"=>0xA2,"rctrl"=>0xA3,"lalt"=>0xA4,"ralt"=>0xA5,_=>throw new FormatException("开发热键格式无效")}; // 不翻译：异常
            return new(KeyModifiers.None,vk){DoubleTap=true};
        }
        var keys=text.Split('+');KeyModifiers mods=0;foreach(var k in keys[..^1])mods|=Enum.Parse<KeyModifiers>(k,true);
        string last=keys[^1];ushort key=last.Equals("Space",StringComparison.OrdinalIgnoreCase)?(ushort)32:last.Length==1?(ushort)char.ToUpperInvariant(last[0]):last.StartsWith("F",StringComparison.OrdinalIgnoreCase)&&int.TryParse(last.AsSpan(1),out int f)&&f is >=1 and <=24?(ushort)(0x6F+f):throw new FormatException("开发热键格式无效"); // 不翻译：异常
        var chord=new Hotkey(mods,key);
        if (!HotkeyPolicy.Allows(chord,HotkeyUse.GlobalRestricted)) throw new FormatException("开发热键格式无效"); // 不翻译：异常
        return chord;
    }
    internal static bool Rebind(List<int> registered,Action<int> unregister,Action<int,string,Hotkey> register,
        Hotkey launcher,Hotkey clipboard,bool enabled,bool suspended,bool launcherEnabled=true,
        bool keepHotkeyWithWinV=true,Func<bool>? registerWinV=null,Hotkey? words=null,bool wordsEnabled=false,Hotkey? memo=null,
        Func<bool,bool>? launcherFallback=null,Hotkey? library=null,Hotkey? memoOpen=null)
    {
        foreach(int id in registered)unregister(id);
        registered.Clear();
        bool active=registerWinV?.Invoke()??false;
        if(suspended)return active;
        if(launcherFallback!=null)launcherEnabled=launcherFallback(active);
        if(launcherEnabled&&!launcher.IsUnset&&!launcher.IsValidDoubleTap)register(1,"launcher",launcher);
        if(KeepClipboardHotkey(enabled,suspended,keepHotkeyWithWinV,active)&&!clipboard.IsUnset&&!clipboard.IsValidDoubleTap
            &&!(active&&clipboard==new Hotkey(KeyModifiers.Win,86)))register(2,"clipboard",clipboard);
        if(wordsEnabled&&words is {} key&&!key.IsValidDoubleTap)register(4,"words",key);
        if(memo != null && !memo.IsValidDoubleTap)register(0xbfff,"memo",memo);
        if(library is { IsValidDoubleTap: false, IsUnset: false })register(0xbffe,"app-library",library);
        if(memoOpen is { IsValidDoubleTap: false, IsUnset: false })register(0xbffd,"memo-open",memoOpen);
        return active;
    }
}
