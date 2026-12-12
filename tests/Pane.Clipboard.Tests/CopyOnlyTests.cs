using System.Text;
using Pane.Contracts;
using Pane.Services;
using Pane.Services.Clipboard;
using Pane.Services.Modules;
using Pane.Settings;

static partial class Program
{
    static void CopyOnlyCases()
    {
        // IsolatedClipboard 已创建私有窗口站。新 STA 线程也需要该站自己的默认桌面。
        var station = GetProcessWindowStation();
        Check(CreateDesktopW("Default", 0, 0, 0, 0x10000000, 0) != 0 &&
            Sta.Run(() => GetProcessWindowStation() == station).GetAwaiter().GetResult(), "写入线程使用独立窗口站");
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Copy-");
        var root = Path.Combine(Path.GetTempPath(), "data");
        var settings = new SettingsStore(root, Defaults());
        settings.Update(s => s with { Clipboard = s.Clipboard with { Dedupe = false, MoveToTopAfterPaste = false } });
        var source = new FakeSource();
        var writer = new WindowsClipboardWriter(paste: () => throw new Exception("只复制不应访问粘贴平台"));
        using var history = new ClipboardHistory(settings, source, writer, new WindowsClipboardImages());
        history.Ready.GetAwaiter().GetResult();
        var capture = new WindowsClipboardCapture(settings);
        var bridge = new ClipboardBridge();
        bridge.Attach(history);
        IClipboardHistory launcher = new LauncherClipboardHistory(bridge, settings);

        ClipboardContent CopyAndRead(string id, params uint[] expectedFormats)
        {
            int before = history.Snapshot().Count;
            launcher.CopyAsync(id, default).GetAwaiter().GetResult();
            Check(capture.Open(), "打开测试剪贴板");
            ClipboardContent content;
            try
            {
                Check(expectedFormats.All(NativeClip.IsClipboardFormatAvailable), "写入预期系统格式");
                content = capture.Read(capture.Metadata());
            }
            finally { capture.Close(); }
            Check(content.Own, "写回带 Pane 自身标记");
            source.Emit(content);
            Check(history.Snapshot().Count == before, "关闭合并重复时也不新增记录");
            return content;
        }

        source.Emit(new(Text: "测试文字"));
        var first = history.Snapshot().Single();
        var rich = new RichFormats(Encoding.UTF8.GetBytes("<b>fixture</b>\0"), Encoding.ASCII.GetBytes(@"{\rtf1 fixture}" + "\0"));
        source.Emit(new(Text: "fixture", Formats: rich));
        var second = history.Snapshot()[0];
        int changed = 0;
        bridge.Changed += (_, _) => Interlocked.Increment(ref changed);
        Check(CopyAndRead(first.Id, 13) is { Text: "测试文字", Formats: null }, "纯文字往返");
        Check(history.Snapshot()[0].Id == second.Id && history.Snapshot()[1].CopiedAt == first.CopiedAt && changed == 0,
            "关闭置顶时保持顺序和时间");
        settings.Update(s => s with { Clipboard = s.Clipboard with { MoveToTopAfterPaste = true } });
        int beforeMove = changed;
        CopyAndRead(first.Id, 13);
        Check(history.Snapshot()[0].Id == first.Id && history.Snapshot()[0].CopiedAt > first.CopiedAt && changed == beforeMove + 1,
            "开启置顶时移到最前，桥接层收到一次通知");
        var content = CopyAndRead(second.Id, 13, NativeClip.RegisterClipboardFormatW("HTML Format"), NativeClip.RegisterClipboardFormatW("Rich Text Format"));
        Check(content.Text == "fixture" && content.Formats is {} saved && saved.Html.SequenceEqual(rich.Html) &&
            saved.Rtf.SequenceEqual(rich.Rtf), "富文本、HTML 和 RTF 一起往返");

        var beforeFailure = history.Snapshot().ToArray();
        int beforeChanged = changed;
        Check(capture.Open(), "占用私有剪贴板以模拟写入超时");
        try
        {
            try { launcher.CopyAsync(first.Id, default).GetAwaiter().GetResult(); Check(false, "应报告占用超时"); }
            catch (TimeoutException) { }
        }
        finally { capture.Close(); }
        try { launcher.CopyAsync(first.Id, new CancellationToken(true)).GetAwaiter().GetResult(); Check(false, "应接受取消"); }
        catch (OperationCanceledException) { }
        Check(history.Snapshot().SequenceEqual(beforeFailure) && changed == beforeChanged, "失败或取消不更新时间和顺序");

        byte[] original = Png(780, 23, 3);
        string hash = ClipboardPixels.Hash(original) ?? throw new InvalidDataException();
        source.Emit(new(Png: original));
        uint pngFormat = NativeClip.RegisterClipboardFormatW("PNG");
        var image = CopyAndRead(history.Snapshot()[0].Id, pngFormat, 8, 17);
        Check(ClipboardPixels.Hash(image.Png!) == hash, "完整图片的尺寸和像素一致");
        string[] files = [Path.Combine(root, "第一项.txt"), Path.Combine(root, "第二项.txt")];
        foreach (var path in files) File.WriteAllText(path, "fixture");
        source.Emit(new(Files: files));
        Check(CopyAndRead(history.Snapshot()[0].Id, 15).Files!.SequenceEqual(files), "CF_HDROP 保留所有文件及顺序");

        var now = DateTimeOffset.UtcNow;
        var replica = new ClipReplica("owner", "remote-image", "device", now.ToUnixTimeMilliseconds(), 0, 0, Orig: "original");
        var remote = history.CloudApply(new("", ClipKind.Image, null, null, null, null, null, "", null, now, false)
            { Original = ClipOriginal.Remote }, replica, null)!;
        history.CloudLink.FetchOriginal = (_, _) => Task.FromResult(new CloudResult("quota_exceeded"));
        try { launcher.CopyAsync(remote.Entry.Id, default).GetAwaiter().GetResult(); Check(false, "远端下载失败应报告原因"); }
        catch (IOException ex) { Check(ex.Message == Pane.Localization.Strings.Clipboard_OriginalQuota, "保留下载失败原因"); }
        history.CloudLink.FetchOriginal = (id, _) =>
        {
            Check(id == remote.Entry.Id, "按条目下载原图");
            history.SetDownload(remote, false, original, ClipOriginal.Local);
            return Task.FromResult(new CloudResult());
        };
        Check(ClipboardPixels.Hash(CopyAndRead(remote.Entry.Id, pngFormat).Png!) == hash, "下载后复制远端完整图片");

        var item = new ClipFileItem("AAAAAAAAAAAAAAAAAAAAAA", "BBBBBBBBBBBBBBBBBBBBBA", "file", 1, new string('0', 64));
        string cached = Path.Combine(root, "Received", item.FileId, item.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        File.WriteAllBytes(cached, [7]);
        var ready = item with { State = ClipFileState.Ready, LocalPath = cached, VerifiedBytes = 1 };
        var pending = item with { FileId = "CCCCCCCCCCCCCCCCCCCCCA" };
        var remoteFiles = history.CloudApply(new("", ClipKind.Files, null, null, null, null, null, "", null, now, false)
            { FileItems = [pending, ready] }, replica with { Id = "remote-files" }, null)!.Entry;
        Check(CopyAndRead(remoteFiles.Id, 15).Files!.SequenceEqual([cached]), "远端文件仅复制已收到且缓存有效的项目");
        File.Delete(cached);
        uint previous = capture.Sequence;
        try { launcher.CopyAsync(remoteFiles.Id, default).GetAwaiter().GetResult(); Check(false, "缓存失效应报告错误"); }
        catch (FileNotFoundException) { }
        bridge.Attach(null);
        try { launcher.CopyAsync(first.Id, default).GetAwaiter().GetResult(); Check(false, "桥接层未连接应报告错误"); }
        catch (InvalidOperationException) { }
        Check(capture.Sequence == previous, "无可用文件或服务时保留剪贴板内容");
    }
}
