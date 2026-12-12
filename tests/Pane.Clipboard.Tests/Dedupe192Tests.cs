using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

static partial class Program
{
    sealed class CopyClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static async Task Dedupe192Tests()
    {
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-Dedupe192-");
        string root = Path.Combine(Path.GetTempPath(), "data");
        var store = new SettingsStore(root, Defaults());
        var source = new FakeSource();
        var clock = new CopyClock();
        string richId;
        using (var history = new ClipboardHistory(store, source, new FakeWriter(), new WindowsClipboardImages()))
        {
            await history.Ready;
            history.CloudLink.Time = clock;
            void Copy(ClipboardContent content)
            {
                clock.Now = clock.Now.AddMinutes(1);
                source.Emit(content);
            }
            void Mode(bool enabled, ClipDedupeScope scope) =>
                store.Update(s => s with { Clipboard = s.Clipboard with { Dedupe = enabled, DedupeScope = scope } });

            Copy(new(Text: "A"));
            Copy(new(Text: "B"));
            Copy(new(Text: "A"));
            var list = history.Snapshot();
            Check(list.Select(e => e.Text).SequenceEqual(["A", "B", "A"]), "连续模式保留间隔重复");
            string newest = list[0].Id;
            Mode(true, ClipDedupeScope.History);
            Copy(new(Text: "B"));
            Copy(new(Text: "A"));
            Check(history.Snapshot()[0].Id == newest && history.Snapshot()[0].CopiedAt == clock.Now &&
                history.Snapshot().Count == 3, "已有重复时只复用最近的一条");
            history.ClearUnpinned();

            Copy(new(Text: "A", Formats: new([1], [2])));
            richId = history.Snapshot()[0].Id;
            Copy(new(Text: "B"));
            Copy(new(Text: "A", Formats: new([3], [4])));
            var moved = history.Snapshot()[0];
            Check(history.Snapshot().Count == 2 && moved.Id == richId && moved.CopiedAt == clock.Now,
                "间隔重复移至普通区首位");
            var formats = history.Formats(history.Lookup(richId)!)!;
            Check(formats.Html.SequenceEqual(new byte[] { 3 }) && formats.Rtf.SequenceEqual(new byte[] { 4 }), "格式随最新复制更新");
            history.SetPinned(richId, true);
            history.SetTags(richId, ["样本"]);
            Copy(new(Text: "另一项"));
            history.SetPinned(history.Snapshot().Single(e => e.Text == "另一项").Id, true);
            Copy(new(Text: "A"));
            moved = history.Snapshot()[0];
            Check(moved.Id == richId && moved.Pinned && moved.Tags.SequenceEqual(["样本"]) && moved.CopiedAt == clock.Now &&
                !moved.Rich && history.Lookup(richId)!.FormatId == null, "纯文本替换富文本，保留标签并移至固定区首位");

            foreach (var scope in Enum.GetValues<ClipDedupeScope>())
            {
                Mode(false, scope);
                int count = history.Snapshot().Count;
                Copy(new(Text: "关闭")); Copy(new(Text: "关闭"));
                Check(history.Snapshot().Count == count + 2, "关闭时总是新增");
            }
            Mode(true, ClipDedupeScope.History);
            var png = Png(20, 12, 3);
            Copy(new(Png: png));
            var image = history.Snapshot().Single(e => e.Kind == ClipKind.Image);
            Copy(new(Text: "间隔"));
            Copy(new(Png: png, Screenshot: true, Source: "截图"));
            var reused = history.Snapshot().Single(e => e.Kind == ClipKind.Image);
            Check(reused.Id == image.Id && reused.ContentPath == image.ContentPath && reused.Source == "截图" &&
                reused.CopiedAt == clock.Now, "相同图片沿用原图并更新截图来源");

            string[] paths = [Path.Combine(root,"a.txt"), Path.Combine(root,"b.txt")];
            Copy(new(Files: paths));
            string filesId = history.Snapshot().Single(e => e.Kind == ClipKind.Files).Id;
            Copy(new(Files: [paths[1], paths[0]]));
            Copy(new(Files: paths));
            Check(history.Snapshot().Count(e => e.Kind == ClipKind.Files) == 2 &&
                history.Lookup(filesId)!.Entry.CopiedAt == clock.Now, "文件按完整路径与顺序比较");

            store.Update(s => s with { SyncOptions = s.SyncOptions with { Enabled = true, Clipboard = true, ClipScope = ClipSyncScope.TextAndImages } });
            history.CloudLink.Owner = () => "owner";
            history.CloudLink.FilesEnabled = () => true;
            var otherPng = Png(12, 8, 2);
            string hash = ClipboardPixels.Hash(otherPng)!;
            var remote = history.CloudApply(new("", ClipKind.Image, null, null, null, 12, 8, "远端", null, clock.Now, true)
                { Original = ClipOriginal.Remote, Tags = ["图片"] },
                new("owner", "image", "device", 1, 2, 3, ReceivedAt: clock.Now), null, hash, true)!;
            int wakes = 0;
            history.CloudLink.Wake = () => Interlocked.Increment(ref wakes);
            Copy(new(Png: otherPng));
            var echo = history.Lookup(remote.Entry.Id)!;
            Check(echo.Entry.Original == ClipOriginal.Local && File.Exists(echo.Entry.ContentPath) && File.Exists(echo.Entry.Thumbnail?.Path) &&
                echo.Entry.CopiedAt == clock.Now && echo.Replica == remote.Replica && wakes == 0, "回声补齐原图且不唤醒同步");
            history.SetDownload(remote, false, null, ClipOriginal.Expired);
            Check(history.Lookup(remote.Entry.Id)!.Entry.ContentPath == echo.Entry.ContentPath, "迟到的下载失败保留原图");
            clock.Now = clock.Now.AddMinutes(11);
            Copy(new(Png: otherPng));
            var edit = history.Lookup(remote.Entry.Id)!;
            Check(edit.Replica is { Id: "image", Origin: "device", Edit: > 1 } && edit.Replica.CopiedAt == clock.Now &&
                edit.Entry.Pinned && edit.Entry.Tags.SequenceEqual(["图片"]) && edit.SyncHash == hash && wakes > 0,
                "窗口外同步复制时间并保留原记录属性");

            var thirdPng = Png(9, 8, 4);
            var oldImage = history.CloudApply(remote.Entry with { ContentPath = null, Thumbnail = null, CopiedAt = clock.Now.AddDays(-1) },
                new("owner", "old-image", "device", 7, 0, 0), null, ClipboardPixels.Hash(thirdPng))!;
            Copy(new(Png: thirdPng));
            var restored = history.Lookup(oldImage.Entry.Id)!;
            Check(restored.Entry.Original == ClipOriginal.Local && File.Exists(restored.Entry.ContentPath) &&
                restored.Replica!.CopiedAt == clock.Now, "远端图片首次在本机重复制可直接粘贴");

            Copy(new(Text: "远端文字样本"));
            var localText = history.Lookup(history.Snapshot().Single(e => e.Text == "远端文字样本").Id)!;
            history.Delete(localText.Entry.Id);
            var remoteText = history.CloudApply(localText.Entry, new("owner", "text", "device", 1, 0, 0), null, localText.SyncHash)!;
            Copy(new(Text: "远端文字样本", Formats: new([9], [])));
            var shared = history.Lookup(remoteText.Entry.Id)!;
            Check(history.Snapshot().Count(e => e.Text == localText.Entry.Text) == 1 && shared.Entry.Rich &&
                shared.Replica!.CopiedAt == clock.Now, "远端文字更新原记录和富文本");
            history.CloudLink.Owner = () => "other";
            Copy(new(Text: "远端文字样本"));
            Check(history.Snapshot().Count(e => e.Text == localText.Entry.Text) == 2 &&
                history.Lookup(shared.Entry.Id)!.Replica == shared.Replica, "不同账号独立捕获");
            history.CloudLink.Owner = () => "owner";
            Copy(new(Text: "远端文字样本"));
            var item = new ClipFileItem("AAAAAAAAAAAAAAAAAAAAAA", "BBBBBBBBBBBBBBBBBBBBBA", "cached.txt", 1, new string('0', 64));
            string path = Path.Combine(root, "Received", item.FileId, item.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [7]);
            var ready = item with { State = ClipFileState.Ready, LocalPath = path, VerifiedBytes = 1 };
            var pending = item with { FileId = "CCCCCCCCCCCCCCCCCCCCCA", Name = "pending.txt" };
            var group = history.CloudApply(new("", ClipKind.Files, null, [path], null, null, null, "远端", null, clock.Now, false)
                { FileItems = [ready, pending] }, new("owner", "files", "device", 1, 0, 0), null, "manifest")!;
            Copy(new(Files: [path]));
            Check(history.Lookup(group.Entry.Id)!.Entry.FileItems!.SequenceEqual([ready, pending]) &&
                history.Lookup(group.Entry.Id)!.SyncHash == "manifest" && File.Exists(path) &&
                history.Snapshot().Any(e => e.Id != group.Entry.Id && e.Files?.SequenceEqual([path]) == true),
                "复制部分缓存路径保留完整清单及缓存");
        }
        var disk = new ClipboardStorage().LoadIndex(Path.Combine(root, "clipboard", "history.json"));
        Check(disk.Entries.Single(c => c.Entry.Id == richId).Entry.Tags.SequenceEqual(["样本"]) &&
            !Directory.EnumerateFiles(Path.Combine(root, "clipboard"), "*.rich").Any(), "落盘保留标签且旧格式文件已回收");
    }
}
