// 设置窗口：内容切换的演示预览与录帧（设计负责人，PANE-62，只在演示模式 PANE_DEMO=1 生效）。
//   PANE_DESIGN_SWAP=切换名:值,值,…        打开约 1.5 秒后依次选这些值（等于点了带 swap 键的那个分段），每两下间隔 PANE_DESIGN_SWAP_GAP 毫秒（默认 1200；填 90 看快速来回切）
//   PANE_DESIGN_SWAP_OUT=目录              每帧（Rendering）记下各切换容器的高度和页面里每一组的上沿，写进 swap-frames.tsv（中途也写，崩了留得下）；播完写 swap-done；
//                                           抛出的异常（含被框架接住、最后变成原生崩溃的）记进 exceptions.txt
//   PANE_DESIGN_SWAP_FRAMES=1              第一次交接时暂停故事板，按 16 ms 一档定格截下内容区（frame-000.png …），截完接着播
// 例：PANE_DESIGN_OPEN=settings PANE_DESIGN_SETTINGS=ai PANE_DESIGN_SWAP=ai-source:custom,cloud
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Views.Controls;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Pane.Views;

public sealed partial class SettingsView
{
    readonly Dictionary<string, PaneSegmented> designSegs = [];   // 带 swap 键的分段：演示时代替点击

    void DesignSwapPreview()
    {
        if (Environment.GetEnvironmentVariable("PANE_DEMO") != "1" || Environment.GetEnvironmentVariable("PANE_DESIGN_SWAP") is not { Length: > 0 } spec) return;
        if (spec.Split(':') is not [var name, var list]) return;
        var values = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int gap = int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_SWAP_GAP"), out var g) && g > 0 ? g : 1200;
        var outDir = Environment.GetEnvironmentVariable("PANE_DESIGN_SWAP_OUT");
        bool frames = Environment.GetEnvironmentVariable("PANE_DESIGN_SWAP_FRAMES") == "1";
        if (outDir != null)
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => { try { File.AppendAllText(Path.Combine(outDir, "exceptions.txt"), e.Exception + Environment.NewLine + Environment.StackTrace + Environment.NewLine + "----" + Environment.NewLine); } catch { } };
        async void Play(object s, RoutedEventArgs e)
        {
            Loaded -= Play;
            await Task.Delay(1500);
            var log = new List<string>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Frame(object? sender, object args)
            {
                try
                {
                    var boxes = string.Join(" ", swapBoxes.Where(b => b.Value.Host.IsLoaded).OrderBy(b => b.Key).Select(b => $"{b.Key}={b.Value.Host.ActualHeight:F1}"));
                    var tops = string.Join(" ", Body.Children.OfType<FrameworkElement>().Where(c => c.IsLoaded).Select(c => c.TransformToVisual(Scroller).TransformPoint(default).Y.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)));
                    log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\t{Scroller.VerticalOffset:F1}\t{boxes}\t{tops}");
                }
                catch (Exception error) { log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\terror {error.GetType().Name} {error.Message}"); }
                if (log.Count % 20 == 0) File.WriteAllLines(Path.Combine(outDir!, "swap-frames.tsv"), log);   // 中途崩了也留得下
            }
            if (outDir != null)
            {
                Directory.CreateDirectory(outDir);
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Frame;
            }
            var dumped = new TaskCompletionSource();
            if (outDir != null && frames) SwapStarted = (board, ms) => { SwapStarted = null; _ = DumpSwapFrames(board, ms, outDir, dumped); };
            else dumped.TrySetResult();
            for (int i = 0; i < values.Length; i++)
            {
                log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\tpick {values[i]}");
                if (outDir != null) File.WriteAllLines(Path.Combine(outDir, "swap-frames.tsv"), log);
                if (designSegs.TryGetValue(name, out var seg) && seg.IsLoaded) seg.Pick(values[i]);
                else { log.Add("no seg"); dumped.TrySetResult(); }
                // 没起交接（同值、动效关闭）时不会截帧：最多等 20 秒
                if (i == 0) await Task.WhenAny(dumped.Task, Task.Delay(20000));
                await Task.Delay(gap);
            }
            await Task.Delay(800);
            if (outDir == null) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
            File.WriteAllLines(Path.Combine(outDir, "swap-frames.tsv"), log);
            File.WriteAllText(Path.Combine(outDir, "swap-done"), "");
        }
        Loaded += Play;
    }

    // 定格截图：暂停故事板，按 16 ms 一档跳到那一刻，等两帧画完再截内容区（RenderTargetBitmap，不截桌面）
    async Task DumpSwapFrames(Microsoft.UI.Xaml.Media.Animation.Storyboard board, double ms, string outDir, TaskCompletionSource done)
    {
        try
        {
            board.Pause();
            for (int t = 0; t <= ms + 48; t += 16)
            {
                board.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(t));
                await NextFrames(2);
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(Scroller);
                var pixels = (await bitmap.GetPixelsAsync()).ToArray();
                // 内容区本身是透明的（玻璃在宿主窗口上）：垫一层深色底，看得清字
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int missing = 255 - pixels[i + 3];
                    pixels[i] += (byte)(30 * missing / 255); pixels[i + 1] += (byte)(26 * missing / 255); pixels[i + 2] += (byte)(28 * missing / 255); pixels[i + 3] = 255;
                }
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync();
                stream.Seek(0);
                using var file = File.Create(Path.Combine(outDir, $"frame-{t:000}.png"));
                await stream.AsStreamForRead().CopyToAsync(file);
            }
            board.Resume();
        }
        finally { done.TrySetResult(); }
    }

    static Task NextFrames(int count)
    {
        var done = new TaskCompletionSource();
        int n = 0;
        void Tick(object? s, object e)
        {
            if (++n < count) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Tick;
            done.TrySetResult();
        }
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Tick;
        return done.Task;
    }
}
