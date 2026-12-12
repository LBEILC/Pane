// 设置窗口：超级面板（184 起含功能自定义：三个场景的动作、快捷动作、按程序规则）、文件对话框（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
using Pane.Localization;
using System.Reflection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using G = Pane.Gestures;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // ================= 超级面板 =================

    string? superTriggerProblem;
    void RenderSuper()
    {
        var p = app.Store.Current.SuperPanel;
        var trigger = Seg([("X1", Strings.Settings_Super_BackButton), ("X2", Strings.Settings_Super_ForwardButton), ("Middle", Strings.Settings_Super_MiddleButton)], p.TriggerButton.ToString(),
            v => {
                var next=Enum.Parse<SuperPanelButton>(v);
                superTriggerProblem=TriggerProblem((int)next);
                if(superTriggerProblem==null)SaveSuper(x=>x with {TriggerButton=next});
                Render();
            });
        // 2026-10-29 用户要求：改滑杆，0.1～1 秒自己调（原来是 0.3 / 0.4 / 0.6 三档）。拖动时只改读数，松手才存
        var holdValue = new TextBlock { Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontFamily = MonoProto.FontFamily, FontSize = 12, Foreground = SmallProto.Foreground };
        var hold = new PaneSlider(100, 1000, 50, Math.Clamp(p.HoldMilliseconds, 100, 1000), FillProto.Background, FillProto.BorderBrush, Accent());
        void HoldReadout(double v) => holdValue.Text = string.Format(Strings.Settings_Super_Seconds, (v / 1000).ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture));
        HoldReadout(hold.Value);
        hold.ValueChanged += (_, v) => HoldReadout(v);
        hold.Committed += (_, _) => { int ms = (int)Math.Round(hold.Value); if (ms != app.Store.Current.SuperPanel.HoldMilliseconds) SaveSuper(x => x with { HoldMilliseconds = ms }); };
        var fullscreen = Switch(p.PauseInFullscreen, v => SaveSuper(x => x with { PauseInFullscreen = v }));
        var borrow = Switch(p.ClipboardFallback, v => SaveSuper(x => x with { ClipboardFallback = v }));
        Group(Strings.Settings_Super_Basic,
            Row(Strings.Settings_Super_Trigger, superTriggerProblem??Strings.Settings_Super_TriggerDescription, trigger),
            Row(Strings.Settings_Super_HoldDuration, Strings.Settings_Super_HoldDurationDescription, hold, holdValue),
            Row(Strings.Settings_Super_DisableFullscreen, Strings.Settings_Super_DisableFullscreenDescription, fullscreen),
            Row(Strings.Settings_Super_BorrowClipboard, Strings.Settings_Super_BorrowClipboardDescription, borrow));

        // 184（docs/specs/184，原型 settings.js renderSuperpanel）：面板里的动作（选中文字 / 选中文件）→ 常用应用 → 小工具与快捷入口 → 快捷动作 → 按程序规则。
        // 老的「在以下程序中不触发」并进按程序规则（「禁用」），不再单列一张表
        RenderSuperActions();
        RenderSuperApps(p);
        RenderSuperTools();
        RenderSuperCustom();
        RenderSuperRules();
    }

    // 常用应用（148，issue 88，原型 settings.js spAppsGroup）：没选中内容时常用面板列出的应用，最多 8 个，和启动器首页固定分开。
    // 列表（上移、移除）→「添加应用」就地搜索 →「从启动器添加」小片（2026-11-27 用户要：最近使用在前、再接首页固定，这里还没有的）
    // null = 没在添加。设计预览（只在演示模式）：PANE_DESIGN_SUPER_ADD=1 打开时就展开「添加应用」
    string? superAppQuery = Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_ADD") == "1" ? "" : null;
    StackPanel? superAppResults;
    List<string>? superRecent;   // 启动器首页「最近使用」的应用 id，新的在前；打开设置后第一次进这一页时取一次
    bool superRecentLoading;

    /// <summary>启动器搜索（启动器能力在时由 App 接上），取首页「最近使用」给快速添加用。没有时（演示）用应用目录。</summary>
    internal static ILauncherSearch? HomeSearch { get; set; }

    // 快速添加的候选：最近使用、首页固定，去重，去掉已经加了的和目录里找不到的，最多 12 个
    List<string> SuperQuickApps(Dictionary<string, AppIconInfo> catalog, List<string> taken)
    {
        if (superRecent == null) LoadSuperRecent();
        var pinned = app.Store.Current.Launcher.PinnedApps.Where(id => id.StartsWith("app:", StringComparison.Ordinal));
        return (superRecent ?? []).Concat(pinned).Distinct().Where(id => !taken.Contains(id) && catalog.ContainsKey(id)).Take(12).ToList();
    }

    async void LoadSuperRecent()
    {
        if (superRecentLoading) return;
        superRecentLoading = true;
        List<string> found = [];
        bool waited = false;
        try
        {
            if (HomeSearch is { } search)
            {
                var task = search.SearchAsync("", CancellationToken.None);
                waited = !task.IsCompleted;
                found = (await task).Items
                    .Where(i => i.Kind == LauncherItemKind.App && i.Group == LauncherGroups.Recent).Select(i => i.Id).ToList();
            }
            else if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1")
                found = app.AppIcons.Apps().Select(a => a.Id).Reverse().ToList();   // 演示：应用目录倒过来当最近使用
        }
        catch (Exception) { }   // 取不到就只列首页固定
        superRecent = found;
        // 还停在这一页、没在搜索时重画一次（搜索框开着时重画会丢焦点，下次重画再带上）。
        // 当场就取到的（演示用应用目录；搜索任务已经完成）不重画：这时还在建「常用应用」这一组的中途，调用方接着就用上 superRecent；
        // 原来在这里同步重建整页，重建完回到外层又把后半页接着往后加一遍，页面末尾多出一组「常用应用」（2026-12-10）
        if (waited && found.Count > 0 && current.Id == "superpanel" && superAppQuery == null) Render();
    }

    void RenderSuperApps(SuperPanelSettings p)
    {
        var catalog = app.AppIcons.Apps().GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var ids = (p.Apps ?? []).ToList();
        bool full = ids.Count >= SuperPanelSettings.MaxApps;
        var rows = new List<FrameworkElement>();
        for (int i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            int pos = i;
            catalog.TryGetValue(id, out var info);
            var tools = new List<FrameworkElement>();
            if (pos > 0) tools.Add(IconButton("U", Strings.Common_MoveUp, () => { SaveSuper(x => { var list = (x.Apps ?? []).ToList(); if (pos < list.Count) (list[pos - 1], list[pos]) = (list[pos], list[pos - 1]); return x with { Apps = list.ToArray() }; }); Render(); }));
            tools.Add(IconButton("close", Strings.Common_Remove, () => { SaveSuper(x => x with { Apps = (x.Apps ?? []).Where(a => a != id).ToArray() }); Render(); }));
            rows.Add(Appear(SuperAppId(id), ListRow(AppIcon(info?.Icon), Text(info?.Name ?? id, LabelProto), info == null ? Strings.SuperPanel_AppMissing : SuperAppKey(pos), false, tools.ToArray())));
        }
        var home = SuperQuickApps(catalog, ids);
        bool searching = superAppQuery != null && !full;
        // 「添加应用」（满了换成说明）+「从启动器添加」：搜索框顶替这两行出现、收起时收回成它们（2026-12-10，原来直接整页重建，这两行一帧消失 / 冒出）。
        // 收起时按当时的设置现建（刚选满了就收回成「已满」）
        rows.Add(searching ? Reveal("super-app", [SuperAppSearch(catalog.Values, ids, home)], () => SuperAppsTail(catalog)) : SuperAppsTail(catalog, home));
        DesignEditor("super-app", () => superAppQuery != null, () => { superAppQuery = ""; revealKey = "super-app"; Render(); }, "super-app", () => superAppQuery = null,
            () => { if (catalog.Values.FirstOrDefault(a => !(app.Store.Current.SuperPanel.Apps ?? []).Contains(a.Id)) is { } a) PickSuperApp(a.Id); });
        Group(Strings.Settings_Super_Apps, rows.ToArray(), Strings.Settings_Super_AppsDescription);
    }

    static string SuperAppId(string id) => "superapp:" + id;

    // 每行的说明：第一页「按 N 打开」，第 2 页起「第 P 页 · 按 N 打开」（Issue #127：超级面板每页 8 个、多了翻页，1～8 管当前页）
    static string SuperAppKey(int pos) => pos < SuperPanelSettings.AppsPerPage
        ? string.Format(Strings.Settings_Super_AppKey, (object?)(pos + 1))
        : string.Format(Strings.Settings_Super_AppPageKey, (object?)(pos / SuperPanelSettings.AppsPerPage + 1), (object?)(pos % SuperPanelSettings.AppsPerPage + 1));

    // 列表下面那两行：「添加应用」（满了换成说明）和「从启动器添加」的小片（最近使用、首页固定里这里还没有的应用）
    FrameworkElement SuperAppsTail(Dictionary<string, AppIconInfo> catalog, List<string>? home = null)
    {
        var ids = (app.Store.Current.SuperPanel.Apps ?? []).ToList();
        bool full = ids.Count >= SuperPanelSettings.MaxApps;
        home ??= SuperQuickApps(catalog, ids);
        var tail = new StackPanel();
        tail.Children.Add(full ? AddRow(Text(string.Format(Strings.Settings_Super_AppsFull, (object?)SuperPanelSettings.MaxApps), DescProto))
            : AddRow(Button(Strings.Settings_Super_AddApp, "plus", () => { superAppQuery = ""; revealKey = "super-app"; Render(); })));
        if (home.Count == 0) return tail;
        var chips = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var id in home)
        {
            var info = catalog[id];
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var icon = AppIcon(info.Icon);
            icon.Width = icon.Height = 18;
            content.Children.Add(icon);
            content.Children.Add(Text(info.Name, SmallProto));
            var chip = new Border
            {
                Height = PaneTokens.ControlSm, CornerRadius = new CornerRadius(PaneTokens.ControlSm / 2), Padding = new Thickness(8, 0, 12, 0), BorderThickness = new Thickness(1),
                Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, Opacity = full ? 0.4 : 1, Child = content,
            };
            if (!full) chip.Tapped += (_, _) => { SaveSuper(x => (x.Apps ?? []).Contains(id) || (x.Apps?.Length ?? 0) >= SuperPanelSettings.MaxApps ? x : x with { Apps = [.. x.Apps ?? [], id] }); appearing.Add(SuperAppId(id)); Render(); };
            chips.Children.Add(chip);
        }
        // 文字一行、小片另起一排铺满（同 AI 服务商）：放在 Row 的控件列里会挤成一行、把文字压没。和上一行之间的分隔线自己画（这两行在组里算一行）
        var stack = new StackPanel();
        stack.Children.Add(Row(Strings.Settings_Super_FromHome, Strings.Settings_Super_FromHomeDescription));
        chips.Margin = new Thickness(14, 0, 14, 12);
        stack.Children.Add(chips);
        tail.Children.Add(new Border { BorderBrush = RowsProto.BorderBrush, BorderThickness = new Thickness(0, 1, 0, 0), Child = stack });
        return tail;
    }

    // 搜索里选中一个：加到最后、新的一行长出来；选满了搜索框收回成「已满」
    void PickSuperApp(string id)
    {
        SaveSuper(x => (x.Apps ?? []).Contains(id) || (x.Apps?.Length ?? 0) >= SuperPanelSettings.MaxApps ? x : x with { Apps = [.. x.Apps ?? [], id] });
        if ((app.Store.Current.SuperPanel.Apps?.Length ?? 0) >= SuperPanelSettings.MaxApps)
            Collapse("super-app", () => { superAppQuery = null; appearing.Add(SuperAppId(id)); Render(); });
        else { superAppQuery = ""; appearing.Add(SuperAppId(id)); Render(); }
    }

    // 「添加应用」：同图标分区的就地搜索（只刷新结果，不重建整页，否则输入框会丢焦点）
    // 还没输入时先列快速添加的候选（quick：最近使用、首页固定），没有候选再列全部应用的前几个（同原型）
    FrameworkElement SuperAppSearch(IEnumerable<AppIconInfo> all, List<string> taken, List<string> quick)
    {
        var box = Field(Strings.Settings_Super_AppSearchPlaceholder, 260);
        box.Text = superAppQuery ?? "";
        superAppResults = new StackPanel { Spacing = 2 };
        var candidates = all.Where(a => !taken.Contains(a.Id)).ToList();
        void Fill()
        {
            superAppResults!.Children.Clear();
            var q = (superAppQuery ?? "").Trim();
            var hits = q.Length > 0 ? candidates.Where(a => a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                : quick.Count > 0 ? quick.Select(id => candidates.FirstOrDefault(a => a.Id == id)).OfType<AppIconInfo>()
                : candidates;
            foreach (var a in hits.Take(6))
            {
                var pick = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                pick.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pick.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var icon = AppIcon(a.Icon);
                icon.Width = icon.Height = 24;
                pick.Children.Add(icon);
                var name = Text(a.Name, LabelProto);
                Grid.SetColumn(name, 1);
                pick.Children.Add(name);
                pick.PointerEntered += (_, _) => pick.Background = SelectedProto.Background;
                pick.PointerExited += (_, _) => pick.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                pick.Tapped += (_, _) => PickSuperApp(a.Id);
                superAppResults.Children.Add(pick);
            }
            if (superAppResults.Children.Count == 0) superAppResults.Children.Add(Text(Strings.Common_NotFound, DescProto));
        }
        box.TextChanged += (_, _) => { superAppQuery = box.Text; Fill(); };
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Escape) { Collapse("super-app", () => { superAppQuery = null; Render(); }); e.Handled = true; } };
        // 不再 StartBringIntoView：展开时 Reveal 按长高的进度把它滚进视野，这里一下子滚过去会和它打架
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        Fill();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Wrap(box));
        head.Children.Add(Button(Strings.Common_Cancel, null, () => Collapse("super-app", () => { superAppQuery = null; Render(); })));
        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(14, 10, 14, 10) };
        panel.Children.Add(head);
        panel.Children.Add(superAppResults);
        return panel;
    }

    // ================= 功能自定义（184，PANE-41，2026-12-03 用户拍板） =================
    // 三个场景的动作列表都照原来「面板里的动作」：显示的在前、按顺序（第 N 个，可上移），关掉的排在后面；开满了其余开关变灰。
    // 候选 = AI 预设动作（只选中文字，与「设置 → AI」共用一个池子）+ 内置动作 + 能放进这个场景的快捷动作。

    string superScene = Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_SCENE") == "file" ? "file" : "text";

    static bool SuperAvailable(string? module) => module is null || ModuleGate.On(module) && (module != ModuleIds.Ai || ((App)Application.Current).Store.Current.Ai.Enabled);

    // 一个场景的列表行。read：当前列表（没设过用默认）；write：写回
    List<FrameworkElement> SuperSceneRows(SuperScene scene, int max, Func<PaneSettings, IEnumerable<string>> read, Func<SuperPanelSettings, string[], SuperPanelSettings> write)
    {
        var all = SuperActionCatalog.Candidates(app.Store.Current, scene);
        List<string> Shown(PaneSettings s) => read(s).Where(id => all.Any(a => a.Id == id)).Distinct().Take(max).ToList();
        var shown = Shown(app.Store.Current);
        var ordered = shown.Select(id => all.First(a => a.Id == id)).Concat(all.Where(a => !shown.Contains(a.Id))).ToList();
        bool full = shown.Count >= max;
        var rows = new List<FrameworkElement>();
        foreach (var a in ordered)
        {
            bool on = shown.Contains(a.Id);
            int pos = shown.IndexOf(a.Id);
            var id = a.Id;
            var tools = new List<FrameworkElement>();
            if (on && pos > 0)
                tools.Add(IconButton("U", Strings.Common_MoveUp, () => { SaveSuperAll(s => { var list = Shown(s); (list[pos - 1], list[pos]) = (list[pos], list[pos - 1]); return write(s.SuperPanel, [.. list]); }); Render(); }));
            var toggle = Switch(on, v =>
            {
                SaveSuperAll(s => { var list = Shown(s).Where(x => x != id).ToList(); if (v && list.Count < max) list.Add(id); return write(s.SuperPanel, [.. list]); });
                Render();
            });
            Enable(toggle, on || !full);
            tools.Add(toggle);
            string detail = a.Kind switch
            {
                "ai" => Strings.Settings_Super_AiActionDetail,
                "builtin" => SuperActionCatalog.BuiltinDescription(a.Id, scene),
                _ => SuperActionCatalog.CustomDetail(a.Custom!),
            };
            string sub = !SuperAvailable(a.Module) ? Strings.Settings_Super_ModuleOff
                : on ? string.Format(Strings.Settings_Super_ActionPosition, (object?)(pos + 1), (object?)detail)
                : full ? string.Format(Strings.Settings_Super_ActionsFull, (object?)max) : detail;
            rows.Add(Appear(a.Id, ListRow(ListRowIcon(SuperActionIcon.Create(a.Glyph, a.IconPath, 16, IconProto.Foreground)), Text(a.Name, LabelProto), sub, false, tools.ToArray())));
        }
        return rows;
    }

    // 面板里的动作：分段切换「选中文字 / 选中文件」，列表下面是新建 AI 动作、管理 AI 动作、新建快捷动作
    void RenderSuperActions()
    {
        var seg = Seg([("text", Strings.Settings_Super_SceneText), ("file", Strings.Settings_Super_SceneFile)], superScene, v => { superScene = v; superAiDraft = null; if (superDraft?.AddTo is not null) superDraft = null; Render(); }, swap: "super-scene");
        var rows = new List<FrameworkElement> { SwapText("super-scene", Row(Strings.Settings_Super_Scene, superScene == "text" ? Strings.Settings_Super_SceneTextDescription : Strings.Settings_Super_SceneFileDescription, seg)) };
        var scene = superScene == "text" ? SuperScene.Text : SuperScene.File;
        // 换场景：下面的动作列表和按钮行整块交接（切换容器 super-scene，PANE-62；原来一帧换掉）
        var scenic = new List<FrameworkElement>();
        scenic.AddRange(scene == SuperScene.Text
            ? SuperSceneRows(scene, SuperPanelSettings.MaxActions, s => s.SuperPanel.TextActionIds(s.Ai.Actions.Select(a => a.Id)), (p, ids) => p with { Actions = ids })
            : SuperSceneRows(scene, SuperPanelSettings.MaxFileActions, s => s.SuperPanel.FileActionIds, (p, ids) => p with { FileActions = ids }));
        // 列表下的按钮行；编辑器顶替它出现、收起时收回成它
        FrameworkElement Buttons()
        {
            var buttons = new List<FrameworkElement>();
            if (scene == SuperScene.Text && ModuleGate.On(ModuleIds.Ai))
            {
                buttons.Add(Button(Strings.Settings_Super_NewAiAction, "plus", () => { superDraft = null; superAiDraft = new(); revealKey = "super-ai"; Render(); }));
                buttons.Add(Button(Strings.Settings_Super_ManageAi, "external", () => ShowSection("ai")));
            }
            buttons.Add(Button(Strings.Settings_Super_NewCustom, "plus", () => EditSuperCustom(null, scene)));
            return AddRow(buttons.ToArray());
        }
        if (scene == SuperScene.Text && superAiDraft is { } ai) scenic.Add(Reveal("super-ai", [SuperAiEditor(ai)], Buttons));
        else if (superDraft is { AddTo: { } to } d && to == scene) scenic.Add(Reveal("super-custom", [SuperCustomEditor(d)], Buttons));
        else scenic.Add(Buttons());
        rows.Add(Swap("super-scene", scenic));
        // 演示预览 PANE_DESIGN_REVEAL=super-text / super-ai（加 :save 第二下改成填好演示数据保存）：打开、约 1.2 秒后取消（或保存）
        if (scene == SuperScene.Text)
        {
            DesignEditor("super-text", () => superDraft is { AddTo: SuperScene.Text }, () => EditSuperCustom(null, SuperScene.Text), "super-custom", () => superDraft = null, () => SaveDesignCustom());
            DesignEditor("super-ai", () => superAiDraft is not null, () => { superDraft = null; superAiDraft = new(); revealKey = "super-ai"; Render(); }, "super-ai", () => superAiDraft = null,
                () => { if (superAiDraft is { } a) { a.Name = "演示动作"; a.Prompt = "润色这段文字：{text}"; SaveSuperAi(a); } });   // 不翻译：演示数据
        }
        Group(Strings.Settings_Super_Actions, rows.ToArray(), Strings.Settings_Super_ActionsDescription);
    }

    // 常用面板下方的小工具与快捷入口（184）：最多 8 个，超过 4 个换行
    void RenderSuperTools()
    {
        var rows = SuperSceneRows(SuperScene.Home, SuperPanelSettings.MaxHomeTools, s => s.SuperPanel.HomeToolIds, (p, ids) => p with { HomeTools = ids });
        FrameworkElement Add() => AddRow(Button(Strings.Settings_Super_NewCustom, "plus", () => EditSuperCustom(null, SuperScene.Home)));
        rows.Add(superDraft is { AddTo: SuperScene.Home } d ? Reveal("super-custom", [SuperCustomEditor(d)], Add) : Add());
        DesignEditor("super-tools", () => superDraft is { AddTo: SuperScene.Home }, () => EditSuperCustom(null, SuperScene.Home), "super-custom", () => superDraft = null, () => SaveDesignCustom());
        Group(Strings.Settings_Super_Tools, rows.ToArray(), Strings.Settings_Super_ToolsDescription);
    }

    // ---------------- 就地新建 AI 动作（进「设置 → AI」的同一个池子） ----------------

    sealed class SuperAiDraft { public string Name = ""; public string Prompt = ""; public string? Error; }
    SuperAiDraft? superAiDraft;

    FrameworkElement SuperAiEditor(SuperAiDraft d)
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(14, 14, 14, 14) };
        var name = Field(Strings.Settings_Super_AiNamePlaceholder, 200);
        name.MaxLength = SuperCustomAction.MaxName;
        name.Text = d.Name;
        name.TextChanged += (_, _) => d.Name = name.Text;
        panel.Children.Add(FormLine(Strings.Common_Name, Wrap(name)));
        var prompt = Field(Strings.Settings_Ai_ActionPrompt, 0);
        prompt.Width = 360;
        prompt.Height = 92;
        prompt.AcceptsReturn = true;
        prompt.TextWrapping = TextWrapping.Wrap;
        prompt.Padding = new Thickness(10, 8, 10, 8);
        prompt.Text = d.Prompt;
        prompt.TextChanged += (_, _) => d.Prompt = prompt.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        var promptBox = new StackPanel { Spacing = 4 };
        promptBox.Children.Add(Wrap(prompt));
        promptBox.Children.Add(Text(Strings.Settings_Super_AiPromptDescription, DescProto));
        panel.Children.Add(FormLine(Strings.Settings_Ai_ActionPrompt, promptBox));
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foot.Children.Add(Button(Strings.Common_Save, "check", () => SaveSuperAi(d)));
        foot.Children.Add(Button(Strings.Common_Cancel, null, () => Collapse("super-ai", () => { superAiDraft = null; Render(); })));
        if (d.Error != null) foot.Children.Add(Status(false, d.Error));
        panel.Children.Add(FormLine("", foot));
        return panel;
    }

    void SaveSuperAi(SuperAiDraft d)
    {
        var n = d.Name.Trim();
        d.Error = n.Length == 0 ? Strings.Settings_Super_NameRequired : d.Prompt.Trim().Length == 0 ? Strings.Settings_Ai_ActionPromptRequired : null;
        if (d.Error != null) { Render(); return; }
        var id = "custom-" + DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);   // 同「设置 → AI」的添加
        try
        {
            SaveAi(x => x with { Actions = [.. x.Actions, new AiActionSettings(id, n, "ai", d.Prompt.Contains("{text}", StringComparison.Ordinal) ? d.Prompt : d.Prompt.TrimEnd() + "\n\n{text}")] });
            SaveSuperAll(s => { var list = s.SuperPanel.TextActionIds(s.Ai.Actions.Where(a => a.Id != id).Select(a => a.Id)).ToList(); if (list.Count < SuperPanelSettings.MaxActions) list.Add(SuperActionIds.AiPrefix + id); return s.SuperPanel with { Actions = [.. list] }; });
        }
        catch (ArgumentException e) { d.Error = e.Message; Render(); return; }
        Collapse("super-ai", () => { superAiDraft = null; appearing.Add(SuperActionIds.AiPrefix + id); Render(); });
    }

    // 演示预览（PANE_DESIGN_REVEAL）：编辑器开关。key 打开 / 取消；key:save 打开 / 填好演示数据保存
    void DesignEditor(string key, Func<bool> open, Action show, string reveal, Action cancel, Action save)
    {
        designToggles[key] = () => { if (!open()) show(); else Collapse(reveal, () => { cancel(); Render(); }); };
        designToggles[key + ":save"] = () => { if (!open()) show(); else save(); };
    }

    void SaveDesignCustom()
    {
        if (superDraft is not { } d) return;
        d.Kind = SuperCustomAction.Open;
        d.Name = "演示";   // 不翻译：演示数据
        d.Target = "https://example.com";
        SaveSuperDraft(d);
    }

    // ---------------- 快捷动作（发快捷键、打开） ----------------

    sealed class SuperDraft
    {
        public string? Id;                         // null = 新建
        public SuperScene? AddTo;                  // 从某个场景的列表下新建：存好后加进那个场景；编辑已有的为 null
        public string Kind = SuperCustomAction.SendKeys;
        public string Name = "";
        public string Glyph = "";
        public string? IconPath;
        public List<Settings.Hotkey> Keys = [];
        public string Target = "";
        public string Arguments = "";
        public SuperScene Scenes = SuperScene.Text | SuperScene.Home;
        public string? Error;
    }
    SuperDraft? superDraft;

    void EditSuperCustom(SuperCustomAction? c, SuperScene? addTo)
    {
        superAiDraft = null;
        superDraft = c is null
            ? new SuperDraft { AddTo = addTo, Scenes = addTo ?? (SuperScene.Text | SuperScene.Home), Kind = addTo is SuperScene.File or SuperScene.Home ? SuperCustomAction.Open : SuperCustomAction.SendKeys }
            : new SuperDraft { Id = c.Id, Kind = c.Kind, Name = c.Name, Glyph = c.Glyph, IconPath = c.IconPath, Keys = [.. c.Keys], Target = c.Target ?? "", Arguments = c.Arguments ?? "", Scenes = c.Scenes };
        revealKey = "super-custom";
        Render();
    }

    // 快捷动作的池子：列表（编辑、删除）+ 新建；编辑器就地展开
    void RenderSuperCustom()
    {
        var p = app.Store.Current.SuperPanel;
        var rows = new List<FrameworkElement>();
        FrameworkElement CustomRow(SuperCustomAction c)
        {
            var scenes = string.Join("、", new[] { (SuperScene.Text, Strings.Settings_Super_SceneText), (SuperScene.File, Strings.Settings_Super_SceneFile), (SuperScene.Home, Strings.Settings_Super_SceneHome) }.Where(x => c.Scenes.HasFlag(x.Item1)).Select(x => x.Item2));
            return ListRow(ListRowIcon(SuperActionIcon.Create(SuperActionCatalog.CustomGlyph(c), c.IconPath, 16, IconProto.Foreground)), Text(c.Name, LabelProto), string.Format(Strings.Settings_Super_CustomRow, (object?)SuperActionCatalog.CustomDetail(c), (object?)scenes), false,
                IconButton("pencil", Strings.Common_Edit, () => EditSuperCustom(c, null)),
                IconButton("close", Strings.Settings_Super_DeleteCustom, () => { DeleteSuperCustom(c.Id); Render(); }));
        }
        foreach (var c in p.CustomActions.Where(c => c is not null && c.IsValid))
        {
            // 编辑中的那一条换成编辑器；收起时收回成这一条（按收起那一刻的设置现建，存过就是新名字）
            var id = c.Id;
            if (superDraft is { AddTo: null } d && d.Id == id) { rows.Add(Reveal("super-custom", [SuperCustomEditor(d)], () => CustomRow(app.Store.Current.SuperPanel.CustomActions.FirstOrDefault(x => x?.Id == id) ?? c))); continue; }
            rows.Add(Appear(SuperActionIds.CustomPrefix + id, CustomRow(c)));
        }
        // 「新建」那一行：满了换成说明（存完一条正好满了时，编辑器收回成说明）
        FrameworkElement Add() => app.Store.Current.SuperPanel.CustomActions.Length >= SuperPanelSettings.MaxCustomActions
            ? AddRow(Text(Strings.Settings_Super_CustomFull, DescProto))
            : AddRow(Button(Strings.Settings_Super_NewCustom, "plus", () => EditSuperCustom(null, null)));
        rows.Add(superDraft is { AddTo: null, Id: null } fresh ? Reveal("super-custom", [SuperCustomEditor(fresh)], Add) : Add());
        DesignEditor("super-custom", () => superDraft is { AddTo: null, Id: null }, () => EditSuperCustom(null, null), "super-custom", () => superDraft = null, () => SaveDesignCustom());
        Group(Strings.Settings_Super_Custom, rows.ToArray(), Strings.Settings_Super_CustomDescription);
    }

    // 删除快捷动作：从池子、三个场景、程序规则里一起去掉
    void DeleteSuperCustom(string id)
    {
        var refId = SuperActionIds.CustomPrefix + id;
        if (superDraft?.Id == id) superDraft = null;
        SaveSuper(x => x.WithRules(x.Rules.Select(r => r with { Actions = [.. r.Actions.Where(a => a != refId)] })) with
        {
            CustomActions = [.. x.CustomActions.Where(c => c is not null && c.Id != id)],
            Actions = x.Actions?.Where(a => a != refId).ToArray(),
            FileActions = x.FileActions?.Where(a => a != refId).ToArray(),
            HomeTools = x.HomeTools?.Where(a => a != refId).ToArray(),
        });
    }

    static readonly string[] SuperGlyphs = ["keyboard", "globe", "external", "folder", "terminal", "code", "search", "translate", "link", "mail", "music", "note"];

    FrameworkElement SuperCustomEditor(SuperDraft d)
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(14, 14, 14, 14) };
        panel.Children.Add(FormLine(Strings.Settings_Super_CustomKind, Choices([(SuperCustomAction.SendKeys, Strings.Settings_Super_KindKeys), (SuperCustomAction.Open, Strings.Settings_Super_KindOpen)], d.Kind, v => { d.Kind = v; d.Error = null; Render(); })));
        if (d.Kind == SuperCustomAction.SendKeys)
        {
            // 一个或依次几个组合键（同手势的「快捷键」，允许单键），最多 4 个
            var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            for (int i = 0; i <= d.Keys.Count && i < SuperCustomAction.MaxKeys; i++)
            {
                if (i == d.Keys.Count && d.Keys.Count > 0) break;
                int at = i;
                var box = new HotkeyBox(at < d.Keys.Count ? d.Keys[at] : new Settings.Hotkey(KeyModifiers.None, 0), SmallProto, KbdProto, FillProto.Background, FillProto.BorderBrush, Accent()) { Use = HotkeyUse.SendKeysAction };
                TrackRecording(box);
                box.Changed += (_, v) => { if (at < d.Keys.Count) d.Keys[at] = v; else d.Keys.Add(v); d.Error = null; };
                keys.Children.Add(box);
            }
            if (d.Keys.Count is > 0 and < SuperCustomAction.MaxKeys) keys.Children.Add(IconButton("plus", Strings.Settings_Gestures_AddChord, () => { d.Keys.Add(new Settings.Hotkey(KeyModifiers.None, 0)); Render(); }));
            if (d.Keys.Count > 1) keys.Children.Add(IconButton("close", Strings.Settings_Gestures_RemoveChord, () => { d.Keys.RemoveAt(d.Keys.Count - 1); Render(); }));
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(keys);
            stack.Children.Add(Text(Strings.Settings_Super_KeysDescription, DescProto));
            panel.Children.Add(FormLine(Strings.Settings_Super_CustomKeys, stack));
        }
        else
        {
            var target = Field(Strings.Settings_Gestures_OpenPlaceholder, 300);
            target.Text = d.Target;
            target.TextChanged += (_, _) => d.Target = target.Text.Trim();
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(Wrap(target));
            line.Children.Add(Button(Strings.Common_ChooseFile, "doc", async () =>
            {
                string? path;
                try { path = await FolderPicker.PickFileAsync(SettingsWindow, null); }
                catch (Exception e) { app.ReportFailure(Strings.Common_ChooseFile, e); return; }
                if (path != null) { d.Target = path; if (d.Name.Length == 0) d.Name = Path.GetFileNameWithoutExtension(path); Render(); }
            }));
            line.Children.Add(Button(Strings.Common_ChooseFolder, "folder", async () =>
            {
                string? path;
                try { path = await FolderPicker.PickFolderAsync(SettingsWindow, null, null); }
                catch (Exception e) { app.ReportFailure(Strings.Common_ChooseFolder, e); return; }
                if (path != null) { d.Target = path; if (d.Name.Length == 0) d.Name = Path.GetFileName(path.TrimEnd('\\')); Render(); }
            }));
            panel.Children.Add(FormLine(Strings.Settings_Super_CustomTarget, line));
            var args = Field(Strings.Settings_Super_ArgumentsPlaceholder, 300);
            args.Text = d.Arguments;
            args.TextChanged += (_, _) => d.Arguments = args.Text;
            var argStack = new StackPanel { Spacing = 4 };
            argStack.Children.Add(Wrap(args));
            argStack.Children.Add(Text(Strings.Settings_Super_ScriptDirectory, DescProto));
            argStack.Children.Add(Text(Strings.Settings_Super_VariablesDescription, DescProto));
            panel.Children.Add(FormLine(Strings.Settings_Super_CustomArguments, argStack));
        }
        var name = Field(Strings.Settings_Super_CustomNamePlaceholder, 200);
        name.MaxLength = SuperCustomAction.MaxName;
        name.Text = d.Name;
        name.TextChanged += (_, _) => d.Name = name.Text;
        panel.Children.Add(FormLine(Strings.Common_Name, Wrap(name)));
        // 图标：一排常用图标，没选时按种类给默认（发快捷键 keyboard、网址 globe、文件夹 folder）
        var glyphs = new WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
        foreach (var g in SuperGlyphs)
        {
            var glyph = g;
            var b = IconButton(glyph, Strings.Settings_Super_CustomIcon, () => { d.Glyph = d.Glyph == glyph ? "" : glyph; Render(); });
            if (d.Glyph == glyph) { b.Background = SelectedProto.Background; b.BorderBrush = Accent(); b.BorderThickness = new Thickness(1); }
            glyphs.Children.Add(b);
        }
        panel.Children.Add(FormLine(Strings.Settings_Super_CustomIcon, glyphs));
        var external = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
        var preview = new SuperCustomAction("", d.Name, d.Glyph, d.Kind) { Target = d.Target };
        external.Children.Add(SuperActionIcon.Create(SuperActionCatalog.CustomGlyph(preview), d.IconPath, 20, IconProto.Foreground));
        external.Children.Add(Button(Strings.Settings_Super_PickIcon, "folder", async () =>
        {
            try
            {
                string filter = string.Join(";", SuperCustomAction.IconExtensions.Select(ext => "*" + ext));
                var selected = await FolderPicker.PickFileAsync(SettingsWindow, [(Strings.Settings_Super_ExternalIcon, filter)]);
                if (selected == null) return;
                var path = SuperCustomAction.NormalizeIconPath(selected);
                if (path != null && new FileInfo(path) is { Exists: true, Length: > 0 and <= SuperCustomAction.MaxIconBytes })
                { d.IconPath = path; d.Error = null; }
                else d.Error = Strings.Settings_Super_IconInvalid;
            }
            catch (Exception e) { app.ReportFailure(Strings.Settings_Super_PickIcon, e); }
            Render();
        }));
        if (d.IconPath != null)
            external.Children.Add(Button(Strings.Settings_Super_ClearIcon, "close", () => { d.IconPath = null; d.Error = null; Render(); }));
        panel.Children.Add(FormLine(Strings.Settings_Super_ExternalIcon, external));
        // 出现在：三个场景多选，至少一个
        var scenes = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var (flag, label) in new[] { (SuperScene.Text, Strings.Settings_Super_SceneText), (SuperScene.File, Strings.Settings_Super_SceneFile), (SuperScene.Home, Strings.Settings_Super_SceneHome) })
        {
            bool on = d.Scenes.HasFlag(flag);
            scenes.Children.Add(ToggleChip(label, null, on, on && (d.Scenes & ~flag) == SuperScene.None, v => d.Scenes = v ? d.Scenes | flag : d.Scenes & ~flag));
        }
        panel.Children.Add(FormLine(Strings.Settings_Super_CustomScenes, scenes));
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foot.Children.Add(Button(Strings.Common_Save, "check", () => SaveSuperDraft(d)));
        foot.Children.Add(Button(Strings.Common_Cancel, null, () => Collapse("super-custom", () => { superDraft = null; Render(); })));
        if (d.Error != null) foot.Children.Add(Status(false, d.Error));
        panel.Children.Add(FormLine("", foot));
        return panel;
    }

    // 目标里有变量时只能是 http / https 网址（任务 184「OpenTarget 模板」：不让选中的文字决定打开哪个程序）
    static bool HasTemplateVariable(string s) => s.Contains("{text}", StringComparison.Ordinal) || s.Contains("{url_text}", StringComparison.Ordinal) || s.Contains("{path}", StringComparison.Ordinal) || s.Contains("{paths}", StringComparison.Ordinal);

    void SaveSuperDraft(SuperDraft d)
    {
        var name = d.Name.Trim();
        var keys = d.Keys.Where(k => k.VirtualKey != 0).ToArray();
        var target = d.Target.Trim().Trim('"');
        d.Error = name.Length == 0 ? Strings.Settings_Super_NameRequired
            : d.Kind == SuperCustomAction.SendKeys && keys.Length == 0 ? Strings.Settings_Super_KeysRequired
            : d.Kind == SuperCustomAction.Open && target.Length == 0 ? Strings.Settings_Super_TargetRequired
            : d.Kind == SuperCustomAction.Open && HasTemplateVariable(target) && !(target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? Strings.Settings_Super_TargetVariables
            : null;
        if (d.Error != null) { Render(); return; }
        var id = d.Id ?? SuperActionCatalog.NewCustomId();
        var action = new SuperCustomAction(id, name, d.Glyph, d.Kind)
        {
            IconPath = d.IconPath,
            Keys = d.Kind == SuperCustomAction.SendKeys ? keys : [],
            Target = d.Kind == SuperCustomAction.Open ? target : null,
            Arguments = d.Kind == SuperCustomAction.Open && d.Arguments.Trim().Length > 0 ? d.Arguments.Trim() : null,
            SceneNames = SuperCustomAction.NamesOf(d.Scenes),
        };
        var refId = SuperActionIds.CustomPrefix + id;
        var addTo = d.AddTo;
        SaveSuperAll(s =>
        {
            var p = s.SuperPanel;
            var pool = p.CustomActions.Where(c => c is not null).ToList();
            int at = pool.FindIndex(c => c.Id == id);
            if (at >= 0) pool[at] = action; else pool.Add(action);
            // 不再放得进的场景里去掉；从某个场景下新建的，加进那个场景（还有空位时）
            string[]? Fix(string[]? list, IEnumerable<string> current, SuperScene scene, int max)
            {
                if (!d.Scenes.HasFlag(scene)) return list?.Where(a => a != refId).ToArray();
                if (addTo != scene) return list;
                var l = current.ToList();
                if (!l.Contains(refId) && l.Count < max) l.Add(refId);
                return [.. l];
            }
            return p with
            {
                CustomActions = [.. pool],
                Actions = Fix(p.Actions, p.TextActionIds(s.Ai.Actions.Select(a => a.Id)), SuperScene.Text, SuperPanelSettings.MaxActions),
                FileActions = Fix(p.FileActions, p.FileActionIds, SuperScene.File, SuperPanelSettings.MaxFileActions),
                HomeTools = Fix(p.HomeTools, p.HomeToolIds, SuperScene.Home, SuperPanelSettings.MaxHomeTools),
            };
        });
        bool added = d.Id is null;
        Collapse("super-custom", () => { superDraft = null; if (added) appearing.Add(refId); Render(); });
    }

    // ---------------- 按程序规则（184：吸收老的「在以下程序中不触发」） ----------------
    // 一行一个程序：分段「禁用 / 追加动作」，追加时右边的箭头展开专属动作（已添加的小片点击移除，下面是可添加的，最多 4 个）。新添加的程序默认禁用（同老表、同手势）

    string? superRuleOpen;   // 展开的程序（完整路径）

    void RenderSuperRules()
    {
        var p = app.Store.Current.SuperPanel;
        var rows = new List<FrameworkElement>();
        foreach (var rule in p.Rules)
        {
            var r = rule;
            bool prepend = r.Mode == SuperProgramRule.Prepend;
            var names = r.Actions.Select(id => SuperActionCatalog.Resolve(id, app.Store.Current, SuperScene.None)?.Name).OfType<string>().ToList();
            string sub = !prepend ? Strings.Settings_Super_RuleDisabled
                : names.Count == 0 ? Strings.Settings_Super_RuleNoActions : string.Format(Strings.Settings_Super_RuleActions, (object?)string.Join("、", names));
            var mode = Seg([(SuperProgramRule.Disable, Strings.Common_Disable), (SuperProgramRule.Prepend, Strings.Settings_Super_RulePrepend)], r.Mode, v =>
            {
                SaveSuperRule(r.Program, x => x with { Mode = v });
                if (v == SuperProgramRule.Prepend) { superRuleOpen = r.Program; revealKey = "super-rule"; }
                // 展开着改成「停用」：先收起再重建（PANE-62 排查，原来动作选择一帧消失）
                else if (string.Equals(superRuleOpen, r.Program, StringComparison.OrdinalIgnoreCase)) { Collapse("super-rule", () => { superRuleOpen = null; Render(); }); return; }
                Render();
            });
            var tools = new List<FrameworkElement> { mode };
            bool open = prepend && string.Equals(superRuleOpen, r.Program, StringComparison.OrdinalIgnoreCase);
            if (prepend)
            {
                var chevron = new PaneIcon { Glyph = "chev-r", Width = 14, Height = 14, Rotation = open ? 90 : 0, CenterPoint = new System.Numerics.Vector3(7, 7, 0) };
                var b = IconButton("chev-r", Strings.Settings_Super_RuleEdit, () =>
                {
                    if (open) Collapse("super-rule", () => { superRuleOpen = null; Render(); });
                    else { superRuleOpen = r.Program; revealKey = "super-rule"; Render(); }
                });
                b.Content = chevron;
                tools.Add(b);
            }
            tools.Add(IconButton("close", Strings.Common_Remove, () => { SaveSuper(x => x.WithRules(x.Rules.Where(y => !string.Equals(y.Program, r.Program, StringComparison.OrdinalIgnoreCase)))); Render(); }));
            rows.Add(ListRow("app", Path.GetFileNameWithoutExtension(r.Program), sub, false, tools.ToArray()));
            if (open) rows.Add(Reveal("super-rule", [SuperRuleEditor(r)]));
        }
        rows.Add(AddRow(Button(Strings.Settings_Super_AddProgram, "plus", async () =>
        {
            if (await PickProgram() is not { } exe) return;
            SaveSuper(x => x.Rules.Any(r => string.Equals(r.Program, exe, StringComparison.OrdinalIgnoreCase)) ? x : x.WithRules([.. x.Rules, new SuperProgramRule(exe, SuperProgramRule.Disable)]));
            Render();
        })));
        Group(Strings.Settings_Super_Rules, rows.ToArray(), Strings.Settings_Super_RulesDescription);
    }

    void SaveSuperRule(string program, Func<SuperProgramRule, SuperProgramRule> change) =>
        SaveSuper(x => x.WithRules(x.Rules.Select(r => string.Equals(r.Program, program, StringComparison.OrdinalIgnoreCase) ? change(r) : r)));

    FrameworkElement SuperRuleEditor(SuperProgramRule r)
    {
        var s = app.Store.Current;
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(14, 10, 14, 12) };
        bool full = r.Actions.Length >= SuperPanelSettings.MaxRuleActions;
        // 已添加的（点击移除）
        var added = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var id in r.Actions)
        {
            if (SuperActionCatalog.Resolve(id, s, SuperScene.None) is not { } info) continue;
            var x = id;
            added.Children.Add(ToggleChip(info.Name, info.Glyph, true, false, _ => SaveSuperRule(r.Program, y => y with { Actions = [.. y.Actions.Where(a => a != x)] }), SuperActionIcon.Create(info.Glyph, info.IconPath, 14, SmallStrongProto.Foreground)));
        }
        if (added.Children.Count == 0) added.Children.Add(Text(Strings.Settings_Super_RuleEmpty, DescProto));
        panel.Children.Add(FormLine(Strings.Settings_Super_RuleAdded, added));
        // 可添加的：三个场景的候选去重；开满 4 个时变灰
        var candidates = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var info in new[] { SuperScene.Text, SuperScene.File, SuperScene.Home }.SelectMany(sc => SuperActionCatalog.Candidates(s, sc)).DistinctBy(a => a.Id).Where(a => !r.Actions.Contains(a.Id)))
        {
            var x = info.Id;
            var chip = ToggleChip(info.Name, info.Glyph, false, false, _ => { if (!full) SaveSuperRule(r.Program, y => y with { Actions = [.. y.Actions, x] }); }, SuperActionIcon.Create(info.Glyph, info.IconPath, 14, SmallProto.Foreground));
            if (full) chip.Opacity = 0.4;
            candidates.Children.Add(chip);
        }
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(candidates);
        stack.Children.Add(Text(full ? Strings.Settings_Super_RuleFull : Strings.Settings_Super_RuleAvailableDescription, DescProto));
        panel.Children.Add(FormLine(Strings.Settings_Super_RuleAvailable, stack));
        return panel;
    }

    void SaveSuper(Func<SuperPanelSettings, SuperPanelSettings> change) =>
        app.Store.Save(app.Store.Current with { SuperPanel = change(app.Store.Current.SuperPanel) });

    // 改超级面板时要读 AI 预设动作（默认列表由它生成）
    void SaveSuperAll(Func<PaneSettings, SuperPanelSettings> change) =>
        app.Store.Save(app.Store.Current with { SuperPanel = change(app.Store.Current) });

    // 文件对话框跳转（2026-11-01，046，用户：Ctrl+G 也要能在设置里调）。两个组合键只在「打开 / 另存为」对话框在前台时注册，
    // 所以不和启动器、剪贴板的全局热键比较，只防两个互相重复；被占用的提示来自服务上次注册的结果。关掉总开关时其余各项变灰（同超级面板）
    // 两个快捷键行：文件对话框分区和快捷键页共用。总开关（046）挪到「能力」页（055）
    FrameworkElement[] FolderJumpHotkeyRows()
    {
        var f = app.Store.Current.FolderJump;
        var problem = app.FolderJump?.HotkeyProblem;
        // 任务 196：两个键都能清除（存「明确不设」），和默认不同时给「恢复默认」；清除了的显示「+ 设置」
        List<FrameworkElement> Controls(string id, Settings.Hotkey value, Settings.Hotkey other, Settings.Hotkey def, Func<FolderJumpSettings, Settings.Hotkey?, FolderJumpSettings> save)
        {
            var list = new List<FrameworkElement>();
            if (value.IsUnset && startGlobalRecording != id) list.Add(Button(Strings.Common_Settings, "plus", () => { startGlobalRecording = id; Render(); }));
            else
            {
                var box = Hotkey(value.IsUnset ? new(KeyModifiers.None, 0) : value, other, h => SaveFolderJump(x => save(x, h == def ? null : h)));
                if (startGlobalRecording == id) box.Loaded += (_, _) => { if (startGlobalRecording == id) { startGlobalRecording = null; box.Record(); } };
                list.Add(box);
                if (!value.IsUnset) list.Add(ClearButton(id));
            }
            if (value != def) list.Add(RestoreDefaultButton(id, def));
            return list;
        }
        var jump = Controls("folder-jump", f.Jump, f.Menu, FolderJumpSettings.DefaultJump, (x, h) => x with { JumpHotkey = h });
        var menu = Controls("folder-menu", f.Menu, f.Jump, FolderJumpSettings.DefaultMenu, (x, h) => x with { MenuHotkey = h });
        var jumpDesc = f.Jump.IsUnset ? UnsetText("folder-jump") : Strings.Settings_FolderJump_CurrentFolderDescription;
        var menuDesc = f.Menu.IsUnset ? UnsetText("folder-menu") : Strings.Settings_FolderJump_ChooseFolderDescription;
        return [problem != null ? Row(Strings.Settings_FolderJump_CurrentFolder, Strings.Settings_Hotkey_ConflictDescription, [Status(false, problem), .. jump])
                                : Row(Strings.Settings_FolderJump_CurrentFolder, jumpDesc, jump),
                Row(Strings.Common_ChooseFolder, menuDesc, menu)];
    }

    void RenderFolderJump()
    {
        var f = app.Store.Current.FolderJump;
        var auto = Switch(f.AutoJump, v => SaveFolderJump(x => x with { AutoJump = v }));
        var recent = Switch(f.ShowRecent, v => SaveFolderJump(x => x with { ShowRecent = v }));
        // 047（用户：开了三个资源管理器，Ctrl+G 只跳其中一个）：默认跳最近用过的那个（同 Listary），想自己挑的改成弹菜单
        var many = Seg([("recent", Strings.Settings_FolderJump_Recent), ("menu", Strings.Settings_FolderJump_Menu)], f.MenuWhenMany ? "menu" : "recent", v => SaveFolderJump(x => x with { MenuWhenMany = v == "menu" }));
        Group(Strings.Settings_FolderJump_Hotkeys, FolderJumpHotkeyRows());
        // 对话框搜索（2026-11-23，issue 81）：总开关关掉时下面两行变灰
        var bar = Switch(f.SearchBar, v => { SaveFolderJump(x => x with { SearchBar = v }); Later(); });
        var enter = Seg([("open", Strings.Settings_DialogSearch_EnterOpen), ("fill", Strings.Settings_DialogSearch_EnterFill)], f.OpenOnEnter ? "open" : "fill", v => SaveFolderJump(x => x with { OpenOnEnter = v == "open" }));
        var byType = Switch(f.FilterByType, v => SaveFolderJump(x => x with { FilterByType = v }));
        Enable(enter, f.SearchBar); Enable(byType, f.SearchBar);
        Group(Strings.Settings_DialogSearch,
            Row(Strings.Settings_DialogSearch_Show, Strings.Settings_DialogSearch_ShowDescription, bar),
            Row(Strings.Settings_DialogSearch_Enter, Strings.Settings_DialogSearch_EnterDescription, enter),
            Row(Strings.Settings_DialogSearch_Filter, Strings.Settings_DialogSearch_FilterDescription, byType));
        Group(Strings.Settings_FolderJump_Behavior,
            Row(Strings.Settings_FolderJump_MultipleWindows, f.MenuWhenMany ? Strings.Settings_FolderJump_MultipleMenuDescription : Strings.Settings_FolderJump_MultipleRecentDescription, many),
            Row(Strings.Settings_FolderJump_Automatic, Strings.Settings_FolderJump_AutomaticDescription, auto),
            Row(Strings.Settings_FolderJump_ShowRecent, Strings.Settings_FolderJump_ShowRecentDescription, recent));
    }

    void SaveFolderJump(Func<FolderJumpSettings, FolderJumpSettings> change) =>
        app.Store.Save(app.Store.Current with { FolderJump = change(app.Store.Current.FolderJump) });

    // 选一个程序（.exe），返回完整路径（引擎按完整路径匹配）
    async Task<string?> PickProgram()
    {
        try { return await FolderPicker.PickFileAsync(SettingsWindow, [(Strings.Common_FilterPrograms, "*.exe")]); }   // 原生选择框（146）
        catch (Exception e) { app.ReportFailure(Strings.Common_ChooseFile, e); return null; }
    }
}
