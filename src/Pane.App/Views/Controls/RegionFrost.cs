// 面板内浮层的局部磨砂（设计负责人，2026-12-10，应用库文件夹卡片与操作列表；规则见 docs/design.md「面板内浮层的磨砂」）。
// 原型 .al-card / .al-menu 的 backdrop-filter: blur(var(--overlay-blur))：浮层底下的格子在浮层范围里是糊的，浮层外照常清楚。
// 面板玻璃本身已经实时模糊壁纸（宿主另一扇窗口），再模糊一遍看不出差别，要处理的只有压在浮层底下的内容。
// 做法同 FrostBackdrop（启动器序号徽章），从一个图标扩到一片格子：
//   浮层附近的格子逐个拍成快照（RenderTargetBitmap），拼成两张整图（被压着的格子一张、附近所有格子一张），压着的原格子藏起来，换成：
//     A 压着的格子拼图，挖掉浮层那块（带抗锯齿圆角）原样画；
//     B 压着的格子拼图里浮层那块原样画；
//     C 附近所有格子拼图的高斯模糊，按浮层圆角裁（附近没被压着的格子不藏，它们的模糊边缘也晕进浮层，和真的背景模糊一样）。
// 同步（2026-12-10 第二版，用户实拍「模糊层会闪烁、不同步出现」）：
//   第一版先让浮层带着 0.96 的实色出来、快照好了再挂磨砂并把着色淡到 0.72，开合各有「实色 → 清楚原图 → 模糊」的跳变。
//   现在快照、拼图、建叠加层都在浮层还看不见（合成透明度 0）的时候做完，然后在同一段同步代码里藏原格子、挂上叠加层、
//   再回调调用方让浮层出现（reveal）：这些都是合成层的改动，同一次提交，第一帧就对齐。
//   B / C 的透明度用表达式绑在浮层自己的合成视觉（driver）的 Opacity 上：B = 1 − o，C = o。
//   浮层透明度 0 时叠加层和原格子一模一样（换上去看不出来），淡入淡出时模糊和浮层逐帧同步（等同 CSS 里带 backdrop-filter 的元素做透明度过渡），
//   收起时调用方等浮层淡到 0 再 Clear，还原原格子那一帧叠加层本来就和原格子一样，不会露一下。
// 叠加层画在 host 上（和格子所在的 Canvas 重叠、在它上面，同一坐标系由 TransformToVisual 换算）；
// 每个 RegionFrost 独占一个 host（一个元素只能挂一个子视觉）。两个浮层压着同一个格子时按次数藏 / 还原（hiddenCount）。
// 内容是静态快照：浮层开着时底下不能变（滚动时收起菜单、卡片打开时主体被压暗层挡住），变了由调用方重拍（Apply 会先建好新的再换掉旧的）。
// 不用应用内 AcrylicBrush / BackdropBrush（岛里取不到壁纸，只得到固定的灰，见 FrostBackdrop）；任何一步失败都不藏原格子，reveal(false)，浮层用近乎不透明的着色。
// 选中高亮（2026-12-10 补，调度反馈「右键菜单背后的磨砂没有高亮框，高亮在菜单边上被截断」）：高亮是格子底下单独一层合成图形（SlidingHighlight），
//   快照只拍格子，拍不到它，菜单底下只剩清楚的一块被 72% 着色压着、和外面的模糊格子对不上。现在把它照最终的样子（滑动中按终点、圆角、
//   填充 + 1 像素描边）画进拼图、格子的下面，A / B / C 都带着它；挂上磨砂的同一帧藏起真的高亮，还原原格子时一起放回。按下时的预拍只拍格子，
//   高亮在 Apply 拼图时才画，预拍命中与否不影响它。
// 文件夹里的菜单：卡片内照常拍卡片格子，越界段在压暗层下面处理主体。复用卡片已拍的像素，
// 把卡片的 A 换成同时挖掉卡片和菜单的 A，主体菜单的 B、C 都扣除卡片圆角。两处就绪后一起挂、一起撤。
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace Pane.Views.Controls;

internal sealed class RegionFrost(FrameworkElement host, float blur)
{
    // 仅隐藏桌面的性能探针订阅；格子并行拍摄，时间戳按墙钟统计。
    internal static Action<string>? Trace;

    static readonly Dictionary<Visual, int> hiddenCount = [];

    sealed class Layer
    {
        public ContainerVisual? Root;
        public SpriteVisual? Rest;   // A，卡片下的 B、C 始终保留
        public Layer? ReplacesRest;
        public readonly Dictionary<UIElement, Shot> Pixels = [];
        public readonly List<(FrameworkElement El, Rect At, Shot Shot)> Under = [];
        public double Scale;
        public readonly List<Visual> Hidden = [];
        public readonly List<IDisposable> Parts = [];
        public SlidingHighlight? Highlight;   // 画进了拼图、藏起来的选中高亮
    }

    // 主体的两个磨砂画布重叠，菜单与卡片的坐标都换算到主体画布后传入。
    internal sealed record Outside(RegionFrost Target, IEnumerable<FrameworkElement> Sources, Rect Menu,
        RegionFrost Card, Rect Bounds, double Radius, Visual? RefreshDriver)
    {
        // 菜单四角均落在卡片内时不用再拍主体，换到短子菜单时也要同步撤下旧的越界层。
        public bool Contained
        {
            get
            {
                double dx = Math.Max(0, Radius + Math.Max(Bounds.Left - Menu.Left, Menu.Right - Bounds.Right));
                double dy = Math.Max(0, Radius + Math.Max(Bounds.Top - Menu.Top, Menu.Bottom - Bounds.Bottom));
                return dx * dx + dy * dy <= Radius * Radius;
            }
        }
    }

    internal sealed record Shot(byte[] Pixels, int Width, int Height, Size Size);

    // 一次按下拥有一批像素。预拍只读元素，不写活动层的缓存，也不接触格子的合成透明度。
    internal sealed class Prefetch(double scale) : IDisposable
    {
        readonly Dictionary<FrameworkElement, (Rect Bounds, Task<Shot?> Shot)> shots = [];
        internal bool Cancelled { get; private set; }

        internal void Add(FrameworkElement el, Rect bounds) => shots.Add(el, (bounds, Shoot(el, bounds, this)));

        internal Task<Shot?>? Find(FrameworkElement el, Rect bounds, double currentScale) =>
            currentScale == scale && shots.TryGetValue(el, out var entry) && entry.Bounds == bounds ? entry.Shot : null;

        public void Dispose() { Cancelled = true; shots.Clear(); }
    }

    internal Prefetch? Prepare(IEnumerable<FrameworkElement> sources, Rect estimate, Func<FrameworkElement, bool> stable)
    {
        if (!host.IsLoaded || Active || host.XamlRoot is null) return null;
        var batch = new Prefetch(host.XamlRoot.RasterizationScale);
        try
        {
            foreach (var (el, bounds, _) in Nearby(sources, estimate))
                if (stable(el)) batch.Add(el, bounds);
            return batch;
        }
        catch (Exception) { batch.Dispose(); return null; }
    }

    Layer? current;
    int generation;

    /// <summary>磨砂在不在（叠加层已经挂上）。</summary>
    public bool Active => current is not null;

    // 布局已经变化，下一次排版后才重拍。先阻止上一轮把过期快照挂回，已显示的层继续保留。
    public void CancelPending() => generation++;

    /// <summary>
    /// 把 sources 里压在 region（host 坐标，圆角 radius）底下的格子换成磨砂，模糊程度跟着 driver（浮层自己的合成视觉）的 Opacity 走。
    /// 准备好以后在同一段同步代码里藏原格子、挂叠加层、调用 reveal(true)；失败时不藏原格子，调用 reveal(false)。
    /// 被后来的 Apply / Clear 顶替时什么都不做，reveal 也不调用。beneath：格子底下的选中高亮，压在浮层底下时一起画进磨砂。
    /// </summary>
    public async Task Apply(IEnumerable<FrameworkElement> sources, Rect region, double radius, Visual driver, Action<bool> reveal,
        Prefetch? prepared = null, SlidingHighlight? beneath = null, Outside? outside = null)
    {
        int mine = ++generation;
        int other = outside == null ? 0 : ++outside.Target.generation;
        var layer = new Layer();
        var outer = outside is { Contained: false } ? new Layer() : null;
        var refreshed = outside?.RefreshDriver != null ? new Layer() : null;
        int behind = outside == null ? 0 : refreshed == null ? outside.Card.generation : ++outside.Card.generation;
        bool Stale() => mine != generation || outside != null &&
            (other != outside.Target.generation || behind != outside.Card.generation);
        async Task Backdrop(Outside area)
        {
            // 重拍时卡片也需要借用菜单当前藏住的主体格子。新卡片先在内存中建好，
            // 越界段用它的新轮廓和清晰外段，不依赖将被换下的那张卡片。
            if (refreshed != null)
            {
                await area.Card.Build(refreshed, behind, area.Sources, area.Bounds, area.Radius,
                    area.RefreshDriver!, null, null, null, area.Target.current);
                if (Stale()) return;
            }
            if (outer != null)
                await area.Target.Build(outer, other, area.Sources, area.Menu, radius, driver, null, null,
                    area, refreshed ?? area.Card.current);
        }
        try
        {
            var inside = Build(layer, mine, sources, region, radius, driver, prepared, beneath, null);
            if (outside == null) await inside;
            else await Task.WhenAll(inside, Backdrop(outside));
            if (Stale()) return;
            // 三层和菜单行一起提交。子菜单切换、库刷新时，原来的层都保留到此刻。
            if (refreshed != null) outside!.Card.Install(refreshed);
            if (outer != null) outside!.Target.Install(outer);
            else outside?.Target.Detach();
            Install(layer);
            reveal(true);
            Trace?.Invoke("revealed");
        }
        catch (Exception e)
        {
            if (Stale()) return;
            Trace?.Invoke("failed." + e.GetType().Name);
            Clear();
            outside?.Target.Clear();
            if (refreshed != null) outside!.Card.Clear();
            reveal(false);
        }
        finally
        {
            prepared?.Dispose();
            if (current != layer) Dispose(layer);
            if (outer != null && outside!.Target.current != outer) Dispose(outer);
            if (refreshed != null && outside!.Card.current != refreshed) Dispose(refreshed);
        }
    }

    async Task Build(Layer layer, int mine, IEnumerable<FrameworkElement> sources, Rect region, double radius, Visual driver,
        Prefetch? prepared, SlidingHighlight? beneath, Outside? outside, Layer? sibling = null)
    {
        if (!host.IsLoaded || region.Width <= 0 || region.Height <= 0) throw new InvalidOperationException("磨砂范围不可用");
        float pad = MathF.Ceiling(blur * 2.5f);
        var card = outside != null ? sibling : null;
        if (outside != null && card == null) throw new InvalidOperationException("卡片快照不可用");
        {
            Trace?.Invoke("shoot.begin");
            var picked = Nearby(sources, region).ToList();
            var shots = await Task.WhenAll(picked.Select(x => Read(x.El, x.At)));
            prepared?.Dispose();
            if (mine != generation) return;
            Trace?.Invoke("shoot.end");
            // 拍不下来的格子不藏、不进拼图
            var under = layer.Under;
            var all = new List<(FrameworkElement El, Rect At, Shot Shot)>();
            for (int i = 0; i < picked.Count; i++)
            {
                if (shots[i] is not { } shot)
                {
                    Trace?.Invoke(picked[i].Under ? "missing.under" : "missing.near");
                    continue;
                }
                layer.Pixels[picked[i].El] = shot;
                all.Add((picked[i].El, picked[i].At, shot));
                if (picked[i].Under && (outside == null || HasPixelsInMenu(shot, picked[i].At, region)))
                    under.Add((picked[i].El, picked[i].At, shot));
            }
            double scale = layer.Scale = card?.Scale ?? (all.Count > 0 ? all[0].Shot.Width / all[0].Shot.Size.Width : host.XamlRoot.RasterizationScale);
            // 选中高亮压在浮层底下（和浮层有重叠）才画进来；拼图范围把它也框进去，藏起真的高亮后外面那截照样在
            var hl = beneath?.Backdrop(host) is { } b && Overlaps(b.Bounds, region) ? b : default((Rect Bounds, double Radius, Windows.UI.Color Fill, Windows.UI.Color Stroke)?);
            IEnumerable<Rect> WithHighlight(IEnumerable<Rect> rects) => hl is { } h ? rects.Append(h.Bounds) : rects;
            void Paint(byte[] bytes, int pw, int ph, Rect bounds)
            {
                if (hl is { } h) Underlay(bytes, pw, ph, scale, new Rect(h.Bounds.X - bounds.X, h.Bounds.Y - bounds.Y, h.Bounds.Width, h.Bounds.Height), h.Radius, h.Fill, h.Stroke);
            }
            // 纹理只归这次构建所有。即使另一张失败或结果作废，已经载入的也随 layer 一起释放。
            async Task<Atlas?> Image(string role, byte[] bytes, int w, int h, Rect bounds)
            {
                var image = await Load(bytes, w, h, bounds) ?? throw new InvalidOperationException("拼图载入失败");
                layer.Parts.Add(image.Surface);
                Trace?.Invoke((outside == null ? "load." : "outside.load.") + role);
                return image;
            }
            void CutCard(byte[] bytes, int w, int h, Rect bounds)
            {
                if (outside != null)
                    FrostBackdrop.Hollow(bytes, w, h, scale, outside.Bounds.X - bounds.X, outside.Bounds.Y - bounds.Y,
                        outside.Bounds.Width, outside.Bounds.Height, outside.Radius);
            }
            Task<Atlas?> underFull = Task.FromResult<Atlas?>(null), underCut = underFull, allFull = underFull, mask = underFull;
            bool hasUnder = under.Count > 0 || hl is not null;
            if (hasUnder)
            {
                // 卡片 A 正画着跨边格子在卡外的部分。临时接管整张 A，交叠的格子只拼一次；
                // 藏放只计本次菜单自己的格子。卡片仍持有原来的 A 和全部像素。
                var parts = under;
                if (card?.Rest != null)
                {
                    layer.ReplacesRest = card;
                    parts = [.. card.Under.Concat(under).DistinctBy(x => x.El)];
                }
                var (bounds, pw, ph) = Bounds(WithHighlight(parts.Select(x => x.At)), scale);
                Trace?.Invoke("compose.begin");
                var bytes = Compose(parts, bounds, pw, ph, scale);
                Paint(bytes, pw, ph, bounds);
                CutCard(bytes, pw, ph, bounds);
                var holed = (byte[])bytes.Clone();
                FrostBackdrop.Hollow(holed, pw, ph, scale, region.X - bounds.X, region.Y - bounds.Y, region.Width, region.Height, radius);
                Trace?.Invoke("compose.end");
                underFull = Image("full", bytes, pw, ph, bounds);
                underCut = Image("cut", holed, pw, ph, bounds);
            }
            if (all.Count > under.Count || outside != null && all.Count > 0)
            {
                var (bounds, pw, ph) = Bounds(WithHighlight(all.Select(x => x.At)), scale);
                Trace?.Invoke("compose.begin");
                var bytes = Compose(all, bounds, pw, ph, scale);
                Paint(bytes, pw, ph, bounds);
                Trace?.Invoke("compose.end");
                allFull = Image("near", bytes, pw, ph, bounds);
                if (outside != null)
                {
                    // C 先用完整主体模糊，再从结果扣掉卡片，边缘才不会缺色或晕回卡片里。
                    var padded = new Rect(bounds.X - pad, bounds.Y - pad, bounds.Width + 2 * pad, bounds.Height + 2 * pad);
                    int mw = (int)Math.Round(padded.Width * scale), mh = (int)Math.Round(padded.Height * scale);
                    var alpha = new byte[mw * mh * 4];
                    Array.Fill(alpha, (byte)255);
                    CutCard(alpha, mw, mh, padded);
                    mask = Image("mask", alpha, mw, mh, padded);
                }
            }
            else allFull = underFull;
            var images = await Task.WhenAll(underFull, underCut, allFull, mask);
            Trace?.Invoke("load.end");
            if (mine != generation) return;
            if (!host.IsLoaded) throw new InvalidOperationException("磨砂画布已卸载");

            var c = ElementCompositionPreview.GetElementVisual(host).Compositor;
            T Keep<T>(T value) where T : IDisposable { layer.Parts.Add(value); return value; }
            var root = Keep(c.CreateContainerVisual());
            var fadeIn = Keep(c.CreateExpressionAnimation("Clamp(v.Opacity, 0, 1)"));
            fadeIn.SetReferenceParameter("v", driver);
            var fadeOut = Keep(c.CreateExpressionAnimation("1 - Clamp(v.Opacity, 0, 1)"));
            fadeOut.SetReferenceParameter("v", driver);
            var holeSize = new Vector2((float)region.Width, (float)region.Height);
            if (images[0] is { } full && images[1] is { } cut)
            {
                var size = new Vector2((float)full.Bounds.Width, (float)full.Bounds.Height);
                var offset = new Vector3((float)full.Bounds.X, (float)full.Bounds.Y, 0);
                var hole = new Vector2((float)(region.X - full.Bounds.X), (float)(region.Y - full.Bounds.Y));
                var rest = Keep(c.CreateSpriteVisual());   // A：挖掉浮层那块
                layer.Rest = rest;
                rest.Brush = Keep(Surface(c, cut.Surface));
                rest.Size = size; rest.Offset = offset;
                root.Children.InsertAtTop(rest);
                var piece = Keep(c.CreateSpriteVisual());  // B：浮层那块原样，浮层淡入时淡出
                piece.Brush = Keep(Surface(c, full.Surface));
                piece.Size = size; piece.Offset = offset;
                piece.Clip = Keep(Clip(c, hole, holeSize, (float)radius, layer));
                piece.StartAnimation("Opacity", fadeOut);
                root.Children.InsertAtTop(piece);
                foreach (var x in under) layer.Hidden.Add(ElementCompositionPreview.GetElementVisual(x.El));
            }
            if (images[2] is { } source)
            {
                // C：高斯模糊，精灵四周各大 pad，拼图缩回原大小放中间，往外晕开的部分也画得出来
                var size = new Vector2((float)source.Bounds.Width, (float)source.Bounds.Height);
                var padded = size + new Vector2(pad * 2);
                var inner = Keep(Surface(c, source.Surface));
                inner.TransformMatrix = Matrix3x2.CreateScale(size / padded) * Matrix3x2.CreateTranslation(pad, pad);
                Trace?.Invoke("effect.begin");
                var brush = Keep(FrostBackdrop.BlurBrush(c, blur));
                Trace?.Invoke("effect.end");
                brush.SetSourceParameter("Source", inner);
                var blurred = Keep(c.CreateSpriteVisual());
                if (images[3] is { } cutMask)
                {
                    var masked = Keep(c.CreateMaskBrush());
                    masked.Source = brush;
                    masked.Mask = Keep(Surface(c, cutMask.Surface));
                    blurred.Brush = masked;
                }
                else blurred.Brush = brush;
                blurred.Size = padded;
                blurred.Offset = new Vector3((float)source.Bounds.X - pad, (float)source.Bounds.Y - pad, 0);
                var hole = new Vector2((float)(region.X - source.Bounds.X) + pad, (float)(region.Y - source.Bounds.Y) + pad);
                blurred.Clip = Keep(Clip(c, hole, holeSize, (float)radius, layer));
                blurred.StartAnimation("Opacity", fadeIn);
                root.Children.InsertAtTop(blurred);
            }
            layer.Root = root;
            if (hl is not null && images[0] is not null) layer.Highlight = beneath;
        }
        async Task<Shot?> Read(FrameworkElement el, Rect at)
        {
            // 新卡片、当前菜单和旧卡片都可能持有已隐藏格子的原图。只读，绝不提前覆盖活动层。
            var cached = sibling?.Pixels.GetValueOrDefault(el) ?? current?.Pixels.GetValueOrDefault(el)
                ?? outside?.Card.current?.Pixels.GetValueOrDefault(el);
            if (cached != null && Math.Abs(cached.Size.Width - at.Width) < 0.5 && Math.Abs(cached.Size.Height - at.Height) < 0.5) return cached;
            if (prepared?.Find(el, at, host.XamlRoot.RasterizationScale) is { } task && await task is { } shot)
            {
                Trace?.Invoke("reuse");
                return shot;
            }
            return mine == generation ? await Shoot(el, at) : null;
        }
    }

    void Install(Layer layer)
    {
        var old = current;
        current = layer;
        try
        {
            foreach (var v in layer.Hidden) Hide(v);
            layer.Highlight?.Suppress(true);
            if (layer.ReplacesRest?.Rest is { } rest) rest.IsVisible = false;
            ElementCompositionPreview.SetElementChildVisual(host, layer.Root);
        }
        finally { if (old != null) Restore(old); }
    }

    IEnumerable<(FrameworkElement El, Rect At, bool Under)> Nearby(IEnumerable<FrameworkElement> sources, Rect region)
    {
        float pad = MathF.Ceiling(blur * 2.5f);
        var near = new Rect(region.X - pad, region.Y - pad, region.Width + pad * 2, region.Height + pad * 2);
        foreach (var el in sources)
        {
            if (el.Visibility != Visibility.Visible || el.Opacity <= 0 || el.ActualWidth <= 0 || el.ActualHeight <= 0) continue;
            var p = el.TransformToVisual(host).TransformPoint(default);
            var at = new Rect(p.X, p.Y, el.ActualWidth, el.ActualHeight);
            if (Overlaps(at, near)) yield return (el, at, Overlaps(at, region));
        }
    }

    /// <summary>立刻还原原格子、拆掉叠加层，作废还在准备的 Apply。浮层要先淡到看不见（driver 透明度 0），这一帧叠加层本来就和原格子一样。</summary>
    public void Clear()
    {
        generation++;
        Detach();
    }

    void Detach()
    {
        if (current is not { } layer) return;
        current = null;
        Restore(layer);
    }

    void Restore(Layer layer)
    {
        foreach (var v in layer.Hidden) Show(v);
        layer.Hidden.Clear();
        layer.Highlight?.Suppress(false);
        layer.Highlight = null;
        if (layer.ReplacesRest?.Rest is { } rest && current?.ReplacesRest != layer.ReplacesRest) rest.IsVisible = true;
        if (layer.Root is not null && ElementCompositionPreview.GetElementChildVisual(host) == layer.Root)
            ElementCompositionPreview.SetElementChildVisual(host, null);
        Dispose(layer);
    }

    static void Dispose(Layer layer)
    {
        for (int i = layer.Parts.Count - 1; i >= 0; i--) layer.Parts[i].Dispose();
        layer.Parts.Clear();
        layer.Rest = null;
        layer.Root = null;
    }

    static void Hide(Visual v)
    {
        hiddenCount[v] = hiddenCount.GetValueOrDefault(v) + 1;
        v.Opacity = 0;
    }

    static void Show(Visual v)
    {
        int n = hiddenCount.GetValueOrDefault(v) - 1;
        if (n > 0) { hiddenCount[v] = n; return; }
        hiddenCount.Remove(v);
        v.Opacity = 1;
    }

    static bool Overlaps(Rect a, Rect b) => a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    // 菜单只碰到主体格子的透明留白时保留原格，避免换成像素对齐的快照后，菜单旁的图标挪动半个像素。
    // 这些格子仍然参加 C 的模糊取样。交集向外取整，实际轮廓仍按圆角裁切。
    static bool HasPixelsInMenu(Shot shot, Rect at, Rect menu)
    {
        double sx = shot.Width / at.Width, sy = shot.Height / at.Height;
        int x0 = Math.Max(0, (int)Math.Floor((menu.Left - at.Left) * sx));
        int y0 = Math.Max(0, (int)Math.Floor((menu.Top - at.Top) * sy));
        int x1 = Math.Min(shot.Width, (int)Math.Ceiling((menu.Right - at.Left) * sx));
        int y1 = Math.Min(shot.Height, (int)Math.Ceiling((menu.Bottom - at.Top) * sy));
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
                if (shot.Pixels[(y * shot.Width + x) * 4 + 3] != 0) return true;
        return false;
    }

    // 拼图的范围：几个格子的外接框，四边对齐到物理像素（返回 DIP 范围和像素宽高，两者正好差 scale 倍，画出来不拉伸）
    static (Rect Bounds, int Width, int Height) Bounds(IEnumerable<Rect> rects, double scale)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var r in rects) { x0 = Math.Min(x0, r.X); y0 = Math.Min(y0, r.Y); x1 = Math.Max(x1, r.X + r.Width); y1 = Math.Max(y1, r.Y + r.Height); }
        int px0 = (int)Math.Floor(x0 * scale), py0 = (int)Math.Floor(y0 * scale);
        int w = (int)Math.Ceiling(x1 * scale) - px0, h = (int)Math.Ceiling(y1 * scale) - py0;
        return (new Rect(px0 / scale, py0 / scale, w / scale, h / scale), w, h);
    }

    // 把格子快照按位置拷进一张整图（格子互不重叠，直接覆盖）
    static byte[] Compose(List<(FrameworkElement El, Rect At, Shot Shot)> parts, Rect bounds, int w, int h, double scale)
    {
        var bytes = new byte[w * h * 4];
        foreach (var (_, at, shot) in parts)
        {
            int left = (int)Math.Round((at.X - bounds.X) * scale), top = (int)Math.Round((at.Y - bounds.Y) * scale);
            for (int y = 0; y < shot.Height; y++)
            {
                int ty = top + y;
                if (ty < 0 || ty >= h) continue;
                int sx = Math.Max(0, -left), ex = Math.Min(shot.Width, w - left);
                if (ex <= sx) continue;
                Buffer.BlockCopy(shot.Pixels, (y * shot.Width + sx) * 4, bytes, (ty * w + left + sx) * 4, (ex - sx) * 4);
            }
        }
        return bytes;
    }

    // 把选中高亮（圆角矩形：填充 + 压在边上的 1 像素描边，at 是在拼图里的位置，单位 DIP）画到格子的下面：
    // 拼图是预乘 BGRA，格子已经在里面，高亮垫在它们底下（out = 格子 + 高亮 × (1 − 格子不透明度)）；边缘按覆盖率抗锯齿，和合成层画的对得上
    static void Underlay(byte[] bgra, int width, int height, double scale, Rect at, double r, Windows.UI.Color fill, Windows.UI.Color stroke)
    {
        int x0 = Math.Max(0, (int)Math.Floor((at.X - 1) * scale)), x1 = Math.Min(width, (int)Math.Ceiling((at.X + at.Width + 1) * scale));
        int y0 = Math.Max(0, (int)Math.Floor((at.Y - 1) * scale)), y1 = Math.Min(height, (int)Math.Ceiling((at.Y + at.Height + 1) * scale));
        double cx = at.X + at.Width / 2, cy = at.Y + at.Height / 2, hx = at.Width / 2 - r, hy = at.Height / 2 - r;
        double fa = fill.A / 255.0, sa = stroke.A / 255.0;
        for (int py = y0; py < y1; py++)
            for (int px = x0; px < x1; px++)
            {
                double dx = Math.Abs((px + 0.5) / scale - cx) - hx, dy = Math.Abs((py + 0.5) / scale - cy) - hy;
                double d = Math.Sqrt(Math.Max(dx, 0) * Math.Max(dx, 0) + Math.Max(dy, 0) * Math.Max(dy, 0)) + Math.Min(Math.Max(dx, dy), 0) - r;
                double inside = Math.Clamp(0.5 - d * scale, 0, 1), edge = Math.Clamp(0.5 - (Math.Abs(d) - 0.5) * scale, 0, 1);
                double f = fa * inside, s = sa * edge;
                double a = s + f * (1 - s);
                if (a <= 0) continue;
                int i = (py * width + px) * 4;
                double under = 1 - bgra[i + 3] / 255.0;
                if (under <= 0) continue;
                bgra[i] = (byte)Math.Round(bgra[i] + (stroke.B * s + fill.B * f * (1 - s)) * under);
                bgra[i + 1] = (byte)Math.Round(bgra[i + 1] + (stroke.G * s + fill.G * f * (1 - s)) * under);
                bgra[i + 2] = (byte)Math.Round(bgra[i + 2] + (stroke.R * s + fill.R * f * (1 - s)) * under);
                bgra[i + 3] = (byte)Math.Round(bgra[i + 3] + a * 255 * under);
            }
    }

    sealed record Atlas(LoadedImageSurface Surface, Rect Bounds);

    static async Task<Atlas?> Load(byte[] bgra, int width, int height, Rect bounds)
    {
        // 载入异步等 LoadCompleted。保留每张图的任务到完成，异常时也不能把菜单永久留在透明状态。
        var pending = FrostBackdrop.Load(bgra, width, height);
        try
        {
            var surface = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            return surface == null ? null : new Atlas(surface, bounds);
        }
        catch (TimeoutException)
        {
            _ = ReleaseLate(pending);
            throw;
        }

        static async Task ReleaseLate(Task<LoadedImageSurface?> loading)
        {
            try { (await loading)?.Dispose(); }
            catch (Exception) { } // 载入超时已按失败处理，迟到的结果只做清理
        }
    }

    static CompositionSurfaceBrush Surface(Compositor c, LoadedImageSurface image)
    {
        var b = c.CreateSurfaceBrush(image);
        b.Stretch = CompositionStretch.Fill;
        return b;
    }

    static CompositionGeometricClip Clip(Compositor c, Vector2 offset, Vector2 size, float radius, Layer layer)
    {
        var shape = c.CreateRoundedRectangleGeometry();
        layer.Parts.Add(shape);
        shape.Offset = offset;
        shape.Size = size;
        shape.CornerRadius = new Vector2(radius);
        return c.CreateGeometricClip(shape);
    }

    // 拍一个格子；拍不下来的返回 null：不藏它，也不进拼图
    static async Task<Shot?> Shoot(FrameworkElement el, Rect at, Prefetch? batch = null)
    {
        try
        {
            if (hiddenCount.ContainsKey(ElementCompositionPreview.GetElementVisual(el))) return null;   // 别的浮层正藏着它，拍出来是空的：这次不管它
            var rtb = new RenderTargetBitmap();
            Trace?.Invoke("render.begin");
            await rtb.RenderAsync(el);
            Trace?.Invoke("render.end");
            if (batch?.Cancelled == true || rtb.PixelWidth == 0 || rtb.PixelHeight == 0) return null;
            // 没有底色的元素只拍到内容的外接框，和格子尺寸对不上就不管它（不然会被拉伸）
            if (Math.Abs(rtb.PixelWidth / at.Width - rtb.PixelHeight / at.Height) > 0.05 * (rtb.PixelWidth / at.Width)) return null;
            Trace?.Invoke("pixels.begin");
            var data = (await rtb.GetPixelsAsync()).ToArray();
            Trace?.Invoke("pixels.end");
            return batch?.Cancelled == true ? null : new Shot(data, rtb.PixelWidth, rtb.PixelHeight, new Size(at.Width, at.Height));
        }
        catch (Exception) { return null; }
    }
}

