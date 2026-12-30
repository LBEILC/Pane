using Pane.Localization;
using System.Runtime.InteropServices;
using Pane.Contracts;
namespace Pane.Services.Launcher;

internal sealed record EverythingPage(IReadOnlyList<FileHit> Items,int Total);
internal interface IEverythingIpc
{
    Task<EverythingPage> QueryAsync(string query,int offset,int count,int sort,CancellationToken token,int timeoutMs=3000);
}
internal sealed class EverythingIpc:IEverythingIpc
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl,CharSet=CharSet.Unicode)]
    internal delegate void Row([MarshalAs(UnmanagedType.LPWStr)]string name,[MarshalAs(UnmanagedType.LPWStr)]string folder,int isFolder,long size,long modified);
    [DllImport("Pane.Native.dll",CharSet=CharSet.Unicode,CallingConvention=CallingConvention.Cdecl)]
    static extern int PaneEverythingPage(string query,int offset,int count,int sort,Row row,out int total,int timeoutMs,Microsoft.Win32.SafeHandles.SafeWaitHandle cancel,[Out]int[] info);
    internal delegate int PageEndpoint(string query,int offset,int count,int sort,Row row,out int total,int timeoutMs,Microsoft.Win32.SafeHandles.SafeWaitHandle cancel,int[] info);
    readonly PageEndpoint endpoint;
    internal EverythingIpc(PageEndpoint? endpoint=null){this.endpoint=endpoint??PaneEverythingPage;}
    static void CheckResult(int result){
        if(result==-2)throw new TimeoutException(Strings.Launcher_EverythingTimeout);
        if(result!=1)throw new FileSearchUnavailableException(result==0?Strings.Launcher_EverythingNotRunning:Strings.Launcher_EverythingUnavailable);
    }
    static readonly object logLock=new();
    static void Log(int[] info,int result,long elapsed){
        string name=info[0] switch{1=>"EVERYTHING_TASKBAR_NOTIFICATION",2=>"EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)",_=>"-"};
        string status=result switch{1=>"success",0=>"not-running",-2=>"timeout",_=>"rejected"};
        try{lock(logLock){
            var directory=Path.Combine(Pane.Hosting.RuntimeMode.Current.DataDirectory,"logs");
            Directory.CreateDirectory(directory);
            var file=Path.Combine(directory,"everything.log");
            if(File.Exists(file)&&new FileInfo(file).Length>=65536)File.Move(file,file+".old",true);
            File.AppendAllText(file,$"{DateTime.UtcNow:O} class={name} version={string.Join(".",info[1..])} result={status} elapsedMs={elapsed}\n");
        }}catch(IOException){}catch(UnauthorizedAccessException){}
    }
    public async Task<EverythingPage> QueryAsync(string query,int offset,int count,int sort,CancellationToken token,int timeoutMs=3000)
    {
        var work=Task.Run(()=>{
            token.ThrowIfCancellationRequested();
            var items=new List<FileHit>();
            Row row=(name,folder,isFolder,size,date)=>{
                DateTimeOffset? modified=null;
                if(date>0&&date<=2650467743999999999)modified=DateTimeOffset.FromFileTime(date);
                items.Add(new(Path.Combine(folder,name),name,FileSearch.Category(name,isFolder!=0),isFolder!=0||size<0?null:size,modified));
            };
            var clock=System.Diagnostics.Stopwatch.StartNew();
            int[] info=new int[5];
            int result=endpoint(query,offset,count,sort,row,out int total,timeoutMs,token.WaitHandle.SafeWaitHandle,info);GC.KeepAlive(row);
            token.ThrowIfCancellationRequested();
            Log(info,result,clock.ElapsedMilliseconds);
            CheckResult(result);
            return new EverythingPage(items,total);
        },token);
        return await work.WaitAsync(token).ConfigureAwait(false);
    }
}
internal sealed class FileSearch(IEverythingIpc ipc,ILauncherExecutor executor,Func<string,CancellationToken,Task>? openFile=null, Func<SearchMemory?>? memory=null, RecentFiles? recentFiles=null, Func<FileHabits?>? habits=null):IFileSearch
{
    readonly RecentFiles recent = recentFiles ?? new();
    public Task<FilePage> RecentAsync(FileCategory category, int max, CancellationToken cancellationToken)
        => recent.ReadAsync(category, max, cancellationToken);
    internal static readonly IReadOnlyDictionary<FileCategory,string> Extensions=new Dictionary<FileCategory,string>{
        [FileCategory.Document]="doc docx odt rtf wps pages",
        [FileCategory.Spreadsheet]="xls xlsx xlsm csv ods et numbers",
        [FileCategory.Presentation]="ppt pptx odp dps key",
        [FileCategory.Pdf]="pdf",
        [FileCategory.Text]="txt md markdown log json xml yaml yml toml ini cfg conf c cpp h hpp cs js mjs ts tsx jsx py java go rs rb php html htm css scss sql sh ps1 bat cmd",
        [FileCategory.Image]="jpg jpeg png gif bmp webp svg ico tif tiff heic avif psd",
        [FileCategory.Video]="mp4 mkv mov avi wmv flv webm m4v m2ts",
        [FileCategory.Audio]="mp3 wav flac aac m4a ogg wma opus",
        [FileCategory.Archive]="zip rar 7z tar gz bz2 xz tgz iso cab",
        [FileCategory.Program]="exe msi lnk appx msix"
    };
    static readonly Dictionary<string,FileCategory> categories=Extensions.SelectMany(p=>p.Value.Split(' ').Select(e=>new KeyValuePair<string,FileCategory>("."+e,p.Key))).ToDictionary(StringComparer.OrdinalIgnoreCase);
    internal static FileCategory Category(string name,bool folder)=>folder?FileCategory.Folder:categories.GetValueOrDefault(Path.GetExtension(name),FileCategory.All);
    internal static string Filter(string text,FileCategory category)=>category switch{
        FileCategory.All=>text,
        FileCategory.Folder=>"<"+text+"> folder:",
        _=>"<"+text+"> file: ext:"+Extensions[category].Replace(' ',';')
    };
    internal static string Restrict(string text, IReadOnlyList<string>? extensions, bool foldersOnly)
    {
        if (foldersOnly) return Filter(text, FileCategory.Folder);
        if (extensions == null) return text;
        string list = string.Join(';',extensions.Where(ValidExtension).Distinct(StringComparer.OrdinalIgnoreCase));
        return list.Length == 0 ? Filter(text,FileCategory.Folder) : $"<{text}> <folder:|<file: ext:{list}>>";
    }
    internal static bool ValidExtension(string ext) => ext.Length > 0 && ext.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '+');

    sealed class RankedPages(string key, string[] ids, FileRanking.Head head)
    {
        internal readonly string Key = key;
        internal readonly string[] Ids = ids;
        internal readonly long Created = Environment.TickCount64;
        internal readonly FileRanking.Head Head = head;
        internal readonly HashSet<string> Paths = head.Items.Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        internal int NextOffset = head.Items.Length, NextRaw;
    }
    RankedPages? cached;

    async Task<EverythingPage> RankedPage(string text, Func<string,string> filter, string? near, int offset, int count, CancellationToken token)
    {
        string query = filter(text), key = query + "\n" + near;
        var ids = memory?.Invoke()?.FileIds(text) ?? [];
        var pages = Volatile.Read(ref cached);
        if (pages == null || pages.Key != key || !pages.Ids.SequenceEqual(ids) || Environment.TickCount64 - pages.Created >= 30000)
        {
            var head = await FileRanking.HeadAsync(ipc,text,filter,ids,token,3000,false,
                near: near, opened: habits?.Invoke()?.Current).ConfigureAwait(false);
            pages = new(key,ids,head);
            Volatile.Write(ref cached,pages);
        }
        var h = pages.Head;
        var items = h.Items.Skip(offset).Take(count).ToList();
        if (items.Count == count || offset >= h.Total) return new(items,h.Total);
        int logical = h.Items.Length, raw = 0;
        lock (pages)
        {
            if (offset >= pages.NextOffset) (logical,raw) = (pages.NextOffset,pages.NextRaw);
        }
        while (raw < h.Total && items.Count < count)
        {
            int take = (int)Math.Clamp((long)offset - logical + count - items.Count, 1, 300);
            var batch = await ipc.QueryAsync(query,raw,take,14,token).ConfigureAwait(false);
            if (batch.Items.Count == 0) break;
            foreach (var hit in batch.Items)
            {
                raw++;
                if (pages.Paths.Contains(hit.Path)) continue;
                if (logical++ >= offset) items.Add(FileRanking.Highlight(hit,text));
                if (items.Count == count) break;
            }
        }
        lock (pages) { if (logical >= pages.NextOffset) (pages.NextOffset,pages.NextRaw) = (logical,raw); }
        return new(items,h.Total);
    }
    // 和启动器文件结果共用名字的直接匹配规则；路径命中不高亮文件名。
    internal static IReadOnlyList<TextSpan>? Highlights(string name,string query){
        int index=name.IndexOf(query,StringComparison.OrdinalIgnoreCase);
        return index<0?null:[new(index,query.Length)];
    }
    internal Func<string,FileHit?> FolderProbe {get;set;}=ReadFolder;
    static FileHit? ReadFolder(string path)
    {
        var directory=new DirectoryInfo(path);
        if(!directory.Exists)return null;
        return new(path,directory.Name,FileCategory.Folder,null,directory.LastWriteTimeUtc);
    }
    async Task<FileHit?> FindFolderAsync(string text,CancellationToken token)
    {
        if(text.Length>=2&&text[0]=='"'&&text[^1]=='"')text=text[1..^1];
        if(OpenTargetService.LocalPath(text) is not {} path)return null;
        path=Path.TrimEndingDirectorySeparator(path);
        try{
            return await Task.Run(()=>FolderProbe(path),token)
                .WaitAsync(TimeSpan.FromMilliseconds(300),token).ConfigureAwait(false);
        }catch(Exception e) when(e is TimeoutException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){
            return null;
        }
    }
    public async Task<FilePage> SearchAsync(FileQuery query,int offset,int count,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(string.IsNullOrWhiteSpace(query.Text))return new([],0,null);
        var text=query.Text.Trim();
        var folder=await FindFolderAsync(text,cancellationToken).ConfigureAwait(false);
        var search=folder==null?text:$"parent:\"{folder.Path}\"";
        bool includeFolder=folder!=null&&offset==0&&count>0;
        int childOffset=folder==null?offset:Math.Max(0,offset-1);
        int childCount=includeFolder?count-1:count;
        EverythingPage page;
        bool rank = folder == null && query.Sort == FileSort.Relevance && FileRanking.Plain(text);
        string Restricted(string q) => Restrict(q,query.Extensions,query.FoldersOnly);
        string Filtered(string q) => Filter(Restricted(q),query.Category);
        try{
            page = rank ? await RankedPage(text,Filtered,query.Near,offset,count,cancellationToken).ConfigureAwait(false)
                : await ipc.QueryAsync(Filtered(search),childOffset,childCount,query.Sort==FileSort.Modified?14:1,cancellationToken).ConfigureAwait(false);
        }
        catch(TimeoutException){throw new FileSearchUnavailableException(Strings.Launcher_EverythingTimeout);}
        IReadOnlyDictionary<FileCategory,int>? counts=null;
        if(offset==0){
            var pending=CountsAsync(Restricted(search),query.Category,page.Total);
            if(pending.IsCompletedSuccessfully)counts=pending.Result;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if(folder!=null){
            IReadOnlyList<FileHit> items=includeFolder?[folder,..page.Items]:page.Items;
            return new(items,page.Total+1,counts,folder.Path);
        }
        return new(rank ? page.Items : page.Items.Select(hit=>hit with{Highlights=Highlights(hit.Name,text)}).ToArray(),page.Total,counts);
    }
    readonly object countsLock=new();
    CancellationTokenSource? countsBudget;
    string? countsText;DateTime countsAt;Task<IReadOnlyDictionary<FileCategory,int>?>? countsTask;
    internal Task<IReadOnlyDictionary<FileCategory,int>?> CountsAsync(string text,FileCategory selected,int total)
    {
        lock(countsLock){
            if(countsText==text&&DateTime.UtcNow-countsAt<TimeSpan.FromSeconds(3)&&countsTask!=null)return countsTask;
            countsBudget?.Cancel();countsBudget=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            countsText=text;countsAt=DateTime.UtcNow;return countsTask=CountCore(text,selected,total,countsBudget);
        }
    }
    async Task<IReadOnlyDictionary<FileCategory,int>?> CountCore(string text,FileCategory selected,int total,CancellationTokenSource budget)
    {
        // 数量异步计算，首屏不等待；只保留最近关键词三秒内的结果。
        
        try{
            var result=new Dictionary<FileCategory,int>();
            result[selected]=total;
            foreach(var category in Enum.GetValues<FileCategory>()){
                if(category==selected)continue;
                try{result[category]=(await ipc.QueryAsync(Filter(text,category),0,0,1,budget.Token,150).ConfigureAwait(false)).Total;}
                catch(TimeoutException){}
                catch(OperationCanceledException) when(budget.IsCancellationRequested){break;}
            }
            return result;
        }catch(Exception e) when(e is OperationCanceledException or FileSearchUnavailableException){return null;}
        finally{lock(countsLock){if(ReferenceEquals(countsBudget,budget))countsBudget=null;}budget.Dispose();}
    }
    public Task<FilePreview> PreviewAsync(FileHit hit,CancellationToken token)=>FilePreviewReader.ReadAsync(hit,token);
    public Task OpenAsync(string path,CancellationToken token)=>openFile!=null?openFile(path,token):executor.OpenAsync(path,false,token);
    public Task RevealAsync(string path,CancellationToken token)=>executor.RevealAsync(path,token);
}
