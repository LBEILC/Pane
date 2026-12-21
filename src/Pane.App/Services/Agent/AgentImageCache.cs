using System.Diagnostics;
using System.Security.Cryptography;

namespace Pane.Services.Agent;

/// <summary>写入临时目录后的图片副本信息。</summary>
internal readonly record struct AgentCachedImage(string Path, long Bytes, DateTimeOffset ExpiresAt);

/// <summary>
/// clip read 图片临时副本缓存（任务 200 5.2）：
/// - 目录：%TEMP%\Pane-agent\，不暴露剪贴板历史原文件路径；
/// - 同一条目 24 小时内再读复用已有副本并顺延过期时间（原图与缩略图分开复用）；
/// - 启动时和能力启用期间每小时清理过期文件，总量超 1 GB 从最旧的删；
/// - Agent 能力停用时清空整个目录。
/// </summary>
internal sealed class AgentImageCache : IDisposable
{
    public const long DefaultMaxBytes = 1024L * 1024 * 1024; // 1 GiB
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);

    static readonly char[] SuffixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789".ToCharArray();

    readonly string directory;
    readonly TimeProvider time;
    readonly long maxBytes;
    readonly TimeSpan ttl;
    readonly TimeSpan cleanupInterval;
    readonly Func<string> suffixFactory;
    readonly object gate = new();
    readonly Dictionary<(string EntryId, bool Thumbnail), CachedEntry> entries = [];
    ITimer? timer;
    bool disposed;

    sealed record CachedEntry(string Path, long Bytes, DateTimeOffset TouchedAt);

    public AgentImageCache(
        string? directory = null,
        TimeProvider? time = null,
        long maxBytes = DefaultMaxBytes,
        TimeSpan? ttl = null,
        TimeSpan? cleanupInterval = null,
        Func<string>? suffixFactory = null)
    {
        this.directory = directory ?? Path.Combine(Path.GetTempPath(), "Pane-agent");
        this.time = time ?? TimeProvider.System;
        this.maxBytes = Math.Max(1, maxBytes);
        this.ttl = ttl ?? DefaultTtl;
        this.cleanupInterval = cleanupInterval ?? DefaultCleanupInterval;
        this.suffixFactory = suffixFactory ?? RandomSuffix;
    }

    public string DirectoryPath => directory;

    /// <summary>获取或创建条目对应的临时 PNG 副本，24 小时内复用并顺延过期时间。</summary>
    public AgentCachedImage GetOrCopy(string entryId, bool isThumbnail, string sourcePath)
    {
        string safeId = SanitizeId(entryId);
        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists) throw new FileNotFoundException("源文件不存在", sourcePath); // 不翻译：内部异常
        long sourceLength = sourceInfo.Length;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            EnsureDirectorySafe();
            var now = time.GetUtcNow();
            var key = (safeId, isThumbnail);

            // 1. 内存索引命中且未过期、字节数一致：直接复用并顺延过期时间。
            if (entries.TryGetValue(key, out var existing) && existing.TouchedAt + ttl > now && IsReusableFile(existing.Path, sourceLength))
            {
                TouchFile(existing.Path, now);
                entries[key] = existing with { TouchedAt = now };
                return new(existing.Path, existing.Bytes, now + ttl);
            }

            // 2. 重启后内存索引为空时，按前缀找磁盘上未过期的旧副本。
            string prefix = isThumbnail ? safeId + "-thumb-" : safeId + "-";
            if (TryFindDiskCopy(prefix, isThumbnail, sourceLength, now, out string? diskPath))
            {
                TouchFile(diskPath!, now);
                entries[key] = new(diskPath!, sourceLength, now);
                return new(diskPath!, sourceLength, now + ttl);
            }

            // 3. 新建副本（先写 .tmp 再原子移动，避免留下半成品）。
            string targetPath = AllocatePath(prefix);
            string tempPath = targetPath + ".tmp";
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: true);
                TouchFile(tempPath, now);
                File.Move(tempPath, targetPath, overwrite: false);
                TouchFile(targetPath, now);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }

            entries[key] = new(targetPath, sourceLength, now);
            CleanupLocked(now, keepPath: targetPath);
            return new(targetPath, sourceLength, now + ttl);
        }
    }

    /// <summary>清理过期文件和遗留临时文件，并在目录超过容量上限时从最旧的删。</summary>
    public void CleanupExpired()
    {
        lock (gate)
        {
            if (disposed) return;
            CleanupLocked(time.GetUtcNow(), keepPath: null);
        }
    }

    /// <summary>能力启用时启动每小时一次的过期清理定时器。</summary>
    public void StartPeriodicCleanup()
    {
        lock (gate)
        {
            if (disposed || timer != null) return;
            timer = time.CreateTimer(_ => CleanupSafe(), null, cleanupInterval, cleanupInterval);
        }
    }

    /// <summary>能力停用时停止定时清理并清空整个临时目录（任务 200 5.2、第九节）。</summary>
    public void StopAndClear()
    {
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
            entries.Clear();
            if (!Directory.Exists(directory) || IsReparsePoint(directory)) return;
            try
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                    TryDeleteFile(file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
            timer = null;
        }
    }

    void CleanupSafe()
    {
        try { CleanupExpired(); }
        catch (Exception ex) { Trace.WriteLine(ex); }
    }

    void CleanupLocked(DateTimeOffset now, string? keepPath)
    {
        if (!Directory.Exists(directory) || IsReparsePoint(directory))
        {
            entries.Clear();
            return;
        }

        var cutoffUtc = (now - ttl).UtcDateTime;
        var remaining = new List<FileInfo>();
        long totalBytes = 0;

        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (keepPath != null && file.FullName.Equals(keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    remaining.Add(file);
                    totalBytes += file.Length;
                    continue;
                }

                // 持锁期间没有并发写入，残留 .tmp 一律视作中断遗留清理。
                if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file.FullName);
                    continue;
                }

                if (file.LastWriteTimeUtc <= cutoffUtc)
                {
                    TryDeleteFile(file.FullName);
                    continue;
                }

                remaining.Add(file);
                totalBytes += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(ex);
            return;
        }

        if (totalBytes > maxBytes)
        {
            remaining.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            for (int i = 0; i < remaining.Count && totalBytes > maxBytes; i++)
            {
                var file = remaining[i];
                if (keepPath != null && file.FullName.Equals(keepPath, StringComparison.OrdinalIgnoreCase)) continue;
                long len = file.Length;
                if (TryDeleteFile(file.FullName)) totalBytes -= len;
            }
        }

        // 同步内存索引，移除已不存在的项。
        if (entries.Count > 0)
        {
            List<(string, bool)>? stale = null;
            foreach (var (k, v) in entries)
                if (!File.Exists(v.Path)) (stale ??= []).Add(k);
            if (stale != null)
                foreach (var k in stale) entries.Remove(k);
        }
    }

    bool TryFindDiskCopy(string prefix, bool isThumbnail, long expectedLength, DateTimeOffset now, out string? found)
    {
        found = null;
        if (!Directory.Exists(directory) || IsReparsePoint(directory)) return false;
        var cutoffUtc = (now - ttl).UtcDateTime;
        try
        {
            FileInfo? best = null;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(prefix + "*.png"))
            {
                if (!isThumbnail && file.Name.StartsWith(prefix + "thumb-", StringComparison.OrdinalIgnoreCase)) continue;
                if (file.LastWriteTimeUtc <= cutoffUtc) continue;
                if (file.Length != expectedLength) continue;
                if (best == null || file.LastWriteTimeUtc > best.LastWriteTimeUtc) best = file;
            }
            if (best != null) { found = best.FullName; return true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex); }
        return false;
    }

    string AllocatePath(string prefix)
    {
        for (int attempt = 0; attempt < 32; attempt++)
        {
            string suffix = attempt == 0 ? suffixFactory() : RandomSuffix();
            string candidate = Path.Combine(directory, $"{prefix}{suffix}.png");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{prefix}{Guid.NewGuid().ToString("N")[..8]}.png");
    }

    void EnsureDirectorySafe()
    {
        if (Directory.Exists(directory))
        {
            if (IsReparsePoint(directory))
                throw new IOException("临时目录不能是符号链接或挂载点"); // 不翻译：安全防护异常
            return;
        }
        Directory.CreateDirectory(directory);
    }

    static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    static bool IsReusableFile(string path, long expectedLength)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == expectedLength;
        }
        catch { return false; }
    }

    static void TouchFile(string path, DateTimeOffset timestamp)
    {
        try { File.SetLastWriteTimeUtc(path, timestamp.UtcDateTime); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex); }
    }

    static bool TryDeleteFile(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static string SanitizeId(string id)
    {
        if (string.IsNullOrEmpty(id)) return "clip";
        Span<char> buf = id.Length <= 64 ? stackalloc char[id.Length] : new char[id.Length];
        int n = 0;
        foreach (char c in id)
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-') buf[n++] = c;
        return n > 0 ? new string(buf[..n]) : "clip";
    }

    static string RandomSuffix()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        Span<char> chars = stackalloc char[4];
        for (int i = 0; i < 4; i++) chars[i] = SuffixAlphabet[bytes[i] % SuffixAlphabet.Length];
        return new string(chars);
    }
}
