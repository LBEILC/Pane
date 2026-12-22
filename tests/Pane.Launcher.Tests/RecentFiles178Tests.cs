using System.Diagnostics;
using Pane.Contracts;
using Pane.Services.Launcher;
using Pane.Settings;

static partial class Program
{
    static async Task RecentFiles178Tests()
    {
        var root = Directory.CreateDirectory(TestResults.NewDirectory("recent-"));
        string links = root.CreateSubdirectory("links").FullName;
        string many = root.CreateSubdirectory("many").FullName;
        string targets = root.CreateSubdirectory("targets").FullName;
        string first = Path.Combine(targets, "first.txt");
        string second = Path.Combine(targets, "second.pdf");
        File.WriteAllText(first, "123");
        File.WriteAllText(second, "");
        Directory.CreateDirectory(Path.Combine(targets, "folder"));
        // 由系统写标准 .lnk；测试只向自建目录传路径。
        var writer = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        writer.Environment["PANE_LINK_FIXTURE"] = root.FullName;
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", """
            $ErrorActionPreference = 'Stop'
            $root = $env:PANE_LINK_FIXTURE
            $shell = New-Object -ComObject WScript.Shell
            function Link($name, $target) {
                $link = $shell.CreateShortcut((Join-Path $root $name))
                $link.TargetPath = $target
                $link.Save()
            }
            foreach ($name in 'first.txt','second.pdf','missing.txt','folder') {
                Link ('links\' + $name + '.lnk') (Join-Path $root ('targets\' + $name))
            }
            Link 'links\old.lnk' (Join-Path $root 'targets\first.txt')
            Link 'links\virtual.lnk' '::{645FF040-5081-101B-9F08-00AA002F954E}'
            for ($i = 0; $i -lt 240; $i++) {
                $target = Join-Path $root ('targets\' + $i + '.txt')
                [IO.File]::WriteAllText($target, '')
                Link ('many\' + $i + '.lnk') $target
            }
            """ }) writer.ArgumentList.Add(arg);
        using (var process = Process.Start(writer)!)
        {
            await process.WaitForExitAsync();
            Check(process.ExitCode == 0, "建立快捷方式夹具");
        }
        DateTime opened = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string[] order = ["old", "folder", "second.pdf", "first.txt", "virtual", "missing.txt"];
        for (int i = 0; i < order.Length; i++)
            File.SetLastWriteTimeUtc(Path.Combine(links, order[i] + ".lnk"), opened.AddMinutes(i));
        FileSearch Search(RecentFiles recent) => new(new FakeFileIndex([]), new FakeExecutor(), recentFiles: recent);
        var files = Search(new(() => links));
        var all = await files.RecentAsync(FileCategory.All, 100, default);
        Check(all.Items.Select(h => h.Name).SequenceEqual(["first.txt", "second.pdf", "folder"]), "排序、去重、排除失效和虚拟目标");
        Check(all.Items[0].Opened == opened.AddMinutes(3) && all.Items[0].Modified == File.GetLastWriteTimeUtc(first)
            && all.Items[0].Size == 3 && all.Items.All(h => h.Highlights == null) && all.Items[2].Size == null, "时间和元数据");
        var pdf = await files.RecentAsync(FileCategory.Pdf, 100, default);
        Check(pdf.Items.Single().Path == second && pdf.Total == 1 && pdf.Counts![FileCategory.All] == 3 &&
            pdf.Counts[FileCategory.Text] == 1 && pdf.Counts[FileCategory.Folder] == 1 && pdf.Counts[FileCategory.Image] == 0, "分类数量先于筛选");
        Check((await files.RecentAsync(FileCategory.All, 2, default)).Total == 2, "截取后的 Total");
        File.Delete(second);
        Check((await files.RecentAsync(FileCategory.Pdf, 100, default)).Total == 0, "缓存命中仍检查固定盘目标");
        File.Copy(Path.Combine(links, "folder.lnk"), Path.Combine(links, "first.txt.lnk"), true);
        File.SetLastWriteTimeUtc(Path.Combine(links, "first.txt.lnk"), opened.AddHours(1));
        Check((await files.RecentAsync(FileCategory.All, 100, default)).Items[0].Category == FileCategory.Folder, "写入时间变化重新解析目标");

        var perf = Search(new(() => many));
        var timer = Stopwatch.StartNew();
        var cold = await perf.RecentAsync(FileCategory.All, 100, default);
        double coldMs = timer.Elapsed.TotalMilliseconds;
        var complete = cold;
        for (int i = 0; complete.Counts![FileCategory.All] != 240 && i < 20; i++)
            complete = await perf.RecentAsync(FileCategory.All, 100, default);
        Check(complete.Counts![FileCategory.All] == 240, "后续请求补齐 240 个链接");
        timer.Restart();
        var hot = await perf.RecentAsync(FileCategory.All, 100, default);
        Console.WriteLine($"recent links=240 coldMs={coldMs:F2} coldCount={cold.Counts![FileCategory.All]} hotMs={timer.Elapsed.TotalMilliseconds:F2} hotCount={hot.Counts![FileCategory.All]}");

        int calls = 0;
        using var resume = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var slow = Search(new(() => links, _ =>
        {
            if (Interlocked.Increment(ref calls) == 2) { entered.Set(); resume.Wait(TimeSpan.FromSeconds(3)); }
            return new(first, false);
        }));
        try
        {
            timer.Restart();
            var partial = await slow.RecentAsync(FileCategory.All, 100, default);
            Check(partial.Total == 1 && entered.IsSet && timer.ElapsedMilliseconds < 1000, "超时返回已读部分");
            using var cancel = new CancellationTokenSource(20);
            try { await slow.RecentAsync(FileCategory.All, 100, cancel.Token); throw new Exception("取消未生效"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { checks++; }
        }
        finally { resume.Set(); }
        await slow.RecentAsync(FileCategory.All, 100, default);
        await RecentHome178(perf);
    }

    static async Task RecentHome178(FileSearch files)
    {
        var store = new SettingsStore(TestResults.NewDirectory(), Defaults());
        var executor = new FakeExecutor();
        using var search = new LauncherSearch(store, new FixtureIndex(new FakeCatalog()), new FakeFiles(), executor);
        await search.Indexing;
        store.Save(store.Current with { Launcher = store.Current.Launcher with { PinnedApps = ["app:1"] } });
        int reads = 0;
        using var release = new ManualResetEventSlim();
        search.RecentFileProvider = () => { Interlocked.Increment(ref reads); release.Wait(TimeSpan.FromSeconds(1)); return files; };
        var timer = Stopwatch.StartNew();
        var off = await search.SearchAsync("", default);
        double offMs = timer.Elapsed.TotalMilliseconds;
        Check(off.Items.All(i => i.Group != LauncherGroups.RecentFiles) && reads == 0, "首页开关关闭不取最近文件");
        store.Save(store.Current with { Launcher = store.Current.Launcher with { HomeRecentFiles = true } });
        double partialMs = 0;
        timer.Restart();
        var on = await search.SearchAsync("", tiles =>
        {
            partialMs = timer.Elapsed.TotalMilliseconds;
            Check(tiles.Items.Any(i => i.Group == LauncherGroups.Pinned) && tiles.Items.All(i => i.Group != LauncherGroups.RecentFiles), "首页图块先返回");
            release.Set();
        }, default);
        Console.WriteLine($"home offMs={offMs:F2} onTilesMs={partialMs:F2} onCompleteMs={timer.Elapsed.TotalMilliseconds:F2}");
        var rows = on.Items.Where(i => i.Group == LauncherGroups.RecentFiles).ToArray();
        Check(release.IsSet && reads == 1 && on.FileTotal == 100 && rows.Length == store.Current.Launcher.FileRows &&
            rows.All(i => i.Subtitle != null && i.Id == "file:" + Path.Combine(i.Subtitle, i.Title) && i.Kind == LauncherItemKind.File && i.Icon.Glyph == "doc"), "首页行与总数");
        store.Save(store.Current with { Launcher = store.Current.Launcher with { HomeRecentFiles = false } });
        foreach (string query in new[] { "最近文件", "zjwj", "recent", "最近" })
        {
            var item = (await search.SearchAsync(query, default)).Items.Single(i => i.Id == "recent-files");
            Check(item.Kind == LauncherItemKind.Command && item.Group == LauncherGroups.Commands && item.Icon.Glyph == "history", "最近文件命令匹配");
            await search.ExecuteAsync(item, default);
            Check(executor.Calls.Count == 0 && search.SearchMemory.Ranked(query).Contains(item.Id), "命令只记录选择");
        }
    }
}
