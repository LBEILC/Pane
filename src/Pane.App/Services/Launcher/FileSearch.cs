using Pane.Localization;
using Pane.Contracts;
namespace Pane.Services.Launcher;

internal sealed class FileSearch(IFileIndex index,ILauncherExecutor executor,Func<string,CancellationToken,Task>? openFile=null, Func<SearchMemory?>? memory=null, RecentFiles? recentFiles=null):IFileSearch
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
    internal static bool ValidExtension(string ext) => ext.Length > 0 && ext.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '+');

    // 搜索记忆里这个输入选过的排最前，后面的页要跳过它们：记住上一页读到索引的第几条
    sealed class PinnedPages(FileIndexQuery query, string[] ids, FileHit[] pins, int offset, int raw)
    {
        internal readonly FileIndexQuery Query = query;
        internal readonly string[] Ids = ids;
        internal readonly FileHit[] Pins = pins;
        internal readonly HashSet<string> Paths = pins.Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        internal int NextOffset = offset, NextRaw = raw;
    }
    PinnedPages? cached;

    /// <summary>选过的排最前，其余按索引给的名次。启动器、文件窗口、对话框搜索的第一页都走这里。</summary>
    internal static async Task<(FileIndexPage Page, FileHit[] Pins)> HeadAsync(IFileIndex index, FileIndexQuery query, string[] ids, int count, CancellationToken token)
    {
        var page = await index.QueryAsync(query,0,count,token).ConfigureAwait(false);
        if (page.Building && page.Total == 0) throw new FileSearchUnavailableException(string.Format(Strings.Launcher_FileIndexBuilding,index.Status.Items));
        FileHit[] pins = ids.Length == 0 ? [] : await Task.Run(() => FileRanking.Pinned(query,ids),token).ConfigureAwait(false);
        if (pins.Length == 0) return (page,pins);
        var paths = pins.Select(h => h.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = pins.Concat(page.Items.Where(h => !paths.Contains(h.Path))).Take(count).ToArray();
        return (page with { Items = items, Total = Math.Max(page.Total,items.Length) },pins);
    }

    async Task<FileIndexPage> PageAsync(FileIndexQuery query, string[] ids, int offset, int count, CancellationToken token)
    {
        if (offset == 0)
        {
            var (first,pins) = await HeadAsync(index,query,ids,count,token).ConfigureAwait(false);
            Volatile.Write(ref cached,pins.Length == 0 ? null : new(query,ids,pins,pins.Length,0));
            return first;
        }
        var pages = Volatile.Read(ref cached);
        if (pages == null || !pages.Query.Equals(query) || !pages.Ids.SequenceEqual(ids))
        {
            FileHit[] pins = ids.Length == 0 ? [] : await Task.Run(() => FileRanking.Pinned(query,ids),token).ConfigureAwait(false);
            if (pins.Length == 0) return await index.QueryAsync(query,offset,count,token).ConfigureAwait(false);
            pages = new(query,ids,pins,pins.Length,0);
            Volatile.Write(ref cached,pages);
        }
        var items = pages.Pins.Skip(offset).Take(count).ToList();
        int logical = pages.Pins.Length, raw = 0;
        lock (pages) if (offset >= pages.NextOffset) (logical,raw) = (pages.NextOffset,pages.NextRaw);
        while (true)
        {
            int take = (int)Math.Clamp((long)offset - logical + count - items.Count + pages.Pins.Length,1,300);
            var batch = await index.QueryAsync(query,raw,take,token).ConfigureAwait(false);
            foreach (var hit in batch.Items)
            {
                if (items.Count == count) break;
                raw++;
                if (pages.Paths.Contains(hit.Path)) continue;
                if (logical++ >= offset) items.Add(hit);
            }
            if (items.Count == count || batch.Items.Count < take)
            {
                lock (pages) if (logical >= pages.NextOffset) (pages.NextOffset,pages.NextRaw) = (logical,raw);
                return batch with { Items = items };
            }
        }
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
        // 只给文件夹：「选择文件夹」对话框，或者对话框的文件类型里没有能认的扩展名
        var extensions=query.Extensions?.Where(ValidExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        bool foldersOnly=query.FoldersOnly||extensions is {Length:0};
        var folder=await FindFolderAsync(text,cancellationToken).ConfigureAwait(false);
        if(folder!=null)return await ListFolderAsync(folder,query,foldersOnly?[]:extensions,offset,count,cancellationToken).ConfigureAwait(false);
        bool plain=FileRanking.Plain(text);
        FileIndexQuery request=new(text,foldersOnly?FileCategory.Folder:query.Category,query.Sort,foldersOnly?null:extensions);
        var ids=plain&&query.Sort==FileSort.Relevance?memory?.Invoke()?.FileIds(text)??[]:[];
        var page=await PageAsync(request,ids,offset,count,cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var counts=page.Counts;
        if(foldersOnly){
            int folders=counts[FileCategory.Folder];
            counts=Enum.GetValues<FileCategory>().ToDictionary(c=>c,c=>c is FileCategory.All or FileCategory.Folder?folders:0);
            if(query.Category is not (FileCategory.All or FileCategory.Folder))return new([],0,counts);
        }
        return new(page.Items.Select(hit=>plain?FileRanking.Highlight(hit,text):hit with{Highlights=Highlights(hit.Name,text)}).ToArray(),page.Total,counts);
    }

    // 关键词是完整的文件夹路径：直接列这个文件夹，不经过索引。翻页用第一页时列出的结果
    sealed record Listing(string Path,FileHit[] Items);
    Listing? listing;
    async Task<FilePage> ListFolderAsync(FileHit folder,FileQuery query,string[]? extensions,int offset,int count,CancellationToken token)
    {
        var current=Volatile.Read(ref listing);
        if(offset==0||current==null||!current.Path.Equals(folder.Path,StringComparison.OrdinalIgnoreCase)){
            current=new(folder.Path,await Task.Run(()=>ReadChildren(folder.Path,token),token).ConfigureAwait(false));
            Volatile.Write(ref listing,current);
        }
        var children=current.Items.Where(hit=>extensions==null||hit.Category==FileCategory.Folder||extensions.Contains(Path.GetExtension(hit.Name).TrimStart('.'),StringComparer.OrdinalIgnoreCase)).ToArray();
        var counts=Enum.GetValues<FileCategory>().ToDictionary(c=>c,_=>0);
        foreach(var hit in children)if(hit.Category!=FileCategory.All)counts[hit.Category]++;
        counts[FileCategory.All]=children.Length;
        var shown=query.Category==FileCategory.All?children:children.Where(hit=>hit.Category==query.Category);
        var ordered=(query.Sort==FileSort.Modified?shown.OrderByDescending(hit=>hit.Modified):shown.OrderBy(hit=>hit.Name,StringComparer.OrdinalIgnoreCase)).ToArray();
        return new(ordered.Prepend(folder).Skip(offset).Take(count).ToArray(),ordered.Length+1,counts,folder.Path);
    }
    static FileHit[] ReadChildren(string path,CancellationToken token)
    {
        var items=new List<FileHit>();
        foreach(var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*",new EnumerationOptions{AttributesToSkip=0,IgnoreInaccessible=true})){
            token.ThrowIfCancellationRequested();
            items.Add(FileRanking.Hit(entry));
        }
        return items.ToArray();
    }
    public Task<FilePreview> PreviewAsync(FileHit hit,CancellationToken token)=>FilePreviewReader.ReadAsync(hit,token);
    public Task OpenAsync(string path,CancellationToken token)=>openFile!=null?openFile(path,token):executor.OpenAsync(path,false,token);
    public Task RevealAsync(string path,CancellationToken token)=>executor.RevealAsync(path,token);
}
