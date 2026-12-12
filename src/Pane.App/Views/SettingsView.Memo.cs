// 设置窗口：备忘录（设计负责人，2026-11-25，原型 prototype/settings.html#memo，docs/design.md「备忘录」）：
// 两个热键（198：打开 / 新建，默认都不设，同分词）、从启动器存入的说明、存放位置、标签。
// 存放位置（198）：备忘录单独选文件夹（更改 / 恢复默认 / 重新使用，带进度），和 数据 →「存放位置」里的「备忘录」是同一行；
// 服务没实现 IMemoLocation 时（工程 198 阶段 B 前）照旧只显示路径和打开文件夹。
using Pane.Localization;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using Pane.Settings;
using Pane.Contracts;

namespace Pane.Views;

public sealed partial class SettingsView
{
    void RenderMemo()
    {
        var s = app.Store.Current;
        var rows = new List<FrameworkElement> { MemoOpenHotkeyRow(), MemoHotkeyRow() };
        if (ModuleGate.On(ModuleIds.Launcher))
            rows.Add(Row(Strings.Settings_Memo_FromLauncher, string.Format(Strings.Settings_Memo_FromLauncherDescription, (object?)(s.Launcher.MemoKeywords.FirstOrDefault() ?? "bw"))));
        Group(Strings.Settings_Clipboard_Activation, rows.ToArray());
        if (MemoPlace is null)
        {
            var folder = app.Notes?.Folder;
            var open = Button(Strings.Settings_Memo_OpenFolder, "folder-open", () => { if (folder != null) { try { Directory.CreateDirectory(folder); } catch { } OpenUrl(folder); } });
            Enable(open, folder != null);
            Group(Strings.Settings_Memo_Files, [Row(Strings.Settings_Memo_Folder, folder ?? "", open)], Strings.Settings_Memo_FilesDescription);
        }
        else Group(Strings.Settings_Memo_Files, [MemoFolderRow(Strings.Settings_Memo_Folder)], memoNote ?? Strings.Settings_Memo_FilesNote);
        RenderMemoTags();
    }

    // ---------------- 存放位置（198） ----------------

    /// <summary>备忘录位置服务：实现 IDataStorage 的同一个对象；没实现时为 null（界面按老样子显示）。</summary>
    static IMemoLocation? MemoPlace => Data as IMemoLocation;

    double? memoMoveProgress;                  // 正在移动备忘录时的进度
    string? memoNote;                          // 组说明临时换成结果（移动到了哪里、失败原因）；两处（备忘录、数据）共用
    (string Folder, int Files)? memoPending =   // 选的文件夹里已有 .md，等用户确认；设计预览 PANE_DESIGN_MEMO_FOLDER=confirm 直接显示
        Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_MEMO_FOLDER") == "confirm" ? (@"D:\OneDrive\笔记", 12) : null; // 不翻译：演示数据

    /// <summary>「备忘录」存放位置一行：备忘录分区和 数据 →「存放位置」共用（改哪边都一样）。</summary>
    FrameworkElement MemoFolderRow(string title)
    {
        var place = MemoPlace!;
        var location = place.Memo;
        string where;
        var buttons = new List<FrameworkElement>();
        if (memoPending is { } pending)
        {
            where = string.Format(Strings.Settings_Memo_FolderConfirm, pending.Folder, pending.Files);
            buttons.Add(Button(Strings.Settings_Memo_Move, null, () => { memoPending = null; _ = MoveMemo(reuse: false, pending.Folder); }));
            buttons.Add(Button(Strings.Common_Cancel, null, () => { memoPending = null; Render(); }));
            return Row(title, where, buttons);
        }
        where = location.Unavailable ? string.Format(Strings.Settings_Data_Unavailable, (object?)location.Configured)
            : location.IsDefault ? string.Format(Strings.Settings_Data_DefaultLocation, (object?)location.Path)
            : location.Path;
        if (memoMoveProgress is { } p) buttons.Add(Chip(string.Format(Strings.Settings_Data_Moving, p)));
        else
        {
            if (location.Unavailable) buttons.Add(Button(Strings.Settings_Data_Reuse, "refresh", () => _ = MoveMemo(reuse: true, null)));
            buttons.Add(Button(Strings.Common_Change, "folder", () => _ = PickMemoFolder()));
            if (!location.IsDefault || location.Unavailable) buttons.Add(Button(Strings.Settings_Data_RestoreDefault, null, () => _ = MoveMemo(reuse: false, null)));
            buttons.Add(IconButton("folder-open", Strings.Settings_Memo_OpenFolder, () => { try { Directory.CreateDirectory(location.Path); } catch { } OpenFolder(location.Path); }));
        }
        return Row(title, where, buttons);
    }

    async Task PickMemoFolder()
    {
        if (await PickFavorite(true) is not { } picked || MemoPlace is not { } place) return;
        MemoFolderCheck check;
        try { check = await place.CheckMemoFolderAsync(picked.Path, CancellationToken.None); }
        catch (Exception e) { check = new(App.FailureReason(e) ?? e.Message, 0); }
        if (check.Problem is { } problem) { memoNote = problem; RerenderPlaces(); _ = ResetMemoNote(); return; }
        if (check.MarkdownFiles > 0) { memoPending = (picked.Path, check.MarkdownFiles); RerenderPlaces(); return; }
        await MoveMemo(reuse: false, picked.Path);
    }

    // folder 为 null 且不是 reuse = 搬回默认文件夹
    async Task MoveMemo(bool reuse, string? folder)
    {
        if (MemoPlace is not { } place) return;
        memoMoveProgress = 0;
        memoNote = null;
        RerenderPlaces();
        var progress = new Progress<double>(v => { memoMoveProgress = v; if (current.Id is "data" or "memo") Later(0); });
        try
        {
            if (reuse) await place.ReuseMemoAsync(progress, CancellationToken.None);
            else await place.MoveMemoAsync(folder, progress, CancellationToken.None);
            memoNote = string.Format(Strings.Settings_Data_Moved, (object?)place.Memo.Path);
        }
        catch (DataStorageException e) { memoNote = e.Message; }
        catch (Exception e) { memoNote = App.FailureReason(e) ?? e.Message; }
        memoMoveProgress = null;
        dataReport = null;
        RerenderPlaces();
        _ = ResetMemoNote();
    }

    async Task ResetMemoNote()
    {
        await Task.Delay(6000);
        memoNote = null;
        RerenderPlaces();
    }

    void RerenderPlaces() { if (current.Id is "data" or "memo") Render(); }

    // ---------------- 标签 ----------------

    // 标签（144，docs/design.md「备忘录标签」）：行同 设置 → 剪贴板 →「标签」（色点格、名字框、条数、6 个色点 + 无、删除）。和剪贴板标签是两套
    // 198：最后一行「新建标签」（名字 + 色点 +「添加」），和备忘录窗口 Ctrl+T 里的新建走同一个 INoteStore.CreateTag
    string? memoTagError;
    void RenderMemoTags()
    {
        if (app.Notes is not { } notes) return;
        var tags = notes.Tags;
        var counts = notes.All.SelectMany(n => n.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<FrameworkElement>();
        if (memoTagError != null) rows.Add(Row(Strings.Settings_Memo_Tags, null, Status(false, memoTagError)));
        foreach (var t in tags)
        {
            var name = t.Name;
            var box = Field(name, 150);
            box.Text = name;
            void Commit()
            {
                var v = box.Text.Trim();
                if (v == name) return;
                if (v.Length == 0) { memoTagError = Strings.Settings_Clipboard_TagInvalid; Later(0); return; }
                try { notes.UpdateTag(name, v, t.Color); memoTagError = null; }
                catch (ArgumentException e) { memoTagError = e.Message; }
                Later(0);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
            var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i <= 6; i++)
            {
                int? color = i == 0 ? null : i;
                dots.Children.Add(TagDotButton(color, t.Color == color, () =>
                {
                    try { notes.UpdateTag(name, name, color); memoTagError = null; } catch (ArgumentException e) { memoTagError = e.Message; }
                    Later(0);
                }));
            }
            var field = Wrap(box);
            field.HorizontalAlignment = HorizontalAlignment.Left;
            rows.Add(Appear("memotag:" + name, ListRow(TagLead(t.Color), field, string.Format(Strings.Clipboard_TagCount, counts.GetValueOrDefault(name)), false,
                dots, IconButton("trash", Strings.Common_Delete, () => { notes.DeleteTag(name); memoTagError = null; Render(); }))));
        }
        // 「新建标签」和剪贴板共用一份（SettingsView.ClipboardLook.cs NewTagRow），新标签在它上面长出来
        rows.Add(NewTagRow("memotag", tags.Select(t => t.Name), (n, color) => notes.CreateTag(n, color), e => memoTagError = e));
        Group(Strings.Settings_Memo_Tags, rows.ToArray(), Strings.Settings_Memo_TagsNote);
    }

    // 标签行左边的图块：有颜色显示色点，没有显示标签图标；「新建标签」那一行传 plus（剪贴板「标签」也用它）
    Border TagLead(int? color, string glyph = "tag") => new()
    {
        Width = 28, Height = 28, CornerRadius = new CornerRadius(8), Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        Child = Clipboard.TagColors.Dot(color) is { } brush ? new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 10, Height = 10, Fill = brush }
            : new Controls.PaneIcon { Glyph = glyph, Width = 15, Height = 15, Foreground = IconProto.Foreground },
    };

    // ---------------- 热键（198：打开 / 新建两个） ----------------

    // 都可以不设（默认）；设了之后能改、能清除（照分词热键）。「新建备忘录」用老的 memo 动作和 Memo.Hotkey，老配置按下去的效果不变
    // 没设时说明也照常写（不写「未设置」）：两行要一眼看出区别，右边的「设置」按钮已经表明还没设
    FrameworkElement MemoHotkeyRow(string? title = null) => GlobalRow("memo", title ?? Strings.Memo_NewTitle,
        HotkeyPolicy.Effective(app.Store.Current, "memo")?.DoubleTap == true ? Strings.Settings_Hotkey_DoubleTapHint :
            Strings.Settings_Memo_HotkeyDescription, Strings.Settings_Memo_HotkeyDescription);

    FrameworkElement MemoOpenHotkeyRow(string? title = null) => GlobalRow("memo-open", title ?? Strings.Memo_OpenTitle,
        HotkeyPolicy.Effective(app.Store.Current, "memo-open")?.DoubleTap == true ? Strings.Settings_Hotkey_DoubleTapHint :
            Strings.Settings_Memo_OpenHotkeyDescription, Strings.Settings_Memo_OpenHotkeyDescription);

    void SaveMemo(Func<MemoSettings, MemoSettings> change) =>
        app.Store.Save(app.Store.Current with { Memo = change(app.Store.Current.Memo) });
}
