// 启动器结果在界面上的形态：分组（格子 / 列表 / 算式）和每一项。
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.Views.Controls;
using Windows.Foundation;

namespace Pane.Views.Launcher;

/// <summary>每一项在界面上是什么：决定排法、底部提示栏的说明和按键。</summary>
/// <remarks>Menu：Ctrl+K / 右键之后就地列出的附加操作（050）。Expand：折叠的板块里那一行「展开 N 项」（PANE-23），样式同「查看全部」。</remarks>
public enum LauncherCell { Calc, App, Command, Action, File, More, Attachment, Menu, Expand }

public sealed partial class LauncherRow : INotifyPropertyChanged
{
    public LauncherRow(LauncherItem item, int index, LauncherCell cell, string? number = null)
    {
        Item = item;
        Index = index;
        Cell = cell;
        Number = number;
        Match = new MatchedText(item.Title, item.Highlights);
        picture = Load(item.Icon.ImagePath);
        if (item.Icon.GradientFrom is { } from && item.Icon.GradientTo is { } to)
        {
            // 原型 linear-gradient(135deg, from, to)
            Gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = { new GradientStop { Color = Hex(from), Offset = 0 }, new GradientStop { Color = Hex(to), Offset = 1 } },
            };
        }
    }

    public LauncherItem Item { get; }
    public int Index { get; }
    public LauncherCell Cell { get; }
    public MatchedText Match { get; }
    string? warning;
    /// <summary>副标题；需要确认的命令（关机、重启）第一次执行时换成确认提示，执行失败时换成原因。</summary>
    public string? Subtitle => warning ?? Item.Subtitle;
    public void SetWarning(string? text) { if (warning == text) return; warning = text; Changed(nameof(Subtitle)); Changed(nameof(SubtitleVisibility)); }
    public Visibility SubtitleVisibility => string.IsNullOrEmpty(Subtitle) ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>文件的路径用等宽字体（原型 .row .s）；其余用界面字体。</summary>
    public FontFamily SubtitleFont => (Cell == LauncherCell.File || Item.Group == LauncherGroups.Terminal && Item.Id != "terminal:hint") && warning is null ? Mono : Pane.Hosting.GlassParameters.UiFont;   // 文件路径、终端命令用等宽
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    public string Glyph => Item.Icon.Glyph;
    /// <summary>「查看全部」行尾的键帽是 Tab（进文件窗口）；折叠板块的「展开 N 项」是 Enter（PANE-23）。</summary>
    public string MoreKey => Cell == LauncherCell.Expand ? "Enter" : "Tab";
    public string? Hotkey => Item.Hotkey;
    /// <summary>文件、文件夹行尾的类型标签（issue 82）：大写扩展名或「文件夹」。</summary>
    public string? TypeTag => Cell == LauncherCell.File && Item.Kind is LauncherItemKind.File or LauncherItemKind.Folder
        ? Pane.Views.Files.FileKinds.TypeTag(Item.Title, Item.Kind == LauncherItemKind.Folder) : null;
    public Visibility TypeTagVisibility => TypeTag is null ? Visibility.Collapsed : Visibility.Visible;
    public string Title => Item.Title;
    public string CalcText => "= " + Item.Title;
    public Brush? Gradient { get; }
    /// <summary>真实应用图标（服务给的位图路径）。有它就不画 Lucide 图块。</summary>
    public ImageSource? Picture => picture;
    ImageSource? picture;
    /// <summary>文件行换成系统图标（036）：取到了就补上，图块换成图片。</summary>
    public void SetSystemIcon(string? png)
    {
        if (Pane.Views.Files.SystemIcons.Load(png) is not { } image || ReferenceEquals(image, picture)) return;
        picture = image;
        Changed(nameof(Picture)); Changed(nameof(PictureVisibility)); Changed(nameof(ColoredVisibility)); Changed(nameof(PlainVisibility)); Changed(nameof(PlainGlyphVisibility));
    }

    /// <summary>网页搜索历史行（issue 39）：搜过的词。选中（含鼠标悬停）时行尾出 ×，Shift+Delete 也能删。</summary>
    public string? HistoryText { get; init; }
    public Action<LauncherRow>? Remove { get; init; }
    bool showRemove;
    public bool ShowRemove { get => showRemove; set { value &= HistoryText is not null; if (showRemove == value) return; showRemove = value; Changed(nameof(RemoveVisibility)); } }
    public Visibility RemoveVisibility => showRemove ? Visibility.Visible : Visibility.Collapsed;
    public void OnRemoveClick(object sender, RoutedEventArgs e) => Remove?.Invoke(this);

    public Visibility PictureVisibility => Picture is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ColoredVisibility => Picture is null && Gradient is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlainVisibility => Picture is null && Gradient is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 动作行里的网页搜索站点（issue 56）：中性底图块里放站点自己的图标，不再一排都是地球。
    /// 图形和搜索框的引擎徽章同一处理（<see cref="EngineBadgeImages"/>）：一般图标按笔画范围居中，自带底色的整张铺满图块。取不到就保留地球。
    /// </summary>
    internal void SetEngine(EngineBadgeImages.Glyph? glyph)
    {
        engineGlyph = glyph is { FullBleed: false } ? glyph.Source : null;
        engineFull = glyph is { FullBleed: true } ? glyph.Source : null;
        Changed(nameof(SiteGlyph)); Changed(nameof(SiteFull));
        Changed(nameof(SiteGlyphVisibility)); Changed(nameof(SiteFullVisibility)); Changed(nameof(PlainGlyphVisibility));
    }
    ImageSource? engineGlyph, engineFull;
    public ImageSource? SiteGlyph => engineGlyph;
    public ImageSource? SiteFull => engineFull;
    public Visibility SiteGlyphVisibility => engineGlyph is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SiteFullVisibility => engineFull is null ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>中性图块上的线条图标：有站点图标时让位。</summary>
    public Visibility PlainGlyphVisibility => Picture is null && Gradient is null && engineGlyph is null && engineFull is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HotkeyVisibility => string.IsNullOrEmpty(Item.Hotkey) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>动作格子的序号（1～7）：按住 Alt 时显示，Alt+数字直接触发。</summary>
    public string? Number { get; }
    // 左上角的序号徽章：按住 Alt 时动作格子显示 Number；按住 Ctrl 时前 9 个结果显示 1～9（issue 75，Ctrl+数字直接打开）
    string? badge;
    public string? Badge => badge;
    public bool ShowNumber { get => badge is not null && badge == Number; set => SetBadge(value ? Number : null); }
    public void SetBadge(string? text) { if (badge == text) return; badge = text; Changed(nameof(Badge)); Changed(nameof(NumberVisibility)); }
    public Visibility NumberVisibility => badge is null ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>算在「结果」里、可以用 Ctrl+数字打开的行：应用、命令、文件（动作格子归 Alt；算式卡片没地方放徽章，「查看全部」和附件也不算）。</summary>
    public bool IsResult => Cell is LauncherCell.App or LauncherCell.Command or LauncherCell.File;

    // 同一个图标只解码一次；按 2 倍显示尺寸解码（行 32、格子 40 DIP），图标缓存是 256px，不按原尺寸解码省内存
    static readonly Dictionary<string, BitmapImage> pictures = new(StringComparer.OrdinalIgnoreCase);
    static ImageSource? Load(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (pictures.TryGetValue(path, out var cached)) return cached;
        if (pictures.Count > 300) pictures.Clear();
        var image = new BitmapImage { DecodePixelWidth = 80, DecodePixelType = DecodePixelType.Logical, UriSource = new Uri(path) };
        pictures[path] = image;
        return image;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    static Windows.UI.Color Hex(string s)
    {
        var v = Convert.ToUInt32(s.TrimStart('#'), 16);
        return Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }
}

public enum LauncherSectionKind { List, Tiles, Calc }

public sealed partial class LauncherSection : INotifyPropertyChanged
{
    public LauncherSection(string label, LauncherSectionKind kind, List<LauncherRow> rows) { Label = label; Kind = kind; Rows = rows; }
    public string Label { get; }
    public string? GroupId { get; init; }
    public LauncherSectionKind Kind { get; }
    public List<LauncherRow> Rows { get; }

    // 可折叠的板块（PANE-23，issue 101）：组名右边一个小箭头，折叠的常显（向右），展开的悬停组名才出（向下）；点组名切换，只在这次打开期间有效
    public bool Foldable { get; init; }
    public bool Folded { get; init; }
    public Action? ToggleFold { get; init; }
    public string FoldGlyph => Folded ? "chev-r" : "chev-d";
    public string? FoldTip => !Foldable ? null : Folded ? Pane.Localization.Strings.Launcher_UnfoldHint : Pane.Localization.Strings.Launcher_FoldHint;
    public Visibility FoldVisibility => Foldable ? Visibility.Visible : Visibility.Collapsed;
    bool hover;
    public double FoldOpacity => Folded || hover ? 1 : 0;
    public void OnHeaderEntered() { hover = true; Changed(nameof(FoldOpacity)); }
    public void OnHeaderExited() { hover = false; Changed(nameof(FoldOpacity)); }
    public void OnHeaderTapped() => ToggleFold?.Invoke();
    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class LauncherSectionSelector : DataTemplateSelector
{
    public DataTemplate? List { get; set; }
    public DataTemplate? Tiles { get; set; }
    public DataTemplate? Calc { get; set; }
    protected override DataTemplate? SelectTemplateCore(object item) => item is LauncherSection s
        ? s.Kind switch { LauncherSectionKind.Tiles => Tiles, LauncherSectionKind.Calc => Calc, _ => List } : List;
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

public sealed partial class LauncherRowSelector : DataTemplateSelector
{
    public DataTemplate? Row { get; set; }
    public DataTemplate? More { get; set; }
    protected override DataTemplate? SelectTemplateCore(object item) => item is LauncherRow { Cell: LauncherCell.More or LauncherCell.Expand } ? More : Row;
    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

// 每个面板独享一份。按模板和本次出现次序复用控件，不缓存查询、行模型或搜索结果。
// 行和组每次仍是新对象，x:Bind 在 DataContext 更换时拆旧监听，重读包括 OneTime 在内的绑定。
internal sealed class LauncherElements(ResourceDictionary resources)
{
    readonly LauncherSectionSelector groups = (LauncherSectionSelector)resources["SectionSelector"];
    readonly LauncherRowSelector lists = (LauncherRowSelector)resources["RowSelector"];
    readonly DataTemplate tile = (DataTemplate)resources["TileTemplate"];
    readonly DataTemplate calc = (DataTemplate)resources["CalcTemplate"];
    readonly Dictionary<DataTemplate, Slots> slots = [];
    readonly Dictionary<LauncherRow, FrameworkElement> current = [];

    internal FrameworkElement? ContainerOf(LauncherRow row) => current.GetValueOrDefault(row);

    internal void Bind(Panel host, List<LauncherSection> sections, object? pressed)
    {
        if (pressed != null) foreach (var pool in slots.Values) pool.ReleasePressed(pressed);
        current.Clear();
        for (int i = 0; i < sections.Count; i++)
        {
            var group = sections[i];
            var root = Place(groups.SelectTemplate(group), host, i, group);
            var entries = group.Kind == LauncherSectionKind.Calc ? (Panel)root : (Panel)root.FindName("Entries");
            for (int j = 0; j < group.Rows.Count; j++)
            {
                var row = group.Rows[j];
                var template = group.Kind switch
                {
                    LauncherSectionKind.Tiles => tile,
                    LauncherSectionKind.Calc => calc,
                    _ => lists.SelectTemplate(row),
                };
                current.Add(row, Place(template, entries, j, row));
            }
        }
        foreach (var pool in slots.Values) pool.Finish();
    }

    FrameworkElement Place(DataTemplate template, Panel parent, int index, object model)
    {
        // 上限只约束备用控件，不影响当前结果数。最多留四行宽版应用和一行动作、十条文件和四条设置。
        if (!slots.TryGetValue(template, out var pool))
            slots.Add(template, pool = new(template, template == tile ? 45 : template == lists.Row ? 14 : 4));
        return pool.Place(parent, index, model);
    }

    internal void DropSpare()
    {
        foreach (var pool in slots.Values) pool.DropSpare();
    }

    internal void Clear(Panel host)
    {
        host.Children.Clear();
        current.Clear();
        slots.Clear();
    }

    sealed class Slots(DataTemplate template, int capacity)
    {
        // 跟随实际插入的 Children 集合。整组刚卸下时，不能靠子控件的 Parent 推断它是否仍在集合里。
        readonly List<(FrameworkElement Element, Panel? Owner)> elements = [];
        int used, active;

        internal FrameworkElement Place(Panel parent, int index, object model)
        {
            if (used == elements.Count) elements.Add(((FrameworkElement)template.LoadContent(), null));
            var (element, owner) = elements[used];
            element.DataContext = model;
            // 首批与完整结果中位置没变的控件保持挂载。换组或插入时才挪动。
            if (owner != parent || index >= parent.Children.Count || parent.Children[index] != element)
            {
                if (owner != null) Detach(used);
                parent.Children.Insert(index, element);
                elements[used] = (element, parent);
            }
            used++;
            return element;
        }

        FrameworkElement Detach(int index)
        {
            var (element, owner) = elements[index];
            var children = owner!.Children;
            children.RemoveAt(children.IndexOf(element));
            elements[index] = (element, null);
            return element;
        }

        internal void ReleasePressed(object model)
        {
            for (int i = 0; i < active; i++)
            {
                if (!ReferenceEquals(elements[i].Element.DataContext, model)) continue;
                Detach(i);
                elements.RemoveAt(i);
                active--;
                return;
            }
        }

        internal void Finish()
        {
            for (int i = used; i < active; i++)
            {
                var element = Detach(i);
                // 生成的绑定收到 null 只会退订，仍保留上个 dataRoot。备用控件先用空模型清掉内容和回调。
                if (i < capacity) element.DataContext = element.DataContext is LauncherSection
                    ? new LauncherSection("", LauncherSectionKind.List, [])
                    : new LauncherRow(new("", LauncherItemKind.Action, "", "", null, new("")), -1, LauncherCell.Action);
                element.DataContext = null;
            }
            active = used;
            used = 0;
            int keep = Math.Max(active, capacity);
            if (elements.Count > keep) elements.RemoveRange(keep, elements.Count - keep);
        }

        internal void DropSpare() => elements.RemoveRange(active, elements.Count - active);
    }
}
