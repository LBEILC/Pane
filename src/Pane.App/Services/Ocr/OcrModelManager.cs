using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;

namespace Pane.Services.Ocr;

internal sealed class OcrModelManager : IOcrModelManager,IDisposable
{
    readonly string install,data,engine;
    readonly Action<Action> dispatch;
    readonly Func<string?,Task> save;
    readonly Func<string,long> free;
    readonly OcrCatalog catalog;
    readonly OcrDownload download;
    readonly HttpClient client;
    readonly SemaphoreSlim gate=new(1,1);
    readonly object sync=new();
    readonly CancellationTokenSource lifetime=new();
    readonly OcrHost host;
    CancellationTokenSource? operation;
    CancellationTokenSource? reading;
    long lastProgress;
    string selected;
    volatile OcrModelState state;
    public OcrModelState State=>state;
    public IReadOnlyList<OcrPackInfo> Packs {get;}
    public string DefaultDirectory {get;}
    public event EventHandler? Changed;
    internal int? ProcessId=>host.ProcessId;
    internal OcrModelManager(string data,string install,Action<Action> dispatch,Func<string?,Task> save,
        OcrCatalog? catalog=null,Func<OcrArchive,Uri[]>? sources=null,HttpMessageHandler? handler=null,
        Func<string,long>? free=null,TimeSpan? idle=null,TimeSpan? timeout=null,string? defaultDirectory=null)
    {
        this.data=OcrFiles.Local(data);this.install=OcrFiles.Local(install);this.dispatch=dispatch;this.save=save;
        this.catalog=catalog??OcrCatalog.Product;
        this.free=free??(path=>new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace);
        DefaultDirectory=defaultDirectory??Path.Combine(this.data,"ocr-models");selected=DefaultDirectory;
        engine=Path.Combine(this.install,"ocr-engine",this.catalog.Version);
        Packs=[this.catalog.Info];
        client=new(handler??new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}){Timeout=TimeSpan.FromMinutes(3)};
        download=new(client,sources??(a=>a.Urls),sources!=null);
        host=new(idle??TimeSpan.FromSeconds(30),timeout??TimeSpan.FromSeconds(45));
        try {Exclusive(()=>{Recover();return true;});}catch(OcrModelException){}
        state=Inspect(selected,CancellationToken.None);
    }
    internal void Apply(OcrSettings options)
    {
        if(options.Engine==OcrEngineKind.System){lock(sync)reading?.Cancel();host.Stop();}
        string target=options.ModelDirectory??DefaultDirectory;
        lock(sync) {
            if(operation!=null || OcrFiles.Same(target,selected)) return;
            reading?.Cancel();host.Stop();selected=target;Publish(Inspect(target,CancellationToken.None));
        }
    }
    OcrModelState Inspect(string directory,CancellationToken ct)
    {
        var basic=new OcrModelState(OcrModelStatus.NotInstalled,directory,OcrFiles.Same(directory,DefaultDirectory));
        try {
            Validate(directory,false);
            if(!Directory.Exists(Path.GetPathRoot(directory)) || !Directory.Exists(directory) && WasInstalled(directory))
                return basic with {Status=OcrModelStatus.Missing,Version=catalog.Version};
            string? slot=OcrFiles.Active(directory);
            if(slot==null) {
                return basic;
            }
            bool valid=catalog.Compatible && OcrFiles.Valid(slot,catalog.Models,ct) && OcrFiles.Valid(engine,catalog.Engine,ct,true);
            return basic with {Status=valid?OcrModelStatus.Ready:OcrModelStatus.Damaged,Version=catalog.Version,
                ModelBytes=Bytes(slot,catalog.Models),EngineBytes=Bytes(engine,catalog.Engine)};
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) {
            return basic with {Status=OcrModelStatus.Damaged,Error=e.Message};
        }
    }
    static long Bytes(string directory,OcrArchive archive)
    {
        if(!Directory.Exists(directory))return 0;
        using var dirs=new OcrFiles();dirs.DirectoryLock(directory);
        return archive.Files.Sum(m=>{try{using var f=OcrFiles.Read(Path.Combine(directory,m.Name));return f.Length;}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){return 0L;}});
    }
    string Cache=>Path.Combine(data,"ocr-cache");
    string EngineOwner=>engine+".owner";
    string EnginePending=>Path.Combine(Cache,"delete-"+catalog.Engine.Hash);
    bool OwnsEngine()
    {
        try {
            using var dirs=new OcrFiles();dirs.DirectoryLock(Path.GetDirectoryName(engine)!);
            using var file=OcrFiles.Read(EngineOwner);using var reader=new StreamReader(file);
            return file.Length==64 && reader.ReadToEnd()==catalog.Engine.Hash;
        }catch(FileNotFoundException){return false;}catch(DirectoryNotFoundException){return false;}
    }
    // 清理记录先于活动标记换名写入。重启只能根据本服务留下的匹配标记删除所属文件。
    void Recover()
    {
        if(!Directory.Exists(Cache))return;
        try {
            using var dirs=new OcrFiles();dirs.DirectoryLock(Cache);
            foreach(var record in Directory.EnumerateFiles(Cache,"retire-*.txt")) {
                try{FinishRetired(record);}catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){}
            }
            string pending=EnginePending;
            if(File.Exists(pending) && OwnsEngine()){
                OcrFiles.Clean(engine,catalog.Engine);
                if(!catalog.Engine.Files.Any(m=>File.Exists(Path.Combine(engine,m.Name)))){File.Delete(EngineOwner);File.Delete(pending);}
            }
            if(File.Exists(engine+".repair") && OwnsEngine()){
                using var parent=new OcrFiles();parent.DirectoryLock(Path.GetDirectoryName(engine)!);
                string id;
                using(var journal=OcrFiles.Read(engine+".repair")){
                    if(journal.Length!=32)return;
                    using var reader=new StreamReader(journal);id=reader.ReadToEnd();
                }
                if(!Guid.TryParseExact(id,"N",out _))return;
                string backup=engine+"."+id;
                if(Directory.Exists(backup)){
                    using(var check=new OcrFiles())check.DirectoryLock(backup);
                    if(!Directory.Exists(engine))Directory.Move(backup,engine);
                    else if(OcrFiles.Valid(engine,catalog.Engine,CancellationToken.None,true))OcrFiles.Clean(backup,catalog.Engine);
                }
                File.Delete(engine+".repair");
            }
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){}
    }
    long FinishRetired(string record)
    {
        string root,id;
        using(var file=OcrFiles.Read(record)){
            if(file.Length>65536)return 0;
            using var reader=new StreamReader(file);
            root=Validate(reader.ReadLine()??"",false);
            id=reader.ReadLine()??"";
        }
        if(!Guid.TryParseExact(id,"N",out _))return 0;
        using var dirs=new OcrFiles();dirs.DirectoryLock(root);
        string marker=OcrFiles.Marker+".delete-"+id,slot=Path.Combine(root,id);
        if(OcrFiles.Active(root,marker)!=slot){
            File.Delete(record);return 0;
        }
        long bytes=OcrFiles.Clean(slot,catalog.Models);
        if(!catalog.Models.Files.Any(m=>File.Exists(Path.Combine(slot,m.Name)))){
            File.Delete(Path.Combine(root,marker));File.Delete(record);
        }
        return bytes;
    }
    bool WasInstalled(string root)
    {
        try {
            using var scope=new OcrFiles();scope.DirectoryLock(Cache);
            using var file=OcrFiles.Read(Path.Combine(Cache,"installed"));using var reader=new StreamReader(file);
            return file.Length<65536 && OcrFiles.Same(reader.ReadToEnd(),root);
        } catch(IOException){return false;}
    }
    void Remember(string? root)
    {
        // 这是可重建的缺盘提示缓存。活动标记和设置才是事务提交点。
        if(root==null && !Directory.Exists(Cache))return;
        try {WriteReceipt(root);}catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
    }
    void WriteReceipt(string? root)
    {
        using var dirs=new OcrFiles();dirs.DirectoryLock(Cache,true);
        string path=Path.Combine(Cache,"installed"),tmp=Path.Combine(Cache,Guid.NewGuid().ToString("N"));
        try {
            using(var file=OcrFiles.Write(tmp)){file.Write(System.Text.Encoding.UTF8.GetBytes(root??""));file.Flush(true);}
            File.Move(tmp,path,true);
        } finally {File.Delete(tmp);}
    }
    void Publish(OcrModelState value)
    {
        state=value;
        dispatch(()=>Changed?.Invoke(this,EventArgs.Empty));
    }
    void Progress(OcrModelStatus status,long done,long total)
    {
        long now=Environment.TickCount64;
        if(state.Status==status && now-lastProgress<250) return;
        lastProgress=now;Publish(state with {Status=status,Done=done,Total=total,Error=null});
    }
    string Validate(string target,bool nested)
    {
        target=OcrFiles.Local(target);
        bool portable=OcrFiles.Same(target,DefaultDirectory);
        if(OcrFiles.Same(target,Path.GetPathRoot(target)!) ||
            !portable && (OcrFiles.Inside(target,install) || OcrFiles.Inside(install,target)) ||
            new[]{Environment.SpecialFolder.Windows,Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86}
                .Select(f=>Environment.GetFolderPath(f)).Where(s=>s.Length!=0).Any(s=>OcrFiles.Inside(target,s)))
            throw new IOException(Strings.Settings_Ocr_FolderSystem);
        if(nested && !OcrFiles.Same(target,selected) && (OcrFiles.Inside(target,selected) || OcrFiles.Inside(selected,target)))
            throw new IOException(Strings.Settings_Ocr_FolderNested);
        return target;
    }
    void Space(string target,long required)
    {
        if(free(target)<required+(8L<<20)) throw new IOException(string.Format(Strings.Settings_Ocr_ErrorNoSpace,$"{(required>>20)+8} MiB"));
    }
    void CheckWritable(string target)
    {
        string path=target;
        while(!Directory.Exists(path)){
            if(File.Exists(path))throw new IOException(Strings.Settings_Ocr_FolderNoAccess);
            path=Path.GetDirectoryName(path)??throw new DirectoryNotFoundException();
        }
        using var dirs=new OcrFiles();dirs.DirectoryLock(path,false,true);
    }
    OcrFolderCheck Check(string target,CancellationToken ct)
    {
        try {
            ct.ThrowIfCancellationRequested();target=Validate(target,true);CheckWritable(target);
            var slot=OcrFiles.Active(target);
            if(slot!=null && catalog.Compatible && OcrFiles.Valid(slot,catalog.Models,ct)) return new(target,OcrFolderVerdict.HasPack,free(target),catalog.Version);
            Space(target,catalog.Models.Expanded);
            return new(target,OcrFolderVerdict.Usable,free(target));
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) {
            return new(target,OcrFolderVerdict.Unusable,0,Problem:e is UnauthorizedAccessException?Strings.Settings_Ocr_FolderNoAccess:e.Message);
        }
    }
    public Task<OcrFolderCheck> CheckFolderAsync(string? folder,CancellationToken ct)=>Task.Run(()=>{
        if(folder==null)return Check(DefaultDirectory,ct);
        try {
            var path=Validate(folder,false);
            return Check(OcrFiles.Active(path)!=null || OcrFiles.Same(path,DefaultDirectory)?path:Path.Combine(path,"Pane OCR"),ct);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) {
            return new(folder,OcrFolderVerdict.Unusable,0,Problem:e.Message);
        }
    },ct);
    public void Cancel(){lock(sync)operation?.Cancel();}
    // Windows 命名互斥量随持有线程或进程退出释放。整个异步操作在同一个后台线程取得和归还所有权。
    static T Exclusive<T>(Func<T> action)
    {
        using var mutex=new Mutex(false,@"Local\Pane.Ocr.Assets.1");
        try {if(!mutex.WaitOne(0))throw new OcrModelException(Strings.Ocr_FallbackBusy);}
        catch(AbandonedMutexException){ }
        try{return action();}finally{mutex.ReleaseMutex();}
    }
    async Task<T> Change<T>(Func<CancellationToken,Task<T>> action,CancellationToken ct)
    {
        CancellationTokenSource current;
        lock(sync) {
            if(operation!=null) throw new OcrModelException(Strings.Settings_Ocr_Verifying);
            operation=current=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
            reading?.Cancel();
        }
        try {
            host.Stop();
            await gate.WaitAsync(current.Token).ConfigureAwait(false);
            try {
                return await Task.Run(()=>Exclusive(()=>{
                    using var cache=new OcrFiles();
                    if(Directory.Exists(Cache))cache.DirectoryLock(Cache);
                    var result=action(current.Token).GetAwaiter().GetResult();
                    Publish(Inspect(selected,CancellationToken.None));return result;
                }),current.Token).ConfigureAwait(false);
            } finally {gate.Release();}
        } catch(OperationCanceledException){Publish(Inspect(selected,CancellationToken.None));throw;}
        catch(Exception e) {
            var after=Inspect(selected,CancellationToken.None);
            string reason=e is UnauthorizedAccessException?Strings.Settings_Ocr_FolderNoAccess:e.Message;
            Publish(after with {Status=after.Status==OcrModelStatus.NotInstalled?OcrModelStatus.Failed:after.Status,Error=reason});
            throw new OcrModelException(reason,e);
        } finally {lock(sync){operation=null;current.Dispose();}}
    }
    public async Task DownloadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(state.Status==OcrModelStatus.Ready &&
            (await Task.Run(()=>Inspect(selected,ct),ct).ConfigureAwait(false)).Status==OcrModelStatus.Ready)return;
        await Change(Install,ct).ConfigureAwait(false);
    }
    async Task<bool> Install(CancellationToken token)
    {
        if(!catalog.Compatible)throw new PlatformNotSupportedException($"Pane {catalog.MinimumPane}+ (x64)");
        var target=Validate(selected,false);
        if(Inspect(target,token).Status==OcrModelStatus.Ready)return true;
        string? old=OcrFiles.Active(target);
        bool needModel=old==null || !OcrFiles.Valid(old,catalog.Models,token);
        bool needEngine=!OcrFiles.Valid(engine,catalog.Engine,token,true);
        var requirements=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        void Reserve(string root,long size){string drive=Path.GetPathRoot(root)!;requirements[drive]=requirements.GetValueOrDefault(drive)+size;}
        if(needEngine){CheckWritable(Path.GetDirectoryName(engine)!);Reserve(engine,catalog.Engine.Expanded);Reserve(Cache,catalog.Engine.Length);}
        if(needModel){CheckWritable(target);Reserve(target,catalog.Models.Expanded);Reserve(Cache,catalog.Models.Length);}
        foreach(var pair in requirements)Space(pair.Key,pair.Value);
        using var cache=new OcrFiles();cache.DirectoryLock(Cache,true,true);
        long total=(needEngine?catalog.Engine.Length:0)+(needModel?catalog.Models.Length:0);
        Progress(OcrModelStatus.Downloading,0,total);
        string? engineZip=needEngine?await download.Fetch(catalog.Engine,Cache,n=>Progress(OcrModelStatus.Downloading,n,total),token):null;
        string? modelZip=needModel?await download.Fetch(catalog.Models,Cache,n=>Progress(OcrModelStatus.Downloading,(needEngine?catalog.Engine.Length:0)+n,total),token):null;
        Progress(OcrModelStatus.Verifying,0,0);
        using var roots=new OcrFiles();roots.DirectoryLock(target,true);
        string stage=Path.Combine(target,Guid.NewGuid().ToString("N"));
        try {
            if(modelZip!=null) OcrDownload.Extract(catalog.Models,modelZip,stage,token);
            if(engineZip!=null) InstallEngine(engineZip,token);
            token.ThrowIfCancellationRequested();
            if(modelZip!=null){OcrFiles.Activate(target,stage);if(old!=null)OcrFiles.Clean(old,catalog.Models);}
            Remember(target);
        } finally {if(OcrFiles.Active(target)!=stage)OcrFiles.Clean(stage,catalog.Models);}
        foreach(var part in new[]{engineZip,modelZip}.OfType<string>()){File.Delete(part);File.Delete(part+".etag");}
        return true;
    }
    void InstallEngine(string zip,CancellationToken ct)
    {
        string parent=Path.GetDirectoryName(engine)!;
        using var dirs=new OcrFiles(); dirs.DirectoryLock(parent,true,true);
        string id=Guid.NewGuid().ToString("N"),stage=Path.Combine(parent,id),backup=engine+"."+id;
        bool replaced=false;
        try {
            OcrDownload.Extract(catalog.Engine,zip,stage,ct);
            ct.ThrowIfCancellationRequested();
            File.Delete(EnginePending);
            if(!OwnsEngine()){
                if(Directory.Exists(engine) && Directory.EnumerateFileSystemEntries(engine).Any())throw OcrCatalog.Bad();
                using var marker=OcrFiles.Write(EngineOwner);
                marker.Write(System.Text.Encoding.ASCII.GetBytes(catalog.Engine.Hash));marker.Flush(true);
            }
            if(Directory.Exists(engine)) {
                using(var check=new OcrFiles())check.DirectoryLock(engine);
                using(var journal=OcrFiles.Write(engine+".repair")){
                    journal.Write(System.Text.Encoding.ASCII.GetBytes(id));journal.Flush(true);
                }
                try {Directory.Move(engine,backup);replaced=true;}
                catch {File.Delete(engine+".repair");throw;}
            }
            try {Directory.Move(stage,engine);}
            catch {if(replaced){Directory.Move(backup,engine);File.Delete(engine+".repair");}throw;}
            if(replaced){OcrFiles.Clean(backup,catalog.Engine);File.Delete(engine+".repair");}
        } finally {OcrFiles.Clean(stage,catalog.Engine);}
    }
    public Task MoveAsync(string? directory,OcrMoveMode mode,CancellationToken ct)=>Change(async token=>{
        string before=selected;
        var check=Check(directory??DefaultDirectory,token);
        string target=check.Directory;
        if(check.Verdict==OcrFolderVerdict.Unusable)throw new IOException(check.Problem);
        if(OcrFiles.Same(before,target))return true;
        string? old=null;
        if(Directory.Exists(before)) {
            try {old=OcrFiles.Active(Validate(before,false));}
            catch(Exception e) when(mode!=OcrMoveMode.Migrate && e is IOException or InvalidDataException or UnauthorizedAccessException){}
        }
        bool ready=old!=null && OcrFiles.Valid(old,catalog.Models,token);
        if(mode==OcrMoveMode.Reuse && check.Verdict!=OcrFolderVerdict.HasPack ||
            mode==OcrMoveMode.Migrate && (!ready || check.Verdict==OcrFolderVerdict.HasPack) ||
            mode==OcrMoveMode.Switch && (ready || check.Verdict==OcrFolderVerdict.HasPack))throw OcrCatalog.Bad();
        string? stage=null;
        string? previousTarget=OcrFiles.Active(target);
        try {
            if(mode==OcrMoveMode.Migrate) {
                long done=0;Progress(OcrModelStatus.Moving,0,catalog.Models.Expanded);
                using var paths=new OcrFiles();paths.DirectoryLock(old!);paths.DirectoryLock(target,true);
                stage=Path.Combine(target,Guid.NewGuid().ToString("N"));paths.DirectoryLock(stage,true);
                foreach(var member in catalog.Models.Files) {
                    using var input=OcrFiles.Read(Path.Combine(old!,member.Name));
                    using var output=OcrFiles.Write(Path.Combine(stage,member.Name));
                    OcrDownload.Copy(input,output,member,token,n=>Progress(OcrModelStatus.Moving,done+=n,catalog.Models.Expanded));
                }
                token.ThrowIfCancellationRequested();OcrFiles.Activate(target,stage);
            }
            token.ThrowIfCancellationRequested();
            await save(OcrFiles.Same(target,DefaultDirectory)?null:target).ConfigureAwait(false);
            selected=target;
            Remember(mode==OcrMoveMode.Switch?null:target);
            if(mode==OcrMoveMode.Migrate) Retire(before,old!);
        } finally {
            if(stage!=null && selected!=target){
                if(OcrFiles.Active(target)==stage){
                    if(previousTarget!=null)OcrFiles.Activate(target,previousTarget);
                    else File.Delete(Path.Combine(target,OcrFiles.Marker));
                }
                OcrFiles.Clean(stage,catalog.Models);
            }
        }
        return true;
    },ct);
    long Retire(string root,string slot)
    {
        using var paths=new OcrFiles();paths.DirectoryLock(root);
        if(OcrFiles.Active(root)!=slot)throw OcrCatalog.Bad();
        string marker=Path.Combine(root,OcrFiles.Marker),id=Path.GetFileName(slot);
        string record=Path.Combine(Cache,"retire-"+Guid.NewGuid().ToString("N")+".txt");
        using(var file=OcrFiles.Write(record)){
            file.Write(System.Text.Encoding.UTF8.GetBytes(root+"\n"+id));file.Flush(true);
        }
        File.Move(marker,marker+".delete-"+id);
        return FinishRetired(record);
    }
    public Task<long> DeleteAsync(CancellationToken ct)=>Change(token=>{
        token.ThrowIfCancellationRequested();
        long bytes=0;
        var slot=Directory.Exists(selected)?OcrFiles.Active(Validate(selected,false)):null;
        if(slot!=null)bytes=Retire(selected,slot);
        string pending=EnginePending;
        if(OwnsEngine()){
            using(var marker=OcrFiles.Write(pending,true))marker.Flush(true);
            bytes+=OcrFiles.Clean(engine,catalog.Engine);
            if(!catalog.Engine.Files.Any(m=>File.Exists(Path.Combine(engine,m.Name)))){File.Delete(EngineOwner);File.Delete(pending);}
        }
        if(Directory.Exists(Cache)){
            using var dirs=new OcrFiles();dirs.DirectoryLock(Cache);
            foreach(var archive in new[]{catalog.Engine,catalog.Models}){
                string part=Path.Combine(Cache,archive.Name+"."+archive.Hash+".part");
                foreach(var file in new[]{part,part+".etag"}){
                    try{long size;using(var input=OcrFiles.Read(file))size=input.Length;File.Delete(file);bytes+=size;}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
                }
            }
        }
        Remember(null);
        return Task.FromResult(bytes);
    },ct);
    internal async Task<(OcrRecognitionResult? Result,OcrFallback Reason,string? Detail)> TryRead(ScreenshotImage image,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock(sync) if(operation!=null)return(null,OcrFallback.Busy,null);
        if(!gate.Wait(0))return(null,OcrFallback.Busy,null);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,lifetime.Token);
        try {
            lock(sync) {
                if(operation!=null)return(null,OcrFallback.Busy,null);
                reading=linked;
            }
            var current=state;
            if(current.Status is OcrModelStatus.Damaged or OcrModelStatus.Missing){
                current=Inspect(selected,ct);
                if(current!=state)Publish(current);
            }
            if(current.Status!=OcrModelStatus.Ready) return(null,current.Status switch {
                OcrModelStatus.Missing=>OcrFallback.Missing,OcrModelStatus.Damaged=>OcrFallback.Damaged,
                OcrModelStatus.Verifying or OcrModelStatus.Moving or OcrModelStatus.Downloading=>OcrFallback.Busy,
                _=>OcrFallback.NotInstalled},current.Error);
            try {
                var result=await Task.Run(()=>Exclusive(()=>{
                    var slot=OcrFiles.Active(current.Directory)??throw new FileNotFoundException();
                    return host.Read(image,engine,slot,catalog,linked.Token).GetAwaiter().GetResult();
                }),linked.Token).ConfigureAwait(false);
                return(result,OcrFallback.None,null);
            } catch(OcrModelException){return(null,OcrFallback.Busy,null);}
            catch(OperationCanceledException) when(!ct.IsCancellationRequested && !lifetime.IsCancellationRequested) {
                return(null,OcrFallback.Busy,null);
            } catch(OperationCanceledException){throw;}
            catch(Exception e) {
                ct.ThrowIfCancellationRequested();
                var after=Inspect(selected,ct);Publish(after);
                if(after.Status==OcrModelStatus.Missing)return(null,OcrFallback.Missing,Strings.Settings_Ocr_Missing);
                if(after.Status==OcrModelStatus.Damaged)return(null,OcrFallback.Damaged,Strings.Settings_Ocr_Damaged);
                return(null,OcrFallback.Failed,e switch {
                    TimeoutException=>new TimeoutException().Message,
                    System.ComponentModel.Win32Exception error=>error.Message,
                    EndOfStreamException=>new EndOfStreamException().Message,
                    InvalidDataException=>Strings.Settings_Ocr_ErrorVerify,
                    _=>Strings.Ocr_FallbackFailed});
            }
        } finally {lock(sync)reading=null;gate.Release();}
    }
    public void Dispose(){lock(sync){lifetime.Cancel();operation?.Cancel();}host.Dispose();client.Dispose();}
}
