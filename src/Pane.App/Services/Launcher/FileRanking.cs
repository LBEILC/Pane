using System.Text;
using Pane.Contracts;
namespace Pane.Services.Launcher;

internal static class FileRanking
{
    static readonly HashSet<string> clutter = new(StringComparer.OrdinalIgnoreCase)
        { "AppData", "Temp", "tmp", "node_modules", "__pycache__", "site-packages", "WinSxS", "System Volume Information" };
    internal static bool Plain(string text) => text.IndexOfAny(['\\','/','*','?',':','"','|','<','>','!']) < 0;

    static (int Tier, int Index) Match(string name, string word)
    {
        int first = name.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        if (first < 0) return (0, -1);
        if (first == 0) return (name.Length == word.Length ? 4 : 3, 0);
        for (int i = first; i >= 0; i = name.IndexOf(word, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            char before = name[i - 1];
            if (char.IsWhiteSpace(before) || "-_.()[]{}+@#,，、".Contains(before) ||
                char.IsLower(before) && char.IsUpper(name[i])) return (2, i);
        }
        return (1, first);
    }

    static (int Tier, IReadOnlyList<TextSpan>? Spans) MatchName(string name, string text, string[] words)
    {
        var (tier, index) = Match(name, text);
        if (words.Length == 1) return (tier, index < 0 ? null : [new(index, text.Length)]);
        var spans = new List<TextSpan>();
        int lowest = 4;
        foreach (string word in words)
        {
            lowest = Math.Min(lowest, Match(name, word).Tier);
            int first = name.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (first >= 0) spans.Add(new(first, word.Length));
        }
        return (index >= 0 ? tier : lowest, spans);
    }

    internal static FileHit Highlight(FileHit hit, string text) =>
        hit with { Highlights = MatchName(hit.Name, text, text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Spans };

    /// <summary>当前目录用来比较的写法（末尾带反斜杠）。整个磁盘或共享的根目录不算，否则等于全盘加分。</summary>
    internal static string? NearPrefix(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)) return null;
        string path = Path.TrimEndingDirectorySeparator(folder);
        return path.Length <= (Path.GetPathRoot(path)?.Length ?? 0) || path.Contains('"') ? null : path + "\\";
    }

    // 当前目录里直接的一项最多超过外面高一档的，子目录里的不跨档。
    static int NearScore(string path, string? near) => near == null || !path.StartsWith(near, StringComparison.OrdinalIgnoreCase)
        ? 0 : path.IndexOf('\\', near.Length) < 0 ? 120 : 80;

    // 合起来最多 100：常打开的能追平高一档的，只打开过一两次的不跨档。
    static int OpenedScore(OpenedFile? file, DateTimeOffset now)
    {
        if (file == null) return 0;
        double days = (now - file.Last).TotalDays;
        return (days <= 1 ? 40 : days <= 7 ? 30 : days <= 30 ? 20 : days <= 90 ? 10 : 0)
            + (file.Count >= 8 ? 60 : file.Count >= 4 ? 40 : file.Count >= 2 ? 20 : 0);
    }

    internal static FileHit[] Rank(IEnumerable<FileHit> hits, string text, string[] ids, string? near = null,
        IReadOnlyDictionary<string, OpenedFile>? opened = null)
    {
        near = NearPrefix(near);
        var selected = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        int queryLength = text.EnumerateRunes().Count();
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return hits.DistinctBy(hit => hit.Path, StringComparer.OrdinalIgnoreCase).Select(hit =>
        {
            var (tier, spans) = MatchName(hit.Name, text, words);
            string directory = Path.GetDirectoryName(hit.Path) ?? "";
            var parts = directory.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            int nearScore = NearScore(hit.Path, near);
            // 人就在杂项目录里时，这个目录本身不再算杂项。
            var below = nearScore == 0 ? parts : directory.Length < near!.Length ? []
                : directory[near.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            double days = hit.Modified.HasValue ? (now - hit.Modified.Value).TotalDays : double.PositiveInfinity;
            double score = tier * 100 - (below.Any(p => p.StartsWith('.') || p.StartsWith('$') || clutter.Contains(p)) ? 150 : 0)
                - 2 * Math.Min(10, parts.Length) - .5 * Math.Clamp(hit.Name.EnumerateRunes().Count() - queryLength, 0, 30)
                + (days <= 1 ? 10 : days <= 7 ? 6 : days <= 30 ? 3 : 0)
                + nearScore + OpenedScore(opened?.GetValueOrDefault(hit.Path), now)
                + (selected.Contains("file:" + hit.Path) ? 1000 : 0);
            return (Hit: hit with { Highlights = spans }, Score: score);
        }).OrderByDescending(row => row.Score).ThenBy(row => row.Hit.Name.Length).Select(row => row.Hit).ToArray();
    }

    internal const int PrefixLimit = 4096;
    internal sealed record Head(FileHit[] Items, int Total);
    internal static async Task<Head> HeadAsync(IEverythingIpc ipc, string text, Func<string,string> filter,
        string[] ids, CancellationToken token, int timeout, bool allowPartial, int? extraDeadlineMs = null,
        Func<Task<EverythingPage>>? sharedPrefix = null, string? near = null,
        IReadOnlyDictionary<string, OpenedFile>? opened = null, Func<FileHit, bool>? acceptOpened = null)
    {
        long start = Environment.TickCount64;
        // 名字排序取候选；在本地恢复包含批次按修改时间降序的同分先后。
        var page = await ipc.QueryAsync(filter(text), 0, 512, 1, token, timeout).WaitAsync(token).ConfigureAwait(false);
        IEnumerable<FileHit> candidates = page.Items.OrderByDescending(hit => hit.Modified);
        if (page.Total > page.Items.Count)
        {
            var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var known = (opened ?? FileHabits.Empty).Values.Select(o => o.Hit).Where(hit => MatchName(hit.Name, text, words).Tier > 0).ToArray();
            // 命中太多时常用文件可能不在取回的这批里。只要前几条的入口直接用本机记录补上，不多查一次。
            if (acceptOpened != null) candidates = candidates.Concat(known.Where(acceptOpened));
            // 启动器给补充查询单独设截止时间，留出本地打分和交付的时间。
            using var supplement = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (extraDeadlineMs is int deadline)
                supplement.CancelAfter((int)Math.Max(0,deadline - (Environment.TickCount64 - start)));
            Task<EverythingPage> Query(string expression, int count) =>
                ipc.QueryAsync(filter(expression), 0, count, 1, supplement.Token, timeout);
            Task<EverythingPage> Extra(string modifier, int count) => Query(modifier + "\"" + text + "\"", count);
            try
            {
                var prefix = await (sharedPrefix?.Invoke() ?? Extra("startwith:", PrefixLimit)).WaitAsync(supplement.Token).ConfigureAwait(false);
                // 保留名字靠前、最近修改和有选择记忆的前缀项，复用宽页中的元数据。
                var contains = candidates;
                var firstPrefixes = prefix.Items.Take(300)
                    .Concat(prefix.Items.OrderByDescending(hit => hit.Modified).Take(300));
                if (ids.Length > 0)
                {
                    var selected = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    firstPrefixes = firstPrefixes.Concat(prefix.Items.Where(hit => selected.Contains("file:" + hit.Path)));
                }
                candidates = contains.Concat(firstPrefixes);
                if (NearPrefix(near) is {} folder)
                {
                    // 全盘命中很多时子目录里往往也多，只取名字以输入开头的，免得被按名字截断。
                    string name = page.Total > 10000 ? "startwith:\"" + text + "\"" : text;
                    var inside = await Query("path:\"" + folder + "\" " + name, 1024).WaitAsync(supplement.Token).ConfigureAwait(false);
                    contains = contains.Concat(inside.Items.Where(hit => NearScore(hit.Path, folder) > 0));
                    candidates = contains.Concat(firstPrefixes);
                }
                if (acceptOpened == null && known.Length > 0)
                {
                    // 要翻页的入口只收 Everything 也给得出的，保证总数和去重都对。
                    var have = candidates.Select(hit => hit.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var missing = Rank(known.Where(hit => !have.Contains(hit.Path)), text, ids, near, opened).Take(10).ToArray();
                    if (missing.Length > 0)
                    {
                        var paths = missing.Select(hit => hit.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var found = await Query("<" + string.Join('|', missing.Select(hit => "wfn:\"" + hit.Name + "\"")) + "> " + text, 512)
                            .WaitAsync(supplement.Token).ConfigureAwait(false);
                        contains = contains.Concat(found.Items.Where(hit => paths.Contains(hit.Path)));
                        candidates = contains.Concat(firstPrefixes);
                    }
                }
                if (prefix.Total > prefix.Items.Count)
                {
                    var exact = await Extra("wfn:", 50).WaitAsync(supplement.Token).ConfigureAwait(false);
                    candidates = contains.Concat(exact.Items).Concat(firstPrefixes);
                }
                else
                {
                    var exact = prefix.Items.Where(hit => hit.Name.Equals(text,StringComparison.OrdinalIgnoreCase)).Take(50);
                    candidates = contains.Concat(exact).Concat(firstPrefixes);
                }
            }
            catch (Exception e) when (allowPartial && e is TimeoutException or OperationCanceledException) { }
        }
        return new(Rank(candidates, text, ids, near, opened), page.Total);
    }
}
