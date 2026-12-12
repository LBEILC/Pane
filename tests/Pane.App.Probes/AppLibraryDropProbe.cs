using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Pane.Services;
using Windows.Foundation;
using Windows.UI;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    const int CaptureWidth = 640, CaptureHeight = 453;
    const double FrameMs = 1000d / 60;

    // 两个小色标跟随真实图标的位移、缩放、裁切和透明度，分别伸出左右边缘。
    // 即使两个不透明图标完全重合，后面的色标也不会被前面的图标盖住。
    static Border MarkDropIcon(Grid icon, Color color, bool ghost)
    {
        var mark = new Border
        {
            Width = 8, Height = 8, IsHitTestVisible = false,
            HorizontalAlignment = ghost ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = new TranslateTransform { X = ghost ? 8 : -8 },
            Background = new SolidColorBrush(color)
        };
        icon.Children.Add(mark);
        return mark;
    }

    sealed class DropFlight(Tile receiver, double start, Rect crop, Rect destination, Rect[] glow, bool second, string targetInfo, double expected)
    {
        public Tile Receiver = receiver;
        public double Start = start, End;
        public double Expected = expected;   // 产品按飞行距离算出的时长（FlightTime），毫秒
        public Rect Crop = crop, Destination = destination;
        public Rect[] Glow = glow;            // 落点格子里只有选中框的两条（图标左右两侧、避开色标），看选中框怎么出现
        public bool Second = second;
        public string TargetInfo = targetInfo;
        public List<DropFrame> Frames = [];
    }

    sealed record DropFrame(double Time, byte[] Pixels);
    sealed class DropRecorder
    {
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly object gate = new();
        readonly byte[][] ring = Enumerable.Range(0, 4).Select(_ => new byte[CaptureWidth * CaptureHeight * 4]).ToArray();
        readonly double[] times = new double[4];
        int count;
        DropFlight? active;

        public void Begin(DropFlight flight)
        {
            lock (gate)
            {
                active = flight;
                for (int i = Math.Max(0, count - ring.Length); i < count; i++)
                    Crop(flight, times[i % ring.Length], ring[i % ring.Length]);
            }
        }

        public void End(DropFlight flight, double time)
        {
            lock (gate) flight.End = time;
        }

        static void Crop(DropFlight flight, double time, byte[] source)
        {
            var r = flight.Crop;
            int w = (int)r.Width, h = (int)r.Height;
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(source, (((int)r.Y + y) * CaptureWidth + (int)r.X) * 4, pixels, y * w * 4, w * 4);
            flight.Frames.Add(new(time, pixels));
        }

        public void Record(nint window, CancellationToken stop)
        {
            var buffer = new byte[CaptureWidth * CaptureHeight * 4];
            ScreenshotRecordNative.Bounds bounds = default;
            Marshal.ThrowExceptionForHR(ScreenshotRecordNative.RoInitialize(1));
            try
            {
                Marshal.ThrowExceptionForHR(ScreenshotRecordNative.PaneRecordCaptureOpen(window, bounds, CaptureWidth, CaptureHeight, 0, out var capture));
                try
                {
                    double next = Clock.Elapsed.TotalMilliseconds;
                    while (!stop.IsCancellationRequested)
                    {
                        if (Clock.Elapsed.TotalMilliseconds < next) { Thread.Sleep(1); continue; }
                        double time = Clock.Elapsed.TotalMilliseconds;
                        next = Math.Max(next + FrameMs, time + 1);
                        int result = ScreenshotRecordNative.PaneRecordRead(capture, buffer, ref bounds);
                        Marshal.ThrowExceptionForHR(result);
                        if (result != 0) continue;   // S_FALSE 是没有新帧，不能拿旧画面当交接证据
                        lock (gate)
                        {
                            int slot = count++ % ring.Length;
                            (ring[slot], buffer) = (buffer, ring[slot]);
                            times[slot] = time;
                            if (active is { } f && (f.End == 0 || time < f.End + 220))
                                Crop(f, time, ring[slot]);
                        }
                        Ready.TrySetResult();
                    }
                }
                finally { ScreenshotRecordNative.PaneRecordCaptureClose(capture); }
            }
            finally { ScreenshotRecordNative.RoUninitialize(); }
        }
    }

    static void RequireDrop(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    DropFlight BeginDropFlight(DragState d, Landing l, double start, bool second, string kind, List<Border> marks)
    {
        bool folder = kind is "into" or "merge";
        var home = folder ? tiles.Single(t => t.Id == parentOf[d.Id]) : l.Tile;
        RequireDrop(home != null && l.Target != null && (folder ? l.Tile == null : home.Id == d.Id), "没有飞到预期的图标");
        var tile = home!;
        bool layout = kind switch
        {
            "cancel" or "lost" or "alpha" => snap.Order.SequenceEqual(d.StartOrder),
            "card" => l.Card && d.From == openFolder && !folders[openFolder!].Items.SequenceEqual(d.StartCard),
            "out" => d.From != null && !parentOf.ContainsKey(d.Id) && snap.Order.Contains(d.Id),
            "into" => d.StartOrder.Contains(tile.Id),
            "merge" => !d.StartOrder.Contains(tile.Id) && tile.Folder?.Items.Count == 2,
            _ => !d.StartOrder.SequenceEqual(snap.Order)
        };
        RequireDrop(layout, "演示数据没有发生本场景预期的归位、换位或文件夹变化");
        // 从画布上的最终格位独立取景。格子本身可能还在让位动画里，不能用飞行代码自己的终点作判据。
        var board = l.Card ? CardBoard : Board;
        var at = board.TransformToVisual(Root).TransformPoint(new Point(tile.At.X + (tile.At.Width - IconSize) / 2, tile.At.Y + 12));
        var target = l.Target!.Value;
        if (folder)
            RequireDrop(new Rect(at.X, at.Y, IconSize, IconSize).Contains(new Point(target.X + IconSize / 2, target.Y + IconSize / 2)), "吸入终点在文件夹外");
        RequireDrop(tile.Icon.Children.Count > 0, "落点没有图标内容");
        marks.Add(MarkDropIcon(tile.Icon, second ? Microsoft.UI.Colors.Cyan : Microsoft.UI.Colors.Lime, false));

        // 内容窗贴合面板。WGC 等比缩放并居中补边，取整后同时保留松手点和终点。
        double scale = Math.Min(CaptureWidth / Root.ActualWidth, CaptureHeight / Root.ActualHeight);
        double ox = (CaptureWidth - Root.ActualWidth * scale) / 2, oy = (CaptureHeight - Root.ActualHeight * scale) / 2;
        int X(double x) => Math.Clamp((int)Math.Floor(ox + x * scale), 0, CaptureWidth);
        int Y(double y) => Math.Clamp((int)Math.Floor(oy + y * scale), 0, CaptureHeight);
        // 取景包住落点格子的选中框（格子 96 起、图标居中，左右各 22；上 12、名字在下），拼图里看得到选中框的出现过程
        int x0 = X(Math.Min(at.X, d.Ghost.At.X) - 28), y0 = Y(Math.Min(at.Y, d.Ghost.At.Y) - 16);
        int x1 = X(Math.Max(at.X, d.Ghost.At.X) + IconSize + 28), y1 = Y(Math.Max(at.Y, d.Ghost.At.Y) + IconSize + 48);
        var crop = new Rect(x0, y0, x1 - x0, y1 - y0);
        var destination = new Rect(X(at.X - 12) - x0, Y(at.Y - 4) - y0, (IconSize + 24) * scale, (IconSize + 8) * scale);
        // 选中框取样：图标左边 [-20, -10]、右边 [62, 72]（色标在 [-8, 0] 和 [52, 60]，悬停 / 放大的图标最多伸出 4），上下 [8, 44]
        Rect Strip(double left, double right) => new(X(at.X + left) - x0, Y(at.Y + 8) - y0, Math.Max(1, X(at.X + right) - X(at.X + left)), Math.Max(1, Y(at.Y + 44) - Y(at.Y + 8)));
        Rect[] glow = [Strip(-20, -10), Strip(62, 72)];
        // 时长基准和产品同一公式：从松手时浮起图标的位置到飞行终点的距离，经 FlightTime 换算（不再按场景写死）
        double dx = target.X - d.Ghost.At.X, dy = target.Y - d.Ghost.At.Y;
        double expected = FlightTime(Math.Sqrt(dx * dx + dy * dy)).TotalMilliseconds;
        return new(tile, start, crop, destination, glow, second, $"飞行终点 ({target.X:F0},{target.Y:F0})，格子 ({at.X:F0},{at.Y:F0})", expected);
    }

    static (bool Ghost, bool Arrived, bool Home) DropInk(DropFlight f, DropFrame frame)
    {
        int ghost = 0, arrived = 0, home = 0, w = (int)f.Crop.Width;
        var p = frame.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            int b = p[i], g = p[i + 1], r = p[i + 2];
            bool moving = f.Second ? r > 210 && g > 210 && b < 45 : r > 210 && b > 210 && g < 45;
            bool fixedIcon = g > 210 && r < 45 && (f.Second ? b > 210 : b < 45);
            if (!moving && !fixedIcon) continue;
            if (moving) ghost++;
            if (!f.Destination.Contains(new Point(i / 4 % w, i / 4 / w))) continue;
            if (moving) arrived++;
            if (fixedIcon) home++;
        }
        return (ghost >= 2, arrived >= 2, home >= 2);
    }

    static void CheckDropFrames(string kind, DropFlight f, string output, int index)
    {
        var frames = f.Frames;
        var ink = frames.Select(frame => DropInk(f, frame)).ToArray();
        if (Environment.GetEnvironmentVariable("PANE_DROP_SHEET") == "1")
        {
            // 拼图只取交接前后和松手前的样本，正常验证不写图。
            using var stream = File.Create(output + $".{index}.bgra");
            using var csv = File.CreateText(output + $".{index}.csv");
            csv.WriteLine($"{(int)f.Crop.Width},{(int)f.Crop.Height}");
            int before = frames.FindLastIndex(frame => frame.Time < f.Start);
            int middle = frames.FindIndex(frame => frame.Time >= (f.Start + f.End) / 2);
            foreach (var i in Enumerable.Range(0, frames.Count).Where(i => i == before || i == before + 1 || i == middle ||
                frames[i].Time >= f.End - 65 && frames[i].Time <= f.End + 170))
            {
                stream.Write(frames[i].Pixels);
                csv.WriteLine(FormattableString.Invariant($"{frames[i].Time - f.Start:F0}"));
            }
        }

        bool interrupted = index == 0 && kind is "press" or "redrag";
        bool folder = kind is "merge" or "into";
        RequireDrop(Enumerable.Range(0, frames.Count).Any(i => frames[i].Time < f.Start && ink[i].Ghost), "松手前未录到浮动图标");
        if (kind == "close") return;   // 内容窗随收起淡出，隐藏事件检查状态
        var near = Enumerable.Range(0, frames.Count).Where(i => frames[i].Time >= f.End - 45 && frames[i].Time <= f.End + 125).ToArray();
        int swap = frames.FindIndex(frame => frame.Time >= f.Start);
        if (swap >= 0) swap = Array.FindIndex(ink, swap, v => v.Home && !v.Ghost);
        // 文件夹的小图本来就在，飞入者逐渐缩小和淡出。其余场景要求两个真实图层逐帧互斥。
        if (folder)
        {
            RequireDrop(near.Length > 0 && near.All(i => ink[i].Home), "缩入文件夹时落点出现空帧");
            RequireDrop(Enumerable.Range(0, Math.Max(0, swap)).Any(i => frames[i].Time >= f.Start && ink[i].Arrived),
                $"未录到浮动图标进入文件夹，{f.TargetInfo}");
        }
        else
        {
            foreach (int i in near)
                RequireDrop(ink[i].Ghost != ink[i].Home,
                    $"{frames[i].Time - f.Start:F0} ms 时浮层={ink[i].Ghost}、落点={ink[i].Home}，{f.TargetInfo}");
        }
        RequireDrop(swap > 0 && ink.Take(swap).Any(v => v.Ghost) && near.Any(i => i >= swap && ink[i].Home && !ink[i].Ghost),
            "未录到从浮动图标到落点图标的交接");
        if (!folder && !interrupted)
            RequireDrop(ink[swap - 1].Arrived, $"交接上一帧浮动图标未到落点，{f.TargetInfo}");
        RequireDrop(near.Where(i => i >= swap).All(i => !ink[i].Ghost && ink[i].Home), "交接后浮动图标重现或落点消失");
        RequireDrop(frames[swap].Time - frames[swap - 1].Time <= FrameMs * 2.25,
            "交接前后两张新合成帧间隔超过 37.5 ms");
        // 选中框（2026-12-11）：飞行中藏着，到位后和名字一起淡入，不能一帧跳出来。合成文件夹主区不出选中框（改名卡片接手），
        // 新的拖动接手的第一次飞行不出，这两种不看。按亮度从交接前一帧到录到的最后一帧的变化算进度：
        // 进度过 15% 到过 85% 至少隔开 20 ms（淡入 120 ms --ease-smooth 实际约 40 ms，一帧跳出来是 0），最后一帧在 90% 以上（不停在半透明）。
        // 画面不再变化时捕获不出新帧，最后一帧就是静止下来的样子。
        if (kind == "merge" || index == 0 && kind == "redrag") return;
        var glow = frames.Select(frame => GlowLevel(f, frame)).ToArray();
        double from = glow[swap - 1], to = glow[^1], total = to - from;
        string series = string.Join(" ", Enumerable.Range(swap - 1, frames.Count - swap + 1).Select(i => FormattableString.Invariant($"{frames[i].Time - f.End:F0}:{glow[i]:F1}")));
        RequireDrop(Math.Abs(total) >= 1.5, $"未录到选中框出现（亮度 {series}）");
        double Progress(int i) => (glow[i] - from) / total;
        int low = Array.FindIndex(glow, swap, v => (v - from) / total >= 0.15), high = Array.FindIndex(glow, swap, v => (v - from) / total >= 0.85);
        RequireDrop(low >= 0 && high >= 0 && frames[high].Time - frames[low].Time >= 20, $"选中框一下子出现，没有淡入（亮度 {series}）");
        RequireDrop(Progress(frames.Count - 1) >= 0.9 && Enumerable.Range(Math.Max(high, 0), frames.Count - Math.Max(high, 0)).All(i => Progress(i) >= 0.7),
            $"选中框淡入后没有停在不透明（亮度 {series}）");
    }

    // 解散文件夹的过渡（2026-12-11）：录下滚动区从解散前到落定后的每一张新合成帧，证明过程连续——
    // 相邻两帧的平均像素变化里，最大的一步不超过全程变化之和的 30%（文件夹一帧换成应用、格子一帧跳位时，这一步会占去大半），
    // 过渡期间至少 6 帧；落定后过渡层清空、出来的格子图标和名字都不透明、文件夹真的没了。结果里带上重排 + 建过渡的耗时。
    internal async Task<string> RecordDissolve(string kind, nint window, string output)
    {
        var recorder = new DropRecorder();
        using var stop = new CancellationTokenSource();
        var recording = Task.Run(() => recorder.Record(window, stop.Token));
        double scale = Math.Min(CaptureWidth / Root.ActualWidth, CaptureHeight / Root.ActualHeight);
        double ox = (CaptureWidth - Root.ActualWidth * scale) / 2, oy = (CaptureHeight - Root.ActualHeight * scale) / 2;
        var view = Scroller.TransformToVisual(Root).TransformBounds(new Rect(0, 0, Scroller.ActualWidth, Scroller.ActualHeight));
        int x0 = Math.Clamp((int)Math.Ceiling(ox + view.Left * scale), 0, CaptureWidth), y0 = Math.Clamp((int)Math.Ceiling(oy + view.Top * scale), 0, CaptureHeight);
        int x1 = Math.Clamp((int)Math.Floor(ox + view.Right * scale), 0, CaptureWidth), y1 = Math.Clamp((int)Math.Floor(oy + view.Bottom * scale), 0, CaptureHeight);
        var crop = new Rect(x0, y0, x1 - x0, y1 - y0);
        DropFlight? flight = null;
        Morph? seen = null;
        List<Tile> outs = [];
        string? folder = null;
        int morphs = 0;
        void OnFrame(object? sender, object args)
        {
            double now = recorder.Clock.Elapsed.TotalMilliseconds;
            if (morph is { } m && !ReferenceEquals(m, seen))
            {
                seen = m;
                morphs++;
                outs = [.. m.Flying.Keys];
                flight = new DropFlight(outs[0], now, crop, default, [], false, "", 0);
                recorder.Begin(flight);
            }
            else if (morph is null && flight is { End: 0 } f) recorder.End(f, now);
        }
        CompositionTarget.Rendering += OnFrame;
        try
        {
            var first = await Task.WhenAny(recording, recorder.Ready.Task, Task.Delay(5000));
            if (first == recording) await recording;
            RequireDrop(first == recorder.Ready.Task, "内容窗捕获未就绪");
            var before = snap.Folders.Select(f => f.Id).ToHashSet();
            await DesignDrop(kind);
            folder = before.Except(snap.Folders.Select(f => f.Id)).SingleOrDefault();
            RequireDrop(morphs == 1 && flight is { End: > 0 }, $"解散过渡次数 {morphs} 或没有落定");
            RequireDrop(folder is not null && !folders.ContainsKey(folder), "文件夹没有解散");
            await Task.Delay(300);
            RequireDrop(morph is null && MorphLayer.Children.Count == 0, "过渡层残留");
            RequireDrop(outs.All(t => t.Icon.Opacity == 1 && ElementCompositionPreview.GetElementVisual(t.Label).Opacity == 1), "出来的格子图标或名字没有恢复不透明");
        }
        finally
        {
            CompositionTarget.Rendering -= OnFrame;
            stop.Cancel();
            await recording;
        }

        var rec = flight!;
        var frames = rec.Frames;
        if (Environment.GetEnvironmentVariable("PANE_DROP_SHEET") == "1")
        {
            using var stream = File.Create(output + ".0.bgra");
            using var csv = File.CreateText(output + ".0.csv");
            csv.WriteLine($"{(int)rec.Crop.Width},{(int)rec.Crop.Height}");
            foreach (var frame in frames)
            {
                stream.Write(frame.Pixels);
                csv.WriteLine(FormattableString.Invariant($"{frame.Time - rec.Start:F0}"));
            }
        }
        // 相邻帧的平均变化（每像素 BGR 三个通道的平均绝对差）
        var steps = new List<(double Time, double Change)>();
        for (int i = 1; i < frames.Count; i++)
        {
            var a = frames[i - 1].Pixels;
            var b = frames[i].Pixels;
            long sum = 0;
            for (int k = 0; k < a.Length; k += 4) sum += Math.Abs(a[k] - b[k]) + Math.Abs(a[k + 1] - b[k + 1]) + Math.Abs(a[k + 2] - b[k + 2]);
            steps.Add((frames[i].Time - rec.Start, sum / (a.Length / 4 * 3.0)));
        }
        double total = steps.Sum(s => s.Change), worst = steps.Count == 0 ? 0 : steps.Max(s => s.Change);
        int during = frames.Count(x => x.Time >= rec.Start && x.Time <= rec.End);
        string series = string.Join(" ", steps.Select(s => FormattableString.Invariant($"{s.Time:F0}:{s.Change:F2}")));
        RequireDrop(total > 0.5, $"没有录到画面变化（{series}）");
        RequireDrop(during >= 6, $"过渡期间只录到 {during} 帧（{series}）");
        RequireDrop(worst <= total * 0.3, $"有一帧变化占全程 {worst / total:P0}，像是一帧突变（{series}）");
        return FormattableString.Invariant($"{kind} {rec.End - rec.Start:F0}ms/{during}帧，最大单帧变化占 {worst / total:P0}，重排+建过渡 {LastDissolveMs:F1}ms");
    }

    // 选中框取样条的平均亮度（BGRA，0～255）
    static double GlowLevel(DropFlight f, DropFrame frame)
    {
        int w = (int)f.Crop.Width;
        double sum = 0;
        int n = 0;
        foreach (var r in f.Glow)
            for (int y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
                for (int x = (int)r.X; x < (int)(r.X + r.Width); x++)
                {
                    if (x < 0 || y < 0 || x >= w || y >= (int)f.Crop.Height) continue;
                    int i = (y * w + x) * 4;
                    sum += (frame.Pixels[i] + frame.Pixels[i + 1] + frame.Pixels[i + 2]) / 3.0;
                    n++;
                }
        return n == 0 ? 0 : sum / n;
    }

    internal async Task<string> RecordDrop(string kind, nint window, string output)
    {
        if (kind is "dissolve" or "ungroup") return await RecordDissolve(kind, window, output);
        if (kind is not ("reorder" or "close" or "alpha" or "cancel" or "lost" or "into" or "merge" or "out" or "card" or "press" or "redrag"))
            throw new ArgumentException("未知落点：" + kind);
        var recorder = new DropRecorder();
        using var stop = new CancellationTokenSource();
        var recording = Task.Run(() => recorder.Record(window, stop.Token));
        var flights = new List<DropFlight>();
        var marks = new List<Border>();
        var sources = new List<Tile>();
        DragState? moving = null;
        DropFlight? flying = null;
        bool closing = false;
        void OnClose(object? sender, EventArgs args) => closing = landing != null;
        CloseRequested += OnClose;
        // 起止按帧记：landing 在哪一帧的 Rendering 里第一次被看到 / 第一次变空，就是飞行开始提交 / 交接画出去的那一帧。
        // 轮询间隔受系统计时器精度限制（约 15.6 ms），而且会排在到位后的活（打开改名卡片）后面，不能当起止时刻。
        Landing? seen = null;
        double seenAt = 0;
        void OnFrame(object? sender, object args)
        {
            if (ReferenceEquals(landing, seen)) return;
            seen = landing;
            seenAt = recorder.Clock.Elapsed.TotalMilliseconds;
        }
        CompositionTarget.Rendering += OnFrame;
        try
        {
            var first = await Task.WhenAny(recording, recorder.Ready.Task, Task.Delay(5000));
            if (first == recording) await recording;
            RequireDrop(first == recorder.Ready.Task, "内容窗捕获未就绪");
            var run = DesignDrop(kind);
            do
            {
                double now = recorder.Clock.Elapsed.TotalMilliseconds;
                if (recording.IsCompleted) await recording;
                if (flying != null && landing == null)
                {
                    recorder.End(flying, seen == null ? seenAt : now);
                    RequireDrop(flying.Receiver.Icon.Opacity == 1 && moving!.Source.Icon.Opacity == 1 &&
                        !DragLayer.Children.Contains(moving.Ghost.El), "交接后旧图标未清理或原格仍然半透明");
                    flying = null;
                    moving = null;
                }
                if (drag is { } d && moving != d)
                {
                    moving = d;
                    sources.Add(d.Source);
                    var icon = (Grid)d.Ghost.El.Children[1];
                    RequireDrop(icon.Children.Count > 0, "浮动图标没有内容");
                    marks.Add(MarkDropIcon(icon, flights.Count == 0 ? Microsoft.UI.Colors.Magenta : Microsoft.UI.Colors.Yellow, true));
                }
                if (landing is { } l && flying == null)
                {
                    RequireDrop(moving != null && moving.Ghost == l.Ghost, "遗漏拿起或飞行动作");
                    flying = BeginDropFlight(moving!, l, ReferenceEquals(seen, l) ? seenAt : now, flights.Count > 0, kind, marks);
                    flights.Add(flying);
                    recorder.Begin(flying);
                }
                if (landing != null && flying != null)
                {
                    double expected = kind == "alpha" ? 0.3 : kind is "into" or "merge" ? 1 : 0;
                    RequireDrop(DragLayer.Children.Count == 1 && Math.Abs(flying.Receiver.Icon.Opacity - expected) < .01, "飞行中图标层数或落点透明度不符");
                }
                if (now > 12000) throw new TimeoutException("拖动演示超时");
                if (run.IsCompleted && (kind != "close" || !showing)) break;
                await Task.Delay(4);
            } while (true);
            await run;
            RequireDrop(flights.Count == (kind == "redrag" ? 2 : 1) && flying == null, "飞行次数或收尾不符");
            RequireDrop(drag == null && landing == null && DragLayer.Children.Count == 0 && dimmed.Count == 0 &&
                sources.All(t => t.Icon.Opacity == 1), "拖动层残留或原格透明度未恢复");
            if (kind == "close") RequireDrop(closing && !showing && Board.Children.Count == 0 && CardBoard.Children.Count == 0, "未在飞行中收起或隐藏时未清空");
            await Task.Delay(150);
        }
        finally
        {
            CloseRequested -= OnClose;
            CompositionTarget.Rendering -= OnFrame;
            stop.Cancel();
            foreach (var mark in marks)
                if (mark.Parent is Grid grid) grid.Children.Remove(mark);
            await recording;
        }

        for (int i = 0; i < flights.Count; i++)
        {
            var f = flights[i];
            double duration = f.End - f.Start;
            bool interrupt = i == 0 && kind is "press" or "redrag";
            // 飞到一半被打断：DesignDrop 松手后 70 ms 收尾；其余按距离推算的时长
            double expected = interrupt ? 70 : f.Expected;
            try
            {
                CheckDropFrames(kind, f, output, i);
                // 实测时长 = 从飞行提交的那一帧到交接画出去的那一帧，比动画时长多出提交、完成通知的延迟（约一两帧），只会比推算值长
                if (kind != "close")
                    RequireDrop(duration >= expected - (interrupt ? 33 : 40) && duration <= expected + (interrupt ? 38 : 90),
                        $"飞行时长超出约 {expected:F0} ms 的验收范围");
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidOperationException($"第 {i + 1} 次飞行 {duration:F0} ms、{f.Frames.Count} 帧：{e.Message}", e);
            }
        }
        return $"{kind} " + string.Join(", ", flights.Select(f => $"{f.End - f.Start:F0}ms/{f.Frames.Count}帧"));
    }
}
