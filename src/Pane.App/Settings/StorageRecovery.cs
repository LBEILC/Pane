using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pane.Settings;

internal sealed record StorageMoveFile(string Source,string Target);
internal sealed record StorageMoveJournal(bool SettingsExisted,bool HistoryExisted,StorageMoveFile[] Files,string? MemoSource=null,string? MemoTarget=null);
[JsonSerializable(typeof(StorageMoveJournal))]
internal partial class StorageMoveJson:JsonSerializerContext { }

// 两个 JSON 无法用一次文件替换提交：持久化回滚记录，提交前崩溃则在读取设置前恢复。
internal static partial class StorageRecovery
{
    // 产品包含导入模块；仅链接设置代码的独立测试不需要该模块。
    static partial void RecoverImport(string data);
    static partial void RecoverLegacyNotes(string data);
    public static void RecoverAll(string data){Recover(data);RecoverLegacyNotes(data);RecoverImport(data);}
    internal static string Root(string data)=>Path.Combine(data,".storage-move");
    internal static string RollbackCopy(string data)=>Path.Combine(Root(data),Guid.NewGuid().ToString("N"));
    static string History(string data)=>Path.Combine(data,"clipboard","history.json");
    public static void Begin(string data,StorageMoveFile[] files,string? memoSource=null,string? memoTarget=null)
    {
        string root=Root(data),pending=Path.Combine(root,"pending.json");
        if(File.Exists(pending))throw new IOException("上次存储搬迁尚未恢复");
        Directory.CreateDirectory(root);
        string settings=Path.Combine(data,"settings.json"),history=History(data);
        bool s=File.Exists(settings),h=File.Exists(history);
        if(s)File.Copy(settings,Path.Combine(root,"settings.bak"),true);
        if(h)File.Copy(history,Path.Combine(root,"history.bak"),true);
        if(File.Exists(memoSource))File.Copy(memoSource,Path.Combine(root,"memo-source.bak"),true);
        else File.Delete(Path.Combine(root,"memo-source.bak"));
        if(File.Exists(memoTarget))File.Copy(memoTarget,Path.Combine(root,"memo-target.bak"),true);
        else File.Delete(Path.Combine(root,"memo-target.bak"));
        using(var stream=new FileStream(pending+".tmp",FileMode.Create,FileAccess.Write,FileShare.None)){
            JsonSerializer.Serialize(stream,new(s,h,files,memoSource,memoTarget),StorageMoveJson.Default.StorageMoveJournal);stream.Flush(true);
        }
        File.Move(pending+".tmp",pending,true);
    }
    public static void Recover(string data)
    {
        string root=Root(data),pending=Path.Combine(root,"pending.json");
        if(!File.Exists(pending))return;
        var journal=JsonSerializer.Deserialize(File.ReadAllText(pending),StorageMoveJson.Default.StorageMoveJournal)??throw new InvalidDataException();
        // 先恢复原图；恢复失败则保留副本和日志，下一次仍能重试。
        foreach(var file in journal.Files)
            if(!File.Exists(file.Source)&&File.Exists(file.Target)){Directory.CreateDirectory(Path.GetDirectoryName(file.Source)!);File.Copy(file.Target,file.Source);}
        Restore(Path.Combine(root,"settings.bak"),Path.Combine(data,"settings.json"),journal.SettingsExisted);
        Restore(Path.Combine(root,"history.bak"),History(data),journal.HistoryExisted);
        if(journal.MemoSource!=null)Restore(Path.Combine(root,"memo-source.bak"),journal.MemoSource,File.Exists(Path.Combine(root,"memo-source.bak")));
        if(journal.MemoTarget!=null)Restore(Path.Combine(root,"memo-target.bak"),journal.MemoTarget,File.Exists(Path.Combine(root,"memo-target.bak")));
        foreach(var file in journal.Files)if(File.Exists(file.Target))File.Delete(file.Target);
        Complete(data);
    }
    static void Restore(string backup,string destination,bool existed)
    {
        if(!existed){if(File.Exists(destination))File.Delete(destination);return;}
        // 替换之前就失败时，原文件可能仍被其他程序以只读共享打开；不必再次替换相同内容。
        if(File.Exists(destination)&&File.ReadAllBytes(backup).SequenceEqual(File.ReadAllBytes(destination)))return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(backup,destination+".restore",true);File.Move(destination+".restore",destination,true);
    }
    public static void Complete(string data)
    {
        string root=Root(data);File.Delete(Path.Combine(root,"pending.json"));
        try{Directory.Delete(root,true);}catch(IOException){ }catch(UnauthorizedAccessException){ }
    }
}
