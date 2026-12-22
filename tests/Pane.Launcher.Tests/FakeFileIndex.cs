using Pane.Contracts;
using Pane.Services.Launcher;

static partial class Program
{
    // 内存里的文件索引：查询语义和原生索引一致，名次用 125 定下的打分公式。原生索引自己的随机比对在 Pane.Native.Tests/FileIndexTests.cpp。
    sealed class FakeFileIndex(IReadOnlyList<FileHit> rows) : IFileIndex
    {
        internal readonly List<(FileIndexQuery Query, int Offset, int Count)> Calls = [];
        internal bool Unavailable, Building;
        internal Func<FileIndexQuery, CancellationToken, Task>? Before;
        internal int Warmed, Rebuilt;
        public FileIndexStatus Status => new(Building ? FileSearchState.Building : Unavailable ? FileSearchState.Unavailable : FileSearchState.Ready, rows.Count);
        public void Warm() => Warmed++;
        public void Rebuild() => Rebuilt++;
        public async Task<FileIndexPage> QueryAsync(FileIndexQuery query, int offset, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (Calls) Calls.Add((query, offset, count));
            if (Before != null) await Before(query, token);
            if (Unavailable) throw new FileSearchUnavailableException("fixture unavailable");
            var words = query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var matched = rows.Where(h => words.All(w => h.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) &&
                (query.Extensions == null || h.Category == FileCategory.Folder || query.Extensions.Contains(Path.GetExtension(h.Name).TrimStart('.'), StringComparer.OrdinalIgnoreCase))).ToArray();
            var counts = Enum.GetValues<FileCategory>().ToDictionary(c => c, c => c == FileCategory.All ? matched.Length : matched.Count(h => h.Category == c));
            var shown = matched.Where(h => (query.Category == FileCategory.All || h.Category == query.Category) && !(query.FilesOnly && h.Category == FileCategory.Folder)).ToArray();
            var ordered = query.Sort == FileSort.Modified ? shown.OrderByDescending(h => h.Modified).ToArray() : Rank(shown, query.Text);
            return new(ordered.Skip(offset).Take(count).ToArray(), shown.Length, counts, Building);
        }

        static readonly HashSet<string> clutter = new(StringComparer.OrdinalIgnoreCase)
            { "AppData", "Temp", "tmp", "node_modules", "__pycache__", "site-packages", "WinSxS", "System Volume Information" };
        internal static FileHit[] Rank(IEnumerable<FileHit> hits, string text)
        {
            var now = DateTimeOffset.UtcNow;
            int length = text.EnumerateRunes().Count();
            var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return hits.Select(hit =>
            {
                var parts = (Path.GetDirectoryName(hit.Path) ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries);
                double days = hit.Modified.HasValue ? (now - hit.Modified.Value).TotalDays : double.PositiveInfinity;
                return (Hit: hit, Score: FileRanking.MatchName(hit.Name, text, words).Tier * 100
                    - (parts.Any(p => p.StartsWith('.') || p.StartsWith('$') || clutter.Contains(p)) ? 150 : 0)
                    - 2 * Math.Min(10, parts.Length) - .5 * Math.Clamp(hit.Name.EnumerateRunes().Count() - length, 0, 30)
                    + (days <= 1 ? 10 : days <= 7 ? 6 : days <= 30 ? 3 : 0));
            }).OrderByDescending(r => r.Score).ThenBy(r => r.Hit.Name.Length).Select(r => r.Hit).ToArray();
        }
    }
    static FileHit FixtureHit(string path) => new(path, Path.GetFileName(path), FileSearch.Category(path, !Path.HasExtension(path)), null, null);
}
