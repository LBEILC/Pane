using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Pane.Services.Cloud;

// 每个写入者拥有自己的连续序号，确认顺序由认证过的父提交决定。
internal sealed class FileSyncBackend(ILibraryStorage storage, string lib, string device, byte[] key, SyncJournal journal, string file) : ISyncBackend
{
    readonly string dir = LibraryEnvelope.PathFor(lib);
    readonly Dictionary<string, byte[]> staged = [];
    bool active;
    static JsonObject Clock(string? value) => value == null ? new() : JsonNode.Parse(value)!.AsObject();
    static string Aad(string lib, string writer, long seq) => $"pane-commit-v1\0{lib}\0{writer}\0{seq}";
    static string BlobPath(string id)
    {
        if (id.Length != 22 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) throw new LibraryError("library_damaged");
        return "blobs/" + id[..2] + "/" + id + ".bin";
    }
    public async Task<byte[]> ReadBlobAsync(string id, string kind, CancellationToken ct) =>
        await storage.Get(dir + "/" + BlobPath(id), ct) ?? throw new LibraryError("missing_blob");
    public Task WriteBlobAsync(string id, string kind, byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        staged[id] = bytes;
        return Task.CompletedTask;
    }
    sealed record Entry(string Writer, long Seq, string Op)
    {
        internal string Path => $"commits/{Writer}/{Seq}-{Op}.bin";
        internal static Entry? Parse(string writer, string name)
        {
            int split = name.IndexOf('-');
            if (split <= 0 || !name.EndsWith(".bin", StringComparison.Ordinal) || split + 1 >= name.Length - 4) return null;
            string op = name[(split+1)..^4];
            if (!Guid.TryParseExact(op, "N", out _) || !long.TryParse(name[..split], NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
                || seq <= 0 || name != $"{seq}-{op}.bin") return null;
            return new(writer, seq, op);
        }
    }
    async Task<List<Entry>> Entries(CancellationToken ct)
    {
        List<Entry> entries = [];
        foreach (string writer in await storage.List(dir + "/commits", ct))
        {
            if (!LibraryEnvelope.ValidId(writer)) continue;
            foreach (string name in await storage.List(dir + "/commits/" + writer, ct))
                if (Entry.Parse(writer, name) is {} item) entries.Add(item);
                else System.Diagnostics.Trace.WriteLine("跳过文件名不合规的同步提交");
        }
        if (entries.GroupBy(e => (e.Writer,e.Seq)).Any(g => g.Count() != 1)) throw new LibraryError("library_damaged");
        return entries.OrderBy(e => e.Seq).ThenBy(e => e.Op, StringComparer.Ordinal).ToList();
    }
    public Task<JsonObject> ReadInitialAsync(string? checkpoint, CancellationToken ct) => Page(checkpoint, null, ct);
    async Task<JsonObject> Page(string? checkpoint, string? acceptedOp, CancellationToken ct)
    {
        var entries = await Entries(ct);
        var published = entries.ToDictionary(e => (e.Writer,e.Seq));
        var clock = Clock(checkpoint);
        var changes = new JsonArray();
        bool progress, more = false;
        do
        {
            progress = false;
            foreach (var entry in entries)
            {
                if (((long?)clock[entry.Writer] ?? 0) + 1 != entry.Seq) continue;
                if (acceptedOp == null && changes.Count >= 500) { more = true; break; }
                var bytes = await storage.Get(dir + "/" + entry.Path, ct);
                if (bytes == null) continue;
                var head = JsonNode.Parse(SyncCrypto.Open(key, Aad(lib, entry.Writer, entry.Seq), bytes))!.AsObject();
                if ((int?)head["v"] != 1 || (string?)head["lib"] != lib || (string?)head["device"] != entry.Writer ||
                    (long?)head["seq"] != entry.Seq || (string?)head["opId"] != entry.Op) throw new LibraryError("library_damaged");
                var parents = new JsonObject();
                foreach (var p in head["parents"]!.AsArray())
                {
                    string writer = (string)p!["device"]!;
                    long seq = (long)p["seq"]!;
                    if (seq <= 0 || !LibraryEnvelope.ValidId(writer)) throw new LibraryError("library_damaged");
                    parents[writer] = seq;
                    if ((long?)clock[writer] >= seq && published.GetValueOrDefault((writer,seq))?.Op != (string?)p["opId"])
                        throw new LibraryError("library_damaged");
                }
                if (entry.Seq > 1 && (long?)parents[entry.Writer] != entry.Seq-1) throw new LibraryError("library_damaged");
                if (parents.Any(p => ((long?)clock[p.Key] ?? 0) < (long)p.Value!)) continue;
                bool complete = true;
                var required = head["blobs"]!.AsArray().Select(b => (string)b!).ToHashSet(StringComparer.Ordinal);
                foreach (string id in required)
                {
                    byte[]? blob = await storage.Get(dir + "/" + BlobPath(id), ct);
                    if (blob == null) { complete = false; break; }
                    SyncCrypto.DecryptBlob(key, id, blob);
                }
                if (!complete) continue;
                foreach (var r in head["records"]!.AsArray())
                {
                    var row = r!.DeepClone().AsObject();
                    if ((row["blobs"] as JsonArray ?? []).Any(b => !required.Contains((string)b!))) throw new LibraryError("library_damaged");
                    if (entry.Op == acceptedOp) continue;
                    row["seq"] = entry.Seq; row["dev"] = entry.Writer; row["opId"] = entry.Op;
                    row["writerName"] = (string?)head["name"] ?? entry.Writer; row["parents"] = parents.DeepClone();
                    ((IList<JsonNode?>)changes).Add(row);
                }
                progress = true;
                clock[entry.Writer] = entry.Seq;
            }
        } while (progress && !more);
        active = changes.Count > 0 || acceptedOp != null;
        return new() { ["changes"]=changes, ["checkpoint"]=clock.ToJsonString(),
            ["more"]=more, ["incomplete"]=!more && entries.Any(e => e.Seq > ((long?)clock[e.Writer] ?? 0)) };
    }
    public async Task<JsonObject> ExchangeAsync(JsonArray changes, string? checkpoint, CancellationToken ct)
    {
        if (journal.Pending == null && changes.Count > 0)
        {
            var clock = Clock(checkpoint);
            long seq = checked(((long?)clock[device] ?? 0) + 1);
            var entries = await Entries(ct);
            var parents = new JsonArray();
            foreach (var (writer, count) in clock)
            {
                var entry = entries.SingleOrDefault(e => e.Writer == writer && e.Seq == (long)count!);
                if (entry == null) throw new LibraryError("missing_parent");
                var previous = await storage.Get(dir + "/" + entry.Path, ct) ?? throw new LibraryError("missing_parent");
                var manifest = JsonNode.Parse(SyncCrypto.Open(key,Aad(lib,writer,entry.Seq),previous));
                if ((long?)manifest?["seq"] != entry.Seq || (string?)manifest["opId"] != entry.Op || (string?)manifest["lib"] != lib ||
                    (string?)manifest["device"] != writer) throw new LibraryError("library_damaged");
                ((IList<JsonNode?>)parents).Add(new JsonObject { ["device"]=writer, ["seq"]=entry.Seq, ["opId"]=entry.Op });
            }
            var op = Guid.NewGuid().ToString("N");
            var blocks = new JsonObject();
            foreach (var row in changes)
                foreach (var b in row!["blobs"] as JsonArray ?? [])
                {
                    string id = (string)b!;
                    blocks[id] = CloudKeys.Encode(staged[id]);
                }
            var head = new JsonObject { ["v"]=1, ["lib"]=lib, ["device"]=device, ["name"]=Environment.MachineName, ["seq"]=seq,
                ["opId"]=op, ["at"]=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["parents"]=parents, ["records"]=changes.DeepClone(),
                ["blobs"]=new JsonArray(blocks.Select(b => (JsonNode?)JsonValue.Create(b.Key)).ToArray()) };
            var bytes = SyncCrypto.Seal(key, Aad(lib, device, seq), Encoding.UTF8.GetBytes(head.ToJsonString()));
            var snapshots = new JsonObject();
            foreach (var row in changes)
            {
                string id = (string)row!["id"]!;
                snapshots[id] = journal.Records.GetValueOrDefault(id)?.Body?.DeepClone();
            }
            journal.Pending = new JsonObject { ["opId"]=op, ["seq"]=seq, ["packet"]=CloudKeys.Encode(bytes), ["blocks"]=blocks, ["snapshots"]=snapshots,
                ["ids"]=new JsonArray(changes.Select(r => r!["id"]!.DeepClone()).ToArray()) };
            journal.Save(file);
        }
        staged.Clear();
        if (journal.Pending is not {} pending) return await Page(checkpoint, null, ct);
        var outgoing = new Entry(device, (long)pending["seq"]!, (string)pending["opId"]!);
        foreach (var (id,value) in pending["blocks"]!.AsObject())
        {
            var path = BlobPath(id);
            await storage.MakeDirectory(dir + "/" + path[..path.LastIndexOf('/')], ct);
            var packet = CloudKeys.Decode((string)value!);
            await storage.Put(dir + "/" + path, packet, ct);
            var read = await storage.Get(dir + "/" + path, ct) ?? throw new LibraryError("missing_blob");
            if (!packet.AsSpan().SequenceEqual(read)) throw new LibraryError("library_damaged");
        }
        await storage.MakeDirectory(dir + "/commits/" + device, ct);
        if ((await storage.List(dir + "/commits/" + device, ct)).Select(n => Entry.Parse(device,n))
            .Any(e => e?.Seq == outgoing.Seq && e.Op != outgoing.Op)) throw new LibraryError("library_damaged");
        await storage.Put(dir + "/" + outgoing.Path, CloudKeys.Decode((string)pending["packet"]!), ct);
        var reply = await Page(checkpoint, outgoing.Op, ct);
        if (((long?)Clock((string?)reply["checkpoint"])[device] ?? 0) < outgoing.Seq) throw new LibraryError("missing_parent");
        reply["accepted"] = new JsonArray(pending["ids"]!.AsArray().Select(id => (JsonNode)new JsonObject {
            ["id"]=id!.DeepClone(), ["seq"]=outgoing.Seq, ["opId"]=outgoing.Op }).ToArray());
        await storage.WriteDevice(dir + "/devices/" + device + ".json",Encoding.UTF8.GetBytes(new JsonObject {
            ["name"]=Environment.MachineName, ["at"]=DateTimeOffset.UtcNow }.ToJsonString()),ct);
        return reply;
    }
    public async Task<bool> WaitAsync(string? checkpoint, CancellationToken ct) { await storage.Wait(active, ct); return true; }
}
