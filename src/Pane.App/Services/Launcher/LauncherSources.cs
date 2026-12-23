using Pane.Localization;
using Pane.Contracts;
using Pane.Settings;
namespace Pane.Services.Launcher;

internal sealed record SourceContext(string Query,LauncherSnapshot Snapshot,LauncherSettings Settings,IReadOnlyDictionary<string,AppUse> Usage)
{
    internal Func<string, LauncherItem?>? ResolveCommand { get; init; }
    sealed record HiddenLookup(LauncherSettings Settings,LauncherSnapshot Snapshot,HashSet<string> Ids);
    HiddenLookup? hidden;
    internal bool Hidden(string id)
    {
        if(Settings.HiddenItems.Length==0)return false;
        var lookup=Volatile.Read(ref hidden);
        // with 复制上下文也必须使用新设置；各来源只发布完整的只读集合。
        if(lookup==null||!ReferenceEquals(lookup.Settings,Settings)||!ReferenceEquals(lookup.Snapshot,Snapshot)){
            lookup=new(Settings,Snapshot,Settings.HiddenItems.Select(e=>Snapshot.Aliases.GetValueOrDefault(e.Id,e.Id)).ToHashSet(StringComparer.Ordinal));
            Volatile.Write(ref hidden,lookup);
        }
        return lookup.Ids.Contains(Snapshot.Aliases.GetValueOrDefault(id,id));
    }
}
// 来源可以封装配置或进程通信；汇总者隔离失败和超时，不要求同步完成。
internal interface ILauncherSource
{
    string Group {get;}
    int Order {get;}
    int Limit(SourceContext context);
    TimeSpan Timeout(SourceContext context);
    Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext context,CancellationToken token);
    bool Owns(LauncherItem item);
    Task ExecuteAsync(LauncherItem item,SourceContext context,CancellationToken token);
}
internal abstract class LauncherSource(string group,int order,string prefix):ILauncherSource
{
    public string Group=>group;
    public int Order=>order;
    public virtual TimeSpan Timeout(SourceContext context)=>TimeSpan.FromSeconds(2);
    public abstract int Limit(SourceContext context);
    public bool Owns(LauncherItem item)=>item.Id.StartsWith(prefix,StringComparison.Ordinal);
    public abstract Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext context,CancellationToken token);
    public abstract Task ExecuteAsync(LauncherItem item,SourceContext context,CancellationToken token);
    protected static Task<IReadOnlyList<LauncherItem>> Rows(IEnumerable<LauncherItem> rows)=>Task.FromResult<IReadOnlyList<LauncherItem>>(rows.ToArray());
}
internal sealed class ApplicationSource(ILauncherExecutor executor,Action<string> used):LauncherSource(LauncherGroups.Applications,1,"app:")
{
    public override int Limit(SourceContext c)=>c.Settings.AppRows*(c.Settings.Width switch{LauncherWidth.Compact=>6,LauncherWidth.Wide=>9,_=>7});
    internal static LauncherItem Item(IndexedApp app,string group)=>new(app.Id,LauncherItemKind.App,group,app.Name.Name,Strings.Launcher_ApplicationSubtitle,new("app",app.Icon));
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(c.Query.Length==0){
            var home=c.Snapshot.Apps.Where(a=>!c.Hidden(a.Id)&&c.Usage.ContainsKey(a.Id)).OrderByDescending(a=>c.Usage[a.Id].LastUsed).Take(Limit(c)).Select(a=>Item(a,LauncherGroups.Recent)).ToList();
            var byId=c.Snapshot.Apps.ToDictionary(a=>a.Id);var pinned=new HashSet<string>();foreach(var id in c.Settings.PinnedApps){
                var item = byId.TryGetValue(c.Snapshot.Aliases.GetValueOrDefault(id,id),out var app)
                    ? Item(app,LauncherGroups.Pinned) : c.ResolveCommand?.Invoke(id);
                if(item!=null && pinned.Add(item.Id))home.Add(item with { Group=LauncherGroups.Pinned });
            }
            return Rows(home);
        }
        var hits=new List<(IndexedApp App,int Tier,NameMatch Match)>();
        var aliases=c.Settings.AppAliases.ToDictionary(a=>a.AppId,a=>a.Aliases);
        foreach(var app in c.Snapshot.Apps){
            if(c.Hidden(app.Id))continue;
            token.ThrowIfCancellationRequested();
            int tier=4;
            if(aliases.TryGetValue(app.Id,out var names))foreach(var name in names){
                if(name.Equals(c.Query,StringComparison.OrdinalIgnoreCase)){tier=0;break;}
                if(name.StartsWith(c.Query,StringComparison.OrdinalIgnoreCase))tier=1;
            }
            // 从已有快照里的包标识识别命令名；普通打开、图标和提权操作仍指向同一应用。
            if(tier>1 && app.Packaged &&
                (c.Query.Equals("wt",StringComparison.OrdinalIgnoreCase) || c.Query.Equals("wt.exe",StringComparison.OrdinalIgnoreCase)) &&
                (app.Launch.Equals(WindowsLauncherActionPlatform.TerminalId,StringComparison.OrdinalIgnoreCase) ||
                 app.Launch.Equals(WindowsLauncherActionPlatform.TerminalPreviewId,StringComparison.OrdinalIgnoreCase)))
                tier=1;
            var display=app.Name.Match(c.Query);
            if(tier<2){hits.Add((app,tier,new(0,display?.Spans??[])));continue;}
            if(display!=null){hits.Add((app,2,display));continue;}
            NameMatch? best=null;
            foreach(var name in app.SecondaryNames)if(name.Match(c.Query) is {} match&&(best==null||match.Score>best.Score))best=match;
            // 次要名字的偏移不属于显示名，不能作为标题高亮。
            if(best!=null)hits.Add((app,3,best with{Spans=[]}));
        }
        return Rows(hits.OrderBy(x => x.Tier)
            .ThenByDescending(x => x.Match.Band)
            .ThenByDescending(x => c.Usage.GetValueOrDefault(x.App.Id)?.Count ?? 0)
            .ThenByDescending(x => x.Match.Score)
            .ThenByDescending(x => c.Usage.GetValueOrDefault(x.App.Id)?.LastUsed ?? DateTimeOffset.MinValue)
            .ThenBy(x => x.App.Name.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Limit(c)).Select(x => Item(x.App, Group) with { Highlights = x.Match.Spans }));
    }
    public override async Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token){
        var app=c.Snapshot.Apps.FirstOrDefault(a=>a.Id==item.Id)??throw new InvalidOperationException(Strings.Launcher_AppMissing);
        await executor.OpenAsync(app.Launch,app.Packaged,token).ConfigureAwait(false);used(app.Id);
    }
}
internal abstract class EntrySource(string group,int order,string prefix):LauncherSource(group,order,prefix)
{
    public override int Limit(SourceContext c)=>3;
    protected abstract SearchEntry[] Entries(SourceContext c);
    internal virtual SearchEntry[] ListEntries(SourceContext c)=>Entries(c);
    protected virtual NameMatch? Match(SearchEntry entry,string query)=>entry.Name.Match(query);
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){
        token.ThrowIfCancellationRequested();if(c.Query.Length==0)return Rows([]);
        return Rows(Entries(c).Where(e=>!c.Hidden(e.Id)).Select(e=>(Entry:e,Match:Match(e,c.Query))).Where(x=>x.Match!=null).OrderByDescending(x=>x.Match!.Score).Take(Limit(c)).Select(x=>new LauncherItem(x.Entry.Id,x.Entry.Kind,Group,x.Entry.Name.Name,x.Entry.Subtitle,new(x.Entry.Glyph),x.Match!.Spans)));
    }
}
internal sealed class FavoriteSource(ILauncherExecutor executor):EntrySource(LauncherGroups.Favorites,2,"favorite:")
{
    protected override SearchEntry[] Entries(SourceContext c)=>c.Snapshot.Favorites;
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>executor.OpenAsync(item.Id[9..],false,token);
}
internal sealed class NoteSource(Func<INoteStore?> notes) : LauncherSource(LauncherGroups.Notes,3,"note:")
{
    public override int Limit(SourceContext c) => 3;
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Rows((notes()?.Search(c.Query,Limit(c)) ?? []).Select(m => new LauncherItem("note:"+m.Note.Id,
            LauncherItemKind.Note,Group,m.Note.Title.Length == 0 ? Strings.Memo_Untitled : m.Note.Title,m.Snippet,new("note"),m.TitleHighlights)));
    }
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token) => Task.CompletedTask;
}
internal sealed class CommandSource(ILauncherExecutor executor, Func<bool>? memoEnabled=null, Func<bool>? screenshotEnabled=null, Func<string,bool>? enabled=null):EntrySource(LauncherGroups.Commands,4,"command:")
{
    internal static volatile bool RecordingAvailable;
    static readonly SearchEntry Library, Json, Memo, MemoNew, Rename, Screenshot, DelayScreenshot, RecentFiles, Record;
    internal static readonly SearchName TimerName;
    static readonly SearchName EnglishRename, EnglishScreenshot, EnglishDelay, EnglishRecent, EnglishRecord, EnglishMemoNew;
    static CommandSource()
    {
        var table = new PinyinTable();
        TimerName = table.CreateLocalized(Strings.PowerTimer_PanelTitle, Strings.Simplified(nameof(Strings.PowerTimer_PanelTitle)));
        Library = new("command:app-library", LauncherItemKind.Command, table.CreateLocalized(Strings.Module_AppLibrary_Name, Strings.Simplified(nameof(Strings.Module_AppLibrary_Name))), "Pane", "app");
        Json = new("command:json", LauncherItemKind.Command, table.CreateLocalized(Strings.Module_Json_Name, Strings.Simplified(nameof(Strings.Module_Json_Name))), "Pane", "braces");
        Memo = new("command:memo", LauncherItemKind.Command, table.Create("备忘录"), "Pane", "note");
        // 198：「备忘录」只打开，「新建备忘录」打开并新建一条（设计加）
        MemoNew = new("command:memo-new", LauncherItemKind.Command, table.CreateLocalized(Strings.Memo_NewTitle,
            Strings.Simplified(nameof(Strings.Memo_NewTitle))), "Pane", "note-new");
        EnglishMemoNew = table.Create("new memo");
        Rename = new("rename", LauncherItemKind.Command, table.CreateLocalized(Strings.Launcher_CommandRename,
            Strings.Simplified(nameof(Strings.Launcher_CommandRename))), Strings.Launcher_CommandSubtitle, "pencil");
        Screenshot = new("screenshot", LauncherItemKind.Command, table.CreateLocalized(Strings.Screenshot_Title,
            Strings.Simplified(nameof(Strings.Screenshot_Title))), "Pane", "scissors");
        EnglishRename = table.Create("rename");
        EnglishScreenshot = table.Create("screenshot");
        DelayScreenshot = new("delay-screenshot", LauncherItemKind.Command, table.CreateLocalized(Strings.Tray_DelayScreenshot,
            Strings.Simplified(nameof(Strings.Tray_DelayScreenshot))), "Pane", "timer");
        EnglishDelay = table.Create("delay");
        RecentFiles = new("recent-files", LauncherItemKind.Command, table.CreateLocalized(Strings.Launcher_CommandRecentFiles,
            Strings.Simplified(nameof(Strings.Launcher_CommandRecentFiles))), Strings.Launcher_CommandSubtitle, "history");
        EnglishRecent = table.Create("recent");
        Record = new("record-screen", LauncherItemKind.Command, table.CreateLocalized(Strings.Screenshot_Record,
            Strings.Simplified(nameof(Strings.Screenshot_Record))), "Pane", "video");
        EnglishRecord = table.Create("record");
    }
    protected override SearchEntry[] Entries(SourceContext c) => [
        ..c.Snapshot.Commands.Where(e => e.Id != "rename" && (e.Id != "command:clipboard" || enabled?.Invoke("clipboard") != false)).Select(LocalizeCommand),
        ..(enabled?.Invoke("rename") != false ? new[] {Rename} : []),
        ..(enabled?.Invoke("launcher") != false ? new[] {RecentFiles} : []),
        ..(enabled?.Invoke("app-library") == true ? new[] {Library} : []),
        ..(enabled?.Invoke("json") == true ? new[] {Json} : []),
        ..(memoEnabled?.Invoke() == true ? new[] { Memo, MemoNew } : []),
        ..(screenshotEnabled?.Invoke() == true ? RecordingAvailable ? new[] { Screenshot, DelayScreenshot, Record } : [Screenshot, DelayScreenshot] : [])];
    static SearchEntry LocalizeCommand(SearchEntry entry)
    {
        string title = entry.Id switch
        {
            "command:lock" => Strings.Launcher_CommandLock,
            "command:sleep" => Strings.Launcher_CommandSleep,
            "command:restart" => Strings.Launcher_CommandRestart,
            "command:shutdown" => Strings.Launcher_CommandShutdown,
            "command:recycle" => Strings.Launcher_CommandEmptyRecycleBin,
            "command:clipboard" => Strings.Launcher_CommandClipboard,
            "command:settings" => Strings.Launcher_CommandSettings,
            _ => entry.Name.Name
        };
        return entry with { Name = entry.Name.WithDisplayName(title), Subtitle = entry.Id is "command:clipboard" or "command:settings" ? "Pane" : Strings.Launcher_CommandSubtitle };
    }
    protected override NameMatch? Match(SearchEntry entry, string query)
    {
        if (base.Match(entry, query) is {} title) return title;
        var english = entry.Id switch { "rename" => EnglishRename, "screenshot" => EnglishScreenshot, "delay-screenshot" => EnglishDelay, "recent-files" => EnglishRecent, "record-screen" => EnglishRecord, "command:memo-new" => EnglishMemoNew, _ => null };
        return english?.Match(query) is {} alias ? alias with { Spans = [] } : null;
    }
    // TODO(design): 关机、重启由 LauncherView 在调用 ExecuteAsync 前确认（沿用 013）。
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>executor.CommandAsync(item.Id[8..],token);
}
internal sealed class FileSource(ILauncherFiles files,ILauncherExecutor executor,Func<IFileSearch?>? recentFiles=null):LauncherSource(LauncherGroups.Files,3,"file:")
{
    public override int Limit(SourceContext c)=>c.Settings.FileRows;
    public override TimeSpan Timeout(SourceContext c)=>c.Query.Length == 0 ? base.Timeout(c) : TimeSpan.FromMilliseconds(150);
    public override async Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(c.Query.Length == 0 && c.Settings.HomeRecentFiles && recentFiles?.Invoke() is {} service)
        {
            var recent = await service.RecentAsync(FileCategory.All,100,token).ConfigureAwait(false);
            return new LauncherFileRows(recent.Items.Take(Limit(c)).Select(hit => Item(hit, LauncherGroups.RecentFiles, null)).ToArray(), recent.Total);
        }
        if(c.Query.Length<2)return [];
        try{var rows=await files.SearchAsync(c.Query,Limit(c),token).WaitAsync(Timeout(c),token).ConfigureAwait(false);return new LauncherFileRows(rows.Take(Limit(c)).ToArray(),rows is LauncherFileRows page?page.Total:rows.Count);}catch(TimeoutException){return [];}
    }
    internal static LauncherItem Item(FileHit hit, string group, IReadOnlyList<TextSpan>? highlights)
    {
        bool folder = hit.Category == FileCategory.Folder;
        return new("file:"+hit.Path, folder ? LauncherItemKind.Folder : LauncherItemKind.File, group, hit.Name,
            Path.GetDirectoryName(hit.Path) ?? "", new(folder ? "folder" : "doc"), highlights);
    }
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>executor.OpenAsync(item.Id[5..],false,token);
}
internal sealed class CalculationSource(ILauncherExecutor executor):LauncherSource(LauncherGroups.Calculation,0,"calc:")
{
    public override int Limit(SourceContext c)=>1;
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){token.ThrowIfCancellationRequested();var value=Calculator.Calc(c.Query);return Rows(value==null?[]:[new("calc:"+value,LauncherItemKind.Calculation,Group,value,c.Query+" =",new("equal"))]);}
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>executor.CopyAsync(item.Id[5..],token);
}
internal sealed class AiSource:LauncherSource
{
    public AiSource():base(LauncherGroups.Ai,5,"ai:"){}
    public override int Limit(SourceContext c)=>2;
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){
        token.ThrowIfCancellationRequested();return Rows(c.Query.Length==0?[]:[new("ai:translate",LauncherItemKind.Ai,Group,string.Format(Strings.Launcher_TranslateQuery, (object?)(c.Query)),Strings.Launcher_TranslateDescription,new("translate")),new("ai:ask",LauncherItemKind.Ai,Group,string.Format(Strings.Launcher_AskQuery, (object?)(c.Query)),Strings.Launcher_AskDescription,new("ai"),Hotkey:"Tab")]);
    }
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>throw new NotSupportedException(item.Id);
}
internal sealed class WebSource(ILauncherExecutor executor):LauncherSource(LauncherGroups.Web,6,"web:")
{
    public override int Limit(SourceContext c)=>2;
    public override Task<IReadOnlyList<LauncherItem>> SearchAsync(SourceContext c,CancellationToken token){
        token.ThrowIfCancellationRequested();if(c.Query.Length==0)return Rows([]);var rows=new List<LauncherItem>();int space=c.Query.IndexOf(' ');
        if(space>0&&c.Settings.SearchEngines.FirstOrDefault(e=>string.Equals(e.Keyword,c.Query[..space],StringComparison.OrdinalIgnoreCase)) is {} engine)Add(engine,c.Query[(space+1)..].Trim());
        Add(LauncherSearch.DefaultEngine(c.Settings),c.Query);return Rows(rows);
        void Add(SearchEngine engine,string text)=>rows.Add(new("web:"+LauncherSearch.BuildUrl(engine,text),LauncherItemKind.Web,Group,Strings.FormatName(Strings.Launcher_SearchQuery, engine.Label, text),engine.Label,new("search")));
    }
    public override Task ExecuteAsync(LauncherItem item,SourceContext c,CancellationToken token)=>executor.OpenAsync(item.Id[4..],false,token);
}
