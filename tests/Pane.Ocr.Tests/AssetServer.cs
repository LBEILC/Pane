using System.Net;
using System.Net.Sockets;
using System.Text;
using Pane.Services.Ocr;

namespace Pane.Ocr.Tests;

// 只监听动态分配的回环端口，记录请求协议字段，无图片或结果正文。
internal sealed class AssetServer : IAsyncDisposable
{
    readonly TcpListener listener=new(IPAddress.Loopback,0);
    readonly CancellationTokenSource stop=new();
    readonly Task loop;
    readonly string assets;
    internal int Requests,Partial,Unsatisfiable,Validators,Delay;
    internal bool PrimaryDown,Offline,Corrupt,Force416,Redirect,IgnoreRange;
    internal Uri[] Sources(OcrArchive a)=>new[]{"primary","mirror"}.Select(s=>
        new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{s}/{a.Name}")).ToArray();
    internal AssetServer(string directory){assets=directory;listener.Start();loop=Serve();}
    async Task Serve()
    {
        try {
            while(!stop.IsCancellationRequested) {
                using var socket=await listener.AcceptTcpClientAsync(stop.Token);
                try {await Reply(socket.GetStream());}catch(Exception e) when(e is IOException or SocketException){}
            }
        } catch(OperationCanceledException){}
    }
    async Task Reply(NetworkStream stream)
    {
        using var input=new StreamReader(stream,Encoding.ASCII,leaveOpen:true);
        string? request=await input.ReadLineAsync(stop.Token);
        if(request==null)return;
        Interlocked.Increment(ref Requests);
        string path=request.Split(' ')[1],name=path.Split('/').Last();
        long offset=0; bool range=false;
        for(string? header;!string.IsNullOrEmpty(header=await input.ReadLineAsync(stop.Token));) {
            if(header.StartsWith("Range: bytes=",StringComparison.OrdinalIgnoreCase)) {
                offset=long.Parse(header[13..].TrimEnd('-'));range=true;
            }
            if(header.Equals("If-Range: \"pack-v1\"",StringComparison.OrdinalIgnoreCase))Interlocked.Increment(ref Validators);
        }
        async Task Header(string status,string extra)=>await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nConnection: close\r\nETag: \"pack-v1\"\r\n{extra}\r\n"),stop.Token);
        if(Offline || PrimaryDown && path.StartsWith("/primary/")){await Header("503 Unavailable","Content-Length: 0\r\n");return;}
        if(Redirect){await Header("302 Found","Location: http://example.invalid/denied\r\nContent-Length: 0\r\n");return;}
        using var file=File.OpenRead(Path.Combine(assets,name));
        if(IgnoreRange){range=false;offset=0;}
        if(range && (Force416 || offset>=file.Length)) {
            Interlocked.Increment(ref Unsatisfiable);Force416=false;
            await Header("416 Range Not Satisfiable",$"Content-Range: bytes */{file.Length}\r\nContent-Length: 0\r\n");return;
        }
        if(range)Interlocked.Increment(ref Partial);
        await Header(range?"206 Partial Content":"200 OK",(range?$"Content-Range: bytes {offset}-{file.Length-1}/{file.Length}\r\n":"")+
            $"Content-Length: {file.Length-offset}\r\n");
        file.Position=offset; byte[] buffer=new byte[65536];int n;
        while((n=await file.ReadAsync(buffer,stop.Token))>0) {
            if(Corrupt)buffer[0]^=1;
            await stream.WriteAsync(buffer.AsMemory(0,n),stop.Token);
            if(Delay>0)await Task.Delay(Delay,stop.Token);
        }
    }
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}
}
