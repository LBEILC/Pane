using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Services.Modules;
using Pane.Views;
namespace Pane;

public sealed partial class App
{
    public IOpenTargets OpenTargets { get; private set; } = null!;
    public IAppHotkeys? AppHotkeys => shell?.AppBindings;
    async void PressAppHotkey(string id)
    {
        try {
            if (screenshot?.OverlayActive!=true && AppHotkeys?.State(id)==AppHotkeyState.Active && launcherSearch is {} search)
            {
                if (search.FindHotkeyApp(id) is {} app) await search.PressHotkeyAsync(app);
                else if (search.FindCommand(id) is {} item) await OpenLibraryItem(item);
            }
        } catch(Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
    }
    void AppIndexChanged(object? sender,EventArgs args) => queue.TryEnqueue(()=>{
        if(ReferenceEquals(sender,launcherSearch)&&Store.Current.Launcher.AppHotkeys.Length>0){shell?.Apply(ModuleShellSettings());RefreshMouse();}
    });
    public IModuleCatalog Modules { get; private set; } = null!;
    readonly ClipboardBridge clipboardBridge = new();
    bool gestureModule, superModule;
    readonly List<(string Id,WeakReference View,WeakReference Host)> retiredModules=[];
    LauncherView? launcherView;
    public string? LastModuleCommandResult { get; private set; }
    string ModuleDiagnostics()
    {
        int folder = (folderJump as Pane.Services.FolderJumpService)?.DiagnosticBits ?? 0;
        var lines = Modules.Modules.Select(m => { var s = Modules.StateOf(m.Id); return $"module.{m.Id}={s.Status};enabled={s.Enabled};problem={s.Problem}"; });
        return string.Join("\n", lines) + $"\nretiredViews={retiredModules.Count(x=>x.View.IsAlive)};retiredHosts={retiredModules.Count(x=>x.Host.IsAlive)};mousehook={(gestureService?.HookActive==true?1:0)};keyhook={(shell?.KeyboardHookActive==true?1:0)};folderhook={folder & 3};foldertimer={(folder & 4)!=0};folderkeys={folder >> 3};recognition={gestureService?.RecognitionEnabled==true};hotkeys={shell?.RegisteredCount??0};pause={gestureService?.RegisteredHotkeyCount??0};gestureHotkeys={gestureService?.DiagnosticHotkeys};clipboard={clipboardSource?.Registered==true};panels={string.Join(',',panels.Keys)};overlay={gestures!=null};secondary={string.Join(',',secondaries.Keys)};translator={Translator != null};pinTranslation={string.Join(',',pinTargets.OfType<Views.Screenshot.ScreenshotPinView>().Select(p=>p.TranslateState))};powerTimer={PowerTimer != null};powerTimers={(PowerTimer as Pane.Services.PowerTimerService)?.ArmedTimers ?? 0};powerListeners={shell?.PowerTimeListeners ?? 0};powerWakeups={(PowerTimer as Pane.Services.PowerTimerService)?.Wakeups ?? 0};index={launcherSearch?.ProcessIndex?.Outcome??"none"}\n" + (shell==null?"":string.Join("\n",shell.Diagnostics));
    }
    bool moduleControlBusy;
    bool ModuleControls()
    {
        if(moduleControlBusy)return true;
        if(Take("module-status",out _)){File.WriteAllText(output+".module-status-result",ModuleDiagnostics());return true;}
        if(Take("module-open",out var owner))
        {
            if(owner.Trim()==ModuleIds.Ai)ShowChat(null,null);
            else if(owner.Trim()==ModuleIds.Translation)ShowTranslate(null);
            else if(owner.Trim()==ModuleIds.Rename)ShowRename([],0);
            else if(owner.Trim()==ModuleIds.Launcher)ShowFiles("Pane055-no-match-"+Guid.NewGuid().ToString("N"),null);
            File.WriteAllText(output+".module-open-result",ModuleDiagnostics());return true;
        }
        if(Take("module-command",out var command)){Command(command.Trim());File.WriteAllText(output+".module-command-result",LastModuleCommandResult??"none");return true;}
        if(!Take("module-set",out var value))return false;
        _=ApplyModuleControl(value);return true;
    }
    async Task ApplyModuleControl(string value)
    {
        moduleControlBusy=true;
        try
        {
            var parts=value.Trim().Split('=');
            await Modules.ApplyAsync(Modules.Preview(parts[0],parts[1]=="1"),cancellation.Token);
            // 外壳热键在独立消息线程完成重绑。
            await Task.Delay(100,cancellation.Token);
            File.WriteAllText(output+".module-set-result",ModuleDiagnostics());
        }
        catch(Exception e){File.WriteAllText(output+".module-set-result","error="+e);}
        finally{moduleControlBusy=false;}
    }
    Task OnUi(Func<Task> work)
    {
        async Task Run(){await work();if(shell!=null)await shell.FlushAsync();}
        if (queue.HasThreadAccess) return Run();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(async () => { try { await Run(); done.SetResult(); } catch (Exception e) { done.SetException(e); } }))
            done.SetException(new InvalidOperationException("界面线程已退出")); // 不翻译：内部异常
        return done.Task;
    }
    async Task StartModules()
    {
        OpenTargets = demo ? new DesignData.OpenTargetsSample() : new Services.Launcher.OpenTargetService(
            new Services.Launcher.WindowsLauncherExecutor(c => queue.TryEnqueue(() => Command(c))));
        ClipboardHistory = clipboardBridge;
        secondaryActions = demo ? new Pane.DesignData.SelectionActionsSample() : new Pane.Services.SelectionActions();
        FileSelection = demo ? new Pane.DesignData.RenameSample() : new Pane.Services.FileSelection();
        selectionReader = new Pane.Services.SelectionReader(new Pane.Services.WindowsSelectionPlatform(),
            () => Store.Current.SuperPanel.ClipboardFallback, files: FileSelection as Pane.Services.FileSelection,
            readDialog: window => Store.Current.FolderJump.Enabled
                ? Pane.Services.DialogSearchService.ReadDialog(window, Store.Current.FolderJump.FilterByType) : null);
        // 新能力只需新增一个类，在此登记；显示顺序由这个列表决定。
        if (!demo) Views.SettingsView.FreeSync = residentSync = new Services.Cloud.SyncService(Store);
        cloudModule = new(() => demo ? new DesignData.CloudSample() : new Services.Cloud.AccountService(Store.DirectoryPath, Settings.SettingsStore.CurrentVersion()), Store, cloud => aiService?.SetCloud(cloud), residentSync);
        var host = new ModuleHost([new LauncherModule(this), new AppLibraryModule(this), new ClipboardModule(this), new GesturesModule(this),
            new SuperModule(this), new AiModule(this), new TranslationModule(this), new FolderJumpModule(this), new RenameModule(this), new PowerTimerModule(this), new ScreenshotModule(this), new WordsModule(this), new JsonModule(this), new MemoModule(this), cloudModule, new AgentModule(this)], Store,
            // 读 WinV：正式实例就是 WinVService；演示实例是 WinVSample（PANE_DESIGN_WINV=on 时能走到「停用并恢复」确认，PANE-110 走查）
            () => WinV?.State is WinVState.On or WinVState.Pending, OnUi);
        Modules = host;
        Store.DispatchSyncNotification = notify => queue.TryEnqueue(() => { if (!closing) notify(); });
        Store.SyncedModulesChanged += async () =>
        {
            foreach (var info in host.Modules.Where(m => m.Id != ModuleIds.Cloud))
            {
                bool enabled = Store.Current.Modules?.GetValueOrDefault(info.Id,info.DefaultEnabled) ?? info.DefaultEnabled;
                if (!closing && enabled != host.IsActive(info.Id))
                    try { await host.ApplyAsync(host.Preview(info.Id,enabled),cancellation.Token); }
                    catch (OperationCanceledException) when (closing) { return; }
            }
        };
        host.Changed += (_, id) => {
            if (id == ModuleIds.Ai) (translationService as Services.Translation.TranslationService)?.Notify();
            library?.Reload();
            shell?.Apply(ModuleShellSettings()); RefreshMouse(); WakeFrames();
        };
        // 设计预览（只在演示模式）：设了 PANE_DESIGN_ACCOUNT 时打开隐藏的「Pane 云」能力，截图核对设置「账号」分区
        if (demo && Environment.GetEnvironmentVariable("PANE_DESIGN_ACCOUNT") is { Length: > 0 } && Store.Current.Modules?.ContainsKey(ModuleIds.Cloud) != true)
            Store.Save(Store.Current with { Modules = new(Store.Current.Modules ?? []) { [ModuleIds.Cloud] = true } });
        // 设计预览（只在演示模式）：设了 PANE_DESIGN_AGENT 时打开默认停用的「Agent 接口」能力，截图核对设置「Agent 接口」分区和剪贴板「存入密钥库」（PANE-99）
        if (demo && Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") is { Length: > 0 } && Store.Current.Modules?.ContainsKey(ModuleIds.Agent) != true)
            Store.Save(Store.Current with { Modules = new(Store.Current.Modules ?? []) { [ModuleIds.Agent] = true } });
        // 设计预览（只在演示模式）：设了 PANE_DESIGN_JSON 或直接打开 JSON 工具时，打开默认停用的「JSON 工具」能力
        if (demo && (Environment.GetEnvironmentVariable("PANE_DESIGN_JSON") is { Length: > 0 } || Environment.GetEnvironmentVariable("PANE_DESIGN_OPEN") == "json") && Store.Current.Modules?.ContainsKey(ModuleIds.Json) != true)
            Store.Save(Store.Current with { Modules = new(Store.Current.Modules ?? []) { [ModuleIds.Json] = true } });
        // 设计预览：PANE_DESIGN_CAPSULE=1 时启动器右侧显示账号头像（核对头像胶囊和创始会员金属环）
        if (demo && Environment.GetEnvironmentVariable("PANE_DESIGN_CAPSULE") == "1" && !Store.Current.Launcher.CapsuleAvatar)
            Store.Save(Store.Current with { Launcher = Store.Current.Launcher with { CapsuleAvatar = true } });
        try { await host.InitializeAsync(cancellation.Token); }
        finally { NotifyAgentModulesInitialized(); }
    }
    Pane.Settings.PaneSettings ModuleShellSettings()
    {
        var s = Store.Current;
        if (Modules == null) return s with { Modules = new() { [ModuleIds.Launcher] = false, [ModuleIds.AppLibrary] = false, [ModuleIds.Clipboard] = false, [ModuleIds.Memo] = false, [ModuleIds.Words] = false } };
        return s with { Modules = new(s.Modules ?? []) { [ModuleIds.Launcher] = Modules.IsActive(ModuleIds.Launcher), [ModuleIds.AppLibrary] = Modules.IsActive(ModuleIds.AppLibrary),
            [ModuleIds.Clipboard] = Modules.IsActive(ModuleIds.Clipboard), [ModuleIds.Memo] = Modules.IsActive(ModuleIds.Memo), [ModuleIds.Words] = Modules.IsActive(ModuleIds.Words) },
            Clipboard = s.Clipboard with { Enabled = Modules.IsActive(ModuleIds.Clipboard) } };
    }
    bool AllowModule(string id)
    {
        if (Modules == null || Modules.IsActive(id)) { LastModuleCommandResult = "accepted:" + id; return true; }
        LastModuleCommandResult = "disabled:" + id;
        string name = id switch { ModuleIds.AppLibrary => Strings.Module_AppLibrary_Name, ModuleIds.Launcher => Strings.Common_Launcher, ModuleIds.Clipboard => Strings.Common_Clipboard,
            ModuleIds.SuperPanel => Strings.Common_SuperPanel, ModuleIds.Ai => "AI", ModuleIds.Rename => Strings.Common_Rename,
            ModuleIds.Gestures => Strings.Module_Gestures_Name, ModuleIds.Words => Strings.Module_Words_Name, ModuleIds.Json => Strings.Module_Json_Name, ModuleIds.Screenshot => Strings.Screenshot_Title, ModuleIds.Translation => Strings.Common_Translate, _ => Strings.Module_FolderJump_Name };
        var text = string.Format(Strings.Module_NotEnabled, (object?)name);
        gestures?.Hint(new(GestureHintKind.Notice, [], CommandName: text));
        shell?.NotifyOnce(text);
        return false;
    }
    void AddModulePanel(string id, string title, Microsoft.UI.Xaml.Controls.UserControl view, IPanelView model, PanelPlacement placement = PanelPlacement.UpperCenter)
    {
        var panel = new GlassPanel(title, view, model, Glass) { Placement = placement };
        panels.Add(id, panel); WatchFrames(panel); panel.Prepare();
    }
    void RemoveModulePanel(string id)
    {
        if (!panels.Remove(id, out var panel)) return;
        if(controlsEnabled)retiredModules.Add((id,new WeakReference(panel.View),new WeakReference(panel)));
        if (current == panel) current = null;
        panel.View.OnHidden(); panel.Dispose(); ReclaimModuleViews();
    }
    void RemoveSecondary(params SecondaryId[] ids)
    {
        bool removed=false;
        foreach (var id in ids) if (secondaries.Remove(id, out var panel))
        {
            removed=true;
            if(controlsEnabled)retiredModules.Add((id.ToString(),new WeakReference(panel.View),new WeakReference(panel)));
            secondaryBounds[id] = (panel.Origin.X, panel.Origin.Y, panel.Width, panel.Height);
            if (secondaryRelease.Remove(id, out var release)) release();   // 设计加：退订视图上指向宿主的事件，否则宿主回收不了
            if (current == panel) current = null;
            panel.View.OnHidden(); panel.Dispose();
        }
        if(removed)ReclaimModuleViews();
    }
    // 停止方法返回后再回收：此刻模块字段和局部变量仍可能持有视图，立即 GC 无法释放它们。
    void ReclaimModuleViews() => queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ReclaimAfterSettings);
    readonly SemaphoreSlim mouseLifecycle=new(1);
    readonly Dictionary<int,string> mouseActions=[];
    int mouseGeneration,mouseMask;
    nint mouseRecordingWindow;
    bool mouseWanted;
    bool selectionMiddlePin;
    string[] mouseExcludedPrograms=[];
    internal event Action? MouseStatusChanged;
    void RefreshMouse(bool invalidate=false)
    {
        if(closing || Modules==null || demo)return;
        if(!queue.HasThreadAccess){queue.TryEnqueue(()=>RefreshMouse(invalidate));return;}
        RecomputeMouse(invalidate);
        _=RefreshMouseHost();
    }
    async Task RefreshMouseHost()
    {
        try { await UpdateMouse(); }
        catch(Exception error){System.Diagnostics.Trace.WriteLine(error);MouseStatusChanged?.Invoke();}
    }
    void RecomputeMouse(bool invalidate)
    {
        var s=Store.Current;
        Dictionary<int,string> next=[];
        bool wanted=false;
        if(s.LocalHotkeys.Values.Any(Settings.HotkeyPolicy.IsMouse)){
            int reserved=(int)GestureConfig.Settings.EnabledButtons;
            var bindings=Settings.HotkeyPolicy.MouseBindings(s,reserved,id=>
                Modules.IsActive(Settings.HotkeyPolicy.ModuleFor(id)) &&
                (!IsLauncherBinding(id)||launcherSearch?.HasHotkeyItem(id)==true) &&
                !(id=="launcher"&&s.Launcher.StartKey&&s.Launcher.StartOnly&&!(s.Launcher.StartTarget==Settings.StartTarget.AppLibrary&&Modules.IsActive(ModuleIds.AppLibrary))&&shell?.KeyboardHookActive==true) &&
                !(id=="clipboard"&&shell?.OriginalClipboardHotkeySuppressed==true) && (id!="record"||CanRecord));
            wanted=bindings.Count>0;
            foreach(var (button,id) in bindings)
                if(!recordingHotkey && (screenshot?.OverlayActive!=true || id is "pin" or "screenshot"))
                    next.Add(button,id);
        }
        mouseWanted=wanted;
        if(selectionMiddlePin!=s.Screenshot.SelectionMiddlePin){
            selectionMiddlePin=s.Screenshot.SelectionMiddlePin;
            invalidate=true;
        }
        if(!mouseExcludedPrograms.SequenceEqual(s.SuperPanel.DisabledPrograms)){
            mouseExcludedPrograms=s.SuperPanel.DisabledPrograms;
            invalidate=true;
        }
        nint window=recordingHotkey?settings?.Input??0:0;
        if(invalidate||mouseRecordingWindow!=window||next.Count!=mouseActions.Count||next.Any(p=>mouseActions.GetValueOrDefault(p.Key)!=p.Value)){
            mouseGeneration++;mouseRecordingWindow=window;mouseActions.Clear();mouseMask=0;
            foreach(var (button,id) in next){mouseActions.Add(button,id);mouseMask|=button;}
            gestureService?.ConfigureMouse(mouseMask,mouseGeneration,window,selectionMiddlePin);
        }
    }
    static bool IsLauncherBinding(string id) => Settings.HotkeyPolicy.IsBindingId(id) && !Settings.HotkeyPolicy.Actions.Contains(id);
    AppHotkeyState? MouseAppState(string id)
    {
        if(!IsLauncherBinding(id) || !Store.Current.LocalHotkeys.TryGetValue(id,out var key)||!Settings.HotkeyPolicy.IsMouse(key))return null;
        if(!Store.Current.Launcher.AppHotkeys.Any(a=>a.AppId==id)||Modules?.IsActive(ModuleIds.Launcher)!=true)return AppHotkeyState.Off;
        if(launcherSearch?.HasHotkeyItem(id)!=true)return AppHotkeyState.AppMissing;
        if(Settings.HotkeyPolicy.MouseConflicts(Store.Current,(int)GestureConfig.Settings.EnabledButtons,id,key).Any())
            return AppHotkeyState.Occupied;
        return mouseActions.GetValueOrDefault(Settings.HotkeyPolicy.MouseButton(key))==id && gestureService?.HookActive==true
            ? AppHotkeyState.Active : AppHotkeyState.Off;
    }
    void DispatchMouse(Gestures.GestureService service,int button,int generation,int revision)
    {
        if(closing||recordingHotkey||gestureService!=service||generation!=mouseGeneration||
            !service.MouseCurrent(generation,revision)||!mouseActions.TryGetValue(button,out var id))return;
        if(IsLauncherBinding(id)){PressAppHotkey(id);return;}
        if(Settings.HotkeyPolicy.ModuleFor(id)!="screenshot"){Command("hotkey-"+id);return;}
        int action=id switch {"screenshot"=>1,"pin"=>2,"delay-screenshot"=>3,"pins-toggle"=>5,
            "pin-restore"=>6,"pin-pass-through"=>7,"record"=>8,"extract-text"=>9,_=>0};
        screenshot?.DispatchHotkey(action);
    }
    async Task UpdateMouse()
    {
        await mouseLifecycle.WaitAsync();
        try{
            if(closing)return;
            if (!gestureModule && !superModule && !mouseWanted)
            {
                // 最后一项撤销仍须消费已接管的 up。等待期间允许用户重新启用。
                while(gestureService?.OwnsMousePress==true && !gestureModule&&!superModule&&!mouseWanted&&!closing)
                    await Task.Delay(15);
                if(closing)return;
                if(!gestureModule&&!superModule&&!mouseWanted){
                    var old=gestureService;gestureService=null;
                    if(old!=null)await old.DisposeAsync();
                    trailCancellation?.Cancel();
                    if(trailListener!=null)await trailListener;
                    trailCancellation?.Dispose();trailCancellation=null;trailListener=null;
                    return;
                }
            }
            if(gestureService==null&&!demo)StartGestures(Store.DirectoryPath);
            gestureService?.SetRecognitionEnabled(gestureModule&&screenshot?.OverlayActive!=true);
            ApplySuperSettings();ApplyGestureDisplay();
            if(gestureService!=null)await gestureService.Ready;
        }
        finally{mouseLifecycle.Release();}
    }
    abstract class Capability(App app, string id, ModuleCategory category, string glyph, params string[] optional) : ICapabilityModule
    {
        protected App App { get; } = app;
        public ModuleInfo Info { get; } = new(id, category, glyph, true, optional.Select(d => new ModuleDependency(d, DependencyKind.Optional)).ToArray());
        public abstract Task StartAsync(CancellationToken token);
        public abstract Task StopAsync(CancellationToken token);
    }
    Services.Cloud.CloudModule? cloudModule;
    Services.Cloud.SyncService? residentSync;
    public IAccountService? Account => cloudModule?.Account;
    public ISyncService? Sync => residentSync ?? cloudModule?.Sync;
    // Pane 云 AI（PANE-35）：只在「Pane 云」能力启用时有；演示模式用 DesignData.AiCloudSample。真实服务由任务 183 接上（这里换成 cloudModule 提供的实例）
    Pane.DesignData.AiCloudSample? aiCloudSample;
    public IAiCloud? AiCloud => Modules?.IsActive(ModuleIds.Cloud) == true ? (demo ? aiCloudSample ??= new() : cloudModule?.AiCloud) : null;
    sealed class LauncherModule(App app) : Capability(app, ModuleIds.Launcher, ModuleCategory.Search, "search", ModuleIds.Ai, ModuleIds.Translation, ModuleIds.Clipboard, ModuleIds.Rename)
    {
        public override Task StartAsync(CancellationToken token)
        {
            var a = App; a.FileIcons=a.demo?new Pane.DesignData.FileIconsSample(a.Store.DirectoryPath):new Pane.Services.Icons.FileIcons(a.Store.DirectoryPath);
            a.launcherUsesIndex = true;
            a.EnsureSearch();
            a.FileSearchStatus = a.sharedFiles!;
            if (!a.demo)
            {
                a.WebSuggestions = new Pane.Services.Launcher.WebSuggestions(() => a.Store.Current.Launcher.WebSuggestions);
                a.TerminalHistory = a.launcherSearch!.TerminalHistory;
                a.WebSearchHistory = a.launcherSearch.WebSearchHistory;
                a.SearchMemory = a.launcherSearch.SearchMemory;
                SettingsView.PortableApps = a.launcherSearch;
                SettingsView.AppAliases = a.launcherSearch;
                SettingsView.HiddenItems = a.launcherSearch;
                SettingsView.HomeSearch = a.launcherSearch;
            }
            if(a.demo)a.WebSearchHistory=new Pane.DesignData.WebSearchHistorySample(()=>a.Store.Current.Launcher.RememberWebSearches);
            a.EngineIcons=new Pane.Services.Launcher.EngineIcons(a.Store.DirectoryPath,!a.demo);
            a.Files = a.demo ? new Pane.DesignData.FileSearchSample() : new Pane.Services.Launcher.FileSearch(new Pane.Services.Launcher.EverythingIpc(), new Pane.Services.Launcher.WindowsLauncherExecutor(c => a.queue.TryEnqueue(() => a.Command(c))), a.launcherSearch!.OpenFileAsync, () => a.launcherSearch?.SearchMemory, a.recentFiles, () => a.fileHabits);
            var view = new LauncherView((ILauncherSearch?)a.launcherSearch ?? new Pane.DesignData.LauncherSampleSearch { PinnedApps = () => a.Store.Current.Launcher.PinnedApps }, a.Ai, a.secondaryActions!,
                a.demo ? new Pane.DesignData.LauncherAttachmentActionsSample() : new Pane.Services.Clipboard.ClipboardAttachmentActions(a.launcherSearch!),
                new Pane.Services.Clipboard.LauncherClipboardHistory(a.ClipboardHistory, a.Store));
            a.launcherView = view; a.AddModulePanel("launcher", Strings.Common_Launcher, view, view);
            a.panels["launcher"].PositionStore = a.Store; a.panels["launcher"].HideOnBlur = () => a.Store.Current.Launcher.HideOnBlur && !a.clipboardOverLauncher;   // 剪贴板叠在上面时不算失焦
            a.WireSecondary(view, a.secondaryActions!);
            return Task.CompletedTask;
        }
        public override async Task StopAsync(CancellationToken token)
        {
            var a = App; a.RemoveSecondary(SecondaryId.Files); a.RemoveModulePanel("launcher"); a.launcherView = null;
            a.launcherUsesIndex = false;
            SettingsView.AppAliases = null;
            SettingsView.HiddenItems = null;
            SettingsView.HomeSearch = null;
            SettingsView.PortableApps = null; a.ReleaseSearch(); (a.WebSuggestions as IDisposable)?.Dispose(); a.WebSuggestions = null;
            a.TerminalHistory = null; a.Files = null; a.FileSearchStatus=null!;
            a.WebSearchHistory=null;
            a.SearchMemory=null;
            if(a.EngineIcons is Pane.Services.Launcher.EngineIcons engines){engines.Dispose();await engines.Completion;}
            a.EngineIcons=null;
            var icons=a.FileIcons;a.FileIcons=new Pane.Services.Icons.EmptyFileIcons();(icons as IDisposable)?.Dispose();
            if(icons is Pane.Services.Icons.FileIcons real)await real.Completion;
        }
    }
    sealed class ClipboardModule(App app) : Capability(app, ModuleIds.Clipboard, ModuleCategory.Clipboard, "clipboard", ModuleIds.Launcher, ModuleIds.Ai, ModuleIds.Translation)
    {
        public override async Task StartAsync(CancellationToken token)
        {
            var a = App;
            IClipboardHistory history;
            if (a.demo) { history = new Pane.DesignData.ClipboardSample(); a.clipboardBridge.Attach(history); }
            else
            {
                a.clipboardSource = new(a.Store, Environment.GetEnvironmentVariable("PANE_OBSERVE") == "1" || Environment.GetEnvironmentVariable("PANE_VERIFY") == "1");
                a.clipboardService = new(a.Store, a.clipboardSource, new Pane.Services.Clipboard.WindowsClipboardWriter(), new Pane.Services.Clipboard.WindowsClipboardImages());
                await a.clipboardService.Ready; history = a.clipboardService; a.clipboardBridge.Attach(history);
                a.SetAgentClipboard(a.clipboardService);
                a.EnsurePanelKeys();   // 和超级面板共用（079）
                a.SyncSensitiveScan(); // Agent 能力启用时开始敏感识别补扫（任务 200 6.6）
            }
            var view = new ClipboardView(history);
            view.SendToLauncher += (_, entry) => { if (a.AllowModule(ModuleIds.Launcher)) { a.launcherView?.AttachNext(entry); a.Command("show-launcher"); } };
            a.AddModulePanel("clipboard", Strings.Common_Clipboard, view, view, PanelPlacement.Pointer);
            a.WireClipboardLauncher(a.panels["clipboard"], view);
            a.WireClipboardActions(a.panels["clipboard"], view);
            a.WireClipboardPin(a.panels["clipboard"], view);
        }
        public override async Task StopAsync(CancellationToken token)
        {
            var a = App;
            if (a.WinVService is { State: WinVState.On or WinVState.Pending } winv)
            {
                await winv.DisableAsync(false, token);
                if (winv.Error != null) throw new InvalidOperationException(winv.Error);
            }
            a.SetAgentClipboard(null);
            a.SyncSensitiveScan(clipboardStopping: true); // 先停补扫，再释放历史
            a.RemoveModulePanel("clipboard"); a.clipboardBridge.Attach(null);
            a.ReleasePanelKeys(false, a.superModule);
            try { a.clipboardService?.Dispose(); }
            finally { a.clipboardService = null; a.clipboardSource = null; }
        }
    }
    sealed class GesturesModule(App app) : Capability(app, ModuleIds.Gestures, ModuleCategory.Mouse, "mouse-pointer-2")
    {
        public override async Task StartAsync(CancellationToken token)
        {
            var a = App; a.gestureModule = true; a.gestures = new(a.Glass); a.gestures.TickRequested += a.WakeFrames;
            await a.UpdateMouse();
        }
        public override async Task StopAsync(CancellationToken token)
        {
            var a = App; a.gestureModule = false; a.gestureService?.SetRecognitionEnabled(false);
            bool reclaim=a.gestures!=null;
            a.gestures?.Dispose(); a.gestures = null; await a.UpdateMouse(); if(reclaim)a.ReclaimModuleViews();
        }
    }
    sealed class SuperModule(App app) : Capability(app, ModuleIds.SuperPanel, ModuleCategory.Mouse, "circle-dot", ModuleIds.Ai, ModuleIds.Translation, ModuleIds.Rename)
    {
        public override async Task StartAsync(CancellationToken token)
        {
            var a = App; var view = new SuperView(a.Ai, a.secondaryActions!); a.superView = view; a.WireSuper(view); a.EnsurePanelKeys();
            a.AddModulePanel("super", Strings.Common_SuperPanel, view, view, PanelPlacement.Pointer); a.superModule = true; await a.UpdateMouse();
        }
        public override async Task StopAsync(CancellationToken token)
        {
            var a = App; a.superModule = false; a.selectionCancellation?.Cancel(); a.RemoveModulePanel("super"); a.superView = null; a.ReleasePanelKeys(a.panels.ContainsKey("clipboard"), false); await a.UpdateMouse();
        }
    }
    sealed class AiModule(App app) : Capability(app, ModuleIds.Ai, ModuleCategory.Ai, "sparkles")
    {
        public override Task StartAsync(CancellationToken token) { App.aiService?.SetModuleEnabled(true); return Task.CompletedTask; }
        // 翻译窗口 2026-12-09 起归「翻译」能力（任务 196）：停用 AI 不关翻译窗口，选了 AI 翻译的由窗口提示「AI 未启用」
        public override Task StopAsync(CancellationToken token) { App.aiService?.SetModuleEnabled(false); App.RemoveSecondary(SecondaryId.Chat, SecondaryId.Image); return Task.CompletedTask; }
    }
    // 翻译（2026-12-09 从「AI」拆出，PANE-47，任务 196，docs/design.md「在线翻译与原位译文」）：翻译窗口、启动器 / 超级面板 / 剪贴板的翻译入口、
    // 超级面板自动翻译、截图与贴图翻译都看这一项。不硬依赖 AI：翻译服务选「在线翻译」时 AI 停用也能用。
    sealed class TranslationModule(App app) : Capability(app, ModuleIds.Translation, ModuleCategory.Translate, "translate", ModuleIds.Ai, ModuleIds.Screenshot)
    {
        Services.Translation.TranslationService? service;
        public override Task StartAsync(CancellationToken token)
        {
            service = new(App.Store, App.Ai, () => App.Store.Current.Ai.Enabled && App.Modules.IsActive(ModuleIds.Ai));
            App.SetTranslation(service, service);
            service.Notify();
            return Task.CompletedTask;
        }
        public override Task StopAsync(CancellationToken token)
        {
            service?.Dispose();
            service = null;
            foreach (var pin in App.pinTargets.OfType<Views.Screenshot.ScreenshotPinView>()) pin.RemoveTranslation();
            App.RemoveSecondary(SecondaryId.Translate);
            App.SetTranslation(null, null);
            return Task.CompletedTask;
        }
    }
    public IAppLauncher? AppLauncher => launcherSearch;
    public IDialogSearch? DialogSearch { get; set; }
    sealed class FolderJumpModule(App app) : Capability(app, ModuleIds.FolderJump, ModuleCategory.Files, "folder-input")
    {
        public override Task StartAsync(CancellationToken token)
        {
            if (!App.demo)
            {
                var folders = new Pane.Services.FolderJumpService();
                App.DialogSearch = new Pane.Services.DialogSearchService(new Pane.Services.Launcher.EverythingIpc(), folders, () => App.launcherSearch?.SearchMemory,
                    () => App.fileHabits, Pane.Services.DialogSearchService.ReadFolder);
                App.FolderJump = folders;
                App.AttachDialogSearch(App.DialogSearch);
            }
            return Task.CompletedTask;
        }
        public override Task StopAsync(CancellationToken token)
        {
            (App.folderJump as IDisposable)?.Dispose(); App.FolderJump = null; App.DialogSearch = null;
            App.AttachDialogSearch(null);
            App.RemoveModulePanel("folder-jump"); App.jumpPanel = null; App.jumpView = null; return Task.CompletedTask;
        }
    }
    sealed class PowerTimerModule(App app) : Capability(app, ModuleIds.PowerTimer, ModuleCategory.System, "timer", ModuleIds.Launcher)
    {
        void Finished(object? sender, PowerTimerResult result)
        {
            string action = Pane.Services.Launcher.PowerTimerSource.Name(result.Action);
            if (result.Outcome == PowerTimerOutcome.Missed) App.shell?.NotifyOnce(string.Format(Strings.PowerTimer_Missed, action));
            else if (result.Outcome == PowerTimerOutcome.Failed) App.shell?.NotifyOnce(string.Format(Strings.PowerTimer_Failed, action, result.Detail));
        }
        public override Task StartAsync(CancellationToken token)
        {
            if (App.demo) App.PowerTimer = new Pane.DesignData.PowerTimerSample();
            else
            {
                var executor = new Pane.Services.Launcher.WindowsLauncherExecutor(_ => { });
                var service = new Pane.Services.PowerTimerService(TimeProvider.System,
                    action => executor.CommandAsync(action switch { PowerAction.Shutdown => "shutdown", PowerAction.Restart => "restart", _ => "sleep" }, CancellationToken.None));
                App.PowerTimer = service;
                if (App.shell != null) App.shell.PowerTimeChanged += service.SystemTimeChanged;
            }
            App.PowerTimer.Finished += Finished;
            return Task.CompletedTask;
        }
        public override Task StopAsync(CancellationToken token)
        {
            var service = App.PowerTimer;
            if (service != null) service.Finished -= Finished;
            if (service is Pane.Services.PowerTimerService real && App.shell != null) App.shell.PowerTimeChanged -= real.SystemTimeChanged;
            service?.Cancel(); (service as IDisposable)?.Dispose(); App.PowerTimer = null;
            return Task.CompletedTask;
        }
    }
    public INoteStore? Notes { get; private set; }
    sealed class MemoModule(App app) : Capability(app, ModuleIds.Memo, ModuleCategory.Clipboard, "note")
    {
        // TODO(design): 暂把随手记归在剪贴板分类，能力页定稿时核对。
        public override async Task StartAsync(CancellationToken token)
        {
            string Folder() => (SettingsView.DataStorage as IMemoLocation)?.Memo.Path ?? Services.Clipboard.StorageLocation.ResolveMemo(App.Store.DirectoryPath,App.Store.Current.Storage).Path;
            var log = new Services.SelectionLog(App.Store.DirectoryPath,"memo.log");
            var store = new Services.Memo.NoteStore(Folder,App.Store.StorageSync,log:log.Write,editing:App.noteEditing);
            await store.Completion;
            App.Notes = store;
            App.SetAgentNotes(store);
            App.cloudModule?.SetNotes(store);
            if (SettingsView.DataStorage is Services.Clipboard.DataStorage data)
            {
                data.FlushNotes = () => store.Completion;
                data.NotesMoved = store.Refresh;
            }
        }
        public override async Task StopAsync(CancellationToken token)
        {
            var store = App.Notes as Services.Memo.NoteStore;
            App.SetAgentNotes(null);
            App.noteEditing.SetUnsaved(null);
            App.cloudModule?.SetNotes(null);
            App.Notes = null;
            if (store != null) await store.Completion;
            if (SettingsView.DataStorage is Services.Clipboard.DataStorage data)
            {
                data.FlushNotes = null;
                data.NotesMoved = null;
            }
        }
    }
    sealed class WordsModule(App app) : Capability(app, ModuleIds.Words, ModuleCategory.Clipboard, "words", ModuleIds.Clipboard, ModuleIds.Launcher)
    {
        public override Task StartAsync(CancellationToken token) { App.Words = App.demo ? new Pane.DesignData.TextSegmenterSample() : new Pane.Services.Words.TextSegmenter(); App.SetClipboardToolKey(words:true); return Task.CompletedTask; }
        public override Task StopAsync(CancellationToken token)
        {
            App.wordsSelectionCancellation?.Cancel(); App.RemoveSecondary(SecondaryId.Words); App.Words = null;
            App.SetClipboardToolKey(words:false);
            return Task.CompletedTask;
        }
    }
    sealed class RenameModule(App app) : Capability(app, ModuleIds.Rename, ModuleCategory.Files, "pencil")
    {
        public override Task StartAsync(CancellationToken token) { App.Renamer = App.demo ? new Pane.DesignData.RenameSample() : new Pane.Services.Rename.BatchRenamer(); return Task.CompletedTask; }
        public override Task StopAsync(CancellationToken token) { App.RemoveSecondary(SecondaryId.Rename); App.Renamer = null; return Task.CompletedTask; }
    }
}
