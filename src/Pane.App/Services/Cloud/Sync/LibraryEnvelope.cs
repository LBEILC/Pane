using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed record LibraryEnvelope(string Name, JsonObject Body)
{
    internal string Library => (string)Body["lib"]!;
    internal int Generation => (int)Body["gen"]!;
    internal DateTimeOffset Created => Body["createdAt"]!.GetValue<DateTimeOffset>();
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..8];
    internal static string KeyId(byte[] key) => CloudKeys.Encode(HMACSHA256.HashData(key, "pane-key-v1"u8)[..8]);
    internal static bool ValidId(string? id) => Guid.TryParseExact(id, "D", out var guid) && guid.ToString("D") == id;
    internal static string PathFor(string lib)
    {
        if (!ValidId(lib)) throw new LibraryError("library_mismatch");
        return "PaneSync/lib-" + lib;
    }
    internal static bool TryName(string name, out int generation)
    {
        generation = 0;
        if (!name.StartsWith("envelope-", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal)) return false;
        string[] parts = name[9..^5].Split('-');
        return parts.Length == 2 && parts[1].Length == 8 && parts[1].All(char.IsAsciiHexDigitLower) &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out generation) && generation > 0;
    }
    internal static async Task<List<LibraryEnvelope>> Read(ILibraryStorage storage, string lib, CancellationToken ct)
    {
        string dir = PathFor(lib);
        List<LibraryEnvelope> rows = [];
        foreach (var name in await storage.List(dir, ct))
        {
            if (!TryName(name, out int gen)) continue;
            var raw = await storage.Get(dir + "/" + name, ct) ?? throw new LibraryError("library_missing");
            var body = JsonNode.Parse(raw)!.AsObject();
            if ((string?)body["lib"] != lib) throw new LibraryError("library_mismatch");
            if ((int?)body["v"] != 1 || (int?)body["gen"] != gen || name != $"envelope-{gen}-{Hash(raw)}.json")
                throw new LibraryError("library_damaged");
            rows.Add(new(name, body));
        }
        return rows.OrderByDescending(e => e.Generation).ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
    }
    static byte[] Derive(string passphrase, string lib, JsonObject kdf)
    {
        if (passphrase.Length is < 8 or > 128) throw new LibraryError("bad_passphrase");
        var salt = CloudKeys.Decode((string)kdf["salt"]!);
        int iter = (int)kdf["iter"]!;
        if ((string?)kdf["alg"] != "pbkdf2-sha256" || iter is < CloudKeys.Iterations or > 10000000 || salt.Length is < 16 or > 64)
            throw new LibraryError("library_damaged");
        var master = CloudKeys.Master(passphrase, salt, iter);
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, Guid.Parse(lib).ToByteArray(bigEndian: true), "pane-free-wrap-v1"u8.ToArray()); }
        finally { CryptographicOperations.ZeroMemory(master); }
    }
    static byte[] Aad(string lib, int gen) => Encoding.UTF8.GetBytes($"pane-env-v1\0{lib}\0{gen}");
    internal static LibraryEnvelope Wrap(string lib, byte[] key, string passphrase, LibraryEnvelope? parent)
    {
        var kdf = new JsonObject { ["alg"]="pbkdf2-sha256", ["iter"]=(int?)parent?.Body["kdf"]?["iter"] ?? CloudKeys.Iterations,
            ["salt"]=CloudKeys.Encode(RandomNumberGenerator.GetBytes(16)) };
        var wk = Derive(passphrase, lib, kdf);
        try
        {
            int gen = checked((parent?.Generation ?? 0) + 1);
            byte[] nonce = RandomNumberGenerator.GetBytes(12), bytes = new byte[48];
            using var aes = new AesGcm(wk, 16);
            aes.Encrypt(nonce, key, bytes.AsSpan(0,32), bytes.AsSpan(32), Aad(lib, gen));
            var body = new JsonObject { ["v"]=1, ["lib"]=lib, ["gen"]=gen, ["parent"]=parent?.Name, ["kdf"]=kdf,
                ["nonce"]=CloudKeys.Encode(nonce), ["wrapped"]=CloudKeys.Encode(bytes),
                ["createdAt"]=DateTimeOffset.UtcNow, ["createdBy"]=Environment.MachineName };
            return new($"envelope-{gen}-{Hash(Encoding.UTF8.GetBytes(body.ToJsonString()))}.json", body);
        }
        finally { CryptographicOperations.ZeroMemory(wk); }
    }
    byte[] Unwrap(string passphrase)
    {
        var wk = Derive(passphrase, Library, Body["kdf"]!.AsObject());
        try
        {
            var bytes = CloudKeys.Decode((string)Body["wrapped"]!);
            byte[] key = new byte[32];
            using var aes = new AesGcm(wk, 16);
            aes.Decrypt(CloudKeys.Decode((string)Body["nonce"]!), bytes.AsSpan(0,32), bytes.AsSpan(32), key, Aad(Library, Generation));
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(wk); }
    }
    internal static byte[] Unlock(IReadOnlyList<LibraryEnvelope> rows, string passphrase)
    {
        var current = rows.FirstOrDefault() ?? throw new LibraryError("library_missing");
        while (true)
        {
            try { return current.Unwrap(passphrase); }
            catch (AuthenticationTagMismatchException)
            {
                var parent = (string?)current.Body["parent"];
                current = rows.FirstOrDefault(r => r.Name == parent && r.Generation == current.Generation - 1 &&
                    DateTimeOffset.UtcNow - current.Created < TimeSpan.FromDays(30)) ?? throw new LibraryError("bad_passphrase");
            }
        }
    }
    internal Task Write(ILibraryStorage storage, CancellationToken ct) =>
        storage.Put(PathFor(Library) + "/" + Name, Encoding.UTF8.GetBytes(Body.ToJsonString()), ct);
    internal static async Task RetireOld(ILibraryStorage storage, string lib, IReadOnlyList<LibraryEnvelope> rows, CancellationToken ct)
    {
        // 保留期从后继封套发布算起，长期未改口令的第一代也有完整的迁移窗口。
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        foreach (var row in rows.Skip(1))
            if (rows.Any(next => next.Generation > row.Generation && next.Created <= cutoff) ||
                row.Generation == rows[0].Generation && row.Created <= cutoff && rows[0].Created <= cutoff)
                await storage.Delete(PathFor(lib) + "/" + row.Name, ct);
    }
    internal static async Task<List<SyncLibraryInfo>> Discover(ILibraryStorage storage, CancellationToken ct)
    {
        List<SyncLibraryInfo> result = [];
        foreach (string name in await storage.List("PaneSync", ct))
        {
            if (!name.StartsWith("lib-", StringComparison.Ordinal) || !ValidId(name[4..])) continue;
            var env = (await Read(storage, name[4..], ct)).LastOrDefault();
            if (env != null)
            {
                int devices = (await storage.List("PaneSync/" + name + "/devices", ct)).Count(n => n.EndsWith(".json") && ValidId(n[..^5]));
                result.Add(new(env.Library, env.Created, devices, (string?)env.Body["createdBy"]));
            }
        }
        return result;
    }
}
