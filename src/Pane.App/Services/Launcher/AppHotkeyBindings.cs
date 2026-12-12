using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Launcher;

internal sealed class AppHotkeyBindings : IAppHotkeys
{
    Dictionary<string,AppHotkeyState> states = [];
    readonly Dictionary<int,string> commands = [];
    public event EventHandler? Changed;
    internal Func<string,AppHotkeyState?>? MouseState {get;set;}
    public AppHotkeyState State(string appId) => MouseState?.Invoke(appId) ??
        Volatile.Read(ref states).GetValueOrDefault(appId,AppHotkeyState.Off);
    internal string? AppFor(int id) => commands.GetValueOrDefault(id);

    // 由宿主线程在旧注册释放、内置组合键注册完毕后调用。
    internal void Bind(AppHotkey[] entries,bool enabled,Func<string,bool> exists,Func<int,Hotkey,bool> register, LocalHotkeyOverrides? overrides=null)
    {
        commands.Clear();
        Dictionary<string,AppHotkeyState> next = [];
        int id=5;
        foreach(var entry in entries){
            if(entry?.AppId is not {Length:>0} app || next.ContainsKey(app))continue;
            var key=entry.Hotkey;
            var candidate=overrides?.GetValueOrDefault(app);
            bool local=HotkeyPolicy.IsBindingId(app) && !HotkeyPolicy.Actions.Contains(app) && HotkeyPolicy.IsLocal(candidate);
            if(local)key=candidate!;
            // 普通字段只接受组合键，本机覆盖才可使用功能键或鼠标键。
            var state=AppHotkeyState.Off;
            if(enabled && HotkeyPolicy.Allows(key,local ? HotkeyUse.GlobalRestricted : HotkeyUse.GlobalKeyboard)){
                if(!exists(app))state=AppHotkeyState.AppMissing;
                else if(HotkeyPolicy.IsMouse(key))state=AppHotkeyState.Active; // 实际鼠标归属由共用钩子确定
                else if(id<0xbffd && register(id,key)){
                    commands.Add(id,app);
                    state=AppHotkeyState.Active;
                }else state=AppHotkeyState.Occupied;
                id++;
            }
            next.Add(app,state);
        }
        var previous=Interlocked.Exchange(ref states,next);
        if(previous.Count!=next.Count || next.Any(p=>!previous.TryGetValue(p.Key,out var old)||old!=p.Value))
            Changed?.Invoke(this,EventArgs.Empty);
    }
}
