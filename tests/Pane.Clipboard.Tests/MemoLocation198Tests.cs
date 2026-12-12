using System.IO.Compression;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Services.Memo;
using Pane.Settings;

static partial class Program
{
    static async Task MemoLocation198Tests()
    {
        foreach (string mode in new[]{"默认","自定义","不可用"})
        {
            string root=TestResults.NewDirectory("198-migration-");
            string data=Path.Combine(root,"data");
            string? images=mode=="默认" ? null : Path.Combine(root,"图片","Pane");
            string? configured=images==null ? null : Path.Combine(images,"备忘录");
            string fallback=Path.Combine(data,"备忘录");
            string original=mode=="自定义" ? configured! : fallback;
            Directory.CreateDirectory(original);
            string path=Path.Combine(original,"原有.md");
            File.WriteAllText(path,"升级前的正文");
            var rows=NoteDisk.Scan(original);NoteDisk.SaveIndex(original,rows);
            var store=new SettingsStore(data,Defaults());
            store.Save(store.Current with {Storage=new(images)});
            string file=Path.Combine(data,"settings.json");
            var old=JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            old["Storage"]!.AsObject().Remove("MemoDirectory");
            old["Storage"]!.AsObject().Remove("MemoSeparate");
            File.WriteAllText(file,old.ToJsonString());
            string? identity=NoteDisk.Identity(path);
            store.Load();
            var service=StorageService(store);
            var saved=JsonNode.Parse(File.ReadAllText(file))!["Storage"]!;
            Check((bool)saved["MemoSeparate"]! && (string?)saved["MemoDirectory"]==configured &&
                service.Memo==new MemoLocation(original,original==fallback,configured,mode=="不可用"),"迁移写回 "+mode);
            Check(NoteDisk.Identity(path)==identity && NoteDisk.ReadIndex(original).SequenceEqual(rows),"迁移仅改设置 "+mode);
            if(mode=="不可用")
            {
                Check(!Directory.Exists(images),"未创建离线目录");
                Directory.CreateDirectory(configured!);
                File.WriteAllText(Path.Combine(configured!,"重新上线.md"),"原盘正文");
                Check(service.Memo.Unavailable,"原盘上线等待重新使用");
                await service.ReuseMemoAsync(null,default);
                Check(!service.Memo.Unavailable && service.Memo.Path==configured && NoteDisk.Scan(configured!).Length==2 &&
                    !Directory.EnumerateFiles(fallback).Any(),"原目录上线并合并临时正文");
            }
            Console.WriteLine("PASS 198 旧配置迁移 "+mode);
        }

        string sandbox=TestResults.NewDirectory("198-move-");
        var settings=new SettingsStore(Path.Combine(sandbox,"data"),Defaults());
        settings.Load();
        var retired=new List<string>();
        bool fail=false;
        int copied=0;
        var storage=new DataStorage(settings,()=>null,()=>{}) {
            InstallDirectory=Path.Combine(sandbox,"安装"),
            RecycleMemo=path=>{retired.Add(File.ReadAllText(path));File.Delete(path);},
            Copy=(from,to)=>{
                if (fail && ++copied==2) {File.WriteAllText(to,"坏");return;}
                File.Copy(from,to);
            }
        };
        var notes=new NoteStore(()=>storage.CurrentMemoFolder,settings.StorageSync,File.Delete);
        storage.FlushNotes=()=>notes.Completion; storage.NotesMoved=notes.Refresh;
        await notes.Completion;
        var a=notes.Add("来源较新");var b=notes.Add("来源较旧");await notes.Completion;
        string source=notes.Folder,target=Path.Combine(sandbox,"目标");
        Directory.CreateDirectory(target);
        var previous=NoteDisk.ReadIndex(source);
        var targetRows=previous.Select(row=>{
            string path=Path.Combine(target,row.FileName);
            File.WriteAllText(path,row.Id==a.Id?"目标较旧":"目标较新");
            var info=new FileInfo(path);
            return row with {Modified=row.Modified.AddHours(row.Id==a.Id?-1:1),Size=info.Length,LastWrite=info.LastWriteTimeUtc};
        }).ToArray();
        NoteDisk.SaveIndex(target,targetRows);
        File.WriteAllText(Path.Combine(target,"外来.md"),"外来正文");
        File.WriteAllText(Path.Combine(target,"其他.txt"),"无关");
        var before=Directory.GetFiles(target).ToDictionary(p=>p,File.ReadAllBytes);
        Check(await storage.CheckMemoFolderAsync(target,default)==new MemoFolderCheck(null,1),"只统计未索引的顶层正文");
        foreach(string forbidden in new[]{settings.DirectoryPath,storage.LargeFiles.Path,storage.InstallDirectory,Environment.SystemDirectory})
            Check((await storage.CheckMemoFolderAsync(forbidden,default)).Problem!=null,"拒绝受限文件夹");
        fail=true;
        await StorageFails(()=>storage.MoveMemoAsync(target,null,default),"第二份校验失败");
        Check(notes.Folder==source && settings.Current.Storage.MemoDirectory==null && NoteDisk.ReadIndex(source).SequenceEqual(previous) &&
            previous.All(r=>File.ReadAllText(Path.Combine(source,r.FileName))==notes.Find(r.Id)!.Text) &&
            before.Count==Directory.GetFiles(target).Length && before.All(p=>p.Value.SequenceEqual(File.ReadAllBytes(p.Key))) &&
            retired.Count==0,"复制失败后双方完全还原");
        fail=false;
        int changes=0,noteChanges=0;
        storage.Changed+=(_,_)=>changes++;
        notes.Changed+=(_,_)=>Interlocked.Increment(ref noteChanges);
        var progress=new InlineProgress(value=>{if(value==0)notes.Add("搬迁中新增");});
        await storage.MoveMemoAsync(target,progress,default);
        Check(changes==1 && noteChanges>=2 && notes.Folder==target && notes.All.Count==4 &&
            notes.Find(a.Id)?.Text=="来源较新" && notes.Find(b.Id)?.Text=="目标较新" &&
            notes.All.Any(n=>n.Text=="外来正文") && notes.All.Any(n=>n.Text=="搬迁中新增") &&
            retired.Order().SequenceEqual(new[]{"来源较旧","目标较旧"}.Order()) &&
            !Directory.EnumerateFiles(source).Any(),"合并、回收、搬迁中新增、通知与旧目录清空");
        var measured=(await storage.MeasureAsync(default)).Items.Single(i=>i.Category==StorageCategory.Memo);
        Check(measured.Folder==target && measured.Files==5,"独立占用只含四篇正文和索引");

        await storage.MoveLargeFilesAsync(Path.Combine(sandbox,"图片"),null,default);
        await storage.ReuseConfiguredAsync(null,default);
        Check(notes.Folder==target && settings.Current.Storage.MemoDirectory==target &&
            notes.All.All(n=>NoteDisk.ReadIndex(target).Any(r=>r.Id==n.Id)),"剪贴板搬迁不改变备忘录");
        string archive=Path.Combine(sandbox,"settings.zip");
        await storage.ExportAsync(archive,new(true,false,ClipboardExport.None),null,default);
        using(var zip=ZipFile.OpenRead(archive))
        using(var reader=new StreamReader(zip.GetEntry("settings/settings.json")!.Open()))
            Check(JsonNode.Parse(reader.ReadToEnd())!["Storage"]==null && zip.Entries.Count(e=>e.FullName.StartsWith("memo/"))==5,"归档带正文，排除本机位置");
        string offline=Path.Combine(sandbox,"离线");
        Directory.Move(target,offline);
        Check(storage.Memo.Unavailable && storage.CurrentMemoFolder==source,"运行中位置离线");
        await notes.Completion;
        notes.Add("临时保存"); await notes.Completion;
        Directory.Move(offline,target);
        await storage.ReuseMemoAsync(null,default);
        Check(notes.Folder==target && notes.All.Count==5 && notes.All.Any(n=>n.Text=="临时保存"),"重新使用合并临时保存的正文");
        string another=Path.Combine(sandbox,"另一处");
        await storage.MoveMemoAsync(another,null,default);
        Check(notes.Folder==another && Directory.GetFiles(target).SequenceEqual([Path.Combine(target,"其他.txt")]),"第二次迁移保留无关文件");
        await storage.StageImportAsync(archive,new(true,false,false,DataImportMode.Merge),null,default);
        settings.Load();
        Check(storage.LastImport?.Error==null && settings.Current.Storage.MemoDirectory==another &&
            settings.Current.Storage.MemoSeparate,"导入保留本机位置");
        await storage.MoveMemoAsync(source,null,default);
        Check(notes.Folder==source && settings.Current.Storage.MemoDirectory==null && notes.All.Count==5 &&
            !Directory.GetFileSystemEntries(another).Any(),"选择默认文件夹恢复");
        var clipboardBefore=(await storage.MeasureAsync(default)).Items.Single(i=>i.Category==StorageCategory.Clipboard);
        await storage.MoveMemoAsync(sandbox,null,default);
        var clipboardAfter=(await storage.MeasureAsync(default)).Items.Single(i=>i.Category==StorageCategory.Clipboard);
        Check(clipboardBefore.Files>0 && clipboardBefore==clipboardAfter,"备忘录选在数据目录上级时仍统计剪贴板");
        Console.WriteLine($"PASS 198 备忘录位置 assertions={checks}");
    }
}
