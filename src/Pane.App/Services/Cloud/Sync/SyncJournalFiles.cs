using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed class SyncJournalFiles(string data)
{
    internal string DirectoryPath => Path.Combine(data, "sync");
    static string Safe(string value) => value.Length is > 0 and < 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        ? value : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal string PathFor(SyncBackendKind backend, string id) =>
        Path.Combine(DirectoryPath, backend.ToString().ToLowerInvariant() + "-" + Safe(id) + ".json");
    internal static void Atomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path + ".tmp")) { stream.Write(bytes); stream.Flush(true); }
        File.Move(path + ".tmp", path, true);
    }
    internal void Migrate()
    {
        string old = Path.Combine(data, "cloud", "sync.json");
        if (!File.Exists(old)) return;
        byte[] bytes = File.ReadAllBytes(old);
        var json = JsonNode.Parse(bytes)!.AsObject();
        string account = (string?)json["Account"] ?? "unbound";
        string dest = PathFor(SyncBackendKind.Cloud, account);
        if (File.Exists(dest))
        {
            if (bytes.AsSpan().SequenceEqual(File.ReadAllBytes(dest)))
            {
                if (!File.Exists(Path.Combine(DirectoryPath,"cloud-owner"))) MarkOwner(account);
                File.Delete(old);
            }
            return;
        }
        if (Directory.Exists(DirectoryPath) && Directory.EnumerateFiles(DirectoryPath,"cloud-*.json").Any()) return;
        Atomic(dest, bytes);
        Atomic(Path.Combine(DirectoryPath, "cloud-owner"), Encoding.UTF8.GetBytes(account));
        File.Delete(old);
    }
    internal SyncJournal Load(string path, string keyId)
    {
        string previous = path + "." + Safe(keyId);
        if (!File.Exists(path) && File.Exists(previous)) File.Move(previous,path);
        var journal = SyncJournal.Read(path);
        if (journal.KeyId == null || journal.KeyId == keyId) return journal;
        File.Move(path, path + "." + Safe(journal.KeyId), true);
        if (File.Exists(previous)) File.Move(previous, path);
        return SyncJournal.Read(path);
    }
    internal SyncJournal Cloud(string owner, string keyId)
    {
        Migrate();
        string path = PathFor(SyncBackendKind.Cloud, owner);
        string pointer = Path.Combine(DirectoryPath, "cloud-owner");
        if (!File.Exists(path) && File.Exists(pointer))
        {
            var last = File.ReadAllText(pointer);
            if (last != owner) return SyncJournal.Read(PathFor(SyncBackendKind.Cloud,last));
        }
        return Load(path, keyId);
    }
    internal void MarkOwner(string owner)
    {
        string path = Path.Combine(DirectoryPath, "cloud-owner");
        if (!File.Exists(path) || File.ReadAllText(path) != owner) Atomic(path, Encoding.UTF8.GetBytes(owner));
    }
}
