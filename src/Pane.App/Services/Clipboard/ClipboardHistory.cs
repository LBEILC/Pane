using Pane.Localization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Settings;
namespace Pane.Services.Clipboard;

internal sealed record ClipboardContent(string? Text=null, string[]? Files=null, byte[]? Png=null,
    string Program="", string Source="", string? Icon=null, bool Exclude=false,
    int? History=null, int? Cloud=null, bool Own=false, RichFormats? Formats=null, bool Screenshot=false,
    string? WindowTitle=null);
internal interface IClipboardSource : IDisposable
{
    event Action<ClipboardContent>? Captured;
    void Start();
    void Stop();
}
internal interface IClipboardWriter
{
    Task WriteReceived(ClipEntry entry,RichFormats? formats,CancellationToken ct)=>throw new NotSupportedException();
    Task PasteAsync(ClipEntry entry,bool plainText,nint target,CancellationToken token);
    Task PasteAsync(ClipEntry entry,bool plainText,nint target,CancellationToken token,RichFormats? formats)=>PasteAsync(entry,plainText,target,token);
}
internal interface IClipboardImages
{
    (int Width,int Height) Save(byte[] png,string full,string thumbnail);
    (int Width,int Height)? Thumbnail(string path,string thumbnail)=>null;
}
internal sealed record StoredClip(ClipEntry Entry,string Fingerprint,string? FormatId=null, ClipReplica? Replica=null, string? SyncHash=null)
{
    // 与 Files、FileItems 同序，只在本机索引里保存。
    public long[]? FileWriteTimes { get; init; }
    /// <summary>复制时带的来源标记（任务 200 6.1 / 11.2）。只在本机索引和导出数据中保留，不进同步记录。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ClipSourceMarkers Markers { get; init; }

    // 后台补扫原地写入的敏感识别结果（仅在 ClipboardHistory.sync 锁内读写），避免 5 万条补扫克隆 5 万份 ClipEntry/StoredClip。
    ClipSensitivity? liveSensitivity;
    bool hasLiveSensitivity;

    [JsonIgnore]
    internal ClipSensitivity? EffectiveSensitivity => hasLiveSensitivity ? liveSensitivity : Entry.Sensitivity;

    internal void SetLiveSensitivity(ClipSensitivity? value)
    {
        liveSensitivity = value;
        hasLiveSensitivity = true;
    }

    internal StoredClip MaterializeForStorage() =>
        !hasLiveSensitivity || ReferenceEquals(liveSensitivity, Entry.Sensitivity)
            ? this
            : this with { Entry = Entry with { Sensitivity = liveSensitivity } };
}
internal sealed record ClipboardIndex(int Version,ClipTag[] Tags,StoredClip[] Entries, ClipLedger? Ledger=null);
[JsonSerializable(typeof(ClipboardIndex))]
[JsonSerializable(typeof(StoredClip[]))]
internal partial class ClipboardJson:JsonSerializerContext { }

internal static partial class ClipboardClassifier
{
    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex Hex();
    [GeneratedRegex(@"^(rgb|rgba)\(\s*([0-9]{1,3})\s*,\s*([0-9]{1,3})\s*,\s*([0-9]{1,3})(?:\s*,\s*(0|1|0?\.\d+|1\.0+))?\s*\)$",RegexOptions.IgnoreCase)]
    private static partial Regex Rgb();
    [GeneratedRegex(@"\b(class|public|private|return|function|const|let|var|if|for|while|def|import)\b")]
    private static partial Regex Keyword();
    public static ClipKind Classify(string value)
    {
        string s=value.Trim();
        if(!s.Any(char.IsWhiteSpace)&&Uri.TryCreate(s,UriKind.Absolute,out var uri)&&uri.Scheme is "http" or "https"&&uri.Host.Length>0)return ClipKind.Link;
        var m=Rgb().Match(s);
        if(Hex().IsMatch(s)||m.Success&&Enumerable.Range(2,3).All(i=>int.Parse(m.Groups[i].Value)<=255)&&m.Groups[5].Success==m.Groups[1].Value.Equals("rgba",StringComparison.OrdinalIgnoreCase))return ClipKind.Color;
        // 宁可少判：多行、缩进、关键字，再加成对花括号和分号，或 Python 冒号块。
        if(s.Contains('\n')&&value.Split('\n').Any(l=>l.StartsWith("    ")||l.StartsWith('\t'))&&Keyword().IsMatch(s)&&
            (s.Contains('{')&&s.Contains('}')&&s.Contains(';')||s.Split('\n')[0].TrimEnd().EndsWith(':')))return ClipKind.Code;
        return ClipKind.Text;
    }
    public static bool Allowed(ClipboardContent c,ClipboardSettings s)=>!c.Own&&
        !(s.HonorExcludeMarker&&(c.Exclude||c.History==0||c.Cloud==0))&&
        !s.ExcludedPrograms.Contains(c.Program,StringComparer.OrdinalIgnoreCase);
}

internal sealed partial class ClipboardHistory:IClipboardHistory,IDisposable
{
    readonly object sync=new();
    readonly SettingsStore settings;
    readonly IClipboardSource source;
    readonly IClipboardWriter writer;
    readonly IClipboardImages images;
    readonly string directory,index;
    readonly List<StoredClip> entries=[];
    readonly AutoResetEvent signal=new(false);
    readonly ManualResetEvent shutdown=new(false);
    readonly Thread persistence;
    readonly ClipboardLog log;
    readonly IClipboardStorage storage;
    readonly HashSet<string> pendingThumbnails=new(StringComparer.OrdinalIgnoreCase);
    readonly List<Task> thumbnailTasks=[];
    string? storageProblem;
    public string? StorageProblem {get{lock(sync)return storageProblem;}}
    bool stopping,dirty;
    readonly object lifecycle=new();
    bool listening;
    public int StorageFailures {get;private set;}
    public Task Ready {get;}
    public event EventHandler? Changed;
    public ClipboardHistory(SettingsStore settings,IClipboardSource source,IClipboardWriter writer,IClipboardImages images,IClipboardStorage? storage=null)
    {
        this.settings=settings;this.source=source;this.writer=writer;this.images=images;
        directory=Path.Combine(settings.DirectoryPath,"clipboard");index=Path.Combine(directory,"history.json");
        this.storage=storage??new ClipboardStorage();log=new(settings.DirectoryPath);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);Ready=ready.Task;
        persistence=new Thread(()=>{
            try{
                lock(settings.StorageSync){
                Directory.CreateDirectory(directory);
                StoredClip[] loaded;
                lock(sync){var state=this.storage.LoadIndex(index);ledger=state.Ledger??new();tags.AddRange(state.Tags);loaded=state.Entries;entries.AddRange(loaded);imageDirectory=StorageLocation.Resolve(settings).Path;Trim();if(entries.Count!=loaded.Length)Schedule();}
                lock (sync) RestoreFileStates();
                log.Write("loaded",count:loaded.Length);
                try{Cleanup(loaded,true);}catch(Exception e){log.Write("cleanup-failed",e,"startup-cleanup");}
                source.Captured+=Capture;settings.Changed+=SettingsChanged;SettingsChanged(this,EventArgs.Empty);
                CloudLink.History=this; CloudLink.Wake?.Invoke();
                ready.SetResult();
                }
            }catch(Exception e){log.Write("load-failed",e,"load");ready.SetException(e);return;}
            PersistLoop();
        }){IsBackground=true,Name="Pane clipboard storage"};
        persistence.Start();
    }
    void SettingsChanged(object? sender,EventArgs e)
    {
        // 停止监听会等待回调退出，不可持有回调所需的历史锁。
        lock(lifecycle){
            bool enabled=settings.Current.Clipboard.Enabled;
            if(enabled!=listening){if(enabled)source.Start();else source.Stop();listening=enabled;}
            if(enabled)lock(sync){int count=entries.Count;Trim();if(entries.Count!=count)Schedule();}
        }
        Changed?.Invoke(this,EventArgs.Empty);
    }
    public IReadOnlyList<ClipEntry> Snapshot(){lock(sync)return entries.Select(DisplayEntry).OrderByDescending(e=>e.Pinned).ThenByDescending(e=>e.CopiedAt).ToArray();}
    internal void Capture(ClipboardContent content)
    {
        var s=settings.Current.Clipboard;if(!s.Enabled||!ClipboardClassifier.Allowed(content,s))return;
        ClipKind kind;string fingerprint;
        if(content.Files is {Length:>0}){if(!s.RecordFiles)return;kind=ClipKind.Files;fingerprint="f:"+Hash(Encoding.UTF8.GetBytes(string.Join('\0',content.Files)));}
        else if(content.Png is {Length:>0}){if(!s.RecordImages)return;kind=ClipKind.Image;fingerprint="i:"+Hash(content.Png);}
        else if(!string.IsNullOrEmpty(content.Text)){if(!s.RecordText)return;kind=ClipboardClassifier.Classify(content.Text);fingerprint="t:"+Hash(Encoding.UTF8.GetBytes(content.Text));}
        else return;
        CloudLink.LocalCopy();
        lock(sync){
            if(stopping||!settings.Current.Clipboard.Enabled)return;
            var now=CloudLink.Time.GetUtcNow();
            string? activeOwner=ActiveOwner;
            string? hash=kind==ClipKind.Image ? (activeOwner!=null ? ClipboardPixels.Hash(content.Png!) : null) : fingerprint[2..];
            if (kind!=ClipKind.Files && activeOwner!=null && hash!=null && MoveEcho(activeOwner,hash,now,content,s.Dedupe && s.DedupeScope==ClipDedupeScope.History))
            {
                Schedule(false);
            }
            else
            {
                var formatId=fingerprint.StartsWith("t:",StringComparison.Ordinal)?content.Formats?.Save(directory):null;
                var markers=SourceMarkersOf(content);
                var owner=kind == ClipKind.Files && (content.Exclude || content.History == 0 || content.Cloud == 0)
                    ? null : CaptureOwner(content.Program,kind);
                var match = s.Dedupe ? FindDuplicate(s.DedupeScope, kind, fingerprint, hash, owner, now, content) : null;
                if (match != null)
                {
                    var entry = match.Entry;
                    if (kind == ClipKind.Image && !File.Exists(entry.ContentPath))
                        entry = SaveCapturedImage(entry, content.Png!);
                    var mergedMarkers = match.Markers | markers;
                    var existingSens = match.EffectiveSensitivity;
                    var updatedSensitivity = mergedMarkers != match.Markers && existingSens?.Manual != false
                        ? null : existingSens;
                    entries[entries.IndexOf(match)] = match with
                    {
                        Replica = match.Replica?.Copied(now), Fingerprint = fingerprint, SyncHash = hash, FormatId = formatId,
                        FileWriteTimes = kind == ClipKind.Files ? null : match.FileWriteTimes,
                        Markers = mergedMarkers,
                        Entry = entry with { CopiedAt = now, Rich = formatId != null, FileItems = null,
                            Source = content.Screenshot ? content.Source : entry.Source,
                            WindowTitle = content.WindowTitle ?? entry.WindowTitle,
                            Sensitivity = updatedSensitivity }
                    };
                    if (updatedSensitivity == null) EnqueuePendingSensitive(entry.Id);
                }
                else {
                    string id=Guid.NewGuid().ToString("N");
                    var entry = new ClipEntry(id,kind,kind==ClipKind.Image?null:content.Text,kind==ClipKind.Files?content.Files?.ToArray():null,
                        null,null,null,content.Source,content.Icon==null?null:new("app",content.Icon),now,false){Rich=formatId!=null,WindowTitle=content.WindowTitle};
                    if (kind == ClipKind.Image) entry = SaveCapturedImage(entry, content.Png!);
                    entries.Add(new(entry,fingerprint,formatId,owner==null?null:ClipReplica.Create(owner,content.Program,now),hash){Markers=markers});
                    EnqueuePendingSensitive(id);
                    if(kind==ClipKind.Files){
                        string thumbnail=Path.Combine(imageDirectory,id+".thumb.png");
                        pendingThumbnails.Add(thumbnail);
                        thumbnailTasks.RemoveAll(t=>t.IsCompleted);
                        thumbnailTasks.Add(Task.Run(()=>CreateFileThumbnail(id,content.Files!.ToArray(),thumbnail)));
                    }
                }
                Trim();
                Schedule();
            }
        }
        Changed?.Invoke(this,EventArgs.Empty);
    }
    StoredClip? FindDuplicate(ClipDedupeScope scope, ClipKind kind, string fingerprint, string? hash, string? owner, DateTimeOffset now, ClipboardContent content)
    {
        if (scope != ClipDedupeScope.History)
        {
            var latest = entries.MaxBy(c => c.Entry.CopiedAt);
            return latest?.Fingerprint == fingerprint && latest.Replica?.Origin == null && latest.Replica?.Owner == owner &&
                (owner == null || Within(now, latest.Replica?.CopiedAt ?? latest.Entry.CopiedAt)) ? latest : null;
        }

        bool Matches(StoredClip clip)
        {
            if (clip.Replica?.Owner != owner || clip.Entry.Kind != kind) return false;
            if (clip.Replica?.Origin == null && clip.Fingerprint == fingerprint) return true;

            // 缺少本机指纹的云记录按文字或像素指纹核对。缓存路径不能标识远端文件版本。
            if (clip.Replica == null || kind == ClipKind.Files || hash == null || clip.SyncHash != hash) return false;
            if (clip.Replica.Origin == null && !clip.Fingerprint.StartsWith("cloud:", StringComparison.Ordinal)) return false;
            return kind == ClipKind.Image || clip.Entry.Text == content.Text;
        }

        return entries.Where(Matches).MaxBy(c => c.Entry.CopiedAt);
    }

    ClipEntry SaveCapturedImage(ClipEntry entry, byte[] png)
    {
        Directory.CreateDirectory(imageDirectory);
        string full = Path.Combine(imageDirectory, entry.Id + ".png");
        string thumb = Path.Combine(imageDirectory, entry.Id + ".thumb.png");
        var size = images.Save(png, full, thumb);
        downloads.Remove(entry.Id);
        return entry with { ContentPath = full, Thumbnail = new(thumb), ImageWidth = size.Width, ImageHeight = size.Height,
            Original = ClipOriginal.Local };
    }

    static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    void Trim(){var remove=entries.Where(e=>!e.Entry.Pinned&&e.Entry.Tags.Count==0).OrderByDescending(e=>e.Entry.CopiedAt).Skip(settings.Current.Clipboard.Limit).ToHashSet();entries.RemoveAll(remove.Contains);TrimImages();}
    void Schedule(bool localChange=true){dirty=true;signal.Set();if(localChange)CloudLink.Wake?.Invoke();}
    public void SetPinned(string id,bool pinned)=>Change(id,e=>e with{Pinned=pinned},true);
    void Change(string id,Func<ClipEntry,ClipEntry> update,bool pin=false){lock(sync){int i=entries.FindIndex(e=>e.Entry.Id==id);if(i<0)return;entries[i]=entries[i] with{Replica=pin?entries[i].Replica?.PinnedNow():entries[i].Replica,Entry=update(entries[i].Entry)};Trim();Schedule();}Changed?.Invoke(this,EventArgs.Empty);}
    public void Delete(string id){lock(sync){if(entries.Find(e=>e.Entry.Id==id)?.Replica is {} r && r.Owner==ActiveOwner)TrackDeletion(r);entries.RemoveAll(e=>e.Entry.Id==id);Schedule();}Changed?.Invoke(this,EventArgs.Empty);}
    public void ClearUnpinned(){lock(sync){if(ActiveOwner is {} owner)ledger.Clear[owner]=ClipReplica.Now();entries.RemoveAll(e=>!e.Entry.Pinned&&e.Entry.Tags.Count==0);Schedule();}Changed?.Invoke(this,EventArgs.Empty);}
    public Task PasteAsync(string id,bool plainText,nint targetWindow,CancellationToken cancellationToken)=>WriteEntry(id,plainText,null,targetWindow,cancellationToken);
    public Task PasteAsAsync(string id,ClipPasteAs kind,nint targetWindow,CancellationToken cancellationToken)=>WriteEntry(id,false,kind,targetWindow,cancellationToken);
    public Task CopyAsync(string id,CancellationToken cancellationToken)=>WriteEntry(id,false,null,null,cancellationToken);
    async Task WriteEntry(string id,bool plainText,ClipPasteAs? kind,nint? pasteTarget,CancellationToken cancellationToken)
    {
        if(await Resolve(id,plainText,kind,pasteTarget.HasValue,cancellationToken).ConfigureAwait(false) is not {} found)return;
        var (entry,formats)=found;
        if(kind.HasValue)entry=PasteRepresentation(entry,kind.Value);
        if(pasteTarget is {} window)
            await writer.PasteAsync(entry,plainText,window,cancellationToken,formats).ConfigureAwait(false);
        else
            await writer.WriteReceived(entry,formats,cancellationToken).ConfigureAwait(false);
        MarkDropped(id);
    }
    public void MarkDropped(string id){if(settings.Current.Clipboard.MoveToTopAfterPaste)Change(id,e=>e with{CopiedAt=DateTimeOffset.UtcNow});}
    // 粘贴、复制、拖出共用：取条目和保存的格式，远端文件只留已收到的，远端图片先下载原图。粘贴时一项都没收到返回 null（界面改为获取）
    async Task<(ClipEntry Entry,RichFormats? Formats)?> Resolve(string id,bool plainText,ClipPasteAs? kind,bool pasting,CancellationToken cancellationToken)
    {
        await Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        ClipEntry entry;RichFormats? formats=null;
        bool fetchOriginal;
        lock(sync){
            var clip=entries.First(e=>e.Entry.Id==id);entry=clip.Entry;
            fetchOriginal=clip.Replica?.Origin!=null && entry.Kind==ClipKind.Image && !plainText &&
                kind==null && !File.Exists(entry.ContentPath);
            if (clip.Replica?.Origin != null && entry.FileItems != null)
            {
                string root = ClipboardFileCache.Root(settings.DirectoryPath, StorageLocation.Resolve(settings));
                var files = new List<string>();
                foreach (var file in entry.FileItems.Where(f => f.State == ClipFileState.Ready && ClipboardFileCache.Owned(root, f)))
                {
                    try
                    {
                        using var parents = ClipFilePaths.Lock(Path.GetDirectoryName(file.LocalPath!)!);
                        using var checkedFile = ClipFilePaths.OpenSource(file.LocalPath!, true);
                        if (checkedFile.Length == file.Length) files.Add(file.LocalPath!);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (files.Count == 0)
                {
                    if (pasting) return null;
                    throw new FileNotFoundException(Strings.Files_CopyMissing);
                }
                entry = entry with { Files = files };
            }
            if(kind==null&&!plainText&&clip.FormatId!=null)formats=RichFormats.Read(directory,clip.FormatId);
        }
        if(fetchOriginal)
        {
            if(entry.Original==ClipOriginal.NotSynced)
                throw new IOException(string.Format(Strings.Clipboard_OriginalNotSynced,entry.SourceDevice??Strings.Clipboard_OtherDevice));
            var fetch=CloudLink.FetchOriginal ?? throw new IOException(Strings.Clipboard_ImageMissing);
            var result=await fetch(id,cancellationToken).ConfigureAwait(false);
            if(!result.Ok)throw new IOException(result.Error switch
            {
                "blob_expired" => Strings.Clipboard_OriginalExpired,
                "quota_exceeded" => Strings.Clipboard_OriginalQuota,
                "network" => Strings.Cloud_Error_Network,
                _ => Strings.Clipboard_ImageMissing
            });
            lock(sync)entry=entries.First(e=>e.Entry.Id==id).Entry;
        }
        if(entry.Kind==ClipKind.Image && (fetchOriginal || !pasting) && !File.Exists(entry.ContentPath))
            throw new FileNotFoundException(Strings.Clipboard_ImageMissing);
        cancellationToken.ThrowIfCancellationRequested();
        return (entry,formats);
    }
    void CreateFileThumbnail(string id,string[] files,string thumbnail)
    {
        try{
            lock(settings.StorageSync){
            lock(sync){
            pendingThumbnails.Remove(thumbnail);
            // 排队期间可能已搬移；解码只占用存储锁，快照和普通捕获仍可取得历史锁。
            thumbnail=Path.Combine(imageDirectory,Path.GetFileName(thumbnail));pendingThumbnails.Add(thumbnail);
            }
            Directory.CreateDirectory(imageDirectory);
            foreach(string path in files){
                var size=images.Thumbnail(path,thumbnail);if(size==null)continue;
                lock(sync){
                    int i=entries.FindIndex(e=>e.Entry.Id==id);
                    if(i>=0&&!stopping){entries[i]=entries[i] with{Entry=entries[i].Entry with{Thumbnail=new(thumbnail),ImageWidth=size.Value.Width,ImageHeight=size.Value.Height}};Schedule();}
                    else File.Delete(thumbnail);
                }
                break;
            }
            }
            NotifyChanged();
        }catch(Exception e){log.Write("thumbnail-failed",e,"thumbnail");}
        finally{lock(sync)pendingThumbnails.Remove(thumbnail);}
    }
    void Cleanup(StoredClip[] snapshot,bool startup=false)
    {
        lock(sync){
            var keep=entries.Concat(snapshot).SelectMany(e=>new[]{e.Entry.ContentPath,e.Entry.Thumbnail?.Path,e.Entry.SourceIcon?.ImagePath})
                .Where(p=>p!=null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            keep.UnionWith(pendingThumbnails);
            ReconcileCache(snapshot, startup);
            var formatIds=entries.Concat(snapshot).Select(c=>c.FormatId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var path in Directory.EnumerateFiles(directory,"*.rich"))
                if(Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out _)&&!formatIds.Contains(Path.GetFileNameWithoutExtension(path)))File.Delete(path);
            foreach(var path in new[]{directory,imageDirectory}.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).SelectMany(Directory.EnumerateFiles)){
                string extension=Path.GetExtension(path);
                // 用户指定的 Pane 目录可能已放了其他文件，只清理本服务生成的名称。
                if(!Path.GetDirectoryName(path)!.Equals(directory,StringComparison.OrdinalIgnoreCase)&&!StorageLocation.IsGeneratedImage(path))continue;
                if(extension.Equals(".png",StringComparison.OrdinalIgnoreCase)&&!keep.Contains(path)||startup&&extension is ".input" or ".tmp")File.Delete(path);
            }
        }
    }
    void NotifyChanged()
    {
        // 订阅方失败不能杀死保存线程，日志不记录异常消息中的用户内容。
        foreach(var handler in Changed?.GetInvocationList()??[])
            try{((EventHandler)handler)(this,EventArgs.Empty);}catch(Exception e){log.Write("notification-failed",e,"notify");}
    }
    void PersistLoop()
    {
        log.Write("loop-start");int failures=0;
        while(true){
            string step="wait";
            try{
                if(failures==0){signal.WaitOne();shutdown.WaitOne(200);}
                else shutdown.WaitOne(RetryDelay(failures));
                // 新捕获或新同步条目在写入同一批索引前于锁外完成识别，不拖慢复制捕获线程（6.6、第十四节）。
                bool sensitiveUpdated=ProcessPendingSensitivity();
                step="snapshot";
                ClipboardIndex? snapshot;
                lock(settings.StorageSync){
                lock(sync){snapshot=dirty?StorageIndex():null;dirty=false;}
                if(snapshot!=null){
                    storage.SaveIndex(index,snapshot,value=>step=value);
                    step="cleanup";Cleanup(snapshot.Entries);
                    if(failures>0)log.Write("save-recovered",count:failures);
                    failures=0;bool changed;
                    lock(sync){changed=storageProblem!=null;storageProblem=null;}
                    if(changed||sensitiveUpdated)NotifyChanged();
                }else if(sensitiveUpdated){NotifyChanged();}}
            }catch(Exception e){
                failures++;lock(sync){StorageFailures++;dirty=true;storageProblem=Problem(e,failures);}
                log.Write("save-failed",e,step,failures);NotifyChanged();
            }
            lock(sync){
                // 退出时至多完成当前尝试；失败保留旧索引，避免退出无限等待。
                if(stopping&&(!dirty||failures>0))break;
                if(dirty&&failures==0)signal.Set();
            }
        }
        log.Write("loop-exit",count:failures);
    }
    internal static int RetryDelay(int failures)=>(int)Math.Min(10000,250*Math.Pow(2,Math.Min(failures-1,6)));
    static string Problem(Exception e,int failures)
    {
        // TODO(design): 审阅其他异常的保守提示，以及从首次失败开始显示的时机。
        string reason=e switch{UnauthorizedAccessException=>Strings.Clipboard_StoragePermission,IOException when (e.HResult&0xffff) is 32 or 33=>Strings.Clipboard_StorageFileBusy,IOException=>Strings.Clipboard_StorageIoError,_=>string.Format(Strings.Clipboard_StorageProgramError, e.GetType().Name)};   // 设计审（045）：未知异常带上类型名，用户截图反馈就能定位
        return string.Format(Strings.Clipboard_StorageFailed, (object?)(reason), (object?)(failures));
    }
    public void Dispose()
    {
        try{Ready.GetAwaiter().GetResult();}finally{
            CloudLink.History=null;CloudLink.Wake?.Invoke();source.Captured-=Capture;settings.Changed-=SettingsChanged;source.Dispose();
            Task[] tasks;lock(sync){tasks=thumbnailTasks.ToArray();}
            Task.WhenAll(tasks).GetAwaiter().GetResult();
            lock(sync){stopping=true;signal.Set();shutdown.Set();}
            persistence.Join();signal.Dispose();shutdown.Dispose();
        }
    }
}
