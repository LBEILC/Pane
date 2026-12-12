using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;

namespace Pane.Services.Cloud;

// 回调用数值键找活着的浏览器。注销后即使 DNS 服务稍后送达回调，也不会访问已释放的托管对象。
internal sealed class LanDnsSd : IDisposable
{
    const string Service = "_pane._tcp.local";
    const uint Pending = 9506;
    static int sequence;
    static readonly ConcurrentDictionary<nint, LanDnsSd> live = new();
    static readonly Callback registered = Registered, browsed = Browse, resolved = Resolve, removed = Removed;
    static readonly ConcurrentDictionary<nint, nint> removals = new();
    readonly ConcurrentDictionary<string, byte> resolving = new();
    readonly nint id = Interlocked.Increment(ref sequence);
    readonly string instance;
    readonly Action<string>? trace;
    static readonly ConcurrentDictionary<nint, (LanDnsSd Owner, string Name, nint Cancel)> queries = new();
    readonly Action<IPEndPoint> found;
    readonly uint index;
    readonly object gate = new();
    nint model, browseCancel;
    bool disposed, published;

    [StructLayout(LayoutKind.Sequential)] struct Query
    { public uint Version, Index; public nint Name, Callback, Context; }
    [StructLayout(LayoutKind.Sequential)] struct Registration
    { public uint Version, Index; public nint Instance, Callback, Context, Credentials; public int Unicast; }
    [StructLayout(LayoutKind.Sequential)] struct Instance
    { public nint Name, Host, IPv4, IPv6; public ushort Port, Priority, Weight; public uint Count; public nint Keys, Values; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void Callback(uint status, nint context, nint result);

    internal LanDnsSd(uint index, IPAddress ip, int port, string name, Action<IPEndPoint> found, Action<string>? trace = null)
    {
        this.index = index; this.found = found; this.trace = trace; instance = name + "." + Service;
        uint address = BitConverter.ToUInt32(ip.GetAddressBytes());
        nint k = Marshal.StringToHGlobalUni("v"), v = Marshal.StringToHGlobalUni("1");
        // 实例名可含 base64url 的下划线，SRV 目标主机标签仅用字母、数字和连字符。
        string host = "p-" + Convert.ToHexStringLower(CloudKeys.Decode(name)) + ".local";
        try { model = DnsServiceConstructInstance(instance, host, ref address, 0, (ushort)port, 0, 0, 1, ref k, ref v); }
        finally { Marshal.FreeHGlobal(k); Marshal.FreeHGlobal(v); }
        if (model == 0) throw new IOException();
        live[id] = this;
        var registration = RegisterRequest(registered);
        var registeredStatus = DnsServiceRegister(ref registration, 0);
        trace?.Invoke("register=" + registeredStatus);
        if (registeredStatus != Pending) { DnsServiceFreeInstance(model); model = 0; }
        browseCancel = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(browseCancel, 0);
        var q = QueryFor(Service, browsed);
        try
        {
            var browseStatus = DnsServiceBrowse(ref q, browseCancel);
            trace?.Invoke("browse=" + browseStatus);
            if (browseStatus != Pending) { Marshal.FreeHGlobal(browseCancel); browseCancel = 0; }
        }
        finally { Marshal.FreeHGlobal(q.Name); }
    }

    Query QueryFor(string name, Callback callback) => new() { Version = 1, Index = index,
        Name = Marshal.StringToHGlobalUni(name), Callback = Marshal.GetFunctionPointerForDelegate(callback), Context = id };
    Registration RegisterRequest(Callback callback) => new() { Version = 1, Index = index, Instance = model,
        Callback = Marshal.GetFunctionPointerForDelegate(callback), Context = id };

    static void Registered(uint status, nint context, nint result)
    {
        if (result != 0) DnsServiceFreeInstance(result);
        if (!live.TryGetValue(context, out var self)) return;
        lock (self.gate)
        {
            self.trace?.Invoke("register-callback=" + status);
            self.published = status == 0;
            if (self.disposed || status != 0) self.ReleaseRegistration();
        }
    }

    void ReleaseRegistration()
    {
        if (model == 0) return;
        if (published)
        {
            var req = RegisterRequest(removed);
            removals[id] = model;
            if (DnsServiceDeRegister(ref req, 0) == Pending) { model = 0; live.TryRemove(id, out _); return; }
            removals.TryRemove(id, out _);
        }
        DnsServiceFreeInstance(model); model = 0;
        if (disposed) live.TryRemove(id, out _);
    }

    static void Removed(uint status, nint context, nint result)
    {
        if (result != 0) DnsServiceFreeInstance(result);
        if (removals.TryRemove(context, out var p)) DnsServiceFreeInstance(p);
    }

    static void Browse(uint status, nint context, nint records)
    {
        try
        {
            if (status != 0 || !live.TryGetValue(context, out var self) || self.disposed) return;
            for (nint record = records; record != 0; record = Marshal.ReadIntPtr(record))
            {
                // DNS_RECORDW 的 Data 紧随指针、类型、长度、flags、TTL、reserved。
                var type = Marshal.ReadInt16(record, IntPtr.Size * 2);
                self.trace?.Invoke("browse-type=" + type);
                if (type != 12) continue;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(record, IntPtr.Size * 2 + 16))?.TrimEnd('.');
                if (name == null || name.Length != 23 + Service.Length || !name.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase) ||
                    name == self.instance || self.resolving.Count >= 32 || !self.resolving.TryAdd(name, 0)) continue;
                var query = self.QueryFor(name, resolved);
                query.Context = Interlocked.Increment(ref sequence);
                nint cancel = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(cancel, 0);
                lock (self.gate)
                {
                    if (self.disposed) { Marshal.FreeHGlobal(cancel); Marshal.FreeHGlobal(query.Name); return; }
                    queries[query.Context] = (self, name, cancel);
                    try
                    {
                        var code = DnsServiceResolve(ref query, cancel);
                        self.trace?.Invoke("resolve=" + code);
                        if (code != Pending && queries.TryRemove(query.Context, out _))
                        { Marshal.FreeHGlobal(cancel); self.resolving.TryRemove(name, out _); }
                    }
                    finally { Marshal.FreeHGlobal(query.Name); }
                }
            }
        }
        finally { if (records != 0) DnsRecordListFree(records, 1); }
    }
    static void Resolve(uint status, nint context, nint result)
    {
        try
        {
            if (!queries.TryGetValue(context, out var request)) return;
            var self = request.Owner;
            lock (self.gate)
            {
                if (queries.TryRemove(context, out _)) Marshal.FreeHGlobal(request.Cancel);
                self.resolving.TryRemove(request.Name, out _);
                if (self.disposed) return;
            }
            self.trace?.Invoke("resolve-callback=" + status);
            if (result == 0) return;
            var record = Marshal.PtrToStructure<Instance>(result);
            self.resolving.TryRemove(Marshal.PtrToStringUni(record.Name)?.TrimEnd('.') ?? "", out _);
            if (status != 0 || record.Count != 1 || record.Keys == 0 || record.Values == 0 || record.IPv4 == 0 ||
                Marshal.PtrToStringUni(Marshal.ReadIntPtr(record.Keys)) != "v" ||
                Marshal.PtrToStringUni(Marshal.ReadIntPtr(record.Values)) != "1" || record.Port == 0) return;
            self.found(new(new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(record.IPv4))), record.Port));
        }
        finally { if (result != 0) DnsServiceFreeInstance(result); }
    }
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (browseCancel != 0)
            {
                DnsServiceBrowseCancel(browseCancel);
                Marshal.FreeHGlobal(browseCancel); browseCancel = 0;
            }
            foreach (var (context, query) in queries.Where(pair => pair.Value.Owner == this))
            {
                DnsServiceResolveCancel(query.Cancel);
                if (queries.TryRemove(context, out _)) Marshal.FreeHGlobal(query.Cancel);
            }
            resolving.Clear();
            if (published) ReleaseRegistration();
            else if (model == 0) live.TryRemove(id, out _);
        }
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern nint DnsServiceConstructInstance(string service, string host, ref uint ip4, nint ip6, ushort port, ushort priority,
        ushort weight, uint count, ref nint keys, ref nint values);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceRegister(ref Registration request, nint cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceDeRegister(ref Registration request, nint cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceBrowse(ref Query request, nint cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceBrowseCancel(nint cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceResolve(ref Query request, nint cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceResolveCancel(nint cancel);
    [DllImport("dnsapi.dll")] static extern void DnsServiceFreeInstance(nint instance);
    [DllImport("dnsapi.dll", EntryPoint = "DnsFree")] static extern void DnsRecordListFree(nint list, int kind);
}
