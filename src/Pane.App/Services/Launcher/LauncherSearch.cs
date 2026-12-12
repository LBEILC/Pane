using System.Text.Json;
using System.Text.Json.Serialization;
using Pane.Contracts;
using Pane.Settings;
namespace Pane.Services.Launcher;

internal sealed record AppUse(int Count,DateTimeOffset LastUsed);
[JsonSerializable(typeof(Dictionary<string,AppUse>))]
internal partial class LauncherJson:JsonSerializerContext { }
internal sealed record SearchEntry(string Id,LauncherItemKind Kind,SearchName Name,string Subtitle,string Glyph);
internal sealed record LauncherSnapshot(IndexedApp[] Apps,SearchEntry[] Favorites,SearchEntry[] Commands)
{
    public static readonly LauncherSnapshot Empty=new([],[],[]);
    public string? IconSettingsKey {get;init;}
    public Dictionary<string,string> Aliases {get;init;}=[];
}
internal sealed partial class LauncherSearch:IAppLauncher,ILauncherItemActions,ILauncherSearch,ILauncherAttachmentActions,IAppIconCatalog,IDisposable
{
    internal event EventHandler? HotkeyIndexChanged;
    internal IndexedApp? FindHotkeyApp(string id){
        var current=AppIndex.Current;
        string canonical=current.Aliases.GetValueOrDefault(id,id);
        return current.Apps.FirstOrDefault(app=>app.Id==canonical);
    }
    public Task LaunchAsync(string appId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var app = FindHotkeyApp(appId) ?? throw new LauncherActionException(Pane.Localization.Strings.SuperPanel_AppMissing);
        return ExecuteCoreAsync(ApplicationSource.Item(app, LauncherGroups.Applications), null, cancellationToken);
    }
    internal Func<IFileSearch?> RecentFileProvider { get; set; } = () => null;
    internal Func<INoteStore?> NoteProvider { get; set; } = () => null;
    internal Func<IPowerTimer?> PowerTimerProvider { get; set; } = () => null;
    readonly TerminalService terminal;
    public ITerminalHistory TerminalHistory=>terminal.History;
    public WebSearchHistory WebSearchHistory {get;}
    readonly SettingsStore store;internal readonly SharedAppIndex AppIndex;readonly ILauncherSource[] sources;readonly ILauncherExecutor executor;
    readonly object sync=new();readonly CancellationTokenSource lifetime=new();
    LauncherSnapshot snapshot => AppIndex.Current;
    Dictionary<string,AppUse> uses=[];bool disposed;
    FavoriteEntry[] lastFavorites;
    PortableEntry[] lastPortable;
    readonly LauncherActionPlatform portablePlatform;
    string lastIcons="";
    public IndexMetrics? Metrics {get;private set;}
    public string? IndexError {get;private set;}
    public Task Indexing => AppIndex.Indexing;
    public bool IndexReady=>AppIndex.Ready;
    internal ProcessLauncherIndex? ProcessIndex=>AppIndex.Backend as ProcessLauncherIndex;
    internal double CachedReadyMilliseconds {get;private set;}
    internal int CachedApps {get;private set;}
    internal string? CachedQuery {get;private set;}
    // 保留宿主已有接线；Shell 枚举只在子进程中调用。
    public LauncherSearch(SettingsStore store,WindowsAppCatalog catalog,ILauncherFiles files,ILauncherExecutor executor,IOpenTargets openTargets,Func<bool> screenshotEnabled)
        :this(store,new ProcessLauncherIndex(store.DirectoryPath),files,executor,openTargets:openTargets,screenshotEnabled:screenshotEnabled) { }
    public LauncherSearch(SettingsStore store,ILauncherIndex index,ILauncherFiles files,ILauncherExecutor executor,ILauncherEnvironment? environment=null,ILaunchProcess? process=null,TerminalPrograms? programs=null,LauncherActionPlatform? actionPlatform=null,IOpenTargets? openTargets=null,Func<bool>? screenshotEnabled=null,Pane.Gestures.AppWindows? appWindows=null)
    {
        var started=System.Diagnostics.Stopwatch.StartNew();
        this.store=store;AppIndex=new(index,store);this.executor=executor;lastFavorites=store.Current.Launcher.Favorites.ToArray();lastPortable=store.Current.Launcher.Portable.ToArray();
        this.appWindows=appWindows??new(store.DirectoryPath);
        environment??=new LauncherEnvironment();process??=new LaunchProcess();
        terminal=new(store,environment,process,programs);
        WebSearchHistory=new(store); SearchMemory=new(store.DirectoryPath, q => LearningQuery(q,store.Current.Launcher));
        portablePlatform=actionPlatform??new WindowsLauncherActionPlatform();
        actions=new(portablePlatform,executor,process);
        sources=[new DirectSource(openTargets ?? new OpenTargetService(executor)),new PowerTimerSource(() => PowerTimerProvider()),new SystemSettingsSource(executor,process,environment,RecordUse),new ExtraCommandSource(executor,environment),new CalculationSource(executor),new ApplicationSource(executor,RecordUse),new FavoriteSource(executor),new FileSource(files,executor,() => RecentFileProvider()),new NoteSource(() => NoteProvider()),new CommandSource(executor, () => NoteProvider() != null, screenshotEnabled, id => ModuleEnabled(id)),new WebSource(executor)];
        store.LocalUsageReplaced += ReloadUsage;
        try{ReloadUsage();}
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException){IndexError="usage:"+e.GetType().Name;}
        AppIndex.Published += Publish;
        AppIndex.Started += () => { lock(sync)MarkPortableScanning();PortableChanged?.Invoke(this,EventArgs.Empty); };
        AppIndex.Finished += () => { IconsChanged?.Invoke(this,EventArgs.Empty);PortableChanged?.Invoke(this,EventArgs.Empty); };
        AppIndex.Failed += error => IndexError=error;
        try{if(index.Load() is {} saved){Publish(saved);CachedApps=saved.Snapshot.Apps.Length;CachedQuery=saved.Snapshot.Apps.FirstOrDefault()?.Name.Name;CachedReadyMilliseconds=started.Elapsed.TotalMilliseconds;}}
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException){IndexError="snapshot:"+e.GetType().Name;}
        lastIcons=IconsStamp();
        store.Changed+=SettingsChanged;RefreshIndex();
    }
    void ReloadUsage()
    {
        string path = Path.Combine(store.DirectoryPath, "launcher-usage.json");
        lock(sync) uses = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), LauncherJson.Default.DictionaryStringAppUse) ?? [] : [];
    }
    string IconsStamp()=>Pane.Services.Icons.IconProcessing.SettingsKey(store.Current.Icons);
    void SettingsChanged(object? sender,EventArgs args){NotifyAliasSettings();lock(sync){var current=store.Current.Launcher.Favorites;var icons=IconsStamp();var portable=store.Current.Launcher.Portable;if(lastFavorites.SequenceEqual(current)&&lastIcons==icons&&lastPortable.SequenceEqual(portable))return;lastPortable=portable.ToArray();
            // 列表删除立即生效，旧构建不能把已删除的入口重新发布。
            AppIndex.PrunePortable();lastIcons=icons;lastFavorites=current.ToArray(); }
        AppIndex.NotifyChanged();AppIndex.Refresh(invalidate:true);}
    public void RefreshIndex() => AppIndex.Refresh();
    internal void RebuildStorageCache() => AppIndex.Refresh(invalidate:true);
    void Publish(PersistedIndex value){
        string? previousIcons=null;
        try{store.Update(current=>{
            var settings=AppSettingsMigration.Apply(current,value.Metrics.Aliases);
            // 保存迁移结果时不持有启动器锁，等价图标设置不触发重建。
            if(!ReferenceEquals(settings,current))lock(sync){previousIcons=lastIcons;lastIcons=Pane.Services.Icons.IconProcessing.SettingsKey(settings.Icons);}
            return settings;
        });}catch{if(previousIcons!=null)lock(sync)lastIcons=previousIcons;throw;}
        bool changed;
        lock(sync){
            changed=AppDeduplication.MergeUsage(uses,value.Metrics.Aliases);
            AppIndex.Publish(value.Snapshot with{Aliases=value.Metrics.Aliases});Metrics=value.Metrics;portableStatus=new(value.Metrics.PortableStatus??[],StringComparer.OrdinalIgnoreCase);IndexError=null;
        }
        if(changed)SaveUsage();
        AppIndex.NotifyChanged();
        HotkeyIndexChanged?.Invoke(this,EventArgs.Empty);
        AliasesChanged?.Invoke(this,EventArgs.Empty);
    }
    // ---- 设置页「应用图标」（设计加，IAppIconCatalog）----

    readonly Dictionary<string,AppIconKind> kinds=new(StringComparer.OrdinalIgnoreCase);
    event EventHandler? IconsChanged;
    event EventHandler? IAppIconCatalog.Changed{add=>IconsChanged+=value;remove=>IconsChanged-=value;}
    public bool Rebuilding => AppIndex.Rebuilding;
    public IReadOnlyList<AppIconInfo> Apps(){
        var s=AppIndex.Current;bool dark=Pane.Services.Icons.IconTheme.IsDark(store.Current.General.Theme);
        return s.Apps.Select(a=>{var masked=dark?a.DarkIcon:a.LightIcon;var path=masked!=null&&File.Exists(masked)?masked:a.Icon;return new AppIconInfo(a.Id,a.Name.Name,path,masked==null?AppIconKind.Unknown:Kind(a.DarkIcon!));})
            .OrderBy(a=>a.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
    // 分类写在遮罩结果旁的 .kind 文件里（IconProcessing）；按路径缓存，路径随设置和图标指纹变化
    AppIconKind Kind(string dark){
        lock(kinds)if(kinds.TryGetValue(dark,out var cached))return cached;
        AppIconKind k;
        try{k=File.Exists(dark+".kind")&&Enum.TryParse<AppIconKind>(File.ReadAllText(dark+".kind").Trim(),out var v)?v:AppIconKind.Unknown;}catch(IOException){k=AppIconKind.Unknown;}
        lock(kinds){if(kinds.Count>2000)kinds.Clear();kinds[dark]=k;}return k;
    }
    SourceContext Context(string query){Dictionary<string,AppUse> usage;lock(sync)usage=new(uses);
        foreach(var (id,count) in store.OtherCounts)
        {
            var own = usage.GetValueOrDefault(id);
            usage[id] = new((int)Math.Min(int.MaxValue,(long)(own?.Count ?? 0) + count), own?.LastUsed ?? DateTimeOffset.MinValue);
        }
        var context=new SourceContext(query.Trim(),AppIndex.Current,store.Current.Launcher,usage);
        return context with { ResolveCommand = id => FindCommand(id,context) };}

    internal Func<string,bool>? ModuleActive { get; set; }
    bool ModuleEnabled(string id) => ModuleActive?.Invoke(id) ?? store.Current.Modules?.GetValueOrDefault(id,true) ?? true;
    IEnumerable<(LauncherItem Item, SearchName Name)> Commands(SourceContext context)
    {
        foreach(var source in sources.OfType<EntrySource>().Where(s=>s.Group==LauncherGroups.Commands))
            foreach(var entry in source.ListEntries(context))
                yield return (new(entry.Id,entry.Kind,source.Group,entry.Name.Name,entry.Subtitle,new(entry.Glyph)),entry.Name);
        if(PowerTimerProvider()!=null) yield return (PowerTimerSource.PanelItem(),CommandSource.TimerName);
    }
    internal LauncherItem? FindCommand(string id, SourceContext? context=null) =>
        id.StartsWith("system:",StringComparison.Ordinal)
            ? sources.OfType<SystemSettingsSource>().SelectMany(s=>s.ListEntries()).FirstOrDefault(i=>i.Id==id)
            : Commands(context ?? LibraryContext()).FirstOrDefault(c=>c.Item.Id==id).Item;
    internal bool HasHotkeyItem(string id) => id.StartsWith("app:",StringComparison.Ordinal)
        ? FindHotkeyApp(id)!=null : FindCommand(id)!=null;
    internal IEnumerable<(LauncherItem Item,SearchName Name)> LibraryCommands(LauncherSnapshot index) =>
        Commands(new SourceContext("",index,store.Current.Launcher,new Dictionary<string,AppUse>()));
    SourceContext LibraryContext() => new("",AppIndex.Current,store.Current.Launcher,new Dictionary<string,AppUse>());
    public Task<LauncherResult> SearchAsync(string query,CancellationToken cancellationToken)=>SearchCoreAsync(query,null,cancellationToken);
    public Task<LauncherResult> SearchAsync(string query,Action<LauncherResult> partial,CancellationToken cancellationToken)=>SearchCoreAsync(query,partial,cancellationToken);
    async Task<LauncherResult> SearchCoreAsync(string query,Action<LauncherResult>? partial,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var batch = new SelectionBatch(LearningQuery(query,store.Current.Launcher));
        currentBatch = batch;
        if(query.StartsWith('>'))return terminal.Search(query);RefreshIndex();var context=Context(query);
        var selected=sources.Where(s=>s is not WebSource && (context.Query.Length == 0 || SectionVisible(s, context.Settings))).OrderBy(s=>s.Order).ToArray();
        var pending=selected.Select(s=>Task.Run(()=>SearchSource(s,s is DirectSource && query != context.Query ? context with { Query = query } : context,cancellationToken),cancellationToken)).ToArray();
        if (partial != null)
        {
            var local = await Task.WhenAll(pending.Where((_, i) => selected[i] is not FileSource)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (pending.Any(t => !t.IsCompleted))
            {
                var first = await Result(local, context, batch, cancellationToken).ConfigureAwait(false);
                // 路径/模糊命中的文件可能只能由文件来源确认。此时等待最终结果，避免先选中另一项。
                if (first.Preferred != null || batch.RankedIds?.FirstOrDefault() is not {} id ||
                    !id.StartsWith("file:", StringComparison.Ordinal) || batch.FileCheck != null)
                    partial(first);
            }
        }
        var groups = await Task.WhenAll(pending).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await Result(groups, context, batch, cancellationToken).ConfigureAwait(false);
    }
    static bool SectionVisible(ILauncherSource source, LauncherSettings settings)
    {
        string? section = source.Group switch
        {
            LauncherGroups.Commands => LauncherSectionKeys.Applications,
            LauncherGroups.Favorites => LauncherSectionKeys.Files,
            LauncherGroups.Calculation or LauncherGroups.Applications or LauncherGroups.Files
                or LauncherGroups.Notes or LauncherGroups.Settings => source.Group,
            _ => null
        };
        return section == null || settings.SectionMode(section) != LauncherSectionMode.Hidden;
    }
    async Task<LauncherResult> Result(IReadOnlyList<LauncherItem>[] groups, SourceContext context, SelectionBatch batch, CancellationToken token)
    {
        var rows=groups.SelectMany(g=>g).Where(item=>store.Current.Clipboard.Enabled||item.Id!="command:clipboard").ToArray();
        bool dark=Pane.Services.Icons.IconTheme.IsDark(store.Current.General.Theme);
        var apps=context.Snapshot.Apps.ToDictionary(a=>a.Id);
        if(context.Snapshot.IconSettingsKey==lastIcons)
            for(int i=0;i<rows.Length;i++)if(apps.TryGetValue(rows[i].Id,out var app)){var path=dark?app.DarkIcon:app.LightIcon;if(path!=null&&File.Exists(path))rows[i]=rows[i] with{Icon=new("app",path)};}
        var learned=await ApplyLearningAsync(rows,batch,context,token).ConfigureAwait(false);
        return new(learned.Rows,context.Query.Length==0,groups.OfType<LauncherFileRows>().FirstOrDefault()?.Total??0,learned.Preferred);
    }
    static async Task<IReadOnlyList<LauncherItem>> SearchSource(ILauncherSource source,SourceContext context,CancellationToken token){
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(source.Timeout(context));
        try{return await source.SearchAsync(context,timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);}
        catch(OperationCanceledException) when(!token.IsCancellationRequested){return [];}
        catch(Exception) when(!token.IsCancellationRequested){return [];}
    }
    internal static SearchEngine DefaultEngine(LauncherSettings settings)=>settings.SearchEngines.First(e=>string.Equals(e.Keyword,settings.DefaultEngine,StringComparison.OrdinalIgnoreCase));
    internal static string BuildUrl(SearchEngine engine,string text)=>engine.UrlTemplate.Replace("{query}",Uri.EscapeDataString(text),StringComparison.Ordinal);
    public Task ExecuteAsync(LauncherItem item,CancellationToken cancellationToken) =>
        ExecuteCoreAsync(item, SelectionQuery(item), cancellationToken);
    async Task ExecuteCoreAsync(LauncherItem item,string? query,CancellationToken cancellationToken,bool allowSwitch=true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (allowSwitch && item.Kind == LauncherItemKind.App && store.Current.Launcher.SwitchToOpenWindow &&
            ActionApp(item) is {} app && await Task.Run(() => SwitchToApp(app, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            RecordUse(item.Id);
            RecordSelection(query,item);
            return;
        }
        if (item.Kind == LauncherItemKind.App && store.Current.Launcher.AdminApps.Contains(item.Id))
        {
            await RunCoreAsync(item, LauncherItemAction.RunAsAdmin, query, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (item.Id is "rename" or "screenshot" or "delay-screenshot" or "recent-files" or "record-screen") { RecordSelection(query,item); return; }
        if(item.Id=="power:panel")return;if(TerminalService.Owns(item)){await terminal.ExecuteAsync(item,false,cancellationToken);return;}var source=sources.FirstOrDefault(s=>s.Owns(item))??throw new NotSupportedException(item.Id);
        await source.ExecuteAsync(item,Context(""),cancellationToken).ConfigureAwait(false);
        RecordSelection(query,item);
        if(item.Kind==LauncherItemKind.Web&&item.Id.StartsWith("web:",StringComparison.Ordinal))WebSearchHistory.RecordUrl(store.Current.Launcher.SearchEngines,item.Id[4..]);
        if(item.Kind==LauncherItemKind.File&&item.Id.StartsWith("file:",StringComparison.Ordinal))await RememberOpenedAsync(item.Id[5..]).ConfigureAwait(false);
    }
    public Task ExecuteElevatedAsync(LauncherItem item,CancellationToken token)=>TerminalService.Owns(item)?terminal.ExecuteAsync(item,true,token):item.Kind==LauncherItemKind.App?RunCoreAsync(item,LauncherItemAction.RunAsAdmin,SelectionQuery(item),token,openIfElevationUnavailable:true):ExecuteAsync(item,token);
    readonly SemaphoreSlim usageWriter=new(1,1);
    void RecordUseCore(string id){var use=uses.GetValueOrDefault(id);uses[id]=new(Math.Min((use?.Count??0),int.MaxValue-1)+1,DateTimeOffset.UtcNow);}
    void RecordUse(string id){lock(sync)RecordUseCore(id);SaveUsage();}
    void SaveUsage(){
        // 仅串行化落盘；等待和文件操作均在 sync 外，搜索不等待此信号量。
        usageWriter.Wait();
        try{
            Dictionary<string,AppUse> current;lock(sync)current=new(uses);
            Directory.CreateDirectory(store.DirectoryPath);var path=Path.Combine(store.DirectoryPath,"launcher-usage.json");
            File.WriteAllText(path+".tmp",JsonSerializer.Serialize(current,LauncherJson.Default.DictionaryStringAppUse));File.Move(path+".tmp",path,true);
        }finally{usageWriter.Release();}
        store.NotifyUsageChanged();
    }
    public async Task RunAsync(string actionId,ClipEntry attachment,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(attachment.Kind==ClipKind.Image)throw new NotSupportedException("图片附件动作将在 014 实现"); // 不翻译：异常
        if(attachment.Kind==ClipKind.Files&&attachment.Files is {Count:>0} paths){
            switch(actionId){
                case "copy-path":await executor.CopyAsync(string.Join(Environment.NewLine,paths),cancellationToken);return;
                case "open":foreach(var path in paths)await executor.OpenAsync(path,false,cancellationToken);return;
                case "reveal":foreach(var path in paths)await executor.RevealAsync(path,cancellationToken);return;
            }
        }
        if(actionId=="web-search"&&attachment.Text!=null){var engine=DefaultEngine(store.Current.Launcher);await executor.OpenAsync(BuildUrl(engine,attachment.Text),false,cancellationToken);WebSearchHistory.Record(engine,attachment.Text);return;}
        throw new NotSupportedException(actionId);
    }
    public void Dispose(){lock(sync){if(disposed)return;disposed=true;store.LocalUsageReplaced-=ReloadUsage;store.Changed-=SettingsChanged;}lifetime.Cancel();AppIndex.Dispose();terminal.Dispose();WebSearchHistory.Dispose();SearchMemory.Dispose();lifetime.Dispose();}
}
