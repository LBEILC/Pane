// 设置窗口：「能力」页拨开关的演示回放与录帧（设计负责人，PANE-110，只在演示模式 PANE_DEMO=1 生效）。
//   PANE_DESIGN_MODULES_PLAY=步骤,步骤,…   打开约 1.5 秒后依次执行，每步间隔 PANE_DESIGN_MODULES_GAP 毫秒（默认 1400）：
//       能力 Id（如 launcher）   等于点了这张卡片的开关
//       confirm / cancel         点停用确认行里的「停用并恢复」（Pane 云是「停用」）/「取消」
//       fail:能力 Id             假装这块启动失败（出错行）；restart:能力 Id 假装要重启才生效（待重启行）；ok:能力 Id 恢复真实状态
//   PANE_DESIGN_MODULES_OUT=目录           每帧记下页面是否被整页重建、导航有没有没上色的项，写进 modules-frames.tsv；
//                                           每步之后按 0 / 120 / 280 / 450 / 800 毫秒截下整个设置视图（RenderTargetBitmap，不截桌面）；播完写 modules-done
// 例：PANE_DESIGN_OPEN=settings PANE_DESIGN_SETTINGS=modules PANE_DESIGN_MODULES_PLAY=ai,ai,launcher,launcher
// 停用确认要配合 PANE_DESIGN_WINV=on（剪贴板替换着 Win+V）或 PANE_DESIGN_ACCOUNT=year（Pane 云已登录）。
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // 演示用的假状态（出错 / 待重启），只有回放会写；「能力」页取状态时优先用它
    readonly Dictionary<string, ModuleState> designModuleStates = [];

    void DesignModulesPreview()
    {
        if (Environment.GetEnvironmentVariable("PANE_DEMO") != "1" || Environment.GetEnvironmentVariable("PANE_DESIGN_MODULES_PLAY") is not { Length: > 0 } spec) return;
        var steps = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int gap = int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_MODULES_GAP"), out var g) && g > 0 ? g : 1400;
        var outDir = Environment.GetEnvironmentVariable("PANE_DESIGN_MODULES_OUT");
        async void Play(object s, RoutedEventArgs e)
        {
            Loaded -= Play;
            await Task.Delay(1500);
            var log = new List<string> { "ms\tstep\tbody\trebuilds\tnav\tnavUncolored\tcards" };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string step = "start";
            object? lastFirst = Body.Children.FirstOrDefault();
            int rebuilds = 0;
            void Frame(object? sender, object args)
            {
                try
                {
                    // 正文第一块换了对象 = 整页重建过一次
                    var first = Body.Children.FirstOrDefault();
                    if (!ReferenceEquals(first, lastFirst)) { rebuilds++; lastFirst = first; }
                    int uncolored = navItems.Count(i => i.Children[0] is StackPanel row && row.Children[1] is TextBlock t
                        && !ReferenceEquals(t.Foreground, LabelProto.Foreground) && !ReferenceEquals(t.Foreground, SmallProto.Foreground));
                    log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\t{step}\t{RuntimeHelpers.GetHashCode(first ?? this):x}\t{rebuilds}\t{navItems.Count}\t{uncolored}\t{Switches().Count()}");
                }
                catch (Exception error) { log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\t{step}\terror {error.GetType().Name} {error.Message}"); }
            }
            if (outDir != null)
            {
                Directory.CreateDirectory(outDir);
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Frame;
                await Snap(outDir, "00-start");
            }
            for (int i = 0; i < steps.Length; i++)
            {
                step = steps[i];
                log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\t>> {step}");
                var started = clock.Elapsed.TotalMilliseconds;
                bool done = Act(step);
                if (!done) log.Add($"{clock.Elapsed.TotalMilliseconds:F1}\t!! {step} 没找到要点的控件");   // 不翻译：演示日志
                if (outDir != null)
                {
                    File.WriteAllLines(Path.Combine(outDir, "modules-frames.tsv"), log);
                    foreach (var at in new[] { 0, 120, 280, 450, 800 })
                    {
                        var wait = started + at - clock.Elapsed.TotalMilliseconds;
                        if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                        await Snap(outDir, $"{i + 1:00}-{step.Replace(':', '_')}-{at:000}");
                    }
                }
                var rest = started + gap - clock.Elapsed.TotalMilliseconds;
                if (rest > 0) await Task.Delay(TimeSpan.FromMilliseconds(rest));
            }
            if (outDir == null) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
            File.WriteAllLines(Path.Combine(outDir, "modules-frames.tsv"), log);
            File.WriteAllText(Path.Combine(outDir, "modules-done"), "");
        }
        Loaded += Play;
    }

    IEnumerable<PaneSwitch> Switches() => Descendants(Body).OfType<PaneSwitch>();

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    // 执行一步：点开关、点按钮，或者换上假状态并照能力状态变化处理
    bool Act(string step)
    {
        if (step.Split(':') is [var kind, var id] && app.Modules.Modules.Any(m => m.Id == id))
        {
            var real = app.Modules.StateOf(id);
            if (kind == "fail") designModuleStates[id] = real with { Enabled = true, Status = ModuleStatus.Failed, Problem = "演示：鼠标钩子没装上，可以稍后重试" }; // 不翻译：演示数据
            else if (kind == "restart") designModuleStates[id] = real with { Status = ModuleStatus.RestartPending, Problem = null };
            else designModuleStates.Remove(id);
            OnModulesChanged(null, id);
            return true;
        }
        if (step is "confirm" or "cancel")
        {
            var labels = step == "cancel" ? new[] { Strings.Common_Cancel } : new[] { Strings.Module_DisableAndRestore, Strings.Common_Disable };
            var button = Descendants(Body).OfType<Button>().FirstOrDefault(b => b.Content is StackPanel p && p.Children.LastOrDefault() is TextBlock t && labels.Contains(t.Text));
            if (button is null) return false;
            new ButtonAutomationPeer(button).Invoke();
            return true;
        }
        var info = app.Modules.Modules.FirstOrDefault(m => m.Id == step);
        if (info is null) return false;
        var name = string.Format(Strings.Module_Enable, (object?)ModuleCopy(info.Id).Name);
        var toggle = Switches().FirstOrDefault(t => AutomationProperties.GetName(t) == name);
        if (toggle is null) return false;
        toggle.Click();
        return true;
    }

    // 截下整个设置视图（导航 + 正文）；视图本身透明（玻璃在宿主窗口上），垫一层深色底看得清字
    async Task Snap(string outDir, string name)
    {
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(this);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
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
            using var file = File.Create(Path.Combine(outDir, name + ".png"));
            await stream.AsStreamForRead().CopyToAsync(file);
        }
        catch (Exception error) { File.AppendAllText(Path.Combine(outDir, "snap-errors.txt"), name + " " + error + Environment.NewLine); }
    }
}
