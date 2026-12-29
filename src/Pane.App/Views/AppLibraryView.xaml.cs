// 应用库（设计负责人，2026-12-09，issue 108，任务 196）。照原型 prototype/app-library.html，规则见 docs/design.md「应用库」。
// 这个文件：面板外壳、格子的样子和摆放、按字母 / 自定义、搜索、字母索引、选中、悬停与键盘、底栏、关闭按钮与失焦收起。
// 文件夹卡片、操作列表和它们的磨砂在 AppLibraryView.Menu.cs，拖动在 AppLibraryView.Drag.cs，底栏两头的快捷入口在 AppLibraryView.Quick.cs。
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Services.Launcher;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views;

/// <summary>应用库要宿主做的事：打开一项（同启动器 Enter，宿主收起面板）、附加操作（启动器同一个服务）、设置快捷键（同启动器 Ctrl+K）、执行底栏的快捷入口（<see cref="AppLibraryQuick"/>，电源的二次确认已在界面上做完）。</summary>
internal sealed record AppLibraryHost(Func<LauncherItem, Task> Open, ILauncherItemActions? Actions, Action<LauncherItem>? SetHotkey, Func<AppLibraryQuick, Task> Quick);

public sealed partial class AppLibraryView : UserControl, IPanelView, IPanelFirstContent
{
    const double CellMin = 96, CellHeight = 108, CardCell = 96;
    /// <summary>悬停时图标放大（克制：只比原来大 5%，弹簧过渡 --dur-normal）。</summary>
    const float HoverScale = 1.05f;
    static readonly char[] Letters = [.. "ABCDEFGHIJKLMNOPQRSTUVWXYZ#"];
    static readonly AppLibrarySnapshot NoSnapshot = new([], [], [], new HashSet<string>(), false);

    /// <summary>一个格子：应用或文件夹。At 是在所在 Canvas 里的位置（不含滑动中的偏移），点击、拖动都按它判断。</summary>
    sealed class Tile
    {
        public required string Id;
        public required Grid Root;
        public required Grid Icon;
        public required TextBlock Label;
        public required Border Plate;
        public required string Signature;
        public AppLibraryApp? App;
        public AppLibraryFolder? Folder;
        public bool Hidden;
        public long ScaleSettlesAt;
        public Rect At;
        public bool Placed;
        public string Name => Folder?.Name ?? App?.Item.Title ?? "";
    }

    readonly IAppLibrary? library;
    readonly AppLibraryHost host;
    readonly SlidingHighlight highlight, cardHighlight, menuHighlight;
    PaneSegmented? mode;
    bool showing, custom, showHidden;
    string query = "";

    AppLibrarySnapshot snap = NoSnapshot;
    Dictionary<string, AppLibraryApp> apps = [];
    Dictionary<string, AppLibraryFolder> folders = [];
    Dictionary<string, string> parentOf = [];
    /// <summary>自定义排列的顶层顺序（同 Snapshot.Order，含已隐藏的）。拖动中就地改，松开再交给服务。</summary>
    List<string> order = [];

    readonly Dictionary<string, Tile> pool = [], cardPool = [];
    readonly Dictionary<char, Grid> letterCells = [];
    List<Tile> tiles = [];
    readonly List<(char Letter, Rect At, int Next)> letterAt = [];
    readonly Dictionary<char, Border> railItems = [];
    int selected = -1;
    string? footNote;
    PinyinTable? pinyin;
    readonly Dictionary<string, string> folderKeys = [];

    public Size PreferredSize { get; private set; } = new(960, 680);
    public UIElement? DragRegion => null;
    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;

    internal AppLibraryView(IAppLibrary? library, AppLibraryHost host)
    {
        this.library = library;
        this.host = host;
        InitializeComponent();
        highlight = new SlidingHighlight(HighlightLayer);
        cardHighlight = new SlidingHighlight(CardHighlight);
        menuHighlight = new SlidingHighlight(MenuHighlight, _ => ((CornerRadius)Application.Current.Resources["PaneRadiusControl"]).TopLeft);
        float blur = (float)GlassParameters.Token("PaneOverlayBlur");
        cardFrost = new RegionFrost(CardFrost, blur);
        menuFrost = new RegionFrost(MenuFrost, blur);
        cardMenuFrost = new RegionFrost(CardMenuFrost, blur);
        // 卡片、菜单的透明度在合成层上做：磨砂的模糊程度用表达式绑在它上面（RegionFrost），打开、收起逐帧同步
        // 压暗层也在合成层上淡入淡出（--dur-normal --ease-smooth，同原型），和卡片同一帧开始
        cardVisual = ElementCompositionPreview.GetElementVisual(CardShell);
        dimVisual = ElementCompositionPreview.GetElementVisual(Dim);
        menuVisual = ElementCompositionPreview.GetElementVisual(Menu);
        cardVisual.Opacity = 0;
        dimVisual.Opacity = 0;
        menuVisual.Opacity = 0;
        Card.Background = OverlaySolidProto.Background;
        Menu.Background = OverlaySolidProto.Background;
        // 换主题：格子、字母格里的画刷是建的时候拷过去的，全部重建（磨砂是旧主题的快照，一起重拍）
        ActualThemeChanged += (_, _) =>
        {
            if (!showing || drag is not null) return;
            Land(follow: false);
            EndMorph(follow: false);
            MorphLayer.Children.Clear();
            HideMenu();
            cardFrost.Clear();
            hovered = null;
            MakeMode();
            MakeQuick();
            Board.Children.Clear();
            CardBoard.Children.Clear();
            pool.Clear();
            cardPool.Clear();
            letterCells.Clear();
            Update(flip: false);
            if (openFolder is not null) FrostCard();
        };
        foreach (var l in Letters)
        {
            var b = new Border { Width = 20, Height = 18, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = null,
                Child = new TextBlock { Text = l.ToString(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = RailProto.FontFamily, FontSize = RailProto.FontSize, FontWeight = RailProto.FontWeight } };
            railItems[l] = b;
            RailLetters.Children.Add(b);
        }
        var fast = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurFast"));
        Card.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurNormal")) };
        Bubble.OpacityTransition = new ScalarTransition { Duration = fast };
        PreviewKeyDown += OnKey;
        Root.PointerMoved += OnRootMoved;
        Root.PointerReleased += OnRootReleased;
        Root.PointerCaptureLost += OnRootCaptureLost;
        Root.PointerCanceled += (_, _) => DiscardFrostPress();
        Root.PointerExited += (_, e) => { if (frostPress?.Pointer == e.Pointer.PointerId) DiscardFrostPress(); };
        Root.AddHandler(PointerPressedEvent, new PointerEventHandler(OnRootPressed), true);
    }

    // ---------------- 面板 ----------------

    public void OnShowing(PanelShowContext context)
    {
        if (context.AnchorPhysical is { } point)
        {
            var monitor = GlassPanel.MonitorFromPoint(new GlassPanel.Point { X = (int)point.X, Y = (int)point.Y }, 2);
            var info = new GlassPanel.MonitorInfo { Size = Marshal.SizeOf<GlassPanel.MonitorInfo>() };
            if (GlassPanel.GetMonitorInfoW(monitor, ref info))
            {
                GlassPanel.GetDpiForMonitor(monitor, 0, out var dpi, out _);
                double scale = dpi > 0 ? dpi / 96.0 : 1;
                PreferredSize = new(Math.Clamp((info.Work.Right - info.Work.Left) / scale - 48, 480, 960),
                    Math.Clamp((info.Work.Bottom - info.Work.Top) / scale - 120, 360, 680));
                SizeRequested?.Invoke(this, PreferredSize);
            }
        }
        if (!showing && library != null) library.Changed += Changed;
        showing = true;
        pointer.Rest();
        Width = PreferredSize.Width;
        Height = PreferredSize.Height;
        bool arrange = ((App)Application.Current).Store.Current.AppLibrary.Arrange == AppLibraryArrange.Custom;
        custom = arrange;
        MakeMode();
        MakeQuick();
        library?.Refresh();
        selected = 0;
        holdIcons = true;
        try { Update(flip: false); }
        finally { holdIcons = false; }
        LoadFirstIcons();
        Scroller.ChangeView(null, 0, null, true);
    }

    public void OnShown()
    {
        LoadRestIcons();
        Input.Focus(FocusState.Programmatic);
        WatchForeground(true);
        Foot();   // 第一次显示时底栏刚量出真实宽度，按键提示重排一次
        DesignPreview();
    }

    public void OnHidden()
    {
        DiscardFrostPress();
        Disarm();
        showing = false;
        WatchForeground(false);
        if (library != null) library.Changed -= Changed;
        StopLoop();
        // 面板已经藏起来了（宿主 Gone 之后才调这里）：浮层直接归零、磨砂直接还原
        cardVisual.StopAnimation("Opacity");
        cardVisual.Opacity = 0;
        dimVisual.StopAnimation("Opacity");
        dimVisual.Opacity = 0;
        cardFrost.Clear();
        hovered = null;
        Land(follow: false);
        EndMorph(follow: false);
        MorphLayer.Children.Clear();
        CancelDrag(render: false);
        HideMenu();
        CloseFolder(reselect: false, render: false);
        query = "";
        Input.Text = "";
        showHidden = false;
        footNote = null;
        // 收起就放掉格子和位图，常驻不占内存（下次打开重建，几百个格子很快）
        Board.Children.Clear();
        CardBoard.Children.Clear();
        pool.Clear();
        cardPool.Clear();
        letterCells.Clear();
        tiles = [];
        cardTiles = [];
        pictures.Clear();
        heldIcons.Clear();
        restIcons.Clear();
        pinyin = null;
        folderKeys.Clear();
        highlight.Hide();
    }

    // 界面自己改了布局（拖动放下、菜单操作）会马上拿新快照重画，服务随后发来的同一份快照不再重画一遍：
    // 松手那一帧本来就要建格子、重排，多画一遍要再占 3～4 ms（PANE-59 实测）
    void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (library is not null && ReferenceEquals(library.Current, snap)) return;
        Update(flip: true);
    });

    /// <summary>取服务的最新快照重画。拖动中不动本地顺序（松开时才交给服务）。</summary>
    void Update(bool flip)
    {
        if (!showing) return;
        snap = library?.Current ?? NoSnapshot;
        apps = snap.Apps.ToDictionary(a => a.Item.Id);
        folders = snap.Folders.ToDictionary(f => f.Id);
        parentOf = [];
        foreach (var f in snap.Folders) foreach (var id in f.Items) parentOf[id] = f.Id;
        if (drag is null) order = [.. snap.Order];
        if (openFolder is { } open && !folders.ContainsKey(open)) CloseFolder(reselect: false, render: false);
        Render(flip);
        if (openFolder is not null && drag is null) { RenderCard(flip); FrostCardSoon(); }
    }

    // 分段控件拿的是建它那一刻的主题画刷：每次打开、换主题时重建
    void MakeMode()
    {
        mode = new PaneSegmented([("alpha", Strings.AppLibrary_ByLetter), ("custom", Strings.AppLibrary_Custom)], custom ? "custom" : "alpha",
            SegStrongProto, SegProto, FillProto.Background, FillProto.BorderBrush);
        mode.Changed += (_, v) => SetMode(v == "custom", save: true);
        ModeHost.Child = mode;
    }

    void SetMode(bool value, bool save)
    {
        if (custom == value && !save) return;
        custom = value;
        if (save)
        {
            var store = ((App)Application.Current).Store;
            var a = store.Current.AppLibrary;
            var next = value ? AppLibraryArrange.Custom : AppLibraryArrange.Alphabet;
            if (a.Arrange != next) store.Save(store.Current with { AppLibrary = a with { Arrange = next } });
        }
        selected = 0;
        CloseFolder(reselect: false, render: false);
        Render(flip: false);
        Scroller.ChangeView(null, 0, null, true);
        Input.Focus(FocusState.Programmatic);
    }

    void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        HideClearButton(Input);
        var q = Input.Text.Trim();
        if (q == query) return;
        query = q;
        selected = 0;
        HideMenu();
        CloseFolder(reselect: false, render: false);
        Render(flip: false);
        Scroller.ChangeView(null, 0, null, true);
    }

    void OnToggleHidden(object sender, RoutedEventArgs e)
    {
        showHidden = !showHidden;
        Render(flip: true);
        Input.Focus(FocusState.Programmatic);
    }

    void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 0.5) return;
        HideMenu();
        Render(flip: false);
        if (openFolder is not null) { RenderCard(flip: false); FrostCardSoon(); }
    }

    // ---------------- 内容 ----------------

    bool Visible(string id) => !snap.Hidden.Contains(id);
    IEnumerable<string> FolderVisibleItems(AppLibraryFolder f) => f.Items.Where(id => apps.ContainsKey(id) && Visible(id));
    bool Searching => query.Length > 0;

    /// <summary>顶层：不在任何文件夹里的可见应用 + 至少有一个可见应用的文件夹。拖出卡片的那一项在松开前也算顶层（自定义时占位）。</summary>
    bool TopLevel(string id) => folders.TryGetValue(id, out var f)
        ? FolderVisibleItems(f).Any()
        : apps.ContainsKey(id) && Visible(id) && (!parentOf.ContainsKey(id) || drag is { Left: true } d && d.Id == id);

    string SortKey(string id) => folders.TryGetValue(id, out var f) ? FolderKey(f.Name) : apps[id].SortKey;

    char LetterOf(string id)
    {
        if (apps.TryGetValue(id, out var a)) return a.Letter;
        var key = SortKey(id);
        char c = key.Length > 0 ? char.ToUpperInvariant(key[0]) : '#';
        return c is >= 'A' and <= 'Z' ? c : '#';
    }

    // 文件夹名的排序键：同应用，中文按拼音（索引同一张拼音表；只在有非 ASCII 字时才读表，收起面板就放掉）
    string FolderKey(string name)
    {
        if (folderKeys.TryGetValue(name, out var key)) return key;
        key = name.ToLowerInvariant();
        if (!name.All(char.IsAscii))
        {
            try { pinyin ??= new PinyinTable(); key = pinyin.Create(name).SortKey().ToLowerInvariant(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return folderKeys[name] = key;
    }

    void Render(bool flip)
    {
        DiscardFrostPress();
        if (!showing) return;
        var entries = new List<(FrameworkElement El, Tile? Tile)>();
        var next = new List<Tile>();
        letterAt.Clear();
        var letters = new List<char>();
        bool searching = Searching, alpha = !custom && !searching;

        ResultsLabel.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;
        if (!snap.Ready && snap.Apps.Count == 0)
        {
            EmptyText.Text = Strings.AppLibrary_Loading;
            EmptyText.Visibility = Visibility.Visible;
        }
        else if (searching)
        {
            // 搜索：名字、拼音、首字母、别名（服务同启动器）；名字以搜索词开头的排前面。文件夹里的也搜出来，平铺不分段
            var hits = (library?.Search(query) ?? []).Select((a, i) => (a, i))
                .OrderBy(x => x.a.Item.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x.i).Select(x => x.a).ToList();
            foreach (var a in hits) Add(a.Item.Id, false);
            if (hits.Count > 0)
            {
                ResultsLabel.Text = string.Format(Strings.AppLibrary_Results, hits.Count);
                ResultsLabel.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyText.Text = Strings.AppLibrary_NoResults;
                EmptyText.Visibility = Visibility.Visible;
            }
        }
        else if (alpha)
        {
            var top = order.Where(TopLevel).Concat(snap.Apps.Select(a => a.Item.Id).Where(id => !order.Contains(id) && TopLevel(id))).Distinct()
                .OrderBy(id => LetterOf(id) == '#').ThenBy(SortKey, StringComparer.Ordinal).ToList();
            char current = '\0';
            foreach (var id in top)
            {
                char l = LetterOf(id);
                if (l != current)
                {
                    current = l;
                    letters.Add(l);
                    var cell = LetterCell(l);
                    letterAt.Add((l, default, next.Count));
                    entries.Add((cell, null));
                }
                Add(id, false);
            }
        }
        else
        {
            // 自定义：照用户排的顺序；还没排过的（服务没来得及放进 Order 的）接在最后
            foreach (var id in order.Where(TopLevel).Concat(snap.Apps.Select(a => a.Item.Id).Where(id => !order.Contains(id) && TopLevel(id))).Distinct()) Add(id, false);
        }
        // 已隐藏的：点了「显示」才出，半透明排在最后
        int hiddenApps = snap.Hidden.Count(id => apps.TryGetValue(id, out var a) && a.Item.Kind == LauncherItemKind.App);
        if (!searching && showHidden)
            foreach (var a in snap.Apps.Where(a => snap.Hidden.Contains(a.Item.Id))) Add(a.Item.Id, true);
        MoreRow.Visibility = !searching && snap.Hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreText.Text = string.Format(Strings.AppLibrary_HiddenCount, snap.Hidden.Count);
        MoreButtonText.Text = showHidden ? Strings.AppLibrary_HideHidden : Strings.AppLibrary_ShowHidden;

        Count.Text = searching ? "" : string.Format(Strings.AppLibrary_Count, snap.Apps.Count(a => a.Item.Kind == LauncherItemKind.App) - hiddenApps);
        bool rail = alpha;
        RailColumn.Width = new GridLength(rail ? 28 : 0);
        Rail.Visibility = rail ? Visibility.Visible : Visibility.Collapsed;

        // 摆放：每项占一格，格子 96 起撑满整行
        double width = Math.Max(CellMin, (Scroller.ActualWidth > 0 ? Scroller.ActualWidth : PreferredSize.Width - 28) - 24);
        int cols = Math.Max(1, (int)Math.Floor(width / CellMin));
        double cw = Math.Floor(width / cols * 100) / 100;
        Place(Board, entries, cols, cw, CellHeight, flip);
        Contents.UpdateLayout();   // 新格子先量好尺寸，选中框和字母索引按实际位置算
        for (int i = 0; i < letterAt.Count; i++)
        {
            var (l, _, n) = letterAt[i];
            var cell = letterCells[l];
            letterAt[i] = (l, new Rect(Canvas.GetLeft(cell), Canvas.GetTop(cell), cw, CellHeight), n);
        }
        foreach (var (l, b) in railItems)
        {
            bool on = letters.Contains(l);
            ((TextBlock)b.Child).Foreground = on ? RailProto.Foreground : RailOffProto.Foreground;
            b.Opacity = on ? 1 : 0.5;
        }

        tiles = next;
        // 拖动中的原格、飞回途中的落点格子：重画后（格子可能重建）保持它们的样子
        if (drag is { InCard: false } d && pool.TryGetValue(d.Id, out var lifted)) Lifted(lifted, custom ? 0 : 0.3);
        KeepLanding(false);
        KeepMorph();
        if (selected >= tiles.Count) selected = tiles.Count - 1;
        if (selected < 0 && tiles.Count > 0) selected = 0;
        if (drag is null && landing is null && openFolder is null && menuFor is null && !holdSelect) Select(selected, scroll: false, animate: flip);
        else if (openFolder is null && (drag is not null || landing is not null || holdSelect)) highlight.Hide();
        UpdateRailCurrent();
        Foot();

        void Add(string id, bool hiddenLook)
        {
            var t = TileFor(pool, id, hiddenLook);
            if (t is null) return;
            next.Add(t);
            entries.Add((t.Root, t));
        }
    }

    Grid LetterCell(char l)
    {
        if (letterCells.TryGetValue(l, out var cell)) return cell;
        // 透明底：浮层磨砂拍快照（RenderTargetBitmap）时按整格拍，不然只拍到字母那一小块、被拉伸到整格
        cell = new Grid { Height = CellHeight, Padding = new Thickness(4, 12, 4, 0), IsHitTestVisible = false, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        cell.Children.Add(new TextBlock
        {
            Text = l.ToString(), Width = 52, Height = 52, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            TextAlignment = TextAlignment.Center, FontFamily = LetterProto.FontFamily, FontSize = LetterProto.FontSize, FontWeight = LetterProto.FontWeight,
            Foreground = LetterProto.Foreground, Padding = new Thickness(0, 9, 0, 0),
        });
        ElementCompositionPreview.SetIsTranslationEnabled(cell, true);
        return letterCells[l] = cell;
    }

    /// <summary>把这些格子摆进 Canvas，移走不再出现的；位置变了的从旧位置滑过来（原型 FLIP，--dur-normal + spring）。</summary>
    void Place(Canvas board, List<(FrameworkElement El, Tile? Tile)> entries, int cols, double cw, double ch, bool flip)
    {
        var keep = entries.Select(e => e.El).ToHashSet();
        for (int i = board.Children.Count - 1; i >= 0; i--)
        {
            var child = (FrameworkElement)board.Children[i];
            if (keep.Contains(child)) continue;
            board.Children.RemoveAt(i);
            if (child is Grid cell && letterCells.ContainsValue(cell)) { if (flip) LetterLeave(cell, board); }   // 没了的字母格淡出（Dissolve.cs）
        }
        var present = board.Children.ToHashSet();
        for (int i = 0; i < entries.Count; i++)
        {
            var (el, tile) = entries[i];
            double x = i % cols * cw, y = i / cols * ch;
            double ox = Canvas.GetLeft(el), oy = Canvas.GetTop(el);
            bool was = present.Contains(el);
            el.Width = cw;
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            if (!was)
            {
                board.Children.Add(el);
                if (flip && tile is null && ReferenceEquals(board, Board)) LetterAppear(el);   // 新冒出来的字母格淡入
            }
            if (tile is not null)
            {
                bool moved = tile.Placed && (Math.Abs(tile.At.X - x) > 0.5 || Math.Abs(tile.At.Y - y) > 0.5);
                if (flip && moved && was) Slide(el, tile.At.X - x, tile.At.Y - y);
                tile.At = new Rect(x, y, cw, ch);
                tile.Placed = true;
            }
            else if (flip && was && (Math.Abs(ox - x) > 0.5 || Math.Abs(oy - y) > 0.5)) Slide(el, ox - x, oy - y);
        }
        int rows = (entries.Count + cols - 1) / cols;
        board.Width = cols * cw;
        board.Height = rows * ch;
    }

    void Slide(UIElement el, double dx, double dy)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        var c = v.Compositor;
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0, new Vector3((float)dx, (float)dy, 0));
        a.InsertKeyFrame(1, Vector3.Zero, c.CreateCubicBezierEasingFunction(new Vector2(0.25f, 1.05f), new Vector2(0.35f, 1f)));
        a.Duration = TimeSpan.FromMilliseconds(260);
        layoutSettlesAt = Environment.TickCount64 + (long)a.Duration.TotalMilliseconds;
        v.StartAnimation("Translation", a);
    }

    // ---------------- 格子 ----------------

    Tile? TileFor(Dictionary<string, Tile> cache, string id, bool hiddenLook)
    {
        var folder = folders.GetValueOrDefault(id);
        var app = folder is null ? apps.GetValueOrDefault(id) : null;
        if (folder is null && app is null) return null;
        string sig = folder is not null
            ? "f|" + folder.Name + "|" + string.Join(",", FolderVisibleItems(folder).Take(4).Select(i => apps[i].Item.Icon.ImagePath ?? apps[i].Item.Icon.Glyph))
            : "a|" + app!.Item.Title + "|" + app.Item.Icon.ImagePath + "|" + app.Item.Icon.Glyph + "|" + app.Item.Icon.GradientFrom + (hiddenLook ? "|h" : "");
        if (cache.TryGetValue(id, out var old) && old.Signature == sig) { old.App = app; old.Folder = folder; old.Hidden = hiddenLook; return old; }
        var t = Build(id, app, folder, hiddenLook, sig);
        if (old is not null)
        {
            // 换了样子（改名、文件夹里换了应用）：新格子接着旧格子的位置，旧的从画布上拿掉
            t.At = old.At; t.Placed = old.Placed;
            if (old.Root.Parent is Canvas c)
            {
                int i = c.Children.IndexOf(old.Root);
                Canvas.SetLeft(t.Root, Canvas.GetLeft(old.Root));
                Canvas.SetTop(t.Root, Canvas.GetTop(old.Root));
                c.Children[i] = t.Root;
            }
        }
        cache[id] = t;
        return t;
    }

    Tile Build(string id, AppLibraryApp? app, AppLibraryFolder? folder, bool hiddenLook, string sig)
    {
        var icon = new Grid { Width = 52, Height = 52, CenterPoint = new Vector3(26, 26, 0),
            ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurNormal")) } };
        FillIcon(icon, app, folder);
        var plate = new Border
        {
            Width = 64, Height = 64, CornerRadius = new CornerRadius(16), Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Background = SelectedProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
            Opacity = 0, Scale = new Vector3(0.8f, 0.8f, 1), CenterPoint = new Vector3(32, 32, 0),
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurFast")) },
            ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurNormal")) },
        };
        var name = new TextBlock
        {
            Text = folder?.Name ?? app!.Item.Title, FontFamily = NameProto.FontFamily, FontSize = NameProto.FontSize, Foreground = NameProto.Foreground,
            TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch, TextWrapping = TextWrapping.Wrap, MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = 15.6, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        var stack = new StackPanel { Spacing = 7, Padding = new Thickness(4, 12, 4, 0) };
        stack.Children.Add(icon);
        stack.Children.Add(name);
        var root = new Grid { Height = CellHeight, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        root.Children.Add(plate);
        root.Children.Add(stack);
        if (hiddenLook)
        {
            icon.Opacity = 0.45;
            name.Opacity = 0.45;
            // 右上角小眼睛：这是已隐藏的应用
            root.Children.Add(new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 8, 18, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Background = SelectedProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
                Child = Glyph("eye-off", 11, IconProto.Foreground),
            });
        }
        ElementCompositionPreview.SetIsTranslationEnabled(root, true);
        AutomationProperties.SetName(root, name.Text);
        return new Tile { Id = id, Root = root, Icon = icon, Label = name, Plate = plate, Signature = sig, App = app, Folder = folder, Hidden = hiddenLook };
    }

    /// <summary>图标 52：真实图标；没有位图的画渐变图块 + 白色线条图标；Pane 的能力是中性底；文件夹是 2 × 2 的小图标拼图。</summary>
    void FillIcon(Grid icon, AppLibraryApp? app, AppLibraryFolder? folder)
    {
        icon.Children.Clear();
        if (folder is not null)
        {
            icon.Children.Add(new Border { CornerRadius = new CornerRadius(13), Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1) });
            var grid = new Grid { Width = 40, Height = 40, ColumnSpacing = 4, RowSpacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
            int i = 0;
            foreach (var id in FolderVisibleItems(folder).Take(4))
            {
                var mini = Mini(apps[id].Item);
                Grid.SetColumn(mini, i % 2);
                Grid.SetRow(mini, i / 2);
                grid.Children.Add(mini);
                i++;
            }
            icon.Children.Add(grid);
            return;
        }
        var item = app!.Item;
        if (Picture(item.Icon.ImagePath) is { } picture) { icon.Children.Add(new Image { Width = 52, Height = 52, Source = picture }); return; }
        if (Gradient(item.Icon) is { } gradient)
        {
            icon.Children.Add(new Border { CornerRadius = new CornerRadius(13), Background = gradient, BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x2E, 255, 255, 255)), BorderThickness = new Thickness(1) });
            var g = Glyph(item.Icon.Glyph, 28, new SolidColorBrush(Microsoft.UI.Colors.White));
            g.StrokeWidth = 1.9;
            icon.Children.Add(g);
            return;
        }
        icon.Children.Add(new Border { CornerRadius = new CornerRadius(13), Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1) });
        icon.Children.Add(Glyph(item.Icon.Glyph, 28, IconStrongProto.Foreground));
    }

    FrameworkElement Mini(LauncherItem item)
    {
        if (Picture(item.Icon.ImagePath) is { } picture) return new Image { Width = 18, Height = 18, Source = picture };
        var g = Gradient(item.Icon);
        var glyph = Glyph(item.Icon.Glyph, 11, g is null ? IconProto.Foreground : new SolidColorBrush(Microsoft.UI.Colors.White));
        glyph.StrokeWidth = 2.2;
        return new Border
        {
            CornerRadius = new CornerRadius(5), Background = g ?? SelectedProto.Background,
            BorderBrush = g is null ? FillProto.BorderBrush : null, BorderThickness = new Thickness(g is null ? 1 : 0), Child = glyph,
        };
    }

    static PaneIcon Glyph(string glyph, double size, Brush brush) => new()
    {
        Glyph = glyph, Width = size, Height = size, Foreground = brush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    static Brush? Gradient(LauncherIcon icon) => icon.GradientFrom is { } from && icon.GradientTo is { } to
        ? new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
            GradientStops = { new GradientStop { Color = Hex(from), Offset = 0 }, new GradientStop { Color = Hex(to), Offset = 1 } },
        }
        : null;

    static Windows.UI.Color Hex(string s)
    {
        var v = Convert.ToUInt32(s.TrimStart('#'), 16);
        return Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    // 同一个图标只解码一次，按 2 倍显示尺寸（52 DIP）解码；收起面板就清掉
    static readonly Dictionary<string, BitmapImage> pictures = new(StringComparer.OrdinalIgnoreCase);
    ImageSource? Picture(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (pictures.TryGetValue(path, out var cached)) return cached;
        var image = new BitmapImage { DecodePixelWidth = 104, DecodePixelType = DecodePixelType.Logical };
        image.ImageOpened += (_, _) => imageRevision++;
        if (holdIcons) heldIcons.Add((image, path));
        else image.UriSource = new Uri(path);
        return pictures[path] = image;
    }

    // 打开时先只解码首屏的图标，宿主等它们到齐再现身（IPanelFirstContent）；其余的等淡入播完再加载，不和动画抢界面线程（issue 152：几百个应用一起解码，图标比文字晚出来）。
    // 格子照常全部建好，不影响滚动和字母跳转（PANE-74 否决过只建视口内的格子）
    bool holdIcons;
    readonly List<(BitmapImage Image, string Path)> heldIcons = [];
    readonly List<(BitmapImage Image, string Path)> restIcons = [];
    public Task FirstContent { get; private set; } = Task.CompletedTask;

    void LoadFirstIcons()
    {
        var first = tiles.Where(t => t.Placed && t.At.Y < PreferredSize.Height)
            .SelectMany(t => t.Folder is { } f ? FolderVisibleItems(f).Take(4).Select(id => apps[id].Item.Icon.ImagePath) : [t.App?.Item.Icon.ImagePath])
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = heldIcons.Where(i => first.Contains(i.Path)).ToList();
        restIcons.AddRange(heldIcons.Where(i => !first.Contains(i.Path)));
        heldIcons.Clear();
        var ready = new TaskCompletionSource();
        FirstContent = ready.Task;
        int left = now.Count + 1;
        void Done()
        {
            if (--left == 0) ready.TrySetResult();
        }
        foreach (var (image, path) in now)
        {
            image.ImageOpened += (_, _) => Done();
            image.ImageFailed += (_, _) => Done();
            image.UriSource = new Uri(path);
        }
        Done();
    }

    void LoadRestIcons()
    {
        foreach (var (image, path) in restIcons) image.UriSource = new Uri(path);
        restIcons.Clear();
    }

    // ---------------- 选中、键盘 ----------------

    List<Tile> ActiveTiles => openFolder is null ? tiles : cardTiles;
    int ActiveSelected { get => openFolder is null ? selected : cardSelected; set { if (openFolder is null) selected = value; else cardSelected = value; } }
    Tile? Selected => ActiveSelected >= 0 && ActiveSelected < ActiveTiles.Count ? ActiveTiles[ActiveSelected] : null;

    void Select(int index, bool scroll = true, bool animate = true, bool fade = false)
    {
        if (morph is { } m) m.Reveal = null;   // 解散过渡中换了选中项（键盘、悬停、重画）：不再等出来的应用到位淡入
        var list = ActiveTiles;
        int i = list.Count == 0 ? -1 : Math.Clamp(index, 0, list.Count - 1);
        if (i != ActiveSelected) footNote = null;
        ActiveSelected = i;
        var hl = openFolder is null ? highlight : cardHighlight;
        if (i < 0) hl.Hide();
        else
        {
            var t = list[i];
            hl.MoveTo(t.Root, animate, fade);
            if (scroll) Reveal(t);
        }
        Foot();
    }

    void Reveal(Tile t)
    {
        var sv = openFolder is null ? Scroller : CardScroller;
        var board = openFolder is null ? Board : CardBoard;
        if (sv.Content is not UIElement content) return;
        double top = board.TransformToVisual(content).TransformPoint(default).Y + t.At.Y;
        if (top - 4 < sv.VerticalOffset) sv.ChangeView(null, Math.Max(0, top - 4), null);
        else if (top + t.At.Height + 4 > sv.VerticalOffset + sv.ViewportHeight) sv.ChangeView(null, top + t.At.Height + 4 - sv.ViewportHeight, null);
    }

    /// <summary>上下：走到上一行 / 下一行横向最近的一项（同启动器）。</summary>
    void MoveVertical(int dir)
    {
        if (Selected is not { } cur) { Select(0); return; }
        double cx = cur.At.X + cur.At.Width / 2;
        var rows = ActiveTiles.Select((t, i) => (t, i)).Where(x => dir > 0 ? x.t.At.Y > cur.At.Y + 4 : x.t.At.Y < cur.At.Y - 4).ToList();
        if (rows.Count == 0) return;
        double rowY = dir > 0 ? rows.Min(x => x.t.At.Y) : rows.Max(x => x.t.At.Y);
        var best = rows.Where(x => Math.Abs(x.t.At.Y - rowY) < 4).OrderBy(x => Math.Abs(x.t.At.X + x.t.At.Width / 2 - cx)).First();
        Select(best.i);
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (!showing) return;
        if (Menu.Visibility == Visibility.Visible) { MenuKey(e); return; }
        if (drag is not null) { if (e.Key == VirtualKey.Escape) { e.Handled = true; CancelDrag(render: true); } return; }
        if (ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), TitleBox)) return;
        if (QuickKey(e)) { e.Handled = true; return; }
        bool ctrl = Down(VirtualKey.Control), alt = Down(VirtualKey.Menu), shift = Down(VirtualKey.Shift);
        switch (e.Key)
        {
            case VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down when alt && custom && !Searching && openFolder is null:
                Nudge(e.Key); break;
            case VirtualKey.Left: Select(ActiveSelected - 1); break;
            case VirtualKey.Right: Select(ActiveSelected + 1); break;
            case VirtualKey.Up: MoveVertical(-1); break;
            case VirtualKey.Down: MoveVertical(1); break;
            case VirtualKey.Enter:
                if (Selected is { } t)
                {
                    if (t.Folder is not null) PrepareFrostPress(t, false, default, null);
                    _ = Activate(t);
                }
                break;
            case VirtualKey.K when ctrl: if (Selected is { } m) _ = OpenMenu(m, null); break;
            case VirtualKey.F2 when openFolder is not null: TitleBox.Focus(FocusState.Programmatic); TitleBox.SelectAll(); break;
            case VirtualKey.Escape: Escape(); break;
            default:
                // 选中格子时直接打字也进搜索框
                if (!ctrl && !alt && !shift && !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), Input) && (e.Key is >= VirtualKey.A and <= VirtualKey.Z or >= VirtualKey.Number0 and <= VirtualKey.Number9))
                    Input.Focus(FocusState.Programmatic);
                return;
        }
        e.Handled = true;
    }

    static bool Down(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // Esc 分步：文件夹 → 搜索词 → 收起
    void Escape()
    {
        if (openFolder is not null) { CloseFolder(); return; }
        if (Input.Text.Length > 0) { Input.Text = ""; return; }
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>自定义排列：Alt+方向键把选中的那一项前后挪一格（上下挪一行），键盘也能排序。</summary>
    void Nudge(VirtualKey key)
    {
        if (Selected is not { } t || library is null) return;
        var visible = tiles.Where(x => !x.Hidden).Select(x => x.Id).ToList();
        int i = visible.IndexOf(t.Id);
        if (i < 0) return;
        int cols = Math.Max(1, (int)Math.Round(Board.Width / tiles[0].At.Width));
        int j = Math.Clamp(i + key switch { VirtualKey.Left => -1, VirtualKey.Right => 1, VirtualKey.Up => -cols, _ => cols }, 0, visible.Count - 1);
        if (j == i) return;
        var full = order.ToList();
        full.Remove(t.Id);
        int at = full.IndexOf(visible[j]) + (j > i ? 1 : 0);
        library.Move(t.Id, at);
        selected = j;
        Update(flip: true);
        Select(j);
    }

    async Task Activate(Tile t)
    {
        if (t.Folder is not null) { OpenFolder(t.Id); return; }
        if (t.App is { } a) await host.Open(a.Item);
    }

    // ---------------- 底栏 ----------------

    void Foot()
    {
        if (drag is not null)
        {
            FootWhat.Text = DropText();
            FillKeys([(["Esc"], Strings.Common_Cancel)]);
            return;
        }
        var t = Selected;
        string what = t is null ? "" : string.Format(Strings.Launcher_OpenTarget, t.Name);
        // 搜索时文件夹里的应用写出在哪个文件夹
        if (t is not null && Searching && parentOf.TryGetValue(t.Id, out var p) && folders.TryGetValue(p, out var f)) what += " · " + f.Name;
        FootWhat.Text = footNote ?? what;
        var keys = new List<(string[], string)> { (["Enter"], Strings.Common_Open), (["Ctrl", "+", "K"], Strings.Launcher_MoreActions) };
        if (custom && !Searching && openFolder is null) keys.Add((["Alt", "+", "← →"], Strings.AppLibrary_MoveHint));
        keys.Add((["Esc"], openFolder is not null ? Strings.Common_Back : Strings.Common_Close));
        FillKeys(keys);
    }

    // ---------------- 字母索引 ----------------

    bool scrubbing;

    void OnRailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double h = Math.Clamp((e.NewSize.Height - 16) / Letters.Length, 11, 18);
        foreach (var b in railItems.Values) b.Height = h;
    }

    void OnRailPressed(object sender, PointerRoutedEventArgs e)
    {
        scrubbing = true;
        Rail.CapturePointer(e.Pointer);
        Scrub(e);
        e.Handled = true;
    }

    void OnRailMoved(object sender, PointerRoutedEventArgs e) { if (scrubbing) Scrub(e); }

    void OnRailReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!scrubbing) return;
        scrubbing = false;
        Rail.ReleasePointerCaptures();
        Bubble.Opacity = 0;
        Input.Focus(FocusState.Programmatic);
    }

    void Scrub(PointerRoutedEventArgs e)
    {
        double y = e.GetCurrentPoint(RailLetters).Position.Y;
        double h = railItems[Letters[0]].Height;
        int i = (int)Math.Floor(y / h);
        if (i < 0 || i >= Letters.Length) return;
        char l = Letters[i];
        int at = letterAt.FindIndex(x => x.Letter == l);
        if (at < 0) return;
        Jump(at);
        var b = railItems[l];
        double cy = b.TransformToVisual(Body).TransformPoint(new Point(0, b.ActualHeight / 2)).Y;
        Bubble.Margin = new Thickness(0, cy - 24, 40, 0);
        BubbleText.Text = l.ToString();
        Bubble.Opacity = 1;
    }

    void Jump(int at)
    {
        var (_, rect, next) = letterAt[at];
        double top = Board.TransformToVisual(Contents).TransformPoint(default).Y + rect.Y - 4;
        Scroller.ChangeView(null, Math.Max(0, top), null, scrubbing);
        if (next < tiles.Count) Select(next, scroll: false);
    }

    // 滚动时收起操作列表：菜单底下的磨砂是打开那一刻的快照，内容一动就对不上了（菜单本来也该跟着收）
    void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        DiscardFrostPress();
        if (menuFor is not null && openFolder is null) HideMenu();
        UpdateRailCurrent();
    }

    // 当前字母 = 最上面一整行里第一个出现的字母（这一行没有字母格时，沿用上一个字母）；滚到底时是最后一个
    void UpdateRailCurrent()
    {
        if (custom || Searching || letterAt.Count == 0) return;
        double offset = Scroller.VerticalOffset, boardTop = Board.TransformToVisual(Contents).TransformPoint(default).Y;
        char cur = letterAt[0].Letter;
        double row = -1;
        foreach (var (l, r, _) in letterAt)
            if (r.Y + boardTop - 8 <= offset && r.Y != row) { cur = l; row = r.Y; }
        if (offset + Scroller.ViewportHeight >= Scroller.ExtentHeight - 2) cur = letterAt[^1].Letter;
        foreach (var (l, b) in railItems)
        {
            bool on = l == cur;
            b.Background = on ? SelectedProto.Background : null;
            b.BorderBrush = on ? FillProto.BorderBrush : null;
            if (b.Opacity >= 1) ((TextBlock)b.Child).Foreground = on ? RailOnProto.Foreground : RailProto.Foreground;
        }
    }

    // ---------------- 悬停 ----------------
    // 同启动器：指针移到哪一格，选中框就滑到哪一格（底栏跟着说这一格），键盘接着从这里走；
    // 指针下的图标再轻轻放大一点（HoverScale）。拖动、操作列表开着、按住字母索引时不跟。

    Tile? hovered;
    Controls.RestingPointer pointer;   // 静止的指针只放大图标，不改选中

    void OnBoardHover(object sender, PointerRoutedEventArgs e)
    {
        if (!showing || drag is not null || press is not null || menuFor is not null || scrubbing) return;
        bool card = ReferenceEquals(sender, CardBoard);
        if (!card && openFolder is not null) return;
        var t = HitTile(card, e.GetCurrentPoint((UIElement)sender).Position);
        // 飞回途中不跟，只记下指针停在哪一格：到位时选中框直接出现在那里（Land）
        if (landing is { } l) { l.Hovered = true; l.Hover = t; return; }
        Hover(t);
        if (!pointer.Moved() || t is null) return;
        int i = (card ? cardTiles : tiles).IndexOf(t);
        if (i >= 0 && i != ActiveSelected) Select(i, scroll: false);
    }

    void OnBoardLeave(object sender, PointerRoutedEventArgs e)
    {
        if (landing is { } l && !PaneHover.Inside((FrameworkElement)sender, e)) { l.Hovered = true; l.Hover = null; }   // 子元素的离开会冒泡上来，真离开了才算
        if (drag is null) Hover(null);
    }

    void Hover(Tile? t)
    {
        if (hovered == t) return;
        DiscardFrostPress();
        long until = Environment.TickCount64 + (long)Dur("PaneDurNormal").TotalMilliseconds;
        if (hovered is { } old) { old.ScaleSettlesAt = until; old.Icon.Scale = Vector3.One; }
        hovered = t;
        if (t is not null) { t.ScaleSettlesAt = until; t.Icon.Scale = new Vector3(HoverScale, HoverScale, 1); }
    }

    // ---------------- 关闭、失焦收起 ----------------

    void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    // 失焦收起的保险（2026-12-10，用户在正式版上遇到应用库点外面 / 切走不收起）：宿主 GlassPanel 按 WM_ACTIVATE 和「面板外按下鼠标」收起，
    // 这里再看一眼前台：面板打开后前台是过 Pane 自己的窗口，之后变成别的程序的窗口，就当失焦收起（走 CloseRequested，带收起过渡）。
    // 只认别的进程：Pane 自己的窗口（玻璃窗、设置、启动器）由宿主管；面板里的文件夹卡片、操作列表、改名都画在面板里，不换前台，不会误判。
    // 改名中收起照常保存（OnHidden → CloseFolder → CommitTitle）。
    Microsoft.UI.Dispatching.DispatcherQueueTimer? foregroundTimer;
    bool armed;

    void WatchForeground(bool on)
    {
        armed = false;
        if (!on) { foregroundTimer?.Stop(); return; }
        if (foregroundTimer is null)
        {
            foregroundTimer = DispatcherQueue.CreateTimer();
            foregroundTimer.Interval = TimeSpan.FromMilliseconds(120);
            foregroundTimer.Tick += (_, _) => CheckForeground();
        }
        foregroundTimer.Start();
        CheckForeground();
    }

    void CheckForeground()
    {
        if (!showing) { foregroundTimer?.Stop(); return; }
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1") return;   // 演示 / 截图同宿主：不因失焦收起
        nint fg = GetForegroundWindow();
        if (fg == 0) return;
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) { armed = true; return; }
        if (!armed || drag is not null) return;
        armed = false;
        foregroundTimer?.Stop();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    // TextBox 自带的「清空」叉号和原型不符，收掉（同启动器：有字、获得焦点时才延迟创建，排到这一轮布局之后再找）
    void HideClearButton(TextBox box) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (Find(box) is { } b && b.Width != 0) { b.MinWidth = 0; b.Width = 0; b.Opacity = 0; b.IsHitTestVisible = false; b.IsTabStop = false; }
    });

    static Button? Find(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { Name: "DeleteButton" } b) return b;
            if (Find(child) is { } found) return found;
        }
        return null;
    }

    // ---------------- 设计预览（PANE_DESIGN_APPLIBRARY） ----------------
    // custom：自定义排列；q=词：搜索；folder=名字：打开文件夹；menu=名字：打开这一项的操作列表；hidden：显示已隐藏的；hover=名字：指针停在这一格上；
    // loop=folder:名字 / menu:名字 / sub:名字：每 1.4 秒开合一次文件夹卡片、操作列表，或在操作列表和「移到文件夹」子菜单之间切换（录连续帧看浮层开合用）
    // quick=shutdown：电源入口停在「再点一次…」（restart、sleep 同理）；narrow：底栏按窄面板只留图标
    // drop=种类：模拟一次拖动，看拿起和这种落点的收尾（种类见 Drag.cs 末尾）
    void DesignPreview()
    {
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_APPLIBRARY") is not { Length: > 0 } spec) return;
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var (key, value) = part.IndexOf('=') is var i and >= 0 ? (part[..i], part[(i + 1)..]) : (part, "");
            switch (key)
            {
                case "custom": SetMode(true, save: false); MakeMode(); break;
                case "hidden": showHidden = true; Render(flip: false); break;
                case "q": Input.Text = value; break;
                case "folder": if (snap.Folders.FirstOrDefault(f => f.Name == value) is { } f) OpenFolder(f.Id); break;
                case "hover":
                    if (ActiveTiles.FindIndex(t => t.Name == value) is var h and >= 0) { Select(h, scroll: true, animate: false); Hover(ActiveTiles[h]); }
                    break;
                case "menu":
                    if (ActiveTiles.FindIndex(t => t.Name == value) is var at and >= 0) { Select(at, scroll: true, animate: false); _ = OpenMenu(ActiveTiles[at], null); }
                    break;
                case "loop": Loop(value); break;
                case "quick": if (Enum.TryParse<AppLibraryQuick>(value, true, out var quick)) Arm(quick, hold: true); break;
                case "narrow": MakeQuick(narrow: true); Foot(); break;
                case "drop": _ = DesignDrop(value); break;
            }
        }
    }

    Microsoft.UI.Dispatching.DispatcherQueueTimer? loopTimer;

    void Loop(string spec)
    {
        var (kind, name) = spec.IndexOf(':') is var i and >= 0 ? (spec[..i], spec[(i + 1)..]) : (spec, "");
        StopLoop();
        loopTimer = DispatcherQueue.CreateTimer();
        loopTimer.Interval = TimeSpan.FromMilliseconds(1400);
        loopTimer.Tick += (_, _) =>
        {
            if (!showing) { StopLoop(); return; }
            switch (kind)
            {
                case "folder":
                    if (openFolder is not null) CloseFolder();
                    else if (snap.Folders.FirstOrDefault(f => f.Name == name) is { } f) OpenFolder(f.Id);
                    break;
                case "menu" or "sub":
                    if (menuFor is not null && kind == "menu") { HideMenu(); break; }
                    if (menuFor is not null) { menuSub = menuSub is null ? "folders" : null; menuSel = menuSub is null ? 0 : 2; LayoutMenu(); break; }
                    if (ActiveTiles.FindIndex(t => t.Name == name) is var at and >= 0) { Select(at, scroll: false, animate: false); _ = OpenMenu(ActiveTiles[at], null); }
                    break;
            }
        };
        loopTimer.Start();
    }

    void StopLoop() { loopTimer?.Stop(); loopTimer = null; }
}
