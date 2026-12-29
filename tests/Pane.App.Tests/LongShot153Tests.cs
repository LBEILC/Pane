using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Services;

namespace Pane.Services
{
    // 拼接的测试只在内存里合成，不编码 PNG，不加载原生库。
    static class ScreenshotLongShotNative
    {
        internal static int PngOpen(string path, int width, int height, out nint png) => throw new NotSupportedException();
        internal static int PngRows(nint png, byte[] data, int rows, int stride) => throw new NotSupportedException();
        internal static int PngCommit(nint png) => throw new NotSupportedException();
        internal static void PngClose(nint png) { }
    }
}

// issue 153：长截图小幅滚动。画面全部由固定算式生成，逐帧送进真实的匹配和拼接代码，不截屏。
static class LongShot153Tests
{
    const int W = 1200, H = 800;
    static int count;

    static void Check(bool ok, string name)
    {
        Interlocked.Increment(ref count);
        if (!ok) throw new Exception("153: " + name);
    }

    // 沿滚动方向很长的一页，Frame 取其中一屏。横向时把两个轴对调。
    sealed class Page(int length, Func<int, int, uint> color, bool horizontal = false, int top = 0, int bottom = 0)
    {
        readonly uint[] pixels = Paint(length, horizontal ? H : W, color);
        int Axis => horizontal ? W : H;
        int Breadth => horizontal ? H : W;

        static uint[] Paint(int length, int breadth, Func<int, int, uint> color)
        {
            var all = new uint[length * breadth];
            Parallel.For(0, length, m => { for (int c = 0; c < breadth; c++) all[m * breadth + c] = color(m, c); });
            return all;
        }

        // extra 是金样多出的长度。top、bottom 两段是固定栏，始终留在屏幕原位。
        internal ScreenshotImage Frame(int offset, int extra = 0)
        {
            int axis = Axis + extra, w = horizontal ? axis : W, h = horizontal ? H : axis;
            var bytes = new byte[w * h * 4];
            var output = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
            for (int m = 0; m < axis; m++)
                for (int c = 0; c < Breadth; c++)
                    output[horizontal ? c * w + m : m * w + c] = m < top ? Noise(m + 90000, c) :
                        m >= axis - bottom ? Noise(m - axis + 95000, c) : pixels[(m + offset) * Breadth + c];
            return new(w, h, bytes);
        }
    }

    static uint Hash(int a, int b)
    {
        uint n = unchecked((uint)(a + 97) * 2654435761u ^ (uint)(b + 31) * 2246822519u);
        n = unchecked((n ^ (n >> 15)) * 2246822519u);
        return n ^ (n >> 13);
    }
    static uint Noise(int m, int c) => 0xff000000 | Hash(m, c) & 0xffffff;

    // 合成的文字：每个字是固定的 5×5 笔画块，同一个字在哪里都一样。size 是笔画粗细。
    static uint Glyph(int id, int y, int x, int size)
    {
        if (x < 0 || y < 0 || x >= size * 5 || y >= size * 5) return 0xffffffff;
        uint n = Hash(id, y / size * 5 + x / size);
        return (n & 1) == 0 ? 0xffffffff : 0xff000000 | (n >> 8 & 63) * 0x010101;
    }

    // 1200 宽页面居中一栏 700 px：每 8 行正文（行高 26，字高 15）一个标题，标题文字固定，只有编号不同。
    static uint Article(int m, int c)
    {
        const int Lead = 24, Heading = 41, Block = Heading + 8 * 26;
        int x = c - 250, y = m - Lead;
        if (x is < 0 or >= 700 || y < 0) return 0xffffffff;
        int block = y / Block, inside = y % Block;
        if (inside < Heading)
        {
            int at = x / 24;
            return at > 28 ? 0xffffffff : Glyph(at == 1 ? 500 + block : 400 + at, inside - 8, x % 24, 4);
        }
        int line = (inside - Heading) / 26, row = (inside - Heading) % 26, letter = x / 16;
        return Glyph((int)(Hash(block * 8 + line, letter) % 300), row - 5, x % 16, 3);
    }

    static bool Same(ScreenshotImage a, ScreenshotImage b) =>
        a.Width == b.Width && a.Height == b.Height && a.Pixels.AsSpan().SequenceEqual(b.Pixels);
    static int Moving(ScreenshotLongShotDocument doc, ScreenshotImage frame) => doc.Apply(doc.Plan(frame, false), false);
    static ScreenshotLongShotDocument Start(ScreenshotImage frame) => new(frame, 48, 24);
    static bool Stopped(ScreenshotLongShotDocument doc) => doc.Progress.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch;

    internal static int Run()
    {
        count = 0;
        var noise = new Page(4000, Noise);
        var article = new Page(3000, Article);
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 4 },
            () => Continuous(noise), () => ContinuousSideways(), () => Headings(article), () => Jumps(noise, article),
            () => Backward(noise), () => Repeating(), () => Torn(noise), () => InnerRegion(), Cards, () => Scrollbar(article));
        return count;
    }

    // 停稳前就要长出来，最后一帧停稳后总长和像素都对。
    static void Stream(Page page, string name, int start, IEnumerable<int> offsets, bool live = true)
    {
        using var doc = Start(page.Frame(start));
        int written = 0, last = 0;
        foreach (int offset in offsets)
        {
            written += Moving(doc, page.Frame(start + offset));
            last = offset;
            Check(written <= offset && !Stopped(doc), name + " 途中不多写、不报错");
        }
        Check(!live || written > 0, name + " 停稳前已写入");
        written += doc.Accept(page.Frame(start + last), false);
        Check(written == last && Same(doc.Compose(false, default), page.Frame(start, last)), name + " 总长与像素一致");
    }

    static IEnumerable<int> Steps(int step, int count) => Enumerable.Range(1, count).Select(i => i * step);

    static void Continuous(Page noise)
    {
        Stream(noise, "连续 8 px 到 40", 0, Steps(8, 5));
        foreach (int step in new[] { 1, 2, 4, 5, 12, 20, 40 }) Stream(noise, "连续每帧 " + step, 100, Steps(step, Math.Max(10, 40 / step)));
        // 越来越快、途中停留在同一位置
        Stream(noise, "变速", 0, [3, 9, 20, 20, 45, 110, 260, 540, 900]);
        // 原来的快滚：每帧一百多到五百像素
        foreach (int step in new[] { 100, 150, 267, 500 }) Stream(noise, "快滚每帧 " + step, 0, Steps(step, 5));
        // 不到一小段的位移留给停稳后写
        Stream(noise, "只动 6 px", 0, [3, 6], false);

        // 每次写入都要重画预览。快滚的写入次数与 issue 138 修好时相同，慢滚约三帧一次。
        foreach (var (step, expected) in new[] { (100, 3), (114, 3), (150, 4), (267, 9), (8, 3) })
        {
            using var doc = Start(noise.Frame(0));
            int writes = 0;
            foreach (int offset in Steps(step, 10)) if (Moving(doc, noise.Frame(offset)) > 0) writes++;
            Check(writes == expected, $"每帧 {step} 写入 {writes} 次，应为 {expected} 次");
        }
    }

    static void ContinuousSideways()
    {
        var page = new Page(2200, Noise, true);
        Stream(page, "横向连续 8 px", 0, Steps(8, 5));
        // 往上、往左倒着滚，条带接在前面
        foreach (var (wide, name) in new[] { (page, "向左"), (new Page(1500, Noise), "向上") })
        {
            using var doc = Start(wide.Frame(400));
            int written = 0;
            foreach (int offset in Steps(8, 5)) written += Moving(doc, wide.Frame(400 - offset));
            Check(written > 0, name + "停稳前已写入");
            written += doc.Accept(wide.Frame(360), false);
            Check(written == 40 && Same(doc.Compose(false, default), wide.Frame(360, 40)), name + "像素一致");
        }
    }

    static void Headings(Page article)
    {
        // 相隔三块的标题只在窄条里重合，不能挤掉真正的小位移。起点逐像素移过一个标题，两个方向都比。
        var frames = Enumerable.Range(0, 90).Select(n => article.Frame(n)).ToArray();
        foreach (int shift in new[] { 8, 12, 16, 20, 24, 28 })
            for (int start = 0; start < 60; start++)
            {
                Check(ScreenshotLongShotMatch.Find(frames[start], frames[start + shift], null, out _)?.Shift == shift, $"重复标题匹配 +{shift} 起点 {start}");
                Check(ScreenshotLongShotMatch.Find(frames[start + shift], frames[start], null, out _)?.Shift == -shift, $"重复标题匹配 -{shift} 起点 {start}");
            }
        foreach (int start in new[] { 0, 6, 12, 27, 40 })
            foreach (int shift in new[] { 8, 12, 16, 20, 24, 28 })
            {
                using var doc = Start(article.Frame(start));
                string name = $"重复标题拼接 {start}+{shift}";
                Check(doc.Accept(article.Frame(start + shift), false) == shift && doc.Progress.Status == LongShotStatus.Stitching, name);
                Check(Same(doc.Compose(false, default), article.Frame(start, shift)), name + " 像素一致");
            }
        Stream(article, "重复标题连续滚动", 0, Steps(8, 20));
    }

    static void Jumps(Page noise, Page article)
    {
        foreach (int shift in new[] { 540, 600, 700, 760 })
        {
            using var unique = Start(noise.Frame(0));
            Check(unique.Accept(noise.Frame(shift), false) == 0 && unique.Progress is { Status: LongShotStatus.TooFast, Height: H }, "一下跳过 " + shift + " 提示过快且不写入");
            Check(unique.Accept(noise.Frame(300), false) == 300 && Same(unique.Compose(false, default), noise.Frame(0, 300)), "跳过后滚回来接上 " + shift);
            foreach (int start in new[] { 0, 52, 249 })
            {
                using var doc = Start(article.Frame(start));
                Check(doc.Accept(article.Frame(start + shift), false) == 0 && Stopped(doc) && doc.Progress.Height == H, $"重复标题页跳过 {start}+{shift} 不写入");
            }
        }
    }

    // 每 640 px 一张模板相同的卡片，只有一个编号不同。真实跳过 700 时，错位 60 几乎处处吻合。
    static void Cards()
    {
        var page = new Page(3000, (m, c) =>
        {
            int card = m / 640, y = m % 640;
            if (y is >= 300 and < 315 && c is >= 610 and < 625) return Glyph(700 + card, y - 300, c - 610, 3);
            return Article(y + 24, c);
        });
        foreach (int start in new[] { 0, 45, 130 })
            foreach (int shift in new[] { 560, 600, 660, 700, 740 })
            {
                using var doc = Start(page.Frame(start));
                Check(doc.Accept(page.Frame(start + shift), false) == 0 && Stopped(doc) && doc.Progress.Height == H, $"相似卡片跳过 {start}+{shift} 不误拼");
            }
    }

    // 选区里带着浏览器滚动条：滑块按自己的比例移动，不能让真正的小位移落选。
    static void Scrollbar(Page article)
    {
        ScreenshotImage Frame(int offset)
        {
            var frame = article.Frame(offset);
            var pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
            for (int y = 0; y < H; y++)
                pixels.Slice(y * W + W - 15, 15).Fill(y >= 40 + offset / 8 && y < 160 + offset / 8 ? 0xff909090 : 0xfff0f0f0);
            return frame;
        }
        foreach (int shift in new[] { 8, 12, 16, 20, 24, 28 })
            for (int start = 0; start < 60; start++)
                Check(ScreenshotLongShotMatch.Find(Frame(start), Frame(start + shift), null, out _)?.Shift == shift, $"带滚动条重复标题匹配 +{shift} 起点 {start}");
    }

    static void Backward(Page noise)
    {
        using var doc = Start(noise.Frame(200));
        foreach (int offset in Steps(8, 8)) Moving(doc, noise.Frame(200 + offset));
        doc.Accept(noise.Frame(264), false);
        Check(doc.Progress.Height == H + 64, "先向下 64");
        foreach (int offset in Steps(8, 12)) Check(Moving(doc, noise.Frame(264 - offset)) == 0, "锁定方向后往回滚不写入");
        Check(doc.Accept(noise.Frame(168), false) == 0 && doc.Progress.Height == H + 64, "往回滚停稳也不写入");
        int written = 0;
        foreach (int offset in Steps(8, 20)) written += Moving(doc, noise.Frame(168 + offset));
        written += doc.Accept(noise.Frame(328), false);
        Check(written == 64 && Same(doc.Compose(false, default), noise.Frame(200, 128)), "再往下只接新内容");

        // 有候选时来回抖动，候选不会被反方向的画面印证
        using var shaking = Start(noise.Frame(200));
        foreach (int offset in new[] { 8, 16, 10, 18, 9, 30, 44 }) Moving(shaking, noise.Frame(200 + offset));
        shaking.Accept(noise.Frame(244), false);
        Check(Same(shaking.Compose(false, default), noise.Frame(200, 44)), "来回抖动后像素一致");
    }

    static void Repeating()
    {
        // 每 20、60、200 px 完全重复的页面，位移有多个同样好的解，不能猜。
        foreach (int period in new[] { 20, 60, 200 })
        {
            var page = new Page(2000, (m, c) => Noise(m % period, c));
            using var doc = Start(page.Frame(0));
            foreach (int offset in Steps(8, 6)) Check(Moving(doc, page.Frame(offset)) == 0, "周期纹理途中不写入 " + period);
            Check(doc.Accept(page.Frame(48), false) == 0 && doc.Progress is { Status: LongShotStatus.Mismatch, Height: H }, "周期纹理停稳后提示 " + period);
        }
    }

    static void Torn(Page noise)
    {
        // 画到一半：下半截空白、下半截还是上一帧、上半截还是上一帧。
        foreach (int step in new[] { 8, 24, 100 })
            foreach (int kind in new[] { 0, 1, 2 })
                foreach (int at in new[] { 1, 2, 3, 5 })
                {
                    using var doc = Start(noise.Frame(0));
                    string name = $"画到一半 {step}/{kind}/{at}";
                    for (int i = 1; i <= 8; i++)
                    {
                        // 顺带丢一帧
                        if (i == 6) continue;
                        var frame = noise.Frame(i * step);
                        if (i == at)
                        {
                            int half = frame.Pixels.Length / 2;
                            if (kind == 0) frame.Pixels.AsSpan(half).Fill(255);
                            else
                            {
                                var old = noise.Frame((i - 1) * step).Pixels;
                                old.AsSpan(kind == 1 ? half.. : ..half).CopyTo(frame.Pixels.AsSpan(kind == 1 ? half.. : ..half));
                            }
                        }
                        Moving(doc, frame);
                    }
                    doc.Accept(noise.Frame(8 * step), false);
                    Check(Same(doc.Compose(false, default), noise.Frame(0, 8 * step)), name + " 坏内容不进图");
                }
    }

    static void InnerRegion()
    {
        // 上下有固定栏，正文只占中间 530 px。相隔几块的标题同样只在窄条里重合。
        foreach (int shift in new[] { 8, 12, 16, 20, 24, 28 })
            foreach (int start in Steps(5, 30))
            {
                var page = inner.Value;
                using var doc = Start(page.Frame(start));
                Check(doc.Accept(page.Frame(start + shift), false) == shift && Same(doc.Compose(false, default), page.Frame(start, shift)), $"固定栏内小位移 {start}+{shift}");
            }
        using var far = Start(inner.Value.Frame(0));
        Check(far.Accept(inner.Value.Frame(400), false) == 400 && Same(far.Compose(false, default), inner.Value.Frame(0, 400)), "固定栏内重叠较少的真实位移照旧接上");
    }
    static readonly Lazy<Page> inner = new(() => new(3000, Article, top: 150, bottom: 120));
}
