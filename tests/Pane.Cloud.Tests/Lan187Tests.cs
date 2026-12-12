using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NSec.Cryptography;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Cloud;
using Pane.Settings;

internal static partial class Program
{
    // 测试签发器只接收进程内模拟请求。签名覆盖传输的原始 UTF-8，TLS 使用真实 Schannel。
    sealed class LanIssuer(string device, string scenario) : HttpMessageHandler
    {
        internal string Device { get; set; } = device;
        internal int RelayCalls;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? HandleRelay;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var alg = SignatureAlgorithm.Ed25519;
            using var key = Key.Import(alg, SHA256.HashData("187 synthetic issuer"u8), KeyBlobFormat.RawPrivateKey);
            string path = req.RequestUri!.AbsolutePath;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (path.Contains("/relay/"))
            {
                Interlocked.Increment(ref RelayCalls);
                return HandleRelay == null ? throw new Exception("非中转用例触发中转") : await HandleRelay(req,ct);
            }
            if (path.EndsWith("/keys")) return Json(new JsonObject { ["keys"] = new JsonArray(new JsonObject
                { ["kid"]="test", ["alg"]="Ed25519", ["not_before"]=now-10, ["not_after"]=now+864000,
                    ["pub"]=CloudKeys.Encode(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)) }) });
            if (path.EndsWith("/revocations"))
                return Json(new JsonObject { ["seq"]=1, ["revoked"]=scenario == "revoke" ?
                    new JsonArray(new JsonObject { ["dev"]="client", ["at"]=now }) : new JsonArray() });
            if (!path.EndsWith("/credential")) throw new InvalidDataException();
            var spki = CloudKeys.Decode((string)JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!["spki"]!);
            var b = new JsonObject { ["v"]=1, ["acct"]=SampleId(scenario == "account" ? "other" : "same"),
                ["dev"]=Device, ["spki"]=CloudKeys.Encode(SHA256.HashData(scenario == "spki" ? new byte[4] : spki)),
                ["iat"]=now-4, ["exp"]=scenario == "expired" ? now-1 : now+604790, ["serial"]=SampleId(Device), ["kid"]="test" };
            var bytes = Encoding.UTF8.GetBytes(b.ToJsonString());
            byte[] signature = alg.Sign(key,bytes);
            if (scenario == "signature") signature[0] ^= 1;
            return Json(new JsonObject { ["credential"]=CloudKeys.Encode(bytes), ["sig"]=CloudKeys.Encode(signature), ["kid"]="test",
                ["expires_at"]=now+604790, ["renew_after"]=now+345500 });
        }
    }

    static AccountService LanAccount(string root, string dev, HttpMessageHandler handler)
    {
        var secrets = new SecretStore(Path.Combine(root, "cloud"));
        secrets.Write("session.dpapi", new JsonObject { ["id"]="owner", ["token"]="fixture",
            ["key"]=CloudKeys.Encode(SHA256.HashData("file"u8)) }.ToJsonString());
        return new AccountService(root, "fixture", handler:handler, machine:dev);
    }

    static async Task LanPeer187(string root, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string file = Path.Combine(root, "source.bin"); Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(file, Pattern(8193,5));
        var snapshot = await ClipFileStore.Snapshot([file], timeout.Token);
        var item = snapshot.Items[0] with { FileId=SampleId("tls-file"), Version=SampleId("tls-ver") };
        await using var account = LanAccount(root,"server",new LanIssuer("server",scenario));
        using var creds = new LanCredentials(account,account.LanSecrets,account.LanSessionLock,"fixture","owner","server");
        await creds.Refresh(0, timeout.Token);
        using var cert = creds.Certificate();
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse=true }; listener.Start();
        var server = new LanServer().Listen(listener,creds,cert,account.DataKey,(id,ver) =>
            id == item.FileId && ver == item.Version ? (item, snapshot.Times[0]) : null,timeout.Token);
        Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port); Console.Out.Flush();
        try { await Console.In.ReadLineAsync(timeout.Token); }
        finally
        {
            timeout.Cancel();
            try { await server; } catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
    }

    static async Task CancelSocket187(string root, int port, LanCredentials creds,
        System.Security.Cryptography.X509Certificates.X509Certificate2 cert, byte[] key, CancellationToken ct)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new SettingsStore(Path.Combine(root, "cancel"), Defaults());
        settings.Load();
        var cache = new ClipFileStore(settings);
        var item = new ClipFileItem(SampleId("cancel"), SampleId("ver"), "cancel.bin", 1, "");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var transfer = LanClient.Connect(new(IPAddress.Loopback, port), IPAddress.Loopback, creds, cert,
            (_, link) => cache.Receive(item, key, async (_, buf, token) =>
            {
                // 对端仍在等 GET，此处稳定停在真实 TLS 读取上。
                opened.TrySetResult();
                await link.ReadChunk(buf, token);
            }, _ => Task.CompletedTask, _ => {}, () => {}, cancel.Token), cancel.Token);
        await opened.Task.WaitAsync(ct);
        string partial = Path.Combine(cache.Root, "partial");
        Check(Directory.EnumerateFiles(partial, "*.part").Count() == 1, "取消前存在在途文件");
        var elapsed = Stopwatch.StartNew();
        cancel.Cancel();
        try { await transfer; throw new InvalidOperationException("取消后仍完成传输"); }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or IOException) { }
        while (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c => c.State == TcpState.Established &&
            (c.LocalEndPoint.Port == port || c.RemoteEndPoint.Port == port)) && elapsed.ElapsedMilliseconds < 1000)
            await Task.Delay(10, ct);
        Check(elapsed.ElapsedMilliseconds < 1000 && !Directory.EnumerateFiles(partial, "*.part").Any(), "取消后一秒内关闭 socket 并删除残片");
    }

    static async Task LanTests187()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Lan187-");
        foreach (string scenario in new[] {"valid","account","expired","spki","signature","revoke","self"})
        {
            string root = Path.Combine(Path.GetTempPath(),scenario);
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardOutput=true, RedirectStandardInput=true, RedirectStandardError=true };
            foreach (var arg in new[] {"--peer-187",Path.Combine(root,"server"),scenario == "revoke" ? "revoke" : "valid"}) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            int port = 0;
            try
            {
                string? line = await child.StandardOutput.ReadLineAsync(timeout.Token);
                if (!int.TryParse(line,out port)) throw new Exception(await child.StandardError.ReadToEndAsync(timeout.Token));
                string dev = scenario == "self" ? "server" : "client";
                await using var account = LanAccount(Path.Combine(root,"client"), dev, new LanIssuer(dev,scenario));
                using var creds = new LanCredentials(account,account.LanSecrets,account.LanSessionLock,"fixture","owner",dev);
                await creds.Refresh(0,timeout.Token); using var cert = creds.Certificate();
                bool ok = false;
                try
                {
                    ok = await LanClient.Connect(new(IPAddress.Loopback,port),IPAddress.Loopback,creds,cert,async (peer,link) =>
                    {
                        var item = new ClipFileItem(SampleId("tls-file"),SampleId("tls-ver"),"source.bin",8193,
                            Convert.ToHexString(SHA256.HashData(Pattern(8193,5))));
                        await link.WriteJson(new() { ["op"]="GET", ["file_id"]=item.FileId, ["ver"]=item.Version, ["from_chunk"]=0 }, timeout.Token);
                        var header = await link.ReadJson(timeout.Token);
                        if ((long?)header["len"] != item.Length) throw new InvalidDataException();
                        var packet = new byte[item.Length+17]; await link.ReadChunk(packet,timeout.Token);
                        using var crypto = new ClipFileCrypto(account.DataKey,item);
                        var bytes = new byte[item.Length]; crypto.Decrypt(0,packet,bytes);
                        return peer == "server" && (bool?)(await link.ReadJson(timeout.Token))["done"] == true &&
                            Convert.ToHexString(SHA256.HashData(bytes)) == item.Sha256;
                    },timeout.Token);
                }
                catch (Exception e) when (scenario != "valid" && e is AuthenticationException or IOException or SocketException) { }
                Check(ok == (scenario == "valid"),"TLS " + scenario);
                if (ok) await CancelSocket187(root, port, creds, cert, account.DataKey, timeout.Token);
            }
            finally
            {
                if (!child.HasExited)
                {
                    await child.StandardInput.WriteLineAsync();
                    try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                    catch (TimeoutException) { child.Kill(true); await child.WaitForExitAsync(); throw; }
                }
            }
            Check(child.ExitCode == 0 && !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Contains(new IPEndPoint(IPAddress.Loopback,port)),
                "双进程退出无监听 " + scenario);
        }
        Console.WriteLine("PASS 187 双进程 TLS 1.3：同账号下载；跨账号、过期、SPKI、签名、撤销、自身设备均被拒绝");
    }
}
