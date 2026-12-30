using Pane.Contracts;
namespace Pane.Services.Launcher;

/// <summary>打开过的一项。Count 是在 Pane 里选过几次（不分关键词）；只在 Windows 最近使用里出现的为 0。</summary>
internal sealed record OpenedFile(FileHit Hit, int Count, DateTimeOffset Last);

/// <summary>
/// 打开过的文件和文件夹（issue 126）：搜索记忆加 Windows 的最近使用记录，给文件排序用。
/// 搜索只读内存里的快照，读快捷方式和查文件是否存在都在后台；「记住搜索时的选择」关着时不读也不给。
/// </summary>
internal sealed class FileHabits(Func<SearchMemory?> memory, RecentFiles recent, Func<bool> enabled)
{
    internal const int Limit = 300;
    internal static readonly IReadOnlyDictionary<string, OpenedFile> Empty = new Dictionary<string, OpenedFile>();
    const long FreshMilliseconds = 30000;
    readonly object gate = new();
    IReadOnlyDictionary<string, OpenedFile> snapshot = Empty;
    Task loading = Task.CompletedTask;
    long loadedAt;
    int loadedVersion = -1;

    /// <summary>正在进行的后台读取，测试等它。</summary>
    internal Task Loading { get { lock (gate) return loading; } }

    internal IReadOnlyDictionary<string, OpenedFile> Current
    {
        get
        {
            lock (gate)
            {
                if (!enabled()) { snapshot = Empty; loadedVersion = -1; return Empty; }
                int version = memory()?.Version ?? 0;
                if (loading.IsCompleted && (version != loadedVersion || Environment.TickCount64 - loadedAt >= FreshMilliseconds))
                {
                    loadedVersion = version;
                    loadedAt = Environment.TickCount64;
                    loading = Task.Run(LoadAsync);
                }
                return snapshot;
            }
        }
    }

    async Task LoadAsync()
    {
        try
        {
            var picks = memory()?.Opened() ?? [];
            var opened = new Dictionary<string, OpenedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var hit in (await recent.ReadAsync(FileCategory.All, Limit, CancellationToken.None).ConfigureAwait(false)).Items)
            {
                var last = hit.Opened ?? DateTimeOffset.MinValue;
                var pick = picks.GetValueOrDefault(hit.Path);
                opened[hit.Path] = new(hit with { Opened = null }, pick.Count, pick.Last > last ? pick.Last : last);
            }
            var roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, pick) in picks.OrderByDescending(p => p.Value.Last).Take(Limit))
                // 网络和可移动磁盘上的不探测，免得等慢速位置；删掉的不要。
                if (!opened.ContainsKey(path) && RecentFiles.Hit(new(path, false), pick.Last.UtcDateTime, roots) is { Modified: not null } hit)
                    opened[path] = new(hit with { Opened = null }, pick.Count, pick.Last);
            lock (gate) if (enabled()) snapshot = opened;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
