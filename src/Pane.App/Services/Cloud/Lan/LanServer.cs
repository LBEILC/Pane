using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed class LanServer
{
    readonly ConcurrentDictionary<string, SemaphoreSlim> lanes = new();
    readonly SemaphoreSlim handshakes = new(16);
    internal async Task Listen(TcpListener listener, LanCredentials identity, X509Certificate2 cert, byte[] key,
        Func<string, string, (ClipFileItem, long)?> source, CancellationToken ct, Action<string,string>? invalidate = null)
    {
        var clients = new List<Task>();
        using var close = ct.Register(listener.Stop);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await handshakes.WaitAsync(ct);
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(ct); }
                catch { handshakes.Release(); throw; }
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(Serve(tcp));
            }
        }
        finally { listener.Stop(); await Task.WhenAll(clients); }

        async Task Serve(TcpClient tcp)
        {
            using (tcp)
            using (ct.Register(tcp.Dispose))
            {
                try
                {
                    using var link = new LanConnection(tcp, identity, cert);
                    string peer = await link.Authenticate(true, ct);
                    var req = await link.ReadJson(ct);
                    if ((string?)req["op"] == "probe") { await link.WriteJson(new() { ["ok"] = true }, ct); return; }
                    if ((string?)req["op"] != "GET") return;
                    var lane = lanes.GetOrAdd(peer, _ => new(2));
                    await lane.WaitAsync(ct);
                    try
                    {
                        var file = source((string)req["file_id"]!, (string)req["ver"]!);
                        if (file == null) { await link.WriteJson(new() { ["error"] = "source_changed" }, ct); return; }
                        var (item, stamp) = file.Value;
                        bool started = false;
                        try
                        {
                            await ClipFileStore.Send(item, stamp, key, (int)req["from_chunk"]!, async (_, packet, token) =>
                            {
                                if (!started)
                                {
                                    using var crypto = new ClipFileCrypto(key, item);
                                    await link.WriteJson(new() { ["len"] = item.Length, ["n"] = crypto.Count }, token);
                                    started = true;
                                }
                                await link.Write(packet, token);
                            }, ct, () => invalidate?.Invoke(item.FileId, item.Version));
                            await link.WriteJson(new() { ["done"] = true }, ct);
                        }
                        catch (IOException) when (!started) { await link.WriteJson(new() { ["error"] = "source_changed" }, ct); }
                    }
                    finally { lane.Release(); }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { /* 连接结束或认证被拒；不暴露文件信息。 */ }
                finally { handshakes.Release(); }
            }
        }
    }
}
