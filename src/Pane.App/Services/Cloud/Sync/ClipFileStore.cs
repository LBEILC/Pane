using System.Security.Cryptography;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

namespace Pane.Services.Cloud;

internal sealed class ClipFileStore(SettingsStore settings)
{
    internal string Root
    {
        get
        {
            var location = StorageLocation.Resolve(settings);
            return ClipboardFileCache.Root(settings.DirectoryPath, location);
        }
    }

    internal static async Task<(ClipFileItem[] Items, long[] Times)> Snapshot(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count is 0 or > ClipFileLimits.MaxFilesPerGroup) throw new InvalidDataException("too_large");
        var items = new List<ClipFileItem>(paths.Count);
        var times = new List<long>(paths.Count);
        long total = 0;
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("source_changed");
            using var parents = ClipFilePaths.Lock(Path.GetDirectoryName(path)!);
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using var input = ClipFilePaths.OpenSource(path, allowMove: true);
                long len = input.Length, stamp = File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks;
                if (len > ClipFileLimits.LanMaxBytes - total) throw new InvalidDataException("too_large");
                string sha = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
                if (!ClipFilePaths.SourceUnmoved(input, parents.SourcePath(path))) throw new IOException("source_changed");
                if (input.Position == len && input.Length == len && File.GetLastWriteTimeUtc(input.SafeFileHandle).Ticks == stamp)
                {
                    items.Add(new(CloudKeys.Encode(RandomNumberGenerator.GetBytes(16)), CloudKeys.Encode(RandomNumberGenerator.GetBytes(16)),
                        Path.GetFileName(path), len, sha) { State = ClipFileState.Ready, LocalPath = path, VerifiedBytes = len });
                    times.Add(stamp); total += len; break;
                }
                if (attempt != 0) throw new IOException("source_changed");
            }
        }
        return (items.ToArray(), times.ToArray());
    }

    internal static async Task Send(ClipFileItem item, long stamp, byte[] key, int first,
        Func<int, ReadOnlyMemory<byte>, CancellationToken, Task> write, CancellationToken ct, Action? changed = null)
    {
        string path = item.LocalPath ?? throw new IOException("source_changed");
        var (stream, expected) = await VerifiedSource(path, item, stamp, changed, ct);
        using var input = stream;
        using var crypto = new ClipFileCrypto(key, item);
        if (first < 0 || first >= crypto.Count) throw new InvalidDataException();
        input.Position = (long)first * ClipFileLimits.ChunkBytes;
        byte[] plain = new byte[Math.Min(item.Length, ClipFileLimits.ChunkBytes)], packet = new byte[plain.Length + 17];
        for (int i = first; i < crypto.Count; i++)
        {
            int size = crypto.PlainSize(i);
            await input.ReadExactlyAsync(plain.AsMemory(0, size), ct);
            crypto.Encrypt(i, plain.AsSpan(0, size), packet.AsSpan(0, size + 17));
            await write(i, packet.AsMemory(0, size + 17), ct);
            if (!ClipFilePaths.SourceUnmoved(input, expected))
            {
                changed?.Invoke();
                throw new IOException("source_changed");
            }
        }
    }

    static async Task<(FileStream Stream, string Expected)> VerifiedSource(string path, ClipFileItem item, long stamp, Action? changed, CancellationToken ct)
    {
        FileStream? stream = null;
        try
        {
            using var parents = ClipFilePaths.Lock(Path.GetDirectoryName(path)!);
            stream = ClipFilePaths.OpenSource(path, allowMove: true);
            // 禁止写入；摘要和发送共用同一只读句柄，避免对不同明文重用同一版本的 nonce。
            if (stream.Length != item.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != stamp ||
                !Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("source_changed");
            string expected = parents.SourcePath(path);
            if (!ClipFilePaths.SourceUnmoved(stream, expected)) throw new IOException("source_changed");
            var result = (stream, expected); stream = null;
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { changed?.Invoke(); throw new IOException("source_changed", e); }
        finally { stream?.Dispose(); }
    }

    internal static string SafeName(string name)
    {
        string clean = string.Concat(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c))).TrimEnd(' ', '.');
        if (clean.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(clean.Split('.')[0].TrimEnd(),
            @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant)) clean = "_" + clean;
        return clean.Length <= 245 ? clean : clean[..245];
    }

    internal void CheckSpace(ClipFileItem item, Func<string, long>? freeSpace = null)
    {
        string root = Root;
        long available = freeSpace?.Invoke(root) ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (available < item.Length + (256L << 20)) throw new IOException("disk_full");
    }

    internal async Task<string> Receive(ClipFileItem item, byte[] key,
        Func<int, Memory<byte>, CancellationToken, Task> read, Func<CancellationToken, Task> end,
        Action<long> progress, Action verifying, CancellationToken ct, Func<string, long>? freeSpace = null)
    {
        using var crypto = new ClipFileCrypto(key, item);
        string root = Root;
        CheckSpace(item, freeSpace);
        using var partial = ClipFilePaths.Lock(Path.Combine(root, "partial"), true);
        string part = Path.Combine(root, "partial", item.FileId + "-" + item.Version + ".part");
        using var output = ClipFilePaths.CreatePartial(part);
        bool committed = false;
        try
        {
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] plain = new byte[Math.Min(item.Length, ClipFileLimits.ChunkBytes)], packet = new byte[plain.Length + 17];
                for (int i = 0; i < crypto.Count; i++)
                {
                    int size = crypto.PlainSize(i);
                    await read(i, packet.AsMemory(0, size + 17), ct);
                    crypto.Decrypt(i, packet.AsSpan(0, size + 17), plain.AsSpan(0, size));
                    hash.AppendData(plain.AsSpan(0, size));
                    await output.WriteAsync(plain.AsMemory(0, size), ct);
                    progress(output.Position);
                }
                await end(ct);
                verifying();
                if (output.Length != item.Length || !Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("verify_failed");
                await output.FlushAsync(ct);
            }
            using var target = ClipFilePaths.Lock(Path.Combine(root, item.FileId), true);
            string name = SafeName(item.Name);
            for (int i = 1; ; i++)
            {
                ct.ThrowIfCancellationRequested();
                string leaf = i == 1 ? name : Path.GetFileNameWithoutExtension(name) + $" ({i})" + Path.GetExtension(name);
                string path = Path.Combine(root, item.FileId, leaf);
                try { ClipFilePaths.Publish(output, path); committed = true; return path; }
                catch (IOException e) when ((e.HResult & 65535) is 80 or 183) { }
            }
        }
        catch (EndOfStreamException e) { throw new InvalidDataException("verify_failed", e); }
        catch (IOException e) when ((e.HResult & 65535) is 39 or 112) { throw new IOException("disk_full", e); }
        finally { if (!committed) ClipFilePaths.Discard(output); }
    }

    internal void Delete(ClipFileItem f)
    {
        ClipboardFileCache.Remove(Root, f);
    }
}
