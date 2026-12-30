using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services;

// 所有区间都是半开区间。轴坐标沿滚动方向增长，横截坐标沿另一维增长。
internal readonly record struct LongShotMatch(bool Horizontal, int Shift, int Start, int End, int AcrossStart, int AcrossEnd);

internal static class ScreenshotLongShotMatch
{
    // 最好的解至少领先次好的解这么多才采用。
    const double Lead = 0.025;

    struct Ranking
    {
        internal LongShotMatch? Match;
        internal double Best, RunnerUp;

        internal void Add(LongShotMatch match, double score)
        {
            if (score <= Best) { RunnerUp = Math.Max(RunnerUp, score); return; }
            RunnerUp = Best;
            Best = score;
            Match = match;
        }

        internal readonly Ranking Merge(Ranking other)
        {
            var (first, second) = Best >= other.Best ? (this, other) : (other, this);
            first.RunnerUp = Math.Max(first.RunnerUp, second.Best);
            return first;
        }
    }

    /// <summary>
    /// 先逐像素比对，认不出再容许小色差（见 <see cref="ScreenshotLongShotMotion"/>）。maskA、maskB 是两帧里已知的动画区域。
    /// </summary>
    internal static LongShotMatch? Find(ScreenshotImage previous, ScreenshotImage current, LongShotMatch? locked, out bool quiet,
        byte[]? maskA = null, byte[]? maskB = null)
    {
        var exact = Exact(previous, current, locked, out quiet);
        if (exact is { } match && !ScreenshotLongShotMotion.Doubtful(previous, current, match, maskA, maskB)) return exact;
        if (exact == null && quiet) return null;
        return ScreenshotLongShotMotion.Find(previous, current, locked, maskA, maskB) ?? exact;
    }

    internal static LongShotMatch? Exact(ScreenshotImage previous, ScreenshotImage current, LongShotMatch? locked, out bool quiet)
    {
        var a = MemoryMarshal.Cast<byte, uint>(previous.Pixels);
        var b = MemoryMarshal.Cast<byte, uint>(current.Pixels);
        int w = current.Width, h = current.Height;
        var rows = new int[h];
        var cols = new int[w];
        // 对每一行和每一列都取样，保留像素级边界。两组扫描分别连续读行。
        int sx = Math.Max(1, w / 128), sy = Math.Max(1, h / 128);
        for (int y = 0; y < h; y++)
        {
            int offset = y * w;
            for (int x = 0; x < w; x += sx)
                if (a[offset + x] != b[offset + x]) rows[y]++;
            if (y % sy == 0)
                for (int x = 0; x < w; x++)
                    if (a[offset + x] != b[offset + x]) cols[x]++;
        }
        quiet = rows.Sum() * (long)sx <= (long)w * h / 50 && cols.Sum() * (long)sy <= (long)w * h / 50;
        if (rows.Max() == 0 || cols.Max() == 0) return null;
        // 重叠不到活动区三分之一的解单独计分，窄条里碰巧重复的标题不与大面积重叠的解直接比高低。
        Ranking wide = default, narrow = default;
        for (int axis = 0; axis < 2; axis++)
        {
            bool horizontal = axis == 1;
            if (locked is { } l && horizontal != l.Horizontal) continue;
            var main = horizontal ? cols : rows;
            var cross = horizontal ? rows : cols;
            var (start, end) = Bounds(main);
            var (left, right) = Bounds(cross);
            if (locked is { } prior) { start = prior.Start; end = prior.End; }
            if (end - start < 5 || left >= right) continue;
            int mainStride = horizontal ? 1 : w, crossStride = horizontal ? w : 1;
            int[] lanes = Lanes(cross, left, right, 16);
            int[] verification = Lanes(cross, left, right, 48);
            int overlap = Math.Clamp((end - start) / 8, 4, 32);
            for (int d = start - end + 4; d <= end - start - 4; d++)
            {
                if (d == 0) continue;
                int low = Math.Max(start, start - d), high = Math.Min(end, end - d);
                bool shortOverlap = high - low < overlap;
                if (shortOverlap && Math.Abs(d) <= main.Length * 2 / 3) continue;
                if (Agreement(a, b, low, high, d, mainStride, crossStride, lanes, 9) == 0) continue;
                double score = Agreement(a, b, low, high, d, mainStride, crossStride, verification, 64);
                // 极短的重叠只用于提示过快，优先级始终低于可拼接的证据。
                if (shortOverlap) score *= 0.7;
                var found = new LongShotMatch(horizontal, d, start, end, left, right);
                if ((high - low) * 3 < end - start) narrow.Add(found, score);
                else wide.Add(found, score);
            }
        }
        // 两类得分接近时，大面积重叠的解逐像素都吻合才采用。模板相同的卡片只差几个字，真正的大跳仍会在这里被认出来。
        var ranking = wide.Merge(narrow);
        if (ranking.Best - ranking.RunnerUp < Lead && wide.Best >= narrow.Best && wide.Best - wide.RunnerUp >= Lead &&
            Flawless(a, b, w, wide.Match!.Value)) ranking = wide;
        // 正文可能有相似的重复图标。保留票数比例明显领先的位移，周期纹理的并列解不写入。
        if (ranking.Match is not { } match || ranking.Best - ranking.RunnerUp < Lead) return null;
        int along = match.Horizontal ? 1 : w, across = match.Horizontal ? w : 1;
        int length = match.Horizontal ? w : h, breadth = match.Horizontal ? h : w;
        int lo = Math.Max(match.Start, match.Start - match.Shift);
        int hi = Math.Min(match.End, match.End - match.Shift);
        int first = breadth, last = -1;
        // 边栏、轨道、闪烁光标可能参与差分。只有确实随正文平移的列才扩展横截范围。
        for (int c = 0; c < breadth; c++)
        {
            int votes = 0, errors = 0, step = Math.Max(1, (hi - lo) / 128);
            int run = 0;
            uint firstColor = 0;
            bool texturedRun = false, varies = false;
            for (int m = lo; m < hi; m += step)
            {
                int i = m * along + c * across, j = i + match.Shift * along;
                if (b[i] != a[j]) { errors++; run = 0; varies = false; }
                else if (b[i] != a[i] || a[j] != b[j])
                {
                    votes++;
                    if (run++ == 0) firstColor = b[i];
                    else varies |= b[i] != firstColor;
                    texturedRun |= run >= 3 && varies;
                }
            }
            if (texturedRun || votes >= 1 && votes >= errors * 3) { first = Math.Min(first, c); last = c; }
        }
        if (last < first) return null;
        int top = match.Start, bottom = match.End;
        if (locked == null)
        {
            // 以已验证的正文横截重新测量边缘，去掉落在固定栏中的独立动点。
            top = length;
            bottom = 0;
            var lanes = Lanes(match.Horizontal ? rows : cols, first, last + 1, 48);
            for (int m = 0; m < length; m++)
            {
                int j = m + match.Shift;
                if (j < 0 || j >= length) continue;
                int good = 0, bad = 0;
                foreach (int c in lanes)
                {
                    int i = m * along + c * across, k = j * along + c * across;
                    if (b[i] != a[k]) bad++;
                    else if (b[i] != a[i] || a[k] != b[k]) good++;
                }
                if (good == 0 || good < bad * 3) continue;
                top = Math.Min(top, Math.Min(m, j));
                bottom = Math.Max(bottom, Math.Max(m, j) + 1);
            }
            if (bottom <= top) return null;
            if (quiet && (long)(bottom - top) * (last - first + 1) <= (long)w * h / 50) return null;
            // 正文的首尾恰好是空行时也保留；相邻固定栏与移位后的正文不同即止。
            while (top > 0 && EdgeAgrees(a, b, top - 1, Math.Abs(match.Shift), along, across, lanes, match.Shift > 0)) top--;
            while (bottom < length && EdgeAgrees(a, b, bottom, -Math.Abs(match.Shift), along, across, lanes, match.Shift < 0)) bottom++;
            if (!match.Horizontal && match.Shift > 0)
                bottom = FooterSeam(a, b, w, h, first, last + 1, top, bottom, match.Shift);
            // 接缝上方只剩两三行重叠，多半是错开一排的相似卡片。超过三分之二屏的只用来提示过快，照旧返回。
            int moved = Math.Abs(match.Shift);
            if (moved <= length * 2 / 3 && bottom - top - moved < 4) return null;
        }
        return match with { Start = top, End = bottom, AcrossStart = first, AcrossEnd = last + 1 };
    }

    // 重叠区内每个活动过的像素都随位移平移。选区最外侧的滚动条按自己的比例移动，不计入。
    static bool Flawless(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int width, LongShotMatch match)
    {
        int along = match.Horizontal ? 1 : width, across = match.Horizontal ? width : 1;
        int size = match.AcrossEnd - match.AcrossStart, inset = Math.Min(32, size / 12);
        int lo = Math.Max(match.Start, match.Start - match.Shift), hi = Math.Min(match.End, match.End - match.Shift);
        for (int c = 0; c < size; c++)
        {
            bool edge = c < inset || c >= size - inset;
            int votes = 0, errors = 0;
            for (int m = lo; m < hi; m++)
            {
                int i = m * along + (c + match.AcrossStart) * across, j = i + match.Shift * along;
                if (a[i] == b[i] && a[j] == b[j]) continue;
                if (b[i] == a[j]) votes++;
                else if (!edge) return false;
                else errors++;
            }
            if (errors > 0 && votes >= errors * 3) return false;
        }
        return true;
    }

    // 整行多数像素随正文平移，并不能证明该行可以写入：胶囊两侧乃至控件间隙也会露出正文。
    // 在重叠区把上一帧下沿与本帧较高处对齐。若一段像素留在屏幕原位，却与移位后的正文
    // 不同，就将这片遮挡连同下方的间隙交给末帧。接缝留在其上方已验证的重叠区内。
    static int FooterSeam(ReadOnlySpan<uint> previous, ReadOnlySpan<uint> current, int width, int height,
        int left, int right, int top, int bottom, int shift)
    {
        int overlapStart = top + shift;
        // 两帧正文在输入框上方同时留白时，移位比对也可能一路通过输入框里的纯色行。
        // 这些行交给末帧即可，只有确实活动过的行才用作追加条带的下界。
        while (bottom > overlapStart)
        {
            int offset = (bottom - 1) * width + left;
            if (!previous.Slice(offset, right - left).SequenceEqual(current.Slice(offset, right - left))) break;
            bottom--;
        }
        int searchStart = overlapStart;
        // 没有测出整段底栏时，忽略选区最外侧的窄滚动条（含静止的上下箭头）。
        if (bottom == height)
        {
            int inset = Math.Min(16, (right - left) / 12);
            left += inset;
            right -= inset;
            searchStart = Math.Max(searchStart, top + (bottom - top) / 2);
        }
        for (int y = searchStart; y < bottom; y++)
        {
            var oldRow = previous.Slice(y * width + left, right - left);
            var movedRow = current.Slice((y - shift) * width + left, right - left);
            if (oldRow.SequenceEqual(movedRow)) continue;
            var sameRow = current.Slice(y * width + left, right - left);
            int run = 0;
            for (int x = 0; x < oldRow.Length; x++)
            {
                if (oldRow[x] == sameRow[x] && oldRow[x] != movedRow[x])
                {
                    if (++run >= 4)
                        return y - Math.Min(16, (y - overlapStart) / 2);
                }
                else run = 0;
            }
        }
        return bottom;
    }

    static (int Start, int End) Bounds(int[] counts)
    {
        int minimum = Math.Max(1, counts.Max() / 20);
        return (Array.FindIndex(counts, n => n >= minimum), Array.FindLastIndex(counts, n => n >= minimum) + 1);
    }

    // 在各小区间选择差分最多的一条线，稀疏文字旁的大片空白不会投出虚假的赞成票。
    static int[] Lanes(int[] counts, int start, int end, int maximum)
    {
        int n = Math.Min(end - start, maximum);
        var lanes = new int[n];
        for (int k = 0; k < n; k++)
        {
            int best = start + k * (end - start) / n;
            int stop = start + (k + 1) * (end - start) / n;
            for (int i = best + 1; i < stop; i++)
                if (counts[i] > counts[best]) best = i;
            lanes[k] = best;
        }
        return lanes;
    }

    static double Agreement(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int lo, int hi, int shift,
        int along, int across, int[] lanes, int samples)
    {
        int good = 0, bad = 0, lines = 0;
        int step = Math.Max(1, (hi - lo) / samples);
        for (int m = lo; m < hi; m += step)
        {
            int prior = good;
            foreach (int c in lanes)
            {
                int i = m * along + c * across, j = i + shift * along;
                if (b[i] == a[j])
                {
                    if (a[i] != b[i] || a[j] != b[j]) good++;
                }
                // 两个屏幕位置本身都静止时，它们之间颜色不同也不能证明位移错误。
                else if (a[i] != b[i] || a[j] != b[j]) bad++;
            }
            if (good != prior) lines++;
            int remaining = (hi - 1 - m) / step;
            if (good + remaining * lanes.Length < bad * 4) return 0;
        }
        return lines >= 2 && good >= 3 && good >= bad * 4 ? (double)good / (good + bad) : 0;
    }

    static bool EdgeAgrees(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b, int m, int d, int along,
        int across, int[] lanes, bool forward)
    {
        int outliers = 0;
        foreach (int c in lanes)
        {
            int i = m * along + c * across, j = i + d * along;
            if ((forward ? b[i] : a[i]) == (forward ? a[j] : b[j])) continue;
            if (a[i] == b[i] || ++outliers * 10 > lanes.Length) return false;
        }
        return true;
    }
}
