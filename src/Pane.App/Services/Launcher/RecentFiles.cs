using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services.Launcher;

internal sealed class RecentFiles(Func<string>? directory = null, Func<string, RecentFiles.Target?>? readLink = null)
{
    internal sealed record Target(string Path, bool Folder);
    readonly Dictionary<string, (DateTime Opened, Target? Target)> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim gate = new(1);
    char[]? pathBuffer;

    [DllImport("Pane.Native.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int PaneRecentLink(string path, [Out] char[] target, int capacity, out int directory);

    Target? ReadLink(string path)
    {
        if (readLink != null) return readLink(path);
        var buffer = pathBuffer ??= new char[32768];
        if (PaneRecentLink(path, buffer, buffer.Length, out int folder) == 0) return null;
        string fullPath = Environment.ExpandEnvironmentVariables(new string(buffer, 0, Array.IndexOf(buffer, '\0')));
        return Path.IsPathFullyQualified(fullPath) ? new(Path.TrimEndingDirectorySeparator(fullPath), folder != 0) : null;
    }

    internal async Task<FilePage> ReadAsync(FileCategory category, int max, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        var hits = new List<FileHit>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(300);
        var stop = budget.Token;
        try
        {
            await gate.WaitAsync(stop).ConfigureAwait(false);
            // 单次 Shell 调用无法中断。超时先交还已完成的行，由原工作线程释放 COM 和缓存锁。
            var work = Task.Run(() =>
            {
                try { Scan(hits, stop); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                finally { gate.Release(); }
            });
            await work.WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        lock (hits)
        {
            var counts = Enum.GetValues<FileCategory>().ToDictionary(c => c, _ => 0);
            foreach (var hit in hits)
                if (hit.Category != FileCategory.All) counts[hit.Category]++;
            counts[FileCategory.All] = hits.Count;
            var page = hits.Where(h => category == FileCategory.All || h.Category == category).Take(max).ToArray();
            return new(page, page.Length, counts);
        }
    }

    void Scan(List<FileHit> hits, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return;
        // Windows 的 SpecialFolder.Recent 通过 SHGetKnownFolderPath(FOLDERID_Recent) 取路径。
        var path = directory?.Invoke() ?? Environment.GetFolderPath(Environment.SpecialFolder.Recent, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrEmpty(path)) return;
        var links = new DirectoryInfo(path).EnumerateFiles("*.lnk", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        var present = links.Select(f => f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string stale in cache.Keys.Where(k => !present.Contains(k)).ToArray()) cache.Remove(stale);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fixedRoots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            if (stop.IsCancellationRequested) break;
            if (!cache.TryGetValue(link.FullName, out var entry) || entry.Opened != link.LastWriteTimeUtc)
                cache[link.FullName] = entry = (link.LastWriteTimeUtc, ReadLink(link.FullName));
            if (entry.Target is not {} target || !seen.Add(target.Path) || stop.IsCancellationRequested) continue;
            if (Hit(target, entry.Opened, fixedRoots) is {} hit)
                lock (hits) hits.Add(hit);
        }
    }

    internal static FileHit? Hit(Target target, DateTime opened, Dictionary<string, bool> fixedRoots)
    {
        string path = target.Path;
        bool folder = target.Folder;
        long? size = null;
        DateTimeOffset? modified = null;
        string root = Path.GetPathRoot(path)!;
        if (!fixedRoots.TryGetValue(root, out bool local))
            fixedRoots[root] = local = !root.StartsWith(@"\\", StringComparison.Ordinal) && new DriveInfo(root).DriveType == DriveType.Fixed;
        if (local)
        {
            try
            {
                var info = new FileInfo(path);
                var attributes = info.Attributes;
                if (attributes == (FileAttributes)(-1)) return null;
                folder = attributes.HasFlag(FileAttributes.Directory);
                modified = info.LastWriteTimeUtc;
                if (!folder) size = info.Length;
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        string name = Path.GetFileName(path);
        return new(path, name.Length == 0 ? path : name, FileSearch.Category(name, folder), size, modified) { Opened = opened };
    }
}
