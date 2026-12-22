using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pane.Contracts;
using Pane.Localization;
namespace Pane.Services.Launcher;

/// <summary>
/// 文件名索引的一次查询。Text 支持空格（都要有）、引号、*、?、!、ext:、folder:、file: 和带反斜杠的路径片段。
/// Extensions 不为 null 时文件只给这些扩展名，文件夹照常；FilesOnly 不给文件夹。
/// </summary>
internal sealed record FileIndexQuery(string Text, FileCategory Category, FileSort Sort, IReadOnlyList<string>? Extensions = null, bool FilesOnly = false);

/// <summary>Counts 是各分类的数量（All 是合计），不受 Category 影响。Building：索引还没建完，结果只是已经找到的部分。</summary>
internal sealed record FileIndexPage(IReadOnlyList<FileHit> Items, int Total, IReadOnlyDictionary<FileCategory, int> Counts, bool Building = false);

internal readonly record struct FileIndexStatus(FileSearchState State, int Items);

internal interface IFileIndex
{
    Task<FileIndexPage> QueryAsync(FileIndexQuery query, int offset, int count, CancellationToken token);
    FileIndexStatus Status { get; }
    /// <summary>重新列一遍全盘；期间旧索引照常可搜。</summary>
    void Rebuild();
    /// <summary>打开搜索窗口时调用：把索引读进内存并立即跟进改动。</summary>
    void Warm();
}

/// <summary>内嵌的文件名索引（src/Pane.Native/FileIndex.cpp）。整个进程一份，用到它的能力各自 Acquire / Release。</summary>
internal sealed class NativeFileIndex(string directory, Action? start = null, Action? stop = null) : IFileIndex, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Row { public long Size, Time; public uint Path; public ushort PathLength, NameLength; public int Category; }

    [DllImport("Pane.Native.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int PaneIndexStart(string directory, string categories, string? drives, int threads);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneIndexStop();
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneIndexRebuild();
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneIndexWarm();
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern int PaneIndexGetStatus([Out] int[] status);
    [DllImport("Pane.Native.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int PaneIndexSearch(string text, string? extensions, int category, int recent, int offset, int count, SafeWaitHandle cancel,
        [Out] int[] page, [Out] Row[] rows, [Out] char[] paths, uint capacity);

    // PaneIndexPage 的布局：总数、12 个分类数量、行数、是否正在建、已找到、两个 64 位耗时
    const int Counts = 1, Rows = 13, Building = 14, PageInts = 20, AnyFile = 100;
    // PaneIndexStatus：状态、条目数、磁盘数、对齐，再加三个 64 位数
    const int StatusInts = 10;

    readonly object sync = new();
    // 按能力登记，不是计数：能力宿主启动时会对停用的能力也调一次 StopAsync，没有登记过的 Release 不能影响别人
    readonly HashSet<string> users = [];

    /// <summary>从 Document 开始依次是各分类的扩展名，和 <see cref="FileCategory"/> 的次序一致。</summary>
    internal static string CategoryTable => string.Join('|', Enum.GetValues<FileCategory>().Where(c => c >= FileCategory.Document).Select(c => FileSearch.Extensions[c]));

    public void Acquire(string module) { lock (sync) if (users.Add(module) && users.Count == 1) (start ?? Start)(); }
    public void Release(string module) { lock (sync) if (users.Remove(module) && users.Count == 0) (stop ?? PaneIndexStop)(); }
    public void Dispose() { lock (sync) if (users.Count > 0) { users.Clear(); (stop ?? PaneIndexStop)(); } }
    void Start() { Directory.CreateDirectory(directory); PaneIndexStart(directory, CategoryTable, null, 0); }

    public FileIndexStatus Status
    {
        get
        {
            var status = new int[StatusInts];
            return new(PaneIndexGetStatus(status) switch { 2 => FileSearchState.Ready, 3 => FileSearchState.Unavailable, _ => FileSearchState.Building }, status[1]);
        }
    }
    public void Rebuild() => PaneIndexRebuild();
    public void Warm() => _ = Task.Run(PaneIndexWarm);

    public Task<FileIndexPage> QueryAsync(FileIndexQuery query, int offset, int count, CancellationToken token) => Task.Run(() => Query(query, offset, count, token), token);

    static FileIndexPage Query(FileIndexQuery query, int offset, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int category = query.FilesOnly && query.Category == FileCategory.All ? AnyFile : (int)query.Category;
        string? extensions = query.Extensions == null ? null : string.Join(';', query.Extensions);
        var page = new int[PageInts];
        var rows = ArrayPool<Row>.Shared.Rent(Math.Max(1, count));
        var paths = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            int result;
            while ((result = PaneIndexSearch(query.Text, extensions, category, query.Sort == FileSort.Modified ? 1 : 0, offset, count, token.WaitHandle.SafeWaitHandle, page, rows, paths, (uint)paths.Length)) == 2)
            {
                int larger = paths.Length * 4;
                ArrayPool<char>.Shared.Return(paths);
                paths = ArrayPool<char>.Shared.Rent(larger);
            }
            token.ThrowIfCancellationRequested();
            if (result != 1) throw new FileSearchUnavailableException(Strings.Launcher_FileIndexUnavailable);
            var items = new FileHit[page[Rows]];
            for (int i = 0; i < items.Length; i++)
            {
                ref readonly var row = ref rows[i];
                var path = new string(paths, (int)row.Path, row.PathLength);
                DateTimeOffset? modified = row.Time is > 0 and <= 2650467743999999999 ? DateTimeOffset.FromFileTime(row.Time) : null;
                items[i] = new(path, path[^row.NameLength..], (FileCategory)row.Category, row.Size < 0 ? null : row.Size, modified);
            }
            var counts = new Dictionary<FileCategory, int>();
            foreach (var c in Enum.GetValues<FileCategory>()) counts[c] = page[Counts + (int)c];
            return new(items, page[0], counts, page[Building] != 0);
        }
        finally
        {
            ArrayPool<Row>.Shared.Return(rows);
            ArrayPool<char>.Shared.Return(paths);
        }
    }
}
