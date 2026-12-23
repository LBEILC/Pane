using Pane.Localization;
// 剪贴板视图逻辑（设计负责人）。交互照原型 app.js「剪贴板」：
// 搜索 + 类型筛选；已固定区在前、多于 3 条时收起（docs/design.md「剪贴板已固定区可折叠」）；Enter 粘贴、Shift+Enter 纯文本、Alt+1~9 快速粘贴、Ctrl+P 固定、Esc 分步；
// 默认不激活打开（「剪贴板不抢焦点」，059）：按键由宿主转来（HandleKey），打字 / 点搜索框时切到激活方式；
// 悬停 / 选中时右下角换成「交给启动器 / 固定 / 删除」按钮；删除带淡出右移。
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Settings;
using Pane.DesignData;
using Pane.Hosting;
using Pane.Views.Clipboard;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views;

public sealed partial class ClipboardView : UserControl, IPanelView, IPanelDragSource, IClipRowActions
{
    static readonly (string key, string label)[] Filters = [("all", Strings.Common_All), ("text", Strings.Common_Text), ("image", Strings.Common_Image), ("files", Strings.Common_File), ("pinned", Strings.Clipboard_Pinned)];

    readonly IClipboardHistory history;
    readonly SlidingHighlight highlight;
    readonly SlidingHighlight chipHighlight;
    readonly System.Collections.ObjectModel.ObservableCollection<ChipItem> chips = [];

    // 筛选条：类型筛选，再一道分隔和各个标签（2026-11-23）；选中的标签被删了就回到「全部」
    void BuildChips()
    {
        tagColors = null;
        var tags = history.Tags();
        chips.Clear();
        foreach (var f in Filters) chips.Add(new ChipItem(f.key, f.label));
        // Pane 云：同一账号两台以上电脑（含本机）时，类型后面加一组「本机 + 各电脑」（docs/cloud.md「剪贴板同步 → 区分设备」）
        var devices = OtherDevices();
        if (devices.Count > 0)
        {
            chips.Add(new ChipItem("sep", ""));
            chips.Add(new ChipItem("dev:", Strings.Clipboard_ThisDevice));
            foreach (var d in devices) chips.Add(new ChipItem("dev:" + d, d));
        }
        if (tags.Count > 0)
        {
            chips.Add(new ChipItem("sep", ""));
            foreach (var t in tags) chips.Add(new ChipItem("tag:" + t.Name, t.Name, TagColors.Dot(t.Color)));
        }
        if (!chips.Any(c => c.Key == filter)) filter = "all";
    }
    string? TagFilter => filter.StartsWith("tag:", StringComparison.Ordinal) ? filter[4..] : null;
    /// <summary>设备筛选：null = 不按设备筛；"" = 本机；其余是电脑名。</summary>
    string? DeviceFilter => filter.StartsWith("dev:", StringComparison.Ordinal) ? filter[4..] : null;

    static ISyncService? Sync => (Application.Current as App)?.Sync;
    static List<string> OtherDevices() => Sync is { Options: { Enabled: true, Clipboard: true } } sync ? sync.OtherDevices.Select(d => d.Name).Distinct().ToList() : [];
    static bool DevicesOnlyInFilter => Sync?.Options.DeviceView == ClipDeviceView.FilterOnly;

    // 一次只建一批行（含缩略图），往下滚或用方向键走到底时再补一批；历史可能有几千条
    const int Batch = 40;

    System.Collections.ObjectModel.ObservableCollection<ClipSection> sections = [];
    List<ClipRow> rows = [];
    List<ClipEntry> matched = [];   // 显示顺序：已固定区露出的条目 + 时间线（不含展开行）
    string query = string.Empty;
    // 已固定区：多于 PinPeek 条时收起，下面一行展开行；展开只在这次面板开着时有效，每次呼出复位
    const int PinPeek = 3;
    bool pinsOpen;
    ClipMoreRow? more;              // 展开行；没有折叠时为 null
    int lineStart;                  // 编号从 matched 的第几条起（时间线第一条；「已固定」筛选下为 0）
    string filter = "all";
    int selected = -1;
    bool activate;
    bool visible;
    nint previousWindow;

    public ClipboardView() : this(new ClipboardSample()) { }

    public ClipboardView(IClipboardHistory history)
    {
        this.history = history;
        InitializeComponent();
        Controls.PaneCaret.Attach(Input);
        highlight = new SlidingHighlight(HighlightLayer);
        chipHighlight = new SlidingHighlight(ChipHighlightLayer, size => size.Height / 2);
        Chips.ItemsSource = chips;
        BuildChips();
        Sections.RightTapped += OnListRightTapped;
        OpList.PointerMoved += (_, e) => { if (pointer.Moved() && OpFrom(e.OriginalSource) is { } op && ops.IndexOf(op) is var i and >= 0 && i != opSel) OpSelect(i, scroll: false); };
        OpList.Tapped += (_, e) => { if (OpFrom(e.OriginalSource) is { } op) RunOp(op); };
        WireGrips();
        // 拖动左右边缘改宽度时（issue 124）条目跟着换行变高，选中块按新位置和尺寸直接对齐，不做滑动
        ListContent.SizeChanged += (_, e) => { if (Math.Abs(e.PreviousSize.Width - e.NewSize.Width) > 0.5) Rehighlight(); };
        hintsTimer = DispatcherQueue.CreateTimer();
        hintsTimer.IsRepeating = false;
        hintsTimer.Tick += (_, _) => ShowHints(hintsWant);
        Scroller.ViewChanged += (_, _) => { if (NearBottom()) AppendMore(); };
        Scroller.SizeChanged += (_, e) =>
        {
            if (!showing && !InMode && e.NewSize.Height > e.PreviousSize.Height && NearBottom()) AppendMore();
        };
        Sections.PointerMoved += OnListPointerMoved;
        Sections.PointerPressed += OnListPressed;
        Sections.PointerReleased += (_, _) => pressRow = null;
        // 滚轮滚动也算用户在动指针：滚到指针下面的那一条照常选中
        Sections.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => pointer.Release()), true);
        Sections.Tapped += OnListTapped;
        Chips.Tapped += OnChipTapped;
        // 提示条（062）：「重启更新」「查看」交给宿主（查看会打开设置，剪贴板收起）；「忽略」「×」只收起这一条
        Notice.Primary += (_, n) => { CloseRequested?.Invoke(this, EventArgs.Empty); ((App)Application.Current).NoticePrimary(n); };
        Notice.Dismiss += (_, n) => { ((App)Application.Current).NoticeDismiss(n); Notice.Show(null); };
        // 输入框自己会处理按下，所以要连「已处理」的一起收（059：不激活方式下点搜索框切到激活）
        Input.AddHandler(PointerPressedEvent, new PointerEventHandler(OnInputPointerPressed), true);
        Loaded += (_, _) => { BuildFoot(); HideClearButton(); };
    }

    // ---------------- IPanelView ----------------

    // 高度可拖动改（2026-11-23）：存在 ClipboardSettings.PanelHeight（0 = 默认 640）
    // 剪贴板二期（PANE-24，2026-12-01）：宽度三档 320 / 372 / 456（设置 → 剪贴板 → 外观）；高度「随内容」时 PanelHeight 是上限，
    // 打开时按内容定高度（最矮 MinFitHeight），开着时只长不缩（搜索、筛选让条目变少时不缩，免得面板跟着打字跳）
    const double DefaultHeight = 640, MinHeightDip = 360, MinFitHeight = 300;
    static ClipboardSettings Settings_ => ((App)Application.Current).Store.Current.Clipboard;
    static double StoredHeight()
    {
        var h = Settings_.PanelHeight;
        return h > 0 ? Math.Max(MinHeightDip, h) : DefaultHeight;
    }
    // 宽度（issue 124，2026-12-10）：左右边缘可拖动自由调宽，存在 ClipboardSettings.PanelWidth（0 = 沿用三档）；
    // 打开时夹到所在屏幕工作区的 90%（maxWidth，打开时按光标所在屏幕算），最窄紧凑档 320
    static double maxWidth = double.PositiveInfinity;
    static double PanelWidth => Settings_.EffectiveWidth(maxWidth);
    internal static double PanelWidthOf(ClipWidth w) => ClipboardSettings.PresetWidth(w);
    /// <summary>当前面板宽度（DIP）：打开时按设置定，拖动左右边缘时跟着变。</summary>
    double width = ClipboardSettings.PresetWidth(ClipWidth.Standard);
    /// <summary>条目内容列宽：面板宽减列表两边 8、条目两边 12、类型图标 28 和间距 10。</summary>
    double RowWidth => width - 78;
    public Size PreferredSize => new(PanelWidth, StoredHeight());
    double openHeight;
    bool showing;
    string? renderedText;

    double ContentHeight()
    {
        if (Settings_.HeightMode != ClipHeightMode.Fit || !IsLoaded) return StoredHeight();
        Root.Measure(new Size(width, double.PositiveInfinity));
        return Math.Clamp(Math.Ceiling(Root.DesiredSize.Height), MinFitHeight, StoredHeight());
    }

    // opening：打开时按内容定；开着时只在内容变多（超过现在的高度）时长高
    void FitToContent(bool opening)
    {
        if (Settings_.HeightMode != ClipHeightMode.Fit) { if (opening) SizeRequested?.Invoke(this, new Size(width, StoredHeight())); return; }
        var h = ContentHeight();
        if (!opening && h <= openHeight + 0.5) return;
        openHeight = h;
        SizeRequested?.Invoke(this, new Size(width, h));
    }
    public event EventHandler<Size>? SizeRequested;
    /// <summary>拖动上下边缘：新高度（DIP）和是不是上边缘（上边缘变高时面板下边不动）。宿主转给 GlassPanel.ResizeTo。</summary>
    public event EventHandler<(double Height, bool FromTop)>? HeightDragged;
    /// <summary>拖动左右边缘（issue 124）：新宽度（DIP）和是不是左边缘（左边缘变宽时面板右边不动）。宿主转给 GlassPanel.ResizeWidthTo，再把实际宽度交回 ApplyWidth。</summary>
    public event EventHandler<(double Width, bool FromLeft)>? WidthDragged;
    public event EventHandler? CloseRequested;
    // 拖动（2026-11-25）：搜索行底下的拖动底面；搜索框和按钮不在里面，按在它们上面不拖
    public UIElement? DragRegion => MoveArea;

    public void OnShowing(PanelShowContext context)
    {
        reclaimTimer?.Stop();
        if (!visible) history.Changed += OnHistoryChanged;
        visible = true;
        showing = true;
        HookFileTransfer();
        if (InMode) LeaveQuiet();
        // 宽度三档（PANE-24）或拖出来的自定义宽度（issue 124），夹到光标所在屏幕工作区的 90%
        if (context.AnchorPhysical is { } at) maxWidth = GlassPanel.WorkAreaWidthAt((int)at.X, (int)at.Y) * ClipboardSettings.MaxPanelWidthFraction;
        ApplyWidth(PanelWidth);
        // 设计预览：PANE_DESIGN_CLIP_WIDTH=680 按拖出来的自定义宽度打开（不写设置），截宽 / 窄两头的样子
        if (double.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_WIDTH"), out var designWidth))
            ApplyWidth((Settings_ with { PanelWidth = designWidth }).EffectiveWidth(maxWidth));
        BuildChips();
        ShowHints(false);
        if (IsLoaded) BuildFoot();
        if (((App)Application.Current).CurrentNotice() is { } notice) { Notice.Show(notice); ((App)Application.Current).NoticeShown(notice); }
        else Notice.Show(null);
        activate = context.Activate;
        pointer.Rest();
        previousWindow = context.PreviousForegroundWindow;
        // 钉住只在这次打开期间有效（2026-11-25）；设计预览 PANE_DESIGN_CLIP_PINNED=1 打开就是钉住的样子
        SetPinned(Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_PINNED") == "1" && !ForLauncher, notify: false);
        PinPanelButton.Visibility = ForLauncher ? Visibility.Collapsed : Visibility.Visible;   // 叠在启动器上：挑一条就回启动器，不给钉住
        filter = "all";
        pinsOpen = Environment.GetEnvironmentVariable("PANE_DESIGN_PINS_OPEN") == "1"; // 设计预览：展开已固定区
        // 设计预览：PANE_DESIGN_QUERY / PANE_DESIGN_FILTER 预先填入，不按键盘就能截图
        var preview = Environment.GetEnvironmentVariable("PANE_DESIGN_QUERY") ?? string.Empty;
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_FILTER") is { } f && Filters.Any(x => x.key == f)) filter = f;
        // 打开时同步画好，才能按内容定打开高度（PANE-24）；稍后到的 TextChanged 发现这段文字已经画过就跳过
        renderedText = null;
        if (Input.Text != preview) { Input.Text = preview; renderedText = preview; }
        Render(keepSelection: false);
        showing = false;
        FitToContent(opening: true);
    }

    public void OnShown()
    {
        if (activate) Input.Focus(FocusState.Programmatic);
        // 显示前选中时面板还没排版，选中块可能没画上、也没滚到位：显示后再选一次
        if (selected >= 0) Select(selected, scroll: selected > 0);
        // 设计预览：选中第 N 条，看操作按钮
        if (int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_SELECT"), out var n)) Select(n);
        // 设计预览（只在演示模式，PANE-55）：PANE_DESIGN_CLIP_MENU=1 打开选中条目的操作列表；PANE_DESIGN_CLIP_HINTS=1 展开按键提示浮层；
        // PANE_DESIGN_CLIP_COPY_NOW=1 第一次呼出 0.8 秒后对选中条目按一次 Ctrl+C（假数据，不碰真实剪贴板），再呼出看它挪到最前
        if (Environment.GetEnvironmentVariable("PANE_DEMO") != "1") return;
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_MENU") == "1") OpenMenu();
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_HINTS") == "1") ShowHints(true);
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_CLIP_COPY_NOW") == "1" && !designCopied)
        {
            designCopied = true;
            var t = DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromMilliseconds(800);
            t.IsRepeating = false;
            t.Tick += (_, _) => HandleKey(new(PanelKey.Copy));
            t.Start();
        }
    }
    static bool designCopied;

    public void OnHidden()
    {
        // 收起后放掉行和缩略图，常驻只留服务里的文本和元数据
        visible = false;
        history.Changed -= OnHistoryChanged;
        if (transferHooked is { } transfer) transfer.Progress -= OnFileProgress;
        transferHooked = null;
        hintsTimer.Stop();
        highlight.Hide();
        Sections.ItemsSource = null;
        ClipRow.ClearSourceIcons();
        if (InMode) LeaveQuiet();
        OpList.ItemsSource = null;
        ops.Clear();
        Editor.Text = "";
        sections = [];
        rows = [];
        matched = [];
        more = null;
        frozen = [];
        selected = -1;
        if (needsRowCollection)
        {
            // XAML 行的大部分开销在原生堆，托管分配不足以及时触发回收。等关闭动画和卸载回调结束。
            if (reclaimTimer == null)
            {
                reclaimTimer = DispatcherQueue.CreateTimer();
                reclaimTimer.Interval = TimeSpan.FromMilliseconds(350);
                reclaimTimer.IsRepeating = false;
                reclaimTimer.Tick += (_, _) =>
                {
                    if (visible) return;
                    needsRowCollection = false;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                };
            }
            reclaimTimer.Start();
        }
    }

    Microsoft.UI.Dispatching.DispatcherQueueTimer? reclaimTimer;
    bool needsRowCollection;

    void OnHistoryChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!visible || DraggingOut) return;   // 拖出途中不重建列表，结束后再补
        tagColors = null;
        if (mode == ClipMode.Tags) { if (modeTarget is { } t) modeTarget = Fresh(t.Id) ?? t; RenderTags(opSel); }
        else if (mode == ClipMode.None) Render(keepSelection: true);
    });

    // ---------------- 渲染 ----------------

    void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!visible || suppressText) return;
        if (mode == ClipMode.Tags) { RenderTags(0); return; }
        // 打开时已经按这段文字同步画过（PANE-24），只跳过紧接着到的这一次
        if (renderedText is { } done) { renderedText = null; if (mode == ClipMode.None && Input.Text == done) return; }
        if (mode == ClipMode.Menu) { LeaveMode(keepTyping: true); return; }   // 操作列表里打字：退回列表接着搜
        if (mode == ClipMode.Edit) return;
        Render(keepSelection: false);
    }

    // 面板开着时顺序冻结：固定 / 取消固定、粘贴后挪到最前都只改条目本身（图钉变实心 / 空心），不挪位置、列表不跟着跑；
    // 下次呼出、换搜索词或换筛选时才按「已固定在前、其余按时间」归位。开着时新复制的条目插在已固定区后面。
    enum ClipGroup { Pinned, Today, Earlier }
    Dictionary<string, (int Order, ClipGroup Group)> frozen = [];

    void Render(bool keepSelection)
    {
        if (InMode) return;
        var (q, qTags, qDevs) = ParseQuery(Input.Text);
        var keep = keepSelection ? SelectedRow?.Entry.Id : null;
        var was = selected;
        var keepMore = keepSelection && more is not null && selected == more.Index;
        // 每行至少有 20 DIP 上下留白、24 DIP 元信息和 4 DIP 间距。按整窗高度估算可覆盖首屏。
        var firstPage = (int)Math.Min(Batch, Math.Ceiling(StoredHeight() / 48));
        var count = keepSelection ? Math.Max(firstPage, rows.Count) : firstPage;
        query = q;
        var all = history.Snapshot();
        if (!keepSelection) frozen = [];
        List<ClipEntry> found;
        if (TagFilter is not null) all = all.OrderByDescending(e => e.CopiedAt).ToList();   // 按标签筛选：不分已固定区，按时间排
        if (frozen.Count == 0) found = all.Where(e => Matches(e, q, qTags, qDevs, ignorePin: false)).ToList();
        else
        {
            // 已显示过的按原顺序和原分组留着（「已固定」筛选下取消固定的也先留着），新来的放在已固定区之后
            var known = all.Where(e => frozen.ContainsKey(e.Id) && Matches(e, q, qTags, qDevs, ignorePin: true)).OrderBy(e => frozen[e.Id].Order).ToList();
            var fresh = all.Where(e => !frozen.ContainsKey(e.Id) && Matches(e, q, qTags, qDevs, ignorePin: false));
            found = [.. known.Where(e => frozen[e.Id].Group == ClipGroup.Pinned), .. fresh, .. known.Where(e => frozen[e.Id].Group != ClipGroup.Pinned)];
        }
        // 冻结的是全部命中（含收起时藏着的固定条目），展开后它们按原位置出来
        frozen = found.Select((e, i) => (e.Id, (i, GroupOf(e)))).ToDictionary(x => x.Id, x => x.Item2);
        var pins = found.Where(e => GroupOf(e) == ClipGroup.Pinned).ToList();
        var line = found.Where(e => GroupOf(e) != ClipGroup.Pinned).ToList();
        // 搜索时全部展开（不藏命中）；「已固定」筛选下只有这一区，不折叠
        var searching = q.Length > 0 || qTags.Count > 0 || qDevs.Count > 0;
        var fold = !searching && filter != "pinned" && pins.Count > PinPeek;
        var shown = fold && !pinsOpen ? pins.Take(PinPeek).ToList() : pins;
        matched = [.. shown, .. line];
        lineStart = filter == "pinned" ? 0 : shown.Count;
        more = fold ? new ClipMoreRow(shown.Count, pins.Count - PinPeek, pinsOpen) : null;
        // 展开行接在已固定区末尾，已固定区一次建完（选中序列里展开行前面的行都得在）
        count = Math.Max(count, shown.Count + 1);
        if (keep is not null) count = Math.Max(count, matched.FindIndex(e => e.Id == keep) + 1);

        rows = [];
        sections = [];
        Append(Math.Min(count, matched.Count));
        Sections.ItemsSource = sections;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var c in chips) c.IsSelected = c.Key == filter;
        if (!keepSelection) Scroller.ChangeView(null, 0, null, true);
        highlight.Hide();
        selected = -1;
        UpdateLayout();
        MoveChipHighlight();
        // 默认选中时间线第一条（Enter 贴最新复制的）；搜索时选最上面那条；时间线为空选已固定区第一条
        var kept = keep is null ? null : rows.Find(r => r.Entry.Id == keep);
        var index = keepMore && more is not null ? more.Index
            : kept is not null ? kept.Index
            : keep is not null ? Math.Max(0, was)   // 选中的那条被删了：停在原位置的下一条（同原型），连续删除不跳回最上面
            : keepSelection || searching || line.Count == 0 ? 0
            : IndexOf(shown.Count);
        Select(Math.Min(index, Count - 1), scroll: keepSelection || index > 0);
        if (visible && !showing) FitToContent(opening: false);   // 随内容（PANE-24）：开着时条目变多就长高，变少不缩
    }

    // 搜索框里的「#标签」（2026-11-23）、「@电脑名」（2026-11-24，Pane 云）：拆成标签、电脑条件（都按开头匹配）和普通关键词，可以连用
    static (string Query, List<string> Tags, List<string> Devices) ParseQuery(string raw)
    {
        var tags = new List<string>();
        var devices = new List<string>();
        var words = new List<string>();
        foreach (var w in raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (w.Length > 1 && w[0] == '#') tags.Add(w[1..]);
            else if (w.Length > 1 && w[0] == '@') devices.Add(w[1..]);
            else words.Add(w);
        return (string.Join(' ', words), tags, devices);
    }

    bool Matches(ClipEntry e, string q, List<string> qTags, List<string> qDevs, bool ignorePin)
    {
        if (TagFilter is { } tag && !e.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) return false;
        // 设备：「只在设备筛选里显示」时，没选设备就不出别的电脑的条目
        if (DeviceFilter is { } device ? !string.Equals(e.SourceDevice ?? "", device, StringComparison.OrdinalIgnoreCase) : e.SourceDevice is not null && DevicesOnlyInFilter) return false;
        if (qDevs.Any(d => !(e.SourceDevice ?? Strings.Clipboard_ThisDevice).StartsWith(d, StringComparison.OrdinalIgnoreCase))) return false;
        if (qTags.Any(t => !e.Tags.Any(n => n.StartsWith(t, StringComparison.OrdinalIgnoreCase)))) return false;
        switch (filter)
        {
            case "pinned" when !e.Pinned && !ignorePin: return false;
            case "text" when e.Kind is not (ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color): return false;
            case "image" when e.Kind != ClipKind.Image: return false;
            case "files" when e.Kind != ClipKind.Files: return false;
        }
        if (q.Length == 0) return true;
        var hay = (e.FileItems is { } items ? string.Join(" ", items.Select(i => i.Name))
            : e.Files is { } f ? string.Join(" ", f.Select(System.IO.Path.GetFileName)) : e.Text ?? "") + " " + e.Source;
        return hay.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    // 冻结期间沿用条目第一次出现时的分组
    ClipGroup GroupOf(ClipEntry e) => frozen.TryGetValue(e.Id, out var f) ? f.Group
        : TagFilter is not null ? ClipGroup.Today
        : e.Pinned ? ClipGroup.Pinned : (DateTimeOffset.Now - e.CopiedAt).TotalMinutes < 1440 ? ClipGroup.Today : ClipGroup.Earlier;

    void Append(int until)
    {
        if (until > rows.Count) needsRowCollection = true;
        for (var i = rows.Count; i < until; i++)
        {
            // 编号只给时间线：Alt+1 是时间线第一条（「已固定」筛选下从第一条起）
            var n = i - lineStart;
            var row = new ClipRow(matched[i], IndexOf(i), n is >= 0 and < 9 ? n + 1 : 0, query, this, RowWidth);
            rows.Add(row);
            var group = GroupOf(row.Entry);
            if (sections.Count == 0 || i == 0 || TagFilter is null && GroupOf(rows[i - 1].Entry) != group)
                sections.Add(TagFilter is { } tag ? new ClipSection("#" + tag) : group switch
                {
                    ClipGroup.Pinned => new ClipSection(Strings.Clipboard_Pinned, i == 0 ? more : null),
                    ClipGroup.Today => new ClipSection(Strings.Clipboard_Today),
                    _ => new ClipSection(Strings.Clipboard_Earlier),
                });
            sections[^1].Rows.Add(row);
        }
    }

    // 选中序列 = 行 + 已固定区末尾的展开行。IndexOf：matched 第 i 条在选中序列里的位置
    int IndexOf(int i) => more is not null && i >= more.Index ? i + 1 : i;
    int Count => rows.Count + (more is not null ? 1 : 0);
    ClipRow? RowAt(int index) => more is not null && index == more.Index ? null
        : rows.ElementAtOrDefault(more is not null && index > more.Index ? index - 1 : index);
    ClipRow? SelectedRow => selected >= 0 ? RowAt(selected) : null;

    bool NearBottom() => visible && rows.Count < matched.Count
        && Scroller.VerticalOffset + Scroller.ViewportHeight > Scroller.ExtentHeight - 240;

    void AppendMore()
    {
        if (rows.Count >= matched.Count) return;
        Append(Math.Min(rows.Count + Batch, matched.Count));
        UpdateLayout();
        if (selected >= 0 && ElementAt(selected) is { } el) highlight.MoveTo(el);
    }

    void MoveChipHighlight()
    {
        var chip = chips.FirstOrDefault(c => c.Key == filter) ?? chips[0];
        if (Chips.ContainerFromItem(chip) is FrameworkElement el)
        {
            chipHighlight.MoveTo(el);
            // 选中的标签在可见范围外就滚过去
            var x = el.TransformToVisual(ChipBox).TransformPoint(new Point(0, 0)).X;
            if (x < ChipScroller.HorizontalOffset + 16) ChipScroller.ChangeView(Math.Max(0, x - 16), null, null);
            else if (x + el.ActualWidth > ChipScroller.HorizontalOffset + ChipScroller.ViewportWidth - 16) ChipScroller.ChangeView(x + el.ActualWidth - ChipScroller.ViewportWidth + 16, null, null);
        }
    }

    // ---------------- 选中 ----------------

    void Select(int index, bool scroll = true)
    {
        if (Count == 0 || index < 0) { selected = -1; highlight.Hide(); return; }
        if (index >= Count && rows.Count < matched.Count) AppendMore(); // 方向键走到底：先补一批，不绕回顶部
        index = (index % Count + Count) % Count;
        SetSelected(selected, false);
        selected = index;
        SetSelected(selected, true);
        if (IsLoaded) BuildFoot();
        UpdateLayout();
        if (ElementAt(selected) is not { } el) return;
        highlight.MoveTo(el);
        if (scroll) ScrollIntoView(el);
    }

    void SetSelected(int index, bool value)
    {
        if (index < 0) return;
        if (RowAt(index) is { } row) row.IsSelected = value;
        else if (more is not null && index == more.Index) more.IsSelected = value;
    }

    FrameworkElement? ElementAt(int index)
    {
        if (RowAt(index) is { } row) return ContainerOf(row);
        // 展开行在已固定区（第一个分组）的模板里
        if (more is null || index != more.Index || sections.Count == 0 || Sections.ContainerFromItem(sections[0]) is not DependencyObject outer) return null;
        return FindDescendant<Grid>(outer, "MoreRow");
    }

    FrameworkElement? ContainerOf(ClipRow row)
    {
        var section = sections.FirstOrDefault(s => s.Rows.Contains(row));
        if (section is null || Sections.ContainerFromItem(section) is not DependencyObject outer) return null;
        return FindDescendant<ItemsControl>(outer)?.ContainerFromItem(row) as FrameworkElement;
    }

    // 展开后选中新露出来的第一条（列表停在接着往下看的位置）；收起后选中仍在展开行
    void ToggleMore()
    {
        pinsOpen = !pinsOpen;
        Render(keepSelection: true);
        if (pinsOpen) Select(PinPeek);
        else if (more is not null) Select(more.Index);
    }

    void ScrollIntoView(FrameworkElement el)
    {
        var top = el.TransformToVisual(ListContent).TransformPoint(new Point(0, 0)).Y;
        var bottom = top + el.ActualHeight;
        var view = Scroller.ViewportHeight;
        var y = Scroller.VerticalOffset;
        if (top - 4 < y) Scroller.ChangeView(null, Math.Max(0, top - 4), null);
        else if (bottom + 8 > y + view) Scroller.ChangeView(null, bottom + 8 - view, null);
    }

    // ---------------- 键盘、鼠标 ----------------

    void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);
        var ctrl = Down(VirtualKey.Control);
        var shift = Down(VirtualKey.Shift);
        var alt = Down(VirtualKey.Menu);

        var win = Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
        var mods = (ctrl ? KeyModifiers.Ctrl : 0) | (alt ? KeyModifiers.Alt : 0) | (shift ? KeyModifiers.Shift : 0) | (win ? KeyModifiers.Win : 0);
        // 可改的快捷键（PANE-24）先认设置里的组合；固定的键（↑↓、Enter、Esc、Alt+1～9、操作列表里的数字）再照原来
        // 搜索框里有选中文字时 Ctrl+C 仍是复制那段文字（PANE-55）：不当成「复制条目」，交给输入框
        bool textCopy = mods == KeyModifiers.Ctrl && e.Key == VirtualKey.C && Input.SelectionLength > 0;
        PanelKeyPress? press =
            textCopy ? null :
            KeyBindings(Settings_).FirstOrDefault(b => b.Modifiers == mods && b.VirtualKey == (ushort)e.Key) is { VirtualKey: > 0 } bound ? new(bound.Key) :
            alt && !ctrl && e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9 ? new(PanelKey.Quick, e.Key - VirtualKey.Number1 + 1) :
            // 操作列表里数字键直接执行（不带修饰键）
            mode == ClipMode.Menu && !ctrl && !alt && !shift && e.Key >= VirtualKey.Number1 && e.Key <= VirtualKey.Number9 ? new(PanelKey.Digit, e.Key - VirtualKey.Number1 + 1) :
            e.Key switch
            {
                VirtualKey.Down when !ctrl && !alt => new(PanelKey.Down),
                VirtualKey.Up when !ctrl && !alt => new(PanelKey.Up),
                VirtualKey.Enter when !ctrl && !alt => new(PanelKey.Enter),
                VirtualKey.Escape => new(PanelKey.Escape),
                _ => null,
            };
        if (press is { } p) { HandleKey(p); e.Handled = true; }
    }

    // 面板快捷键（PANE-24）：设置里的操作 → PanelKey。激活方式下这里自己认；不激活方式下宿主把同一张表交给 IPanelKeyRouter.SetBindings
    static readonly (string Action, PanelKey Key)[] KeyMap =
    [
        (ClipKeyActions.PlainPaste, PanelKey.ShiftEnter), (ClipKeyActions.More, PanelKey.More), (ClipKeyActions.Pin, PanelKey.Pin),
        (ClipKeyActions.PinPanel, PanelKey.PinPanel), (ClipKeyActions.Tags, PanelKey.Tags), (ClipKeyActions.Edit, PanelKey.Edit),
        (ClipKeyActions.Words, PanelKey.Words), (ClipKeyActions.Send, PanelKey.Send), (ClipKeyActions.Delete, PanelKey.Delete),
        (ClipKeyActions.NextFilter, PanelKey.NextFilter), (ClipKeyActions.PrevFilter, PanelKey.PrevFilter), (ClipKeyActions.PinToScreen, PanelKey.PinToScreen),
        (ClipKeyActions.Copy, PanelKey.Copy),   // PANE-55：排最后，原生绑定表还没加大时多出的这一项被丢掉，不挤掉旧键
    ];

    internal static IReadOnlyList<PanelKeyBinding> KeyBindings(ClipboardSettings c) =>
        [.. KeyMap.Select(m => (m.Key, Hotkey: c.KeyFor(m.Action))).Where(x => x.Hotkey is not null).Select(x => new PanelKeyBinding(x.Key, x.Hotkey!.Modifiers, x.Hotkey.VirtualKey))];

    /// <summary>操作列表、按键提示里写的组合键文字（跟着设置变）；没设时空串。</summary>
    internal static string KeyText(string action) => Settings_.KeyFor(action) is { } h ? Controls.HotkeyBox.Text(h) : "";

    /// <summary>
    /// 一个按键动作。搜索框有焦点时来自 OnInputKeyDown；不激活方式（059）下由宿主把 IPanelKeyRouter 拦下的键转过来。
    /// Type 由宿主处理（切到激活方式），这里不管。
    /// </summary>
    public void HandleKey(PanelKeyPress press)
    {
        if (DraggingOut) { if (press.Key == PanelKey.Escape) CancelDrag(); return; }
        if (press.Key == PanelKey.PinPanel) { TogglePinned(); return; }   // 哪种模式下都能钉住 / 取消
        if (ModeKey(press)) return;
        switch (press.Key)
        {
            case PanelKey.More: OpenMenu(); break;
            case PanelKey.Tags: if (SelectedRow is { } tr) OpenTags(tr.Entry); break;
            case PanelKey.Edit: if (SelectedRow is { IsMasked: false } er) StartEdit(er.Entry); break;   // 敏感条目不进编辑（PANE-98）
            case PanelKey.Quick:
                var i = lineStart + press.Number - 1; // 编号只给时间线
                if (press.Number is >= 1 and <= 9 && i < matched.Count)
                {
                    if (i >= rows.Count) Append(i + 1);
                    UpdateLayout();
                    Select(IndexOf(i));
                    _ = Paste(plainText: false);
                }
                break;
            case PanelKey.Down: Select(selected + 1); break;
            case PanelKey.Up: Select(selected - 1); break;
            case PanelKey.Enter or PanelKey.ShiftEnter:
                if (more is not null && selected == more.Index) ToggleMore();
                else _ = Paste(plainText: press.Key == PanelKey.ShiftEnter);
                break;
            case PanelKey.Pin: if (SelectedRow is { } p) TogglePin(p); break;
            case PanelKey.Send: if (SelectedRow is { IsMasked: false } t && ModuleGate.On(Contracts.ModuleIds.Launcher)) Send(t); break;
            case PanelKey.Words: if (SelectedRow is { } w && (w.LikeJson || w.CanSplit || w.CanRecognize)) Words(w); break;
            case PanelKey.Delete: if (!InMode && SelectedRow is { } d) Delete(d); break;
            case PanelKey.NextFilter or PanelKey.PrevFilter: StepFilter(press.Key == PanelKey.NextFilter ? 1 : -1); break;
            case PanelKey.PinToScreen: if (!InMode && SelectedRow is { } ps) PinEntry(ps.Entry); break;
            case PanelKey.Copy: if (SelectedRow is { } cr) _ = CopyEntry(cr.Entry); break;
            case PanelKey.Escape:
                if (Input.Text.Length > 0) Input.Text = string.Empty;
                else CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>不激活方式（059）：宿主打开时设 true，切到激活方式（Engage）后设 false。</summary>
    public bool Passive { get; set; }

    /// <summary>不激活方式下点了搜索框：宿主切到激活方式。</summary>
    public event EventHandler? EngageRequested;

    /// <summary>切到激活方式后聚焦搜索框（光标放到末尾）。</summary>
    public void FocusSearch()
    {
        Input.Focus(FocusState.Programmatic);
        Input.SelectionStart = Input.Text.Length;
    }

    void OnInputPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Passive) EngageRequested?.Invoke(this, EventArgs.Empty);
    }

    RestingPointer pointer;

    void OnListPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (pressRow is not null) { TryStartDrag(e); return; }
        if (DraggingOut || !pointer.Moved()) return;
        var index = RowFrom(e.OriginalSource)?.Index ?? MoreFrom(e.OriginalSource)?.Index;
        if (index is { } i && i != selected) Select(i, scroll: false);
    }

    void OnListTapped(object sender, TappedRoutedEventArgs e)
    {
        // 点到按钮上由按钮自己处理
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is Button) return;
        if (RowFrom(e.OriginalSource) is { } row) { Select(row.Index, scroll: false); _ = Paste(plainText: false); }
        else if (MoreFrom(e.OriginalSource) is not null) ToggleMore();
    }

    void OnListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (InMode || RowFrom(e.OriginalSource) is not { } row) return;
        Select(row.Index, scroll: false);
        OpenMenu();
        e.Handled = true;
    }

    /// <summary>贴到屏幕（PANE-24）：宿主读出这一条的内容（图片 / 文字）打开贴图。</summary>
    public event EventHandler<ClipEntry>? PinToScreen;
    // 贴出去之后面板收起（同粘贴）；钉住时不收
    void PinEntry(ClipEntry entry) { PinToScreen?.Invoke(this, entry); if (!Pinned) CloseRequested?.Invoke(this, EventArgs.Empty); }

    // 切换筛选（PANE-24，默认 Ctrl+Tab / Ctrl+Shift+Tab）：在「全部 / 文本 / 图片 / 文件 / 已固定 / 各标签」之间循环，跳过分隔
    void StepFilter(int dir)
    {
        if (InMode) return;
        var keys = chips.Where(c => c.Key != "sep").Select(c => c.Key).ToList();
        if (keys.Count == 0) return;
        int at = keys.IndexOf(filter);
        filter = keys[((at < 0 ? 0 : at) + dir + keys.Count) % keys.Count];
        Render(keepSelection: false);
    }

    void OnChipTapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is FrameworkElement { DataContext: ChipItem chip })
            {
                if (chip.Key == "sep" || InMode) return;
                filter = chip.Key;
                Render(keepSelection: false);
                if (!Passive) Input.Focus(FocusState.Programmatic);   // 不激活方式下点筛选不去抢焦点（059）
                return;
            }
        }
    }

    static ClipMoreRow? MoreFrom(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement { DataContext: ClipMoreRow m }) return m;
        return null;
    }

    void OnInputFocus(object sender, RoutedEventArgs e) =>
        FocusRing.Opacity = Input.FocusState != FocusState.Unfocused ? 0.45 : 0;

    static ClipRow? RowFrom(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is FrameworkElement { DataContext: ClipRow row }) return row;
        return null;
    }

    // ---------------- 动作 ----------------

    Task Paste(bool plainText) => SelectedRow is { } row ? PasteEntry(row.Entry, plainText) : Task.CompletedTask;

    async Task PasteEntry(ClipEntry entry, bool plainText)
    {
        // 图片没有文字可贴，Shift+Enter 按普通粘贴处理（不让按键落空）
        if (entry.Kind == ClipKind.Image) plainText = false;
        // 叠在启动器上打开的：不粘贴，交给启动器（宿主收起剪贴板、焦点回启动器）
        if (ForLauncher) { UseInLauncher?.Invoke(this, entry); return; }
        // 别的电脑来的文件还没收到（187）：先获取，面板留着显示进度
        if (FetchInsteadOfPaste(entry)) return;
        var id = entry.Id;
        AfterUse();
        try { await history.PasteAsync(id, plainText, Target, CancellationToken.None); }
        catch (Exception e) { ((App)Application.Current).ReportFailure(Strings.Common_Paste, e); } // 面板已收起：屏幕中间提示
    }

    /// <summary>
    /// 只复制、不粘贴（PANE-55，issue 127；docs/design.md「剪贴板只复制（Ctrl+C）」）：写回系统剪贴板，面板收起（钉住时留着），不切窗口、不发 Ctrl+V，
    /// 用户自己到目标位置粘贴。反馈是屏幕中间的「已复制」（同截图里复制颜色、文字）；不在面板里停留，免得紧接着的 Ctrl+V 落进搜索框。
    /// 服务还没实现（NotSupportedException）时提示「复制失败：当前版本暂不支持该动作」，不崩。
    /// </summary>
    async Task CopyEntry(ClipEntry entry)
    {
        // 别的电脑来的文件还没收到（187）：同粘贴，先获取，面板留着显示进度
        if (FetchInsteadOfPaste(entry)) return;
        var id = entry.Id;
        AfterUse();
        var app = (App)Application.Current;
        try
        {
            await history.CopyAsync(id, CancellationToken.None);
            app.Notice(Strings.Common_Copied);
        }
        catch (NotSupportedException) { app.ReportFailure(Strings.Common_Copy, new NotSupportedException(Strings.SuperPanel_ActionNotReady)); }
        catch (Exception e) { app.ReportFailure(Strings.Common_Copy, e); }
    }

    // ---------------- 钉住面板（2026-11-25，docs/design.md「剪贴板钉住与拖动」） ----------------

    /// <summary>钉住：粘贴后、点别处都不收起（宿主 GlassPanel.Pinned 读它）。每次呼出取消，收起时宿主也会取消。</summary>
    public bool Pinned { get; private set; }
    public event EventHandler<bool>? PinnedChanged;
    /// <summary>钉住时粘贴 / 执行了一项（面板不收起）：宿主放开按键接管、切回不激活方式。</summary>
    public event EventHandler? PastedWhilePinned;
    /// <summary>钉住时贴到哪：宿主给「最近一次在前台的非 Pane 窗口」。没给或给 0 时用打开时的原窗口。</summary>
    public Func<nint>? PasteTarget { get; set; }
    nint Target => Pinned && PasteTarget?.Invoke() is { } t && t != 0 ? t : previousWindow;

    public void SetPinned(bool on, bool notify = true)
    {
        if (on && ForLauncher) on = false;
        if (Pinned == on) return;
        Pinned = on;
        PinPanelIcon.IsFilled = on;   // 同文件窗口的「总在最前」：状态靠形状表达
        ToolTipService.SetToolTip(PinPanelButton, on ? Strings.Clipboard_UnpinPanelHint : Strings.Clipboard_PinPanelHint);
        if (notify) PinnedChanged?.Invoke(this, on);
    }
    void TogglePinned() => SetPinned(!Pinned);
    void OnPinPanel(object sender, RoutedEventArgs e) => TogglePinned();

    /// <summary>粘贴 / 执行之后：没钉住就收起；钉住了面板留着（宿主放开键盘），列表照常（顺序冻结的规则不变）。</summary>
    void AfterUse()
    {
        if (!Pinned) { CloseRequested?.Invoke(this, EventArgs.Empty); return; }
        PastedWhilePinned?.Invoke(this, EventArgs.Empty);
        Render(keepSelection: true);
    }

    /// <summary>启动器开着时按剪贴板热键，剪贴板叠在启动器上打开（2026-11-08 用户定）：选中条目交给启动器，不粘贴。宿主在显示前设。</summary>
    public bool ForLauncher { get; set; }

    /// <summary>ForLauncher 时选了一条（Enter、点一下、Alt+数字）。</summary>
    public event EventHandler<ClipEntry>? UseInLauncher;

    /// <summary>「交给启动器」：宿主收到后把条目交给启动器（LauncherView.AttachNext）并切到启动器。</summary>
    public event EventHandler<ClipEntry>? SendToLauncher;

    public void Send(ClipRow row)
    {
        if (ForLauncher) { UseInLauncher?.Invoke(this, row.Entry); return; }   // 启动器本来就开着，不重新呼出（会重置输入）
        SendToLauncher?.Invoke(this, row.Entry);
    }

    /// <summary>「分词」（093）：宿主收到后打开分词窗口拆这条文字（剪贴板收起）。</summary>
    public event EventHandler<ClipEntry>? OpenWords;
    /// <summary>「JSON 工具」（issue 135）：内容像 JSON 的条目的行尾按钮、Ctrl+B，以及操作列表。宿主打开窗口，剪贴板收起。</summary>
    public event EventHandler<ClipEntry>? OpenJson;
    /// <summary>操作列表「存为备忘录」（123）：文字条目存成一条新备忘录。</summary>
    public event EventHandler<ClipEntry>? SaveMemo;
    /// <summary>操作列表「存入密钥库」（PANE-99）：宿主打开设置 → Agent 接口的存入表单（剪贴板收起）。</summary>
    public event EventHandler<ClipEntry>? SaveToVault;
    public void Words(ClipRow row) { if (row.CanRecognize) OpenImage?.Invoke(this, row.Entry); else if (row.LikeJson) OpenJson?.Invoke(this, row.Entry); else OpenWords?.Invoke(this, row.Entry); }
    /// <summary>识别图片（162）：图片条目的行尾按钮、操作列表、Ctrl+B。</summary>
    public event EventHandler<ClipEntry>? OpenImage;

    public void TogglePin(ClipRow row) => history.SetPinned(row.Entry.Id, !row.Entry.Pinned);

    public void Delete(ClipRow row)
    {
        // 原型：淡出 + 右移 24px，--dur-fast，然后从历史里删掉
        if (ContainerOf(row) is not { } el) { history.Delete(row.Entry.Id); return; }
        highlight.Hide();
        var visual = ElementCompositionPreview.GetElementVisual(el);
        var c = visual.Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(el, true);
        var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0), new Vector2(0, 1));
        var duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurFast"));
        var fade = c.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1, 0, ease);
        fade.Duration = duration;
        var slide = c.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(1, new Vector3(24, 0, 0), ease);
        slide.Duration = duration;
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation", slide);
        batch.End();
        batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            var from = el.ActualHeight;
            var collapse = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = from, To = 0, EnableDependentAnimation = true,
                Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurFast") * ((App)Application.Current).Glass.Current.MotionSpeed),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut },
            };
            var story = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(collapse, el);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(collapse, "Height");
            story.Children.Add(collapse);
            story.Completed += (_, _) => history.Delete(row.Entry.Id);
            story.Begin();
        });
    }

    // ---------------- 底部快捷键提示 ----------------

    // 启动器停用时不列「Tab 交给启动器」（055）；启动器状态变了下次呼出时重建
    // 按键提示（2026-11-23）：设置「按键提示」三档——收起为按钮（默认，搜索框右边的键盘按钮，悬停浮出全部快捷键）/ 常驻显示（底栏只列最常用的五项）/ 不显示。
    // 模式里（操作列表、标签、编辑）列那个模式的键
    void BuildFoot()
    {
        var hints = ((App)Application.Current).Store.Current.Clipboard.KeyHints;
        FootBar.Visibility = hints == Settings.ClipKeyHints.Always ? Visibility.Visible : Visibility.Collapsed;
        HintsButton.Visibility = hints == Settings.ClipKeyHints.Button ? Visibility.Visible : Visibility.Collapsed;
        bool send = ModuleGate.On(Contracts.ModuleIds.Launcher), words = ModuleGate.On(Contracts.ModuleIds.Words), json = ModuleGate.On(Contracts.ModuleIds.Json) && (!words || SelectedRow is { LikeJson: true });
        (string[] keys, string label)[] compact, full;
        if (mode == ClipMode.Menu) compact = full = [(["↑", "↓"], Strings.Clipboard_Select), (["Enter"], Strings.Common_Execute), (["1~9"], Strings.Clipboard_RunNumber), (["Esc"], Strings.Common_Back)];
        else if (mode == ClipMode.Tags) compact = full = [(["↑", "↓"], Strings.Clipboard_Select), (["Enter"], Strings.Clipboard_TagToggle), (["Esc"], Strings.Common_Done)];
        else if (mode == ClipMode.Edit) compact = full = [(["Ctrl", "+", "S"], Strings.Common_Save), (["Ctrl", "+", "Enter"], Strings.Clipboard_SaveAndPaste), (["Esc"], Strings.Clipboard_Discard)];
        else if (ForLauncher) compact = full = [(["↑", "↓"], Strings.Clipboard_Select), (["Enter"], Strings.Clipboard_FillLauncher), (["Esc"], Strings.Clipboard_BackToLauncher)];
        else
        {
            // 可改的键（PANE-24）照设置写；清掉了快捷键的那一项不列
            var shift = SelectedRow?.Entry.Kind == ClipKind.Files ? Strings.Clipboard_PastePath : Strings.Clipboard_PlainText;
            bool screen = ModuleGate.On(Contracts.ModuleIds.Screenshot);
            static (string[], string)[] Opt(string action, string label, bool when = true) =>
                when && Settings_.KeyFor(action) is { } h ? [([.. HotkeyBox.Names(h).SelectMany((n, i) => i == 0 ? new[] { n } : ["+", n])], label)] : [];
            compact = [(["Enter"], Strings.Common_Paste), .. Opt(ClipKeyActions.PlainPaste, shift), (["Alt", "+", "1~9"], Strings.Clipboard_QuickPaste),
                .. Opt(ClipKeyActions.More, Strings.Launcher_MoreActions), .. Opt(ClipKeyActions.Send, Strings.Clipboard_SendToLauncher, send)];
            full = [(["↑", "↓"], Strings.Clipboard_Select), .. compact, .. Opt(ClipKeyActions.Copy, Strings.Common_Copy), .. Opt(ClipKeyActions.Tags, Strings.Clipboard_Tags), .. Opt(ClipKeyActions.Edit, Strings.Common_Edit),
                .. Opt(ClipKeyActions.Pin, Strings.Clipboard_Pin), .. Opt(ClipKeyActions.Words, json ? Strings.Module_Json_Name : Strings.Words_Open, words || json),
                .. Opt(ClipKeyActions.PinPanel, Strings.Clipboard_PinPanel), .. Opt(ClipKeyActions.Delete, Strings.Common_Delete),
                .. Opt(ClipKeyActions.NextFilter, Strings.Clipboard_NextFilter), .. Opt(ClipKeyActions.PinToScreen, Strings.Clipboard_PinToScreen, screen)];
        }
        var key = string.Join("|", compact.Select(c => string.Concat(c.keys) + c.label)) + "/" + string.Join("|", full.Select(c => string.Concat(c.keys) + c.label)) + "/" + hints;
        if (key == footKey) return;
        footKey = key;
        KeyHints.Fill(Foot, compact, HintLabelProto, KbdProto);
        KeyHints.Fill(HintsList, full, HintLabelProto, KbdProto);
    }
    string footKey = "";

    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer hintsTimer;
    bool hintsWant;
    void OnHintsEnter(object sender, PointerRoutedEventArgs e) => QueueHints(true, 200);
    void OnHintsExit(object sender, PointerRoutedEventArgs e) => QueueHints(false, 120);
    void OnHintsClick(object sender, RoutedEventArgs e) { hintsTimer.Stop(); ShowHints(HintsPop.Opacity < 0.5); }
    void QueueHints(bool show, double ms) { hintsWant = show; hintsTimer.Stop(); hintsTimer.Interval = TimeSpan.FromMilliseconds(ms); hintsTimer.Start(); }
    void ShowHints(bool show)
    {
        if (show) BuildFoot();
        HintsPop.Opacity = show ? 1 : 0;
        HintsPop.IsHitTestVisible = show;
    }

    // ---------------- 拖动上下边缘改高度（2026-11-23） ----------------

    double dragStart;
    void WireGrips()
    {
        foreach (var grip in new[] { TopGrip, BottomGrip })
        {
            grip.Started += (_, _) => dragStart = ActualHeight > 0 ? ActualHeight : StoredHeight();
            grip.Dragged += (_, dy) =>
            {
                var d = dy / (XamlRoot?.RasterizationScale ?? 1);
                HeightDragged?.Invoke(this, (grip.FromTop ? dragStart - d : dragStart + d, grip.FromTop));
            };
            grip.Completed += (_, _) => { openHeight = ActualHeight; SaveHeight(Math.Round(ActualHeight)); };   // 随内容时拖出来的是上限
            grip.Reset += (_, _) => { SaveHeight(0); openHeight = DefaultHeight; SizeRequested?.Invoke(this, new Size(width, DefaultHeight)); };
        }
        // 拖动左右边缘改宽度（issue 124）：同上下边缘，实时改（不走弹簧），松手存 PanelWidth；双击归零回到设置里选的档位
        foreach (var grip in new[] { LeftGrip, RightGrip })
        {
            grip.Started += (_, _) => widthStart = width;
            grip.Dragged += (_, dx) => WidthDragged?.Invoke(this, (PanelResize.Dragged(widthStart, dx / (XamlRoot?.RasterizationScale ?? 1), grip.FromLeft), grip.FromLeft));
            grip.Completed += (_, _) => { if (Math.Abs(width - widthStart) >= 0.5) SaveWidth(Math.Round(width)); };   // 只点了一下没拖：不把档位变成自定义宽度
            grip.Reset += (_, _) => { SaveWidth(0); WidthDragged?.Invoke(this, (PanelWidth, grip.FromLeft)); };
        }
    }

    double widthStart;
    void Rehighlight()
    {
        var el = InMode ? opSel >= 0 ? OpList.ContainerFromIndex(opSel) as FrameworkElement : null : selected >= 0 ? ElementAt(selected) : null;
        if (el is not null) highlight.MoveTo(el, animate: false);
    }
    /// <summary>宿主改好面板宽度后交回实际宽度（DIP）：内容跟着排，之后新画的条目（缩略图）按新列宽算。</summary>
    public void ApplyWidth(double w)
    {
        if (!(w > 0)) return;
        width = w;
        Root.Width = w;
    }

    static void SaveWidth(double w)
    {
        var app = (App)Application.Current;
        app.Store.Save(app.Store.Current with { Clipboard = app.Store.Current.Clipboard with { PanelWidth = w } });
    }

    static void SaveHeight(double h)
    {
        var app = (App)Application.Current;
        app.Store.Save(app.Store.Current with { Clipboard = app.Store.Current.Clipboard with { PanelHeight = h } });
    }

    // ---------------- 小工具 ----------------

    void HideClearButton()
    {
        if (FindDescendant<Button>(Input, "DeleteButton") is { } b) { b.MinWidth = 0; b.Width = 0; b.Opacity = 0; b.IsHitTestVisible = false; b.IsTabStop = false; }   // 模板给了最小宽度，只设 Width 不够
    }

    static T? FindDescendant<T>(DependencyObject root, string? name = null) where T : FrameworkElement
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t && (name is null || t.Name == name)) return t;
            if (FindDescendant<T>(child, name) is { } found) return found;
        }
        return null;
    }
}
