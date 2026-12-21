using Pane.Contracts;
using Pane.Services.Cloud;
using Pane.Services.Memo;
using Pane.Settings;

internal static partial class Program
{
    /// <summary>
    /// PANE-105（任务 200 5.3、12.3 第 3 条）：
    /// 验证通过 INoteStore.Add / INoteStore.Append 写入备忘录后，自动走现有 notes 同步记录路径，
    /// 同步到另一设备后保留空一行追加结果，并发修改同一条时沿用现有冲突副本规则（不连真实 Pane 云）。
    /// </summary>
    static async Task Memo105SyncTests()
    {
        int before = checks;
        using var isolation = TestTemp.EnvironmentScope.Enter("Pane-105-MemoSync-");
        string root = Path.GetTempPath();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;

        string syncFolder = Directory.CreateDirectory(Path.Combine(root, "sync-folder")).FullName;
        SettingsStore MakeSettings(string name)
        {
            var s = new SettingsStore(Path.Combine(root, name), Defaults());
            s.Load();
            s.Save(s.Current with { Modules = new() { ["cloud"] = false }, SyncOptions = new SyncOptions(Notes: true) });
            return s;
        }
        var settingsA = MakeSettings("dev-a");
        var settingsB = MakeSettings("dev-b");
        var notesA = new NoteStore(() => Pane.Services.Clipboard.StorageLocation.ResolveMemo(settingsA.DirectoryPath, settingsA.Current.Storage).Path, settingsA.StorageSync, File.Delete);
        var notesB = new NoteStore(() => Pane.Services.Clipboard.StorageLocation.ResolveMemo(settingsB.DirectoryPath, settingsB.Current.Storage).Path, settingsB.StorageSync, File.Delete);
        await Task.WhenAll(notesA.Completion, notesB.Completion);

        await using var syncA = new SyncService(settingsA, notesA);
        await using var syncB = new SyncService(settingsB, notesB);

        var target = new SyncTarget(SyncBackendKind.Folder, syncFolder);
        const string pass = "pane-105-test-passphrase";
        Success(await syncA.CreateLibraryAsync(target, null, pass, true, ct), "105 建库");
        await syncA.SyncNowAsync(ct);
        string libId = syncA.Options.LibraryId!;
        Success(await syncB.JoinLibraryAsync(target, null, libId, SyncJoinChoice.Merge, pass, true, ct), "105 设备 B 接入");
        await syncB.SyncNowAsync(ct);

        // 设备 A 通过 Add 与 Append 写入，同步后设备 B 看到完整结果与标签
        var created = notesA.Add("周会纪要\n第一项：完成备忘录接口", ["工作"]);
        await notesA.Completion;
        var appended = notesA.Append(created.Id, "第二项：验证同步路径");
        await notesA.Completion;
        Check(appended != null && appended.Text == "周会纪要\n第一项：完成备忘录接口\n\n第二项：验证同步路径", "105 本地追加成功");

        await syncA.SyncNowAsync(ct);
        await syncB.SyncNowAsync(ct);
        var syncedOnB = notesB.Find(created.Id);
        Check(syncedOnB != null && syncedOnB.Text == appended!.Text && syncedOnB.Tags.SequenceEqual(["工作"]), "105 Add 与 Append 经 notes 类别同步到另一台设备");

        // 冲突规则：暂停同步，两端分别追加，恢复同步后两份都留、副本带来源
        await syncA.ApplyAsync(syncA.Options with { Enabled = false }, ct);
        await syncB.ApplyAsync(syncB.Options with { Enabled = false }, ct);
        notesA.Append(created.Id, "来自设备 A 的追加");
        notesB.Append(created.Id, "来自设备 B 的追加");
        await Task.WhenAll(notesA.Completion, notesB.Completion);

        await syncA.ApplyAsync(syncA.Options with { Enabled = true }, ct);
        await syncA.SyncNowAsync(ct);
        await syncB.ApplyAsync(syncB.Options with { Enabled = true }, ct);
        await syncB.SyncNowAsync(ct);
        await syncA.SyncNowAsync(ct);

        Check(notesB.All.Count == 2 && notesB.All.Any(n => n.Text.Contains("来自设备 A 的追加")) && notesB.All.Any(n => n.Text.Contains("来自设备 B 的追加"))
            && notesB.All.Any(n => n.From != null), "105 并发 Append 沿用冲突副本规则（两份都留且标明来源）");

        Console.WriteLine($"PASS memo 105 sync assertions={checks - before}");
    }
}
