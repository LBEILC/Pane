using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Pane.Contracts;
using Pane.Services.Cloud;
using Pane.Services.Clipboard;
using Pane.Settings;

internal static partial class Program
{
    static async Task SignedPeer187(string root)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var account = new AccountService(root,"1.0.0");
        string device = account.DeviceId;
        using var identity = new LanCredentials(account,account.LanSecrets,account.LanSessionLock,account.SyncToken!,"fixture187",device);
        await identity.Refresh(0,lifetime.Token); using var cert=identity.Certificate();
        string path=Path.Combine(root,"sample.bin");
        var (items,times)=await ClipFileStore.Snapshot([path],lifetime.Token);
        var item=items[0] with {FileId=SampleId("live187-file"),Version=SampleId("live187-version")};
        var listener=new TcpListener(IPAddress.Loopback,0){ExclusiveAddressUse=true};listener.Start();
        var serve=new LanServer().Listen(listener,identity,cert,account.DataKey,(id,ver)=>id==item.FileId&&ver==item.Version?(item,times[0]):null,lifetime.Token);
        Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);Console.Out.Flush();
        try {await Console.In.ReadLineAsync(lifetime.Token);}
        finally {lifetime.Cancel();try{await serve;}catch(Exception e) when(e is OperationCanceledException or SocketException or ObjectDisposedException){}}
    }

    static async Task LiveFiles187(Func<string,string,SettingsStore> store, Func<string,bool,string> sql)
    {
        const string owner="fixture187";
        var a=store("sender187",owner);var b=store("receiver187",owner);
        byte[] sample=Pattern(1048577,7);
        string path=Path.Combine(a.DirectoryPath,"sample.bin");await File.WriteAllBytesAsync(path,sample);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(95));var ct=timeout.Token;
        await using var source=new AccountService(a.DirectoryPath,"1.0.0");
        await using var dest=new AccountService(b.DirectoryPath,"1.0.0");
        var plans = await dest.GetTrafficPlansAsync(ct);
        Check(plans.Value is { Purchasable:true, Plans.Count:>0 }, "本机订阅账号查询流量包档位");
        var (files,times)=await ClipFileStore.Snapshot([path],ct);
        var f=files[0] with{FileId=SampleId("live187-file"),Version=SampleId("live187-version")};
        using var creds=new LanCredentials(dest,dest.LanSecrets,dest.LanSessionLock,dest.SyncToken!,owner,dest.DeviceId);
        await creds.Refresh(0,ct);Check(creds.Valid,"paysvc 签发接收端凭据");
        using var cert=creds.Certificate();
        var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add("--signed-peer-187");start.ArgumentList.Add(a.DirectoryPath);
        using var child=Process.Start(start)!;int port=0;
        var cache=new ClipFileStore(b);
        try
        {
            string? row=await child.StandardOutput.ReadLineAsync(ct);
            if(!int.TryParse(row,out port))throw new Exception(await child.StandardError.ReadToEndAsync(ct));
            var received=await LanClient.Connect(new(IPAddress.Loopback,port),IPAddress.Loopback,creds,cert,async(dev,link)=>
            {
                Check(dev==source.DeviceId,"paysvc 签名关联 TLS 对端");
                await link.WriteJson(new(){["op"]="GET",["file_id"]=f.FileId,["ver"]=f.Version,["from_chunk"]=0},ct);
                Check((int?)(await link.ReadJson(ct))["n"]==2,"局域网两块");
                return await cache.Receive(f,dest.DataKey,(_,buf,t)=>link.ReadChunk(buf,t),async t=>
                { if((bool?)(await link.ReadJson(t))["done"]!=true)throw new InvalidDataException(); },_=>{},()=>{},ct);
            },ct);
            Check((await File.ReadAllBytesAsync(received,ct)).SequenceEqual(sample),"局域网实际明文");
            Check((await dest.GetTrafficLedgerAsync(null,ct)).Value?.Entries.Count==0,"直传账本为空");
        }
        finally
        {
            if(!child.HasExited)
            {
                await child.StandardInput.WriteLineAsync();
                try{await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));}
                catch(TimeoutException){child.Kill(true);await child.WaitForExitAsync();throw;}
            }
        }
        var sender=new AccountService.Relay(source,source.SyncToken!);var receiver=new AccountService.Relay(dest,dest.SyncToken!);
        string clip=SampleId("live187-clip");string obj=await sender.Upload(f,clip,times[0],source.DataKey,ct);
        Check(await receiver.Object(f,clip,source.DeviceId,ct)==obj,"服务端暂存就绪");
        string relayPath=await receiver.Fetch(cache,f,obj,dest.DataKey,_=>{},()=>{},ct);
        Check((await File.ReadAllBytesAsync(relayPath,ct)).SequenceEqual(sample),"两路 SHA-256 和明文相同");
        var entry=(await dest.GetTrafficLedgerAsync(null,ct)).Value!.Entries.Single();
        Check(entry.Kind==CloudTrafficKind.Relay && entry.MonthlyBytes+entry.PackBytes==sample.Length+34,"中转实际下行只结算一条");
        await sender.Delete(obj,ct);
        Check((await source.RefreshAsync(ct)).Ok && (await dest.RefreshAsync(ct)).Ok,"刷新真实订阅");
        foreach (var s in new[]{a,b}) s.Update(state=>state with { SyncOptions=state.SyncOptions with {
            Clipboard=true, Notes=false, Usage=false, Settings=false, WriteToSystemClipboard=false } });
        var input=new ClipFixture(); var output=new ClipFixture();
        using var historyA=new ClipboardHistory(a,input,input,new WindowsClipboardImages());
        using var historyB=new ClipboardHistory(b,output,output,new WindowsClipboardImages());
        await Task.WhenAll(historyA.Ready,historyB.Ready);
        await using var syncA=new SyncService(a,source); await using var syncB=new SyncService(b,dest);
        await Ready(syncA);await Ready(syncB);
        input.Copy(new(Files:[path],Source:"sample",Program:"fixture.exe"));
        await syncA.SyncNowAsync(ct);
        await Until(async()=>{await syncB.SyncNowAsync(ct);return historyB.Snapshot().Any(e=>e.FileItems?.Count==1);},"真实 v2 条目下行");
        var remote=historyB.Snapshot().Single(e=>e.FileItems?.Count==1);
        Check(remote.Files?.Count==0 && remote.FileItems![0].State==ClipFileState.Remote && output.Writes==0,"收到清单不自动拉文件");
        var transfer=(IClipboardFileTransfer)syncB;
        await Until(()=>Task.FromResult(transfer.Status.Lan is ClipLanState.Ready or ClipLanState.NoNetwork or ClipLanState.Blocked),"实际文件服务启动");
        await Task.Delay(3500,ct);
        var local = historyA.CloudSnapshot(owner,"clip").Clips.Single();
        string State() => $"发送端 {((IClipboardFileTransfer)syncA).Status.Lan}，源索引 {local.FileWriteTimes?.Length}，暂存 {sql("SELECT count(*) FROM relay_objects WHERE state='ready'",true)}，补传 {sql("SELECT count(*) FROM relay_requests",true)}";
        var fetched=await transfer.FetchAsync(remote.Id,null,ct);
        Check(fetched.Ok && (await File.ReadAllBytesAsync(historyB.Lookup(remote.Id)!.Entry.Files!.Single(),ct)).SequenceEqual(sample),
            "App.Sync 接口真实领取 " + fetched.Error + " " + State());
        var timer=Stopwatch.StartNew();
        await syncB.ApplyAsync(syncB.Options with { Clipboard=false },ct);
        Check(transfer.Status.Lan==ClipLanState.Off && timer.ElapsedMilliseconds<1000,"关闭文件能力的一秒界限");
        string latePath = Path.Combine(a.DirectoryPath, "requested.bin");
        await File.WriteAllBytesAsync(latePath, [42], ct);
        input.Copy(new(Files:[latePath], Source:"sample", Program:"fixture.exe"));
        input.Copy(new(Text:"cancel proactive upload", Source:"sample", Program:"fixture.exe"));
        await syncA.SyncNowAsync(ct);
        var late = historyA.CloudSnapshot(owner,"clip").Clips.Single(c => c.Entry.Files?.Contains(latePath) == true);
        var lateFile = late.Entry.FileItems!.Single();
        try { await receiver.Object(lateFile, late.Replica!.Id, source.DeviceId, ct); throw new InvalidOperationException("防抖期间仍主动暂存"); }
        catch (AccountService.Failure e) when (e.Code == "relay_pending") { }
        await Until(() => Task.FromResult(sql("SELECT count(*) FROM relay_requests WHERE state='done'",true) != "0"), "长轮询唤醒补传");
        string requested = await receiver.Object(lateFile, late.Replica!.Id, source.DeviceId, ct);
        string saved = await receiver.Fetch(cache,lateFile,requested,dest.DataKey,_=>{},()=>{},ct);
        Check((await File.ReadAllBytesAsync(saved,ct)).SequenceEqual(new byte[]{42}), "补传文件内容");
        string exact = Path.Combine(a.DirectoryPath, "relay-limit.bin");
        using (var stream = File.Create(exact)) stream.SetLength(ClipFileLimits.RelayMaxBytes);
        var (limitItems, limitTimes) = await ClipFileStore.Snapshot([exact], ct);
        var limit = limitItems.Single();
        string objectId = await sender.Upload(limit, SampleId("limit-clip"), limitTimes.Single(), source.DataKey, ct);
        string limitPath = await receiver.Fetch(cache, limit, objectId, dest.DataKey, _=>{}, ()=>{}, ct);
        using (var stream = File.OpenRead(limitPath))
            Check(stream.Length == ClipFileLimits.RelayMaxBytes && Convert.ToHexString(await SHA256.HashDataAsync(stream,ct)) == limit.Sha256, "真实中转 20 MiB 边界");
        await sender.Delete(objectId, ct);
        Console.WriteLine($"PASS 本机 paysvc 双进程 TLS、局域网账本 0 条、中转账本 1 条 {entry.MonthlyBytes+entry.PackBytes} B，双方 SHA-256 一致，20 MiB 边界领取成功");
    }
}
