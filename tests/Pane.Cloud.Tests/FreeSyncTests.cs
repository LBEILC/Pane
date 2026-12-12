using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Cloud;
using Pane.Services.Memo;
using Pane.Settings;

internal static partial class Program
{
    sealed class WaitingBackend(ISyncBackend transport, TaskCompletionSource waiting, TaskCompletionSource cancelled) : ISyncBackend
    {
        public Task<JsonObject> ReadInitialAsync(string? p,CancellationToken ct)=>transport.ReadInitialAsync(p,ct);
        public Task<JsonObject> ExchangeAsync(JsonArray batch,string? p,CancellationToken ct)=>transport.ExchangeAsync(batch,p,ct);
        public Task<byte[]> ReadBlobAsync(string id,string kind,CancellationToken ct)=>transport.ReadBlobAsync(id,kind,ct);
        public Task WriteBlobAsync(string id,string kind,byte[] bytes,CancellationToken ct)=>transport.WriteBlobAsync(id,kind,bytes,ct);
        public async Task<bool> WaitAsync(string? checkpoint,CancellationToken ct)
        {
            waiting.TrySetResult();
            try { await Task.Delay(Timeout.Infinite,ct); return true; }
            finally { cancelled.TrySetResult(); }
        }
    }
    static void Replicate(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories))
        {
            string dest = Path.Combine(target, Path.GetRelativePath(source,file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (!File.Exists(dest)) File.Copy(file,dest);
        }
    }
    static void Success(CloudResult result, string action) => Check(result.Ok, action + " " + result.Error);
    static async Task FreeSyncTests()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-FreeSync-");
        string root = Path.GetTempPath();
        var vectors = JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"free-sync","merge.json")))!;
        byte[] fixedKey = Convert.FromHexString((string)vectors["keyHex"]!);
        Check(LibraryEnvelope.KeyId(fixedKey) == (string?)vectors["keyId"],"库密钥标识向量");
        var nv = vectors["notes"]!;
        Check(SyncCrypto.Id(fixedKey,"notes",(string?)nv["id"] + "/" + (string?)nv["B"]!["opId"]) == (string?)nv["copyId"],"确定性副本标识向量");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await FileBackendVectors(root,vectors,fixedKey,ct);
        await DavTests(root,ct);
        string leftDir = Directory.CreateDirectory(Path.Combine(root,"left-location")).FullName;
        string rightDir = Directory.CreateDirectory(Path.Combine(root,"right-location")).FullName;
        SettingsStore Settings(string name)
        {
            var s = new SettingsStore(Path.Combine(root,name),Defaults());
            s.Load(); s.Save(s.Current with { Modules=new(){["cloud"]=false}, SyncOptions=new(Clipboard:true) });
            return s;
        }
        var a = Settings("a"); var b = Settings("b");
        // 在可运行的云适配器上计数，同一常驻服务随后只使用两个免费位置。
        var counter = new Fake();
        await using var cloud = new AccountService(a.DirectoryPath,"0.1.110",counter);
        Check(cloud.State == AccountState.SignedOut && a.Current.Modules!["cloud"] == false,"未登录且云能力关闭");
        NoteStore Notes(SettingsStore s) => new(() => Pane.Services.Clipboard.StorageLocation.ResolveMemo(s.DirectoryPath,s.Current.Storage).Path,s.StorageSync,File.Delete);
        var left=Notes(a); var right=Notes(b);
        await Task.WhenAll(left.Completion,right.Completion);
        await using var sa = new SyncService(a,left);
        await using var sb = new SyncService(b,right);
        sa.AttachAccount(cloud);
        var targets = new[]{new SyncTarget(SyncBackendKind.Folder,leftDir),new SyncTarget(SyncBackendKind.Folder,rightDir)};
        Check(sa.Backends.SequenceEqual(Enum.GetValues<SyncBackendKind>()),"停用云仍可选三个后端");
        var missing = targets[0] with {FolderPath=Path.Combine(root,"absent")};
        Check((await sa.CreateLibraryAsync(missing,null,"sample password",true,ct)).Error=="folder_missing" && !Directory.Exists(missing.FolderPath),"缺失位置不建库");
        Check((await sa.ProbeAsync(targets[0] with { FolderPath=a.DirectoryPath },null,ct)).Error=="folder_invalid","数据目录拒绝");
        const string pass="sample passphrase";
        a.Update(s=>s with {General=s.General with {PanelRadius=31}});
        File.WriteAllText(Path.Combine(a.DirectoryPath,"launcher-usage.json"),"""{"fixture":{"Count":7}}""");
        var note=left.Add("draft");
        string longText=Convert.ToBase64String(RandomNumberGenerator.GetBytes(96000));
        var rich=left.Add(longText);
        var timer=Stopwatch.StartNew();
        Success(await sa.CreateLibraryAsync(targets[0],null,pass,true,ct),"建库");
        Console.WriteLine($"免费库建库（含一次口令派生） {timer.ElapsedMilliseconds} ms");
        async Task Flush(SyncService engine)
        {
            await engine.SyncNowAsync(ct);
            Check(engine.ErrorCode==null && engine.PauseReason==null && engine.LastSuccessAt != null,
                "同步完成 " + engine.State + "/" + engine.PauseReason + "/" + engine.ErrorCode);
        }
        await Flush(sa);
        string lib=sa.Options.LibraryId!;
        string localFile=new SyncJournalFiles(a.DirectoryPath).PathFor(SyncBackendKind.Folder,lib);
        Check(SyncJournal.Read(localFile).Records.Values.All(r=>r.Category is "notes" or "usage" or "settings"),"免费库只包含三类记录");
        Check((await sa.CreateLibraryAsync(targets[0],null,pass,true,ct)).Error=="library_exists","已建库不可覆盖");
        // 两个尚未互见的网盘副本各自建库，随后才交换完整目录。
        await using (var creator = new SyncService(Settings("independent")))
        {
            Success(await creator.CreateLibraryAsync(targets[1],null,pass,true,ct),"另一空副本同时建库");
            await Flush(creator);
        }
        Replicate(rightDir,leftDir); Replicate(leftDir,rightDir);
        await Flush(sa);
        Check(sa.OtherLibraries.Count==1 && (await sb.ProbeAsync(targets[1],null,ct)).Value!.Libraries.Count==2,"独立建库完成传播后列出全部库");
        Check((await sb.JoinLibraryAsync(targets[1],null,lib,SyncJoinChoice.Overwrite,"wrong password",true,ct)).Error==
            (string?)vectors["envelope"]!["wrongPassphrase"] && sb.Options.LibraryId==null,"错口令覆盖被拒");
        Success(await sb.JoinLibraryAsync(targets[1],null,lib,SyncJoinChoice.Merge,pass,true,ct),"接入");
        await Flush(sb);
        Check(sb.OtherLibraries.Count==1,"接入端看到另一份完整库");
        Check(right.Find(note.Id)?.Text=="draft" && right.Find(rich.Id)?.Text==longText && b.Current.General.PanelRadius==31 &&
            b.OtherCounts.GetValueOrDefault("fixture")==7,"设置、使用记录、长备忘录在另一台落地");
        Check((await sa.FetchOriginalAsync("unused",ct)).Error=="not_supported","免费后端拒绝剪贴板块请求");
        Check(counter.Calls==0,"三类同步期间 Pane 云请求数为零");
        async Task Pause(SyncService service) => await service.ApplyAsync(service.Options with {Enabled=false},ct);
        async Task Start(SyncService service)
        {
            await service.ApplyAsync(service.Options with {Enabled=true},ct);
            await Flush(service);
        }
        await Pause(sb); await Pause(sa);
        Replicate(rightDir,leftDir);
        await Start(sa); await Pause(sa);
        right.Update(note.Id,(string)nv["B"]!["text"]!);
        left.Update(note.Id,(string)nv["A"]!["text"]!);
        var sv=vectors["settings"]!;
        b.Update(s=>s with { General=s.General with {PanelRadius=(int)sv["B"]!["val"]!} });
        await Start(sb); await Pause(sb);
        a.Update(s=>s with { General=s.General with {PanelRadius=(int)sv["A"]!["val"]!} });
        await Start(sa); await Pause(sa);
        var jb=SyncJournal.Read(new SyncJournalFiles(b.DirectoryPath).PathFor(SyncBackendKind.Folder,lib));
        var ja=SyncJournal.Read(localFile);
        var aVersion=ja.Records[note.Id]; var bVersion=jb.Records[note.Id];
        bool aWins=string.CompareOrdinal(aVersion.Operation,bVersion.Operation)<0;
        var losingOp=aWins?bVersion.Operation:aVersion.Operation;
        using var source=new FolderStorage(leftDir,a.DirectoryPath);
        var dataKey=LibraryEnvelope.Unlock(await LibraryEnvelope.Read(source,lib,ct),pass);
        string expectedCopy=SyncCrypto.Id(dataKey,"notes",note.Id+"/"+losingOp);
        CryptographicOperations.ZeroMemory(dataKey);
        Replicate(leftDir,rightDir); Replicate(rightDir,leftDir);
        await Start(sb); await Start(sa);
        Check(left.Find(note.Id)?.Text==(aWins?"first":"second") && right.Find(expectedCopy)?.Text==(aWins?"second":"first") &&
            right.Find(expectedCopy)?.From==Environment.MachineName,"主本、派生副本 id 与设备名");
        Check(left.All.Count==3 && right.All.Count==3 && left.All.OrderBy(n=>n.Id).Select(n=>(n.Id,n.Text))
            .SequenceEqual(right.All.OrderBy(n=>n.Id).Select(n=>(n.Id,n.Text))),"并发正文产生同一个主本与副本");
        Check(a.Current.General.PanelRadius==(int)sv["expected"]! && b.Current.General.PanelRadius==a.Current.General.PanelRadius,"并发设置取较晚值");
        int commits=Directory.GetFiles(leftDir,"*.bin",SearchOption.AllDirectories).Length;
        a.Update(s=>s with {General=s.General with {StartWithWindows=!s.General.StartWithWindows}});
        await Flush(sa);
        Check(Directory.GetFiles(leftDir,"*.bin",SearchOption.AllDirectories).Length==commits,"本机排除设置不产生提交");
        await Pause(sa); await Pause(sb);
        Replicate(leftDir,rightDir); Replicate(rightDir,leftDir);
        await Start(sa); await Start(sb); await Pause(sa); await Pause(sb);
        left.Delete(note.Id); right.Update(note.Id,(string)vectors["delete"]!["B"]!);
        await Start(sa); await Start(sb); await Pause(sa); await Pause(sb);
        Replicate(leftDir,rightDir); Replicate(rightDir,leftDir);
        await Start(sa); await Start(sb);
        Check(left.Find(note.Id)?.Text==(string?)vectors["delete"]!["expected"] && right.Find(note.Id)?.Text==left.Find(note.Id)?.Text,"并发删除和编辑保留编辑");
        await Pause(sb); await Pause(sa);
        string firstPass="left changed pass",secondPass="right changed pass";
        Success(await sa.ChangePassphraseAsync(pass,firstPass,ct),"左侧重包");
        Success(await sb.ChangePassphraseAsync(pass,secondPass,ct),"右侧重包");
        Replicate(leftDir,rightDir); Replicate(rightDir,leftDir);
        string winning = Directory.GetFiles(Path.Combine(leftDir,"PaneSync","lib-"+lib),"envelope-2-*.json").Order(StringComparer.Ordinal).First();
        using (var files=new FolderStorage(leftDir,a.DirectoryPath))
        {
            var envelopes=await LibraryEnvelope.Read(files,lib,ct);
            Check(envelopes.Count==3 && envelopes[0].Name==Path.GetFileName(winning),"同代按摘要选出胜者");
            byte[]? recovered=null; int failures=0;
            foreach (var p in new[]{firstPass,secondPass})
                try { recovered=LibraryEnvelope.Unlock(envelopes,p); }
                catch(LibraryError e) when(e.Code==(string?)vectors["rotation"]!["loserError"]) {failures++;}
            Check(failures==1 && LibraryEnvelope.KeyId(recovered!)==SyncJournal.Read(localFile).KeyId,"仅胜出分支的新口令有效且 DK 不变");
        }
        await sa.ApplyAsync(sa.Options with { RememberKey=false },ct);
        Check(!File.Exists(Path.Combine(a.DirectoryPath,"sync","key-"+lib+".dpapi")),"取消记住立即清除 DPAPI");
        string away=Path.Combine(root,"unmounted");
        Directory.Move(leftDir,away);
        await sa.ApplyAsync(sa.Options with {Enabled=true},ct);
        await sa.SyncNowAsync(ct);
        Check(sa.PauseReason==SyncPauseReason.LocationUnavailable && !Directory.Exists(leftDir),"目录丢失暂停且不重建");
        Directory.Move(away,leftDir);
        await Pause(sa);
        string remoteLib=Path.Combine(leftDir,"PaneSync","lib-"+lib);
        Directory.Move(remoteLib,away);
        await sa.ApplyAsync(sa.Options with {Enabled=true},ct);
        await sa.SyncNowAsync(ct);
        Check(sa.PauseReason==SyncPauseReason.LibraryMissing && left.Find(note.Id)!=null,"库丢失保留本机");
        Directory.Move(away,remoteLib);
        await Flush(sa); await Pause(sa);
        await sa.DisposeAsync();
        var waiting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reopened=new SyncService(a,left) { DecorateBackend=backend=>new WaitingBackend(backend,waiting,cancelled) };
        await reopened.ApplyAsync(reopened.Options with {Enabled=true},ct);
        Check(reopened.PauseReason==SyncPauseReason.NeedsUnlock,"不记住密钥重开需解锁");
        Success(await reopened.UnlockAsync(pass,true,ct),"保留窗口内旧口令跟到新代");
        await Flush(reopened);
        await waiting.Task.WaitAsync(ct);
        var empty=targets[0] with {FolderPath=Directory.CreateDirectory(Path.Combine(root,"empty")).FullName};
        Check((await reopened.UpdateLocationAsync(empty,null,ct)).Error=="library_mismatch","改位置拒绝错库");
        Replicate(leftDir,rightDir);
        Success(await reopened.UpdateLocationAsync(targets[1],null,ct),"新位置 UUID 相同");
        Check(cancelled.Task.IsCompleted,"改位置返回前已取消旧后端等待");
        await Flush(reopened);
        await Pause(reopened);
        Success(await sb.ForgetLibraryAsync(ct),"移除位置");
        Check(sb.Library==null && right.Find(rich.Id)?.Text==longText && Directory.Exists(Path.Combine(rightDir,"PaneSync","lib-"+lib)),"移除保留远端与本机正文");
        var replacementSettings=Settings("replacement");
        replacementSettings.Update(s=>s with {SyncOptions=s.SyncOptions with {Settings=false,Usage=false}});
        var replacementNotes=Notes(replacementSettings);
        await replacementNotes.Completion;
        var only=replacementNotes.Add("replacement");
        await using (var replace=new SyncService(replacementSettings,replacementNotes))
        {
            Success(await replace.JoinLibraryAsync(targets[1],null,lib,SyncJoinChoice.Overwrite,pass,false,ct),"口令验证后覆盖备忘录");
            await Flush(replace);
        }
        await Start(reopened);
        Check(left.All.Count==1 && left.Find(only.Id)?.Text=="replacement" && a.Current.General.PanelRadius==(int)sv["expected"]!,
            "覆盖为远端独有的备注写墓碑，关闭的设置类别不受影响");
        Check(counter.Calls==0,"全流程 Pane 云请求为零");
        Console.WriteLine("免费同步两设备验证完成，Pane 云请求 0");
    }
}
