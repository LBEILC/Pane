using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Pane.Contracts;
using Pane.Services.Cloud;

internal static partial class Program
{
    // 回环测试只信任本次生成的证书，不安装根证书，也不修改系统 TLS 配置。
    sealed class DavFixture : IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);
        readonly CancellationTokenSource stop=new();
        readonly Task server;
        readonly X509Certificate2 cert;
        readonly Dictionary<string,byte[]> files=[];
        readonly HashSet<string> folders=["/dav"];
        readonly HashSet<int> statuses=[];
        internal bool Weak, BadProperty;
        internal string? RedirectTo;
        internal int NextStatus, FailCommit;
        internal int Probes => files.Keys.Count(k=>k.Contains(".probe-"));
        internal bool Seen(int status)=>statuses.Contains(status);
        internal string Url { get; }
        internal DavFixture()
        {
            using var rsa=RSA.Create(2048);
            var request=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var issued=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
            cert=X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pfx),null,X509KeyStorageFlags.UserKeySet);
            listener.Start(); Url=$"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/dav/";
            server=Serve();
        }
        internal HttpMessageHandler Handler()=>new HttpClientHandler { AllowAutoRedirect=false, UseProxy=false,
            ServerCertificateCustomValidationCallback=(_,c,_,_)=>c?.GetCertHashString()==cert.GetCertHashString() };
        static async Task<string> Line(Stream stream,CancellationToken ct)
        {
            var bytes=new List<byte>(); byte[] one=new byte[1];
            while(bytes.Count<8192 && await stream.ReadAsync(one,ct)==1)
            {
                if(one[0]==10) break;
                if(one[0]!=13) bytes.Add(one[0]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }
        async Task Serve()
        {
            while(!stop.IsCancellationRequested)
            {
                using var peer=await listener.AcceptTcpClientAsync(stop.Token);
                using var ssl=new SslStream(peer.GetStream());
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate=cert },stop.Token);
                    var start=(await Line(ssl,stop.Token)).Split(' ');
                    if(start.Length<2) continue;
                    var h=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    while(await Line(ssl,stop.Token) is { Length:>0 } line)
                    {
                        int colon=line.IndexOf(':'); h[line[..colon]]=line[(colon+1)..].Trim();
                    }
                    byte[] body=new byte[int.Parse(h.GetValueOrDefault("Content-Length","0"))];
                    await ssl.ReadExactlyAsync(body,stop.Token);
                    string path=Uri.UnescapeDataString(start[1]).TrimEnd('/'), extra="";
                    int code=200; byte[] output=[];
                    string tag="\"tag\"";
                    if(Interlocked.Exchange(ref NextStatus,0) is var injected && injected!=0) code=injected;
                    else if(start[0]=="PUT" && path.Contains("/commits/") && Interlocked.Exchange(ref FailCommit,0) is var failure && failure!=0) code=failure;
                    else if(RedirectTo != null) {code=307; extra="Location: "+RedirectTo+"\r\n";}
                    else switch(start[0])
                    {
                        case "PROPFIND":
                            if(!folders.Contains(path)) {code=404;break;}
                            XNamespace dav="DAV:";
                            var names=new[]{path}.Concat(h["Depth"]=="1" ? folders.Concat(files.Keys).Where(n=>n.StartsWith(path+"/") && !n[(path.Length+1)..].Contains('/')) : []);
                            output=Encoding.UTF8.GetBytes(new XElement(dav+"multistatus",names.Select(n=>new XElement(dav+"response",
                                new XElement(dav+"href",n+(folders.Contains(n)?"/":"")),new XElement(dav+"propstat",
                                new XElement(dav+"prop",new XElement(dav+"resourcetype",folders.Contains(n)?new XElement(dav+"collection"):null)),
                                new XElement(dav+"status",BadProperty?"HTTP/1.1 403 Forbidden":"HTTP/1.1 200 OK"))))).ToString());
                            code=207;break;
                        case "MKCOL": code=folders.Add(path)?201:405;break;
                        case "GET":
                            if(!files.TryGetValue(path,out var data)) {code=404;break;}
                            extra="ETag: "+(Weak?"W/":"")+tag+"\r\n";
                            if(!Weak && h.GetValueOrDefault("If-None-Match")==tag) code=304; else output=data;
                            break;
                        case "PUT":
                            if(!Weak && (h.GetValueOrDefault("If-None-Match")=="*" && files.ContainsKey(path) ||
                                h.TryGetValue("If-Match",out var provided) && provided!=tag)) code=412;
                            else {files[path]=body;code=201;} break;
                        case "DELETE": files.Remove(path);code=204;break;
                        default:code=405;break;
                    }
                    statuses.Add(code);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {code} Result\r\nContent-Length: {output.Length}\r\nConnection: close\r\n{extra}\r\n"),stop.Token);
                    await ssl.WriteAsync(output,stop.Token); await ssl.FlushAsync(stop.Token);
                }
                catch(Exception e) when(e is IOException or AuthenticationException) { }
            }
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel(); listener.Stop();
            try {await server;}catch(OperationCanceledException){} finally{cert.Dispose();stop.Dispose();}
        }
    }
    static async Task DavTests(string root,CancellationToken ct)
    {
        await using var fixture=new DavFixture();
        using var handler=fixture.Handler();
        using var dav=new DavStorage(fixture.Url,"fixture","fixture",false,handler);
        Check(await dav.Probe(ct) && fixture.Probes==0,"DAV 可靠条件写探测与清理");
        await dav.Put("PaneSync/a",[3],ct);
        Check((await dav.List("PaneSync",ct)).SequenceEqual(["a"]),"207 按条目解析");
        await dav.Put("PaneSync/a",[3],ct);
        Check((await dav.Get("PaneSync/a",ct))!.SequenceEqual(new byte[]{3}) && fixture.Seen(304) && fixture.Seen(412),"304 使用缓存，412 回读校验");
        async Task Error(Func<Task> action,string expected)
        {
            try {await action(); throw new Exception("缺少错误 "+expected);}
            catch(Exception e) when(e is LibraryError or HttpRequestException) {Check(LibraryError.From(e)==expected,"DAV 错误 "+expected);}
        }
        foreach(var (status,code) in new[]{(401,"dav_auth"),(403,"dav_auth"),(423,"dav_locked"),(507,"storage_full")})
        {
            fixture.NextStatus=status;
            await Error(()=>dav.Put("PaneSync/b",[4],ct),code);
        }
        fixture.BadProperty=true; await Error(()=>dav.List("PaneSync",ct),"dav_auth"); fixture.BadProperty=false;
        using var plain=new TcpListener(IPAddress.Loopback,0);
        plain.Start();
        string httpUrl=$"http://127.0.0.1:{((IPEndPoint)plain.LocalEndpoint).Port}/dav/";
        fixture.RedirectTo=httpUrl; await Error(()=>dav.Get("PaneSync/a",ct),"dav_redirect"); fixture.RedirectTo=null;
        await Error(()=>{using var invalid=new DavStorage(httpUrl,null,null,false);return Task.CompletedTask;},"dav_https");
        Check(!plain.Pending(),"明文回环端点未收到凭据或连接");
        using(var untrusted=new DavStorage(fixture.Url,null,null,false)) await Error(()=>untrusted.List("",ct),"dav_certificate");
        fixture.Weak=true;
        Check(!await dav.Probe(ct) && fixture.Probes==0,"弱条件写负例");
        using var weak=new DavStorage(fixture.Url,"fixture","fixture",true,handler);
        await weak.Put("PaneSync/b",[4],ct); await weak.Put("PaneSync/b",[4],ct);
        await Error(()=>weak.Put("PaneSync/b",[9],ct),"library_damaged");
        Check((await weak.Get("PaneSync/b",ct))!.SequenceEqual(new byte[]{4}),"弱 ETag 下不可变记录逐字节校验");
        var s=new Pane.Settings.SettingsStore(Path.Combine(root,"dav-client"),Defaults()); s.Load();
        await using var engine=new SyncService(s){ DavHandler=()=>handler };
        var target=new SyncTarget(SyncBackendKind.WebDav,DavUrl:fixture.Url,DavUser:"fixture");
        Check((await engine.CreateLibraryAsync(target,"dav-secret","sample passphrase",true,ct)).Error=="weak_etag","未确认降级不能建库");
        Success(await engine.CreateLibraryAsync(target with{AllowWeakEtag=true},"dav-secret","sample passphrase",true,ct),"弱 DAV 建库");
        await engine.SyncNowAsync(ct);
        Check(engine.State==SyncState.Idle && engine.Library?.WeakEtag==true,"弱 DAV 完成真实同步");
        fixture.NextStatus=401; await engine.SyncNowAsync(ct);
        Check(engine.PauseReason==SyncPauseReason.CredentialsRejected,"DAV 身份错误独立暂停");
        await engine.SyncNowAsync(ct);
        Check(engine.State==SyncState.Idle,"DAV 手动重试恢复");
        string journal=new SyncJournalFiles(s.DirectoryPath).PathFor(SyncBackendKind.WebDav,engine.Options.LibraryId!);
        foreach (var (status,code,radius) in new[]{(423,"dav_locked",26),(507,"storage_full",30)})
        {
            fixture.FailCommit=status;
            s.Update(settings=>settings with {General=settings.General with {PanelRadius=radius}});
            await engine.SyncNowAsync(ct);
            Check(engine.ErrorCode==code && SyncJournal.Read(journal).Pending?["opId"]!=null,"DAV 写失败保留队列 "+status);
            await engine.SyncNowAsync(ct);
            Check(engine.State==SyncState.Idle && SyncJournal.Read(journal).Pending==null,"DAV 再次提交同一操作 "+status);
        }
        var peerSettings=new Pane.Settings.SettingsStore(Path.Combine(root,"dav-peer"),Defaults()); peerSettings.Load();
        await using(var peer=new SyncService(peerSettings){DavHandler=()=>handler})
        {
            Success(await peer.JoinLibraryAsync(target with{AllowWeakEtag=true},"dav-secret",engine.Options.LibraryId!,
                SyncJoinChoice.Merge,"sample passphrase",false,ct),"第二台 DAV 接入");
            await peer.SyncNowAsync(ct);
            Check(peerSettings.Current.General.PanelRadius==30,"第二台 DAV 应用确认过的重放");
        }
        Check(!File.ReadAllText(Path.Combine(s.DirectoryPath,"settings.json")).Contains("dav-secret"),"设置中无 DAV 密码");
        Success(await engine.ForgetLibraryAsync(ct),"DAV 移除");
        Check(!Directory.GetFiles(Path.Combine(s.DirectoryPath,"sync"),"*.dpapi").Any(),"移除清除 DAV 凭据和记住的密钥");
    }
}
