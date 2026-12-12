using System.Diagnostics;
using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views;
using Pane.Views.Screenshot;

namespace Pane.Hosting
{
    public sealed partial class GlassPanel
    {
        [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
        [DllImport("user32")] static extern nint GetWindow(nint hwnd, uint command);
        [DllImport("user32")] static extern bool GetWindowDisplayAffinity(nint hwnd, out uint value);
        [DllImport("dwmapi")] static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
        [DllImport("dwmapi")] static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out Point size);
        [DllImport("dwmapi")] static extern int DwmUnregisterThumbnail(nint thumbnail);

        internal static void CheckWriteOnlyAttributes(bool taskbar)
        {
            List<(nint Window,int Attribute)> policy = [];
            int Record(nint hwnd,int attribute,ref int value,int size)
            {
                if (attribute is 3 or 7 or 10 or 11)
                {
                    if (value != 1 || size != sizeof(int)) throw new InvalidOperationException("DWM BOOL");
                    policy.Add((hwnd,attribute));
                }
                return 0;
            }
            WindowPair.ConfigureDwm(22000,1,2,Record,taskbar);
            (nint,int)[] expected = taskbar ? [(1,3),(1,11),(2,3),(2,11),(2,10),(2,7)] : [(1,3),(2,3)];
            if (!policy.SequenceEqual(expected)) throw new InvalidOperationException("双窗速览和过渡属性");
        }

        internal async Task CheckPresentation(bool taskbar)
        {
            const nint app = 0x40000, tool = 0x80, layered = 0x80000;
            void Require(bool condition, string detail)
            {
                if (!condition) throw new InvalidOperationException($"{view.GetType().Name}: {detail}");
            }
            void Check(bool visible, bool minimized = false, bool cloaked = false, uint affinity = 0)
            {
                Require(Native.IsWindowVisible(Input) == visible && Native.IsWindowVisible(Visual) == (visible && !minimized), "双窗可见性");
                Require(IsIconic(Input) == minimized, "最小化状态");
                Require(((GetWindowLongPtrW(Input,-20) ^ GetWindowLongPtrW(Visual,-20)) & 8) == 0, "双窗置顶状态");
                foreach (var hwnd in new[] { Input, Visual })
                {
                    nint style = GetWindowLongPtrW(hwnd, -20);
                    bool button = hwnd == Input && taskbar;
                    Require(((style & app) != 0) == button && ((style & tool) != 0) == !button && (style & layered) != 0, "任务栏与分层样式");
                    Require(GetWindow(hwnd, 4) == (hwnd == Input && !taskbar ? Visual : 0), "owner");
                    Require(DwmGetWindowAttribute(hwnd, 14, out int cloak, 4) == 0 && ((cloak & 1) != 0) == cloaked, $"Cloaked={cloak}");
                    Require(GetWindowDisplayAffinity(hwnd, out uint actual) && actual == affinity, $"Affinity={actual}");
                    foreach (var (attribute, expected) in new[] { (3, 1), (11, taskbar ? 1 : 0), (7, button ? 1 : 0), (10, button ? 1 : 0) })
                    {
                        int hr = DwmGetWindowAttribute(hwnd, attribute, out int value, 4);
                        // SDK 把这些属性列为只写；支持读回的系统必须匹配，否则独立验证 DWM 是否接受自定义位图。
                        Require(hr == unchecked((int)0x80070057) || (hr == 0 && value == expected), $"DWM {attribute}: 0x{hr:X8}/{value}");
                    }
                }
                Require(ReadWindowOpacity(Input) == ReadWindowOpacity(Visual), "玻璃与内容透明度");
            }
            Check(true);
            Require((SendPreviewBitmap(1, 1, [0, 0, 0, 0], true) == 0) == taskbar, "DWM 接受速览位图的目标 HWND");
            if (taskbar)
            {
                await SupplyThumbnail(160, 100);
                Require(thumbnailSupplied, "DWM 应接受当前视图生成的缩略图");
                Marshal.ThrowExceptionForHR(DwmRegisterThumbnail(Visual, Input, out var thumbnail));
                try
                {
                    Marshal.ThrowExceptionForHR(DwmQueryThumbnailSourceSize(thumbnail, out var size));
                    Native.GetWindowRect(Input, out var rect);
                    Require(size.X > 0 && size.Y > 0 && size.X < rect.Right - rect.Left, $"DWM 仍在取样原尺寸内容 HWND ({size.X}×{size.Y})");
                }
                finally { DwmUnregisterThumbnail(thumbnail); }
                foreach (bool on in new[]{false,true})
                {
                    windows.SetTopmost(on);
                    Require(((GetWindowLongPtrW(Input,-20) & 8) != 0) == on, "任务栏窗口置顶切换");
                    Check(true);
                }
            }
            windows.Cloak(true);
            try { Check(true, cloaked: true); }
            finally { windows.Cloak(false); }
            Require(SetCaptureExclusion(true), "设置截图排除");
            try { Check(true, affinity: 0x11); }
            finally { Require(SetCaptureExclusion(false), "释放截图排除"); }
            if (taskbar)
            {
                windows.Minimize();
                Check(true, minimized: true);
                windows.Restore();
            }
            windows.Hide();
            Check(false);
            windows.Show(!settingsWindow || demo);
            Check(true);
        }

        internal async Task CheckResize()
        {
            Native.GetWindowRect(Input, out var from);
            Native.SetWindowPos(Input, 0, from.Left + 24, from.Top + 16, from.Right - from.Left + 60, from.Bottom - from.Top + 40, 0x14);
            int frames = 0;
            var end = Environment.TickCount64 + 5000;
            while (deferFrames != 0 || rectAnimating)
            {
                if (Environment.TickCount64 > end) throw new TimeoutException("调整尺寸");
                if (rectAnimating)
                {
                    Native.GetWindowRect(Input,out var input);
                    Native.GetWindowRect(Visual,out var visual);
                    int margin = (int)(48 * dpi);
                    if (input.Left - visual.Left != margin || input.Top - visual.Top != margin ||
                        visual.Right - input.Right != margin || visual.Bottom - input.Bottom != (int)(112 * dpi) - margin)
                        throw new InvalidOperationException("调整尺寸时玻璃与内容分离");
                    frames++;
                }
                await Task.Delay(10);
            }
            Native.GetWindowRect(Input,out var final);
            if (frames == 0 || final.Left != from.Left + 24 || final.Right != from.Right + 84) throw new InvalidOperationException("调整尺寸未到达目标");
        }

        // 独立于 UI 线程，按 60 Hz 读取 USER32 对两扇窗生效的 alpha。此处不读取屏幕像素。
        internal async Task<string> SampleFade(Action change, bool shown, string phase)
        {
            var samples = new List<(float Glass, float Content)>();
            using var stop = new CancellationTokenSource();
            using var ready = new ManualResetEventSlim();
            var reader = Task.Factory.StartNew(() =>
            {
                var clock = Stopwatch.StartNew();
                long frequency = Stopwatch.Frequency;
                do
                {
                    samples.Add((ReadWindowOpacity(Visual), ReadWindowOpacity(Input)));
                    ready.Set();
                    long next = (clock.ElapsedTicks * 60 / frequency + 1) * frequency / 60;
                    while (clock.ElapsedTicks < next && !stop.IsCancellationRequested) Thread.Sleep(1);
                } while (!stop.IsCancellationRequested);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            ready.Wait();
            try
            {
                change();
                var end = Environment.TickCount64 + 5000;
                while (!Settled)
                {
                    if (Environment.TickCount64 >= end) throw new TimeoutException(phase);
                    await Task.Delay(8);
                }
                await Task.Delay(40);
            }
            finally { stop.Cancel(); await reader; }
            int consecutive = 0, longest = 0;
            foreach (var frame in samples)
            {
                consecutive = frame.Glass != frame.Content ? consecutive + 1 : 0;
                longest = Math.Max(longest, consecutive);
            }
            int target = shown ? 1 : 0;
            if (longest > 1 || !samples.Any(f => f.Glass is > 0 and < 1) || samples[^1] != (target, target) || Shown != shown)
                throw new InvalidOperationException($"{phase}: {string.Join(' ', samples)}");
            return $"{phase}={samples.Count} samples, unequal={samples.Count(f => f.Glass != f.Content)}, longest={longest}";
        }
    }
}

namespace Pane
{
    public sealed partial class App
    {
        async Task TaskbarPeekProbe()
        {
            try
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (!demo || shell != null || clipboardSource != null) throw new InvalidOperationException("需要隔离演示实例");
                List<string> lines = [];
                GlassPanel.CheckWriteOnlyAttributes(false);
                GlassPanel.CheckWriteOnlyAttributes(true);
                async Task Inspect(string name, GlassPanel panel, bool taskbar)
                {
                    if (!panel.Shown) panel.Show(activate: false);
                    await Until(() => panel.Settled, name);
                    if (name == "Settings") await panel.CheckResize();
                    await panel.CheckPresentation(taskbar);
                    panel.HideImmediately();
                    if (Native.IsWindowVisible(panel.Input) || Native.IsWindowVisible(panel.Visual)) throw new InvalidOperationException(name + " 收起");
                    lines.Add(name);
                }
                Command("show-settings");
                await Inspect("Settings", settings!, true);
                ShowFiles("", null); ShowTranslate(null); ShowChat(null, null); ShowRename([], 0);
                ShowTimer(); DesignMemo("new"); ShowWords("fixture", null, false); DesignOcrResult();
                string image = Path.Combine(AppContext.BaseDirectory, "Assets", "Engines", "bing.png");
                ShowImage(new("fixture", ClipKind.Image, null, null, new(image), 32, 32, "", null, DateTimeOffset.Now, false, image), null, false);
                foreach (var id in Enum.GetValues<SecondaryId>().Where(id => id != SecondaryId.Reminder))
                    await Inspect(id.ToString(), secondaries[id], true);
                ShowReminder();
                await Inspect("Reminder", secondaries[SecondaryId.Reminder], false);
                ShowTrayMenu("180,180");
                FolderJump ??= new DesignData.FolderJumpSample();
                ShowFolderJump(new(0, 180, 180));
                EnsureDialogBar();
                var pin = PinScreenshot(new ScreenshotImage(32, 32, new byte[32 * 32 * 4]), new(180, 180, 32, 32))!;
                if ((GetWindowLongW(pins.Single().Handle,-20) & 0x40080) != 0x80) throw new InvalidOperationException("贴图任务栏样式");
                ShowPinMenu(pin, 180, 180);
                foreach (var (id, panel) in panels.ToArray()) await Inspect(id, panel, false);
                await Inspect("GestureHint", gestures!.Panel, false);
                async Task Standalone(IPanelView view, GlassPanel floating, bool taskbar)
                {
                    using var owned = floating;
                    // 用产品工厂建窗，夹具自己推进计时，不启动采集或安装服务。
                    var timer = queue.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(8);
                    timer.Tick += (_, _) => floating.Tick();
                    timer.Start();
                    try { await Inspect(view.GetType().Name, floating, taskbar); }
                    finally { timer.Stop(); }
                }
                foreach (var view in new IPanelView[] { new LongShotView(), new RecordBarView(), new RecordResultView(), new DelayBarView() })
                    await Standalone(view, FloatingPanel("Fixture", view), false);
                foreach (bool uninstall in new[]{false,true})
                {
                    var service = new DesignData.SetupSample(uninstall ? "u-ask" : "fresh");
                    IPanelView view = uninstall ? new UninstallView(service) : new SetupView(service);
                    await Standalone(view, SetupHost.CreatePanel(uninstall, view, Glass), true);
                }
                var launcher = panels["launcher"];
                lines.Add(await launcher.SampleFade(() => launcher.Show(activate:false), true, "show"));
                lines.Add(await launcher.SampleFade(launcher.Hide, false, "hide"));
                launcher.Show(activate:false);
                await Until(() => launcher.Settled, "重新显示");
                launcher.Hide();
                await Task.Delay(50);
                lines.Add(await launcher.SampleFade(() => launcher.Show(activate:false), true, "reverse"));
                launcher.SimulateNonDemoBlur = true;
                try { lines.Add(await launcher.SampleFade(() => SendMessageW(launcher.Input, 6, 0, 0), false, "blur")); }
                finally { launcher.SimulateNonDemoBlur = false; }
                File.WriteAllLines(output + ".peek-result", lines);
            }
            catch (Exception e) { File.WriteAllText(output + ".error", e.ToString()); }
        }
    }
}
