// 设置窗口：应用库分区、通用页的「托盘菜单」组（设计负责人，2026-12-09，任务 196，原型 prototype/settings.html#applibrary、#general 底部，
// docs/design.md「应用库」「托盘菜单自定义」）。
using Pane.Localization;
using Microsoft.UI.Xaml;
using Pane.Settings;
using Pane.Contracts;

namespace Pane.Views;

public sealed partial class SettingsView
{
    bool libraryResetArmed;   // 点了一次「重置布局」，等第二次确认

    FrameworkElement AppLibraryHotkeyRow(string label) => GlobalRow("app-library", label, Strings.Settings_AppLibrary_HotkeyDescription);

    void RenderAppLibrary()
    {
        var a = app.Store.Current.AppLibrary;
        // 「用 Pane 替换开始菜单」同启动器分区、快捷键页那一组（issue 152：只在启动器分区里，用应用库的人找不到）
        Group(Strings.Settings_Launcher_Activation, [
            AppLibraryHotkeyRow(Strings.Settings_Hotkey),
            .. ModuleGate.On(ModuleIds.Launcher) ? StartKeyRows() : [],
            Row(Strings.Settings_AppLibrary_Arrange, Strings.Settings_AppLibrary_ArrangeDescription,
                Seg([("alpha", Strings.AppLibrary_ByLetter), ("custom", Strings.AppLibrary_Custom)], a.Arrange == AppLibraryArrange.Custom ? "custom" : "alpha",
                    v => SaveAppLibrary(x => x with { Arrange = v == "custom" ? AppLibraryArrange.Custom : AppLibraryArrange.Alphabet })))]);

        // 重置布局：点两次确认（同数据分区的「清理」），3 秒不点第二次就复原
        var reset = Button(libraryResetArmed ? Strings.Settings_AppLibrary_ResetConfirm : Strings.Settings_AppLibrary_ResetLayout, libraryResetArmed ? null : "refresh", () =>
        {
            if (!libraryResetArmed) { libraryResetArmed = true; Render(); _ = DisarmLibraryReset(); return; }
            libraryResetArmed = false;
            app.AppLibrary?.ResetLayout();
            libraryNote = Strings.Settings_AppLibrary_ResetDone;
            Render();
            _ = ResetNote(() => libraryNote = null);
        });
        Enable(reset, app.AppLibrary is not null);
        Group(Strings.Settings_AppLibrary_Folders, [
            Row(Strings.Settings_AppLibrary_AutoFolders, Strings.Settings_AppLibrary_AutoFoldersDescription, Switch(a.AutoFolders, v => SaveAppLibrary(x => x with { AutoFolders = v }))),
            Row(Strings.Settings_AppLibrary_ResetLayout, libraryResetArmed ? Strings.Settings_AppLibrary_ResetWarning : libraryNote ?? Strings.Settings_AppLibrary_ResetLayoutDescription, reset),
        ], null);

        // 已隐藏的应用：只影响应用库，启动器照样搜得到。这台电脑上没装的（别的电脑同步过来的 Id）不列
        var snapshot = app.AppLibrary?.Current;
        var hidden = snapshot is null ? [] : snapshot.Apps.Where(x => snapshot.Hidden.Contains(x.Item.Id)).Select(x =>
        {
            var restore = Button(Strings.AppLibrary_Unhide, null, () => { app.AppLibrary?.SetHidden(x.Item.Id, false); Render(); });
            return x.Item.Icon.ImagePath is { } path
                ? ListRow(AppIcon(path), Text(x.Item.Title, LabelProto), x.StartMenuFolder ?? "", false, restore)
                : ListRow(x.Item.Icon.Glyph, x.Item.Title, x.StartMenuFolder ?? "", false, restore);
        }).ToList<FrameworkElement>();
        if (hidden.Count == 0) hidden.Add(Row(Strings.Settings_AppLibrary_HiddenEmpty, null));
        Group(Strings.Settings_AppLibrary_Hidden, hidden.ToArray(), Strings.Settings_AppLibrary_HiddenDescription);
    }

    string? libraryNote;

    async Task DisarmLibraryReset()
    {
        await Task.Delay(3000);
        if (!libraryResetArmed) return;
        libraryResetArmed = false;
        if (current.Id == "applibrary") Render();
    }

    void SaveAppLibrary(Func<AppLibrarySettings, AppLibrarySettings> change) =>
        app.Store.Save(app.Store.Current with { AppLibrary = change(app.Store.Current.AppLibrary) });

    // ---------------- 托盘菜单（通用页最后一组） ----------------
    // 照「动作行」：显示的在前、按顺序，可上移；关掉的排在后面。能力停用的那一行变淡、开关不能点，写「（X 未启用）」。
    // 页面开着时行的位置不动（只有「上移」改顺序），换分区或重开设置再按显示顺序排（同 issue 49）
    List<string>? trayOrder;

    static readonly (string Id, string Glyph, string Module, string? Hotkey)[] TrayCandidates =
    [
        (PaneFeatureIds.Launcher, "search", ModuleIds.Launcher, "launcher"), (PaneFeatureIds.AppLibrary, "app", ModuleIds.AppLibrary, "app-library"),
        (PaneFeatureIds.Clipboard, "clipboard", ModuleIds.Clipboard, "clipboard"), (PaneFeatureIds.Memo, "note", ModuleIds.Memo, "memo"),
        (PaneFeatureIds.Screenshot, "scissors", ModuleIds.Screenshot, "screenshot"), (PaneFeatureIds.DelayScreenshot, "timer", ModuleIds.Screenshot, "delay-screenshot"),
        (PaneFeatureIds.Record, "video", ModuleIds.Screenshot, "record"), (PaneFeatureIds.Timer, "timer", ModuleIds.PowerTimer, null),
        (PaneFeatureIds.Rename, "pencil", ModuleIds.Rename, null), (PaneFeatureIds.Pause, "gesture", ModuleIds.Gestures, null),
    ];

    static string TrayName(string id) => id switch
    {
        PaneFeatureIds.Launcher => Strings.Tray_OpenLauncher, PaneFeatureIds.AppLibrary => Strings.Tray_OpenAppLibrary,
        PaneFeatureIds.Clipboard => Strings.Tray_OpenClipboard, PaneFeatureIds.Memo => Strings.Tray_OpenMemo,
        PaneFeatureIds.Screenshot => Strings.Screenshot_Title, PaneFeatureIds.DelayScreenshot => Strings.Tray_DelayScreenshot,
        PaneFeatureIds.Record => Strings.Screenshot_Record, PaneFeatureIds.Timer => Strings.Tray_TimerOpen,
        PaneFeatureIds.Rename => Strings.Tray_OpenRename, _ => Strings.Tray_PauseGestures,
    };

    static string ModuleName(string module) => module switch
    {
        ModuleIds.Launcher => Strings.Common_Launcher, ModuleIds.AppLibrary => Strings.Module_AppLibrary_Name, ModuleIds.Clipboard => Strings.Common_Clipboard,
        ModuleIds.Memo => Strings.Memo_Title, ModuleIds.Screenshot => Strings.Screenshot_Title, ModuleIds.PowerTimer => Strings.Module_PowerTimer_Name,
        ModuleIds.Rename => Strings.Common_Rename, _ => Strings.Module_Gestures_Name,
    };

    void RenderTrayGroup()
    {
        var s = app.Store.Current;
        var candidates = TrayCandidates.Where(c => c.Id != PaneFeatureIds.Record || app.CanRecord).ToList();
        var shown = (s.General.TrayItems ?? PaneFeatureIds.Default).Where(id => candidates.Any(c => c.Id == id)).ToList();
        var ordered = shown.Select(id => candidates.First(c => c.Id == id)).Concat(candidates.Where(c => !shown.Contains(c.Id))).ToList();
        if (trayOrder is { } frozen)
            ordered = [.. frozen.Select(id => ordered.Find(c => c.Id == id)).Where(c => c.Id is not null), .. ordered.Where(c => !frozen.Contains(c.Id))];
        trayOrder = ordered.Select(c => c.Id).ToList();
        var rows = new List<FrameworkElement>();
        foreach (var (id, glyph, module, hotkey) in ordered)
        {
            bool off = !ModuleGate.On(module), on = shown.Contains(id);
            int pos = shown.IndexOf(id);
            var tools = new List<FrameworkElement>();
            if (on && pos > 0 && !off)
                tools.Add(IconButton("U", Strings.Common_MoveUp, () => { { var before = shown[pos - 1]; SaveTray(list => { int j = list.IndexOf(id), k = list.IndexOf(before); (list[k], list[j]) = (list[j], list[k]); return list; }); } trayOrder = null; Render(); }));
            var toggle = Switch(on && !off, v => { SaveTray(list => v ? [.. list.Where(x => x != id), id] : [.. list.Where(x => x != id)]); Render(); });
            Enable(toggle, !off);
            tools.Add(toggle);
            var keys = hotkey is not null && HotkeyPolicy.Effective(s, hotkey) is { } k ? " · " + KeyText(k) : "";
            var sub = off ? string.Format(Strings.Module_PartnerOff, ModuleName(module)).Trim() : on ? string.Format(Strings.Settings_Tray_Position, pos + 1) + keys : Strings.Settings_Tray_Hidden;
            var row = ListRow(glyph, TrayName(id), sub, false, tools.ToArray());
            if (off) row.Opacity = 0.5;
            rows.Add(row);
        }
        Group(Strings.Settings_Tray_Menu, rows.ToArray(), Strings.Settings_Tray_MenuDescription);
    }

    // 只改「显示中」那部分的顺序；存回时保留候选里没有的（如本机不支持录屏时的 record），免得换台电脑丢了
    void SaveTray(Func<List<string>, List<string>> change)
    {
        var g = app.Store.Current.General;
        var list = (g.TrayItems ?? PaneFeatureIds.Default).ToList();
        app.Store.Save(app.Store.Current with { General = g with { TrayItems = [.. change(list)] } });
    }
}
