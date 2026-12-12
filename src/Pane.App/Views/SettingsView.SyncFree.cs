// 设置窗口：数据 →「同步」组的网盘文件夹 / WebDAV 部分（设计负责人，2026-12-07，186 阶段 A）。照原型 prototype/settings.html#data，
// 规则见 docs/specs/186-网盘与WebDAV同步.md「已拍板结论」，接口 Contracts/Sync.cs 和 ISyncService 的三选一方法。
// 没接入（或点了「更改」）：位置表单 → ProbeAsync 检测 →（WebDAV 条件写不可靠时先确认风险）→
//   空位置：新建同步库（主口令两遍 + 在本机记住）；已有库：输入主口令后「拉取合并 / 覆盖远端 / 取消」，有两个库时先选一个。
//   覆盖远端要点两次；没输入主口令时两个按钮都不能点（忘记主口令时不能覆盖，只给说明）。
// 已接入：总开关 + 状态（暂停原因各有动作）、位置、三类开关（没有剪贴板）、主口令（修改、在本机记住）、移除同步位置。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // 表单状态：整页重建时靠这些字段留住输入
    bool syncEditing;                 // 已接入时点了「更改」/「重新输入」：显示位置表单
    string? syncFolder;               // 选好的文件夹
    string syncDavUrl = "", syncDavUser = "", syncDavPw = "";
    bool syncDavFilled;               // WebDAV 表单已从设置预填过
    SyncTarget? syncTarget;           // 检测过的位置
    SyncProbe? syncProbe;
    string? syncLibPick;              // 位置里有多个库时选中的
    bool syncWeakOk;                  // 已确认条件写不可靠的风险
    bool syncProbing;
    string syncPass = "", syncPass2 = "", syncPassOld = "";
    bool syncRemember = true;
    bool syncForgot;                  // 展开「忘记主口令」的说明
    bool syncChangeOpen;              // 展开「修改主口令」
    string? syncArmed;                // 要点两次的按钮（覆盖远端、移除）
    string? syncError, syncNotice;

    void SyncFormReset()
    {
        syncEditing = syncProbing = syncWeakOk = syncForgot = syncChangeOpen = syncDavFilled = false;
        syncFolder = syncLibPick = syncArmed = syncError = null;
        syncTarget = null; syncProbe = null;
        syncDavPw = syncPass = syncPass2 = syncPassOld = "";
        syncRemember = true;
    }

    bool syncFormPreview;

    string? RenderFreeSync(List<FrameworkElement> rows, ISyncService sync, SyncBackendKind kind)
    {
        // 设计预览（只在演示模式）：PANE_DESIGN_SYNC_FORM = create / join / many / weak / forgot / change，直接展开对应表单截图核对
        if (!syncFormPreview && Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC_FORM") is { Length: > 0 } form)
        {
            syncFormPreview = true;
            if (form == "change") syncChangeOpen = true;
            else
            {
                syncEditing = sync.Library != null;
                syncTarget = DesignData.SyncSample.SampleTarget(kind);
                syncFolder = syncTarget.FolderPath;
                syncProbe = form switch
                {
                    "create" => new([], true),
                    "many" => new([DesignData.SyncSample.Home, DesignData.SyncSample.Twin], true),
                    "weak" => new([DesignData.SyncSample.Home], false),
                    _ => new([DesignData.SyncSample.Home], true),
                };
                syncForgot = form == "forgot";
            }
        }
        var lib = sync.Options.Backend == kind && sync.Library is { } l && l.Target.Kind == kind ? l : null;
        if (lib is null || syncEditing) RenderFreeSetup(rows, sync, kind, lib);
        else RenderFreeActive(rows, sync, lib);
        return Strings.Settings_Sync_FreeNote;
    }

    // ---------- 没接入：位置 → 检测 → 新建或接入 ----------

    void RenderFreeSetup(List<FrameworkElement> rows, ISyncService sync, SyncBackendKind kind, SyncLibrary? current)
    {
        var o = sync.Options;
        if (kind == SyncBackendKind.Folder)
        {
            var path = syncFolder ?? o.FolderPath;
            var choose = Button(path is null ? Strings.Common_ChooseFolder : Strings.Common_Change, "folder", async () =>
            {
                if (await PickFavorite(true) is not { } picked) return;
                syncFolder = picked.Path;
                await ProbeSync(sync, new(SyncBackendKind.Folder, FolderPath: picked.Path), null);
            });
            var actions = new List<FrameworkElement>();
            if (syncProbing) actions.Add(Chip(Strings.Settings_Sync_Checking));
            else
            {
                if (path != null && syncProbe is null) actions.Add(Button(Strings.Settings_Sync_Recheck, "refresh", () => _ = ProbeSync(sync, new(SyncBackendKind.Folder, FolderPath: path), null)));
                if (current != null) actions.Add(Button(Strings.Common_Cancel, null, () => { SyncFormReset(); Later(0); }));
                actions.Add(choose);
            }
            Enable(choose, !syncBusy && !syncProbing);
            rows.Add(Row(Strings.Settings_Sync_FolderPath, path ?? Strings.Settings_Sync_FolderPathNone, actions));
        }
        else
        {
            if (!syncDavFilled) { syncDavUrl = o.DavUrl ?? ""; syncDavUser = o.DavUser ?? ""; syncDavFilled = true; }
            rows.Add(Row(Strings.Settings_Sync_DavUrl, Strings.Settings_Sync_DavUrlDescription, Wrap(AcField(syncDavUrl, "https://dav.example.com/dav/Pane/", 300, v => { syncDavUrl = v; syncProbe = null; }))));
            rows.Add(Row(Strings.Settings_Sync_DavUser, null, Wrap(AcField(syncDavUser, "name@example.com", 300, v => { syncDavUser = v; syncProbe = null; }))));
            void Connect()
            {
                if (syncDavUrl.Trim().Length == 0 || syncDavUser.Trim().Length == 0 || syncDavPw.Length == 0) { syncError = Strings.Settings_Sync_FillAll; Later(0); return; }
                _ = ProbeSync(sync, new(SyncBackendKind.WebDav, DavUrl: syncDavUrl.Trim(), DavUser: syncDavUser.Trim()), syncDavPw);
            }
            rows.Add(Row(Strings.Settings_Sync_DavPassword, Strings.Settings_Sync_DavPasswordDescription, AcPassword(syncDavPw, "", 300, v => { syncDavPw = v; syncProbe = null; }, Connect)));
            if (syncProbe is null)
            {
                var actions = new List<FrameworkElement>();
                if (current != null) actions.Add(Button(Strings.Common_Cancel, null, () => { SyncFormReset(); Later(0); }));
                if (syncProbing) actions.Add(Chip(Strings.Settings_Sync_Checking));
                else { var connect = RowPrimary(Strings.Settings_Sync_Connect, Connect); Enable(connect, !syncBusy); actions.Add(connect); }
                if (SyncErrorRow() is { } e) rows.Add(e);
                rows.Add(Row("", null, actions));
                return;
            }
        }
        if (syncProbe is not { } probe || syncTarget is not { } target)
        {
            if (SyncErrorRow() is { } e) rows.Add(e);
            return;
        }

        // WebDAV 没有可靠的条件写入：先说清风险，确认后才往下
        if (!probe.ConditionalWrite && !syncWeakOk)
        {
            var title = Row(Strings.Settings_Sync_WeakTitle, null, Button(Strings.Common_Cancel, null, () => { syncProbe = null; Later(0); }),
                Button(Strings.Settings_Sync_WeakAccept, null, () => { syncWeakOk = true; Later(0); }));
            ((StackPanel)title.Children[0]).Children.Add(new Border { Margin = new Thickness(0, 3, 0, 0), Child = SyncWarn(Strings.Settings_Sync_WeakDescription) });
            rows.Add(title);
            return;
        }
        target = target with { AllowWeakEtag = !probe.ConditionalWrite };
        string? password = kind == SyncBackendKind.WebDav ? syncDavPw : null;

        if (probe.Libraries.Count == 0) { RenderFreeCreate(rows, sync, target, password); return; }
        if (probe.Libraries.Count > 1 && syncLibPick is null)
        {
            rows.Add(Row(string.Format(Strings.Settings_Sync_ManyLibraries, probe.Libraries.Count), Strings.Settings_Sync_ManyLibrariesDescription));
            foreach (var info in probe.Libraries.OrderBy(i => i.CreatedAt))
                rows.Add(ListRow("database", SyncLibraryText(info), info.Id.Length > 8 ? info.Id[..8] : info.Id, true,
                    Button(Strings.Settings_Sync_LibrarySelect, null, () => { syncLibPick = info.Id; Later(0); })));
            rows.Add(Row("", null, Button(Strings.Common_Cancel, null, () => { syncProbe = null; Later(0); })));
            return;
        }
        var chosen = probe.Libraries.FirstOrDefault(i => i.Id == syncLibPick) ?? probe.Libraries[0];
        RenderFreeJoin(rows, sync, target, password, chosen);
    }

    void RenderFreeCreate(List<FrameworkElement> rows, ISyncService sync, SyncTarget target, string? password)
    {
        rows.Add(Row(Strings.Settings_Sync_CreateTitle, Strings.Settings_Sync_CreateDescription));
        rows.Add(Row(Strings.Settings_Sync_Passphrase, Strings.Settings_Sync_PassphraseHint, AcPassword(syncPass, Strings.Settings_Sync_PassphrasePlaceholder, 220, v => syncPass = v)));
        rows.Add(Row(Strings.Settings_Sync_PassphraseConfirm, null, AcPassword(syncPass2, "", 220, v => syncPass2 = v)));
        rows.Add(Row(Strings.Settings_Sync_RememberKey, Strings.Settings_Sync_RememberKeyDescription, Switch(syncRemember, v => syncRemember = v)));
        if (SyncErrorRow() is { } e) rows.Add(e);
        var create = RowPrimary(Strings.Settings_Sync_CreateStart, () =>
        {
            if (!SyncPassphraseOk(syncPass, syncPass2)) return;
            _ = SyncRun(t => sync.CreateLibraryAsync(target, password, syncPass, syncRemember, t), SyncDone);
        });
        Enable(create, !syncBusy);
        rows.Add(Row("", null, SyncCancel(), create));
    }

    void RenderFreeJoin(List<FrameworkElement> rows, ISyncService sync, SyncTarget target, string? password, SyncLibraryInfo info)
    {
        var when = string.Format(Strings.Settings_Sync_LibraryDate, info.CreatedAt.ToLocalTime());
        rows.Add(Row(Strings.Settings_Sync_JoinTitle, info.CreatedBy is { Length: > 0 } by
            ? string.Format(Strings.Settings_Sync_JoinDescriptionBy, by, when, info.Devices)
            : string.Format(Strings.Settings_Sync_JoinDescription, when, info.Devices)));
        RenderPassphraseEntry(rows);
        rows.Add(Row(Strings.Settings_Sync_RememberKey, Strings.Settings_Sync_RememberKeyDescription, Switch(syncRemember, v => syncRemember = v)));
        if (SyncErrorRow() is { } e) rows.Add(e);
        // 没输入主口令时不能接入，更不能覆盖：解不开的库不允许覆盖（服务那边同样先验证主口令）
        void Join(SyncJoinChoice choice)
        {
            if (syncPass.Length == 0) { syncError = Strings.Settings_Sync_PassphraseRequired; Later(0); return; }
            _ = SyncRun(t => sync.JoinLibraryAsync(target, password, info.Id, choice, syncPass, syncRemember, t), SyncDone);
        }
        var overwrite = SyncArmedButton("overwrite", Strings.Settings_Sync_JoinOverwrite, Strings.Settings_Sync_JoinOverwriteConfirm, () => Join(SyncJoinChoice.Overwrite));
        var merge = RowPrimary(Strings.Settings_Sync_JoinMerge, () => Join(SyncJoinChoice.Merge));
        Enable(merge, !syncBusy);
        rows.Add(Row(Strings.Settings_Sync_JoinChoice, syncArmed == "overwrite" ? Strings.Settings_Sync_JoinOverwriteWarning : Strings.Settings_Sync_JoinChoiceDescription,
            SyncCancel(), overwrite, merge));
    }

    // 主口令一行 +「忘记主口令」，展开后是说明（不提供覆盖的出路）
    void RenderPassphraseEntry(List<FrameworkElement> rows, Action? enter = null, FrameworkElement? primary = null)
    {
        var controls = new List<FrameworkElement>
        {
            AcPassword(syncPass, "", 220, v => syncPass = v, enter),
            Button(Strings.Settings_Sync_ForgotPassphrase, null, () => { syncForgot = !syncForgot; Later(0); }),
        };
        if (primary != null) controls.Add(primary);
        rows.Add(Row(Strings.Settings_Sync_Passphrase, null, controls));
        if (syncForgot) rows.Add(new Border { Padding = new Thickness(14, 10, 14, 10), Child = SyncWarn(Strings.Settings_Sync_ForgotDescription) });
    }

    // ---------- 已接入 ----------

    void RenderFreeActive(List<FrameworkElement> rows, ISyncService sync, SyncLibrary lib)
    {
        var o = sync.Options;
        bool folder = lib.Target.Kind == SyncBackendKind.Folder;
        void Apply(Func<SyncOptions, SyncOptions> change) => _ = sync.ApplyAsync(change(sync.Options), CancellationToken.None);
        FrameworkElement Change() => Button(Strings.Common_Change, null, () => { syncEditing = true; Later(0); });

        string desc;
        bool warn = false;
        var actions = new List<FrameworkElement>();
        if (!o.Enabled) desc = Strings.Settings_Sync_FreeOffDescription;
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
                switch (sync.PauseReason)
                {
                    case SyncPauseReason.NeedsUnlock:
                        desc = Strings.Settings_Sync_PausedUnlock;
                        break;
                    case SyncPauseReason.LocationUnavailable:
                        desc = folder ? Strings.Settings_Sync_PausedFolderMissing : Strings.Settings_Sync_PausedDavMissing;
                        actions.Add(Button(Strings.Settings_Sync_Recheck, "refresh", () => _ = sync.SyncNowAsync(CancellationToken.None)));
                        break;
                    case SyncPauseReason.LibraryMissing:
                        desc = Strings.Settings_Sync_PausedLibraryMissing;
                        actions.Add(Button(Strings.Settings_Sync_Recheck, "refresh", () => _ = sync.SyncNowAsync(CancellationToken.None)));
                        break;
                    case SyncPauseReason.CredentialsRejected:
                        desc = Strings.Settings_Sync_PausedCredentials;
                        actions.Add(Button(Strings.Settings_Sync_Reenter, null, () => { syncEditing = true; Later(0); }));
                        break;
                    default:
                        desc = Strings.Settings_Sync_Waiting;
                        warn = false;
                        break;
                }
                break;
            default:
                desc = sync.LastSuccessAt is { } at ? string.Format(Strings.Settings_Sync_LastSuccess, AcAgo(at)) : Strings.Settings_Sync_Waiting;
                actions.Add(SyncNowButton(sync));
                break;
        }
        actions.Add(Switch(o.Enabled, v => { Apply(x => x with { Enabled = v }); Later(); }));
        rows.Add(SyncStatusRow(SyncBackendTitle(lib.Target.Kind), desc, warn, actions));

        // 需要主口令：就地解锁
        bool locked = o.Enabled && sync.State == SyncState.Paused && sync.PauseReason == SyncPauseReason.NeedsUnlock;
        if (locked)
        {
            void Unlock()
            {
                if (syncPass.Length == 0) { syncError = Strings.Settings_Sync_PassphraseRequired; Later(0); return; }
                _ = SyncRun(t => sync.UnlockAsync(syncPass, syncRemember, t), SyncDone);
            }
            var unlock = RowPrimary(Strings.Settings_Sync_Unlock, Unlock);
            Enable(unlock, !syncBusy);
            RenderPassphraseEntry(rows, Unlock, unlock);
            rows.Add(Row(Strings.Settings_Sync_RememberKey, Strings.Settings_Sync_RememberKeyDescription, Switch(syncRemember, v => syncRemember = v)));
            if (SyncErrorRow() is { } e) rows.Add(e);
        }

        // 位置
        var place = new List<FrameworkElement>();
        if (folder && lib.Target.FolderPath is { } path) place.Add(IconButton("folder", Strings.Settings_Data_OpenFolder, () => OpenFolder(path)));
        place.Add(Change());
        var where = Row(folder ? Strings.Settings_Sync_FolderPath : Strings.Settings_Sync_DavServer, lib.Location, place);
        if (lib.WeakEtag) ((StackPanel)where.Children[0]).Children.Add(new Border { Margin = new Thickness(0, 3, 0, 0), Child = SyncWarn(Strings.Settings_Sync_WeakActive) });
        rows.Add(where);

        // 位置里还有别的库（两台电脑同时新建的）：可以改接入那一个
        foreach (var other in sync.OtherLibraries)
            rows.Add(Row(Strings.Settings_Sync_OtherLibrary, string.Format(Strings.Settings_Sync_OtherLibraryDescription, SyncLibraryText(other)),
                Button(Strings.Settings_Sync_OtherLibrarySwitch, null, () =>
                {
                    SyncFormReset();
                    syncEditing = true;
                    syncTarget = lib.Target;
                    syncDavUrl = lib.Target.DavUrl ?? ""; syncDavUser = lib.Target.DavUser ?? ""; syncDavFilled = true;
                    syncFolder = lib.Target.FolderPath;
                    syncWeakOk = lib.WeakEtag;
                    syncProbe = new([other], !lib.WeakEtag);
                    syncLibPick = other.Id;
                    Later(0);
                })));

        if (!o.Enabled) return;
        rows.Add(Row(Strings.Settings_Sync_Settings, Strings.Settings_Sync_SettingsDescription, Switch(o.Settings, v => Apply(x => x with { Settings = v }))));
        rows.Add(Row(Strings.Settings_Sync_Usage, Strings.Settings_Sync_UsageDescription, Switch(o.Usage, v => Apply(x => x with { Usage = v }))));
        if (ModuleGate.On(ModuleIds.Memo)) rows.Add(Row(Strings.Settings_Sync_Notes, Strings.Settings_Sync_NotesDescription, Switch(o.Notes, v => Apply(x => x with { Notes = v }))));
        if (locked) return;

        // 主口令：修改（就地展开）、在本机记住
        rows.Add(Row(Strings.Settings_Sync_Passphrase, lib.KeyRemembered ? Strings.Settings_Sync_PassphraseRemembered : Strings.Settings_Sync_PassphraseNotRemembered,
            Button(syncChangeOpen ? Strings.Common_Collapse : Strings.Common_Change, null, () => { syncChangeOpen = !syncChangeOpen; syncError = null; syncPassOld = syncPass = syncPass2 = ""; Later(0); })));
        if (syncChangeOpen)
        {
            rows.Add(Row(Strings.Settings_Sync_PassphraseCurrent, null, AcPassword(syncPassOld, "", 220, v => syncPassOld = v)));
            rows.Add(Row(Strings.Settings_Sync_PassphraseNew, Strings.Settings_Sync_ChangeDescription, AcPassword(syncPass, Strings.Settings_Sync_PassphrasePlaceholder, 220, v => syncPass = v)));
            rows.Add(Row(Strings.Settings_Sync_PassphraseNewConfirm, null, AcPassword(syncPass2, "", 220, v => syncPass2 = v)));
            if (SyncErrorRow() is { } e) rows.Add(e);
            var save = RowPrimary(Strings.Common_Save, () =>
            {
                if (syncPassOld.Length == 0 || !SyncPassphraseOk(syncPass, syncPass2)) return;
                _ = SyncRun(t => sync.ChangePassphraseAsync(syncPassOld, syncPass, t), () =>
                {
                    syncChangeOpen = false; syncPassOld = syncPass = syncPass2 = "";
                    syncNotice = Strings.Settings_Sync_PassphraseChanged;
                    _ = ResetNote(() => syncNotice = null);
                });
            });
            Enable(save, !syncBusy);
            rows.Add(Row("", null, save));
        }
        if (syncNotice is { } notice) rows.Add(new Border { Padding = new Thickness(14, 10, 14, 10), Child = Status(true, notice) });
        rows.Add(Row(Strings.Settings_Sync_RememberKey, Strings.Settings_Sync_RememberKeyDescription, Switch(o.RememberKey, v => { Apply(x => x with { RememberKey = v }); Later(); })));
        rows.Add(Row(Strings.Settings_Sync_Forget, syncArmed == "forget" ? Strings.Settings_Sync_ForgetWarning : Strings.Settings_Sync_ForgetDescription,
            SyncArmedButton("forget", Strings.Common_Remove, Strings.Settings_Sync_ForgetConfirm, () => _ = SyncRun(t => sync.ForgetLibraryAsync(t), SyncFormReset))));
    }

    // ---------- 小工具 ----------

    async Task ProbeSync(ISyncService sync, SyncTarget target, string? password)
    {
        if (syncProbing) return;
        syncProbing = true; syncError = null; syncProbe = null; syncLibPick = null; syncWeakOk = false; syncArmed = null;
        syncPass = syncPass2 = "";
        Later(0);
        CloudResult<SyncProbe> r;
        try { r = await sync.ProbeAsync(target, password, CancellationToken.None); } catch (Exception) { r = new(null, "network"); }
        syncProbing = false;
        if (r.Ok && r.Value is { } probe)
        {
            // 更改位置时新位置里还是同一个库：直接更新位置（换盘符、换 WebDAV 密码）
            var current = sync.Library;
            if (current != null && syncEditing && current.Target.Kind == target.Kind && probe.Libraries.Any(i => i.Id == current.Info.Id)
                && (probe.ConditionalWrite || current.WeakEtag))
            {
                await SyncRun(t => sync.UpdateLocationAsync(target with { AllowWeakEtag = !probe.ConditionalWrite }, password, t), SyncFormReset);
                return;
            }
            syncTarget = target;
            syncProbe = probe;
        }
        else syncError = SyncErrorText(r.Error);
        Later(0);
    }

    async Task SyncRun(Func<CancellationToken, Task<CloudResult>> action, Action? ok = null)
    {
        if (syncBusy) return;
        syncBusy = true; syncError = null; Later(0);
        CloudResult r;
        try { r = await action(CancellationToken.None); } catch (Exception) { r = new("network"); }
        syncBusy = false;
        if (r.Ok) ok?.Invoke();
        else
        {
            syncError = SyncErrorText(r.Error);
            if (r.Error == "library_exists") syncProbe = null;   // 刚有别的电脑建了库：回到位置一步重新检测
        }
        Later(0);
    }

    // 建库 / 接入 / 解锁成功：表单清空，分段回到当前后端
    void SyncDone() { SyncFormReset(); syncPick = null; }

    bool SyncPassphraseOk(string pass, string confirm)
    {
        syncError = pass.Length is < 8 or > 128 ? Strings.Settings_Sync_PassphraseLength
            : pass != confirm ? Strings.Settings_Sync_PassphraseMismatch : null;
        if (syncError != null) Later(0);
        return syncError is null;
    }

    Button SyncCancel()
    {
        // 「取消」：两边都不动，回到位置一步
        var b = Button(Strings.Common_Cancel, null, () => { syncProbe = null; syncLibPick = null; syncWeakOk = false; syncArmed = null; syncError = null; syncPass = syncPass2 = ""; syncForgot = false; Later(0); });
        Enable(b, !syncBusy);
        return b;
    }

    // 要点两次：第一次换成「确认…」，3 秒内不点就还原（同账号分区）
    Button SyncArmedButton(string key, string text, string armedText, Action confirmed)
    {
        var b = Button(syncArmed == key ? armedText : text, null, () =>
        {
            if (syncArmed == key) { syncArmed = null; confirmed(); return; }
            syncArmed = key; syncError = null; Later(0);
            DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (syncArmed == key) { syncArmed = null; Later(0); } });
        });
        Enable(b, !syncBusy);
        return b;
    }

    FrameworkElement? SyncErrorRow() => syncError is { } e ? new Border { Padding = new Thickness(14, 10, 14, 10), Child = SyncWarn(e) } : null;

    // 带警告图标、能换行的一句（Status 是横排的单行，长说明在窄窗口里会被裁掉）
    FrameworkElement SyncWarn(string text)
    {
        var status = (StackPanel)Status(false, text);
        var icon = (FrameworkElement)status.Children[0];
        var label = (TextBlock)status.Children[1];
        status.Children.Clear();
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 1, 0, 0);
        label.TextWrapping = TextWrapping.Wrap;
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(icon);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    static string SyncLibraryText(SyncLibraryInfo info)
    {
        var when = string.Format(Strings.Settings_Sync_LibraryDate, info.CreatedAt.ToLocalTime());
        return info.CreatedBy is { Length: > 0 } by
            ? string.Format(Strings.Settings_Sync_LibraryItemBy, by, when, info.Devices)
            : string.Format(Strings.Settings_Sync_LibraryItem, when, info.Devices);
    }

    // 同步的错误代码：免费后端自己的先查，其余（一期云端的）照账号分区
    static string SyncErrorText(string? code) => code switch
    {
        "folder_missing" => Strings.Settings_Sync_Error_FolderMissing,
        "folder_denied" => Strings.Settings_Sync_Error_FolderDenied,
        "folder_invalid" => Strings.Settings_Sync_Error_FolderInvalid,
        "dav_https" => Strings.Settings_Sync_Error_DavHttps,
        "dav_auth" => Strings.Settings_Sync_Error_DavAuth,
        "dav_not_found" => Strings.Settings_Sync_Error_DavNotFound,
        "dav_unsupported" => Strings.Settings_Sync_Error_DavUnsupported,
        "dav_certificate" => Strings.Settings_Sync_Error_DavCertificate,
        "dav_redirect" => Strings.Settings_Sync_Error_DavRedirect,
        "dav_locked" => Strings.Settings_Sync_Error_DavLocked,
        "storage_full" => Strings.Settings_Sync_Error_StorageFull,
        "bad_passphrase" => Strings.Settings_Sync_Error_BadPassphrase,
        "library_damaged" => Strings.Settings_Sync_Error_LibraryDamaged,
        "library_exists" => Strings.Settings_Sync_Error_LibraryExists,
        "library_mismatch" => Strings.Settings_Sync_Error_LibraryMismatch,
        "weak_etag" => Strings.Settings_Sync_WeakTitle,
        "not_supported" => Strings.Settings_Sync_Error_NotSupported,
        _ => AcErrorText(new CloudResult(code)),
    };
}
