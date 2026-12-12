using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Services.Cloud;
using Pane.Settings;

internal static partial class Program
{
    static async Task RelayTests187()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Relay187-");
        string root = Path.GetTempPath();
        const string owner = "owner", dev = "receiver";
        var issuer = new LanIssuer(dev,"valid");
        await using var account = LanAccount(root,dev,issuer);
        var settings = new SettingsStore(root, Defaults()); settings.Load();
        var source = new ClipFixture();
        using var history = new ClipboardHistory(settings,source,source,new WindowsClipboardImages()); await history.Ready;
        issuer.Device = account.DeviceId;
        var key = account.DataKey;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var transfer = new ClipFileTransfer(settings,account,"fixture",owner,key,timeout.Token,()=>{},_=>{},new LanDiscovery(()=>[]));
        while (transfer.Status.Lan != ClipLanState.NoNetwork) await Task.Delay(10,timeout.Token);
        (string Clip,ClipFileItem File) Add(string name, long len, bool pinned=false)
        {
            var now = DateTimeOffset.UtcNow; string record = SampleId(name + "-clip");
            byte[] plain = len <= 1048576 ? Pattern((int)len,5) : [];
            var f = new ClipFileItem(SampleId(name),SampleId(name+"-ver"),name,len,Convert.ToHexString(SHA256.HashData(plain)));
            var e = new ClipEntry("",ClipKind.Files,null,[],null,null,null,"sample",null,now,pinned) { FileItems=[f] };
            return (history.CloudApply(e,new(owner,record,"remote",now.ToUnixTimeMilliseconds(),0,0),null)!.Entry.Id,f);
        }
        var boundary = Add("exact", ClipFileLimits.RelayMaxBytes);
        Check(transfer.Probe(boundary.Clip,boundary.File.FileId).Route==ClipFileRoute.Relay,"恰好 20 MiB 可中转");
        var big = Add("big", ClipFileLimits.RelayMaxBytes+1);
        Check(transfer.Probe(big.Clip,big.File.FileId).Error=="lan_only" &&
            (await transfer.Fetch(big.Clip,null,false,timeout.Token)).Error=="lan_only" && issuer.RelayCalls==0,"20 MiB + 1 零中转请求");
        var huge = Add("huge",ClipFileLimits.LanMaxBytes+1);
        Check((await transfer.Fetch(huge.Clip,null,false,timeout.Token)).Error=="too_large" && issuer.RelayCalls==0,"4 GiB + 1 零请求");
        var first = Add("A", 8193); var keep = Add("B",8193,true); var tagged=Add("C",8193);
        history.SetTags(tagged.Clip,["fixture"]);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool wait = false;
        var finished = new List<bool>();
        ClipFileItem served = first.File;
        issuer.HandleRelay = async (req,ct) =>
        {
            string path=req.RequestUri!.AbsolutePath;
            if(path.EndsWith("/objects")) return Json(new JsonObject { ["state"]="ready", ["object"]="ro_fixture" });
            if(path.EndsWith("/claim")) return Json(new JsonObject { ["claim"]="rc_fixture" });
            if(path.EndsWith("/finish"))
            {
                var body=JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
                finished.Add((bool)body["ok"]!); return Json(new JsonObject());
            }
            Check(path.EndsWith("/chunks/0") && req.Headers.GetValues("X-Pane-Claim").Single()=="rc_fixture","领取和分块绑定");
            if(wait) {stalled.TrySetResult();await Task.Delay(Timeout.Infinite,ct);}
            using var crypto=new ClipFileCrypto(key,served);var packet=new byte[served.Length+17];
            crypto.Encrypt(0,Pattern((int)served.Length,5),packet);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new ByteArrayContent(packet)};
        };
        async Task Fetch((string Clip,ClipFileItem File) entry)
        {
            served=entry.File;
            Check((await transfer.Fetch(entry.Clip,null,false,timeout.Token)).Ok,"中转领取 " + entry.File.Name);
        }
        ClipFileItem Item(string clip) => history.Lookup(clip)!.Entry.FileItems!.Single();
        await Fetch(first); await Fetch(keep); await Fetch(tagged);
        Check(finished.SequenceEqual([true,true,true]),"三次校验后结算");
        File.SetLastAccessTimeUtc(Item(first.Clip).LocalPath!, DateTime.UtcNow.AddDays(-15));
        var next=Add("D",8193);await Fetch(next);
        Check(Item(first.Clip).State==ClipFileState.Evicted,"14 天淘汰");
        await transfer.Clear(timeout.Token);
        Check(Item(keep.Clip).State==ClipFileState.Ready && Item(tagged.Clip).State==ClipFileState.Ready &&
            Item(next.Clip).State==ClipFileState.Evicted && !Directory.EnumerateFiles(Path.Combine(root,"Received","partial")).Any(),
            "清理保护固定和标签");
        await Fetch(first);
        Check(Item(first.Clip).State==ClipFileState.Ready,"Evicted 可重新领取");
        settings.Update(s=>s with { Clipboard=s.Clipboard with { FileCacheMegabytes=1 } });
        var older=Add("older",700000); var newer=Add("newer",700000);
        await Fetch(older); await Fetch(newer);
        Check(Item(older.Clip).State==ClipFileState.Evicted && Item(newer.Clip).State==ClipFileState.Ready &&
            Item(keep.Clip).State==ClipFileState.Ready && Item(tagged.Clip).State==ClipFileState.Ready, "按 LRU 和剩余容量清理");
        wait=true;served=next.File;
        var active=transfer.Fetch(next.Clip,null,false,timeout.Token);
        await stalled.Task.WaitAsync(timeout.Token);
        var clock=Stopwatch.StartNew();transfer.Cancel(next.Clip,null);
        Check((await active).Error=="canceled" && !finished[^1] && clock.ElapsedMilliseconds<1000 &&
            !Directory.EnumerateFiles(Path.Combine(root,"Received","partial")).Any(),"取消中转立即中止 I/O，删除残片并 finish false");
        Console.WriteLine("PASS 187 中转路由、实际块校验、取消结算、缓存保护和重复领取");
    }
}
