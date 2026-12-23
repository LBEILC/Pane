// 设置窗口：能力（055）（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
using Pane.Localization;
using System.Reflection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    // ================= 能力（055，原型 settings.js renderModules） =================

    // 每块能力：名字、图标、一句话说明，以及和别的能力搭配时多出来的用法（软依赖）
    static (string Name, string Glyph, string Desc, (string Other, string Text)[] Links) ModuleCopy(string id) => id switch
    {
        ModuleIds.Launcher => (Strings.Common_Launcher, "search", Strings.Module_Launcher_Description,
            [(ModuleIds.Ai, Strings.Module_Launcher_WithAi), (ModuleIds.Clipboard, Strings.Module_Launcher_WithClipboard)]),
        // 应用库（2026-12-09，任务 196）：和启动器共用应用索引
        ModuleIds.AppLibrary => (Strings.Module_AppLibrary_Name, "app", Strings.Module_AppLibrary_Description,
            [(ModuleIds.Launcher, Strings.Module_AppLibrary_WithLauncher)]),
        ModuleIds.Clipboard => (Strings.Common_Clipboard, "clipboard", Strings.Module_Clipboard_Description,
            [(ModuleIds.Ai, Strings.Module_Clipboard_WithAi), (ModuleIds.Launcher, Strings.Module_Clipboard_WithLauncher)]),
        ModuleIds.Gestures => (Strings.Module_Gestures_Name, "gesture", Strings.Module_Gestures_Description, []),
        ModuleIds.SuperPanel => (Strings.Common_SuperPanel, "pointer", Strings.Module_SuperPanel_Description,
            [(ModuleIds.Ai, Strings.Module_Super_WithAi), (ModuleIds.Rename, Strings.Module_Super_WithRename)]),
        ModuleIds.Ai => ("AI", "ai", Strings.Module_Ai_Description, []),
        // 翻译（2026-12-09 从 AI 拆出，任务 196）：AI 只是可选的翻译服务之一，所以是软依赖
        ModuleIds.Translation => (Strings.Common_Translate, "translate", Strings.Module_Translation_Description,
            [(ModuleIds.Ai, Strings.Module_Translation_WithAi), (ModuleIds.Screenshot, Strings.Module_Translation_WithScreenshot)]),
        ModuleIds.FolderJump => (Strings.Module_FolderJump_Name, "folder", Strings.Module_FolderJump_Description, []),
        ModuleIds.Rename => (Strings.Common_Rename, "pencil", Strings.Module_Rename_Description,
            [(ModuleIds.Launcher, Strings.Module_Rename_FromLauncher), (ModuleIds.SuperPanel, Strings.Module_Rename_FromSuper)]),
        ModuleIds.PowerTimer => (Strings.Module_PowerTimer_Name, "timer", Strings.Module_PowerTimer_Description,
            [(ModuleIds.Launcher, Strings.Module_PowerTimer_WithLauncher)]),
        ModuleIds.Words => (Strings.Module_Words_Name, "words", Strings.Module_Words_Description,
            [(ModuleIds.Clipboard, Strings.Module_Words_WithClipboard), (ModuleIds.Launcher, Strings.Module_Words_WithLauncher)]),
        // JSON 工具（issue 135）：默认停用
        ModuleIds.Json => (Strings.Module_Json_Name, "braces", Strings.Module_Json_Description,
            [(ModuleIds.Clipboard, Strings.Module_Json_WithClipboard), (ModuleIds.Launcher, Strings.Module_Json_WithLauncher), (ModuleIds.SuperPanel, Strings.Module_Json_WithSuper)]),
        ModuleIds.Memo => (Strings.Memo_Title, "note", Strings.Module_Memo_Description,
            [(ModuleIds.Launcher, Strings.Module_Memo_WithLauncher), (ModuleIds.Clipboard, Strings.Module_Memo_WithClipboard)]),
        ModuleIds.Screenshot => (Strings.Screenshot_Title, "scissors", Strings.Module_Screenshot_Description,
            [(ModuleIds.Ai, Strings.Module_Screenshot_WithAi), (ModuleIds.Clipboard, Strings.Module_Screenshot_WithClipboard)]),
        // Pane 云（2026-11-24 开卖放出）：账号、云同步、会员下载算一项，规则见 docs/cloud.md「总体」
        ModuleIds.Cloud => (Strings.Module_Cloud_Name, "cloud", Strings.Module_Cloud_Description,
            [(ModuleIds.Clipboard, Strings.Module_Cloud_WithClipboard), (ModuleIds.Launcher, Strings.Module_Cloud_WithLauncher)]),
        // Agent 接口（任务 200，2026-12-17 放出）：默认停用
        ModuleIds.Agent => (Strings.Module_Agent_Name, "terminal", Strings.Module_Agent_Description,
            [(ModuleIds.Clipboard, Strings.Module_Agent_WithClipboard), (ModuleIds.Memo, Strings.Module_Agent_WithMemo)]),
        _ => (id, "app", "", []),   // 以后加的能力还没配文案时：至少能开关
    };

    // 能力页列出哪些：隐藏的不列
    static bool Listed(ModuleInfo m) => !m.Hidden;

    string? moduleConfirm;   // 停用前要先确认的那块能力（剪贴板替换着 Win+V 时）

    // ---- 就地更新（PANE-110，issue #137）----
    // 拨开关不再整页重建：原来拨一下导航马上整组重建（新项没上色，约 0.3 秒里图标、文字颜色不对），
    // 开关播完再把正文整页拆掉重建，看着一闪、字没了一下。现在照原型（settings.js setModule）：
    // 卡片的开 / 关样子（图标块透明度、标题颜色）马上跟着变；搭配说明、出错 / 待重启 / 停用确认行和导航增减
    // 等开关动画播完再改，而且只改变了的那几行，其余控件原样留着。主题、语言变了仍走整页重建。
    sealed class CapParts(PaneSwitch toggle, Border tile, TextBlock title, StackPanel body)
    {
        public readonly PaneSwitch Toggle = toggle;
        public readonly Border Tile = tile;
        public readonly TextBlock Title = title;
        public readonly StackPanel Body = body;   // 前两项是标题行和一句话说明，后面是会变的行（Keys 和它一一对应）
        public bool On;
        public string[] Keys = [];
        public Storyboard? Tone;
    }
    const int CapFixedRows = 2;
    readonly Dictionary<string, CapParts> capCards = [];
    readonly Dictionary<string, bool> capPending = [];   // 拨了开关、宿主还没改完的那几块：卡片先照用户的选择显示
    StackPanel? capGroup;
    TextBlock? capNote;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? modulesTimer;

    // 演示回放可以换上假状态（SettingsView.ModulesPreview.cs）；平时就是宿主的状态
    ModuleState CapState(string id) => designModuleStates.TryGetValue(id, out var s) ? s : app.Modules.StateOf(id);
    bool CapOn(string id) => capPending.TryGetValue(id, out var v) ? v : CapState(id).Enabled;

    // 能力状态变了（可能在后台线程）：等开关动画播完再增减导航、更新卡片
    void OnModulesChanged(object? sender, string id) => DispatcherQueue.TryEnqueue(() => ModulesLater());

    void ModulesLater()
    {
        if (modulesTimer is null)
        {
            modulesTimer = DispatcherQueue.CreateTimer();
            modulesTimer.IsRepeating = false;
            modulesTimer.Tick += OnModulesTick;
        }
        modulesTimer.Stop();
        // 一次改动会连着报好几项（连带停用的、出错的）：攒 30 毫秒一起改
        modulesTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(30, MotionHold.Remaining + 16));
        modulesTimer.Start();
    }

    void OnModulesTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (MotionHold.Remaining > 0) { ModulesLater(); return; }
        var shown = navItems.Select(i => (Section)i.Tag).ToList();
        if (!sections.Where(Visible).SequenceEqual(shown))
        {
            var was = current;
            BuildNav();
            // 正在看的分区所属的能力被停用了：BuildNav 已经换回「能力」页，整页建一次
            if (!ReferenceEquals(current, was)) { Render(resetScroll: true); return; }
        }
        // 别的分区（联动入口跟着能力变）照旧整页重建
        if (!RefreshModules()) Later(0);
    }

    // 「能力」页还在显示、卡片和能力一一对得上：就地更新，返回 true；否则交给整页重建
    bool RefreshModules()
    {
        if (current.Id != "modules" || capGroup is null || !ReferenceEquals(capGroup.Parent, Body)) return false;
        var list = app.Modules.Modules.Where(Listed).ToList();
        if (list.Count != capCards.Count || list.Any(m => !capCards.ContainsKey(m.Id))) return false;
        foreach (var info in list) UpdateCap(info, capCards[info.Id], animate: true);
        if (capNote != null) capNote.Text = ModulesNote(list);
        return true;
    }

    string ModulesNote(List<ModuleInfo> list) => list.All(m => !CapOn(m.Id)) ? Strings.Settings_Modules_NoneNote : Strings.Settings_Modules_Note;

    void RenderModules()
    {
        capCards.Clear();
        var catalog = app.Modules;
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12, Margin = new Thickness(0, 8, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var list = catalog.Modules.Where(Listed).ToList();
        for (int i = 0; i < list.Count; i++)
        {
            if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var card = CapCard(list[i]);
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            grid.Children.Add(card);
        }
        var group = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        group.Children.Add(grid);
        capNote = new TextBlock { Text = ModulesNote(list), Margin = new Thickness(2, 10, 2, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground };
        group.Children.Add(capNote);
        capGroup = group;
        Body.Children.Add(group);
    }

    // 能力卡片（组件库 .cap）：图标块 + 名字 + 开关；一句话说明；搭配用法；出错 / 待重启 / 停用确认
    FrameworkElement CapCard(ModuleInfo info)
    {
        var (name, glyph, desc, _) = ModuleCopy(info.Id);
        bool on = CapOn(info.Id);
        var tile = new Border
        {
            Width = PaneTokens.ControlMd, Height = PaneTokens.ControlMd, CornerRadius = PaneTokens.RadiusControl,
            Background = SelectedProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1), Opacity = on ? 1 : 0.4,
            Child = new PaneIcon { Glyph = glyph, Width = 17, Height = 17, Foreground = LabelProto.Foreground },
        };
        var title = Text(name, LabelProto);
        title.FontWeight = FontWeights.SemiBold;
        if (!on) title.Foreground = SmallProto.Foreground;
        var toggle = Switch(on, v => SetModule(info.Id, v));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, string.Format(Strings.Module_Enable, (object?)name));
        var head = new Grid { ColumnSpacing = 10, MinHeight = PaneTokens.ControlMd };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(tile);
        Grid.SetColumn(title, 1); head.Children.Add(title);
        toggle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggle, 2); head.Children.Add(toggle);

        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(head);
        body.Children.Add(new TextBlock { Text = desc, TextWrapping = TextWrapping.Wrap, LineHeight = 18, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = SmallProto.Foreground });
        var parts = new CapParts(toggle, tile, title, body) { On = on };
        capCards[info.Id] = parts;
        UpdateCap(info, parts, animate: false);
        return new Border
        {
            CornerRadius = RowsProto.CornerRadius, Background = RowsProto.Background, BorderBrush = RowsProto.BorderBrush, BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12, 12, 12), Child = body,
        };
    }

    // 卡片跟上当前状态：开关、开 / 关的样子，以及会变的那几行（只换内容变了的行，没变的控件原样留着）
    void UpdateCap(ModuleInfo info, CapParts parts, bool animate)
    {
        var state = CapState(info.Id);
        bool on = CapOn(info.Id);
        if (parts.Toggle.IsOn != on) parts.Toggle.IsOn = on;   // 停用确认时弹回「开」、连带停用的跟着关，都有滑动
        CapTone(parts, on, animate);
        var rows = CapRows(info, state);
        var keys = rows.Select(r => r.Key).ToArray();
        if (keys.SequenceEqual(parts.Keys)) return;
        var old = new Dictionary<string, UIElement>();
        for (int i = 0; i < parts.Keys.Length; i++) old.TryAdd(parts.Keys[i], parts.Body.Children[CapFixedRows + i]);
        while (parts.Body.Children.Count > CapFixedRows) parts.Body.Children.RemoveAt(parts.Body.Children.Count - 1);
        foreach (var (key, make) in rows) parts.Body.Children.Add(old.Remove(key, out var kept) ? kept : make());
        parts.Keys = keys;
    }

    // 卡片里会变的行：键相同就是同一行（内容一样），换的时候原样留用
    List<(string Key, Func<UIElement> Make)> CapRows(ModuleInfo info, ModuleState state)
    {
        var rows = new List<(string, Func<UIElement>)>();
        foreach (var (other, text) in ModuleCopy(info.Id).Links)
        {
            var line = CapOn(other) ? text : text + string.Format(Strings.Module_PartnerOff, (object?)ModuleCopy(other).Name);
            rows.Add(("link:" + line, () => CapLine("link", line, false)));
        }
        // 启动器和超级面板都停用时，批量重命名改从托盘菜单打开
        if (info.Id == ModuleIds.Rename && !CapOn(ModuleIds.Launcher) && !CapOn(ModuleIds.SuperPanel))
            rows.Add(("tray", () => CapLine("link", Strings.Module_Rename_FromTray, false)));
        if (state.Status == ModuleStatus.Failed && state.Problem is { Length: > 0 } problem)
            rows.Add(("failed:" + problem, () => CapLine("warn", problem, true)));
        if (state.Status == ModuleStatus.RestartPending)
        {
            var note = state.Problem ?? Strings.Module_RestartPending;
            rows.Add(("restart:" + note, () => CapLine("warn", note, true)));
            rows.Add(("restart-button", () => Button(Strings.Common_RestartNow, "refresh", app.Restart)));
        }
        if (moduleConfirm == info.Id)
        {
            bool cloud = info.Id == ModuleIds.Cloud;
            rows.Add(("confirm-note", () => CapLine("warn", cloud ? Strings.Module_CloudDisableNote : Strings.Module_ClipboardRestoresWinV, true)));
            rows.Add(("confirm-buttons", () =>
            {
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0) };
                buttons.Children.Add(Button(cloud ? Strings.Common_Disable : Strings.Module_DisableAndRestore, null, () => ConfirmModuleOff(info.Id)));
                buttons.Children.Add(Button(Strings.Common_Cancel, null, () => { moduleConfirm = null; ModulesLater(); }));
                return buttons;
            }));
        }
        return rows;
    }

    // 开 / 关的样子：图标块 1 ↔ 0.4、标题主文字色 ↔ 次要文字色，--dur-normal 平滑过渡（原型 ui/cap.css）
    void CapTone(CapParts parts, bool on, bool animate)
    {
        if (parts.On == on) return;
        parts.On = on;
        parts.Tone?.Stop();
        parts.Tone = null;
        double to = on ? 1 : 0.4, from = parts.Tile.Opacity;
        var brush = on ? LabelProto.Foreground : SmallProto.Foreground;
        double ms = GlassParameters.Token("PaneDurNormal") * app.Glass.Current.MotionSpeed;
        var start = parts.Title.Foreground as SolidColorBrush;
        parts.Tile.Opacity = to;
        if (!animate || ms <= 0 || start is null || brush is not SolidColorBrush target) { parts.Title.Foreground = brush; return; }
        var p = ((string)GlassParameters.Resource("PaneEaseSmooth")).Split(',').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        KeySpline Spline() => new() { ControlPoint1 = new Point(p[0], p[1]), ControlPoint2 = new Point(p[2], p[3]) };
        var time = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms));
        var board = new Storyboard();
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame { KeyTime = time, Value = to, KeySpline = Spline() });
        Storyboard.SetTarget(fade, parts.Tile);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(fade);
        // 标题换成临时画刷过渡颜色，播完换回主题画刷
        var temp = new SolidColorBrush(start.Color);
        parts.Title.Foreground = temp;
        var tint = new ColorAnimationUsingKeyFrames { EnableDependentAnimation = true };
        tint.KeyFrames.Add(new SplineColorKeyFrame { KeyTime = time, Value = target.Color, KeySpline = Spline() });
        Storyboard.SetTarget(tint, temp);
        Storyboard.SetTargetProperty(tint, "Color");
        board.Children.Add(tint);
        board.Completed += (_, _) =>
        {
            if (!ReferenceEquals(parts.Tone, board)) return;
            parts.Tone = null;
            parts.Title.Foreground = brush;
        };
        parts.Tone = board;
        board.Begin();
    }

    FrameworkElement CapLine(string glyph, string text, bool warn)
    {
        var line = new Grid { ColumnSpacing = 5 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new PaneIcon { Glyph = glyph, Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0),
            Foreground = warn ? PaneTokens.Warning : DescProto.Foreground });
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 18, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = warn ? SmallProto.Foreground : DescProto.Foreground };
        Grid.SetColumn(t, 1);
        line.Children.Add(t);
        return line;
    }

    void SetModule(string id, bool enable)
    {
        var change = app.Modules.Preview(id, enable);
        // 停用会先恢复系统设置（剪贴板替换着 Win+V）：卡片里先说明，用户点「停用并恢复」才执行；开关播完弹回去
        if (change.RestoresSystemSetting) { moduleConfirm = id; ModulesLater(); return; }
        // 登录状态下停用 Pane 云：说明停止同步、登录和数据密钥保留（docs/cloud.md「总体」）
        if (!enable && id == ModuleIds.Cloud && app.Account?.State == AccountState.SignedIn) { moduleConfirm = id; ModulesLater(); return; }
        moduleConfirm = null;
        capPending[id] = enable;
        // 卡片的开 / 关样子马上跟着开关变（原型 setModule 里 pane-cap.on）；其余等开关播完
        if (capCards.TryGetValue(id, out var parts)) CapTone(parts, enable, animate: true);
        _ = ApplyModule(change);
    }

    // 停用确认里点「停用并恢复」/「停用」：开关马上滑到关、确认行收起，再让宿主执行
    void ConfirmModuleOff(string id)
    {
        moduleConfirm = null;
        capPending[id] = false;
        ModulesLater();
        _ = ApplyModule(app.Modules.Preview(id, false));
    }

    async Task ApplyModule(ModuleChange change)
    {
        try { await app.Modules.ApplyAsync(change, CancellationToken.None); }
        catch (Exception) { /* 宿主把失败记在能力状态里（Failed + 原因），卡片会显示 */ }
        capPending.Remove(change.Id);
        ModulesLater();
    }
}
