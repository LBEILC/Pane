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
//   高亮在 Apply 拼图时才画，预拍和不预拍（键盘、菜单键打开）两条路一样。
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
        public readonly List<Visual> Hidden = [];
        public readonly List<IDisposable> Parts = [];
        public SlidingHighlight? Highlight;   // 画进了拼图、藏起来的选中高亮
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
    // 拍过的格子的像素：重拍时（浮层变大小、底下重画）格子已经藏着，拍不出来，用上次的（Clear 时清掉）
    readonly Dictionary<UIElement, Shot> pixels = [];

    /// <summary>磨砂在不在（叠加层已经挂上）。</summary>
    public bool Active => current is not null;

    /// <summary>
    /// 把 sources 里压在 region（host 坐标，圆角 radius）底下的格子换成磨砂，模糊程度跟着 driver（浮层自己的合成视觉）的 Opacity 走。
    /// 准备好以后在同一段同步代码里藏原格子、挂叠加层、调用 reveal(true)；失败时不藏原格子，调用 reveal(false)。
    /// 被后来的 Apply / Clear 顶替时什么都不做，reveal 也不调用。beneath：格子底下的选中高亮，压在浮层底下时一起画进磨砂。
    /// </summary>
    public async Task Apply(IEnumerable<FrameworkElement> sources, Rect region, double radius, Visual driver, Action<bool> reveal, Prefetch? prepared = null, SlidingHighlight? beneath = null)
    {
        int mine = ++generation;
        if (!host.IsLoaded || region.Width <= 0 || region.Height <= 0) { prepared?.Dispose(); Clear(); reveal(false); return; }
        float pad = MathF.Ceiling(blur * 2.5f);
        var layer = new Layer();
        try
        {
            Trace?.Invoke("shoot.begin");
            var picked = Nearby(sources, region).ToList();
            var shots = await Task.WhenAll(picked.Select(x => Read(x.El, x.At)));
            prepared?.Dispose();
            if (mine != generation) return;
            Trace?.Invoke("shoot.end");
            var live = picked.Select(x => (UIElement)x.El).ToHashSet();
            foreach (var gone in pixels.Keys.Where(k => !live.Contains(k)).ToList()) pixels.Remove(gone);
            // 拍不下来的格子不藏、不进拼图
            var under = new List<(FrameworkElement El, Rect At, Shot Shot)>();
            var all = new List<(FrameworkElement El, Rect At, Shot Shot)>();
            for (int i = 0; i < picked.Count; i++)
            {
                if (shots[i] is not { } shot) continue;
                pixels[picked[i].El] = shot;
                all.Add((picked[i].El, picked[i].At, shot));
                if (picked[i].Under) under.Add((picked[i].El, picked[i].At, shot));
            }
            double scale = all.Count > 0 ? all[0].Shot.Width / all[0].Shot.Size.Width : host.XamlRoot.RasterizationScale;
            // 选中高亮压在浮层底下（和浮层有重叠）才画进来；拼图范围把它也框进去，藏起真的高亮后外面那截照样在
            var hl = beneath?.Backdrop(host) is { } b && Overlaps(b.Bounds, region) ? b : default((Rect Bounds, double Radius, Windows.UI.Color Fill, Windows.UI.Color Stroke)?);
            IEnumerable<Rect> WithHighlight(IEnumerable<Rect> rects) => hl is { } h ? rects.Append(h.Bounds) : rects;
            void Paint(byte[] bytes, int pw, int ph, Rect bounds)
            {
                if (hl is { } h) Underlay(bytes, pw, ph, scale, new Rect(h.Bounds.X - bounds.X, h.Bounds.Y - bounds.Y, h.Bounds.Width, h.Bounds.Height), h.Radius, h.Fill, h.Stroke);
            }
            // 拼图：压着的格子一张（整的 + 挖掉浮层那块的），附近所有格子一张（只用来模糊）；三张一起编码、载入
            Task<Atlas?> underFull = Task.FromResult<Atlas?>(null), underCut = underFull, allFull = underFull;
            bool hasUnder = under.Count > 0 || hl is not null;
            if (hasUnder)
            {
                var (bounds, pw, ph) = Bounds(WithHighlight(under.Select(x => x.At)), scale);
                Trace?.Invoke("compose.begin");
                var bytes = Compose(under, bounds, pw, ph, scale);
                Paint(bytes, pw, ph, bounds);
                var holed = (byte[])bytes.Clone();
                FrostBackdrop.Hollow(holed, pw, ph, scale, region.X - bounds.X, region.Y - bounds.Y, region.Width, region.Height, radius);
                Trace?.Invoke("compose.end");
                underFull = Load(bytes, pw, ph, bounds);
                underCut = Load(holed, pw, ph, bounds);
            }
            if (all.Count > under.Count)
            {
                var (bounds, pw, ph) = Bounds(WithHighlight(all.Select(x => x.At)), scale);
                Trace?.Invoke("compose.begin");
                var bytes = Compose(all, bounds, pw, ph, scale);
                Paint(bytes, pw, ph, bounds);
                Trace?.Invoke("compose.end");
                allFull = Load(bytes, pw, ph, bounds);
            }
            else allFull = underFull;
            var images = await Task.WhenAll(underFull, underCut, allFull);
            Trace?.Invoke("load.end");
            foreach (var image in images.Distinct()) if (image is not null) layer.Parts.Add(image.Surface);
            if (mine != generation || !host.IsLoaded) { Dispose(layer); return; }
            if (hasUnder && (images[0] is null || images[1] is null) || (all.Count > 0 || hasUnder) && images[2] is null) throw new InvalidOperationException("拼图载入失败");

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
                blurred.Brush = brush;
                blurred.Size = padded;
                blurred.Offset = new Vector3((float)source.Bounds.X - pad, (float)source.Bounds.Y - pad, 0);
                var hole = new Vector2((float)(region.X - source.Bounds.X) + pad, (float)(region.Y - source.Bounds.Y) + pad);
                blurred.Clip = Keep(Clip(c, hole, holeSize, (float)radius, layer));
                blurred.StartAnimation("Opacity", fadeIn);
                root.Children.InsertAtTop(blurred);
            }
            layer.Root = root;
            // 同一段同步代码：藏原格子（和画进去的高亮）、挂新的、拆旧的、让浮层出现，合成层一次提交
            foreach (var v in layer.Hidden) Hide(v);
            if (hl is not null && images[0] is not null) { beneath!.Suppress(true); layer.Highlight = beneath; }
            ElementCompositionPreview.SetElementChildVisual(host, root);
            var old = current;
            current = layer;
            if (old is not null) Restore(old);
            reveal(true);
            Trace?.Invoke("revealed");
        }
        catch (Exception)
        {
            prepared?.Dispose();
            Dispose(layer);
            if (mine != generation) return;
            Clear();
            reveal(false);
        }
        async Task<Shot?> Read(FrameworkElement el, Rect at)
        {
            if (pixels.TryGetValue(el, out var cached) && Math.Abs(cached.Size.Width - at.Width) < 0.5 && Math.Abs(cached.Size.Height - at.Height) < 0.5) return cached;
            if (prepared?.Find(el, at, host.XamlRoot.RasterizationScale) is { } task && await task is { } shot)
            {
                Trace?.Invoke("reuse");
                return shot;
            }
            return mine == generation ? await Shoot(el, at) : null;
        }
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
        pixels.Clear();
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
        if (layer.Root is not null && ElementCompositionPreview.GetElementChildVisual(host) == layer.Root)
            ElementCompositionPreview.SetElementChildVisual(host, null);
        Dispose(layer);
    }

    static void Dispose(Layer layer)
    {
        for (int i = layer.Parts.Count - 1; i >= 0; i--) layer.Parts[i].Dispose();
        layer.Parts.Clear();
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
        => await FrostBackdrop.Load(bgra, width, height) is { } surface ? new Atlas(surface, bounds) : null;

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

