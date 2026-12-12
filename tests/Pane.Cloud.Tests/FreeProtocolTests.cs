using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Cloud;

internal static partial class Program
{
    // 模拟服务端已落盘、客户端没收到确认的断线。
    sealed class CutAfterCommit(ILibraryStorage storage) : ILibraryStorage
    {
        public async Task Put(string path,byte[] data,CancellationToken ct)
        {
            await storage.Put(path,data,ct);
            if(path.Contains("/commits/")) throw new IOException("模拟确认丢失");
        }
        public Task<string[]> List(string path,CancellationToken ct)=>storage.List(path,ct);
        public Task<byte[]?> Get(string path,CancellationToken ct)=>storage.Get(path,ct);
        public Task MakeDirectory(string path,CancellationToken ct)=>storage.MakeDirectory(path,ct);
        public Task WriteDevice(string path,byte[] data,CancellationToken ct)=>storage.WriteDevice(path,data,ct);
        public Task Delete(string path,CancellationToken ct)=>storage.Delete(path,ct);
        public Task<bool> Probe(CancellationToken ct)=>storage.Probe(ct);
        public Task Wait(bool active,CancellationToken ct)=>storage.Wait(active,ct);
        public void Dispose() { }
    }
    static async Task FileBackendVectors(string root,JsonNode v,byte[] key,CancellationToken ct)
    {
        string folder=Directory.CreateDirectory(Path.Combine(root,"protocol")).FullName;
        using var io=new FolderStorage(folder,root+"/unrelated");
        string lib=Guid.NewGuid().ToString(), device=Guid.NewGuid().ToString(), reader=Guid.NewGuid().ToString();
        string dir=LibraryEnvelope.PathFor(lib), file=Path.Combine(root,"protocol-local","journal");
        foreach(string path in new[]{"PaneSync",dir,dir+"/commits",dir+"/commits/"+device,dir+"/blobs",dir+"/devices"}) await io.MakeDirectory(path,ct);
        var sealedKey=v["wrappedKey"]!;
        var raw=CloudKeys.Decode((string)sealedKey["bytes"]!);
        string knownLib=(string)JsonNode.Parse(raw)!["lib"]!;
        string knownDir=LibraryEnvelope.PathFor(knownLib);
        await io.MakeDirectory(knownDir,ct);
        await io.Put(knownDir+"/"+(string?)sealedKey["file"],raw,ct);
        var unwrapped=LibraryEnvelope.Unlock(await LibraryEnvelope.Read(io,knownLib,ct),(string)sealedKey["passphrase"]!);
        Check(unwrapped.SequenceEqual(key) && LibraryEnvelope.KeyId(unwrapped)==(string?)sealedKey["keyId"],"独立封套字节向量");
        var firstEnvelope=(await LibraryEnvelope.Read(io,knownLib,ct))[0];
        var successor=LibraryEnvelope.Wrap(knownLib,key,"rotated fixture",firstEnvelope);
        successor.Body["createdAt"]=DateTimeOffset.UtcNow.AddDays(-31);
        var previousBytes=Encoding.UTF8.GetBytes(successor.Body.ToJsonString());
        string previousName="envelope-2-"+Convert.ToHexStringLower(SHA256.HashData(previousBytes))[..8]+".json";
        await io.Put(knownDir+"/"+previousName,previousBytes,ct);
        await LibraryEnvelope.RetireOld(io,knownLib,await LibraryEnvelope.Read(io,knownLib,ct),ct);
        Check((await io.List(knownDir,ct)).SequenceEqual([previousName]),"后继超过 30 天才清理旧封套");
        await io.Delete(knownDir+"/"+previousName,ct);
        var j=new SyncJournal();
        var target=new FileSyncBackend(io,lib,reader,key,j,file);
        var records=new JsonArray(new JsonObject{["id"]="sample",["c"]="notes",["deleted"]=true});
        string Op(long seq)=>seq.ToString("x32");
        string Name(long seq)=>dir+"/commits/"+device+"/"+seq+"-"+Op(seq)+".bin";
        byte[] Packet(long seq,JsonArray blobs)
        {
            var parents=seq==1?new JsonArray():new JsonArray(new JsonObject{["device"]=device,["seq"]=seq-1,["opId"]=Op(seq-1)});
            var head=new JsonObject{["v"]=1,["lib"]=lib,["seq"]=seq,["device"]=device,["opId"]=Op(seq),["parents"]=parents,
                ["at"]=1700000000000,["records"]=records.DeepClone(),["blobs"]=blobs.DeepClone()};
            return SyncCrypto.Seal(key,$"pane-commit-v1\0{lib}\0{device}\0{seq}",Encoding.UTF8.GetBytes(head.ToJsonString()));
        }
        string blob=CloudKeys.Encode(new byte[16]);
        byte[] first=Packet(1,new JsonArray(JsonValue.Create(blob)));
        await io.Put(Name(1),first,ct);
        var missing=await target.ReadInitialAsync(null,ct);
        Check(missing["changes"]!.AsArray().Count==0 && (string?)missing["checkpoint"]=="{}","暂缺块不推进");
        await io.MakeDirectory(dir+"/blobs/"+blob[..2],ct);
        await io.Put(dir+"/blobs/"+blob[..2]+"/"+blob+".bin",SyncCrypto.EncryptBlob(key,blob,[4,2]),ct);
        var packets=new[]{first,Packet(2,[]),Packet(3,[])};
        string? checkpoint=null;
        var order=v["reorder"]!;
        for(int i=0;i<order["arrival"]!.AsArray().Count;i++)
        {
            int seq=(int)order["arrival"]![i]!;
            await io.Put(Name(seq),packets[seq-1],ct);
            await io.Put(Name(seq).Replace(".bin"," (1).bin"),[0],ct);
            var page=await target.ExchangeAsync([],checkpoint,ct);
            checkpoint=(string)page["checkpoint"]!;
            Check((long?)JsonNode.Parse(checkpoint)![device]==(long?)order["checkpointAfterEach"]![i],"连续序号向量 "+i);
            if(i==2) Check(page["changes"]!.AsArray().Count==0,"重复提交不再次应用");
        }
        var interrupted=new FileSyncBackend(new CutAfterCommit(io),lib,reader,key,j,file);
        try { await interrupted.ExchangeAsync(records,checkpoint,ct); throw new Exception("未触发断点"); } catch(IOException) { }
        j=SyncJournal.Read(file);
        Check(j.Pending?["opId"]!=null,"确认丢失仍保存原操作");
        var resumed=new FileSyncBackend(io,lib,reader,key,j,file);
        var result=await resumed.ExchangeAsync([],checkpoint,ct);
        Check(result["accepted"]!.AsArray().Count==1 && (await io.List(dir+"/commits/"+reader,ct)).Length==1,"断点重放同一份密文");
        var env=LibraryEnvelope.Wrap(lib,key,"fixture-pass",null);
        await env.Write(io,ct);
        string other=Guid.NewGuid().ToString(), otherDir=LibraryEnvelope.PathFor(other);
        await io.MakeDirectory(otherDir,ct);
        await io.Put(otherDir+"/"+env.Name,(await io.Get(dir+"/"+env.Name,ct))!,ct);
        try { await LibraryEnvelope.Read(io,other,ct); throw new Exception("接受了错库封套"); }
        catch(LibraryError e) { Check(e.Code==(string?)v["envelope"]!["wrongLibrary"],"封套绑定库"); }
        await io.Delete(otherDir+"/"+env.Name,ct);
        await LibraryEnvelope.Wrap(other,RandomNumberGenerator.GetBytes(32),"fixture-pass",null).Write(io,ct);
        Check((await LibraryEnvelope.Discover(io,ct)).Count==(int)v["creation"]!["expectedLibraries"]!,"并行建库保留两份");
        string data=Path.Combine(root,"migration"),old=Path.Combine(data,"cloud","sync.json");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        byte[] exact="""{"Account":"sample","KeyId":"abc","Cursor":72,"Initialized":true,"NotesEnabled":true,"Settings":{"x":1},"Usage":{"y":2},"Records":{"note":{"Dirty":true,"Category":"notes","NoteBaseHash":"base","Unknown":{"future":1}}},"LastSuccess":"2026-12-01T01:02:03Z"}"""u8.ToArray();
        File.WriteAllBytes(old,exact);
        var paths=new SyncJournalFiles(data);
        paths.Migrate();
        string migrated=paths.PathFor(SyncBackendKind.Cloud,"sample");
        Check(File.ReadAllBytes(migrated).SequenceEqual(exact) && !File.Exists(old),"逐字节迁移旧日志");
        File.WriteAllBytes(old,exact); paths.Migrate();
        Check(!File.Exists(old) && SyncJournal.Read(migrated).Records["note"].Dirty,"迁移已刷盘后断点重放");
        Check(!paths.Load(migrated,"second").Initialized && File.Exists(migrated+".abc"),"换密钥留存旧日志");
        Check(paths.Load(migrated,"abc").Cursor==72 && File.ReadAllBytes(migrated).SequenceEqual(exact),"恢复原密钥代的待发记录");
    }
}
