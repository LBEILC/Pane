using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Services;

// issue 155：页面有循环动画、半透明卡片叠着固定背景时的长截图。画面由固定算式生成，不截屏。
// 布局照反馈里的最小复现页：每排五张模板相同的卡片（只有编号不同），上面一个上下浮动的圆，顶栏半透明。
static class LongShot155Tests
{
    const int W = 1100, H = 720, Header = 110, Pitch = 260, CardHeight = 244, Column = 212, CardWidth = 196, Rows = 7, Bar = 15;
    static int count;

    static void Check(bool ok, string name)
    {
        Interlocked.Increment(ref count);
        if (!ok) throw new Exception("155: " + name);
    }

    enum Idle { None, Float, Steps }

    static uint Hash(int a, int b)
    {
        uint n = unchecked((uint)(a + 97) * 2654435761u ^ (uint)(b + 31) * 2246822519u);
        n = unchecked((n ^ (n >> 15)) * 2246822519u);
        return n ^ (n >> 13);
    }
    // 5×5 笔画块的字，返回 0（墨）或 1（空）
    static double Glyph(int id, int y, int x, int size) =>
        x < 0 || y < 0 || x >= size * 5 || y >= size * 5 || (Hash(id, y / size * 5 + x / size) & 1) == 0 ? 1 : 0;

    readonly record struct Color(double R, double G, double B)
    {
        internal Color Over(Color under, double alpha) => new(R * alpha + under.R * (1 - alpha), G * alpha + under.G * (1 - alpha), B * alpha + under.B * (1 - alpha));
        internal uint Pack() => 0xff000000 | (uint)Math.Round(R) << 16 | (uint)Math.Round(G) << 8 | (uint)Math.Round(B);
    }
    static readonly Color White = new(255, 255, 255), Ink = new(40, 44, 60);

    // 固定在屏幕上的背景：16 px 点阵加右上角的淡色光斑
    static Color Backdrop(int y, int x, bool shown)
    {
        if (!shown) return White;
        double far = Math.Sqrt((x - 900.0) * (x - 900) + (y - 120.0) * (y - 120)) / 420;
        var glow = new Color(254, 243, 199).Over(White, far >= 1 ? 0 : 0.4 * (1 - far));
        return x % 16 < 2 && y % 16 < 2 ? new Color(203, 213, 225).Over(glow, 0.5) : glow;
    }

    static Color Content(int m, int x, Color under, Idle idle, double phase)
    {
        int y = m - Header - 20, left = x - 20;
        if (y < 0 || left < 0 || y >= Rows * Pitch || left >= 5 * Column) return under;
        int row = y / Pitch, column = left / Column, cy = y % Pitch, cx = left % Column, card = row * 5 + column;
        if (cy >= CardHeight || cx >= CardWidth) return under;
        if (cy == 0 || cx == 0 || cy == CardHeight - 1 || cx == CardWidth - 1) return new(228, 228, 232);
        var paper = White.Over(under, 1 - 0.65 * (cx + cy) / (CardWidth + CardHeight));
        // 名字里只有编号不同，按钮每张都一样
        if (cy is >= 150 and < 165 && cx is >= 20 and < 170)
        {
            int at = (cx - 20) / 18, id = at < 5 ? 100 + at : at == 5 ? 200 + card / 10 : at == 6 ? 200 + card % 10 : -1;
            return id < 0 ? paper : Ink.Over(paper, 1 - Glyph(id, cy - 150, (cx - 20) % 18, 3));
        }
        if (cy is >= 190 and < 226 && cx is >= 16 and < 180)
            return White.Over(new(251 - cx / 16, 146 + cx / 8, 60), cy is >= 200 and < 215 && cx is >= 40 and < 148 && Glyph(300 + (cx - 40) / 18, cy - 200, (cx - 40) % 18, 3) == 0 ? 1 : 0);
        double wave = (1 - Math.Cos(phase * Math.PI * 2)) / 2;
        double lift = idle switch { Idle.Float => -8 * wave, Idle.Steps => Math.Round(-8 * wave), _ => 0 };
        double radius = 52 * (idle == Idle.Float ? 1 + 0.03 * wave : 1);
        double dy = cy - 80 - lift, dx = cx - 98, distance = Math.Sqrt(dx * dx + dy * dy);
        double cover = Math.Clamp(radius + 0.5 - distance, 0, 1);
        if (cover == 0) return paper;
        double shade = Math.Clamp(Math.Sqrt((dx + 16) * (dx + 16) + (dy + 20) * (dy + 20)) / 80, 0, 1);
        return new Color(253 - 9 * shade, 230 - 116 * shade, 138 + 44 * shade).Over(paper, cover);
    }

    // milliseconds 决定动画相位，一圈 4 秒
    static ScreenshotImage Frame(int offset, int milliseconds, Idle idle = Idle.Float, bool backdrop = true)
    {
        var bytes = new byte[W * H * 4];
        double phase = milliseconds % 4000 / 4000.0;
        for (int y = 0; y < H; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(y * W * 4, W * 4));
            for (int x = 0; x < W; x++)
            {
                var color = Content(y + offset, x, Backdrop(y, x, backdrop), idle, phase);
                if (y < Header)
                {
                    color = White.Over(color, 0.85);
                    if (y is >= 40 and < 65 && x is >= 24 and < 324) color = Ink.Over(color, 1 - Glyph(400 + (x - 24) / 30, y - 40, (x - 24) % 30, 5));
                    if (y == Header - 1) color = new(232, 232, 236);
                }
                if (x >= W - Bar)
                {
                    // 滚动条盖在最右边，上下是箭头，滑块随滚动位置走
                    int thumb = 18 + offset * (H - 36) / (Rows * Pitch + 200), size = (H - 36) * H / (Rows * Pitch + 200);
                    color = y >= thumb && y < thumb + size && x is >= W - Bar + 3 and < W - 3 ? new(150, 150, 150) : new(44, 44, 44);
                }
                row[x] = color.Pack();
            }
        }
        return new(W, H, bytes);
    }

    static ScreenshotLongShotDocument Start(ScreenshotImage frame) => new(frame, 48, 24);
    static bool Stopped(ScreenshotLongShotDocument doc) => doc.Progress.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch;

    // 停在一个位置看若干帧。相邻 67 毫秒，同自动滚动时的采样。
    static ScreenshotImage Rest(ScreenshotLongShotDocument doc, int offset, int from, int frames, Idle idle, bool backdrop, string name)
    {
        var previous = Frame(offset, from, idle, backdrop);
        for (int k = 1; k < frames; k++)
        {
            var next = Frame(offset, from + k * 67, idle, backdrop);
            Check(previous.Pixels.AsSpan().SequenceEqual(next.Pixels) || !doc.Watch(previous, next, false, false), name + " 停住时只算动画");
            previous = next;
        }
        return previous;
    }

    // 接好的图：前一帧整屏，下面是新一帧最底下 added 行
    static bool Joined(ScreenshotImage whole, ScreenshotImage first, params (ScreenshotImage Frame, int Added)[] parts)
    {
        int row = W * 4, at = first.Pixels.Length;
        if (whole.Height != H + parts.Sum(p => p.Added) || !whole.Pixels.AsSpan(0, at).SequenceEqual(first.Pixels)) return false;
        foreach (var (frame, added) in parts)
        {
            if (!whole.Pixels.AsSpan(at, added * row).SequenceEqual(frame.Pixels.AsSpan((H - added) * row))) return false;
            at += added * row;
        }
        return true;
    }

    internal static int Run()
    {
        count = 0;
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 6 }, Still, () => Known(true), () => Known(false), Continuous, Everywhere, Rowful, Backward, Strange, Repeated);
        return count;
    }

    // 第一层：滚动位置不变，只有动画在变，一行都不能多
    static void Still()
    {
        foreach (var idle in new[] { Idle.Float, Idle.Steps })
            foreach (bool backdrop in new[] { true, false })
            {
                string name = $"只有动画 {idle}/{backdrop}";
                using var doc = Start(Frame(0, 300, idle, backdrop));
                var previous = Rest(doc, 0, 300, 6, idle, backdrop, name);
                for (int at = 700; at < 4700; at += 267)
                {
                    var next = Frame(0, at, idle, backdrop);
                    if (!previous.Pixels.AsSpan().SequenceEqual(next.Pixels)) Check(!doc.Watch(previous, next, true, false), name + " 滚轮没有滚动页面时仍算停住");
                    Check(doc.Plan(next, true) is var step && step.Same, name + " 识别为没有滚动");
                    Check(doc.Apply(step, true) == 0 && doc.Progress is { Height: H, Status: not LongShotStatus.Mismatch }, name + " 不新增行、不报错");
                    previous = next;
                }
            }
    }

    // 第二层：真实位移 100，动画开关 × 背景开关 × 起始相位
    static void Known(bool backdrop)
    {
        foreach (var idle in new[] { Idle.None, Idle.Float })
            foreach (int phase in idle == Idle.None ? new[] { 0 } : [0, 700, 1400, 1950, 2600, 3300])
                foreach (int shift in new[] { 100, 37 })
                {
                    string name = $"滚动 {shift} {idle}/{backdrop}/{phase}";
                    using var doc = Start(Frame(0, phase, idle, backdrop));
                    Rest(doc, 0, phase, 8, idle, backdrop, name);
                    var anchor = Frame(0, phase + 7 * 67, idle, backdrop);
                    doc.Accept(anchor, true);
                    var previous = anchor;
                    int added = 0;
                    ScreenshotImage frame = anchor;
                    for (int k = 0; k < 14 && added == 0; k++)
                    {
                        frame = Frame(shift, phase + 800 + k * 67, idle, backdrop);
                        if (k == 0) Check(doc.Watch(previous, frame, true, false), name + " 认出在滚动");
                        else if (idle != Idle.None) Check(!doc.Watch(previous, frame, true, false), name + " 停住");
                        var step = doc.Plan(frame, true);
                        Check(!step.Unmatched || doc.Lively, name + " 没有动画时一次认出");
                        if (!step.Unmatched) added = doc.Apply(step, true);
                        previous = frame;
                    }
                    Check(added == shift && doc.Progress.Status == LongShotStatus.AutoScrolling, name + $" 实际新增 {added}");
                    Check(Joined(doc.Compose(false, default), Frame(0, phase, idle, backdrop), (frame, shift)), name + " 接缝无重漏");
                }
    }

    // 手动连续滚动：每 33 毫秒一帧，新露出来的卡片没有停下来看过
    static void Continuous()
    {
        foreach (int speed in new[] { 6, 14, 45, 110 })
        {
            using var doc = Start(Frame(0, 0));
            var previous = Rest(doc, 0, 0, 10, Idle.Float, true, "连续");
            doc.Accept(previous, false);
            int clock = 670, offset = 0, written = 0;
            for (int k = 0; k < 12; k++)
            {
                offset += speed;
                clock += 33;
                var frame = Frame(offset, clock);
                Check(doc.Watch(previous, frame, true, false), $"连续每帧 {speed} 算滚动");
                written += doc.Apply(doc.Plan(frame, false), false);
                Check(written <= offset && !Stopped(doc), $"连续每帧 {speed} 不多写");
                previous = frame;
            }
            Check(speed * 12 < 60 || written > 0, $"连续每帧 {speed} 途中已写入");
            for (int k = 0; k < 14; k++)
            {
                var frame = Frame(offset, clock += 67);
                doc.Watch(previous, frame, false, false);
                var step = doc.Plan(frame, true);
                if (!step.Unmatched) written += doc.Apply(step, false);
                previous = frame;
                if (written == offset) break;
            }
            Check(written == offset && doc.Progress.Height == H + offset, $"连续每帧 {speed} 总长 {written}，应为 {offset}");
            // 名字那几行没有动画，逐行对编号：没有重复也没有漏掉
            var whole = doc.Compose(false, default);
            Check(Numbers(whole, offset), $"连续每帧 {speed} 编号连续");
        }
    }

    // 比较名字一行的墨色，卡片编号错一张都对不上
    static bool Numbers(ScreenshotImage whole, int offset)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(whole.Pixels.AsSpan());
        for (int row = 0; row < Rows; row++)
            for (int line = 150; line < 165; line++)
            {
                int y = Header + 20 + row * Pitch + line;
                if (y >= H + offset) return true;
                for (int x = 20; x < W; x++)
                    if ((x - 20) % Column is >= 20 and < 146 && (pixels[y * W + x] >> 8 & 255) < 128 != (Content(y, x, White, Idle.None, 0).G < 128)) return false;
            }
        return true;
    }

    // 正好滚过一排或几排卡片时画面几乎一样，只有编号不同：要么认对，要么不写
    static void Rowful()
    {
        Parallel.ForEach(from b in new[] { true, false } from n in new[] { 0, 90, 300 } select (b, n), new ParallelOptions { MaxDegreeOfParallelism = 3 }, c =>
        {
            var (backdrop, start) = c;
            foreach (int jump in new[] { 100, 230, Pitch, 290, 420, 2 * Pitch, 600, 700, 3 * Pitch, 850 })
                foreach (int sign in new[] { 1, -1 })
                {
                    int from = sign > 0 ? start : start + jump, to = sign > 0 ? start + jump : start;
                    string name = $"整排 {from}→{to}/{backdrop}";
                    using var doc = Start(Frame(from, 0, Idle.Float, backdrop));
                    var previous = Rest(doc, from, 0, 8, Idle.Float, backdrop, name);
                    doc.Accept(previous, false);
                    bool written = false;
                    for (int k = 0; k < 6 && !written; k++)
                    {
                        var frame = Frame(to, 1500 + k * 67, Idle.Float, backdrop);
                        doc.Watch(previous, frame, false, false);
                        var step = doc.Plan(frame, true);
                        // 超过三分之二屏的只用来提示过快，不会写入
                        Check(step.Direct is not { } match || Math.Abs(match.Shift) > H * 2 / 3 || !match.Horizontal && match.Shift == to - from, name + $" 认成 {step.Direct?.Shift}");
                        written = !step.Unmatched && doc.Apply(step, false) > 0;
                        previous = frame;
                    }
                    Check(written || doc.Progress.Height == H, name + " 认不出就不写");
                    Check(!written || doc.Progress.Height == H + jump, name + " 写入的长度");
                    if (jump <= 230) Check(written, name + " 应能接上");
                }
        });
    }

    // 从任何位置起滚 120 都要接得上。有些位置上，多滚一排（380）的重叠区里恰好露不出编号，
    // 单看重叠区分不出来，要靠本帧里上下两排编号不同来排除。
    static void Everywhere()
    {
        for (int from = 0; from <= Pitch; from += 10)
        {
            using var doc = Start(Frame(from, 0, Idle.None));
            Check(doc.Accept(Frame(from + 120, 0, Idle.None), true) == 120, $"从 {from} 起滚 120，状态 {doc.Progress.Status}");
        }
    }

    static void Backward()
    {
        using var doc = Start(Frame(200, 0));
        var previous = Rest(doc, 200, 0, 8, Idle.Float, true, "往回");
        doc.Accept(previous, false);
        int written = 0;
        ScreenshotImage Go(int offset, int from)
        {
            for (int k = 0; k < 8; k++)
            {
                var frame = Frame(offset, from + k * 67);
                doc.Watch(previous, frame, false, false);
                var step = doc.Plan(frame, true);
                if (!step.Unmatched) written += doc.Apply(step, false);
                previous = frame;
            }
            return previous;
        }
        Go(300, 700);
        Check(written == 100, "先往下 100");
        Go(180, 1500);
        Check(written == 100 && doc.Progress.Height == H + 100, "锁定方向后往回不写入");
        Go(340, 2300);
        Check(written == 140 && doc.Progress.Height == H + 140, "再往下只接新内容");
    }

    // 没有停下来看过动画时宁可不接；滚动途中画到一半的帧不进图
    static void Strange()
    {
        using (var doc = Start(Frame(0, 0)))
            Check(doc.Accept(Frame(100, 1900), false) is 0 or 100 && doc.Progress.Height is H or H + 100, "没看过动画时不乱接");
        using var torn = Start(Frame(0, 0));
        var previous = Rest(torn, 0, 0, 10, Idle.Float, true, "画到一半");
        torn.Accept(previous, false);
        for (int k = 1; k <= 6; k++)
        {
            var frame = Frame(k * 20, 670 + k * 33);
            if (k == 3) Frame(40, 736).Pixels.AsSpan(frame.Pixels.Length / 2).CopyTo(frame.Pixels.AsSpan(frame.Pixels.Length / 2));
            torn.Watch(previous, frame, true, false);
            torn.Apply(torn.Plan(frame, false), false);
            previous = frame;
        }
        for (int k = 0; k < 14 && torn.Progress.Height < H + 120; k++)
        {
            var frame = Frame(120, 900 + k * 67);
            torn.Watch(previous, frame, false, false);
            var step = torn.Plan(frame, true);
            if (!step.Unmatched) torn.Apply(step, false);
            previous = frame;
        }
        Check(torn.Progress.Height == H + 120 && Numbers(torn.Compose(false, default), 120), "画到一半的帧之后恢复，编号连续");
    }

    // 卡片完全相同（没有编号）、或两种卡片交替时有多个同样好的位移，不猜
    static void Repeated()
    {
        static ScreenshotImage Same(int offset)
        {
            var frame = Frame(offset % Pitch + Pitch, 0, Idle.None);
            var pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
            for (int y = Header; y < H; y++)
                for (int x = 0; x < W; x++)
                    if ((y + offset % Pitch + Pitch - Header - 20) % Pitch is >= 145 and < 170) pixels[y * W + x] = Backdrop(y, x, true).Pack();
            return frame;
        }
        // 两排一轮：隔一排编号不同，隔两排完全一样
        static ScreenshotImage Alternate(int offset)
        {
            var frame = Frame(offset % (2 * Pitch), 0, Idle.None);
            var pixels = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
            for (int y = Header; y < H; y++)
            {
                int m = y + offset % (2 * Pitch) - Header - 20;
                if (m < 0 || m % Pitch is < 145 or >= 170) continue;
                for (int x = 0; x < W - Bar; x++)
                    pixels[y * W + x] = m / Pitch % 2 == 0 && (x - 20) % Column is >= 20 and < 50 ? 0xff202020 : 0xffffffff;
            }
            return frame;
        }
        foreach (int shift in new[] { 60, 100, 200 })
            Check(ScreenshotLongShotMotion.Find(Same(0), Same(shift), null, null, null) == null, "完全相同的卡片不猜 " + shift);
        for (int from = 0; from < 2 * Pitch; from += 40)
            Check(ScreenshotLongShotMotion.Find(Alternate(from), Alternate(from + 120), null, null, null) is null or { Horizontal: false, Shift: 120 }, "两种卡片交替不认错 " + from);
    }
}
