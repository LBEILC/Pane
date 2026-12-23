using Pane.Localization;
// 超级面板逻辑（设计负责人）。交互照原型 app.js「超级面板」，另加键盘：
// ←/→ 选动作、1~6 直接执行、Enter 执行（有结果时 = 粘贴替换选中文字）、Ctrl+C 复制结果、Ctrl+R 重新生成、Esc 关闭。
// 功能自定义（184，PANE-41，docs/specs/184）：动作按设置排（SuperActionCatalog），选中文字 7～12 个时折两排，↑ ↓ 在两排之间走（同一列，第二排短时落到最后一个），
// 1～9 直接执行（10～12 用方向键）；自定义动作（发快捷键、打开）面板先收起再交给 ISelectionActions。
// 选中外文自动翻译（2026-10-30，原型 launcher.html #sp，设置 → AI 里打开）：弹出就翻、不防抖，单个单词也翻；
// 超过约 2000 字不自动翻，给「翻译」按钮；中文照旧。自动翻译时动作换成 复制译文 / 翻译窗口 / 问 AI / 总结 / 复制原文 / 搜索。
// Tab：到翻译窗口继续（自动翻译、翻译结果卡片时）。
// 选中的是文件（040）：动作换成 批量重命名 / 复制文件 / 复制路径 / 复制名称（每行一个），不自动翻译；184 起可在设置里增删排序，最多 8 个、一排 4 个。
using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views;

public sealed partial class SuperAction : INotifyPropertyChanged
{
    public SuperAction(string id, string name, string glyph, bool ai, double width = 56) { Id = id; Name = name; Glyph = glyph; IsAi = ai; ItemWidth = width; }
    /// <summary>格子宽：1～6 个各 56；7～12 个折两排，每排 ⌈n/2⌉ 个平分 336（4 个 84、5 个 67）；选中文件各 84（「批量重命名」放得下），一排 4 个。</summary>
    public double ItemWidth { get; }
    /// <summary>按设置来的动作（184）；自动翻译那一排、141 的「打开」没有。</summary>
    public SuperActionInfo? Info { get; init; }
    public string Id { get; }
    public string Name { get; }
    public string Glyph { get; }
    public FrameworkElement Icon => SuperActionIcon.Create(Glyph, Info?.IconPath, 19);
    public bool IsAi { get; }
    bool enabled = true;
    public bool Enabled { get => enabled; set { if (enabled == value) return; enabled = value; PropertyChanged?.Invoke(this, new(nameof(ItemOpacity))); } }
    public double ItemOpacity => enabled ? 1 : 0.4;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class SuperView : UserControl, IPanelView, IDisposable
{
    const string DemoSelection = "Glassmorphism relies on background blur, translucency and a subtle highlight border.";

    readonly IAiService ai;
    readonly ISelectionActions actions;
    readonly SlidingHighlight highlight;
    readonly List<SuperAction> auto;
    List<SuperAction> normal;   // 每次呼出按设置重建
    List<SuperAction> items;
    SelectionResult? selection;
    const int AutoLimit = 2000;
    CancellationTokenSource? autoRun;
    string autoResult = "";
    bool autoMode;

    /// <summary>到翻译窗口继续（带上选中的文字）。</summary>
    public event Action<string>? OpenTranslate;
    /// <summary>问 AI：打开对话窗口，选中的文字放进输入框，等你写问题。</summary>
    public event Action<string>? OpenChat;
    /// <summary>批量重命名：打开重命名窗口，带上选中的文件。</summary>
    public event Action<IReadOnlyList<string>>? OpenRename;
    /// <summary>
    /// 选中文字时的「分词」「备忘录」（184）：面板先收起，宿主打开分词窗口 / 用这段文字新建一条备忘录。参数：动作 Id（SuperActionIds.Words / Memo）、选中的文字。
    /// </summary>
    public event Action<string, string>? OpenToolWithText;
    IReadOnlyList<string>? files;
    int selected;
    bool activate;
    double lastHeight;

    public SuperView() : this(new AiSample(), new SelectionActionsSample()) { }

    public SuperView(IAiService ai, ISelectionActions actions)
    {
        this.ai = ai;
        this.actions = actions;
        InitializeComponent();
        normal = NormalActions(null);
        var summary = ai.Actions.FirstOrDefault(a => a.Id == "summary");
        auto = [new("copy-translation", Strings.SuperPanel_CopyTranslation, "paste", false), new("translate-window", Strings.SuperPanel_TranslateWindow, "external", false), new("ask", Strings.Launcher_AskAi, "ai", false),
            .. summary is null ? Array.Empty<SuperAction>() : [new SuperAction(summary.Id, summary.Name, summary.Glyph, true)],
            new("copy", Strings.SuperPanel_CopyOriginal, "clipboard", false), new("search", Strings.Common_Search, "globe", false)];
        items = normal;
        Actions.ItemsSource = items;
        highlight = new SlidingHighlight(ActionHighlightLayer);
        sceneHighlight = new SlidingHighlight(SceneHighlightLayer);
        Actions.PointerMoved += OnActionsPointerMoved;
        Actions.Tapped += OnActionsTapped;
        KeyDown += OnKeyDown;
        Root.SizeChanged += (_, _) => RequestHeight();
        Card.ContentGrew += (_, _) => RequestHeight();
    }

    // 能力开着才出现（AI 动作另看 AI 总开关，issue 8；055 起在「能力」页）
    static bool Available(string? module) => module is null || ModuleGate.On(module) && (module != ModuleIds.Ai || AiOptions.Enabled);

    // 设置 → 超级面板 →「选中文字」（184）：前台程序有「追加」规则时它的专属动作在前，再接通用列表，最多 12 个；认不出的、能力停用的跳过
    // 设计预览：PANE_DESIGN_SUPER_ACTIONS=all 时用全部候选（看两排），PANE_DESIGN_PROGRAM 指定前台程序（看程序规则）
    List<SuperAction> NormalActions(string? program)
    {
        var settings = Host.Store.Current;
        var list = Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_ACTIONS") == "all"
            ? SuperActionCatalog.Candidates(settings, SuperScene.Text).Where(a => Available(a.Module)).Take(SuperPanelSettings.MaxActions).ToList()
            : SuperActionCatalog.Effective(settings, SuperScene.Text, program ?? DesignProgram, Available);
        double width = CellWidth(list.Count, false);
        // AI 动作的 Id 用预设动作本身的 Id（AiRequest、结果卡片、PANE_DESIGN_RUN 都认它），其余用设置里的 Id
        return [.. list.Select(a => new SuperAction(a.IsAi ? a.Ai!.Id : a.Id, a.Name, a.Glyph, a.IsAi, width) { Info = a })];
    }

    List<SuperAction> FileActions(string? program)
    {
        var list = SuperActionCatalog.Effective(Host.Store.Current, SuperScene.File, program ?? DesignProgram, Available);
        return [.. list.Select(a => new SuperAction(a.Id, a.Name, a.Glyph, false, CellWidth(list.Count, true)) { Info = a })];
    }

    static string? DesignProgram => Environment.GetEnvironmentVariable("PANE_DEMO") == "1" ? Environment.GetEnvironmentVariable("PANE_DESIGN_PROGRAM") : null;

    const double RowWidth = 336;   // 360 - 两边内边距 12
    static double CellWidth(int count, bool files) =>
        files ? 84 : count <= SuperPanelSettings.ActionsPerRow ? 56 : Math.Floor(RowWidth / Math.Ceiling(count / 2.0));
    /// <summary>当前一排几个（由格子宽反推，自动翻译那一排也对）。</summary>
    int RowSize => items.Count == 0 ? 1 : Math.Max(1, (int)(RowWidth / items[0].ItemWidth + 0.01));

    /// <summary>宿主在显示面板之前调用（选区必须在面板抢走焦点之前读好）。</summary>
    public void SetSelection(SelectionResult result) => selection = result;

    // ---------------- IPanelView ----------------

    public Size PreferredSize => new(360, 140);
    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;
    public UIElement? DragRegion => null;

    public void OnShowing(PanelShowContext context)
    {
        activate = context.Activate;
        pointer.Rest();
        Card.Cancel();
        ResultArea.Visibility = Visibility.Collapsed;
        // 设计预览：PANE_DESIGN_SELECTION 指定选中文字（"-" 表示没读到）；宿主没给选区时用演示文字
        var preview = Environment.GetEnvironmentVariable("PANE_DESIGN_SELECTION");
        var sel = selection ?? (preview == "-" ? new SelectionResult(null, 0, SelectionFailure.Empty)
                              : preview == "elevated" ? new SelectionResult(null, 0, SelectionFailure.Elevated)
                              : preview == "dialog" ? new SelectionResult(null, 0, SelectionFailure.None) { Dialog = DemoDialog }
                              : preview == "files" ? new SelectionResult(null, 0, SelectionFailure.None) { Files = RenameSample.Photos }
                                              : new SelectionResult(string.IsNullOrEmpty(preview) ? DemoSelection : preview, 0, SelectionFailure.None));
        selection = null; // 每次呼出由宿主重新给
        current = sel;
        normal = NormalActions(sel.Program);
        files = sel.Files is { Count: > 0 } f ? f : null;
        // 按场景变（148）：选中文件 → 对话框 → 选中文字 → 常用面板
        if (files is null && sel.Dialog is { } dialogInfo) { ShowDialogScene(dialogInfo); return; }
        if (files is null && string.IsNullOrWhiteSpace(sel.Text)) { ShowHomeScene(sel.Failure); return; }
        SetScene(Scene.Selection);
        QuoteBox.Visibility = files is null ? Visibility.Visible : Visibility.Collapsed;
        FileBox.Visibility = files is null ? Visibility.Collapsed : Visibility.Visible;
        if (files is not null)
        {
            ShowFiles(files);
            StartAuto(null);
            SetItems(FileActions(sel.Program));   // 184：按设置排；批量重命名停用（055）时不出现
            foreach (var a in items) a.Enabled = true;
            highlight.Hide();
            selected = 0;
            UpdateLayout();
            Select(0);
            return;
        }
        var has = !string.IsNullOrWhiteSpace(sel.Text);
        QuoteText.Text = has ? sel.Text! : sel.Failure switch
        {
            SelectionFailure.Elevated => Strings.SuperPanel_SelectionPermission,
            SelectionFailure.Timeout => Strings.SuperPanel_SelectionTimeout,
            SelectionFailure.ClipboardUnavailable => Strings.SuperPanel_ClipboardUnavailable,
            _ => Strings.SuperPanel_SelectionEmpty,
        };
        QuoteText.Opacity = has ? 1 : 0.7;
        StartAuto(has ? sel.Text! : null);
        foreach (var a in items) a.Enabled = has;
        highlight.Hide();
        selected = 0;
        UpdateLayout();
        if (has) Select(0); // 没读到选区时动作全是灰的，不显示选中
        selectionTarget = null;
        if (has) _ = DetectSelection(sel.Text!, ++showVersion);
    }

    // 网址和路径（issue 71，任务 141）：选中的整段是网址或存在的路径时，「搜索」换成「打开」，不再交给搜索引擎
    OpenTarget? selectionTarget;
    int showVersion;
    async Task DetectSelection(string text, int version)
    {
        OpenTarget? target;
        try { target = await ((App)Application.Current).OpenTargets.DetectAsync(text, CancellationToken.None); }
        catch (Exception) { return; }
        if (target is null || version != showVersion || files is not null) return;
        int i = items.FindIndex(a => a.Id == "search");
        if (i < 0) return;
        selectionTarget = target;
        var glyph = target.Kind switch { OpenTargetKind.Url => "external", OpenTargetKind.Folder => "folder-open", _ => "doc" };
        var list = items.ToList();
        list[i] = new SuperAction("open", Strings.Common_Open, glyph, false) { Enabled = items[i].Enabled };
        SetItems(list);
        UpdateLayout();
        if (list[i].Enabled) Select(selected);
    }

    SelectionResult current = new(null, 0, SelectionFailure.Empty);

    // 文件头：第一项的类型决定图标和颜色；标题说「N 个文件」或「N 个文件和文件夹」；副标题前三个名字
    void ShowFiles(IReadOnlyList<string> list)
    {
        static bool IsFolder(string p) => System.IO.Directory.Exists(p);
        var first = list[0];
        var category = Services.Launcher.FileSearch.Category(System.IO.Path.GetFileName(first), IsFolder(first));
        var tile = Files.FileKinds.Brush(category);
        FileTile1.Background = FileTile2.Background = FileTile3.Background = tile;
        FileGlyph.Glyph = Files.FileKinds.Glyph(category);
        int folders = list.Take(200).Count(IsFolder);
        FileTitle.Text = list.Count == 1 ? System.IO.Path.GetFileName(first)
            : string.Format(folders == 0 ? Strings.SuperPanel_FileCount : folders == Math.Min(list.Count, 200) ? Strings.SuperPanel_FolderCount : Strings.SuperPanel_MixedCount, list.Count);
        FileNames.Text = list.Count == 1 ? System.IO.Path.GetDirectoryName(first) ?? ""
            : list.Count > 3 ? string.Format(Strings.SuperPanel_MoreNames, string.Join("、", list.Take(3).Select(System.IO.Path.GetFileName))) : string.Join("、", list.Take(3).Select(System.IO.Path.GetFileName));
    }

    async Task ExecuteFile(int index)
    {
        if (files is null || index < 0 || index >= items.Count) return;
        Select(index);
        var a = items[index];
        var id = a.Id;
        var list = files;
        CloseRequested?.Invoke(this, EventArgs.Empty);
        if (a.Info?.Custom is { } custom) { await RunCustom(custom, a.Name, new SuperActionContext(null, list, current.SourceWindow)); return; }
        if (id == SuperActionIds.Rename) { OpenRename?.Invoke(list); return; }
        try
        {
            if (id == SuperActionIds.CopyFiles) await actions.CopyFilesAsync(list, CancellationToken.None);   // PANE-31：同资源管理器 Ctrl+C
            else await actions.CopyAsync(string.Join(Environment.NewLine, id == SuperActionIds.CopyPath ? list : list.Select(p => System.IO.Path.GetFileName(p))), CancellationToken.None);
        }
        catch (Exception e) { Host.ReportFailure(a.Name, e); }
    }

    // 自定义动作（184）：面板已收起；服务还没实现（阶段 B 前）时提示「暂不可用」
    async Task RunCustom(SuperCustomAction custom, string name, SuperActionContext context)
    {
        try
        {
            if (custom.Kind == SuperCustomAction.SendKeys) await actions.SendKeysAsync(custom.Keys, context.Window, CancellationToken.None);
            else await actions.OpenCustomAsync(custom, context, CancellationToken.None);
        }
        catch (NotSupportedException) { Host.ReportFailure(name, new NotSupportedException(Strings.SuperPanel_ActionNotReady)); }
        catch (Exception e) { Host.ReportFailure(name, e); }
    }

    public void OnShown()
    {
        if (activate) Focus(FocusState.Programmatic);
        // 设计预览：PANE_DESIGN_RUN 指定一开始就执行的动作（如 translate），截图看结果卡片
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_RUN") is { Length: > 0 } run && items.FindIndex(a => a.Id == run) is var i and >= 0) _ = Execute(i);
    }

    public void OnHidden() { Card.Cancel(); autoRun?.Cancel(); StopDesignFlip(); }

    // 永久销毁时由宿主调用（GlassPanel.Dispose，055 起能力停用、二级窗口关闭都会销毁视图）。
    // 不能只靠 Unloaded：内容岛直接释放时它不一定来。退订常驻对象的事件、停计时器、取消任务、释放附着的合成视觉
    public void Dispose() { OnHidden(); Card.Release(); highlight.Dispose(); sceneHighlight.Dispose(); Actions.ItemsSource = null; }

    // ---------------- 自动翻译 ----------------

    static Settings.AiSettings AiOptions => ((App)Application.Current).Store.Current.Ai;
    static ITranslationService? Translator => ((App)Application.Current).Translator;

    void StartAuto(string? text)
    {
        autoRun?.Cancel();
        autoResult = "";
        AutoBox.Visibility = LongBox.Visibility = Visibility.Collapsed;
        // 设计预览：PANE_DESIGN_AUTO=1 不管设置都当打开
        // 2026-12-09 起看「翻译」能力和统一翻译服务（任务 196）：选了在线翻译时 AI 停用也能自动翻译；服务没接上（阶段 B 前）时照旧走 AI
        bool on = ModuleGate.On(ModuleIds.Translation) && AiOptions.AutoTranslateSelection || Environment.GetEnvironmentVariable("PANE_DESIGN_AUTO") == "1";
        var translator = Translator;
        bool ready = translator?.Status == TranslationStatus.Ready;
        autoMode = on && text is not null && ready && !Languages.IsChinese(text) && text.Trim().Length > 0;
        if (autoMode && text!.Length > AutoLimit)
        {
            autoMode = false;
            LongText.Text = string.Format(Strings.SuperPanel_AutoTranslateTooLong, (object?)(text.Length));
            LongBox.Visibility = Visibility.Visible;
        }
        SetItems(autoMode ? auto : normal);
        if (!autoMode) return;
        var target = Languages.AutoTarget(text!, AiOptions.TranslateTarget);
        var by = translator!.Current.Name;   // 署名：在线服务商名或翻译模型名
        AutoDirection.Text = $"{Languages.Detect(text!)} → {Languages.NameOf(target)}" + (by is { } m ? $" · {m}" : "");
        AutoOut.Text = "…";
        AutoOut.Opacity = 0.6;
        AutoBox.Visibility = Visibility.Visible;
        _ = RunAuto(translator, text!, target, autoRun = new CancellationTokenSource());
    }

    async Task RunAuto(ITranslationService translator, string text, string target, CancellationTokenSource cts)
    {
        try
        {
            var first = true;
            var stream = translator.TranslateTextAsync(text, target, cts.Token);
            await foreach (var piece in stream)
            {
                if (cts.IsCancellationRequested) return;
                if (first) { AutoOut.Text = ""; AutoOut.Opacity = 1; first = false; }
                autoResult += piece;
                AutoOut.Text = autoResult;
                RequestHeight();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!cts.IsCancellationRequested) { AutoOut.Text = string.Format(Strings.SuperPanel_TranslateError, e is TranslationException t ? Screenshot.TranslationText.Message(t) : App.FailureReason(e) ?? Strings.Common_UnexpectedProblem); AutoOut.Opacity = 0.7; RequestHeight(); } }
    }

    void SetItems(List<SuperAction> list)
    {
        if (ReferenceEquals(items, list)) return;
        items = list;
        Actions.ItemsSource = items;
    }

    void OnCopyTranslation(object sender, RoutedEventArgs e) => CopyTranslation();
    void OnOpenTranslate(object sender, RoutedEventArgs e) { if (current.Text is { } t) OpenTranslate?.Invoke(t); }
    void OnTranslateLong(object sender, RoutedEventArgs e)
    {
        LongBox.Visibility = Visibility.Collapsed;
        if (normal.FindIndex(a => a.Id == "translate") is var i and >= 0) _ = Execute(i);
        else if (current.Text is { } t) OpenTranslate?.Invoke(t);   // 用户在设置里把「翻译」从这一排关掉了
    }

    void CopyTranslation()
    {
        if (autoResult.Length == 0) return;
        CloseRequested?.Invoke(this, EventArgs.Empty);
        _ = actions.CopyAsync(autoResult, CancellationToken.None);
    }

    void RequestHeight()
    {
        UpdateLayout();
        var h = Math.Ceiling(Root.ActualHeight);
        if (h <= 0 || Math.Abs(h - lastHeight) < 0.5) return;
        lastHeight = h;
        SizeRequested?.Invoke(this, new Size(360, h));
    }

    // ---------------- 选中与执行 ----------------

    string? cardAction;

    void Select(int index)
    {
        selected = (index % items.Count + items.Count) % items.Count;
        if (Actions.ContainerFromItem(items[selected]) is FrameworkElement el) highlight.MoveTo(el);
    }

    async Task Execute(int index)
    {
        if (files is not null) { await ExecuteFile(index); return; }
        if (index < 0 || index >= items.Count || current.Text is not { } text || !items[index].Enabled) return;
        Select(index);
        var a = items[index];
        switch (a.Id)
        {
            case "copy-translation": CopyTranslation(); return;
            case "translate-window" or SuperActionIds.TranslateWindow: OpenTranslate?.Invoke(text); return;
            case SuperActionIds.Ask: OpenChat?.Invoke(text); return;
            case SuperActionIds.Words or SuperActionIds.Json or SuperActionIds.Memo when !a.IsAi:
                CloseRequested?.Invoke(this, EventArgs.Empty);
                OpenToolWithText?.Invoke(a.Id, text);
                return;
        }
        if (a.Info?.Custom is { } custom)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            // 选中的文字本身是存在的文件 / 文件夹（141 认出来的）时，{path} 就是它
            IReadOnlyList<string> paths = selectionTarget is { Kind: not OpenTargetKind.Url } t ? [t.Value] : [];
            await RunCustom(custom, a.Name, new SuperActionContext(text, paths, current.SourceWindow));
            return;
        }
        if (a.Id == "open" && selectionTarget is { } target)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            try { await ((App)Application.Current).OpenTargets.OpenAsync(target, false, CancellationToken.None); }
            catch (Exception e) { ((App)Application.Current).ReportFailure(Strings.Common_Open, e); }
            return;
        }
        if (!a.IsAi)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            try
            {
                if (a.Id == "search") await actions.SearchWebAsync(text, CancellationToken.None);
                else await actions.CopyAsync(text, CancellationToken.None);
            }
            catch (Exception e) { ((App)Application.Current).ReportFailure(a.Id == "search" ? Strings.SuperPanel_WebSearch : Strings.Common_Copy, e); }
            return;
        }
        ResultArea.Visibility = Visibility.Visible;
        cardAction = a.Id;
        Card.Start(ai, new AiRequest(a.Id, text, null, null), a.Name, a.Glyph, source: null, compact: true,
            a.Id == "translate"
                ? [(["Enter"], Strings.SuperPanel_PasteReplace), (["Ctrl", "+", "C"], Strings.Common_Copy), (["Tab"], Strings.SuperPanel_TranslateWindow), (["Esc"], Strings.Common_Close)]
                : [(["Enter"], Strings.SuperPanel_PasteReplaceSelection), (["Ctrl", "+", "C"], Strings.Common_Copy), (["Ctrl", "+", "R"], Strings.Common_Regenerate), (["Esc"], Strings.Common_Close)]);
        RequestHeight();
    }

    // ---------------- 键盘、鼠标 ----------------

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);
        if (HandleKey(e.Key, Down(VirtualKey.Control))) e.Handled = true;
    }

    /// <summary>不激活打开时（079），全局键盘钩子拦下的键由宿主转到这里，和面板激活时按键效果一样。</summary>
    public void HandleKey(PanelKeyPress press)
    {
        _ = press.Key switch
        {
            PanelKey.Left => HandleKey(VirtualKey.Left, false),
            PanelKey.Right => HandleKey(VirtualKey.Right, false),
            PanelKey.Up => HandleKey(VirtualKey.Up, false),       // 文件夹列表 / 常用面板（148，SuperGrid）
            PanelKey.Down => HandleKey(VirtualKey.Down, false),
            PanelKey.Digit when press.Number is >= 1 and <= 9 => HandleKey(VirtualKey.Number1 + (press.Number - 1), false),
            PanelKey.Enter => HandleKey(VirtualKey.Enter, false),
            PanelKey.Copy => HandleKey(VirtualKey.C, true),
            PanelKey.Retry => HandleKey(VirtualKey.R, true),
            PanelKey.Send => HandleKey(VirtualKey.Tab, false),
            PanelKey.Escape => HandleKey(VirtualKey.Escape, false),
            _ => false,
        };
    }

    bool HandleKey(VirtualKey key, bool ctrl)
    {
        if (scene != Scene.Selection) return SceneKey(key, ctrl);
        var hasResult = ResultArea.Visibility == Visibility.Visible && Card.Result.Length > 0;
        switch (key)
        {
            case VirtualKey.Left when current.Text is not null || files is not null: Select(selected - 1); break;
            case VirtualKey.Right when current.Text is not null || files is not null: Select(selected + 1); break;
            case VirtualKey.Up or VirtualKey.Down when items.Count > RowSize && (current.Text is not null || files is not null) && !hasResult: MoveRow(key == VirtualKey.Up ? -1 : 1); break;   // 两排时（184）
            case >= VirtualKey.Number1 and <= VirtualKey.Number9 when !ctrl: _ = Execute(key - VirtualKey.Number1); break;   // 184：1～9（10～12 用方向键）
            case VirtualKey.Enter when hasResult: _ = Replace(); break;
            case VirtualKey.Enter: _ = Execute(selected); break;
            case VirtualKey.C when ctrl && hasResult: _ = actions.CopyAsync(Card.Result, CancellationToken.None); break;
            case VirtualKey.R when ctrl && ResultArea.Visibility == Visibility.Visible: Card.Retry(); break;
            case VirtualKey.Tab when current.Text is { } t && (autoMode || ResultArea.Visibility == Visibility.Visible && cardAction == "translate"): OpenTranslate?.Invoke(t); break;
            case VirtualKey.Escape: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return false;
        }
        return true;
    }

    // ↑ ↓ 在两排之间走：同一列，第二排短时落到最后一个；到头不动
    void MoveRow(int dir)
    {
        int size = RowSize, row = Math.Max(0, selected) / size + dir;
        if (row < 0 || row * size >= items.Count) return;
        int to = Math.Min(row * size + Math.Max(0, selected) % size, items.Count - 1);
        if (items[to].Enabled) Select(to);
    }

    async Task Replace()
    {
        var text = Card.Result;
        var window = current.SourceWindow;
        CloseRequested?.Invoke(this, EventArgs.Empty);
        try { await actions.ReplaceSelectionAsync(text, window, CancellationToken.None); }
        catch (Exception e) { ((App)Application.Current).ReportFailure(Strings.SuperPanel_ReplaceSelection, e); }
    }

    Controls.RestingPointer pointer;

    void OnActionsPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!pointer.Moved()) return;   // 面板就在指针旁边打开，静止的指针不改默认选中
        if (ActionFrom(e.OriginalSource) is { } i && i != selected && items[i].Enabled) Select(i);
    }

    void OnActionsTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ActionFrom(e.OriginalSource) is { } i) _ = Execute(i);
    }

    int? ActionFrom(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement { DataContext: SuperAction a }) return items.IndexOf(a);
        return null;
    }
}
