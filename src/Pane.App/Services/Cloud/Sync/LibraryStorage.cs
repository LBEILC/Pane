using System.Runtime.InteropServices;

namespace Pane.Services.Cloud;

internal sealed class LibraryError(string code) : Exception(code)
{
    internal string Code => Message;
    internal static string From(Exception error) => error switch
    {
        LibraryError e => e.Code,
        DirectoryNotFoundException => "folder_missing",
        UnauthorizedAccessException => "folder_denied",
        IOException e when (e.HResult & 0xffff) is 39 or 112 => "storage_full",
        IOException or HttpRequestException or OperationCanceledException => "network",
        _ => "library_damaged"
    };
}

// 路径均相对用户选定的根。目录只显式逐层创建，写普通对象不负责补祖先。
internal interface ILibraryStorage : IDisposable
{
    Task<string[]> List(string path, CancellationToken ct);
    Task MakeDirectory(string path, CancellationToken ct);
    Task<byte[]?> Get(string path, CancellationToken ct);
    Task Put(string path, byte[] bytes, CancellationToken ct);
    Task WriteDevice(string path, byte[] bytes, CancellationToken ct);
    Task Delete(string path, CancellationToken ct);
    Task<bool> Probe(CancellationToken ct);
    Task Wait(bool active, CancellationToken ct);
}

internal sealed class FolderStorage : ILibraryStorage
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool CreateDirectoryW(string path, nint securityAttributes);
    readonly string root;
    internal FolderStorage(string? selected, string data)
    {
        if (string.IsNullOrWhiteSpace(selected) || !Path.IsPathFullyQualified(selected)) throw new LibraryError("folder_invalid");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        if (!Directory.Exists(path)) throw new LibraryError("folder_missing");
        foreach (string reserved in new[] { data, AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) })
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reserved));
            if (path.Equals(full, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new LibraryError("folder_invalid");
        }
        for (DirectoryInfo? parent = new(path); parent != null; parent = parent.Parent)
            if (parent.LinkTarget != null) throw new LibraryError("folder_invalid");
        if (path == Path.GetPathRoot(path)) throw new LibraryError("folder_invalid");
        root = path;
        direct = Path.GetFileName(path).Equals("PaneSync", StringComparison.OrdinalIgnoreCase);
    }
    readonly bool direct;
    string Resolve(string relative)
    {
        if (!Directory.Exists(root)) throw new LibraryError("folder_missing");
        var path = root;
        foreach (string name in relative.Split('/').Skip(direct ? 1 : 0))
        {
            if (name.Length == 0) continue;
            if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new LibraryError("library_damaged");
            path = Path.Combine(path, name);
            if (new FileInfo(path).LinkTarget != null) throw new LibraryError("folder_invalid");
        }
        return path;
    }
    static bool Available(FileAttributes attributes) => ((int)attributes & (0x1000 | 0x40000 | 0x400000)) == 0;
    public Task<string[]> List(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dir = Resolve(path);
        if (!Directory.Exists(dir)) return Task.FromResult(Array.Empty<string>());
        return Task.FromResult(new DirectoryInfo(dir).EnumerateFileSystemInfos().Where(info =>
        {
            ct.ThrowIfCancellationRequested();
            return info.LinkTarget == null && Available(info.Attributes);
        }).Select(info => info.Name).ToArray());
    }
    public Task MakeDirectory(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dest = Resolve(path);
        if (Directory.Exists(dest)) return Task.CompletedTask;
        if (dest == root) throw new LibraryError("folder_missing");
        // 单层创建避免网盘在检查后掉线时由递归创建重新造出挂载点。
        if (!CreateDirectoryW(dest,0))
        {
            int code = Marshal.GetLastWin32Error();
            if (code != 183 || !Directory.Exists(dest))
                throw new LibraryError(code switch { 2 or 3 => "folder_missing", 5 => "folder_denied", 112 => "storage_full", _ => "network" });
        }
        return Task.CompletedTask;
    }
    public async Task<byte[]?> Get(string path, CancellationToken ct)
    {
        string dest = Resolve(path);
        try
        {
            if (!Available(File.GetAttributes(dest))) return null;
            return await File.ReadAllBytesAsync(dest, ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    public Task Put(string path, byte[] bytes, CancellationToken ct) => AtomicPut(path,bytes,false,ct);
    public Task WriteDevice(string path, byte[] bytes, CancellationToken ct) => AtomicPut(path,bytes,true,ct);
    async Task AtomicPut(string path, byte[] bytes, bool replace, CancellationToken ct)
    {
        string dest = Resolve(path), temp = Path.Combine(Path.GetDirectoryName(dest)!, ".~" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await stream.WriteAsync(bytes, ct);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            try { File.Move(temp, dest, replace); }
            catch (IOException) when (File.Exists(dest))
            {
                if (!(await File.ReadAllBytesAsync(dest, ct)).AsSpan().SequenceEqual(bytes)) throw new LibraryError("library_damaged");
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public Task Delete(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        File.Delete(Resolve(path));
        return Task.CompletedTask;
    }
    public async Task<bool> Probe(CancellationToken ct)
    {
        await MakeDirectory("PaneSync", ct);
        string path = "PaneSync/.probe-" + Guid.NewGuid().ToString("N");
        try { await Put(path, [1], ct); return true; }
        finally { await Delete(path, CancellationToken.None); }
    }
    public async Task Wait(bool active, CancellationToken ct)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Resolve("PaneSync")) { IncludeSubdirectories = true };
        watcher.Created += (_, _) => changed.TrySetResult();
        watcher.Deleted += (_, _) => changed.TrySetResult();
        watcher.Changed += (_, _) => changed.TrySetResult();
        watcher.Renamed += (_, _) => changed.TrySetResult();
        watcher.Error += (_, _) => changed.TrySetResult();
        watcher.EnableRaisingEvents = true;
        try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(60), ct); }
        catch (TimeoutException) { return; }
        await Task.Delay(2000, ct);
    }
    public void Dispose() { }
}
