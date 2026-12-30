using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Pane.Contracts;

namespace Pane.Services;

// issue 155：页面自己在动（循环动画），或半透明的卡片叠着固定背景时，逐像素相等的比对认不出位移。
// 这里容许小色差，但改用更严的采用条件：正确的位移不能有解释不了的强反差，其余候选位移都必须有。
// 动画区域只从停住的画面里学，不靠猜；相似卡片上的编号不同不在动画区域里，照样算反证。
internal static class ScreenshotLongShotMotion
{
    // Close 以内当作同一颜色：半透明卡片透出固定背景的差多在 3 级以内，极少到 16。超过 Strong 才算反证。
    const int Close = 12, Strong = 40;
    const int Tile = 8, Cell = 16;

    static int Distance(uint p, uint q)
    {
        if (p == q) return 0;
        int b = Math.Abs((int)(p & 255) - (int)(q & 255));
        int g = Math.Abs((int)(p >> 8 & 255) - (int)(q >> 8 & 255));
        int r = Math.Abs((int)(p >> 16 & 255) - (int)(q >> 16 & 255));
        return Math.Max(b, Math.Max(g, r));
    }

    static ReadOnlySpan<uint> Pixels(ScreenshotImage image) => MemoryMarshal.Cast<byte, uint>(image.Pixels);

    /// <summary>两帧的差别是否都落在已知的动画区域里：是就说明页面没有滚动。</summary>
    internal static bool OnlyAnimated(ScreenshotImage previous, ScreenshotImage current, byte[] mask)
    {
        var a = Pixels(previous);
        var b = Pixels(current);
        int w = current.Width;
        for (int i = 0; i < a.Length; i += w)
            for (int x = 0; x < w; x += 64)
            {
                int n = Math.Min(64, w - x);
                if (a.Slice(i + x, n).SequenceEqual(b.Slice(i + x, n))) continue;
                for (int c = i + x; c < i + x + n; c++)
                    if (mask[c] == 0 && Distance(a[c], b[c]) > Close) return false;
            }
        return true;
    }

    /// <summary>
    /// 看两帧之间的变化是不是局部动画：变化的格子之间夹着不少纹丝不动的文字和边框。整片滚动时这些都会动。
    /// 是就把变化的格子连同四周一圈记进 mask。scrolling 表示刚有滚动输入，这时能认出位移就一定算滚动。
    /// minor 表示只有一小块在变（转圈、小图标），没有滚动输入时也算动画。
    /// </summary>
    internal static bool Animated(ScreenshotImage previous, ScreenshotImage current, bool scrolling, bool minor, ref byte[]? mask)
    {
        var a = Pixels(previous);
        var b = Pixels(current);
        int w = current.Width, h = current.Height, across = (w + Tile - 1) / Tile, down = (h + Tile - 1) / Tile;
        var changed = new bool[across * down];
        var rows = new int[down];
        var cols = new int[across];
        for (int y = 0; y < h; y++)
            for (int t = 0; t < across; t++)
            {
                int at = y / Tile * across + t, x = t * Tile, n = Math.Min(Tile, w - x);
                if (changed[at] || a.Slice(y * w + x, n).SequenceEqual(b.Slice(y * w + x, n))) continue;
                changed[at] = true;
                rows[y / Tile]++;
                cols[t]++;
            }
        int left = Array.FindIndex(cols, n => n > 0), right = Array.FindLastIndex(cols, n => n > 0) + 1;
        int top = Array.FindIndex(rows, n => n > 0), bottom = Array.FindLastIndex(rows, n => n > 0) + 1;
        if (left < 0) return true;
        int moving = 0, still = 0;
        for (int ty = top; ty < bottom; ty++)
            for (int tx = left; tx < right; tx++)
                if (changed[ty * across + tx]) moving++;
                else if (Textured(b, w, tx * Tile, ty * Tile, Math.Min(w, (tx + 1) * Tile), Math.Min(h, (ty + 1) * Tile))) still++;
        if (still * 8 < moving && !(minor && !scrolling)) return false;
        if (ScreenshotLongShotMatch.Exact(previous, current, null, out _) is { } match)
        {
            // 几处小图同时平移几个像素也对得上一个位移，但旁边不动的文字对不上。
            if (scrolling) return false;
            var overlap = Overlap(match, w, h);
            var seen = Judge(a, b, w, overlap, match.Shift * (match.Horizontal ? 1 : w), null, null, int.MaxValue);
            if (seen.Fixed * 3 < seen.Support) return false;
        }
        mask ??= new byte[w * h];
        for (int ty = top; ty < bottom; ty++)
            for (int tx = left; tx < right; tx++)
            {
                if (!changed[ty * across + tx]) continue;
                int x0 = Math.Max(0, (tx - 1) * Tile), x1 = Math.Min(w, (tx + 2) * Tile);
                for (int y = Math.Max(0, (ty - 1) * Tile); y < Math.Min(h, (ty + 2) * Tile); y++)
                    mask.AsSpan(y * w + x0, x1 - x0).Fill(1);
            }
        return true;
    }

    // 横竖两个方向都有明显反差的格子，往哪边滚都会变样。只有一条竖线或横线的不算。
    static bool Textured(ReadOnlySpan<uint> p, int w, int x0, int y0, int x1, int y1)
    {
        bool horizontal = false, vertical = false;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                uint c = p[y * w + x];
                horizontal |= x > x0 && Distance(c, p[y * w + x - 1]) > Strong;
                vertical |= y > y0 && Distance(c, p[(y - 1) * w + x]) > Strong;
                if (horizontal && vertical) return true;
            }
        return false;
    }

    /// <summary>把上一帧的动画区域按位移搬到下一帧的位置，再并上另一份。都没有时为 null。</summary>
    internal static byte[]? Carry(byte[]? mask, LongShotMatch match, int w, int h, byte[]? other)
    {
        if (mask == null) return other == null ? null : (byte[])other.Clone();
        var result = other == null ? new byte[w * h] : (byte[])other.Clone();
        int dx = match.Horizontal ? match.Shift : 0, dy = match.Horizontal ? 0 : match.Shift;
        int x0 = Math.Max(0, -dx), x1 = Math.Min(w, w - dx);
        for (int y = Math.Max(0, -dy); y < Math.Min(h, h - dy); y++)
            Merge(result.AsSpan(y * w + x0, x1 - x0), mask.AsSpan((y + dy) * w + x0 + dx, x1 - x0));
        return result;
    }

    internal static byte[]? Union(byte[]? mask, byte[]? other)
    {
        if (mask == null || other == null) return mask ?? other;
        Merge(mask, other);
        return mask;
    }

    static void Merge(Span<byte> target, ReadOnlySpan<byte> source)
    {
        for (int i = 0; i < target.Length; i++) target[i] |= source[i];
    }

    readonly record struct Area(int X0, int Y0, int X1, int Y1);
    // Support：随位移平移的格子。Fixed：停在屏幕原位的内容。Against：既不随正文走、也没停在原位，无法解释。
    readonly record struct Verdict(int Support, int Fixed, int Against);

    // 当前帧里能在上一帧找到对应位置的部分
    static Area Overlap(LongShotMatch m, int w, int h)
    {
        int lo = Math.Max(m.Start, m.Start - m.Shift), hi = Math.Min(m.End, m.End - m.Shift);
        return m.Horizontal ? new(lo, m.AcrossStart, hi, m.AcrossEnd) : new(m.AcrossStart, lo, m.AcrossEnd, hi);
    }

    static Verdict Judge(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int w, Area area, int delta, byte[]? maskA, byte[]? maskB, int limit)
    {
        int support = 0, standing = 0, against = 0, moved = 0, parked = 0, wrong = 0;
        for (int ty = area.Y0; ty < area.Y1; ty += Tile)
            for (int tx = area.X0; tx < area.X1; tx += Tile)
            {
                int n = Math.Min(Tile, area.X1 - tx);
                moved = parked = wrong = 0;
                for (int y = ty; y < Math.Min(area.Y1, ty + Tile); y++)
                {
                    int i = y * w + tx, stop = i + n;
                    for (; i + 4 <= stop; i += 4)
                    {
                        // 四点一组。这里占了比对的大半时间，逐点算会拖慢连续滚动时的取样。
                        var now = Vector128.Create(b.Slice(i, 4));
                        var from = Vector128.Create(a.Slice(i + delta, 4));
                        var here = Vector128.Create(a.Slice(i, 4));
                        var travel = Gap(now, from);
                        var stay = Gap(now, here);
                        moved += Count(~Over(travel, Close) & Over(stay, Strong));
                        var far = Over(travel, Strong);
                        if (far == Vector128<uint>.Zero) continue;
                        if (maskA != null || maskB != null) { for (int k = i; k < i + 4; k++) Odd(a, b, k); continue; }
                        var rest = far & Over(stay, Close) & Over(Gap(from, Vector128.Create(b.Slice(i + delta, 4))), Close);
                        int all = Count(far), odd = Count(rest);
                        wrong += odd;
                        parked += all - odd;
                    }
                    for (; i < stop; i++)
                    {
                        if (Distance(b[i], a[i + delta]) <= Close) { if (Distance(b[i], a[i]) > Strong) moved++; }
                        else Odd(a, b, i);
                    }
                }
                if (wrong >= 3) { if (++against > limit) return new(support, standing, against); }
                else if (parked >= 3) standing++;
                else if (moved >= 3) support++;
            }
        return new(support, standing, against);

        // 强反差的点：任一侧停在原位算固定内容，否则是反证。动画区域里的不算。
        void Odd(ReadOnlySpan<uint> p, ReadOnlySpan<uint> q, int i)
        {
            int j = i + delta;
            if (Distance(q[i], p[j]) <= Strong || maskB != null && maskB[i] != 0 || maskA != null && maskA[j] != 0) return;
            if (Distance(p[i], q[i]) <= Close || Distance(p[j], q[j]) <= Close) parked++;
            else wrong++;
        }
    }

    static Vector128<byte> Gap(Vector128<uint> p, Vector128<uint> q)
    {
        var (x, y) = (p.AsByte(), q.AsByte());
        return Vector128.Max(x, y) - Vector128.Min(x, y);
    }
    // 任一通道相差超过 limit 的点
    static Vector128<uint> Over(Vector128<byte> gap, int limit) =>
        ~Vector128.Equals(Vector128.GreaterThan(gap, Vector128.Create((byte)limit)).AsUInt32(), Vector128<uint>.Zero);
    static int Count(Vector128<uint> points) => System.Numerics.BitOperations.PopCount(points.ExtractMostSignificantBits());

    /// <summary>逐像素认出的位移里有没有成片的反证（对到了另一排相似的卡片）。</summary>
    internal static bool Doubtful(ScreenshotImage previous, ScreenshotImage current, LongShotMatch match, byte[]? maskA, byte[]? maskB) =>
        Judge(Pixels(previous), Pixels(current), current.Width, Overlap(match, current.Width, current.Height),
            match.Shift * (match.Horizontal ? 1 : current.Width), maskA, maskB, 8).Against > 8;

    /// <summary>容差匹配。maskA、maskB 是两帧里已知的动画区域，其中的内容不参与判断。</summary>
    internal static LongShotMatch? Find(ScreenshotImage previous, ScreenshotImage current, LongShotMatch? locked, byte[]? maskA, byte[]? maskB)
    {
        LongShotMatch? result = null;
        foreach (bool horizontal in new[] { false, true })
        {
            if (locked is { } l && l.Horizontal != horizontal) continue;
            if (FindAlong(previous, current, horizontal, locked, maskA, maskB) is not { } match) continue;
            if (result != null) return null;
            result = match;
        }
        return result;
    }

    static LongShotMatch? FindAlong(ScreenshotImage previous, ScreenshotImage current, bool horizontal, LongShotMatch? locked, byte[]? maskA, byte[]? maskB)
    {
        var a = Pixels(previous);
        var b = Pixels(current);
        int w = current.Width, h = current.Height;
        int along = horizontal ? 1 : w, across = horizontal ? w : 1, length = horizontal ? w : h, breadth = horizontal ? h : w;
        int start = locked?.Start ?? 0, end = locked?.End ?? length;
        if (locked == null)
        {
            // 两端在两帧里原地不动的整段是顶栏、底栏（半透明的会随底下的正文略微变色，不会出现强反差）。先排除，免得它们拉低真正位移的得分。
            while (start < end && Parked(a, b, start)) start++;
            while (end > start && Parked(a, b, end - 1)) end--;
            if (end - start < 32) return null;
        }
        bool Parked(ReadOnlySpan<uint> p, ReadOnlySpan<uint> q, int m)
        {
            // 最外侧的滚动条每一行都会变，不看。
            int differ = 0, edge = Math.Min(48, breadth / 12);
            for (int c = edge; c < breadth - edge; c++)
                if (Distance(p[m * along + c * across], q[m * along + c * across]) > Strong && ++differ > 2) return false;
            return true;
        }
        // 每个小方格取沿滚动方向反差最大的一点，淡淡的底纹不取。停在原位的和动画区域里的不取。
        var points = new List<int>();
        for (int m0 = start; m0 < end; m0 += Cell)
            for (int c0 = 0; c0 < breadth; c0 += Cell)
            {
                int best = Strong, point = -1;
                for (int m = Math.Max(m0, start + 1); m < Math.Min(end, m0 + Cell); m++)
                    for (int c = c0; c < Math.Min(breadth, c0 + Cell); c += 2)
                    {
                        int i = m * along + c * across, gradient = Distance(b[i], b[i - along]);
                        if (gradient <= best || maskB != null && maskB[i] != 0 || Distance(a[i], b[i]) <= Close) continue;
                        best = gradient;
                        point = i;
                    }
                if (point >= 0) points.Add(point);
            }
        if (points.Count < 12) return null;
        var spots = CollectionsMarshal.AsSpan(points);
        int coarse = Math.Max(1, spots.Length / 256);
        var candidates = new List<(double Score, int Shift)>();
        for (int d = start - end + 8; d <= end - start - 8; d++)
        {
            if (d == 0 || Score(a, b, spots, coarse, d, along, start, end, w, horizontal, maskA) < 0.5) continue;
            double score = Score(a, b, spots, 1, d, along, start, end, w, horizontal, maskA);
            if (score >= 0.6) candidates.Add((score, d));
        }
        if (candidates.Count == 0) return null;
        // 只能有一个位移找不出反证，否则画面是重复的，不猜。重叠不到三分之一的证据太少，不采用。
        candidates.RemoveAll(c => (end - start - Math.Abs(c.Shift)) * 3 < end - start);
        candidates.Sort((x, y) => y.Score.CompareTo(x.Score));
        int[] votes = new int[breadth], errors = new int[breadth];
        var open = new List<LongShotMatch>();
        double limit = 0;
        foreach (var (score, d) in candidates)
        {
            if (score < candidates[0].Score - 0.2) break;
            if (Verify(a, b, d) is not { } found) continue;
            if (open.Count == 0) limit = score;
            open.Add(found);
            // 并列的太多，是密集的条纹、网格，不用再逐个对照。
            if (open.Count > 4) return null;
        }
        // 得分最高的那个位移有反证（多半是还没看清的动画），这时不能退而求其次。
        if (open.Count == 0 || limit < candidates[0].Score - 0.05) return null;
        if (open.Count == 1) return open[0];
        // 几个位移都找不出反证：能被别的位移排除的去掉，只剩一个才采用，否则画面是重复的，不猜。
        LongShotMatch? only = null;
        foreach (var match in open)
        {
            bool refuted = false;
            foreach (var other in open) refuted |= other.Shift != match.Shift && Refutes(a, b, other, match.Shift);
            if (refuted) continue;
            if (only != null) return null;
            only = match;
        }
        return only;

        // known 处处吻合，而真实位移其实是 shift，除非正文每隔两者之差就重复一次。
        // known 的重叠区里有内容和上下相隔这么远的地方不同（卡片上的编号），说明这里并不重复，shift 不成立。
        bool Refutes(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, LongShotMatch known, int shift)
        {
            int period = Math.Abs(shift - known.Shift);
            if (Unlike(a, b, known, period, 0)) return true;
            // 差了几排时，相隔整段的两处可能都看不见，改看相邻的一排：模板相同、只有几处不同，就是逐项编号的列表。
            for (int rows = 2; rows <= 4; rows++)
                if (period % rows == 0 && Unlike(a, b, known, period / rows, period)) return true;
            return false;
        }

        // 本帧里相隔 gap 的两处是否不同。whole 不为 0 时只认“大体相同、少数不同”，而且不同之处隔 whole 不能又看得见。
        bool Unlike(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, LongShotMatch known, int gap, int whole)
        {
            int inset = Math.Min(16, (known.AcrossEnd - known.AcrossStart) / 12), tiles = 0, same = 0;
            int lo = Math.Max(start, start - known.Shift), hi = Math.Min(end, end - known.Shift);
            foreach (int step in new[] { -gap, gap })
            {
                int from = Math.Max(lo, start - step), to = Math.Min(hi, end - step), delta = step * along;
                for (int m0 = from; m0 < to; m0 += Tile)
                    for (int c0 = known.AcrossStart + inset; c0 < known.AcrossEnd - inset; c0 += Tile)
                    {
                        int differ = 0, content = 0;
                        for (int m = m0; m < Math.Min(to, m0 + Tile); m++)
                            for (int c = c0; c < Math.Min(known.AcrossEnd - inset, c0 + Tile); c++)
                            {
                                int i = m * along + c * across, j = i + delta;
                                if (Distance(a[i], b[i]) <= Close || Distance(a[j], b[j]) <= Close) continue;
                                if (maskB != null && (maskB[i] != 0 || maskB[j] != 0)) continue;
                                content++;
                                if (Distance(b[i], b[j]) > Strong) differ++;
                            }
                        if (differ < 3) { if (content >= 3) same++; continue; }
                        tiles++;
                        if (whole == 0) { if (tiles >= 4) return true; }
                        // 隔整段的地方看得见，上面已经比过是相同的：内容确实在重复（两种卡片交替）。
                        else if (m0 - whole >= start || m0 + Tile + whole <= end) return false;
                    }
            }
            return whole != 0 && tiles >= 4 && same >= tiles * 4;
        }

        LongShotMatch? Verify(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int shift)
        {
            int delta = shift * along, lo = Math.Max(start, start - shift), hi = Math.Min(end, end - shift);
            // 随正文平移的列。侧栏、滚动条不算。
            int first = breadth, last = -1, stride = Math.Max(1, (hi - lo) / 128);
            Array.Clear(votes);
            Array.Clear(errors);
            // 竖着滚时先横着走完一行，连续读内存，比逐列快得多。
            for (int m = lo; m < hi; m += stride)
                for (int c = 0; c < breadth; c++)
                {
                    int i = m * along + c * across, j = i + delta;
                    if (maskB != null && maskB[i] != 0 || maskA != null && maskA[j] != 0) continue;
                    int distance = Distance(b[i], a[j]);
                    if (distance > Strong) errors[c]++;
                    else if (distance <= Close && Distance(a[i], b[i]) > Strong) votes[c]++;
                }
            for (int c = 0; c < breadth; c++)
                if (votes[c] >= 1 && votes[c] >= errors[c] * 3) { first = Math.Min(first, c); last = c; }
            if (last < first) return null;
            int inset = Math.Min(16, (last + 1 - first) / 12);
            // 反证在整个重叠区里找，不先裁掉可疑的行：编号不同的卡片往往就只差那几行。
            var core = new LongShotMatch(horizontal, shift, start, end, first + inset, last + 1 - inset);
            var verdict = Judge(a, b, w, Overlap(core, w, h), delta, maskA, maskB, 0);
            if (verdict.Against > 0 || verdict.Support < 8 || verdict.Fixed * 3 > verdict.Support) return null;
            int top = start, bottom = end;
            if (locked == null)
            {
                // 浮在正文上的按钮、输入框（停在原位，和移过来的正文不同）留给末帧，接缝离它一小段。
                int middle = (lo + hi) / 2;
                if (shift > 0)
                {
                    for (int m = middle; m < hi && bottom == end; m++)
                        if (Floating(a, b, m)) bottom = Math.Max(m + shift - 16, middle + shift);
                }
                else
                    for (int m = middle; m >= lo && top == start; m--)
                        if (Floating(a, b, m)) top = Math.Min(m + shift + 17, middle + shift);
                if (Math.Abs(shift) >= bottom - top) return null;
            }
            return new LongShotMatch(horizontal, shift, top, bottom, Faint(b, first, -1), Faint(b, last, 1) + 1);

            // b 的第 m 行对应 a 的第 m + shift 行，后者那一侧的内容停在原位。
            bool Floating(ReadOnlySpan<uint> p, ReadOnlySpan<uint> q, int m)
            {
                int run = 0;
                for (int c = first + inset; c <= last - inset; c++)
                {
                    int i = m * along + c * across, j = i + delta;
                    bool floating = q[i] != p[j] && Distance(q[i], p[j]) > Strong && Distance(p[j], q[j]) <= Close &&
                        (maskB == null || maskB[i] == 0) && (maskA == null || maskA[j] == 0);
                    run = floating ? run + 1 : 0;
                    if (run >= 4) return true;
                }
                return false;
            }

            // 正文两侧只有淡淡的固定背景（点阵、光晕）时一并带上，免得接出来的部分边上少了底纹。
            int Faint(ReadOnlySpan<uint> pixels, int from, int step)
            {
                int edge = from;
                for (int c = from + step; c >= 0 && c < breadth; c += step)
                {
                    uint reference = pixels[top * along + c * across];
                    bool varies = false;
                    for (int m = top; m < bottom; m++)
                    {
                        int distance = Distance(pixels[m * along + c * across], reference);
                        if (distance > Strong) return edge;
                        varies |= distance > 0;
                    }
                    if (varies) edge = c;
                }
                return edge;
            }
        }
    }

    static double Score(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, ReadOnlySpan<int> points, int step, int shift, int along,
        int start, int end, int w, bool horizontal, byte[]? maskA)
    {
        int good = 0, all = 0, delta = shift * along;
        for (int k = 0; k < points.Length; k += step)
        {
            int i = points[k], m = (horizontal ? i % w : i / w) + shift;
            if (m < start || m >= end || maskA != null && maskA[i + delta] != 0) continue;
            all++;
            if (Distance(b[i], a[i + delta]) <= Strong / 2) good++;
        }
        return all * step < 12 ? 0 : (double)good / all;
    }
}
