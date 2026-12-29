using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views;
using Pane.Views.Controls;

// 录入 Win 组合键（issue 148）和网页搜索站点编辑（issue 147）：隐藏桌面里用真实的录入框和设置窗口。
// 不发系统输入：钩子只核对装上和卸下，组合键直接从钩子回调的入口送进来；按键识别本身由 RecordKeysTests.cpp 覆盖。
namespace Pane.Views.Controls
{
    public sealed partial class HotkeyBox
    {
        internal bool ProbeRecording => recording && armed;
        internal static unsafe void ProbeChord(uint modifiers, uint key)
        {
            delegate* unmanaged[Stdcall]<uint, uint, void> entry = &OnWinChord;
            entry(modifiers, key);
        }
    }
}

namespace Pane.Views
{
    public sealed partial class SettingsView
    {
        internal void ProbeEditEngine(string? keyword) { editingEngine = keyword; revealKey = keyword is null ? null : "engine"; Render(); }
        internal bool ProbeEditing => editingEngine != null;
        internal FrameworkElement ProbePage => Scroller;
        internal IEnumerable<DependencyObject> ProbeTree()
        {
            var queue = new Queue<DependencyObject>([Scroller]);
            while (queue.TryDequeue(out var item))
            {
                yield return item;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) queue.Enqueue(VisualTreeHelper.GetChild(item, i));
            }
        }
    }
}

namespace Pane
{
    public sealed partial class App
    {
        [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern int PaneRecordKeysActive();

        async Task HotkeyRecordProbe(string folder)
        {
            var lines = new List<string>();
            int failed = 0;
            void Check(bool ok, string label) { lines.Add((ok ? "PASS " : "FAIL ") + label); if (!ok) failed++; }
            async Task Until(Func<bool> ready, string what)
            {
                long end = Environment.TickCount64 + 6000;
                while (!ready()) { if (Environment.TickCount64 > end) throw new TimeoutException(what); await Task.Delay(20); }
            }
            async Task Save(FrameworkElement element, string name)
            {
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(element);
                var pixels = await bitmap.GetPixelsAsync();
                var bytes = new byte[pixels.Length];
                using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(pixels)) reader.ReadBytes(bytes);
                // 设置页本身透明，垫上深色底再存，便于看清
                for (int i = 0; i < bytes.Length; i += 4) { int rest = 255 - bytes[i + 3]; for (int c = 0; c < 3; c++) bytes[i + c] = (byte)Math.Min(255, bytes[i + c] + 0x24 * rest / 255); bytes[i + 3] = 255; }
                File.WriteAllBytes(Path.Combine(folder, $"{name}-{bitmap.PixelWidth}x{bitmap.PixelHeight}.bgra"), bytes);
            }
            try
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (!demo || !controlsEnabled) throw new InvalidOperationException("需要隔离的演示实例");
                OpenSettings("hotkeys");
                await Until(() => settings?.View is SettingsView { IsLoaded: true }, "设置窗口没有打开");
                var view = (SettingsView)settings!.View;
                await Until(() => view.ProbeTree().OfType<HotkeyBox>().Any(b => b.Use == HotkeyUse.GlobalRestricted), "没有热键框");
                await Task.Delay(500);
                HotkeyBox Box() => view.ProbeTree().OfType<HotkeyBox>().First(b => b.Use == HotkeyUse.GlobalRestricted && !b.ProbeRecording);
                Check(PaneRecordKeysActive() == 0, "没有录入时不挂钩子");

                // 录到就存、录完卸钩
                var box = Box();
                var seen = new List<Hotkey>();
                box.Validate = _ => null;
                box.Changed += (_, key) => seen.Add(key);
                box.Record();
                await Until(() => box.ProbeRecording && PaneRecordKeysActive() == 1, "录入时没有挂上钩子");
                HotkeyBox.ProbeChord(8, 'D');
                await Until(() => seen.Count == 1, "没有录到 Win+D");
                Check(seen[0] == new Hotkey(KeyModifiers.Win, 'D') && box.Value == seen[0], "录到 Win+D");
                Check(!box.ProbeRecording && PaneRecordKeysActive() == 0, "录完马上卸掉钩子");
                HotkeyBox.ProbeChord(8, 'K');
                await Task.Delay(100);
                Check(seen.Count == 1, "没在录入时收到的组合键不起作用");

                // 被校验拒绝：留在录入状态，可以再按
                await Task.Delay(1200);
                box = Box();
                bool allow = false;
                box.Validate = _ => allow ? null : "已占用";
                seen.Clear();
                box.Changed += (_, key) => seen.Add(key);
                box.Record();
                await Until(() => box.ProbeRecording, "没有进入录入");
                HotkeyBox.ProbeChord(12, 'S');
                await Task.Delay(100);
                Check(seen.Count == 0 && box.ProbeRecording && PaneRecordKeysActive() == 1, "校验不通过时继续录入");
                allow = true;
                HotkeyBox.ProbeChord(12, 'S');
                await Until(() => seen.Count == 1, "没有录到 Win+Shift+S");
                Check(seen[0] == new Hotkey(KeyModifiers.Win | KeyModifiers.Shift, 'S'), "录到 Win+Shift+S");

                // 录入中换页：框被拿掉，钩子也要卸
                await Task.Delay(1200);
                box = Box();
                box.Record();
                await Until(() => box.ProbeRecording && PaneRecordKeysActive() == 1, "没有进入录入");
                view.ShowSection("launcher");
                await Until(() => PaneRecordKeysActive() == 0, "换页后钩子没有卸");
                Check(true, "录入中换页会卸掉钩子");

                // 编辑搜索站点：先看表单，再改名、改关键字
                await Task.Delay(600);
                Store.Save(Store.Current with { Launcher = Store.Current.Launcher with { DefaultEngine = "g" } });
                view.ProbeEditEngine("g");
                TextBox[] Fields() => [.. view.ProbeTree().OfType<TextBox>().Where(t => t.PlaceholderText == Pane.Localization.Strings.Common_Name || t.PlaceholderText == Pane.Localization.Strings.Settings_Launcher_EngineKeyword || t.PlaceholderText == Pane.Localization.Strings.Settings_Launcher_EngineAddress)];
                await Until(() => Fields().Length == 3, "没有编辑表单");
                await Task.Delay(700);
                var fields = Fields();
                Check(fields[0].Text == "Google" && fields[1].Text == "g" && fields[2].Text == "https://www.google.com/search?q={query}", "表单带入原来的名称、关键字和地址");
                await Save(view.ProbePage, "engine-edit");
                void Press(string text)
                {
                    var label = view.ProbeTree().OfType<TextBlock>().Last(t => t.Text == text);
                    DependencyObject? node = label;
                    while (node is not null and not Button) node = VisualTreeHelper.GetParent(node);
                    var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer((Button)node!);
                    ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                }
                fields[1].Text = "bd";
                Press(Pane.Localization.Strings.Common_Save);
                await Task.Delay(100);
                Check(view.ProbeEditing && Store.Current.Launcher.SearchEngines.Any(e => e.Keyword == "g"), "关键字和别的站点重复时不保存");
                fields[0].Text = "谷歌"; fields[1].Text = "gg";
                Press(Pane.Localization.Strings.Common_Save);
                await Until(() => !view.ProbeEditing, "保存后表单没有收起");
                await Task.Delay(700);
                var l = Store.Current.Launcher;
                Check(l.SearchEngines[1] == new SearchEngine("谷歌", "gg", "https://www.google.com/search?q={query}") && l.DefaultEngine == "gg" && l.SearchEngines.Length == 5, "保存后原位更新，默认站点跟着改");
                Check(view.ProbeTree().OfType<TextBlock>().Any(t => t.Text == "谷歌"), "列表显示新名称");
                await Save(view.ProbePage, "engine-saved");
                view.ProbeEditEngine("bd");
                await Until(() => Fields().Length == 3, "没有编辑表单");
                await Task.Delay(700);
                Press(Pane.Localization.Strings.Common_Cancel);
                await Until(() => !view.ProbeEditing, "取消后表单没有收起");
                Check(Store.Current.Launcher.SearchEngines.Any(e => e.Keyword == "bd" && e.Name == "百度"), "取消不改动");

                // 应用库分区里也有「用 Pane 替换开始菜单」（issue 152）
                Store.Save(Store.Current with { Launcher = Store.Current.Launcher with { StartKey = true, StartTarget = StartTarget.AppLibrary } });
                view.ShowSection("applibrary");
                await Task.Delay(800);
                Check(view.ProbeTree().OfType<TextBlock>().Any(t => t.Text == Pane.Localization.Strings.Settings_Hotkeys_StartKeyPane) &&
                    view.ProbeTree().OfType<TextBlock>().Any(t => t.Text == Pane.Localization.Strings.Settings_Hotkeys_StartTarget), "应用库分区有 Win 键选项");
                await Save(view.ProbePage, "library");
                lines.Add($"checks={lines.Count} failed={failed} systemInput=0");
            }
            catch (Exception e) { failed++; lines.Add("FAIL " + e); }
            File.WriteAllLines(output + ".hotkey-record-result", lines);
        }
    }
}
