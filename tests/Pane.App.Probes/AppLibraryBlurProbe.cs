using System.Diagnostics;
using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Hosting;

namespace Pane.Views
{
    public sealed partial class AppLibraryView
    {
        // 每种浮层单独起一个进程，第一轮保留冷启动成本。按下/打开/同帧提交使用同一只单调时钟。
        internal async Task MeasureFrost(string kind, string path, nint window)
        {
            var clock = Stopwatch.StartNew();
            var marks = new List<(int Run, string Phase, double Ms)>();
            int run = 0;
            void Mark(string phase) => marks.Add((run, phase, clock.Elapsed.TotalMilliseconds));
            Controls.RegionFrost.Trace = Mark;
            try
            {
                await Task.Delay(700);
                var tile = tiles.First(t => t.Id == AppLibraryIds.PaneFolder);
                Select(tiles.IndexOf(tile), scroll: true, animate: false);
                await Task.Delay(350);
                var point = tile.Root.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(tile.At.Width / 2, 55));
                Task? recording = null;
                for (run = 0; run < 6; run++)
                {
                    if (run == 5 && Environment.GetEnvironmentVariable("PANE_FROST_FRAMES") is { Length: > 0 } frames)
                    {
                        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        recording = Task.Run(() => RecordFrostFrames(window, frames, ready));
                        await Task.WhenAny(ready.Task, recording);
                        if (recording.IsCompleted) await recording;
                    }
                    clock.Restart();
                    Mark("press");
                    PrepareFrostPress(tile, kind == "menu", point, 1);
                    await Task.Delay(Math.Max(0, 80 - (int)clock.ElapsedMilliseconds));
                    Mark("open");
                    if (kind == "card") OpenFolder(tile.Id);
                    else await OpenMenu(tile, point);
                    while (!marks.Any(m => m.Run == run && m.Phase == "revealed"))
                    {
                        if (clock.ElapsedMilliseconds > 4000) throw new TimeoutException("磨砂未就绪");
                        await Task.Delay(5);
                    }
                    if (!marks.Any(m => m.Run == run && m.Phase == "effect.end")) throw new InvalidOperationException("浮层没有压住测试格子");
                    await Task.Delay(320);
                    if (kind == "card") CloseFolder(); else HideMenu();
                    await Task.Delay(400);
                }
                if (recording != null) await recording;
                foreach (bool menu in new[] { false, true })
                {
                    PrepareFrostPress(tile, menu, point, 1);
                    if (frostPress is null) throw new InvalidOperationException("拖离用例没有启动预拍");
                    var away = new Windows.Foundation.Point(point.X + tile.At.Width + 1, point.Y);
                    if (!menu) press = new(tile, point, false);
                    MovePress(1, away);
                    if (frostPress != null) throw new InvalidOperationException("拖离后仍持有预拍批次");
                    if (drag != null) CancelDrag(render: true);
                    press = null;
                    PrepareFrostPress(tile, menu, point, 1);
                    if (!menu) press = new(tile, point, false);
                    ReleasePress(1, away);
                    await Task.Delay(200);
                    if (openFolder != null || menuFor != null || frostPress != null || cardFrost.Active || menuFrost.Active || cardMenuFrost.Active ||
                        Board.Children.Any(el => Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(el).Opacity == 0))
                        throw new InvalidOperationException("取消后仍有预拍、磨砂层或被藏的格子");
                }
            }
            finally
            {
                Controls.RegionFrost.Trace = null;
                File.WriteAllLines(path, marks.Select(m => FormattableString.Invariant($"{m.Run},{m.Phase},{m.Ms:F3}")));
            }
        }

        // 只录测试面板自己的内容 HWND。BGRA 连续帧和实际采样时间留在调用者的证据目录。
        static void RecordFrostFrames(nint window, string path, TaskCompletionSource ready)
        {
            const int w = 480, h = 340, fps = 60;
            var buffer = new byte[w * h * 4];
            Services.ScreenshotRecordNative.Bounds bounds = default;
            int init = Services.ScreenshotRecordNative.RoInitialize(1);
            Marshal.ThrowExceptionForHR(init);
            try
            {
                Marshal.ThrowExceptionForHR(Services.ScreenshotRecordNative.PaneRecordCaptureOpen(window, bounds, w, h, 0, out var capture));
                try
                {
                    using var raw = File.Create(path);
                    using var times = File.CreateText(path + ".csv");
                    var clock = Stopwatch.StartNew();
                    var first = false;
                    for (int i = 0; i < 90; i++)
                    {
                        while (clock.Elapsed.TotalMilliseconds < i * 1000d / fps) Thread.Sleep(1);
                        int result = Services.ScreenshotRecordNative.PaneRecordRead(capture, buffer, ref bounds);
                        Marshal.ThrowExceptionForHR(result);
                        if (result == 0 && !first) { first = true; ready.TrySetResult(); }
                        raw.Write(buffer);
                        times.WriteLine(FormattableString.Invariant($"{i},{clock.Elapsed.TotalMilliseconds:F3},{result}"));
                    }
                    if (!first) throw new InvalidOperationException("窗口捕获没有返回合成帧");
                }
                finally { Services.ScreenshotRecordNative.PaneRecordCaptureClose(capture); }
            }
            finally { Services.ScreenshotRecordNative.RoUninitialize(); }
        }

        internal async Task ExerciseLibraryOverlays()
        {
            // 内建 Pane 文件夹不依赖这台电脑安装了哪些应用。
            var until = Environment.TickCount64 + 15000;
            while (!tiles.Any(t => t.Id == AppLibraryIds.PaneFolder))
            {
                if (Environment.TickCount64 >= until) throw new TimeoutException("应用库文件夹未就绪");
                await Task.Delay(25);
            }
            var folder = tiles.First(t => t.Id == AppLibraryIds.PaneFolder);
            await OpenMenu(folder, null);
            if (menuFor != folder.Id) throw new InvalidOperationException("操作菜单未打开");
            HideMenu();
            OpenFolder(folder.Id);
            if (openFolder != folder.Id) throw new InvalidOperationException("文件夹未打开");
            CloseFolder();
            if (openFolder != null || menuFor != null) throw new InvalidOperationException("浮层未关闭");
        }
    }
}

namespace Pane.Hosting
{
    public sealed partial class GlassPanel
    {
        // 新的演示面板在首帧提交前由宿主遮住。在同一 UI 回调内移到整个虚拟桌面之外，供 WGC 捕获。
        internal void MoveFrostProbeOffscreen()
        {
            if (!demo || !revealing) throw new InvalidOperationException("需要首次显示的演示面板");
            activeMonitor = null;
            Layout(GetSystemMetrics(76) + GetSystemMetrics(78) + 512, 0);
        }
    }
}

namespace Pane
{
    public sealed partial class App
    {
        [DllImport("user32")] static extern nint GetActiveWindow();
        [DllImport("user32")] static extern bool AttachThreadInput(uint first, uint second, bool attach);
        [DllImport("user32")] static extern bool ScreenToClient(nint window, ref Native.Point point);

        async Task AppLibraryBlurProbe(string handle)
        {
            try
            {
                var kind = Environment.GetEnvironmentVariable("PANE_FROST_KIND");
                var path = Environment.GetEnvironmentVariable("PANE_FROST_TRACE");
                bool drop = kind?.StartsWith("drop:", StringComparison.Ordinal) == true;
                if (drop || kind is "card" or "menu" && !string.IsNullOrEmpty(path))
                {
                    if (!demo || shell != null || clipboardSource != null ||
                        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANE_INSTANCE")) ||
                        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANE_DATA_DIR")))
                        throw new InvalidOperationException("需要隔离的演示实例");
                    var sample = panels[ModuleIds.AppLibrary];
                    bool record = drop || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PANE_FROST_FRAMES"));
                    if (!record) Diagnostics.SetupProbe.RequireHiddenDesktop();
                    Command("show-app-library");
                    if (record) sample.MoveFrostProbeOffscreen();
                    await Until(() => sample.Shown && sample.Settled, "演示面板未就绪");
                    var view = (Views.AppLibraryView)sample.View;
                    string result = "frost=" + kind;
                    if (drop) result = await view.RecordDrop(kind![5..], sample.Input, output);
                    else await view.MeasureFrost(kind!, path!, sample.Input);
                    File.WriteAllText(output + ".app-library-blur-result", result);
                    return;
                }
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (demo || shell != null || clipboardSource != null)
                    throw new InvalidOperationException("需要无全局服务的非演示实例");
                var receiver = (nint)long.Parse(handle);
                var remoteThread = GetWindowThreadProcessId(receiver, out uint remotePid);
                if (remoteThread == 0 || remotePid == Environment.ProcessId || !Native.IsWindowVisible(receiver))
                    throw new InvalidOperationException("需要另一个进程的接收窗口");
                var panel = panels[ModuleIds.AppLibrary];
                var uiThread = GetWindowThreadProcessId(panel.Input, out _);
                // 隐藏桌面没有系统前台。两条测试线程共享桌面内的激活窗口，激活和失焦消息均由 USER32 产生。
                if (!AttachThreadInput(uiThread, remoteThread, true)) throw new InvalidOperationException("连接测试窗口输入队列失败");
                try
                {
                    List<string> results = [];
                    foreach (var click in new[] { false, true })
                    {
                        Command(click ? "hotkey-app-library" : "show-app-library");
                        await Until(() => panel.Shown && panel.Settled, "应用库未展开");
                        SetActiveWindow(panel.Input);
                        await ((Views.AppLibraryView)panel.View).ExerciseLibraryOverlays();
                        if (GetActiveWindow() != panel.Input || !panel.Shown || GetCapture() != 0)
                            throw new InvalidOperationException("内部交互结束后输入窗口未激活或仍持有鼠标捕获");

                        var elapsed = Stopwatch.StartNew();
                        if (click)
                        {
                            // 落点取实际玻璃左边缘外一像素，仍在阴影和接收窗口内。按系统命中结果投递，不移动用户鼠标。
                            var (x,y) = panel.Origin;
                            var point = new Native.Point { X = x - 1, Y = y + 45 };
                            nint hit = PinWindowFromPoint(point);
                            bool intercepted = hit == panel.Input || Native.IsChild(panel.Input, hit);
                            if ((!intercepted && hit != receiver) || !ScreenToClient(hit, ref point))
                                throw new InvalidOperationException("外点没有命中测试窗口");
                            var pos = (nint)((point.Y << 16) | (point.X & 0xffff));
                            SendMessageW(hit, 0x201, 1, pos);
                            SendMessageW(hit, 0x202, 0, pos);
                            if (hit != receiver)
                            {
                                await Task.Delay(350);
                                Native.GetWindowRect(panel.Input, out var rect);
                                throw new InvalidOperationException($"外点命中应用库，面板仍显示={panel.Shown}，输入窗={rect.Right-rect.Left}×{rect.Bottom-rect.Top}");
                            }
                        }
                        else SetActiveWindow(receiver);
                        if (GetActiveWindow() != receiver) throw new InvalidOperationException("接收窗口没有取得激活");
                        await Until(() => !panel.Shown, "失焦未触发收起");
                        if (panel.Settled || !Native.IsWindowVisible(panel.Input) || !Native.IsWindowVisible(panel.Visual))
                            throw new InvalidOperationException("未经过收起过渡");
                        await Until(() => panel.Settled, "收起过渡未结束");
                        if (Native.IsWindowVisible(panel.Input) || Native.IsWindowVisible(panel.Visual) ||
                            !panel.WindowDiagnostics().Contains(";opacity=0;contentOpacity=0;"))
                            throw new InvalidOperationException("收起后窗口可见或透明度未归零");
                        results.Add($"{(click ? "outside-click" : "activation")}={elapsed.ElapsedMilliseconds}ms");
                    }
                    File.WriteAllText(output + ".app-library-blur-result", string.Join(" ", results));
                }
                finally { AttachThreadInput(uiThread, remoteThread, false); }
            }
            catch (Exception e) { File.WriteAllText(output + ".error", e.ToString()); }
        }

        static async Task Until(Func<bool> condition, string failure)
        {
            var until = Environment.TickCount64 + 5000;
            while (!condition())
            {
                if (Environment.TickCount64 >= until) throw new TimeoutException(failure);
                await Task.Delay(10);
            }
        }
    }
}
