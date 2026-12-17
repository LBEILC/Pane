// 只由 verify-app-library-jump.ps1 的独立发布引入。使用 library-perf 的 223 个合成应用。
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    int jumpRun;

    sealed class JumpSample(int index, double target)
    {
        public readonly int Index = index;
        public readonly double Target = target;
        public long Request, Start, Return, Frame, Submit, Content, FirstRead;
        public int Attempts, FirstMatches, Matches, Expected, Empty, NoPix;
        public string Row(int run, int seq) => FormattableString.Invariant(
            $"{run},{seq},{Index},{Target},{Request},{Start},{Return},{Frame},{Submit},{Content},{Matches},{Expected},{Empty},{NoPix},{Stopwatch.Frequency},{Attempts},{FirstMatches},{FirstRead}");
    }

    async Task MeasureJump()
    {
        // 六次各从顶部开始：直达 Z、连续往返、直达 M、连续往返，最后两轮不取图。
        int round = ++jumpRun;
        string prefix = Environment.GetEnvironmentVariable("PANE_RESULT")! + ".j" + round;
        bool grab = round <= 4;
        int[] sequence = round % 2 == 0 ? [.. Enumerable.Range(1, 25), .. Enumerable.Range(0, 25).Reverse()] : [round == 3 ? 12 : 25];
        string status = "ok";
        JumpSample? current = null;
        var reads = new List<Task>();
        byte[]? first = null;
        long origin = Stopwatch.GetTimestamp();
        long Tick() => Stopwatch.GetTimestamp() - origin;
        double top = 0;

        // 只读测试视图。避开渐隐边缘和右侧字母气泡，校验白色圆心与编号决定的底色。
        async Task Capture(JumpSample sample)
        {
            var at = Scroller.TransformToVisual(Root).TransformPoint(default);
            double left = Board.TransformToVisual(Contents).TransformPoint(default).X + at.X;
            var points = new List<(int X, int Y, int Number)>();
            const string id = "app:sample-";
            foreach (var t in tiles)
            {
                if (!t.Id.StartsWith(id, StringComparison.Ordinal)) continue;
                double y = t.At.Y + 38 + top - sample.Target, x = t.At.X + t.At.Width / 2 + left;
                if (y < 42 || y > Scroller.ViewportHeight - 42 || x > at.X + Scroller.ViewportWidth - 80) continue;
                points.Add(((int)Math.Round(x), (int)Math.Round(y + at.Y), int.Parse(t.Id[id.Length..])));
            }
            sample.Expected = points.Count;
            var bmp = new RenderTargetBitmap();
            if (++sample.Attempts == 1) sample.Submit = Tick();
            sample.Matches = 0;
            await bmp.RenderAsync(Root);
            var buf = await bmp.GetPixelsAsync();
            long end = Tick();
            if (bmp.PixelWidth != 960 || bmp.PixelHeight != 680) throw new InvalidOperationException("需要 960 × 680，100% 缩放");
            var data = new byte[buf.Length];
            using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buf)) reader.ReadBytes(data);
            foreach (var (x, y, number) in points)
            {
                int center = (y * bmp.PixelWidth + x) * 4, edge = center + 20 * 4;
                if (data[center] > 245 && data[center + 1] > 245 && data[center + 2] > 245 &&
                    Math.Abs(data[edge] - number * 73 % 256) < 5 && Math.Abs(data[edge + 1] - number * 37 % 256) < 5 &&
                    Math.Abs(data[edge + 2] - number) < 5) sample.Matches++;
            }
            if (sample.Matches > 0 && sample.Matches == sample.Expected) sample.Content = end;
            if (sample.Attempts == 1)
            {
                sample.FirstRead = end;
                sample.FirstMatches = sample.Matches;
                first ??= data;
            }
        }

        void Rendering(object? sender, object e)
        {
            if (current is not { } sample || Math.Abs(Scroller.VerticalOffset - sample.Target) > 1) return;
            if (sample.Frame == 0)
            {
                sample.Frame = Tick();
                foreach (var t in tiles)
                {
                    if (t.At.Bottom + top <= sample.Target || t.At.Y + top >= sample.Target + Scroller.ViewportHeight) continue;
                    if (t.Root.Children.Count == 0) sample.Empty++;
                    if (t.App?.Item.Icon.ImagePath is { } id && (!pictures.TryGetValue(id, out var img) || img.PixelWidth == 0)) sample.NoPix++;
                }
            }
            if (!grab || sample.Content != 0 || sample.Attempts >= 4 || reads.LastOrDefault() is { IsCompleted: false }) return;
            reads.Add(Capture(sample));
        }

        // 与 Scrub 的命中后路径一致，不操作系统指针。排队、方法返回、首次目标渲染和像素读回分开计时。
        void Dispatch(JumpSample sample)
        {
            sample.Start = Tick();
            current = sample;
            Jump(sample.Index);
            var letter = letterAt[sample.Index].Letter;
            var b = railItems[letter];
            double cy = b.TransformToVisual(Body).TransformPoint(new Point(0, b.ActualHeight / 2)).Y;
            Bubble.Margin = new Thickness(0, cy - 24, 40, 0);
            BubbleText.Text = letter.ToString();
            Bubble.Opacity = 1;
            sample.Return = Tick();
        }

        try
        {
            await Task.Delay(500);
            if (tiles.Count != 224 || letterAt.Count != 26 || Scroller.VerticalOffset > 1 || Scroller.ViewportHeight != 586)
                throw new InvalidOperationException("合成布局或视口不符");
            top = Board.TransformToVisual(Contents).TransformPoint(default).Y;
            var samples = sequence.Select(i => new JumpSample(i, Math.Clamp(top + letterAt[i].At.Y - 4, 0, Scroller.ScrollableHeight))).ToArray();
            if (grab)
            {
                var warm = new RenderTargetBitmap();
                await warm.RenderAsync(Root);
                _ = await warm.GetPixelsAsync();
            }
            scrubbing = true;
            CompositionTarget.Rendering += Rendering;
            var dispatcher = DispatcherQueue;
            await Task.Run(() =>
            {
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < samples.Length; i++)
                {
                    var sample = samples[i];
                    while (clock.Elapsed.TotalMilliseconds < i * 40) Thread.Sleep(1);
                    sample.Request = Tick();
                    if (!dispatcher.TryEnqueue(() => Dispatch(sample))) throw new InvalidOperationException("队列关闭");
                }
            });
            await Task.Delay(400);
            CompositionTarget.Rendering -= Rendering;
            await Task.WhenAll(reads);
            if (first != null) File.WriteAllBytes(prefix + ".bgra", first);
            const string header = "Run,Seq,Index,Target,Request,Start,Return,Frame,Submit,Content,Matches,Expected,Empty,NoPix,Frequency,Attempts,FirstMatches,FirstRead";
            File.WriteAllLines(prefix + ".csv", samples.Select((s, i) => s.Row(round, i)).Prepend(header));
            if (samples.Any(s => s.Return == 0 || s.Frame == 0 || s.Empty != 0 || s.NoPix != 0 ||
                (grab && (s.Content == 0 || s.FirstMatches != s.Expected)))) status = "missing";
        }
        catch (Exception ex) { status = ex.ToString(); }
        finally
        {
            CompositionTarget.Rendering -= Rendering;
            scrubbing = false;
            Bubble.Opacity = 0;
            File.WriteAllText(prefix + ".done", status);
        }
    }
}
