using System.Runtime.InteropServices;
using Pane.Contracts;

namespace Pane.Services;

// 滚动中暂存的一帧，Match 是它相对已确认末帧的位移，Mask 是这一帧里已知的动画区域。
internal sealed record LongShotCandidate(ScreenshotImage Frame, LongShotMatch Match, byte[]? Mask = null);
// 一帧的比对结果：Direct 相对已确认的末帧，Next 相对印证到的候选帧 Via。
internal sealed record LongShotStep(ScreenshotImage Frame, bool Settled, bool Same, bool Quiet, LongShotMatch? Direct,
    LongShotCandidate? Via = null, LongShotMatch Next = default, byte[]? Mask = null)
{
    // 画面确实变了却对不上任何位移。
    internal bool Unmatched => !Same && !Quiet && Direct == null && Via == null;
}

internal sealed class ScreenshotLongShotDocument : IDisposable
{
    // 慢滚途中每次至少写入这么多像素，不必每帧都写。停稳后的末帧不受此限。
    const int MinimumStrip = 16;
    readonly record struct Strip(int Address, int Offset, int Size, int Width);
    readonly record struct Region(int X, int Y, int W, int H);
    readonly ScreenshotLongShotStore store = new();
    readonly List<Strip> strips = [];
    readonly int previewWidth, previewHeight, stripWidth, stripHeight;
    ScreenshotImage last;
    LongShotMatch? locked;
    // 还没写入的候选帧，由远到近。留两帧，画到一半的一帧不会顶掉前面完好的那帧。
    readonly List<LongShotCandidate> ahead = [];
    // 上次写入后已暂存过几帧。
    int waited;
    int extension, seedAddress;
    uint[]? leftSidebar, rightSidebar;
    // 页面自己在动的区域（循环动画），逐像素标记，没有动画时一直为 null。mask 对应已确认的末帧，resting 对应当前停住的画面。
    byte[]? mask, resting;

    internal ScreenshotImage Tail => last;
    internal bool Holds(byte[] pixels) => ReferenceEquals(last.Pixels, pixels) || ahead.Exists(c => ReferenceEquals(c.Frame.Pixels, pixels));
    internal string? BackingFile => store.BackingFile;
    public LongShotProgress Progress { get; private set; }

    internal ScreenshotLongShotDocument(ScreenshotImage first, int pw, int ph) : this(first, pw, ph, ph, pw) { }
    internal ScreenshotLongShotDocument(ScreenshotImage first, int pw, int ph, int sw, int sh)
    {
        last = first;
        previewWidth = Math.Max(1, pw);
        previewHeight = Math.Max(1, ph);
        stripWidth = Math.Max(1, sw);
        stripHeight = Math.Max(1, sh);
        Progress = new(LongShotStatus.Ready, first.Width, first.Height, null, [], 0);
        Refresh(0, (long)first.Width * first.Height == LongShotLimits.MaxPixels ? LongShotStatus.Limit : LongShotStatus.Ready);
    }

    bool Horizontal => locked?.Horizontal == true;
    bool Reverse => locked?.Shift < 0;
    int Axis => Horizontal ? last.Width : last.Height;
    int Breadth => Horizontal ? last.Height : last.Width;
    int Width => last.Width + (Horizontal ? extension : 0);
    int Height => last.Height + (Horizontal ? 0 : extension);
    internal void Status(LongShotStatus status) => Progress = Progress with { Status = status, Appended = 0 };

    internal int Accept(ScreenshotImage frame, bool automatic) => Apply(Plan(frame, true), automatic);

    /// <summary>页面上有循环动画。这时一次对不上可能只是动画还没看全，值得再等几帧。</summary>
    internal bool Lively => mask != null || resting != null;

    /// <summary>看相邻两帧，返回页面是否在滚动。只有局部动画在变时算停住，顺便记下动画区域。</summary>
    internal bool Watch(ScreenshotImage previous, ScreenshotImage current, bool scrolling, bool minor)
    {
        if (resting != null && ScreenshotLongShotMotion.OnlyAnimated(previous, current, resting)) return false;
        var before = resting;
        if (ScreenshotLongShotMotion.Animated(previous, current, scrolling, minor, ref resting)) return false;
        // 刚要离开末帧所在的位置，把停在这里时看到的动画交给末帧。
        if (before != null && ScreenshotLongShotMotion.OnlyAnimated(last, previous, before)) mask = ScreenshotLongShotMotion.Union(mask, before);
        resting = null;
        return !minor;
    }

    /// <summary>
    /// 比对一帧。只读取已确认的帧和候选帧，可在后台线程执行，写入由 <see cref="Apply"/> 完成。
    /// 滚动中的帧（settled 为 false）先作候选，得到后一帧印证才写入：画到一半的内容对不上后一帧，不会进图。
    /// </summary>
    internal LongShotStep Plan(ScreenshotImage frame, bool settled)
    {
        if (frame.Width != last.Width || frame.Height != last.Height) throw new ArgumentException(nameof(frame));
        if (Progress.Status == LongShotStatus.Limit || frame.Pixels.AsSpan().SequenceEqual(last.Pixels))
            return new(frame, settled, true, false, null);
        // 变化都在动画区域里：页面没有滚动。
        if (Lively && ScreenshotLongShotMotion.OnlyAnimated(last, frame, Known()))
            return new(frame, settled, true, false, null, Mask: resting);
        // 候选已离开锚点三分之一屏时先接候选，重叠更多，也省去和锚点的一次比对。
        // 慢滚时等够几帧且离开一小段也先接，边滚边长。快滚在这之前就到三分之一屏，写入次数不变。
        int far = settled ? 0 : ahead.FindIndex(c => Math.Abs(c.Match.Shift) < Enough(c.Match)) is >= 0 and var n ? n : ahead.Count;
        if (Follow(frame, settled, 0, far) is { } near) return near;
        var direct = ScreenshotLongShotMatch.Find(last, frame, locked, out bool quiet, mask, resting);
        if (direct is not { } d || !Fits(d, locked))
            if (Follow(frame, settled, far, ahead.Count) is { } next) return next;
        return new(frame, settled, false, quiet, direct, Mask: Carry(mask, direct));
    }

    byte[] Known()
    {
        if (mask == null || resting == null) return mask ?? resting!;
        return ScreenshotLongShotMotion.Union((byte[])mask.Clone(), resting)!;
    }

    byte[]? Carry(byte[]? from, LongShotMatch? match) => match is { } m && (from ?? resting) != null
        ? ScreenshotLongShotMotion.Carry(from, m, last.Width, last.Height, resting) : null;

    int Enough(LongShotMatch m) => waited < 3 ? Length(m) / 3 : Math.Min(MinimumStrip, Length(m) / 3);

    LongShotStep? Follow(ScreenshotImage frame, bool settled, int from, int to)
    {
        for (int i = from; i < to; i++)
            if (ScreenshotLongShotMatch.Find(ahead[i].Frame, frame, ahead[i].Match, out _, ahead[i].Mask, resting) is { } match && Fits(match, ahead[i].Match))
                return new(frame, settled, false, false, null, ahead[i], match, Carry(ahead[i].Mask, match));
        return null;
    }

    // 同一位置只留最新的一帧，超出两帧时丢掉离锚点最近的。
    void Hold(LongShotCandidate candidate)
    {
        waited++;
        int distance = Math.Abs(candidate.Match.Shift);
        ahead.RemoveAll(c => c.Match.Shift == candidate.Match.Shift && c.Match.Horizontal == candidate.Match.Horizontal);
        int at = ahead.FindIndex(c => Math.Abs(c.Match.Shift) < distance);
        ahead.Insert(at < 0 ? ahead.Count : at, candidate);
        if (ahead.Count > 2) ahead.RemoveAt(2);
    }

    void Release() { ahead.Clear(); waited = 0; }

    int Length(LongShotMatch m) => m.Horizontal ? last.Width : last.Height;

    bool Fits(LongShotMatch match, LongShotMatch? prior)
    {
        int distance = Math.Abs(match.Shift);
        return distance >= 2 && distance <= Length(match) * 2 / 3 && distance < match.End - match.Start &&
            (prior is not { } p || Math.Sign(match.Shift) == Math.Sign(p.Shift));
    }

    internal int Apply(LongShotStep step, bool automatic)
    {
        if (Progress.Status == LongShotStatus.Limit) return 0;
        var normal = automatic ? LongShotStatus.AutoScrolling : LongShotStatus.Stitching;
        int added = 0;
        if (step.Via is { } via)
        {
            added = Append(via.Frame, via.Match, via.Mask);
            Release();
            if (step.Settled) added += Append(step.Frame, step.Next, step.Mask);
            else Hold(new(step.Frame, step.Next, step.Mask));
        }
        else if (!step.Settled)
        {
            // 单帧拼不上就跳过，状态留到画面停稳后再判断。
            if (step.Direct is { } candidate && Fits(candidate, locked)) Hold(new(step.Frame, candidate, step.Mask));
            return 0;
        }
        else if (step.Same)
        {
            mask = ScreenshotLongShotMotion.Union(mask, step.Mask);
            if (Progress.Status is LongShotStatus.TooFast or LongShotStatus.Mismatch) Status(normal);
            return NoChange();
        }
        else if (step.Direct is not { } match)
        {
            if (!step.Quiet) Status(LongShotStatus.Mismatch);
            return NoChange();
        }
        else if (locked is { } prior && Math.Sign(match.Shift) != Math.Sign(prior.Shift)) { Status(normal); return 0; }
        else if (Math.Abs(match.Shift) < 2) return NoChange();
        else if (!Fits(match, locked)) { Status(LongShotStatus.TooFast); return 0; }
        else { added = Append(step.Frame, match, step.Mask); Release(); }
        if (added == 0) { Status(LongShotStatus.Limit); return 0; }
        Refresh(added, Axis + extension == Maximum(Breadth) ? LongShotStatus.Limit : normal);
        if (Progress.Status == LongShotStatus.Limit) ahead.Clear();
        return added;
    }

    static int Maximum(int breadth) => (int)Math.Min(LongShotLimits.MaxExtent, LongShotLimits.MaxPixels / breadth);

    // 写入一帧新露出的条带，返回写入的长度，已到上限时为 0。预览由调用方统一刷新。
    int Append(ScreenshotImage frame, LongShotMatch match, byte[]? animated)
    {
        int distance = Math.Abs(match.Shift);
        int axis = match.Horizontal ? frame.Width : frame.Height, breadth = match.Horizontal ? frame.Height : frame.Width;
        int take = Math.Min(distance, Maximum(breadth) - axis - extension);
        if (take <= 0) return 0;

        bool reverse = match.Shift < 0;
        int start = reverse ? match.Start + distance - take : match.End - distance;
        int x = match.Horizontal ? start : 0, y = match.Horizontal ? 0 : start;
        int w = match.Horizontal ? take : frame.Width, h = match.Horizontal ? frame.Height : take;
        if (locked == null)
        {
            seedAddress = store.Length;
            store.Append(last.Pixels);
            leftSidebar = SidebarBackground(last, match, 0, match.AcrossStart);
            rightSidebar = SidebarBackground(last, match, match.AcrossEnd, breadth);
        }
        var strip = new Strip(store.Length, extension, take, w);
        if (w == frame.Width) store.Append(frame.Pixels.AsSpan(y * w * 4, h * w * 4));
        else for (int row = y; row < y + h; row++) store.Append(frame.Pixels.AsSpan((row * frame.Width + x) * 4, w * 4));
        // 完整写入才发布条带索引。采集失败后输出仍只读取之前确认的片段。
        strips.Add(strip);
        extension += take;
        locked = locked is { } old ? old with { AcrossStart = Math.Min(old.AcrossStart, match.AcrossStart),
            AcrossEnd = Math.Max(old.AcrossEnd, match.AcrossEnd) } : match;
        last = frame;
        mask = animated;
        return take;
    }

    int NoChange()
    {
        if (Progress.Appended != 0) Status(Progress.Status);
        return 0;
    }

    static uint[]? SidebarBackground(ScreenshotImage image, LongShotMatch m, int lo, int hi)
    {
        // 纯色边距和只有几列纹理的细边框直接随完整条带拼接。
        if (hi - lo < 4) return null;
        int along = m.Horizontal ? 1 : image.Width, cross = m.Horizontal ? image.Width : 1;
        var pixels = MemoryMarshal.Cast<byte, uint>(image.Pixels);
        int axis = m.Horizontal ? image.Width : image.Height;
        int corner = (lo == 0 ? lo : hi - 1) * cross + (m.Shift < 0 ? 0 : axis - 1) * along;
        var background = new uint[hi - lo];
        int textured = 0;
        for (int c = lo; c < hi; c++)
        {
            int at = c * cross;
            uint color = pixels[at + ((m.Start + m.End) / 2) * along];
            int different = 0;
            for (int i = m.Start; i < m.End; i++)
                if (pixels[at + i * along] != color) different++;
            if (different > 0) textured++;
            // 同一侧栏外面的留白、分隔线可能各有底色，沿各列延伸；复杂图文才退回边角底色。
            background[c - lo] = different <= (m.End - m.Start) / 16 ? color : pixels[corner];
        }
        return textured >= 4 ? background : null;
    }

    // 从物理坐标读取任意矩形。首帧固定端单独映射，倒向扩展只改变条带摆放的坐标。
    void Read(Region area, Span<byte> destination)
    {
        if (locked is not { } m)
        {
            Blit(new(0, 0, last.Width, last.Height), 0, last.Width, area, destination, true);
            return;
        }
        int split = Reverse ? m.Start : m.End;
        // 靠近新增内容的固定端取最后一个成功采集的视口，含该端最新的光标或状态图标。
        Blit(AxisRegion(0, split, 0, Breadth), Reverse ? 0 : seedAddress, last.Width, area, destination, Reverse);
        int sourceOffset = Horizontal ? split : split * last.Width;
        Blit(AxisRegion(split + extension, Axis - split, 0, Breadth), (Reverse ? seedAddress : 0) + sourceOffset * 4,
            last.Width, area, destination, !Reverse);
        int areaStart = Horizontal ? area.X : area.Y;
        int areaEnd = areaStart + (Horizontal ? area.W : area.H);
        int lo = Reverse ? extension - (areaEnd - split) : areaStart - split;
        int hi = Reverse ? extension - (areaStart - split) : areaEnd - split;
        int begin = 0, end = strips.Count;
        while (begin < end)
        {
            int mid = begin + (end - begin) / 2;
            if (strips[mid].Offset + strips[mid].Size <= lo) begin = mid + 1;
            else end = mid;
        }
        for (int i = begin; i < strips.Count && strips[i].Offset < hi; i++)
        {
            var strip = strips[i];
            int at = split + (Reverse ? extension - strip.Offset - strip.Size : strip.Offset);
            Blit(AxisRegion(at, strip.Size, 0, Breadth), strip.Address, strip.Width, area, destination);
        }
        if (leftSidebar != null) DrawSide(0, m.AcrossStart, leftSidebar, 0, area, destination);
        if (rightSidebar != null) DrawSide(m.AcrossEnd, Breadth, rightSidebar, Breadth - rightSidebar.Length, area, destination);
    }

    Region AxisRegion(int main, int length, int cross, int breadth) => Horizontal
        ? new(main, cross, length, breadth) : new(cross, main, breadth, length);

    void DrawSide(int lo, int hi, uint[] background, int origin, Region area, Span<byte> destination)
    {
        if (hi <= lo) return;
        int seedAt = Reverse ? extension : 0;
        int start = Horizontal ? lo * last.Width : lo;
        Blit(AxisRegion(seedAt, Axis, lo, hi - lo), seedAddress + start * 4, last.Width, area, destination);
        // 侧栏只摆在首帧。延伸部分取该栏边角底色，避免文字和图标再次出现。
        var fill = AxisRegion(Reverse ? 0 : Axis, extension, lo, hi - lo);
        var intersection = Intersect(area, fill);
        if (intersection.W <= 0 || intersection.H <= 0) return;
        for (int y = intersection.Y; y < intersection.Y + intersection.H; y++)
        {
            var row = MemoryMarshal.Cast<byte, uint>(destination.Slice(((y - area.Y) * area.W + intersection.X - area.X) * 4, intersection.W * 4));
            if (Horizontal) row.Fill(background[y - origin]);
            else background.AsSpan(intersection.X - origin, intersection.W).CopyTo(row);
        }
    }

    static Region Intersect(Region a, Region b)
    {
        int x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        return new(x, y, Math.Min(a.X + a.W, b.X + b.W) - x, Math.Min(a.Y + a.H, b.Y + b.H) - y);
    }

    void Blit(Region source, int address, int stride, Region area, Span<byte> destination, bool fromLast = false)
    {
        var r = Intersect(source, area);
        if (r.W <= 0 || r.H <= 0) return;
        int input = address + ((r.Y - source.Y) * stride + r.X - source.X) * 4;
        int output = ((r.Y - area.Y) * area.W + r.X - area.X) * 4;
        void Copy(int at, Span<byte> data)
        {
            if (fromLast) last.Pixels.AsSpan(at, data.Length).CopyTo(data);
            else store.Read(at, data);
        }
        if (r.W == stride && r.W == area.W) { Copy(input, destination.Slice(output, r.W * r.H * 4)); return; }
        for (int y = 0; y < r.H; y++)
            Copy(input + y * stride * 4, destination.Slice(output + y * area.W * 4, r.W * 4));
    }

    void Refresh(int added, LongShotStatus status)
    {
        int cross = Horizontal ? stripHeight : previewWidth;
        int scaled = (int)(((long)(Axis + extension) * cross + Breadth - 1) / Breadth);
        int main = Math.Min(scaled, Horizontal ? stripWidth : previewHeight);
        int origin = Reverse ? 0 : scaled - main;
        int pw = Horizontal ? main : cross, ph = Horizontal ? cross : main;
        int Source(int n) => (int)((long)n * Breadth / cross);
        int ox = Horizontal ? origin : 0, oy = Horizontal ? 0 : origin;
        int x0 = Source(ox), x1 = Math.Min(Width, Math.Max(x0 + 1, Source(ox + pw)));
        byte[] pixels = new byte[checked(pw * ph * 4)], row = new byte[(x1 - x0) * 4];
        var sums = new long[pw * 3];
        for (int py = 0; py < ph; py++)
        {
            Array.Clear(sums);
            int top = Source(oy + py), bottom = Math.Min(Height, Math.Max(top + 1, Source(oy + py + 1)));
            for (int y = top; y < bottom; y++)
            {
                Read(new(x0, y, x1 - x0, 1), row);
                for (int px = 0; px < pw; px++)
                {
                    int l = Source(ox + px) - x0, r = Math.Min(x1 - x0, Math.Max(l + 1, Source(ox + px + 1) - x0));
                    for (int x = l; x < r; x++)
                    {
                        sums[px * 3] += row[x * 4];
                        sums[px * 3 + 1] += row[x * 4 + 1];
                        sums[px * 3 + 2] += row[x * 4 + 2];
                    }
                }
            }
            for (int px = 0; px < pw; px++)
            {
                int left = Source(ox + px), right = Math.Min(x1, Math.Max(left + 1, Source(ox + px + 1)));
                long count = (long)(right - left) * (bottom - top);
                for (int c = 0; c < 3; c++) pixels[(py * pw + px) * 4 + c] = (byte)((sums[px * 3 + c] + count / 2) / count);
                pixels[(py * pw + px) * 4 + 3] = 255;
            }
        }
        int Scale(int n) => (int)Math.Round((double)n * cross / Breadth);
        var seams = new List<int>();
        foreach (var strip in strips)
        {
            int seam = Reverse ? locked!.Value.Start + extension - strip.Offset : locked!.Value.End + strip.Offset;
            int pos = Scale(seam) - origin;
            if (pos >= 0 && pos < main) seams.Add(pos);
        }
        if (Reverse) seams.Reverse();
        var direction = Horizontal ? (Reverse ? LongShotDirection.Left : LongShotDirection.Right)
            : (Reverse ? LongShotDirection.Up : LongShotDirection.Down);
        Progress = new(status, Width, Height, new(pw, ph, pixels), seams, Math.Clamp(Scale(added), 0, main),
            locked?.Start ?? 0, Axis - (locked?.End ?? Axis), direction);
    }

    internal (int Left, int Width) Crop(bool trim, CancellationToken ct)
    {
        if (!trim) return (0, Breadth);
        ct.ThrowIfCancellationRequested();
        if (locked is { } m) return (m.AcrossStart, m.AcrossEnd - m.AcrossStart);
        var pixels = last.Pixels;
        bool Blank(int x)
        {
            for (int y = 1; y < last.Height; y++)
                for (int c = 0; c < 3; c++)
                    if (Math.Abs(pixels[x * 4 + c] - pixels[(y * last.Width + x) * 4 + c]) > 2) return false;
            return true;
        }
        int left = 0, right = last.Width;
        while (left < right && Blank(left)) left++;
        while (right > left && Blank(right - 1)) right--;
        return right > left ? (left, right - left) : (0, last.Width);
    }

    Region OutputRegion(bool trim, CancellationToken ct)
    {
        var (start, size) = Crop(trim, ct);
        return AxisRegion(0, Axis + extension, start, size);
    }

    internal ScreenshotImage Compose(bool trim, CancellationToken ct)
    {
        var r = OutputRegion(trim, ct);
        if ((long)r.W * r.H > LongShotLimits.MaxComposePixels) throw new InvalidOperationException("长截图超过复制像素上限");
        byte[] image = GC.AllocateUninitializedArray<byte>(r.W * r.H * 4);
        foreach (var band in Bands(r, ct))
            Read(band, image.AsSpan((band.Y - r.Y) * r.W * 4, band.H * r.W * 4));
        return new(r.W, r.H, image);
    }

    static int BandHeight(int width) => Math.Max(1, (1 << 20) / (width * 4));

    static IEnumerable<Region> Bands(Region r, CancellationToken ct)
    {
        int rows = BandHeight(r.W);
        for (int offset = 0; offset < r.H; offset += rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return new(r.X, r.Y + offset, r.W, Math.Min(rows, r.H - offset));
        }
    }

    internal void WritePng(string staging, bool trim, CancellationToken ct)
    {
        var r = OutputRegion(trim, ct);
        Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.PngOpen(staging, r.W, r.H, out var encoder));
        try
        {
            byte[] buffer = new byte[r.W * 4 * Math.Min(r.H, BandHeight(r.W))];
            foreach (var band in Bands(r, ct))
            {
                Read(band, buffer);
                Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.PngRows(encoder, buffer, band.H, r.W * 4));
            }
            Marshal.ThrowExceptionForHR(ScreenshotLongShotNative.PngCommit(encoder));
        }
        finally { ScreenshotLongShotNative.PngClose(encoder); }
    }

    public void Dispose() => store.Dispose();
}
