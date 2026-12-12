using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed class LanDiscovery(Func<IEnumerable<(uint Index, IPAddress Ip, IPAddress Mask)>>? interfaces = null)
{
    internal sealed record Endpoint(IPEndPoint Remote, IPAddress Local, long Seen);
    readonly ConcurrentDictionary<string, Endpoint> peers = new();
    readonly ConcurrentDictionary<IPEndPoint, int> failures = new();
    readonly string instance = CloudKeys.Encode(RandomNumberGenerator.GetBytes(16));
    readonly byte[] beacon = RandomNumberGenerator.GetBytes(32);
    volatile bool blocked;
    internal int Peers => peers.Values.Count(p => Environment.TickCount64 - p.Seen < 95000);
    internal ClipLanState State { get; private set; } = ClipLanState.Starting;
    internal Endpoint? Peer(string device) => peers.TryGetValue(device, out var p) && Environment.TickCount64 - p.Seen < 95000 ? p : null;
    internal Action? Changed;
    internal Action<string>? Observed { get; set; }
    [DllImport("Pane.Native.dll", ExactSpelling = true)]
    static extern int PanePrivateAdapter(in Guid adapter);

    internal static bool Private(IPAddress ip) => ip.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >=16 and <=31, _, _];
    internal static IEnumerable<(uint Index, IPAddress Ip, IPAddress Mask)> Interfaces()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !Guid.TryParse(nic.Id, out var guid) || PanePrivateAdapter(guid) == 0) continue;
            var props = nic.GetIPProperties();
            foreach (var address in props.UnicastAddresses.Where(a => Private(a.Address)))
                yield return ((uint)props.GetIPv4Properties().Index, address.Address, address.IPv4Mask);
        }
    }

    internal async Task Run(LanCredentials credentials, X509Certificate2 cert, byte[] key,
        Func<string, string, (ClipFileItem, long)?> source, CancellationToken ct, Action<string,string>? invalidate = null)
    {
        var server = new LanServer();
        while (!ct.IsCancellationRequested)
        {
            using var network = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void ChangedNetwork(object? _, EventArgs e) => network.Cancel();
            NetworkChange.NetworkAddressChanged += ChangedNetwork;
            var workers = new List<Task>();
            try
            {
                blocked = false; failures.Clear(); peers.Clear();
                foreach (var adapter in (interfaces ?? Interfaces)())
                    workers.Add(Listen(adapter.Index, adapter.Ip, adapter.Mask));
                State = workers.Count == 0 ? ClipLanState.NoNetwork : ClipLanState.Ready;
                Changed?.Invoke();
                await Task.Delay(Timeout.Infinite, network.Token);
            }
            catch (OperationCanceledException) when (network.IsCancellationRequested) { }
            finally
            {
                NetworkChange.NetworkAddressChanged -= ChangedNetwork;
                network.Cancel();
                try { await Task.WhenAll(workers); }
                catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException or IOException) { }
                peers.Clear();
            }

            async Task Listen(uint index, IPAddress ip, IPAddress mask)
            {
                var stop = network.Token;
                var listener = new TcpListener(ip, 0) { ExclusiveAddressUse = true };
                listener.Start(16);
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var tasks = new ConcurrentDictionary<IPEndPoint, Task>();
                byte[] address = ip.GetAddressBytes(), netmask = mask.GetAddressBytes();
                void Discovered(IPEndPoint endpoint, string method)
                {
                    var other = endpoint.Address.GetAddressBytes();
                    if (stop.IsCancellationRequested || !Private(endpoint.Address) || endpoint.Port == 0 ||
                        endpoint.Equals(listener.LocalEndpoint) || other.Where((b,i) => (b & netmask[i]) != (address[i] & netmask[i])).Any()) return;
                    Observed?.Invoke(method);
                    lock (tasks)
                    {
                        if (tasks.ContainsKey(endpoint) || tasks.Count >= 16) return;
                        var task = Probe();
                        tasks[endpoint] = task;
                        _ = task.ContinueWith(_ => tasks.TryRemove(endpoint, out var ignored), TaskScheduler.Default);
                    }
                    async Task Probe()
                    {
                        try
                        {
                            string dev = await LanClient.Connect(endpoint, ip, credentials, cert, async (id, link) =>
                            {
                                await link.WriteJson(new() { ["op"] = "probe" }, stop);
                                if ((bool?)(await link.ReadJson(stop))["ok"] != true) throw new AuthenticationException();
                                return id;
                            }, stop);
                            peers[dev] = new(endpoint, ip, Environment.TickCount64);
                            failures.TryRemove(endpoint, out _); State = ClipLanState.Ready; Changed?.Invoke();
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            if (!stop.IsCancellationRequested && e is SocketException or OperationCanceledException &&
                                failures.Count < 256 && failures.AddOrUpdate(endpoint, 1, (_, count) => count + 1) >= 2 && !blocked)
                            { blocked = true; State = ClipLanState.Blocked; Changed?.Invoke(); }
                        }
                    }
                }
                var serving = server.Listen(listener, credentials, cert, key, source, stop, invalidate);
                LanDnsSd? dns = null;
                try
                {
                    try { dns = new LanDnsSd(index, ip, port, instance, ep => Discovered(ep, "dns-sd")); }
                    catch (IOException) { /* 注册失败时仍使用本接口的定向广播。 */ }
                    try { await Broadcast(); }
                    catch (SocketException) when (!stop.IsCancellationRequested)
                    {
                        // 广播端口可能被占用，DNS-SD 和 TCP 仍继续监听。
                        await Task.Delay(Timeout.Infinite, stop);
                    }
                }
                finally
                {
                    dns?.Dispose();
                    try { await serving; } finally { await Task.WhenAll(tasks.Values.ToArray()); }
                }

                async Task Broadcast()
                {
                    using var udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.ExclusiveAddressUse = true; udp.EnableBroadcast = true;
                    udp.Client.Bind(new IPEndPoint(ip, 47391));
                    var broadcast = new IPEndPoint(new IPAddress(address.Select((b,i) => (byte)(b | ~netmask[i])).ToArray()), 47391);
                    byte[] packet = (byte[])beacon.Clone(); "PANE"u8.CopyTo(packet); packet[4] = 1; packet[5] = 1;
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), (ushort)port);
                    async Task Announce()
                    {
                        do { await udp.SendAsync(packet, broadcast, stop); await Task.Delay(30000, stop); }
                        while (!stop.IsCancellationRequested);
                    }
                    var announce = Announce();
                    try
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            var r = await udp.ReceiveAsync(stop);
                            if (r.Buffer.Length == 32 && r.Buffer.AsSpan(0, 6).SequenceEqual(packet.AsSpan(0, 6)) &&
                                !r.Buffer.AsSpan(8).SequenceEqual(packet.AsSpan(8)))
                                Discovered(new(r.RemoteEndPoint.Address, BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(6))), "udp");
                        }
                    }
                    finally { try { await announce.WaitAsync(stop); } catch (OperationCanceledException) { } }
                }

            }
        }
    }
}
