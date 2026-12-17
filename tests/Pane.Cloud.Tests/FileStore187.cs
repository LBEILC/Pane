using System.Diagnostics;
using System.Security.Cryptography;
using Pane.Contracts;
using Pane.Services.Cloud;
using Pane.Settings;

internal static partial class Program
{
    static async Task FileStore187()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Store187-");
        string dir = Path.GetTempPath();
        var settings = new SettingsStore(dir, Defaults()); settings.Load();
        var cache = new ClipFileStore(settings);
        byte[] key = SHA256.HashData("fixture"u8);
        await MoveDuringSend(dir, key);
        const int length = 128 * 1048576 + 1;
        string path = Path.Combine(dir,"sample.bin");
        await using (var output = File.Create(path))
        {
            byte[] block = Pattern(1048576,4);
            for (int i=0;i<128;i++) await output.WriteAsync(block);
            await output.WriteAsync(block.AsMemory(0,1));
        }
        var snapshot = await ClipFileStore.Snapshot([path],default);
        var f = snapshot.Items.Single();
        Check(f.Length == length && !f.Relayable,"大文件路由");
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using var process = Process.GetCurrentProcess();
        long start = process.PrivateMemorySize64, peak = start;
        using var crypto = new ClipFileCrypto(key,f);
        var plain = Pattern(1048576,4);
        var final = await cache.Receive(f,key,(i,packet,ct) =>
        {
            crypto.Encrypt(i,plain.AsSpan(0,crypto.PlainSize(i)),packet.Span);
            process.Refresh(); peak = Math.Max(peak,process.PrivateMemorySize64); return Task.CompletedTask;
        },_=>Task.CompletedTask,_=>{},()=>{},default);
        using (var stream=File.OpenRead(final)) Check(Convert.ToHexString(await SHA256.HashDataAsync(stream))==f.Sha256,"大文件校验");
        long delta = peak - start;
        Console.WriteLine($"128 MiB + 1 逐块接收进程私有内存峰值增量 {delta} B");
        Check(delta < 64L * 1048576,"大文件内存上限");
        try { using var invalid = new ClipFileCrypto(key,f with { Length=ClipFileLimits.LanMaxBytes+1 }); throw new Exception(); }
        catch (InvalidDataException) { }
        await File.WriteAllBytesAsync(path,[1,2,3]);
        try { await ClipFileStore.Send(f,snapshot.Times[0],key,0,(_,_,_)=>throw new Exception(),default); throw new Exception(); }
        catch (IOException e) when (e.Message == "source_changed") { }
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            try { await ClipFileStore.Snapshot([path], default); throw new Exception("正在写入的文件被纳入快照"); }
            catch (IOException e) when (e.Message == "source_changed") { }
        }
        try { await ClipFileStore.Snapshot([dir], default); throw new Exception("目录被纳入快照"); }
        catch (IOException e) when (e.Message == "source_changed") { }
        try { await ClipFileStore.Snapshot(Enumerable.Repeat(path, 101).ToArray(), default); throw new Exception("超大组"); }
        catch (InvalidDataException e) when (e.Message == "too_large") { }
        var tiny = (await ClipFileStore.Snapshot([path],default)).Items[0];
        using var smallCrypto = new ClipFileCrypto(key,tiny);
        Task Get(int i, Memory<byte> buffer,CancellationToken ct) { smallCrypto.Encrypt(i,new byte[]{1,2,3},buffer.Span);return Task.CompletedTask; }
        var first = await cache.Receive(tiny with {Name="CON"},key,Get,_=>Task.CompletedTask,_=>{},()=>{},default);
        var second = await cache.Receive(tiny with {Name="CON"},key,Get,_=>Task.CompletedTask,_=>{},()=>{},default);
        Check(Path.GetFileName(first)=="_CON" && Path.GetFileName(second)=="_CON (2)","保留名和同名冲突");
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var downloading = cache.Receive(tiny,key,async (_,_,ct)=>{began.SetResult();await Task.Delay(Timeout.Infinite,ct);},
            _=>Task.CompletedTask,_=>{},()=>{},cancel.Token);
        await began.Task;
        var clock = Stopwatch.StartNew();cancel.Cancel();
        try { await downloading; throw new Exception(); } catch (OperationCanceledException) { }
        Check(clock.ElapsedMilliseconds < 1000 && !Directory.EnumerateFiles(Path.Combine(cache.Root,"partial")).Any(),"取消及时删除部分文件");
        File.Move(path, path + ".moved");
        try { await ClipFileStore.Send(tiny,0,key,0,(_,_,_)=>throw new Exception(),default); throw new Exception(); }
        catch (IOException e) when (e.Message == "source_changed") { }
        File.Delete(path + ".moved");
        try { await ClipFileStore.Send(f,snapshot.Times[0],key,0,(_,_,_)=>throw new Exception(),default);throw new Exception(); }
        catch (IOException) { }
        Console.WriteLine("PASS 187 文件快照、缓存、取消和内存边界");
    }

    static async Task MoveDuringSend(string dir, byte[] key)
    {
        string path = Path.Combine(dir, "cut.bin");
        string moved = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "target")).FullName, "renamed.bin");
        var data = new byte[ClipFileLimits.ChunkBytes + 1];
        foreach (bool delete in new[] { false, true })
        {
            File.WriteAllBytes(path, data);
            var snapshot = await ClipFileStore.Snapshot([path], default);
            int writes = 0, changed = 0;
            try
            {
                await ClipFileStore.Send(snapshot.Items[0], snapshot.Times[0], key, 0, (_, _, _) =>
                {
                    writes++;
                    if (delete) File.Delete(path);
                    else
                    {
                        File.Move(path, moved);
                        File.WriteAllBytes(path, data);
                    }
                    return Task.CompletedTask;
                }, default, () => changed++);
                throw new Exception("源文件移走后仍完成发送");
            }
            catch (IOException e) when (e.Message == "source_changed") { }
            Check(writes == 1 && changed == 1, "移走并同名替换或删除时停止发送，通知源文件变更");
            if (delete) Check(!File.Exists(path), "发送中删除的文件立即释放");
            else
            {
                using var handle = File.OpenHandle(moved, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Check(RandomAccess.GetLength(handle) == data.Length, "移走的源文件可独占打开");
            }
        }
    }
}
