// 超级面板按场景变（设计负责人，148，issue 88，2026-11-26 用户定；docs/design.md「超级面板按场景变」，原型 ui/super.js showDialog / showHome）。
// 选中文件、选中文字照旧（SuperView.xaml.cs）；这里是另外两种：
// - 文件对话框在前台：文件夹列表。开着的资源管理器在前、最近用过的在后，各有小标题；最多 8 行，↑ ↓ 选、1～8 / Enter / 点一下跳过去。
// - 没选中、读不到：常用面板。常用应用 4 × 2（1～8 直接开）+ 小工具与快捷入口（184 起按设置排，默认剪贴板、截图、新建备忘录、文件搜索、启动器，
//   可加自定义的发快捷键 / 打开，最多 8 个、一排 4 个）；格子之间 ← → ↑ ↓ 走。
//   常用应用多于 8 个时分页（Issue #127，原型 ui/super.js flipTo / homeWheel）：每页 4 × 2、格子区固定两行高，下面页码点；
//   滚轮 / 触控板 / 点页码点 / ← → 走过页边时横着滑到相邻一页；1～8 只管当前页的应用；每次呼出停在第一页。
//   读不到（管理员窗口、超时、剪贴板被占用）时顶上一行小字说明；没选中、程序不给读不写。
using Pane.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.System;

namespace Pane.Views;

public sealed partial class SuperView
{
    enum Scene { Selection, Dialog, Home }
    Scene scene;
    readonly SlidingHighlight sceneHighlight;
    readonly List<(FrameworkElement Element, Func<Task> Run)> sceneItems = [];
    int sceneSelected;
    int appCount;   // 当前页的应用个数（不分页时就是全部）
    // 常用应用分页（Issue #127）：全部应用、当前页、页数；格子区（裁切）和页码点；滚轮攒的量和触控板一次轻扫的锁
    List<(string Id, string Name, string? Icon)> homeApps = [];
    int homePage, homePages = 1;
    Grid? pagesHost;
    PanePager? pager;
    double wheelAcc;
    long wheelLast;
    bool wheelLocked;
    const int PerPage = SuperPanelSettings.AppsPerPage;
    const double PageWidth = 336, PageHeight = 152;   // 4 × 84、2 × 76

    /// <summary>
    /// 常用面板的小工具和「添加」（148）：clipboard / screenshot（截图，2026-11-27）/ memo（新建一条）/ files（文件窗口）/ launcher / settings（设置 → 超级面板）。
    /// 面板先收起，宿主再打开对应的窗口。
    /// </summary>
    public event Action<string>? OpenTool;

    /// <summary>
    /// 宿主按场景选按键接管方式（148）：选中文件、选中文字用 <see cref="PanelKeyMode.Super"/>，文件夹列表和常用面板用 <see cref="PanelKeyMode.SuperGrid"/>。
    /// 在 <see cref="SetSelection"/> 之后、显示之前读。
    /// </summary>
    public PanelKeyMode KeyMode => selection is { } s && (s.Files is { Count: > 0 } || s.Dialog is null && !string.IsNullOrWhiteSpace(s.Text))
        ? (RowsKeyModeReady && TwoRows(s) ? PanelKeyMode.SuperRows : PanelKeyMode.Super) : PanelKeyMode.SuperGrid;

    /// <summary>
    /// 原生按键接管认得 <see cref="PanelKeyMode.SuperRows"/> 了没有（184）：工程阶段 B 接好后由宿主在启动时置 true。
    /// 没接好时两排也用 <see cref="PanelKeyMode.Super"/>：不激活打开时 ↑ ↓ 和 7～9 不归面板管，← → 照样能走到每一个。
    /// </summary>
    public static bool RowsKeyModeReady { get; set; } = true;

    // 动作折成两排了没有（选中文字 7 个起，选中文件 5 个起）
    static bool TwoRows(SelectionResult s) => s.Files is { Count: > 0 }
        ? SuperActionCatalog.Effective(Host.Store.Current, SuperScene.File, s.Program, Available).Count > 4
        : SuperActionCatalog.Effective(Host.Store.Current, SuperScene.Text, s.Program, Available).Count > SuperPanelSettings.ActionsPerRow;

    // 设计预览：PANE_DESIGN_SELECTION=dialog
    static readonly FileDialogInfo DemoDialog = new(0, 0, 0, 0, 0, true, false, true, null, null, false, "记事本");   // 不翻译：演示数据
    // PANE_DESIGN_ARKE=1 / first 加上 Arke 组（199，见 FolderJumpSample.Compose）
    static readonly IReadOnlyList<FolderJumpEntry> DemoFolders = Pane.DesignData.FolderJumpSample.Compose(   // 不翻译：演示数据
    [
        new(@"D:\工作\汇报", "汇报", FolderJumpSource.Explorer),
        new(@"C:\Users\你\Downloads", "下载", FolderJumpSource.Explorer),
    ],
    [
        new(@"D:\项目\Pane\src", "src", FolderJumpSource.Arke),
        new(@"D:\素材\字体", "字体", FolderJumpSource.Arke),
    ],
    [
        new(@"D:\项目\Pane\docs", "docs", FolderJumpSource.Recent),
        new(@"E:\照片\2026", "2026", FolderJumpSource.Recent),
        new(@"D:\个人\账本", "账本", FolderJumpSource.Recent),
    ]);

    static App Host => (App)Application.Current;

    void SetScene(Scene value)
    {
        scene = value;
        bool sel = value == Scene.Selection;
        ActionsArea.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        SceneArea.Visibility = sel ? Visibility.Collapsed : Visibility.Visible;
        DialogHead.Visibility = value == Scene.Dialog ? Visibility.Visible : Visibility.Collapsed;
        NoteText.Visibility = Visibility.Collapsed;
        if (sel) return;
        QuoteBox.Visibility = FileBox.Visibility = AutoBox.Visibility = LongBox.Visibility = ResultArea.Visibility = Visibility.Collapsed;
        autoRun?.Cancel();
        autoMode = false;
        files = null;
        selectionTarget = null;
        showVersion++;
        sceneItems.Clear();
        sceneHighlight.Hide();
        sceneSelected = -1;
    }

    // ---------------- 文件对话框：文件夹列表 ----------------

    void ShowDialogScene(FileDialogInfo d)
    {
        SetScene(Scene.Dialog);
        var kind = d.FoldersOnly ? Strings.Files_DialogFolder : d.Save ? Strings.Files_DialogSave : Strings.Files_DialogOpen;
        DialogText.Text = d.AppName is { Length: > 0 } app ? string.Format(Strings.Files_DialogTarget, (object?)kind, (object?)app) : string.Format(Strings.Files_DialogTargetNoApp, (object?)kind);
        IReadOnlyList<FolderJumpEntry> entries;
        try { entries = ReferenceEquals(d, DemoDialog) ? DemoFolders : Host.FolderJump?.Entries() ?? []; }
        catch (Exception) { entries = []; }
        var list = new StackPanel();
        FolderJumpSource? last = null;
        foreach (var entry in entries.Take(8))
        {
            if (entry.Source != last)
            {
                last = entry.Source;
                list.Children.Add(new TextBlock { Text = FolderJumpView.GroupTitle(entry.Source), Padding = new Thickness(10, 8, 10, 4),
                    FontFamily = Text3Proto.FontFamily, FontSize = Text3Proto.FontSize, Foreground = Text3Proto.Foreground, CharacterSpacing = 20 });
            }
            var row = FolderRow(entry, sceneItems.Count + 1);
            var path = entry.Path;
            AddSceneItem(row, async () =>
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                if (Host.FolderJump is not { } jump || d.Dialog == 0) return;
                try { await jump.JumpAsync(d.Dialog, path, CancellationToken.None); }
                catch (Exception e) { Host.ReportFailure(Strings.FolderJump_JumpAction, e); }
            });
            list.Children.Add(row);
        }
        if (sceneItems.Count == 0)
            list.Children.Add(new TextBlock { Text = Strings.FolderJump_Empty, Padding = new Thickness(10, 14, 10, 14), TextWrapping = TextWrapping.Wrap,
                FontFamily = Text2Proto.FontFamily, FontSize = Text2Proto.FontSize, Foreground = Text3Proto.Foreground });
        SceneHost.Children.Clear();
        SceneHost.Children.Add(list);
        FinishScene();
    }

    // 一行：文件夹图标 18、名字 md、完整路径 xs text-3，右边数字键帽
    Grid FolderRow(FolderJumpEntry entry, int number)
    {
        var row = new Grid { Height = 44, Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 12, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new PaneIcon { Glyph = "folder", Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center, Foreground = Text2Proto.Foreground });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = entry.Name, LineHeight = 20, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Text1Proto.FontFamily, FontSize = Text1Proto.FontSize, Foreground = Text1Proto.Foreground });
        text.Children.Add(new TextBlock { Text = entry.Path, LineHeight = 15, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Text3Proto.FontFamily, FontSize = Text3Proto.FontSize, Foreground = Text3Proto.Foreground });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var cap = new Border
        {
            MinWidth = 18, Height = 18, Padding = new Thickness(4, 0, 4, 0), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
            Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = number.ToString(System.Globalization.CultureInfo.InvariantCulture), FontFamily = Text3Proto.FontFamily, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Text3Proto.Foreground },
        };
        Grid.SetColumn(cap, 2);
        row.Children.Add(cap);
        return row;
    }

    // ---------------- 常用面板 ----------------

    void ShowHomeScene(SelectionFailure failure)
    {
        SetScene(Scene.Home);
        // 确定读不到才说明：管理员窗口（Elevated）、剪贴板被别的程序占着（ClipboardUnavailable），这两种根本没法读，选没选都一样。
        // 没选中（Empty）、程序不给读（Unsupported）、超时（Timeout）不写：没选中时复制拿不到新内容，往往就表现为超时，
        // 和真的没选分不清（2026-12-10 用户：没选文字时呼出，顶上出「读取超时」没必要）
        string? note = failure switch
        {
            SelectionFailure.Elevated => Strings.SuperPanel_SelectionPermission,
            SelectionFailure.ClipboardUnavailable => Strings.SuperPanel_ClipboardUnavailable,
            _ => null,
        };
        NoteText.Text = note ?? "";
        NoteText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;

        var grid = new Grid();
        for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        var apps = HomeApps();
        homeApps = apps;
        homePage = 0;   // 每次呼出都停在第一页：1～8 对应的总是同一批，不用先看是第几页
        homePages = Math.Max(1, (apps.Count + PerPage - 1) / PerPage);
        wheelAcc = 0;
        wheelLocked = false;
        pagesHost = null;
        pager = null;
        bool paged = homePages > 1;
        if (paged)
        {
            // 分页：格子区固定两行高（最后一页不满也不变矮）、裁切，两页叠在同一格里横着滑；下面一排页码点
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            pagesHost = new Grid { Width = PageWidth, Height = PageHeight, Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, PageWidth, PageHeight) } };
            Grid.SetColumnSpan(pagesHost, 4);
            grid.Children.Add(pagesHost);
            var page = HomePage(0);
            pagesHost.Children.Add(page.Grid);
            foreach (var item in page.Items) AddSceneItem(item.Element, item.Run);
            appCount = page.Items.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            pager = new PanePager(Text3Proto.Foreground, Text1Proto.Foreground, n => string.Format(Strings.SuperPanel_Page, n));
            pager.Set(homePages, 0, animate: false);
            pager.Picked += p => FlipTo(p);
            Grid.SetRow(pager, 1);
            Grid.SetColumnSpan(pager, 4);
            grid.Children.Add(pager);
            grid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);   // 空白处（分隔线、页码点两边）也接滚轮
            grid.PointerWheelChanged += OnHomeWheel;
        }
        appCount = paged ? appCount : apps.Count;
        int rowIndex = 0;
        for (int i = 0; !paged && i < apps.Count; i++)
        {
            if (i % 4 == 0) { grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); rowIndex = grid.RowDefinitions.Count - 1; }
            var (id, name, icon) = apps[i];
            var tile = AppTile(name, icon);
            Grid.SetRow(tile, rowIndex);
            Grid.SetColumn(tile, i % 4);
            grid.Children.Add(tile);
            AddSceneItem(tile, LaunchApp(id));
        }
        if (apps.Count == 0)
        {
            // 一个常用应用都没有：一行说明 + 胶囊「添加」（打开设置 → 超级面板）
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var empty = new Grid { Height = 52, Padding = new Thickness(10, 0, 6, 0), ColumnSpacing = 10 };
            empty.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            empty.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            empty.Children.Add(new TextBlock { Text = Strings.SuperPanel_HomeSetup, VerticalAlignment = VerticalAlignment.Center, FontFamily = Text2Proto.FontFamily, FontSize = Text2Proto.FontSize, Foreground = Text3Proto.Foreground });
            var add = new Button { Content = Strings.Common_Add, Height = PaneTokens.ControlSm, CornerRadius = new CornerRadius(PaneTokens.ControlSm / 2), VerticalAlignment = VerticalAlignment.Center };
            if (Application.Current.Resources.TryGetValue("PaneTextButton", out var style) && style is Style s) add.Style = s;
            add.Click += (_, _) => { CloseRequested?.Invoke(this, EventArgs.Empty); OpenTool?.Invoke("settings"); };
            Grid.SetColumn(add, 1);
            empty.Children.Add(add);
            Grid.SetColumnSpan(empty, 4);
            grid.Children.Add(empty);
        }
        // 小工具与快捷入口（184）：按设置排，前台程序有「追加」规则时它的专属动作在前；能力停用的不出现
        var tools = SuperActionCatalog.Effective(Host.Store.Current, SuperScene.Home, current.Program ?? DesignProgram, Available);
        if (tools.Count > 0)
        {
            // 分隔线（上下 6），小工具总从新的一行开始
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var line = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6), Background = FillProto.BorderBrush };
            Grid.SetRow(line, grid.RowDefinitions.Count - 1);
            Grid.SetColumnSpan(line, 4);
            grid.Children.Add(line);
            int r = grid.RowDefinitions.Count;
            for (int i = 0; i < tools.Count; i++)
            {
                // 一行 4 个，多了换行（184 起最多 8 个、两行）
                if (i % 4 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var info = tools[i];
                var tool = new StackPanel { Padding = new Thickness(2, 8, 2, 6), Spacing = 5, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                tool.Children.Add(SuperActionIcon.Create(info.Glyph, info.IconPath, 19, Text1Proto.Foreground));
                tool.Children.Add(new TextBlock { Text = info.Name, HorizontalAlignment = HorizontalAlignment.Center, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Text3Proto.FontFamily, FontSize = Text3Proto.FontSize, Foreground = Text1Proto.Foreground });
                // 分页时小工具不带数字（各页应用数不同，编号会跳）
                int number = sceneItems.Count + 1;
                ToolTipService.SetToolTip(tool, !paged && number <= 8 ? string.Format(Strings.SuperPanel_HomeNumber, info.Name, number) : info.Name);
                Grid.SetRow(tool, r + i / 4);
                Grid.SetColumn(tool, i % 4);
                grid.Children.Add(tool);
                AddSceneItem(tool, async () =>
                {
                    CloseRequested?.Invoke(this, EventArgs.Empty);
                    if (info.Custom is { } custom) await RunCustom(custom, info.Name, new SuperActionContext(null, [], current.SourceWindow));
                    else OpenTool?.Invoke(info.Id);
                });
            }
        }
        SceneHost.Children.Clear();
        SceneHost.Children.Add(grid);
        FinishScene();
        StartDesignFlip();
    }

    // 设计预览（只在演示模式）：PANE_DESIGN_SUPER_FLIP=毫秒（默认 900）自动来回翻页，录连续帧看翻页动效：
    // 往后翻走 ← → 的路子（选中这一页最后一个再按 →），往前翻走滚轮 / 页码点的路子（FlipTo）。面板收起时停
    Microsoft.UI.Dispatching.DispatcherQueueTimer? designFlip;
    Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object>? designFlipTick;
    void StartDesignFlip()
    {
        StopDesignFlip();
        if (homePages < 2 || Environment.GetEnvironmentVariable("PANE_DEMO") != "1" || Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_FLIP") is not { Length: > 0 } flip) return;
        bool forward = true;
        designFlip = DispatcherQueue.CreateTimer();
        designFlip.Interval = TimeSpan.FromMilliseconds(int.TryParse(flip, out var ms) && ms >= 300 ? ms : 900);
        designFlipTick = (_, _) =>
        {
            if (forward && homePage == homePages - 1) forward = false;
            else if (!forward && homePage == 0) forward = true;
            if (forward) { SceneSelect(appCount - 1, animate: false); HomeStep(1); }
            else FlipTo(homePage - 1);
        };
        designFlip.Tick += designFlipTick;
        designFlip.Start();
    }
    void StopDesignFlip()
    {
        if (designFlip is null) return;
        designFlip.Stop();
        designFlip.Tick -= designFlipTick;   // 计时器不参与引用跟踪，不退订会把视图留住（设计说明「视图回收」）
        designFlip = null;
        designFlipTick = null;
    }

    Func<Task> LaunchApp(string id) => async () =>
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        if (Host.AppLauncher is not { } launcher) return;
        try { await launcher.LaunchAsync(id, CancellationToken.None); }
        catch (Exception e) { Host.ReportFailure(Strings.Common_Open, e); }
    };

    // 分页时的一页：4 × 2 的格子（两行固定 76 高），第 page 页的应用
    (Grid Grid, List<(FrameworkElement Element, Func<Task> Run)> Items) HomePage(int page)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Top };
        for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        for (int r = 0; r < 2; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(76) });
        var items = new List<(FrameworkElement, Func<Task>)>();
        foreach (var (i, (id, name, icon)) in homeApps.Skip(page * PerPage).Take(PerPage).Index())
        {
            var tile = AppTile(name, icon);
            Grid.SetRow(tile, i / 4);
            Grid.SetColumn(tile, i % 4);
            grid.Children.Add(tile);
            items.Add((tile, LaunchApp(id)));
        }
        ElementCompositionPreview.SetIsTranslationEnabled(grid, true);
        return (grid, items);
    }

    // 翻到第 page 页：旧页往外、新页从另一边滑进来（--dur-normal + --ease-smooth，格子区裁切）；连着翻时还没滑完的旧页直接拿掉。
    // select 给了就选中新页的那一格（← → 走过页边）；没给（滚轮、页码点）时停在同一个位置：原来选中第几格还选第几格（新页没那么多就选最后一个），选中小工具的不动
    bool FlipTo(int page, int? select = null)
    {
        if (pagesHost is null || homePages < 2 || page < 0 || page >= homePages || page == homePage) return false;
        int dir = page > homePage ? 1 : -1, oldCount = appCount, was = sceneSelected;
        while (pagesHost.Children.Count > 1) pagesHost.Children.RemoveAt(0);
        var old = (Grid)pagesHost.Children[0];
        var next = HomePage(page);
        pagesHost.Children.Add(next.Grid);
        sceneItems.RemoveRange(0, oldCount);
        sceneItems.InsertRange(0, next.Items);
        foreach (var item in next.Items) HookSceneItem(item.Element);
        appCount = next.Items.Count;
        homePage = page;
        pager?.Set(homePages, page);
        // 先按新页的最终位置摆好高亮（高亮按布局位置算，不受滑动的平移影响），再开始滑
        next.Grid.UpdateLayout();
        int to = select ?? (was < 0 ? -1 : was < oldCount ? Math.Min(was, appCount - 1) : appCount + (was - oldCount));
        if (to >= 0) SceneSelect(Math.Min(to, sceneItems.Count - 1));
        double speed = Host.Glass.Current.MotionSpeed;
        var duration = TimeSpan.FromMilliseconds(Math.Max(1, GlassParameters.Token("PaneDurNormal") * speed));
        var outVisual = ElementCompositionPreview.GetElementVisual(old);
        var inVisual = ElementCompositionPreview.GetElementVisual(next.Grid);
        var c = outVisual.Compositor;
        var ease = PaneSwitch.Ease(c, "PaneEaseSmooth");
        var batch = c.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        var leave = c.CreateVector3KeyFrameAnimation();
        leave.InsertKeyFrame(1, new System.Numerics.Vector3((float)(-dir * PageWidth), 0, 0), ease);
        leave.Duration = duration;
        outVisual.StartAnimation("Translation", leave);
        inVisual.Properties.InsertVector3("Translation", new System.Numerics.Vector3((float)(dir * PageWidth), 0, 0));
        var enter = c.CreateVector3KeyFrameAnimation();
        enter.InsertKeyFrame(0, new System.Numerics.Vector3((float)(dir * PageWidth), 0, 0));
        enter.InsertKeyFrame(1, System.Numerics.Vector3.Zero, ease);
        enter.Duration = duration;
        inVisual.StartAnimation("Translation", enter);
        batch.End();
        var host = pagesHost;
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() => host.Children.Remove(old));
        return true;
    }

    // 滚轮：鼠标滚一格（120 的整数倍）翻一页，往下 / 往右是下一页；触控板的细小滚动攒够半格才翻，翻过一次后要等这一下滑动停住
    // （160 ms 没有新的滚动）才能再翻：一次轻扫只翻一页，惯性不会一路翻到底。第一页往上、最后一页往下不动
    void OnHomeWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (scene != Scene.Home || homePages < 2) return;
        e.Handled = true;
        var props = e.GetCurrentPoint((UIElement)sender).Properties;
        int delta = props.MouseWheelDelta;
        if (delta == 0) return;
        // 竖着滚轮往上（正）是上一页；横着（触控板左右扫、横向滚轮）往右（正）是下一页
        double forward = props.IsHorizontalMouseWheel ? delta : -delta;
        long now = Environment.TickCount64;
        bool quiet = now - wheelLast > 160;
        wheelLast = now;
        if (Math.Abs(delta) % 120 == 0) { wheelLocked = false; wheelAcc = 0; FlipTo(homePage + Math.Sign(forward)); return; }
        if (quiet) { wheelLocked = false; wheelAcc = 0; }
        if (wheelLocked) return;
        wheelAcc += forward;
        if (Math.Abs(wheelAcc) < 60) return;
        FlipTo(homePage + Math.Sign(wheelAcc));
        wheelLocked = true;
        wheelAcc = 0;
    }

    // ← →：照原来的顺序一格一格走（会绕回）；分页时从这一页最后一个应用往右翻到下一页的第一个，从第一个往左翻到上一页的最后一个
    void HomeStep(int dir)
    {
        int i = sceneSelected;
        if (homePages > 1 && dir > 0 && i == appCount - 1 && FlipTo(homePage + 1, 0)) return;
        if (homePages > 1 && dir < 0 && i == 0 && FlipTo(homePage - 1, PerPage - 1)) return;
        SceneSelect(i + dir);
    }

    // 设置里的常用应用（SuperPanelSettings.Apps），按应用目录换成名字和图标；找不到的跳过。设计预览 PANE_DESIGN_SUPER_APPS=1 用目录前 8 个、=all（演示模式）用整个目录（看分页）
    List<(string Id, string Name, string? Icon)> HomeApps()
    {
        Dictionary<string, AppIconInfo> catalog;
        try { catalog = Host.AppIcons.Apps().GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First()); }
        catch (Exception) { catalog = []; }
        IEnumerable<string> ids = Host.Store.Current.SuperPanel.Apps ?? [];
        var design = Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_APPS");
        if (design == "all" && Environment.GetEnvironmentVariable("PANE_DEMO") == "1" || design == "1" && !ids.Any()) ids = catalog.Keys;
        return [.. ids.Where(catalog.ContainsKey).Select(id => (id, catalog[id].Name, catalog[id].Icon)).Take(design == "1" ? PerPage : SuperPanelSettings.MaxApps)];
    }

    // 应用格子：高 76，图标 36（没有图标文件时用占位图块）、名字 xs 一行
    StackPanel AppTile(string name, string? icon)
    {
        var tile = new StackPanel { Height = 76, Padding = new Thickness(4, 10, 4, 0), Spacing = 6, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        FrameworkElement image = icon != null && System.IO.File.Exists(icon)
            ? new Image { Width = 36, Height = 36, Stretch = Stretch.Uniform, Source = new BitmapImage { DecodePixelWidth = 36, DecodePixelType = DecodePixelType.Logical, UriSource = new Uri(icon) } }
            : new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(9), Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
                Child = new PaneIcon { Glyph = "app", Width = 20, Height = 20, Foreground = Text1Proto.Foreground } };
        image.HorizontalAlignment = HorizontalAlignment.Center;
        tile.Children.Add(image);
        tile.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            FontFamily = Text3Proto.FontFamily, FontSize = Text3Proto.FontSize, Foreground = Text1Proto.Foreground });
        ToolTipService.SetToolTip(tile, name);
        return tile;
    }

    // ---------------- 选中、执行、按键 ----------------

    void AddSceneItem(FrameworkElement element, Func<Task> run)
    {
        sceneItems.Add((element, run));
        HookSceneItem(element);
    }

    // 序号现查：常用应用翻页时当前页的应用整批换掉，后面小工具的序号跟着变
    void HookSceneItem(FrameworkElement element)
    {
        int IndexOf() => sceneItems.FindIndex(x => ReferenceEquals(x.Element, element));
        element.PointerEntered += (_, _) => { int index = IndexOf(); if (index >= 0 && index != sceneSelected) SceneSelect(index); };
        element.Tapped += (_, _) => { int index = IndexOf(); if (index >= 0) _ = SceneRun(index); };
    }

    void FinishScene()
    {
        UpdateLayout();
        if (sceneItems.Count > 0) SceneSelect(0, animate: false);
        RequestHeight();
    }

    void SceneSelect(int index, bool animate = true)
    {
        if (sceneItems.Count == 0) return;
        sceneSelected = (index % sceneItems.Count + sceneItems.Count) % sceneItems.Count;
        sceneHighlight.MoveTo(sceneItems[sceneSelected].Element, animate);
    }

    async Task SceneRun(int index)
    {
        if (index < 0 || index >= sceneItems.Count) return;
        SceneSelect(index);
        await sceneItems[index].Run();
    }

    // 常用面板 ↑ ↓：在应用格子和小工具之间按列走；文件夹列表一行一行走（不回绕）
    void SceneVertical(int dir)
    {
        int n = sceneItems.Count, i = Math.Max(0, sceneSelected);
        if (n == 0) return;
        if (scene == Scene.Dialog) { if (i + dir >= 0 && i + dir < n) SceneSelect(i + dir); return; }
        // 小工具也按一行 4 个排（截图加进来以后可能两行）
        int appRows = (appCount + 3) / 4, tools = n - appCount, toolRows = (tools + 3) / 4;
        int row = i < appCount ? i / 4 : appRows + (i - appCount) / 4, col = i < appCount ? i % 4 : (i - appCount) % 4;
        int to = row + dir;
        if (to < 0 || to >= appRows + toolRows) return;
        SceneSelect(to < appRows ? Math.Min(to * 4 + col, appCount - 1) : appCount + Math.Min((to - appRows) * 4 + col, tools - 1));
    }

    bool SceneKey(VirtualKey key, bool ctrl)
    {
        switch (key)
        {
            case VirtualKey.Left when scene == Scene.Home: HomeStep(-1); break;
            case VirtualKey.Right when scene == Scene.Home: HomeStep(1); break;
            case VirtualKey.Up: SceneVertical(-1); break;
            case VirtualKey.Down: SceneVertical(1); break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number8 when !ctrl:
            {
                int i = key - VirtualKey.Number1;
                // 分页时 1～8 只管当前页的应用，没有应用的空位不动（不分页时照旧：前八项，先应用后小工具）
                if (scene == Scene.Home && homePages > 1 && i >= appCount) break;
                _ = SceneRun(i);
                break;
            }
            case VirtualKey.Enter: _ = SceneRun(sceneSelected); break;
            case VirtualKey.Escape: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return false;
        }
        return true;
    }
}
