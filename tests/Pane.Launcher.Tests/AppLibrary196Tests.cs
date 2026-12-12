using System.Text.Json;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Services.Launcher;
using Pane.Settings;

static partial class Program
{
    sealed class LibraryIndex(IndexedApp[] initial) : ILauncherIndex
    {
        internal IndexedApp[] Apps = initial;
        internal int Builds;
        public PersistedIndex? Load() => null;
        public Task<PersistedIndex> BuildAsync(FavoriteEntry[] favorites,CancellationToken token)
        {
            Interlocked.Increment(ref Builds);
            return new Index076(Apps).BuildAsync(favorites,token);
        }
    }

    static async Task AppLibrary196Tests()
    {
        int before = checks;
        string root = TestResults.NewDirectory("library-");
        Directory.CreateDirectory(root);
        var defaults = Defaults();
        var json = JsonSerializer.SerializeToNode(defaults,SettingsJson.Default.PaneSettings)!.AsObject();
        json.Remove("AppLibrary");
        json["Launcher"]!.AsObject().Remove("StartTarget");
        json["General"]!.AsObject().Remove("TrayItems");
        File.WriteAllText(Path.Combine(root,"settings.json"),json.ToJsonString());
        var store = new SettingsStore(root,defaults);
        store.Load();
        Check(store.Current.AppLibrary == new AppLibrarySettings() && store.Current.Launcher.StartTarget == StartTarget.Launcher &&
            HotkeyPolicy.Effective(store.Current,"app-library")==AppLibrarySettings.DefaultHotkey && store.Current.AppLibrary.AutoFolders, "旧设置继承应用库和开始键默认值");
        Check(store.Current.General.TrayItems == null && PaneFeatureIds.Default.SequenceEqual(
            new[]{"launcher","app-library","clipboard","memo","screenshot","delay-screenshot","record","timer","rename","pause"}), "默认托盘顺序");
        store.Update(s=>s with { General=s.General with { TrayItems=["memo","unknown","memo","launcher"] } });
        store.Load();
        Check(store.Current.General.TrayItems!.SequenceEqual(["memo","launcher"]), "去掉未知和重复的托盘项");

        foreach (var id in HotkeyPolicy.Actions.Concat(["folder-jump","folder-menu"]))
        {
            if (HotkeyPolicy.IsAction(id)) store.Update(s=>HotkeyPolicy.SetOverride(s,id,new(KeyModifiers.None,115)));
            store.ClearHotkey(id);
            store.Load();
            Check(HotkeyPolicy.BaseKey(store.Current,id)==Hotkey.Unset && HotkeyPolicy.Effective(store.Current,id)==null &&
                !store.Current.LocalHotkeys.ContainsKey(id) && !HotkeyPolicy.Owners(store.Current,null,Hotkey.Unset).Any(),"清除及重读 "+id);
            store.RestoreDefaultHotkey(id);
            store.Load();
            Check(HotkeyPolicy.BaseKey(store.Current,id)==HotkeyPolicy.BaseKey(defaults,id),"恢复默认 "+id);
        }
        Check(store.Current.AppLibrary.Hotkey==null && store.Current.FolderJump.JumpHotkey==null &&
            store.Current.Screenshot.Hotkey==null, "可空字段恢复为 null");
        var registered = new List<string>();
        ShellHotkeyBindings.Rebind([], _=>{}, (_,id,_)=>registered.Add(id),Hotkey.Unset,Hotkey.Unset,true,false,library:Hotkey.Unset);
        Check(registered.Count==0,"明确清除的动作不注册");
        var doubleTap = new Hotkey(KeyModifiers.None,0xA1){ DoubleTap=true };
        Check(HotkeyPolicy.Effective(HotkeyPolicy.SetBase(store.Current,"app-library",doubleTap),"app-library")==doubleTap,
            "应用库允许双敲修饰键");
        Check(WindowsAppCatalog.StartFolder(@"D:\公共\Office\工具\A.lnk",[@"D:\用户",@"D:\公共"])=="Office" &&
            WindowsAppCatalog.StartFolder(@"D:\用户\A.lnk",[@"D:\用户"])==null &&
            WindowsAppCatalog.StartFolder(@"D:\用户2\Office\A.lnk",[@"D:\用户"])==null,"开始菜单相对首级目录");

        var table = new PinyinTable();
        IndexedApp App(string id,string? group) => new("app:"+id,table.Create(id=="A"?"微信":id),id,false,null){StartMenuFolder=group};
        var backend = new LibraryIndex([App("A","Tools"),App("B","tools"),App("C",null),App("D","Single")]);
        var executor = new FakeExecutor();
        using var search = new LauncherSearch(store,backend,new FakeFiles(),executor);
        await search.Indexing;
        using var service = new AppLibraryService(store,search.AppIndex,search.LibraryCommands,() => true);
        IAppLibrary lib=service;
        lib.Refresh();
        Check(backend.Builds==1 && lib.Current.Ready, "两个入口共享一次构建");
        var group=lib.Current.Folders.Single(f=>f.Auto);
        Check(group.Items.ToHashSet().SetEquals(["app:A","app:B"]) && lib.Current.Order.Contains("app:D"),"首级同名合并，单项不建夹");
        string pane=AppLibraryIds.PaneFolder;
        Check(lib.Current.Folders.Single(f=>f.Id==pane).Items.Contains("command:app-library"),"Pane 文件夹收录应用库命令");
        Check(lib.Current.Apps.Single(a=>a.Item.Id=="app:A") is { Letter:'W',SortKey:"weishen" } && lib.Search("wx").Any(a=>a.Item.Id=="app:A") && table.Create("Open Tool").SortKey()=="open tool","拼音排序与首字母搜索");
        store.Update(s=>s with { Launcher=s.Launcher with { AppAliases=[new("app:A","微信",["chat"])],
            PinnedApps=["rename","app:B","command:missing","command:app-library","app:A"] } });
        Check(lib.Search("chat").Single().Item.Id=="app:A","搜索复用别名");
        lib.SetHidden("app:A",true);
        Check(lib.Search("chat").Count==0 && lib.Current.Apps.Any(a=>a.Item.Id=="app:A"),"隐藏仍留在全集");
        async Task<string[]> Pins() => (await search.SearchAsync("",default)).Items.Where(i=>i.Group==LauncherGroups.Pinned).Select(i=>i.Id).ToArray();
        Check((await Pins()).SequenceEqual(["rename","app:B","command:app-library","app:A"]), "命令与应用按固定顺序混排");
        store.Update(s=>s with {Modules=new(){["app-library"]=false}});
        Check(!(await Pins()).Contains("command:app-library") && store.Current.Launcher.PinnedApps.Contains("command:app-library"),"关闭能力保留固定记录");
        AppHotkey command=new("command:app-library","库",new(KeyModifiers.Alt,65));
        var binder = new AppHotkeyBindings();
        binder.Bind([command],true,search.HasHotkeyItem,(_,_)=>true);
        Check(binder.State(command.AppId)==AppHotkeyState.AppMissing,"能力关闭时命令快捷键不可用");
        store.Update(s=>s with { Modules=new(){["app-library"]=true}, Launcher=s.Launcher with {AppHotkeys=[command]} });
        binder.Bind([command],true,search.HasHotkeyItem,(_,_)=>true);
        Check(binder.State(command.AppId)==AppHotkeyState.Active,"能力启用后可重新绑定");
        await search.ExecuteAsync(search.FindCommand(command.AppId)!,default);
        Check(executor.Calls.Contains("command:app-library"),"应用库命令走宿主执行器");

        async Task Install(params IndexedApp[] apps)
        {
            backend.Apps=apps;
            search.RebuildStorageCache();
            await search.Indexing;
        }
        await Install([.. backend.Apps,App("E","Tools")]);
        Check(lib.Current.Folders.Single(f=>f.Id==group.Id).Items.Contains("app:E"),"新增应用进入未编辑的自动夹");
        lib.RenameFolder(group.Id,"工作");
        await Install([.. backend.Apps,App("F","Tools")]);
        Check(lib.Current.Order.Contains("app:F") && !lib.Current.Folders.Single(f=>f.Id==group.Id).Auto,"改名后停止自动收纳");
        lib.MoveOut("app:E");
        lib.MoveOut("app:B");
        Check(lib.Current.Folders.All(f=>f.Id!=group.Id) && lib.Current.Order.Contains("app:A"),"剩一个成员时自动解散");
        string created=lib.CreateFolder("自建",["app:C","app:E"]);
        lib.MoveToFolder("app:F",created,0);
        lib.Move("app:C",0);
        Check(lib.Current.Folders.Single(f=>f.Id==created).Items.SequenceEqual(["app:C","app:F","app:E"]),"创建、移入和夹内排序");
        lib.Move(created,0);
        lib.Dissolve(created);
        Check(lib.Current.Order.Take(3).SequenceEqual(["app:C","app:F","app:E"]),"解散后在原位置展开");
        lib.Dissolve(pane);
        foreach(var id in lib.Current.Folders.Single(f=>f.Id==pane).Items.Skip(1).ToArray())lib.MoveOut(id);
        Check(lib.Current.Folders.Single(f=>f.Id==pane).Items.Count==1,"Pane 文件夹不能解散，剩一项继续保留");
        lib.ResetLayout();
        var reset=lib.Current.Folders.Single(f=>f.Auto);
        Check(lib.Current.Hidden.Count==0 && reset.Name.Equals("Tools",StringComparison.OrdinalIgnoreCase),"重置恢复自动布局并清空隐藏");
        lib.Dissolve(reset.Id);
        await Install([.. backend.Apps,App("G","Tools")]);
        Check(!lib.Current.Folders.Any(f=>f.Auto) && lib.Current.Order.Last()=="app:G","解散自动夹后同名夹不再重建");
        store.Update(s=>s with {AppLibrary=s.AppLibrary with {AutoFolders=false}});
        await Install([.. backend.Apps,App("H","Single")]);
        Check(!lib.Current.Folders.Any(f=>f.Auto),"关闭自动建夹保留顶层");
        lib.SetHidden("app:C",true);
        await Install(backend.Apps.Where(a=>a.Id!="app:C").ToArray());
        Check(!lib.Current.Order.Contains("app:C") && !lib.Current.Hidden.Contains("app:C"),"卸载后从快照消失");
        for(int i=0;i<100 && store.Current.AppLibrary.Layout?.Hidden.Contains("app:C")!=true;i++)await Task.Delay(25);
        var saved=store.Current.AppLibrary.Layout!;
        Check(saved.Order.Contains("app:C") && saved.Hidden.Contains("app:C"),"防抖落盘保留另一台电脑的顺序和隐藏 Id");
        store.Load();
        Check(store.Current.Launcher.AppHotkeys.Single().AppId==command.AppId && store.Current.AppLibrary.Layout!.Dissolved.Contains(reset.Name),
            "命令绑定和已解散的自动夹跨重启保留");
        Console.WriteLine($"PASS 196 assertions={checks-before}; realHotkeys=0");
    }
}
