using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Pane.Services.Cloud;

internal static partial class Program
{
    static async Task CompareDiscovery187()
    {
        var adapters = LanDiscovery.Interfaces().ToArray();
        Console.WriteLine($"私网 IPv4 地址数 {adapters.Length}");
        foreach (var (index, ip, mask) in adapters)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var local = new TcpListener(ip, 0) { ExclusiveAddressUse=true };
            local.Start();
            var endpoint = (IPEndPoint)local.LocalEndpoint;
            var found = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var time = Stopwatch.StartNew();
            var events = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
            using var browse = new LanDnsSd(index,ip,endpoint.Port,CloudKeys.Encode(RandomNumberGenerator.GetBytes(16)),
                ep => { if (ep.Equals(endpoint)) found.TrySetResult(time.ElapsedMilliseconds); },
                s => { if (events.TryAdd(s, 0)) Console.WriteLine("DNS " + s); });
            using var publish = new LanDnsSd(index,ip,endpoint.Port,CloudKeys.Encode(RandomNumberGenerator.GetBytes(16)),_=>{});
            using var receiver = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse=true };
            receiver.Client.Bind(new IPEndPoint(ip,47391));
            using var sender = new UdpClient(new IPEndPoint(ip,0)) { EnableBroadcast=true };
            var bits = mask.GetAddressBytes();
            var target = new IPAddress(ip.GetAddressBytes().Select((b,i)=>(byte)(b | ~bits[i])).ToArray());
            byte[] beacon = RandomNumberGenerator.GetBytes(32);
            "PANE"u8.CopyTo(beacon); beacon[4]=1; beacon[5]=1; BinaryPrimitives.WriteUInt16BigEndian(beacon.AsSpan(6),(ushort)endpoint.Port);
            async Task<long?> Broadcast()
            {
                try
                {
                    await sender.SendAsync(beacon,new IPEndPoint(target,47391),deadline.Token);
                    while (!deadline.IsCancellationRequested)
                    {
                        var reply = await receiver.ReceiveAsync(deadline.Token);
                        if (reply.Buffer.AsSpan().SequenceEqual(beacon)) return time.ElapsedMilliseconds;
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException) { }
                return null;
            }
            var udp = Broadcast();
            long? dns = null;
            try { dns = await found.Task.WaitAsync(deadline.Token); } catch (OperationCanceledException) { }
            long? elapsed = await udp;
            Console.WriteLine($"接口 {index} DNS-SD {(dns.HasValue ? dns + " ms" : "0/1")}，UDP {(elapsed.HasValue ? elapsed + " ms" : "0/1")}，窗口 20 秒");
        }
    }
}
