using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Clipboard;
using Pane.Services.Modules;
using Pane.Settings;

static partial class Program
{
    static async Task ClipboardTagTests()
    {
        string root = TestResults.NewDirectory("clipboard-tags-");
        var settings = new SettingsStore(Path.Combine(root, "source"), Defaults() with { SyncOptions = new(Enabled: true, Clipboard: true) });
        const string owner = "fixture";
        ClipboardCloudLink.For(settings).Owner = () => owner;
        ClipboardHistory Open(SettingsStore store) => new(store, new FakeSource(), new FakeWriter(), new SwitchImages());

        ClipTag[] expected = [new("旧标签", null), new("Work", 6), new("归档", 1)];
        using (var history = Open(settings))
        {
            await history.Ready;
            history.Capture(new(Text: "测试条目"));
            history.SetTags(history.Snapshot().Single().Id, ["旧标签"]);
            var bridge = new ClipboardBridge();
            bridge.Attach(history);
            IClipboardHistory launcher = new LauncherClipboardHistory(bridge, settings);
            int changed = 0;
            launcher.Changed += (_, _) => changed++;
            Check(((IClipboardHistory)bridge).CreateTag(" Work ", 6) == expected[1] && changed == 1, "桥接新建后返回规范定义并通知一次");
            Check(launcher.CreateTag("归档", 1) == expected[2] && changed == 2, "启动器转发新建和变化通知");

            void CheckState()
            {
                Check(launcher.Tags().SequenceEqual(expected) && history.Snapshot().Single().Tags.SequenceEqual(["旧标签"]) && changed == 2,
                    "成功定义按创建顺序追加，非法操作不改标签、引用或通知数");
            }
            CheckState();
            foreach (var (name, color, error) in new (string, int?, string)[] {
                ("", null, Strings.Settings_Clipboard_TagInvalid), ("  ", null, Strings.Settings_Clipboard_TagInvalid),
                ("无效", 0, Strings.Settings_Clipboard_TagInvalid), ("无效", 7, Strings.Settings_Clipboard_TagInvalid),
                ("Work", null, Strings.Settings_Clipboard_TagRenameFailed), (" wORK ", 3, Strings.Settings_Clipboard_TagRenameFailed) })
            {
                try { launcher.CreateTag(name, color); Check(false, "无效输入应报错"); }
                catch (ArgumentException e) { Check(e.Message == error, "返回对应的本地化错误"); }
                CheckState();
            }
        }

        string archive = Path.Combine(root, "导出.zip");
        using (var reloaded = Open(settings))
        {
            await reloaded.Ready;
            Check(reloaded.Tags().SequenceEqual(expected) && reloaded.Snapshot().Single().Tags.SequenceEqual(["旧标签"]), "重启保留空标签、色点和顺序");
            using var peer = Open(new SettingsStore(Path.Combine(root, "peer"), Defaults()));
            await peer.Ready;
            foreach (var tag in reloaded.CloudSnapshot(owner, "cliptags").Ledger.Tags.Values.OrderByDescending(t => t.Order))
                peer.ApplyTag(tag);
            Check(peer.Tags().SequenceEqual(expected) && peer.Snapshot().Count == 0, "单独同步标签定义可恢复顺序，无需同步条目");
            var export = new DataStorage(settings, () => reloaded, () => {});
            await export.ExportAsync(archive, new(false, false, ClipboardExport.TextOnly), null, default);
        }

        var destination = new SettingsStore(Path.Combine(root, "destination"), Defaults());
        var localTag = new ClipTag("本地", null);
        using (var local = Open(destination))
        {
            await local.Ready;
            Check(local.CreateTag(localTag.Name, null) == localTag, "空历史可新建无色点标签");
        }
        var import = new DataStorage(destination, () => null, () => {});
        await import.StageImportAsync(archive, new(false, false, true, DataImportMode.Merge), null, default);
        DataStorage.ApplyPending(destination.DirectoryPath);
        var outcome = import.LastImport;
        Check(outcome is { Error: null }, "导入成功并生成导入前备份");
        using (var merged = Open(destination))
        {
            await merged.Ready;
            Check(merged.Tags().SequenceEqual([localTag, ..expected]) && merged.Snapshot().Single().Tags.SequenceEqual(["旧标签"]), "合并保留两端独立定义");
        }
        await import.StageImportAsync(outcome!.Backup, new(false, false, true, DataImportMode.Replace), null, default);
        DataStorage.ApplyPending(destination.DirectoryPath);
        using var restored = Open(destination);
        await restored.Ready;
        Check(import.LastImport is { Error: null } && restored.Tags().SequenceEqual([localTag]) && restored.Snapshot().Count == 0, "从导入前备份恢复仅有空标签的历史");
        Console.WriteLine($"PASS clipboard tags assertions={checks}; systemClipboard=0");
    }
}
