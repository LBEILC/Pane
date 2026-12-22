using Pane.Contracts;
namespace Pane.Services.Launcher;

// 名次由文件索引排（src/Pane.Native/FileIndexSegment.h 的 Band 和 staticRank）；这里是高亮和「选过的排最前」。
internal static class FileRanking
{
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

    internal static (int Tier, IReadOnlyList<TextSpan>? Spans) MatchName(string name, string text, string[] words)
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

    internal static FileHit Hit(FileSystemInfo entry) => new(entry.FullName, entry.Name, FileSearch.Category(entry.Name, entry is DirectoryInfo),
        entry is FileInfo file ? file.Length : null, entry.LastWriteTimeUtc);

    /// <summary>搜索记忆里这个输入选过、现在还在、也符合筛选条件的文件。</summary>
    internal static FileHit[] Pinned(FileIndexQuery query, string[] ids)
    {
        var words = query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rows = new List<(FileHit Hit, int Tier)>();
        foreach (string id in ids)
        {
            try
            {
                string path = id["file:".Length..];
                // 网络路径和可移动磁盘可能要等很久，不探测
                if (Path.GetPathRoot(path) is not { Length: 3 } root || new DriveInfo(root).DriveType != DriveType.Fixed) continue;
                FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                if (!entry.Exists) continue;
                var hit = Hit(entry);
                bool folder = hit.Category == FileCategory.Folder;
                if (query.Category != FileCategory.All && query.Category != hit.Category || query.FilesOnly && folder) continue;
                if (query.Extensions != null && !folder && !query.Extensions.Contains(Path.GetExtension(hit.Name).TrimStart('.'), StringComparer.OrdinalIgnoreCase)) continue;
                int tier = MatchName(hit.Name, query.Text, words).Tier;
                if (tier > 0) rows.Add((hit, tier));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return rows.OrderByDescending(r => r.Tier).Select(r => r.Hit).DistinctBy(h => h.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
