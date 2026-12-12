using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Pane.Contracts;
using Pane.Services.Ocr;
using Pane.Settings;

namespace Pane.Ocr.Tests;

internal static class Program
{
    internal static void Check(bool yes,string what){if(!yes)throw new InvalidOperationException(what);}
    static async Task Throws<T>(Func<Task> action) where T:Exception {
        try {await action();}catch(T){return;}throw new InvalidOperationException("未收到 "+typeof(T).Name);
    }
    static async Task MainTests(string assets)
    {
        string root=Path.GetTempPath();
        string install=Path.Combine(root,"app"),data=Path.Combine(install,"data");
        Directory.CreateDirectory(install);
        var catalog=OcrCatalog.Product;
        await using var server=new AssetServer(assets);
        long disk=long.MaxValue;
        string? saved=null;bool failSave=false;
        OcrModelManager Manager(TimeSpan? timeout=null)=>new(data,install,a=>a(),s=>{
            if(failSave)throw new IOException("模拟设置提交失败");saved=s;return Task.CompletedTask;
        },sources:server.Sources,free:_=>disk,timeout:timeout);
        using var m=Manager();
        var blank=new ScreenshotImage(32,32,new byte[4096]);
        Check(m.State.Status==OcrModelStatus.NotInstalled && !Directory.Exists(data) && m.ProcessId==null,"便携空安装");
        int systemCalls=0;
        var fallback=await OcrRecognition.Read(new(blank),OcrEngineKind.Offline,m,()=>{systemCalls++;return null;},default);
        Check(fallback is {Outcome:OcrOutcome.Unavailable,Fallback:OcrFallback.NotInstalled} && systemCalls==1 && m.ProcessId==null,"未安装单次回落");
        var system=await OcrRecognition.Read(new(blank,OcrEngineKind.System),OcrEngineKind.Offline,m,()=>null,default);
        Check(system.Fallback==OcrFallback.None && m.ProcessId==null,"系统显式覆盖");
        var folder=await m.CheckFolderAsync(null,default);
        Check(folder is {Verdict:OcrFolderVerdict.Usable} && folder.Directory==m.DefaultDirectory && !Directory.Exists(data),"只读预检");
        await FileOperations.Access(m,root,server);
        string future=Path.Combine(root,"future","Pane OCR");
        await m.MoveAsync(future,OcrMoveMode.Switch,default);
        Check(saved==future && !Directory.Exists(future) && !Directory.Exists(data) && server.Requests==0,"未下载时只保存选择");
        await m.MoveAsync(null,OcrMoveMode.Switch,default);
        Check(saved==null && !Directory.Exists(m.DefaultDirectory),"恢复默认目录");
        disk=0;
        await Throws<OcrModelException>(()=>m.DownloadAsync(default));
        Check(server.Requests==0,"磁盘满预检");
        disk=long.MaxValue;server.Offline=true;
        await Throws<OcrModelException>(()=>m.DownloadAsync(default));
        server.Offline=false;server.Corrupt=true;
        await Throws<OcrModelException>(()=>m.DownloadAsync(default));
        Check(!Directory.EnumerateFiles(Path.Combine(data,"ocr-cache"),"*.part").Any(),"错哈希清理");
        server.Corrupt=false;server.Redirect=true;
        await Throws<OcrModelException>(()=>m.DownloadAsync(default));server.Redirect=false;
        var cache=Path.Combine(data,"ocr-cache");
        async Task Partial()
        {
            server.Delay=3;
            var loading=m.DownloadAsync(default);
            string part=Path.Combine(cache,catalog.Engine.Name+"."+catalog.Engine.Hash+".part");
            await Until(()=>File.Exists(part) && new FileInfo(part).Length>0);
            await Throws<OcrModelException>(()=>m.DownloadAsync(default));
            Check((await m.TryRead(blank,default)).Reason==OcrFallback.Busy,"下载与推理互斥");
            m.Cancel();await Throws<OperationCanceledException>(()=>loading);server.Delay=0;
            Check(new FileInfo(part).Length>0,"保留断点");
        }
        await Partial();
        server.Force416=true;
        await m.DownloadAsync(default);
        Check(server.Unsatisfiable>0 && m.State.Status==OcrModelStatus.Ready && m.ProcessId==null,"416 后重试且未加载引擎");
        await m.DeleteAsync(default);
        await Partial();await m.DownloadAsync(default);Check(server.Partial>0 && server.Validators>0,"206 和 If-Range 接续");
        await m.DeleteAsync(default);
        await Partial();server.IgnoreRange=true;await m.DownloadAsync(default);server.IgnoreRange=false;
        Check(m.State.Status==OcrModelStatus.Ready,"200 忽略 Range 时重写");
        await m.DeleteAsync(default);
        string complete=Path.Combine(cache,catalog.Engine.Name+"."+catalog.Engine.Hash+".part");
        File.Copy(Path.Combine(assets,catalog.Engine.Name),complete);
        File.WriteAllText(complete+".etag",server.Sources(catalog.Engine)[0].AbsoluteUri+"\n\"pack-v1\"");
        int ranges=server.Unsatisfiable;
        await m.DownloadAsync(default);Check(server.Unsatisfiable==ranges+1 && m.State.Status==OcrModelStatus.Ready,"416 已完整分片");
        await m.DeleteAsync(default);
        var updates=new List<long>();
        void WatchProgress(object? sender,EventArgs args){if(m.State.Status==OcrModelStatus.Downloading && m.State.Done>0)updates.Add(Environment.TickCount64);}
        m.Changed+=WatchProgress;server.PrimaryDown=true;server.Delay=3;
        try{await m.DownloadAsync(default);}finally{server.PrimaryDown=false;server.Delay=0;m.Changed-=WatchProgress;}
        Check(updates.Count>=2 && updates.Zip(updates.Skip(1),(a,b)=>b-a).All(ms=>ms>=249),"下载进度间隔");
        Check(m.State.Status==OcrModelStatus.Ready && m.ProcessId==null,"镜像完整安装");
        string engineDir=Path.Combine(install,"ocr-engine",catalog.Version);
        string interrupted=Guid.NewGuid().ToString("N");
        File.WriteAllText(engineDir+".repair",interrupted);
        Directory.Move(engineDir,engineDir+"."+interrupted);
        using(var recovered=Manager())Check(recovered.State.Status==OcrModelStatus.Ready &&
            Directory.Exists(engineDir) && !File.Exists(engineDir+".repair"),"引擎目录切换期间中断恢复");
        Console.WriteLine($"DOWNLOAD 200/206/416, mirror, cancellation, offline, redirect, hash, space, mutex; requests={server.Requests}");

        var source=m.State.Directory;
        var slot=OcrFiles.Active(source)!;
        string ownedModel=Path.Combine(slot,catalog.Models.Files.First(f=>f.Name.EndsWith(".onnx")).Name);
        string sentinel=Path.Combine(slot,"user.txt");File.WriteAllText(sentinel,"retain");
        string next=Path.Combine(root,"selection");Directory.CreateDirectory(next);
        var check=await m.CheckFolderAsync(next,default);
        Check(check.Directory==Path.Combine(next,"Pane OCR") && !Directory.Exists(check.Directory),"父目录解析");
        Check((await m.CheckFolderAsync(Path.Combine(source,"child"),default)).Verdict==OcrFolderVerdict.Unusable,"嵌套目录");
        Check((await m.CheckFolderAsync(install,default)).Verdict==OcrFolderVerdict.Unusable,"安装目录");
        Check((await m.CheckFolderAsync(Environment.SystemDirectory,default)).Verdict==OcrFolderVerdict.Unusable,"系统目录");
        failSave=true;await Throws<OcrModelException>(()=>m.MoveAsync(check.Directory,OcrMoveMode.Migrate,default));failSave=false;
        Check(m.State.Status==OcrModelStatus.Ready && OcrFiles.Active(check.Directory)==null && File.Exists(ownedModel),"迁移设置提交中断");
        void CancelMove(object? sender,EventArgs args){if(m.State.Status==OcrModelStatus.Moving)m.Cancel();}
        m.Changed+=CancelMove;
        try{await Throws<OperationCanceledException>(()=>m.MoveAsync(check.Directory,OcrMoveMode.Migrate,default));}
        finally{m.Changed-=CancelMove;}
        Check(m.State.Status==OcrModelStatus.Ready && OcrFiles.Active(check.Directory)==null,"迁移取消回滚");
        int before=server.Requests;
        await m.MoveAsync(check.Directory,OcrMoveMode.Migrate,default);
        Check(!File.Exists(ownedModel) && File.Exists(sentinel) && saved==check.Directory && before==server.Requests,"迁移只清理所属文件");
        var copied=Path.Combine(root,"existing");Directory.CreateDirectory(copied);
        string active=OcrFiles.Active(saved!)!,copy=Path.Combine(copied,Path.GetFileName(active));Directory.CreateDirectory(copy);
        foreach(string f in Directory.GetFiles(active))File.Copy(f,Path.Combine(copy,Path.GetFileName(f)));
        OcrFiles.Activate(copied,copy);
        Check((await m.CheckFolderAsync(copied,default)).Verdict==OcrFolderVerdict.HasPack,"完整包识别");
        await m.MoveAsync(copied,OcrMoveMode.Reuse,default);
        Check(saved==copied && Directory.Exists(active) && before==server.Requests,"原位复用");
        Directory.Move(copied,copied+".away");
        using(var restart=Manager()) {
            restart.Apply(new(ModelDirectory:copied));
            Check(restart.State is {Status:OcrModelStatus.Missing} && restart.State.Directory==copied,"缺盘保持配置");
        }
        Directory.Move(copied+".away",copied);
        await FileOperations.CrossVolume(m,copied,server.Requests,server);
        copy=OcrFiles.Active(copied)!;
        await ArchiveChecks(root,catalog);
        Console.WriteLine("FILES migration, reuse, missing, rollback, ownership, unsafe paths");
        string[] Snapshot()=>Directory.GetFiles(root,"*",SearchOption.AllDirectories).Order().Select(f=>
            Path.GetRelativePath(root,f)+"|"+new FileInfo(f).Length+"|"+File.GetLastWriteTimeUtc(f).Ticks).ToArray();
        var unchanged=Snapshot();
        await Benchmark.Run(m);
        Check(Snapshot().SequenceEqual(unchanged),"识别全程无图像、正文、日志或其他文件写入");
        var busyPage=Benchmark.Page(3840,2160,18,false);
        using(var abort=new CancellationTokenSource()){
            var reading=m.TryRead(busyPage,abort.Token);
            await Until(()=>m.ProcessId!=null);abort.Cancel();
            await Throws<OperationCanceledException>(()=>reading);Check(m.ProcessId==null,"取消回收");
        }
        using(var shortRun=Manager(TimeSpan.FromMilliseconds(10))){
            shortRun.Apply(new(ModelDirectory:copied));
            var result=await OcrRecognition.Read(new(busyPage),OcrEngineKind.Offline,shortRun,()=>null,default);
            Check(result is {Outcome:OcrOutcome.Unavailable,Fallback:OcrFallback.Failed} && shortRun.ProcessId==null,"超时回落");
        }
        var stopping=m.TryRead(busyPage,default);
        await Until(()=>m.ProcessId!=null);
        m.Apply(new(OcrEngineKind.System,copied));await stopping;
        Check(m.ProcessId==null,"停用时结束在途识别");
        m.Apply(new(OcrEngineKind.Offline,copied));
        var pending=m.TryRead(busyPage,default);
        await Until(()=>m.ProcessId!=null);
        using(var child=Process.GetProcessById(m.ProcessId!.Value))child.Kill();
        Check((await pending).Reason==OcrFallback.Failed && m.ProcessId==null,"进程崩溃回落");
        string weight=Path.Combine(copy,catalog.Models.Files.First(f=>f.Name.EndsWith(".onnx")).Name);
        using(var f=File.OpenWrite(weight))f.WriteByte(0xff);
        Check((await m.TryRead(blank,default)).Reason==OcrFallback.Damaged && m.ProcessId==null,"篡改模型回落");
        await m.DownloadAsync(default);
        var heldPath=Path.Combine(OcrFiles.Active(copied)!,catalog.Models.Files[0].Name);
        using(var held=File.Open(heldPath,FileMode.Open,FileAccess.Read,FileShare.Read)){
            var freed=await m.DeleteAsync(default);
            Check(freed==catalog.Engine.Expanded+catalog.Models.Expanded-held.Length && File.Exists(heldPath),"锁定文件释放量");
        }
        using(var retry=Manager()){retry.Apply(new(ModelDirectory:copied));}
        Check(!File.Exists(heldPath),"下次启动清理占用文件");
        using(var exiting=Manager()){
            exiting.Apply(new(ModelDirectory:copied));await exiting.DownloadAsync(default);
            var warm=await exiting.TryRead(blank,default);Check(warm.Result!=null,"退出前已建会话");
            using var owned=Process.GetProcessById(exiting.ProcessId!.Value);exiting.Dispose();
            Check(owned.HasExited,"退出立即清理 Job");
        }
    }
    internal static async Task Until(Func<bool> predicate)
    {
        var limit=Stopwatch.StartNew();while(!predicate()){if(limit.Elapsed.TotalSeconds>15)throw new TimeoutException("等待测试状态");await Task.Delay(10);}
    }
    static Task ArchiveChecks(string root,OcrCatalog catalog)
    {
        foreach(var name in new[]{"../outside.onnx","C:/bad.onnx",@"\\server\share\x.onnx","x.onnx:stream","CON.onnx","bad.dll","evil.ps1"}) {
            string work=Path.Combine(root,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(work);
            string zipPath=Path.Combine(work,"model.zip");
            using(var zip=ZipFile.Open(zipPath,ZipArchiveMode.Create)){
                using var output=zip.CreateEntry(name).Open();output.WriteByte(0);
            }
            byte[] content=File.ReadAllBytes(zipPath);
            var archive=catalog.Models with {Length=content.Length,Hash=Convert.ToHexString(SHA256.HashData(content)),Files=[catalog.Models.Files[0]]};
            try{OcrDownload.Extract(archive,zipPath,Path.Combine(work,"stage"),default);}
            catch(InvalidDataException){continue;}throw new InvalidOperationException("未拒绝 ZIP 成员");
        }
        return Task.CompletedTask;
    }
    static async Task LayoutTests(string assets)
    {
        using var scope = TestTemp.EnvironmentScope.Enter("Pane-Layout-");
        string root = Path.GetTempPath();
        await using var server = new AssetServer(assets);
        using var manager = new OcrModelManager(Path.Combine(root, "data"), Path.Combine(root, "app"), a => a(),
            _ => Task.CompletedTask, sources: server.Sources);
        var page = Benchmark.Page(420, 72, 24, false, 2);
        var missing = await OcrRecognition.Layout(new(page), OcrEngineKind.Offline, manager, Benchmark.SystemEngine, default);
        Check(missing.Result.Engine == OcrEngineKind.System && missing.Result.Fallback == OcrFallback.NotInstalled &&
            missing.Result.Outcome == OcrOutcome.Text && missing.Blocks.Count > 0 && server.Requests == 0, "缺包回落到系统 OCR 并保留坐标");
        await manager.DownloadAsync(default);
        string[] Snapshot() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order()
            .Select(p => p + File.GetLastWriteTimeUtc(p).Ticks).ToArray();
        var before = Snapshot();
        int requests = server.Requests;
        var offline = await OcrRecognition.Layout(new(page), OcrEngineKind.Offline, manager, () => throw new Exception("意外回落"), default);
        Check(offline.Result.Engine == OcrEngineKind.Offline && offline.Blocks.SelectMany(b => b.Lines).SequenceEqual(offline.Result.Lines), "离线坐标随识别行返回");
        var system = await OcrRecognition.Layout(new(page, OcrEngineKind.System), OcrEngineKind.Offline, manager, Benchmark.SystemEngine, default);
        Check(system.Result.Engine == OcrEngineKind.System && system.Blocks.All(b => b.Bounds.Right <= page.Width && b.Bounds.Bottom <= page.Height), "系统坐标还原");
        await Throws<OperationCanceledException>(() => OcrRecognition.Layout(new(page), OcrEngineKind.System, manager, Benchmark.SystemEngine, new(true)));
        Check(server.Requests == requests && Snapshot().SequenceEqual(before), "识别期间无文件写入或请求");
        Console.WriteLine($"PASS layout OCR offline={offline.Blocks.Count} system={system.Blocks.Count} fallback={missing.Result.Fallback} writes=0 requests=0");
    }

    static async Task<int> Main(string[] args)
    {
        try{
            if (args is ["--layout", var fixtureAssets]) { await LayoutTests(Path.GetFullPath(fixtureAssets)); return 0; }
            using var scope=TestTemp.EnvironmentScope.Enter("Pane-Ocr-");
            string? external=Environment.GetEnvironmentVariable("PANE_OCR_TEST_ASSETS");
            string assets=Path.GetFullPath(external??"out/ocr");
            if(external==null && new[]{OcrCatalog.Product.Engine,OcrCatalog.Product.Models}.Any(a=>!File.Exists(Path.Combine(assets,a.Name)))){
                var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true};
                foreach(var argument in new[]{"-NoProfile","-File",Path.GetFullPath("src/Pane.OcrHost/package.ps1"),
                    "-Inputs",Path.GetFullPath("docs/research/refs/ocr-tests"),"-OutputDirectory",assets,"-Fetch"})
                    start.ArgumentList.Add(argument);
                using var build=Process.Start(start)!;
                await build.WaitForExitAsync();Check(build.ExitCode==0,"构建测试资产");
            }
            await MainTests(assets);
            Console.WriteLine("PASS OCR");return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
