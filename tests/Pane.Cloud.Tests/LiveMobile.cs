using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Services.Cloud;
using Pane.Services.Memo;
using Pane.Settings;

internal static partial class Program
{
    // 旧版开发服务的设备表还没有 kind，只补响应字段。同步请求和块仍经过本机服务。
    sealed class MobileDevicesHandler() : DelegatingHandler(new HttpClientHandler{UseProxy=false})
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var response=await base.SendAsync(request,ct);
            if(request.RequestUri!.AbsolutePath=="/api/v1/devices" && response.IsSuccessStatusCode)
            {
                var body=JsonNode.Parse(await response.Content.ReadAsByteArrayAsync(ct))!;
                foreach(var row in body["devices"]!.AsArray())
                    if((string?)row!["id"] is "ios" or "web") row["kind"]=row["id"]!.DeepClone();
                response.Content.Dispose();
                response.Content=new StringContent(body.ToJsonString());
            }
            return response;
        }
    }

    sealed class MobileWriter : IClipboardWriter
    {
        internal ClipEntry? Last;
        public Task PasteAsync(ClipEntry entry,bool plain,nint target,CancellationToken ct)
        {
            Last=entry;
            return Task.CompletedTask;
        }
    }

    static async Task LiveMobile(Func<string,string,SettingsStore> create,string folder)
    {
        const string owner="mobile167";
        var data=JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder,"mobile.json")))!;
        var records=data["records"]!.AsArray().OfType<JsonObject>().ToDictionary(r=>(string)r["label"]!);
        var pc=create("pc",owner);
        var ios=create("ios",owner);
        var web=create("web",owner);
        var source=new ClipFixture();
        var writer=new MobileWriter();
        using var history=new ClipboardHistory(pc,source,writer,new WindowsClipboardImages());
        var notes=new NoteStore(()=>Pane.Services.Clipboard.StorageLocation.ResolveMemo(pc.DirectoryPath,pc.Current.Storage).Path,pc.StorageSync,File.Delete);
        await Task.WhenAll(history.Ready,notes.Completion);
        await using var account=new AccountService(pc.DirectoryPath,"1.0",new MobileDevicesHandler());
        await using var phone=new AccountService(ios.DirectoryPath,"1.0");
        await using var browser=new AccountService(web.DirectoryPath,"1.0");
        await using var sync=new SyncService(pc,account,notes:notes);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct=timeout.Token;
        await sync.ApplyAsync(new(Enabled:true,Settings:false,Usage:false,Clipboard:true,Notes:true),ct);
        await Ready(sync);
        Check(sync.OtherDevices.Single(d=>d.Id=="ios").Kind==DeviceKind.Ios &&
            sync.OtherDevices.Single(d=>d.Id=="web").Kind==DeviceKind.Web &&
            sync.OtherDevices.All(d=>!d.Current),"OtherDevices 保留设备类型");
        foreach(var b in data["blocks"]!.AsArray().OfType<JsonObject>())
            await phone.Blob((string)b["id"]!,(string)b["kind"]!,CloudKeys.Decode((string)b["data"]!),phone.SyncToken!,ct);
        var bases=new Dictionary<string,long>();
        async Task Send(AccountService sender,params string[] labels)
        {
            var changes=new JsonArray();
            foreach(string label in labels)
            {
                var r=records[label];
                string id=(string)r["id"]!;
                var wire=new JsonObject{["id"]=id,["c"]=r["c"]!.DeepClone(),["base"]=bases.GetValueOrDefault(id)};
                if((bool?)r["deleted"]==true) wire["deleted"]=true;
                else
                {
                    wire["data"]=r["data"]!.DeepClone();
                    var body=JsonNode.Parse((string)r["plaintext_json"]!)!;
                    if((string?)r["c"]=="clip")
                    {
                        wire["keep"]=(bool?)body["pinned"]==true || body["tags"]!.AsArray().Count>0;
                        var blobs=new JsonArray();
                        foreach(string field in new[]{"thumb","orig"})
                            if(body[field]!=null) ((IList<JsonNode?>)blobs).Add(body[field]!.DeepClone());
                        if(body["richBlocks"] is JsonArray rich)
                            foreach(var block in rich) ((IList<JsonNode?>)blobs).Add(block!.DeepClone());
                        wire["blobs"]=blobs;
                    }
                }
                ((IList<JsonNode?>)changes).Add(wire);
            }
            var reply=await sender.SyncRequest("sync",new(){["cursor"]=0,["changes"]=changes},sender.SyncToken!,ct);
            var accepted=reply["accepted"]!.AsArray();
            Check(accepted.Count==labels.Length,"服务端接受 "+string.Join(",",labels));
            foreach(var r in accepted) bases[(string)r!["id"]!]=(long)r["seq"]!;
            await sync.SyncNowAsync(ct);
        }
        StoredClip? Find(string label)=>history.CloudLookup(owner,(string)records[label]["id"]!);
        Task Wait(Func<bool> condition,string label)=>Until(()=>Task.FromResult(condition()),label,()=>sync.State+"/"+sync.ErrorCode);

        await Send(phone,"text","colors.jpg");
        await Send(browser,"link","colors.png","long");
        foreach(string label in new[]{"text","link","colors.jpg","colors.png","long"})
        {
            await Wait(()=>Find(label)!=null,label+" 进入历史");
            var stored=Find(label)!;
            var shown=history.Snapshot().Single(e=>e.Id==stored.Entry.Id);
            var body=JsonNode.Parse((string)records[label]["plaintext_json"]!)!;
            Check(shown.Source=="" && shown.SourceDevice=="fixture" && shown.Kind.ToString()==(string?)body["kind"],label+" 来源和类型");
            if(shown.Kind==ClipKind.Image)
            {
                sync.EnsureThumbnail(shown.Id);
                await Wait(()=>File.Exists(Find(label)?.Entry.Thumbnail?.Path),"图片预览已下载");
                Check((await sync.FetchOriginalAsync(shown.Id,ct)).Ok,"下载原图");
            }
            await history.PasteAsync(shown.Id,false,0,ct);
            var pasted=writer.Last!;
            if(shown.Kind==ClipKind.Image)
            {
                var bytes=File.ReadAllBytes(pasted.ContentPath!);
                Check(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(folder,label))) && ClipboardPixels.Hash(bytes)==stored.SyncHash,"粘贴原图像素 "+label);
            }
            else Check(pasted.Text==(label=="long"?(string?)data["long_text"]:(string?)body["text"]),label+" 粘贴文字");
        }

        var reference=create("reference",owner);
        var input=new ClipFixture();
        using var local=new ClipboardHistory(reference,input,input,new WindowsClipboardImages());
        await local.Ready;
        foreach (var sample in data["hashes"]!.AsArray().Where(s=>s!["text"]!=null))
        {
            string value=(string)sample!["text"]!;
            input.Copy(new(Text:value));
            var item=local.Snapshot().Single(e=>e.Text==value);
            Check(local.Lookup(item.Id)!.SyncHash==(string?)sample["h"],"捕获原文指纹");
            local.Delete(item.Id);
        }
        input.Copy(new(Text:"格式原文",Formats:new("<b>fixture</b>"u8.ToArray(),@"{\rtf1 fixture}"u8.ToArray())));
        var referenceId=local.Snapshot().Single().Id;
        await Send(browser,"before-edit");
        await Wait(()=>Find("before-edit")?.Entry.Rich==true,"编辑前带格式");
        local.UpdateText(referenceId,"https://example.test/edited");
        await Send(browser,"after-edit");
        await Wait(()=>Find("after-edit")?.Entry.Rich==false,"编辑后去格式");
        var actual=Find("after-edit")!;
        var expected=local.Lookup(referenceId)!;
        Check(actual.Entry.Kind==expected.Entry.Kind && actual.Entry.Text==expected.Entry.Text &&
            actual.SyncHash==expected.SyncHash && history.Formats(actual)==null,"本机编辑和远端编辑一致");

        foreach(string stage in new[]{"create","rename","recolor","delete"})
        {
            switch(stage)
            {
                case "create": local.SetTags(referenceId,["初名"]); break;
                case "rename": local.UpdateTag("初名","新名",2); break;
                case "recolor": local.UpdateTag("新名","新名",4); break;
                case "delete": local.DeleteTag("新名"); break;
            }
            await Send(phone,"tag-"+stage,"clip-"+stage);
            await Wait(()=>history.Tags().SequenceEqual(local.Tags()) &&
                Find("text")!.Entry.Tags.SequenceEqual(local.Lookup(referenceId)!.Entry.Tags),"定义及逐条引用 "+stage);
        }

        await Send(browser,"note-tag-create","note-before");
        var noteId=SampleId("note");
        await Wait(()=>notes.Find(noteId)?.Tags.SequenceEqual(["初名"])==true,"备忘录引用初名");
        await Send(browser,"note-tag-retire","note-tag-rename","note-after");
        await Wait(()=>notes.Find(noteId)?.Tags.SequenceEqual(["新名"])==true,"备忘录改名同步");
        Check(notes.Tags.Single()==new NoteTag("新名",2) && notes.Find(noteId)!.Modified.ToUnixTimeMilliseconds()==SampleTime+1,"定义、引用和修改时间");
        var localNotes=new NoteStore(()=>Pane.Services.Clipboard.StorageLocation.ResolveMemo(reference.DirectoryPath,reference.Current.Storage).Path,reference.StorageSync,File.Delete);
        await localNotes.Completion;
        var localNote=localNotes.Add("合成备忘录");
        localNotes.CreateTag("初名",2);
        localNotes.SetTags(localNote.Id,["初名"]);
        localNotes.UpdateTag("初名","新名",2);
        await localNotes.Completion;
        Check(localNotes.Tags.SequenceEqual(notes.Tags) && localNotes.Find(localNote.Id)!.Tags.SequenceEqual(notes.Find(noteId)!.Tags),"备忘录本机与接收结果一致");

        string echo="电脑复制，手机回传";
        source.Copy(new(Text:echo));
        await Wait(()=>history.Snapshot().Any(e=>e.Text==echo),"本机已复制");
        var localEcho=history.Lookup(history.Snapshot().Single(e=>e.Text==echo).Id)!;
        var echoId=SampleId("echo");
        var echoBody=JsonNode.Parse((string)records["text"]["plaintext_json"]!)!;
        echoBody["text"]=echo; echoBody["h"]=TextFingerprint(echo);
        echoBody["copied"]=localEcho.Entry.CopiedAt.ToUnixTimeMilliseconds();
        records["echo"]=new(){["c"]="clip",["id"]=echoId,["plaintext_json"]=echoBody.ToJsonString(),
            ["data"]=SyncCrypto.Encrypt(phone.DataKey,"clip",echoId,echoBody.ToJsonString())};
        await Send(phone,"echo");
        await Wait(()=>history.CloudLookup(owner,echoId)!=null,"回传已处理");
        Check(history.Snapshot().Count(e=>e.Text==echo)==1 && Find("echo")!.Entry.Id==localEcho.Entry.Id,"新云 id 同指纹合并");
        await MobileLoginKinds(reference.DirectoryPath);
        Console.WriteLine($"PASS mobile sync assertions={checks}");
    }

    static async Task MobileLoginKinds(string path)
    {
        var fake=new Fake();
        await using var account=new AccountService(path,"0.1.110",fake);
        var devices=new JsonArray();
        foreach(string? kind in new string?[]{"windows","ios","web",null,"unknown"})
        {
            var row=new JsonObject{["id"]=kind??"old",["name"]="fixture",["current"]=kind=="windows",
                ["first_seen_at"]=1,["last_seen_at"]=1};
            if(kind!=null) row["kind"]=kind;
            ((IList<JsonNode?>)devices).Add(row);
        }
        var kinds=new[]{DeviceKind.Windows,DeviceKind.Ios,DeviceKind.Web,DeviceKind.Windows,DeviceKind.Windows};
        var profile=Me.DeepClone();
        profile["avatar"]=null;
        fake.Expect("POST","auth/register",(req,b)=>Json(new JsonObject{["token"]="fixture",
            ["wrapped_key"]=b["wrapped_key"]!.DeepClone(),["me"]=profile,["devices"]=devices.DeepClone()}));
        Check((await account.RegisterAsync("mobile@example.test","123456","fixture-only","夹具",new("t","p",true),default)).Ok &&
            account.LoginDevices.Select(d=>d.Kind).SequenceEqual(kinds),"登录成功响应的设备");
        fake.Expect("GET","devices",(req,b)=>Json(new JsonObject{["devices"]=devices.DeepClone()}));
        Check((await account.GetDevicesAsync(default)).Value!.Select(d=>d.Kind).SequenceEqual(kinds),"设备列表响应");
        fake.Expect("POST","auth/register",(req,b)=>Json(new JsonObject{["error"]="device_limit",["pending_token"]="fixture-pending",["devices"]=devices.DeepClone()},409));
        var limited=await account.RegisterAsync("another@example.test","123456","fixture-only","夹具",new("t","p",true),default);
        Check(limited.Error=="device_limit" && limited.Value!.Devices.Select(d=>d.Kind).SequenceEqual(kinds),"设备上限响应");
    }
}
