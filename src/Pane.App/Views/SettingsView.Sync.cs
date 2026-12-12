// 设置窗口：数据 →「同步」组（设计负责人，2026-11-24；2026-12-07 186 加网盘文件夹 / WebDAV）。照原型 prototype/settings.html#data，
// 规则见 docs/cloud.md「同步什么」「剪贴板同步」、docs/specs/186-网盘与WebDAV同步.md，接口 Contracts/Cloud.cs（ISyncService、SyncOptions）、Contracts/Sync.cs。
// 排在数据分区最前面。服务支持多个后端时第一行是「同步方式」（Pane 云 / 网盘文件夹 / WebDAV），只支持 Pane 云时和一期完全一样。
// Pane 云：总开关 + 状态（上次同步 / 正在同步 / 失败重试 / 暂停原因）+「立即同步」；换账号要合并时多一行三个选择；
//   打开后：设置、使用记录、备忘录、剪贴板各自开关；剪贴板开着时再给图片与文件传输（187：开着时多局域网直传状态、云中转、
//   自动接收局域网小文件、接收文件缓存）、不同步的程序、写进本机剪贴板、其他电脑条目的显示方式。
// 网盘文件夹 / WebDAV（SettingsView.SyncFree.cs）：没接入时是位置表单 → 检测 →（条件写不可靠先确认）→ 新建同步库或接入已有库（拉取合并 / 覆盖远端 / 取消）；
//   接入后：总开关 + 状态、位置、三类开关（没有剪贴板）、主口令（修改、在本机记住）、移除同步位置。
using Microsoft.UI.Xaml;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Localization;
using Pane.Views.Clipboard;
using Pane.Views.Controls;

namespace Pane.Views;

public sealed partial class SettingsView
{
    /// <summary>
    /// 免费后端的同步服务（186 阶段 B 由工程在启动时设，不随「Pane 云」能力创建）。
    /// 已登录 Pane 云时用 app.Sync；阶段 B 要么让两者是同一个实例，要么让 app.Sync 本身支持三种后端（Backends）。
    /// 都没有时：演示模式用 SyncSample，正式运行和一期一样只显示 Pane 云。
    /// </summary>
    internal static ISyncService? FreeSync { get; set; }

    ISyncService? syncHooked;
    bool syncBusy;
    SyncBackendKind? syncPick;   // 「同步方式」分段当前选的（还没切过去时只是在看那一种的表单）

    void RenderSync()
    {
        bool cloudOn = app.Modules.IsActive(ModuleIds.Cloud);
        var account = cloudOn ? Account : null;
        bool signedIn = account?.State == AccountState.SignedIn;
        // 已登录时才碰 app.Sync（它会按需建同步引擎），没登录不建
        var sync = (signedIn ? app.Sync : null) ?? FreeSync ?? (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" ? SyncSample.Shared : null);
        bool choose = sync != null && sync.Backends.Count > 1;
        if (!choose && !cloudOn) return;
        if (sync != null && !ReferenceEquals(syncHooked, sync))
        {
            if (syncHooked != null) syncHooked.Changed -= OnSyncChanged;
            sync.Changed += OnSyncChanged;
            syncHooked = sync;
        }

        var rows = new List<FrameworkElement>();
        var pick = choose ? syncPick ?? sync!.Options.Backend : SyncBackendKind.Cloud;
        if (choose) rows.Add(SyncBackendRow(sync!, pick));
        // 同步方式一换，下面那几行和组下的说明由另一组顶替：切换容器 sync-backend（PANE-62）
        var backend = new List<FrameworkElement>();
        string? note;
        if (pick == SyncBackendKind.Cloud) note = RenderCloudSync(backend, cloudOn, account, signedIn ? sync : null);
        else note = RenderFreeSync(backend, sync!, pick);
        rows.Add(Swap("sync-backend", backend));
        Group(Strings.Settings_Sync, rows.ToArray(), note, null, "sync-backend.note");
    }

    // 「同步方式」：分段只换下面显示的是哪一种，真正切换在连接成功（或打开 Pane 云同步开关）时
    FrameworkElement SyncBackendRow(ISyncService sync, SyncBackendKind pick)
    {
        var o = sync.Options;
        bool running = o.Enabled && (o.Backend == SyncBackendKind.Cloud || sync.Library != null);
        string desc = running && o.Backend != pick
            ? string.Format(Strings.Settings_Sync_BackendSwitching, SyncBackendTitle(o.Backend))
            : pick switch
            {
                SyncBackendKind.Folder => Strings.Settings_Sync_BackendFolderDescription,
                SyncBackendKind.WebDav => Strings.Settings_Sync_BackendWebDavDescription,
                _ => Strings.Settings_Sync_BackendCloudDescription,
            };
        (string, string)[] options = [.. sync.Backends.Select(b => (b.ToString(), b switch
        {
            SyncBackendKind.Folder => Strings.Settings_Sync_BackendFolder,
            SyncBackendKind.WebDav => Strings.Settings_Sync_BackendWebDav,
            _ => Strings.Settings_Sync_BackendCloud,
        }))];
        return SwapText("sync-backend", Row(Strings.Settings_Sync_Backend, desc, Seg(options, pick.ToString(), v =>
        {
            syncPick = Enum.Parse<SyncBackendKind>(v);
            SyncFormReset();
            Later();
        }, swap: "sync-backend")));
    }

    static string SyncBackendTitle(SyncBackendKind kind) => kind switch
    {
        SyncBackendKind.Folder => Strings.Settings_Sync_Folder,
        SyncBackendKind.WebDav => Strings.Settings_Sync_WebDav,
        _ => Strings.Settings_Sync_Cloud,
    };

    // ---------- Pane 云 ----------

    string? RenderCloudSync(List<FrameworkElement> rows, bool cloudOn, IAccountService? account, ISyncService? sync)
    {
        if (!cloudOn || account is null || sync is null)
        {
            // 能力停用：去「能力」页启用；没登录：去「账号」登录
            var go = !cloudOn ? Button(Strings.Settings_Modules, "blocks", () => ShowSection("modules"))
                : Button(Strings.Settings_Account_Login, "login", () => ShowSection("account"));
            var off = Switch(false, _ => { });
            Enable(off, false);
            rows.Add(Row(Strings.Settings_Sync_Cloud, !cloudOn ? Strings.Settings_Sync_CloudInactive : Strings.Settings_Sync_SignedOut, go, off));
            return null;
        }
        var o = sync.Options;
        bool on = o.Enabled && o.Backend == SyncBackendKind.Cloud;
        void Apply(Func<SyncOptions, SyncOptions> change) => _ = sync.ApplyAsync(change(sync.Options), CancellationToken.None);

        // 状态说明和右侧动作
        string desc;
        bool warn = false;
        var actions = new List<FrameworkElement>();
        if (!on) desc = Strings.Settings_Sync_OffDescription;
        else switch (sync.State)
        {
            case SyncState.Syncing:
                desc = Strings.Settings_Sync_Syncing;
                break;
            case SyncState.Error:
                desc = string.Format(Strings.Settings_Sync_ErrorRetry, SyncErrorText(sync.ErrorCode ?? "network"));
                warn = true;
                actions.Add(SyncNowButton(sync));
                break;
            case SyncState.Paused:
                warn = true;
                (desc, var button) = sync.PauseReason switch
                {
                    SyncPauseReason.NoSubscription => (string.Format(Strings.Settings_Sync_PausedExpired, AcDate(account.Profile?.Subscription.RetainUntil)), Button(Strings.Settings_Account_Renew, null, () => ShowSection("account"))),
                    SyncPauseReason.NeedsSignIn => (Strings.Settings_Sync_PausedSignIn, Button(Strings.Settings_Account_Login, "login", () => ShowSection("account"))),
                    SyncPauseReason.ClientOutdated => (Strings.Settings_Sync_PausedOutdated, Button(Strings.Settings_About, null, () => ShowSection("about"))),
                    _ => (Strings.Settings_Sync_PausedMerge, (FrameworkElement?)null),
                };
                if (button != null) actions.Add(button);
                break;
            default:
                desc = sync.LastSuccessAt is { } at ? string.Format(Strings.Settings_Sync_LastSuccess, AcAgo(at)) : Strings.Settings_Sync_Waiting;
                actions.Add(SyncNowButton(sync));
                break;
        }
        // 从免费后端切过来：打开开关就是改用 Pane 云（免费库的位置和密钥留着，切回去不用重填）
        actions.Add(Switch(on, v => { Apply(x => x with { Enabled = v, Backend = SyncBackendKind.Cloud }); if (v) syncPick = null; Later(); }));
        rows.Add(SyncStatusRow(Strings.Settings_Sync_Cloud, desc, warn, actions));

        if (on && sync.State == SyncState.Paused && sync.PauseReason == SyncPauseReason.NeedsMergeChoice)
        {
            void Resolve(SyncMergeChoice c) { syncBusy = true; Later(0); _ = Task.Run(async () => { await sync.ResolveMergeAsync(c, CancellationToken.None); syncBusy = false; DispatcherQueue.TryEnqueue(() => Later(0)); }); }
            var merge = RowPrimary(Strings.Settings_Sync_MergeMerge, () => Resolve(SyncMergeChoice.Merge));
            var cloud = Button(Strings.Settings_Sync_MergeUseCloud, null, () => Resolve(SyncMergeChoice.UseCloud));
            var local = Button(Strings.Settings_Sync_MergeUseLocal, null, () => Resolve(SyncMergeChoice.UseLocal));
            foreach (var b in new[] { merge, cloud, local }) Enable(b, !syncBusy);
            rows.Add(Row(Strings.Settings_Sync_MergeTitle, Strings.Settings_Sync_MergeDescription, merge, cloud, local));
        }

        if (!on) return null;
        rows.Add(Row(Strings.Settings_Sync_Settings, Strings.Settings_Sync_SettingsDescription, Switch(o.Settings, v => Apply(x => x with { Settings = v }))));
        rows.Add(Row(Strings.Settings_Sync_Usage, Strings.Settings_Sync_UsageDescription, Switch(o.Usage, v => Apply(x => x with { Usage = v }))));
        // 备忘录（124）：备忘录能力停用时不列
        if (ModuleGate.On(ModuleIds.Memo)) rows.Add(Row(Strings.Settings_Sync_Notes, Strings.Settings_Sync_NotesDescription, Switch(o.Notes, v => Apply(x => x with { Notes = v }))));
        rows.Add(Row(Strings.Settings_Sync_Clipboard, Strings.Settings_Sync_ClipboardDescription, Switch(o.Clipboard, v => { Apply(x => x with { Clipboard = v }); Later(); })));
        if (o.Clipboard)
        {
            // 图片与文件传输（187）：原来的「同步范围」分段改成一个开关（ClipScope.TextAndImages = 开），图片原图和文件共用；
            // 开着时下面是局域网直传状态、云中转、自动接收小文件、接收文件缓存
            bool files = o.ClipScope == ClipSyncScope.TextAndImages;
            rows.Add(Row(Strings.Settings_Sync_ClipFiles, Strings.Settings_Sync_ClipFilesDescription,
                Switch(files, v => { Apply(x => x with { ClipScope = v ? ClipSyncScope.TextAndImages : ClipSyncScope.Text }); Later(); })));
            if (files) RenderFileTransfer(rows, sync, o, Apply);
            var excluded = o.ExcludedApps ?? [];
            rows.Add(Row(Strings.Settings_Sync_Excluded, excluded.Count > 0 ? Strings.Settings_Sync_ExcludedDescription : Strings.Settings_Sync_ExcludedNone));
            foreach (var name in excluded)
                rows.Add(ListRow("shield", name, Strings.Settings_Sync_ExcludedItem, false,
                    IconButton("close", Strings.Common_Remove, () => { Apply(x => x with { ExcludedApps = (x.ExcludedApps ?? []).Where(v => !string.Equals(v, name, StringComparison.OrdinalIgnoreCase)).ToArray() }); Later(); })));
            rows.Add(AddRow(Button(Strings.Settings_Sync_ExcludedAdd, "plus", async () =>
            {
                // 同剪贴板的「不记录的程序」：只存程序文件名，不区分大小写
                if (await PickProgram() is not { } exe) return;
                var file = Path.GetFileName(exe);
                Apply(x => x with { ExcludedApps = (x.ExcludedApps ?? []).Any(v => string.Equals(v, file, StringComparison.OrdinalIgnoreCase)) ? x.ExcludedApps : [.. x.ExcludedApps ?? [], file] });
                Later();
            })));
            rows.Add(Row(Strings.Settings_Sync_WriteSystem, Strings.Settings_Sync_WriteSystemDescription, Switch(o.WriteToSystemClipboard, v => Apply(x => x with { WriteToSystemClipboard = v }))));
            rows.Add(Row(Strings.Settings_Sync_DeviceView, Strings.Settings_Sync_DeviceViewDescription,
                Seg([(nameof(ClipDeviceView.Mixed), Strings.Settings_Sync_DeviceViewMixed), (nameof(ClipDeviceView.FilterOnly), Strings.Settings_Sync_DeviceViewFilter)], o.DeviceView.ToString(),
                    v => Apply(x => x with { DeviceView = Enum.Parse<ClipDeviceView>(v) }))));
        }
        return Strings.Settings_Sync_Note;
    }

    // ---------- 剪贴板文件与局域网直传（187）----------

    IClipboardFileTransfer? transferHooked;
    bool cacheCleared;

    /// <summary>文件传输服务：真实的由同步服务实现；演示模式下退回 FileTransferSample。</summary>
    static IClipboardFileTransfer? FileTransferOf(ISyncService sync) => sync as IClipboardFileTransfer
        ?? (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" ? FileTransferSample.Shared : null);

    void RenderFileTransfer(List<FrameworkElement> rows, ISyncService sync, SyncOptions o, Action<Func<SyncOptions, SyncOptions>> apply)
    {
        var transfer = FileTransferOf(sync);
        if (transfer != null && !ReferenceEquals(transferHooked, transfer))
        {
            if (transferHooked != null) transferHooked.Changed -= OnSyncChanged;
            transfer.Changed += OnSyncChanged;
            transferHooked = transfer;
        }
        // 局域网直传：只有状态，没有开关（跟着「图片与文件传输」）
        if (transfer?.Status is { } st && st.Lan != ClipLanState.Off)
        {
            (string desc, bool warn) = st.Lan switch
            {
                ClipLanState.Starting => (Strings.Settings_Sync_LanStarting, false),
                ClipLanState.Blocked => (Strings.Settings_Sync_LanBlocked, true),
                ClipLanState.NoNetwork => (Strings.Settings_Sync_LanNoNetwork, true),
                ClipLanState.NoCredential => (Strings.Settings_Sync_LanNoCredential, true),
                _ => (st.LanPeers > 0 ? string.Format(Strings.Settings_Sync_LanReady, st.LanPeers) : Strings.Settings_Sync_LanNone, false),
            };
            rows.Add(SyncStatusRow(Strings.Settings_Sync_Lan, desc, warn, []));
        }
        rows.Add(Row(Strings.Settings_Sync_FileRelay, Strings.Settings_Sync_FileRelayDescription, Switch(o.FileRelay, v => apply(x => x with { FileRelay = v }))));
        rows.Add(Row(Strings.Settings_Sync_LanAutoWrite, Strings.Settings_Sync_LanAutoWriteDescription, Switch(o.LanAutoWrite, v => apply(x => x with { LanAutoWrite = v }))));
        // 接收文件缓存：上限四档（默认 2 GB）+ 清理；固定、有标签的条目收到的文件不清
        var clip = app.Store.Current.Clipboard;
        long used = transfer?.Status.CacheUsedBytes ?? 0;
        var actions = new List<FrameworkElement>();
        if (cacheCleared) actions.Add(Status(true, Strings.Settings_Sync_FileCacheCleared));
        actions.Add(Seg([("1024", "1 GB"), ("2048", "2 GB"), ("5120", "5 GB"), ("10240", "10 GB")], clip.FileCacheMegabytes.ToString(),
            v => SaveClipboard(x => x with { FileCacheMegabytes = long.Parse(v) })));
        if (transfer != null)
        {
            var clear = Button(Strings.Common_Clear, "trash", async () =>
            {
                await transfer.ClearCacheAsync(CancellationToken.None);
                cacheCleared = true; Later(0);
                await Task.Delay(3000);
                cacheCleared = false; Later(0);
            });
            Enable(clear, used > 0);
            actions.Add(clear);
        }
        rows.Add(Row(Strings.Settings_Sync_FileCache, string.Format(Strings.Settings_Sync_FileCacheDescription, ClipFileText.Size(used), clip.FileCacheDays), actions));
    }

    // 第一行：出问题时说明换成带警告图标的一句，位置同普通说明
    Microsoft.UI.Xaml.Controls.Grid SyncStatusRow(string title, string desc, bool warn, IEnumerable<FrameworkElement> actions)
    {
        var first = Row(title, warn ? null : desc, actions);
        if (warn) ((Microsoft.UI.Xaml.Controls.StackPanel)first.Children[0]).Children.Add(new Microsoft.UI.Xaml.Controls.Border { Margin = new Thickness(0, 3, 0, 0), Child = SyncWarn(desc) });
        return first;
    }

    void OnSyncChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "data") Later(0); });

    FrameworkElement SyncNowButton(ISyncService sync)
    {
        var b = Button(Strings.Settings_Sync_Now, "refresh", () => _ = sync.SyncNowAsync(CancellationToken.None));
        Enable(b, sync.State != SyncState.Syncing);
        return b;
    }
}
