using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Clipboard;
using Pane.Services.Cloud;
using Pane.Settings;
using static Pane.Services.Cloud.CloudKeys;

internal static partial class Program
{
    static byte[] Pattern(int size, int seed)
    {
        var bytes = new byte[size];
        for (int i = 0; i < size; i++) bytes[i] = (byte)(31 * i + seed);
        return bytes;
    }

    static async Task FileVectors(string folder, bool generate)
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Files187-");
        Directory.CreateDirectory(folder);
        var key = SHA256.HashData("pane-file-vectors-187"u8);
        JsonObject Fixture(string name, JsonObject data)
        {
            string path = Path.Combine(folder, name + ".json");
            if (generate)
            {
                string json = data.ToJsonString(new JsonSerializerOptions(CloudJson.Default.Options) { WriteIndented = true });
                File.WriteAllText(path, json.Replace("\r\n", "\n") + "\n");
            }
            var actual = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Check(JsonNode.DeepEquals(actual, data), name + " 固定向量");
            return actual;
        }

        (string Name, int Len)[] sizes = [("empty",0), ("one-byte",1), ("one-chunk",1 << 20),
            ("one-chunk-plus-1",(1 << 20) + 1), ("relay-max",20 << 20), ("relay-max-plus-1",(20 << 20) + 1)];
        var cases = new JsonArray();
        var files = new List<ClipFileItem>();
        foreach (var (label, length) in sizes)
        {
            int seed = files.Count + 7;
            var f = new ClipFileItem(SampleId(label), SampleId(label + "-ver"), label + ".bin", length, "");
            using var crypto = new ClipFileCrypto(key, f);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunks = new JsonArray();
            for (int i = 0; i < crypto.Count; i++)
            {
                byte[] plain = Pattern(crypto.PlainSize(i), seed), packet = new byte[plain.Length + 17];
                hash.AppendData(plain); crypto.Encrypt(i, plain, packet);
                var decoded = new byte[plain.Length]; crypto.Decrypt(i, packet, decoded);
                Check(decoded.AsSpan().SequenceEqual(plain), label + " 逐块解密");
                var chunk = new JsonObject { ["i"] = i, ["nonce"] = Encode(ClipFileCrypto.Nonce(i)), ["aad"] = Encode(crypto.Aad(i)) };
                if (plain.Length <= 4096) chunk["cipher"] = Encode(packet);
                else chunk["cipher_sha256"] = Convert.ToHexStringLower(SHA256.HashData(packet));
                chunks.Add((JsonNode)chunk);
            }
            f = f with { Sha256 = Convert.ToHexString(hash.GetHashAndReset()) };
            files.Add(f);
            cases.Add((JsonNode)new JsonObject { ["name"] = label, ["id"] = f.FileId, ["ver"] = f.Version,
                ["len"] = length, ["cs"] = f.ChunkBytes, ["plain"] = new JsonObject { ["pattern"] = "mul31", ["seed"] = seed },
                ["sha"] = f.Sha256.ToLowerInvariant(), ["file_key"] = Encode(ClipFileCrypto.DeriveKey(key, f.FileId, f.Version)),
                ["n"] = crypto.Count, ["chunks"] = chunks });
        }
        var negative = new JsonArray();
        foreach (string mutation in new[] { "flip-byte", "swap-chunks", "truncate", "extra-chunk", "wrong-version", "wrong-length", "wrong-hash" })
            negative.Add((JsonNode)new JsonObject { ["name"] = mutation, ["case"] = "one-chunk-plus-1",
                ["mutate"] = mutation, ["expect"] = mutation is "flip-byte" or "swap-chunks" or "wrong-version" or "wrong-length" ? "auth_fail" : "verify_failed" });
        var vectors = Fixture("files", new() { ["data_key"] = Encode(key), ["cases"] = cases, ["negative"] = negative });
        var group = files.Take(3).ToArray();
        JsonObject Body(bool pin) => new()
        {
            ["v"] = 2, ["kind"] = "Files", ["source"] = pin ? "资源管理器" : "", ["origin"] = "sample-device",
            ["copied"] = SampleTime, ["at"] = SampleTime, ["pinned"] = pin, ["pinAt"] = pin ? SampleTime + 1 : 0,
            ["tags"] = pin ? new JsonArray("sample") : new JsonArray(), ["tagsAt"] = pin ? SampleTime + 1 : 0,
            ["h"] = ClipFileManifest.Fingerprint(group), ["files"] = ClipFileManifest.Encode(group)
        };
        JsonObject Wire(string category, string id, JsonObject body, int seq)
        {
            var nonce = new byte[12]; nonce[11] = (byte)seq;
            return new() { ["c"] = category, ["id"] = id, ["seq"] = seq, ["dev"] = "sample-device", ["keep"] = (bool?)body["pinned"] == true,
                ["blobs"] = new JsonArray(), ["data"] = SyncCrypto.Encrypt(key, category, id, body.ToJsonString(), nonce) };
        }
        string fileId = SampleId("file-clip"), textId = SampleId("text-clip");
        var a = Body(false); var b = Body(true);
        var first = Wire("clip", fileId, a, 2); var pinned = Wire("clip", fileId, b, 3);
        var records = Fixture("records", new() { ["data_key"] = Encode(key), ["records"] = new JsonArray(
            new JsonObject { ["plaintext"] = a, ["nonce"] = Encode(new byte[11].Append((byte)2).ToArray()), ["wire"] = first.DeepClone() },
            new JsonObject { ["plaintext"] = b, ["nonce"] = Encode(new byte[11].Append((byte)3).ToArray()), ["wire"] = pinned.DeepClone() }) });
        foreach (var row in records["records"]!.AsArray())
        {
            var w = row!["wire"]!;
            var body = JsonNode.Parse(SyncCrypto.Decrypt(key, "clip", fileId, (string)w["data"]!))!.AsObject();
            var items = ClipFileManifest.Read(body);
            Check(JsonNode.DeepEquals(body,row["plaintext"]) && items != null && JsonNode.DeepEquals(ClipFileManifest.Encode(items),body["files"]),
                "文件清单和 v2 外层往返");
        }
        var text = Wire("clip", textId, new() { ["v"] = 1, ["kind"] = "Text", ["text"] = "sample", ["copied"] = SampleTime,
            ["at"] = SampleTime, ["source"] = "", ["origin"] = "sample-device" }, 1);
        string control = SyncCrypto.Id(key, "control", "clip-clear");
        var clear = Wire("control", control, new() { ["v"] = 1, ["at"] = SampleTime + 2, ["before"] = SampleTime + 2 }, 4);
        clear["op"] = "clip-clear";
        var steps = new JsonArray();
        foreach (var w in new[] { text, first, pinned, clear })
        {
            int seq = (int)w["seq"]!;
            steps.Add((JsonNode)new JsonObject { ["wire"] = w.DeepClone(), ["visible"] = seq == 4 ? new JsonArray() : new JsonArray(textId),
                ["unknown"] = seq == 1 ? null : (seq == 2 ? first : pinned).DeepClone(), ["writes"] = new JsonArray() });
        }
        var replay = Fixture("old-client", new() { ["data_key"] = Encode(key), ["steps"] = steps });
        var root = Path.GetTempPath();
        var settings = new SettingsStore(root, Defaults()); settings.Load();
        var session = new JsonObject { ["id"] = "owner", ["token"] = "fixture", ["key"] = Encode(key) };
        new SecretStore(Path.Combine(root, "cloud")).Write("session.dpapi",session.ToJsonString());
        await using var account = new AccountService(root,"test", machine:"fixture");
        await using var sync = new SyncService(settings, account);
        var fixture = new ClipFixture();
        using var history = new ClipboardHistory(settings,fixture,fixture,new WindowsClipboardImages()); await history.Ready;
        await sync.ReplayLegacy(replay, key, fileId, textId, history);
        var store = new ClipFileStore(settings);
        await NegativeFiles(store, key, files[3], vectors["negative"]!.AsArray());
        Console.WriteLine("PASS 187 文件向量、旧版回放、接收校验");
    }

    static async Task NegativeFiles(ClipFileStore store, byte[] key, ClipFileItem item, JsonArray cases)
    {
        using var crypto = new ClipFileCrypto(key, item);
        var packets = Enumerable.Range(0, crypto.Count).Select(i =>
        {
            var plain = Pattern(crypto.PlainSize(i), 10); var packet = new byte[plain.Length + 17]; crypto.Encrypt(i,plain,packet); return packet;
        }).ToArray();
        foreach (var row in cases)
        {
            string code = (string)row!["mutate"]!;
            var f = code switch { "wrong-version" => item with { Version = SampleId("other-version") },
                "wrong-hash" => item with { Sha256 = new string('0',64) }, "wrong-length" => item with { Length = item.Length + 1 }, _ => item };
            try
            {
                await store.Receive(f,key,(i, dest, _) =>
                {
                    var packet = packets[code == "swap-chunks" ? 1-i : i];
                    if (code == "truncate" && i == 1) throw new EndOfStreamException();
                    if (packet.Length != dest.Length && code != "wrong-length") throw new InvalidDataException("verify_failed");
                    packet.AsMemory(0, Math.Min(packet.Length,dest.Length)).CopyTo(dest);
                    if (code == "flip-byte") dest.Span[^1] ^= 1;
                    return Task.CompletedTask;
                }, _ => code == "extra-chunk" ? throw new InvalidDataException("verify_failed") : Task.CompletedTask, _=>{}, ()=>{}, default);
                throw new Exception(code);
            }
            catch (InvalidDataException e) when (e.Message == "verify_failed") { }
            Check(!Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories).Any(), code + " 清除残片");
        }
        try { await store.Receive(item,key,(_,_,_)=>throw new Exception(),_=>Task.CompletedTask,_=>{},()=>{},default,_=>0); throw new Exception(); }
        catch (IOException e) when (e.Message == "disk_full") { }
    }
}
