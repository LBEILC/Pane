using Pane.Contracts;
using Pane.Services;
using Pane.Services.Launcher;

static partial class Program
{
    // 记下查询文字的假 Everything：支持排序用到的 path:、wfn: 和「或」。
    sealed class HabitIpc(FileHit[] rows) : IEverythingIpc
    {
        internal readonly List<string> Calls = [];
        static bool Term(FileHit hit, string term)
        {
            if (term.StartsWith('<')) return term[1..^1].Split('|').Any(t => Term(hit, t));
            string value = term[(term.IndexOf(':') + 1)..].Trim('"');
            return term.StartsWith("path:") ? hit.Path.Contains(value, StringComparison.OrdinalIgnoreCase)
                : term.StartsWith("wfn:") ? hit.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
                : term.StartsWith("startwith:") ? hit.Name.StartsWith(value, StringComparison.OrdinalIgnoreCase)
                : hit.Name.Contains(value, StringComparison.OrdinalIgnoreCase);
        }
        static IEnumerable<string> Terms(string query)
        {
            int start = 0, level = 0; bool quoted = false;
            for (int i = 0; i <= query.Length; i++)
            {
                if (i < query.Length && query[i] == '"') quoted = !quoted;
                if (i < query.Length && !quoted) level += query[i] == '<' ? 1 : query[i] == '>' ? -1 : 0;
                if (i < query.Length && (quoted || level > 0 || query[i] != ' ')) continue;
                if (i > start) yield return query[start..i];
                start = i + 1;
            }
        }
        public Task<EverythingPage> QueryAsync(string query, int offset, int count, int sort, CancellationToken token, int timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            lock (Calls) Calls.Add(query);
            var terms = Terms(query).ToArray();
            var found = rows.Where(hit => terms.All(t => Term(hit, t)));
            found = sort == 14 ? found.OrderByDescending(h => h.Modified) : found.OrderBy(h => h.Name, StringComparer.Ordinal);
            var all = found.ToArray();
            return Task.FromResult(new EverythingPage(all.Skip(offset).Take(count).ToArray(), all.Length));
        }
    }

    static async Task FileHabits126Tests()
    {
        int before = checks;
        static FileHit Hit(string path) => new(path, Path.GetFileName(path), FileSearch.Category(path, !Path.HasExtension(path)), null, null);
        static string[] Paths(IEnumerable<FileHit> hits) => hits.Select(h => h.Path).ToArray();
        var now = DateTimeOffset.UtcNow;
        static Dictionary<string, OpenedFile> Opened(params (string Path, int Count, DateTimeOffset Last)[] items) =>
            items.ToDictionary(i => i.Path, i => new OpenedFile(Hit(i.Path), i.Count, i.Last), StringComparer.OrdinalIgnoreCase);

        // 当前目录：直接的一项可超过外面高一档的，子目录里的排在外面同档前、完全同名后。
        string near = @"D:\项目\甲";
        string[] rows = [near + @"\报价单.docx", near + @"\旧\报价单.docx", @"D:\报价", @"D:\报价单.docx", near + @"\新报价.docx", @"D:\项目\甲乙\报价单.docx"];
        Check(Paths(FileRanking.Rank(rows.Reverse().Select(Hit), "报价", [], near)).SequenceEqual(
            [rows[0], rows[2], rows[1], rows[3], rows[5], rows[4]]), "当前目录直接项、子目录和同名前缀目录");
        Check(Paths(FileRanking.Rank(rows.Select(Hit), "报价", [], near + "\\")).SequenceEqual(Paths(FileRanking.Rank(rows.Select(Hit), "报价", [], near.ToUpperInvariant()))),
            "末尾反斜杠和大小写不影响");
        foreach (string? none in new[] { null, "", @"D:\", "此电脑", @"\\服务器\共享" })
            Check(FileRanking.NearPrefix(none) == null && Paths(FileRanking.Rank(rows.Select(Hit), "报价", [], none))[0] == @"D:\报价", "没有当前目录 " + none);
        string cache = @"C:\Users\你\AppData\Local\工具";
        Check(Paths(FileRanking.Rank(new[] { @"D:\日志", cache + @"\日志-1", cache + @"\Temp\日志-1" }.Select(Hit), "日志", [], cache)).SequenceEqual(
            [cache + @"\日志-1", @"D:\日志", cache + @"\Temp\日志-1"]), "人在杂项目录里时只看下面的杂项");

        // 常打开：次数和最近一次都算，最多追平高一档；同一关键词选过的仍然最前。
        string[] usual = [@"D:\周报模板.docx", @"D:\资料\本周报告.docx", @"D:\周报旧.docx"];
        var habits = Opened((usual[1], 9, now), (usual[2], 0, now.AddDays(-3)));
        Check(Paths(FileRanking.Rank(usual.Select(Hit), "周报", [])).SequenceEqual([usual[2], usual[0], usual[1]]), "没有记录时按原规则");
        Check(Paths(FileRanking.Rank(usual.Select(Hit), "周报", [], null, habits)).SequenceEqual([usual[2], usual[0], usual[1]]), "名字中间命中的不越过两档");
        string[] step = [@"D:\周报模板.docx", @"D:\资料\我的-周报.docx"];
        Check(Paths(FileRanking.Rank(step.Select(Hit), "周报", [], null, Opened((step[1], 9, now), (step[0], 0, now.AddDays(-200)))))[0] == step[0]
            && Paths(FileRanking.Rank(step.Select(Hit), "周报", ["file:" + step[1]], null, habits))[0] == step[1], "不跨过高一档，选过的最前");
        string[] same = [@"D:\a\方案1.docx", @"D:\a\方案2.docx", @"D:\a\方案3.docx", @"D:\a\方案4.docx"];
        Check(Paths(FileRanking.Rank(same.Select(Hit), "方案", [], null,
            Opened((same[3], 5, now.AddDays(-2)), (same[2], 1, now), (same[1], 0, now.AddDays(-40))))).SequenceEqual([same[3], same[2], same[1], same[0]]), "次数多的、刚打开的、很久前打开的依次靠前");

        // 命中太多、候选被截断：当前目录里的和常打开的要补进来，分页仍不重不漏。
        string wanted = @"D:\zz\客户\proj 终稿.txt", often = @"D:\y\zzproj 常用.txt", outside = @"E:\没有索引\zzproj 外部.txt";
        var many = Enumerable.Range(0, 6000).Select(i => Hit($@"D:\x\{(i < 1000 ? "a" : "")}proj{i:0000}.txt") with { Modified = DateTimeOffset.UnixEpoch.AddMinutes(i) })
            .Append(Hit(wanted)).Append(Hit(often)).ToArray();
        string root = TestResults.NewDirectory("126-");
        string recentDirectory = Path.Combine(root, "recent");
        Directory.CreateDirectory(recentDirectory);
        void Link(string name, DateTime opened) { string file = Path.Combine(recentDirectory, name + ".lnk"); File.WriteAllText(file, ""); File.SetLastWriteTimeUtc(file, opened); }
        Link("often", DateTime.UtcNow.AddHours(-2)); Link("outside", DateTime.UtcNow.AddHours(-3));
        // 假快捷方式指向网络路径：最近文件不探测它们，照常列出。
        string shareOften = @"\\pane-test\y\zzproj 常用.txt", shareOutside = @"\\pane-test\没有索引\zzproj 外部.txt";
        many[^1] = Hit(shareOften);
        bool learn = true;
        using var memory = new SearchMemory(root);
        var recent = new RecentFiles(() => recentDirectory, path => new(Path.GetFileNameWithoutExtension(path) == "often" ? shareOften : shareOutside, false));
        var usage = new FileHabits(() => memory, recent, () => learn);
        Check(usage.Current.Count == 0, "第一次读在后台，不拖住搜索");
        await usage.Loading;
        Check(usage.Current.Count == 2 && usage.Current[shareOften].Count == 0, "读到最近使用");

        var ipc = new HabitIpc(many);
        var window = new FileSearch(ipc, new FakeExecutor(), habits: () => usage);
        FileQuery query = new("proj", FileCategory.All, FileSort.Relevance, Near: @"D:\zz\客户");
        var paths = new List<string>();
        for (int offset = 0; offset < many.Length; offset += 50)
        {
            var page = await window.SearchAsync(query, offset, 50, default);
            Check(page.Total == many.Length, "总数不变");
            paths.AddRange(Paths(page.Items));
        }
        Check(paths[0] == wanted && paths.Count == many.Length && paths.ToHashSet().SetEquals(many.Select(h => h.Path)), "当前目录的排第一，翻完不重不漏");
        Check(paths.IndexOf(shareOften) < 5000 && !paths.Contains(shareOutside), "Everything 给不出的不进文件窗口");
        Check(ipc.Calls.Count(c => c.StartsWith("path:")) == 1, "翻页时不重复补查");
        var elsewhere = await window.SearchAsync(query with { Near = null }, 0, 50, default);
        Check(elsewhere.Items[0].Path != wanted, "换了当前目录会重排");

        var launcher = new EverythingSearch(ipc, habits: () => usage, near: () => Task.FromResult<string?>(@"D:\zz\客户"));
        Check((await launcher.SearchAsync("proj", 8, default))[0].Id == "file:" + wanted, "启动器用呼出前的目录");
        var never = new TaskCompletionSource<string?>();
        launcher = new EverythingSearch(ipc, near: () => never.Task);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Check((await launcher.SearchAsync("proj", 8, default)).Count == 8 && clock.ElapsedMilliseconds < 400, "目录读不出来时照常给结果");
        launcher = new EverythingSearch(ipc, near: () => Task.FromException<string?>(new InvalidOperationException()));
        Check((await launcher.SearchAsync("proj", 8, default)).Count == 8, "目录读取出错时照常给结果");

        FileDialogInfo info = new(7, 0, 0, 0, 0, true, false, false, null, null);
        var dialog = new DialogSearchService(ipc, habits: () => usage, readFolder: handle => handle == 7 ? @"D:\zz\客户" : null);
        Check((await dialog.SearchAsync("proj", info, 8, default)).Items.First(h => h.Category != FileCategory.Folder).Path == wanted, "对话框用自己停在的文件夹");
        Check((await dialog.SearchAsync("proj", info with { Dialog = 8 }, 8, default)).Items.All(h => h.Path != wanted), "读不到时按原规则");
        var pictures = await dialog.SearchAsync("proj", info with { Dialog = 8, Extensions = ["png"] }, 8, default);
        Check(pictures.Items.All(h => h.Path != shareOften), "补进来的也按对话框的文件类型筛");

        // Pane 里选过的：不分关键词累计；记录变了就重读，关掉「记住选择」立即不用。
        string picked = Path.Combine(root, "选过.txt"), gone = Path.Combine(root, "删了.txt");
        File.WriteAllText(picked, "fixture");
        memory.RecordFile("甲", picked); memory.RecordFile("乙", picked); memory.RecordFile("乙", gone);
        _ = usage.Current; await usage.Loading;
        Check(usage.Current.TryGetValue(picked, out var use) && use.Count == 2 && !usage.Current.ContainsKey(gone), "累计次数，删掉的不要");
        memory.Clear();
        _ = usage.Current; await usage.Loading;
        Check(!usage.Current.ContainsKey(picked), "清空后不再用");
        learn = false;
        Check(usage.Current.Count == 0, "关掉记住选择后不用");
        learn = true;
        _ = usage.Current; await usage.Loading;
        Check(usage.Current.Count == 2, "重新打开后恢复");
        Console.WriteLine($"126 assertions={checks - before}");
    }
}
