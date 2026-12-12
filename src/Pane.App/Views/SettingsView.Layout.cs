// 设置窗口：拼装（分组、行、展开动画）（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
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
    // ================= 拼装（原型 group / row / lrow） =================

    void Group(string? title, params FrameworkElement[] rows) => Group(title, rows, null);

    void Group(string? title, FrameworkElement[] rows, string? note) => Group(title, rows, note, null);

    // drop：这一组能把文件拖进来添加（原型 .drop-zone），松开时拿到完整路径
    // noteSwap：组下的说明跟着切换出现 / 消失（如在线翻译的隐私说明），说明放进这个名字的切换容器（PANE-62，见下面「内容切换」）
    void Group(string? title, FrameworkElement[] rows, string? note, Action<IReadOnlyList<string>>? drop, string? noteSwap = null)
    {
        var sink = groupSink ?? Body;
        var group = new StackPanel { Margin = new Thickness(0, Body.Children.Count == 0 && sink.Children.Count == 0 ? 8 : 20, 0, 0) };
        if (title != null) group.Children.Add(new TextBlock { Text = title, Margin = new Thickness(2, 0, 0, 8), FontFamily = GroupTitleProto.FontFamily, FontSize = GroupTitleProto.FontSize, FontWeight = GroupTitleProto.FontWeight, Foreground = GroupTitleProto.Foreground });
        var list = new StackPanel();
        for (int i = 0; i < rows.Length; i++) list.Children.Add(RowFrame(rows[i], i == 0));
        var box = new Border { CornerRadius = RowsProto.CornerRadius, Background = RowsProto.Background, BorderBrush = RowsProto.BorderBrush, BorderThickness = new Thickness(1), Child = list };
        group.Children.Add(drop is null ? box : DropZone.Wrap(box, RowsProto.CornerRadius, drop));
        TextBlock Note(string text) => new() { Text = text, Margin = new Thickness(2, 6, 2, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground };
        if (noteSwap != null)
        {
            var notes = new StackPanel();
            if (note != null) notes.Children.Add(Note(note));
            group.Children.Add(SwapHost(noteSwap, notes));
        }
        else if (note != null) group.Children.Add(Note(note));
        sink.Children.Add(group);
    }

    // 组里的一行：上面有行就画一条分隔线。切换容器（Swap）不套外框，线画在它里面第一行的顶上：容器空着时就没有线
    FrameworkElement RowFrame(FrameworkElement row, bool first)
    {
        if (row is Grid { Tag: var tag } host && ReferenceEquals(tag, SwapTag))
        {
            if (!first && host.Children.Count > 0 && host.Children[0] is Panel { Children.Count: > 0 } list && list.Children[0] is Border line) line.BorderThickness = new Thickness(0, 1, 0, 0);
            return host;
        }
        return new Border { BorderBrush = RowsProto.BorderBrush, BorderThickness = new Thickness(0, first ? 0 : 1, 0, 0), Child = row };
    }

    // ---------------- 就地展开 / 收起的动效（设计改 2026-10-30，用户提：「玻璃参数（高级）」展开没有动效）----------------
    // 页面每次整页重建，展开的几行原来一下子出现、下面的内容直接跳下去。改为：展开的行放进一个容器，
    // 容器高度从 0 长到内容高度（超出部分裁掉）、内容同时淡入，下面的分组被平滑推开；收起反过来，播完才真的去掉。
    // 用法：Group(..., [header, Reveal("key", 展开的行...)])；打开前设 revealKey = "key"；收起用 Collapse("key", 真正收起)。
    // swap（2026-12-10 用户录屏：点「取消」后编辑器收到 0，过一会儿「+ 新建…」那一行在一帧里冒出来）：
    // 编辑器是顶替某一行出现的（「新建」按钮行、正在编辑的那一条），就把那一行的建法传进来。打开时容器从那一行的高度长起、
    // 那一行在顶上淡出；收起时容器收到那一行的高度、那一行在原位淡入，播完整页重建，重建出来的同一行位置和高度都不变。
    string? revealKey;
    readonly Dictionary<string, (Grid Host, FrameworkElement List, Func<FrameworkElement>? Swap)> reveals = [];
    readonly Dictionary<string, Action> designToggles = [];   // 演示预览 PANE_DESIGN_REVEAL 用：各展开开关的点击动作

    FrameworkElement Reveal(string key, IEnumerable<FrameworkElement> rows, Func<FrameworkElement>? swap = null)
    {
        var list = RowsBlock(rows);
        var host = new Grid();
        host.Children.Add(list);
        reveals[key] = (host, list, swap);
        if (revealKey == key)
        {
            revealKey = null;
            HoldRender(RevealMs + 250);   // 等第一帧和编辑器先画一帧（AfterFirstFrame）也算在内
            // 第一帧就是起点：没有 swap 从 0 开始；有 swap 先只露出被顶替的那一行（编辑器先不参与排版），不先露一下全高
            FrameworkElement? from = null;
            if (swap is null) host.Height = 0;
            else { from = SwapLayer(swap()); host.Children.Add(from); list.Visibility = Visibility.Collapsed; }
            list.Opacity = 0;
            // 排到页面恢复滚动位置之后再开始（Render 末尾把原来的滚动位置排进了队列）
            void Once(object s, RoutedEventArgs e) { host.Loaded -= Once; AfterFirstFrame(() => PlayReveal(host, list, true, null, from)); }
            host.Loaded += Once;
        }
        return host;
    }

    void Collapse(string key, Action done)
    {
        if (reveals.TryGetValue(key, out var r) && r.Host.IsLoaded && r.Host.ActualHeight > 0)
        {
            // 收起中再点一次「取消」「保存」「选中」：已经在收了，不再重来一遍（done 也只跑一次）
            if (ReferenceEquals(r.Host.Tag, Closing)) return;
            r.Host.Tag = Closing;
            HoldRender(RevealMs + 250);   // 收起要先画一帧才开始计时（PlayReveal 的 settle），这期间别处的重建也先等着
            FrameworkElement? to = null;
            // 收起时现建一份（存完之后名字可能变了），和随后整页重建出来的那一行一样
            if (r.Swap is { } swap) { to = SwapLayer(swap()); to.Opacity = Faint; r.Host.Children.Add(to); }
            PlayReveal(r.Host, r.List, false, done, to);
        }
        else done();
    }

    static readonly object Closing = new();

    // 几行叠成一块，行间的分隔线同组里的行（被顶替的是好几行时，swap 用它把这几行拼成一块）
    StackPanel RowsBlock(IEnumerable<FrameworkElement> rows)
    {
        var list = new StackPanel();
        int i = 0;
        foreach (var r in rows) list.Children.Add(RowFrame(r, i++ == 0));
        return list;
    }

    // ---------------- 过渡播放中不整页重建（2026-12-10）----------------
    // 展开、收起、新条目长出来时，别处触发的整页重建（应用快捷键注册结果、存设置后的通知、后台读完数据……）会把正在动的容器换掉，
    // 动画截成跳变。和 MotionHold 一样推迟到播完；收起播完时先放开再跑 done，done 里的重建照常立刻发生。
    long revealHold;

    void HoldRender(double ms) => revealHold = Math.Max(revealHold, Environment.TickCount64 + (long)Math.Ceiling(ms));

    double RevealRemaining => Math.Max(0, revealHold - Environment.TickCount64);

    // 被顶替的那一行：贴在容器顶上，只做过渡的画面，不接点击
    static FrameworkElement SwapLayer(FrameworkElement row)
    {
        row.VerticalAlignment = VerticalAlignment.Top;
        row.IsHitTestVisible = false;
        return row;
    }

    // ---------------- 刚存好的新条目从 0 长出来（2026-12-10）----------------
    // 「保存」后编辑器收回成「新建」那一行，新加的条目要在列表里多出一行：照展开的动效从 0 长出来、淡入，不在一帧里把下面顶开。
    // 用法：保存时 appearing.Add(条目 Id)，建列表时 rows.Add(Appear(条目 Id, 行))；整页重建一次后清空。
    readonly HashSet<string> appearing = [];

    FrameworkElement Appear(string id, FrameworkElement row)
    {
        if (!appearing.Contains(id)) return row;
        HoldRender(RevealMs + 250);
        var host = new Grid { Height = 0 };
        host.Children.Add(row);
        row.Opacity = 0;
        void Once(object s, RoutedEventArgs e) { host.Loaded -= Once; AfterFirstFrame(() => PlayReveal(host, row, true, null, null, follow: false)); }
        host.Loaded += Once;
        return host;
    }

    // 整页重建后的第一帧要画很久（几十毫秒）：动画要是在这之前就开始计时，第一帧露出来时已经走了一半多（PaneEaseSmooth 前段很快），
    // 看着像一下子跳出来。等重建的那一帧画完（下一帧的 Rendering）再开始；也排在 Render 末尾恢复滚动位置之后
    void AfterFirstFrame(Action action)
    {
        int frames = 0;
        void Tick(object? s, object e)
        {
            if (++frames < 2) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Tick;
            action();
        }
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Tick;
    }

    // 过渡中「看不见」的透明度不压到 0：XAML 在透明度变成 0 / 离开 0 时要撤掉 / 重建这块的绘制，正好落在动画中间就掉一帧（录屏里收起第 4、8 帧各补一跳）
    const double Faint = 0.01;

    double RevealMs => GlassParameters.Token("PaneDurNormal") * app.Glass.Current.MotionSpeed;

    // swap：被顶替的那一行（已经放在容器里）。打开时从它的高度长到编辑器的高度、它淡出；收起时收到它的高度、它淡入
    void PlayReveal(Grid host, FrameworkElement list, bool open, Action? done, FrameworkElement? swap, bool follow = true)
    {
        double width = host.ActualWidth > 0 ? host.ActualWidth : double.PositiveInfinity;
        double rest = swap is null ? 0 : swap.ActualHeight > 0 ? swap.ActualHeight : Measured(swap, width);
        // 编辑器这时才参与排版：先同步排好；它第一次画出来要现建一堆可视对象（JIT 下几十毫秒），先以透明度 0 画一帧，下一帧再开始计时。
        // 收起同样（2026-12-10 实测：第一次收起的首帧 30 ms，这一帧里时间已经走了、画面没动，接着一下追上）：被顶替的那一行是收起时现建的，
        // 先以 Faint 画一帧再开始计时
        bool settle = swap is not null;
        if (settle && open) { host.Height = rest; list.Visibility = Visibility.Visible; host.UpdateLayout(); }
        double full = open ? Measured(list, width) : host.ActualHeight;
        double ms = RevealMs;
        void Finish()
        {
            if (open) { host.ClearValue(HeightProperty); host.Clip = null; list.Opacity = 1; if (swap is not null) host.Children.Remove(swap); }
            done?.Invoke();
        }
        // 有 swap 时编辑器可能比被顶替的几行还矮（Win+V 的确认两行顶替原来三行）：同样过渡，容器往小里走，不再一帧顶替
        if (ms < 1 || (swap is null && full <= rest))
        {
            if (!open && swap is not null) { host.Height = rest; swap.Opacity = 1; list.Opacity = 0; }
            Finish();
            return;
        }
        var clip = new RectangleGeometry { Rect = new Rect(0, 0, 100000, open ? rest : full) };
        host.Clip = clip;
        void Resized(object s, SizeChangedEventArgs e) => clip.Rect = new Rect(0, 0, 100000, e.NewSize.Height);
        host.SizeChanged += Resized;
        // 页面跟着容器的高度逐帧滚动（2026-12-10 用户录屏：收起时下面的内容先往上走两帧，滚动位置才一下子被夹回，整页往下一跳）。
        // 打开：在页面靠下处点开时展开的内容会长在可视区外面，页面按长高的进度往上滚，让展开的部分露出来（标题行留在视野里）；
        //       原来每帧直接滚到终点，页面下面还有内容时第一帧就滚到位，等于一下子跳过去。
        // 收起：页面已经滚到底附近时，内容变短会让滚动位置被夹小。原来是下面的内容先往上冲，到底了滚动位置才被夹、上面的内容再往下走，
        //       中途换方向，看着是一跳。改为滚动位置从一开始就按收起的进度走到终点：上下两边同一条曲线一起往编辑器收拢。
        double startOffset = Scroller.VerticalOffset, startScrollable = Scroller.ScrollableHeight;
        // 变矮（收起，或顶替成更矮的编辑器）按收起的办法跟滚；变高的展开按打开的办法往上让
        double shrink = open ? rest - full : full - rest;
        bool track;
        double endOffset;
        if (open && follow && shrink < 0)
        {
            double top = host.TransformToVisual(Scroller).TransformPoint(new Point(0, 0)).Y;
            // 底部 Padding 24 被 ScrollFade 挪进了内容 Margin，ViewportHeight 不再扣它：这里自己扣，展开的部分不落进渐隐
            double lift = Math.Max(0, Math.Min(top + full + 16 + 24 - Scroller.ViewportHeight, top - 72));
            track = lift > 0;
            endOffset = startOffset + lift;
        }
        else
        {
            track = shrink > 0 && startOffset > startScrollable - shrink;
            endOffset = shrink > 0 ? Math.Min(startOffset, startScrollable - shrink) : startOffset;
        }
        double Target(double p) => startOffset + (endOffset - startOffset) * p;
        var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        void Follow(object? s, object e)
        {
            // 读 Height 拿不到动画值（ActualHeight 又晚一帧）：按故事板当前时间和同一条曲线算出这一帧的高度。
            // Rendering 在排版之前，这里排进去的滚动和这一帧的高度一起生效
            double y = Math.Max(0, Target(SmoothEase(board.GetCurrentTime().TotalMilliseconds / ms)));
            if (Math.Abs(y - Scroller.VerticalOffset) > 0.25) Scroller.ChangeView(null, y, null, true);
        }
        void Start()
        {
            if (track) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Follow;
            HoldRender(ms + 50);
            board.Begin();
        }
        board.Children.Add(Ease(host, "Height", open ? rest : full, open ? full : rest, ms, dependent: true));
        // 淡入比长高短一点、淡出比收起快一点，避免文字被裁一半时还很实
        board.Children.Add(Ease(list, "Opacity", open ? 0 : 1, open ? 1 : Faint, open ? ms : ms * 0.6, dependent: false));
        // 被顶替的那一行：打开时先淡掉（编辑器的第一行就长在它的位置上）；收起时等编辑器淡下去一些再淡入，两层字不叠在一起
        if (swap is not null)
            board.Children.Add(open ? Ease(swap, "Opacity", 1, Faint, ms * 0.4, dependent: false) : Ease(swap, "Opacity", Faint, 1, ms * 0.7, dependent: false, delay: ms * 0.3));
        board.Completed += (_, _) =>
        {
            host.SizeChanged -= Resized;
            if (track) { Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Follow; Scroller.ChangeView(null, Math.Max(0, endOffset), null, true); }
            // 展开：先 Stop 再清高度（issue 102）。关键帧动画默认 HoldEnd，播完后动画层一直压着本地值，
            // 只 ClearValue 清不掉，容器高度被锁在展开那一刻量到的高度；里面后长出来的内容（「添加应用」边输入边出候选）就被裁掉。
            // 收起不 Stop：done 会整页重建，停在收起的高度（0 或被顶替那一行的高度）正好不闪回。
            if (open) board.Stop();
            else revealHold = 0;   // 收起播完：done 里的整页重建不再被自己推迟
            Finish();
        };
        if (settle) AfterFirstFrame(Start); else Start();
    }

    // PaneEaseSmooth（cubic-bezier 0.2,0,0,1）在时间进度 x 处的值：二分解出曲线参数再取 y
    static double SmoothEase(double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        double lo = 0, hi = 1, t = x;
        for (int i = 0; i < 24; i++)
        {
            t = (lo + hi) / 2;
            double bx = 3 * (1 - t) * (1 - t) * t * 0.2 + t * t * t;
            if (bx < x) lo = t; else hi = t;
        }
        return 3 * (1 - t) * t * t + t * t * t;
    }

    static double Measured(FrameworkElement e, double width)
    {
        e.Measure(new Size(width, double.PositiveInfinity));
        return e.DesiredSize.Height;
    }

    // 照令牌 PaneEaseSmooth（0.2,0,0,1）的关键帧动画
    // delay：先停在起点这么久再开始（关键帧从 0 起，起点值第一帧就生效，不用 BeginTime 那样先露出原值）
    internal static Microsoft.UI.Xaml.Media.Animation.Timeline Ease(DependencyObject target, string property, double from, double to, double ms, bool dependent, double delay = 0)
    {
        var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimationUsingKeyFrames { EnableDependentAnimation = dependent };
        a.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        if (delay > 0) a.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(delay), Value = from });
        a.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(delay + ms), Value = to,
            KeySpline = new Microsoft.UI.Xaml.Media.Animation.KeySpline { ControlPoint1 = new Point(0.2, 0), ControlPoint2 = new Point(0, 1) },
        });
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(a, target);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(a, property);
        return a;
    }

    // ---------------- 内容切换（PANE-62，2026-12-11 用户录屏：AI「服务方式」切换时分段滑块有动画，下面整片内容在一帧里被换掉）----------------
    // 分段、开关或选项一变，就用另一组行顶替原来那组行。整页照常重建，被顶替的那一块包进切换容器（Swap / SwapGroups），
    // 重建前后按名字对上同一个容器，做这样的交接（时长 PaneDurNormal × 动效速度，曲线 PaneEaseSmooth，原型 ui/swap.js 的 Pane.swap）：
    //   · 旧内容停在当前这一帧、整块搬进新容器叠在顶上，0.4 倍时长淡出；新内容逐行错开淡入（0.08 倍时长后开始，每行晚 0.04 倍、最多共晚 0.16 倍，每行 0.6 倍时长）；
    //   · 容器高度从旧内容的高度过渡到新内容的高度（超出裁掉），下面的分组跟着平滑让位；页面滚到底附近、内容变矮时滚动位置按同一进度走到终点；
    //   · 过渡中再切：正在动的容器停在当前这一帧（高度、透明度原样留下），整块当作新的「旧内容」接着交接，不叠残影、不卡半截；
    //   · 动效「关闭」时直接换；过渡中别处触发的整页重建推迟到播完（swapHold，和 MotionHold、HoldRender 一起在 Render 入口拦）。
    // 用法：
    //   rows.Add(Swap("ai-source", 被顶替的几行))                    组里的几行；两种状态下都要建（没有内容就传空的）
    //   SwapGroups("ai-source.models", () => { Group(...); })         整组出现 / 消失；名字以「切换名.」开头的容器和它同一次过渡、共用一条进度
    //   Seg(选项, 值, 回调, swap: "ai-source")                        分段一点就开始交接：不等滑块滑完马上重建，分段控件整个搬进新页面，滑块接着滑
    //   别的入口（标签、按钮）在改状态前调 BeginSwap("名字")，再 Later(0) / Render()
    //   SwapText("ai-source", Row(...))                               容器外跟着换字的说明（切换行自己的说明）：字变了就和新内容一起淡入
    static readonly object SwapTag = new();
    Panel? groupSink;   // SwapGroups 建组时，Group 把组放进这里（平时是 Body）
    string? swapName;   // 下一次重建要交接的切换
    readonly Dictionary<string, (Grid Host, Panel List)> swapBoxes = [];        // 这一页建出来的切换容器
    readonly Dictionary<string, (Grid Host, double Height)> swapFrom = [];      // BeginSwap 记下的旧容器和它此刻的高度
    readonly Dictionary<string, List<TextBlock>> swapTexts = [];
    readonly Dictionary<string, List<string>> swapTextFrom = [];
    readonly List<(Grid Host, Panel List, FrameworkElement Old, double From)> swapPlays = [];
    readonly List<TextBlock> swapFades = [];
    PaneSegmented? swapSeg;   // 刚点过的分段：重建时整个搬进新页面
    DependencyObject? swapSegParent;   // 它在旧页面里的父元素：BeginSwap 时记下（旧页面清空后 Parent 取不到了，旧父元素的子元素集合里却还挂着）
    string? swapSegName;
    SwapRun? swapRun;         // 正在播的那一次
    long swapHold;
    int swapGen;              // 等第一帧时又切了一次 / 换了分区：还没开始的那一次作废

    double SwapRemaining => Math.Max(0, swapHold - Environment.TickCount64);

    static bool SwapOurs(string key, string name) => key == name || key.StartsWith(name + ".", StringComparison.Ordinal);

    /// <summary>下一次整页重建时，名字是 name（或以「name.」开头）的切换容器做交接过渡。在改状态之前调。</summary>
    void BeginSwap(string name, PaneSegmented? seg = null)
    {
        if (RevealMs < 1) return;   // 动效关闭：直接换
        swapRun?.Freeze();          // 上一次还没播完：停在当前这一帧，接着交接
        swapGen++;
        if (swapName != name) { swapFrom.Clear(); swapTextFrom.Clear(); swapSeg = null; swapSegName = null; swapSegParent = null; }
        swapName = name;
        if (seg != null) { swapSeg = seg; swapSegName = name; swapSegParent = seg.Parent ?? Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(seg); }
        foreach (var (key, box) in swapBoxes)
            if (SwapOurs(key, name) && box.Host.IsLoaded && !swapFrom.ContainsKey(key))
                swapFrom[key] = (box.Host, double.IsNaN(box.Host.Height) ? box.Host.ActualHeight : box.Host.Height);
        foreach (var (key, list) in swapTexts)
            if (SwapOurs(key, name)) swapTextFrom[key] = [.. list.Select(t => t.Text)];
    }

    FrameworkElement Swap(string name, IEnumerable<FrameworkElement> rows) => SwapHost(name, RowsBlock(rows));

    void SwapGroups(string name, Action build)
    {
        var sink = new StackPanel();
        var outer = groupSink;
        groupSink = sink;
        try { build(); } finally { groupSink = outer; }
        (groupSink ?? Body).Children.Add(SwapHost(name, sink));
    }

    Grid SwapHost(string name, Panel list)
    {
        var host = new Grid { Tag = SwapTag };
        host.Children.Add(list);
        swapBoxes[name] = (host, list);
        if (swapName != null && swapFrom.Remove(name, out var from) && !ReferenceEquals(from.Host, host))
        {
            // 旧内容（可能是上一次交接停在半截的整块）原样搬过来，叠在顶上；高度定在它此刻的高度，多出来的裁掉
            var old = new Grid { VerticalAlignment = VerticalAlignment.Top, Height = from.Height, IsHitTestVisible = false };
            foreach (var child in from.Host.Children.ToList()) { from.Host.Children.Remove(child); old.Children.Add(child); }
            host.Children.Add(old);
            host.Height = from.Height;
            foreach (var row in list.Children) row.Opacity = Faint;
            swapPlays.Add((host, list, old, from.Height));
        }
        return host;
    }

    T SwapText<T>(string name, T row) where T : Grid
    {
        if (row.Children.Count > 0 && row.Children[0] is StackPanel { Children.Count: > 1 } text && text.Children[1] is TextBlock desc)
        {
            if (!swapTexts.TryGetValue(name, out var list)) swapTexts[name] = list = [];
            int i = list.Count;
            list.Add(desc);
            if (swapName != null && swapTextFrom.TryGetValue(name, out var before) && i < before.Count && before[i] != desc.Text) { desc.Opacity = Faint; swapFades.Add(desc); }
        }
        return row;
    }

    // 整页重建前：上一页的容器作废（BeginSwap 已经把要交接的记下了）
    void SwapBeforeBuild() { swapBoxes.Clear(); swapTexts.Clear(); }

    // 整页重建后：有要交接的就开始，然后清掉这一次的记录
    void SwapAfterBuild()
    {
        if (swapPlays.Count > 0 || swapFades.Count > 0) PlaySwap([.. swapPlays], [.. swapFades]);
        swapPlays.Clear(); swapFades.Clear();
        swapName = null; swapFrom.Clear(); swapTextFrom.Clear(); swapSeg = null; swapSegName = null; swapSegParent = null;
    }

    // 换分区：正在播的停下（滚动跟随不能带到新页面），没开始的作废
    void CancelSwap()
    {
        swapRun?.Freeze();
        swapGen++;
        swapName = null; swapFrom.Clear(); swapTextFrom.Clear(); swapSeg = null; swapSegName = null; swapSegParent = null;
    }

    // 刚点过的分段：选中的还是这一项就把它整个搬进新页面（滑块接着滑），不然新建
    PaneSegmented? TakeSwapSeg(string swap, string value)
    {
        if (swapName == null || swapSegName != swap || swapSeg is not { } kept || kept.Value != value) return null;
        swapSeg = null; swapSegName = null;
        switch (kept.Parent ?? swapSegParent)
        {
            case Panel p: p.Children.Remove(kept); break;
            case Border b: b.Child = null; break;
        }
        swapSegParent = null;
        kept.ClearChanged();
        return kept;
    }

    sealed class SwapRun(Microsoft.UI.Xaml.Media.Animation.Storyboard board, List<(DependencyObject Target, DependencyProperty Property, double From, double To, double Delay, double Ms)> tweens, Action stop)
    {
        public readonly Microsoft.UI.Xaml.Media.Animation.Storyboard Board = board;
        public readonly List<(DependencyObject Target, DependencyProperty Property, double From, double To, double Delay, double Ms)> Tweens = tweens;
        public Action Stop = stop;
        public bool Done;

        // 停在当前这一帧：按故事板时间和同一条曲线算出各个值写成本地值，再撤掉动画
        public void Freeze()
        {
            if (Done) return;
            Done = true;
            double t = Board.GetCurrentTime().TotalMilliseconds;
            foreach (var (target, property, from, to, delay, ms) in Tweens)
                target.SetValue(property, from + (to - from) * SmoothEase(ms <= 0 ? 1 : (t - delay) / ms));
            Board.Stop();
            Stop();
        }
    }

    void PlaySwap(List<(Grid Host, Panel List, FrameworkElement Old, double From)> plays, List<TextBlock> fades)
    {
        double ms = RevealMs;
        int gen = ++swapGen;
        swapHold = Environment.TickCount64 + (long)Math.Ceiling(ms + 300);   // 等第一帧画完也算在内
        // 同 Reveal：等重建的那一帧画完再开始计时，不然第一帧露出来时已经走了一大截
        AfterFirstFrame(() =>
        {
            if (gen != swapGen) return;
            var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var tweens = new List<(DependencyObject, DependencyProperty, double, double, double, double)>();
            void Add(DependencyObject target, DependencyProperty property, string name, double from, double to, double delay, double length, bool dependent)
            {
                tweens.Add((target, property, from, to, delay, length));
                board.Children.Add(Ease(target, name, from, to, length, dependent, delay));
            }
            double delta = 0;
            var resized = new List<(Grid, SizeChangedEventHandler)>();
            foreach (var (host, list, old, from) in plays)
            {
                double width = host.ActualWidth > 0 ? host.ActualWidth : double.PositiveInfinity;
                double full = Measured(list, width);
                delta += full - from;
                var clip = new RectangleGeometry { Rect = new Rect(0, 0, 100000, from) };
                host.Clip = clip;
                void Resized(object s, SizeChangedEventArgs e) => clip.Rect = new Rect(0, 0, 100000, e.NewSize.Height);
                host.SizeChanged += Resized;
                resized.Add((host, Resized));
                Add(host, HeightProperty, "Height", from, full, 0, ms, true);
                Add(old, OpacityProperty, "Opacity", 1, Faint, 0, ms * 0.4, false);
                int n = list.Children.Count;
                double step = n > 1 ? Math.Min(ms * 0.04, ms * 0.16 / (n - 1)) : 0;
                for (int i = 0; i < n; i++) Add(list.Children[i], OpacityProperty, "Opacity", Faint, 1, ms * 0.08 + i * step, ms * 0.6, false);
            }
            foreach (var text in fades) Add(text, OpacityProperty, "Opacity", Faint, 1, ms * 0.08, ms * 0.6, false);
            // 变矮且页面已滚到底附近：滚动位置从一开始就按同一进度走到终点（同 PlayReveal 的收起），不先往上冲再往回跳
            double startOffset = Scroller.VerticalOffset;
            double endOffset = delta < 0 ? Math.Min(startOffset, Scroller.ScrollableHeight + delta) : startOffset;
            bool track = endOffset < startOffset - 0.5;
            void Follow(object? s, object e)
            {
                double y = Math.Max(0, startOffset + (endOffset - startOffset) * SmoothEase(board.GetCurrentTime().TotalMilliseconds / ms));
                if (Math.Abs(y - Scroller.VerticalOffset) > 0.25) Scroller.ChangeView(null, y, null, true);
            }
            if (track) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Follow;
            SwapRun? run = null;
            void Unhook()
            {
                foreach (var (host, handler) in resized) host.SizeChanged -= handler;
                if (track) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Follow;
                if (ReferenceEquals(swapRun, run)) { swapRun = null; swapHold = 0; }
            }
            run = new SwapRun(board, tweens, Unhook);
            board.Completed += (_, _) =>
            {
                if (run.Done) return;
                run.Done = true;
                // 先把终点写成本地值再撤掉动画（同 Reveal 展开播完先 Stop 再清高度，issue 102），旧内容拿掉
                foreach (var (host, list, old, _) in plays)
                {
                    foreach (var row in list.Children) row.Opacity = 1;
                    host.Children.Remove(old);
                }
                foreach (var text in fades) text.Opacity = 1;
                board.Stop();
                foreach (var (host, _, _, _) in plays) { host.ClearValue(HeightProperty); host.Clip = null; }
                if (track) Scroller.ChangeView(null, Math.Max(0, endOffset), null, true);
                Unhook();
            };
            swapRun = run;
            board.Begin();
            SwapStarted?.Invoke(board, ms);
        });
    }

    Action<Microsoft.UI.Xaml.Media.Animation.Storyboard, double>? SwapStarted;   // 演示预览录帧用（SettingsView.SwapPreview.cs）

    // 展开箭头：跟着转（0° 收起、180° 展开）
    void SpinChevron(PaneIcon chevron, double to)
    {
        if (chevron.RenderTransform is not RotateTransform rotate) return;
        if (RevealMs < 1) { rotate.Angle = to; return; }
        var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        board.Children.Add(Ease(rotate, "Angle", rotate.Angle, to, RevealMs, dependent: false));
        board.Begin();
    }

    Grid Row(string label, string? desc, params FrameworkElement[] controls) => Row(label, desc, (IEnumerable<FrameworkElement>)controls);

    Grid Row(string label, string? desc, IEnumerable<FrameworkElement> controls) =>
        Row(label.Length > 0 ? new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontFamily = LabelProto.FontFamily, FontSize = LabelProto.FontSize, Foreground = LabelProto.Foreground } : null, desc, controls);

    // 标题不止一段文字时（如档位的现价 + 划线原价 + 限时标签）传一个元素
    Grid Row(FrameworkElement? label, string? desc, IEnumerable<FrameworkElement> controls)
    {
        var row = new Grid { MinHeight = 56, Padding = new Thickness(14, 10, 14, 10), ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (label != null) text.Children.Add(label);
        if (desc != null) text.Children.Add(new TextBlock { Text = desc, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground });
        row.Children.Add(text);
        var ctl = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in controls) { c.VerticalAlignment = VerticalAlignment.Center; ctl.Children.Add(c); }
        Grid.SetColumn(ctl, 1);
        row.Children.Add(ctl);
        return row;
    }

    FrameworkElement ListRow(string glyph, string label, string sub, bool mono, params FrameworkElement[] tail) => ListRow(glyph, Text(label, LabelProto), sub, mono, tail);

    FrameworkElement ListRow(string glyph, FrameworkElement label, string sub, bool mono, params FrameworkElement[] tail) =>
        ListRow(ListRowIcon(new PaneIcon { Glyph = glyph, Width = 16, Height = 16, Foreground = IconProto.Foreground }), label, sub, mono, tail);

    Border ListRowIcon(FrameworkElement icon) => new()
    {
        Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        Child = icon,
    };

    // lead：行首的图块；手势列表换成方向箭头（原型 .arrows）
    FrameworkElement ListRow(FrameworkElement lead, FrameworkElement label, string sub, bool mono, params FrameworkElement[] tail)
    {
        var row = new Grid { MinHeight = 48, Padding = new Thickness(14, 8, 14, 8), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lead.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(lead);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(label);
        var subText = Text(sub, mono ? MonoProto : DescProto);
        subText.Margin = new Thickness(0, 1, 0, 0);
        text.Children.Add(subText);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var ctl = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in tail) ctl.Children.Add(c);
        Grid.SetColumn(ctl, 2);
        row.Children.Add(ctl);
        return row;
    }

    FrameworkElement AddRow(params FrameworkElement[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(14, 10, 14, 10) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }
}
