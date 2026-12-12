using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

static partial class Program
{
    static async Task FilePaste187()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Paste187-");
        string dir = Path.Combine(Path.GetTempPath(),"data");
        var settings = new SettingsStore(dir,Defaults());settings.Load();
        var writer = new FakeWriter();var source=new FakeSource();
        using var history=new ClipboardHistory(settings,source,writer,new WindowsClipboardImages());await history.Ready;
        var item = new ClipFileItem("AAAAAAAAAAAAAAAAAAAAAA","BBBBBBBBBBBBBBBBBBBBBA","file",1,new string('0',64));
        string path=Path.Combine(dir,"Received",item.FileId,"file");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);await File.WriteAllBytesAsync(path,[7]);
        var ready=item with { LocalPath=path, State=ClipFileState.Ready, VerifiedBytes=1 };
        var remote=item with { FileId="CCCCCCCCCCCCCCCCCCCCCA", Name="remote" };
        var now=DateTimeOffset.UtcNow;
        var clip=history.CloudApply(new("",ClipKind.Files,null,[path],null,null,null,"",null,now,false){FileItems=[remote,ready]},
            new("owner","record","device",now.ToUnixTimeMilliseconds(),0,0),null)!.Entry;
        await history.PasteAsync(clip.Id,false,0,default);
        Check(writer.Entry?.Files?.SequenceEqual([path])==true,"远端文件仅粘贴 Ready 项");
        var storage = new DataStorage(settings,()=>history,()=>{});
        string destination = Path.Combine(Path.GetTempPath(),"moved","Pane");
        await storage.MoveLargeFilesAsync(destination,null,default);
        string migrated = history.Lookup(clip.Id)!.Entry.FileItems!.Single(f=>f.State==ClipFileState.Ready).LocalPath!;
        Check(!File.Exists(path) && File.Exists(migrated) && migrated==Path.Combine(destination,"Received",item.FileId,"file"),
            "缓存迁移更新历史和本机路径");
        history.UpdateFile(clip.Id,ready with { State=ClipFileState.Evicted,LocalPath=null, VerifiedBytes=0 });
        writer.Entry=null;await history.PasteAsync(clip.Id,false,0,default);
        Check(writer.Entry==null,"全部未就绪时不写系统剪贴板");
        source.Emit(new(Files:[path],Own:true));
        Check(history.Snapshot().Count==1,"自身写入不回传");
    }
}
