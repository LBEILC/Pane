using System.Text;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Services.Modules;
using Pane.Settings;

static partial class Program
{
    // 拖出（PANE-115，issue 143）：交给目标的内容、失败原因和顺序。只用假来源，不碰系统剪贴板
    static async Task DragOut115Tests()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Drag-");
        string root = Path.Combine(Path.GetTempPath(), "data");
        var settings = new SettingsStore(root, Defaults());
        settings.Update(s => s with { Clipboard = s.Clipboard with { MoveToTopAfterPaste = false } });
        var source = new FakeSource();
        var writer = new FakeWriter();
        using var history = new ClipboardHistory(settings, source, writer, new WindowsClipboardImages());
        await history.Ready;
        var bridge = new ClipboardBridge();
        try { await bridge.DragContentAsync("x", default); Check(false, "未启用时应报告"); }
        catch (InvalidOperationException) { }
        bridge.Attach(history);

        source.Emit(new(Text: "https://example.test/页面"));
        var link = history.Snapshot()[0];
        var content = await bridge.DragContentAsync(link.Id, default);
        Check(content is { Text: "https://example.test/页面", Html: null, Rtf: null, Paths.Count: 0 }, "文字原样交出，没有格式就不给");

        var rich = new RichFormats(Encoding.UTF8.GetBytes("Version:0.9 <b>表格</b>\0"), Encoding.ASCII.GetBytes(@"{\rtf1 fixture}"));
        source.Emit(new(Text: "表格", Formats: rich));
        content = await bridge.DragContentAsync(history.Snapshot()[0].Id, default);
        Check(content.Text == "表格" && content.Html!.SequenceEqual(rich.Html) && content.Rtf!.SequenceEqual(rich.Rtf), "带格式的连同 HTML 和 RTF 交出");

        source.Emit(new(Png: Png(30, 20, 3)));
        var image = history.Snapshot()[0];
        content = await bridge.DragContentAsync(image.Id, default);
        string picture = content.Paths.Single();
        Check(content.Text == null && picture != image.ContentPath && Path.GetExtension(picture) == ".png" &&
            File.ReadAllBytes(picture).SequenceEqual(File.ReadAllBytes(image.ContentPath!)), "图片按完整原图的文件副本交出，不给历史目录里的路径");

        string first = Path.Combine(root, "第一项.txt"), folder = Path.Combine(root, "文件夹"), gone = Path.Combine(root, "已删除.txt");
        File.WriteAllText(first, "fixture");
        Directory.CreateDirectory(folder);
        source.Emit(new(Files: [first, gone, folder]));
        var files = history.Snapshot()[0];
        Check((await bridge.DragContentAsync(files.Id, default)).Paths.SequenceEqual([first, folder]), "只交出还在的文件和文件夹，顺序不变");
        File.Delete(first);
        Directory.Delete(folder);
        try { await bridge.DragContentAsync(files.Id, default); Check(false, "全部不存在应报告"); }
        catch (FileNotFoundException) { }

        var now = DateTimeOffset.UtcNow;
        var remote = history.CloudApply(new("", ClipKind.Image, null, null, null, null, null, "", null, now, false) { Original = ClipOriginal.Remote },
            new ClipReplica("owner", "remote-image", "device", now.ToUnixTimeMilliseconds(), 0, 0, Orig: "original"), null)!;
        history.CloudLink.FetchOriginal = (_, _) => Task.FromResult(new CloudResult("quota_exceeded"));
        try { await bridge.DragContentAsync(remote.Entry.Id, default); Check(false, "原图下不了应报告原因"); }
        catch (IOException e) { Check(e.Message == Pane.Localization.Strings.Clipboard_OriginalQuota, "保留下载失败原因"); }
        int fetched = 0;
        history.CloudLink.FetchOriginal = (_, _) =>
        {
            fetched++;
            history.SetDownload(remote, false, Png(8, 6, 5), ClipOriginal.Local);
            return Task.FromResult(new CloudResult());
        };
        Check(File.Exists((await bridge.DragContentAsync(remote.Entry.Id, default)).Paths.Single()) && fetched == 1, "远端图片先下载原图再交出");

        try { await bridge.DragContentAsync(link.Id, new CancellationToken(true)); Check(false, "应接受取消"); }
        catch (OperationCanceledException) { }
        Check(writer.Entry == null, "取内容不写系统剪贴板");
        var order = history.Snapshot().Select(e => e.Id).ToArray();
        bridge.MarkDropped(link.Id);
        Check(history.Snapshot().Select(e => e.Id).SequenceEqual(order), "关闭「粘贴后移到最前」时放下后不改顺序");
        settings.Update(s => s with { Clipboard = s.Clipboard with { MoveToTopAfterPaste = true } });
        bridge.MarkDropped(link.Id);
        Check(history.Snapshot()[0].Id == link.Id, "开启时放下后移到最前");
    }
}
