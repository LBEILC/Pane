using System.Diagnostics;
using Pane.Contracts;
using Pane.Services;
using Pane.Services.Launcher;

static partial class Program
{
    static async Task DialogSearchTests()
    {
        int before = checks;
        var rows = Enumerable.Range(0,20).Select(i => FixtureHit(@"D:\fixture\Match" + i)).Concat(Enumerable.Range(0,20).Select(i => FixtureHit(@"D:\fixture\Match" + i + ".png"))).Append(FixtureHit(@"D:\fixture\Match.txt")).ToArray();
        var index = new FakeFileIndex(rows);
        var service = new DialogSearchService(index);
        Check((await service.SearchAsync(" ", null, 3, default)).Items.Count == 0 && index.Calls.Count == 0, "空输入不查询");
        var result = await service.SearchAsync(" at ", new(1,0,0,0,0,true,false,false,["png","jpg"],null), 3, default);
        var calls = index.Calls.Select(c => c.Query).ToArray();
        Check(calls.Length == 2 && calls.Any(q => q is { Text: "at", Category: FileCategory.Folder, Extensions: null }) &&
            calls.Any(q => q is { Text: "at", FilesOnly: true } && q.Extensions!.SequenceEqual(["png","jpg"])), "分组查询与扩展名条件");
        Check(result.Total == 40 && result.Items.Count == 11 && result.Items.Take(8).All(x => x.Category == FileCategory.Folder) && result.Items.Skip(8).All(x => x.Category == FileCategory.Image), "组顺序和数量");
        Check(result.Items.All(x => x.Highlights!.SequenceEqual([new TextSpan(1,2)])), "匹配高亮");
        index.Calls.Clear();
        var folders = await service.SearchAsync("at", new(1,0,0,0,0,true,false,false,null,null,true), 3, default);
        Check(folders.Total == 20 && folders.Items.Count == 8 && index.Calls.Count == 1, "选择文件夹时不查文件");
        index.Before = (q, token) => q.FilesOnly ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        var watch = Stopwatch.StartNew();
        var partial = await service.SearchAsync("at", null, 3, default);
        Check(partial.Items.Count == 8 && partial.Total == 8 && watch.ElapsedMilliseconds is >= 850 and < 1600, "一秒后保留已取得的组");
        using var cancel = new CancellationTokenSource(50);
        watch.Restart();
        try { await service.SearchAsync("at", null, 3, cancel.Token); Check(false, "取消"); }
        catch (OperationCanceledException) { Check(watch.ElapsedMilliseconds < 500, "取消及时返回"); }
        index.Before = null;
        index.Unavailable = true;
        try { await service.SearchAsync("at", null, 3, default); Check(false, "不可用"); }
        catch (FileSearchUnavailableException) { Check(true, "索引不可用"); }
        foreach (var (label, name, extensions) in new (string, string?, string[]?)[] {
            ("所有文件 (*.*)", "所有文件", null), ("文档 (*.TXT)", "文档", ["txt"]),
            ("图像 (*.png;*.JPG)", "图像", ["png","jpg"]), ("", null, null), ("自定义", "自定义", null) })
        {
            var parsed = DialogSearchService.ParseType(label);
            Check(parsed.Name == name && (extensions == null ? parsed.Extensions == null : parsed.Extensions!.SequenceEqual(extensions)), "文件类型 " + label);
        }
        Console.WriteLine($"dialog-search assertions={checks-before}");
    }
}
