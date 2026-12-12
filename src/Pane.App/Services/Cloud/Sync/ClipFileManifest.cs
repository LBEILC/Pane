using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal static class ClipFileManifest
{
    internal static string Fingerprint(IEnumerable<ClipFileItem> files)
    {
        var text = new StringBuilder("files-v1\n");
        foreach (var f in files)
            text.Append(f.Name).Append('\n').Append(f.Length.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append(f.Sha256.ToLowerInvariant()).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    internal static JsonArray Encode(IEnumerable<ClipFileItem> files) => new(files.Select(f => (JsonNode)new JsonObject
    {
        ["id"] = f.FileId, ["ver"] = f.Version, ["name"] = f.Name, ["len"] = f.Length,
        ["cs"] = f.ChunkBytes, ["sha"] = f.Sha256.ToLowerInvariant()
    }).ToArray());

    internal static ClipFileItem[]? Read(JsonObject b)
    {
        try
        {
            if ((int?)b["v"] != 2 || (string?)b["kind"] != "Files" || b["files"] is not JsonArray list ||
                list.Count is 0 or > ClipFileLimits.MaxFilesPerGroup || b["origin"] is not JsonValue origin ||
                string.IsNullOrEmpty(origin.GetValue<string>()) || b["source"] is not JsonValue ||
                b["tags"] is not JsonArray tags || tags.Any(t => t is not JsonValue v || !v.TryGetValue<string>(out _))) return null;
            _ = DateTimeOffset.FromUnixTimeMilliseconds((long)b["copied"]!);
            _ = (string)b["source"]!; _ = (bool)b["pinned"]!;
            foreach (string clock in new[] { "at", "pinAt", "tagsAt" }) _ = (long)b[clock]!;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var files = new List<ClipFileItem>(list.Count);
            long total = 0;
            foreach (var node in list)
            {
                var f = node!.AsObject();
                string id = (string)f["id"]!, version = (string)f["ver"]!, name = (string)f["name"]!, sha = (string)f["sha"]!;
                long length = (long)f["len"]!;
                int chunk = (int)f["cs"]!;
                ClipFileCrypto.DecodeId(id); ClipFileCrypto.DecodeId(version);
                if (!ids.Add(id) || name.Length is 0 or > 255 || name.Any(c => c is '/' or '\\' or ':' || char.IsControl(c)) ||
                    length < 0 || length > ClipFileLimits.LanMaxBytes - total || chunk <= 0 ||
                    sha.Length != 64 || sha.Any(c => !char.IsAsciiHexDigitLower(c))) return null;
                total += length;
                files.Add(new(id, version, name, length, sha.ToUpperInvariant())
                    { ChunkBytes = chunk, Error = chunk == ClipFileLimits.ChunkBytes ? null : "not_supported" });
            }
            return (string?)b["h"] == Fingerprint(files) ? files.ToArray() : null;
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or NullReferenceException or ArgumentException or OverflowException)
        { return null; }
    }
}
