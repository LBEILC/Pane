using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views;

// 启动器 AI / 翻译卡片的 Ctrl+C（issue 145）：在隐藏桌面里给真实的启动器面板投按键消息，走完整的 PreviewKeyDown 路径。
// 固定源文、假译文；复制结果由假输出记下，输入框自带的复制在写剪贴板之前拦下，全程不读写系统剪贴板。
namespace Pane.Hosting
{
    public sealed partial class GlassPanel
    {
        // 走真实的激活和焦点路径，应用其余部分仍用演示数据
        internal GlassPanel(LauncherView view, GlassParameters glass) : this("Pane 145", view, view, glass)
        {
            demo = false;
            windows.SetPassive(false);
        }
    }
}

namespace Pane.Views
{
    public sealed partial class LauncherView
    {
        internal TextBox ProbeInput => Input;
        internal Controls.AiCard ProbeCard => Card;
        internal bool ProbeCardOpen => aiMode;
        internal bool ProbeSelect(string id)
        {
            int i = rows.FindIndex(r => r.Item.Id == id);
            if (i >= 0) Select(i);
            return i >= 0;
        }
        internal bool ProbeSelectFile()
        {
            int i = rows.FindIndex(IsFileRow);
            if (i >= 0) Select(i);
            return i >= 0;
        }
        internal string ProbeRows => string.Join(",", rows.Select(r => r.Item.Id));
    }
}

namespace Pane
{
    public sealed partial class App
    {
        sealed class CopyRecorder : ISelectionActions
        {
            public readonly List<string> Copied = [], Files = [];
            public Task CopyAsync(string text, CancellationToken token) { Copied.Add(text); return Task.CompletedTask; }
            public Task SearchWebAsync(string text, CancellationToken token) => Task.CompletedTask;
            public Task ReplaceSelectionAsync(string text, nint window, CancellationToken token) => Task.CompletedTask;
            public Task CopyFilesAsync(IReadOnlyList<string> paths, CancellationToken token) { Files.AddRange(paths); return Task.CompletedTask; }
            public Task SendKeysAsync(IReadOnlyList<Hotkey> keys, nint window, CancellationToken token) => Task.CompletedTask;
            public Task OpenCustomAsync(SuperCustomAction action, SuperActionContext context, CancellationToken token) => Task.CompletedTask;
        }

        // 只记下查询条件；分类数量一直说没算好，让文件窗口反复来要
        sealed class FolderRecorder : IFileSearch
        {
            public readonly List<FileQuery> Asked = [];
            public Task<FilePage> SearchAsync(FileQuery query, int offset, int count, CancellationToken token) { Asked.Add(query); return Task.FromResult(new FilePage([], 0, null)); }
            public Task<FilePreview> PreviewAsync(FileHit hit, CancellationToken token) => Task.FromResult(new FilePreview());
            public Task OpenAsync(string path, CancellationToken token) => Task.CompletedTask;
            public Task RevealAsync(string path, CancellationToken token) => Task.CompletedTask;
        }

        [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);
        [DllImport("user32.dll")] static extern bool SetKeyboardState(byte[] state);

        async Task LauncherCopyProbe()
        {
            var lines = new List<string>();
            int failed = 0;
            void Check(bool ok, string label) { lines.Add((ok ? "PASS " : "FAIL ") + label); if (!ok) failed++; }
            try
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (!demo || !controlsEnabled || clipboardSource != null || Translator is not Pane.DesignData.TranslationSample)
                    throw new InvalidOperationException("需要隔离的演示实例和假翻译");
                const string source = "Export settings", translated = "导出设置";
                var output = new CopyRecorder();
                var view = new LauncherView(new Pane.DesignData.LauncherSampleSearch(), new Pane.DesignData.AiSample(), output,
                    new Pane.DesignData.LauncherAttachmentActionsSample(), new Pane.DesignData.ClipboardSample());
                using var panel = new GlassPanel(view, Glass) { Placement = PanelPlacement.UpperCenter };
                panel.TickRequested += WakeFrames;
                var input = view.ProbeInput;
                var typed = new List<string>();   // 输入框自带的复制：只记下，不写剪贴板
                input.CopyingToClipboard += (_, e) => { typed.Add(input.SelectedText); e.Handled = true; };

                async Task Until(Func<bool> ready, string what)
                {
                    long end = Environment.TickCount64 + 6000;
                    while (!ready()) { if (Environment.TickCount64 > end) throw new TimeoutException($"{what}；行：{view.ProbeRows}"); await Task.Delay(20); }
                }
                async Task Key(int key, params int[] modifiers)
                {
                    nint focus = Native.GetFocus();
                    if (focus == 0 || !Native.IsChild(panel.Input, focus)) throw new InvalidOperationException("键盘焦点不在启动器");
                    var old = new byte[256];
                    GetKeyboardState(old);
                    var down = (byte[])old.Clone();
                    foreach (int m in (int[])[0x10, 0x11, 0x12]) down[m] = 0;
                    foreach (int m in modifiers) down[m] = 0x80;
                    try
                    {
                        // 只改本线程的键盘状态，不产生系统输入
                        SetKeyboardState(down);
                        SendMessageW(focus, 0x100, key, 1);
                        SendMessageW(focus, 0x101, key, unchecked((nint)0xC0000001));
                    }
                    finally { SetKeyboardState(old); }
                    await Task.Delay(40);
                }
                async Task Reopen()
                {
                    if (panel.Shown) { panel.Hide(); await Task.Delay(250); panel.Tick(); }
                    panel.Show(true);
                    await Until(() => input.FocusState != Microsoft.UI.Xaml.FocusState.Unfocused, "输入框没有焦点");
                    await Task.Delay(120);
                }
                async Task Open(string id)
                {
                    await Until(() => view.ProbeSelect(id), "没有这一行 " + id);
                    await Key(0x0D);
                    await Until(() => view.ProbeCardOpen && view.ProbeCard.IsDone, "卡片没有完成 " + id);
                }
                // 按 Ctrl+C，返回（卡片复制了什么，输入框复制了什么）
                async Task<(string? Card, string? Input)> Copy()
                {
                    output.Copied.Clear(); typed.Clear();
                    await Key('C', 0x11);
                    return (output.Copied.LastOrDefault(), typed.LastOrDefault());
                }
                void Keep(KeepInputMode mode) => Store.Save(Store.Current with { Launcher = Store.Current.Launcher with { KeepInput = mode, AutoAttachSeconds = 0 } });

                foreach (var mode in (KeepInputMode[])[KeepInputMode.OneMinute, KeepInputMode.Always])
                {
                    Keep(mode);
                    await Reopen();
                    input.Text = source;
                    await Reopen();
                    Check(input.Text == source && input.SelectionLength == source.Length, $"{mode}：重开后保留输入并全选");
                    await Open("act:ai:translate");
                    Check(view.ProbeCard.Result == translated, $"{mode}：卡片是假译文");
                    var copy = await Copy();
                    Check(copy == (translated, null), $"{mode}：直接按 Ctrl+C 复制译文（卡片={copy.Card ?? "无"}，输入框={copy.Input ?? "无"}）");
                    copy = await Copy();
                    Check(copy == (translated, null), $"{mode}：再按一次仍复制译文");
                    await Key('R', 0x11);
                    Check(view.ProbeCardOpen && !view.ProbeCard.IsDone, $"{mode}：Ctrl+R 重新生成");
                    await Until(() => view.ProbeCard.IsDone, "重新生成没有完成");
                    copy = await Copy();
                    Check(copy == (translated, null), $"{mode}：重新生成后 Ctrl+C 复制译文");
                    // 有意选中：键盘全选、键盘选一段、代码（等同鼠标）选一段
                    await Key('A', 0x11);
                    copy = await Copy();
                    Check(copy == (null, source), $"{mode}：按 Ctrl+A 全选后复制所选文字（卡片={copy.Card ?? "无"}，输入框={copy.Input ?? "无"}）");
                    input.Select(0, 6);
                    await Task.Delay(40);
                    copy = await Copy();
                    Check(copy == (null, "Export"), $"{mode}：选中一段后复制这一段");
                    input.Select(source.Length, 0);
                    await Task.Delay(40);
                    copy = await Copy();
                    Check(copy == (translated, null), $"{mode}：取消选中后复制译文");

                    // 重开后先有意选中一段，再进卡片
                    await Reopen();
                    input.Select(0, 6);
                    await Open("act:ai:translate");
                    copy = await Copy();
                    Check(copy == (null, "Export"), $"{mode}：进卡片前选中的一段仍复制这一段");
                    await Reopen();
                    await Key('A', 0x11);
                    await Open("act:ai:translate");
                    copy = await Copy();
                    Check(copy == (null, source), $"{mode}：进卡片前按 Ctrl+A 全选仍复制所选文字");

                    // Esc 回列表：保留的文字仍是全选，打字直接替换
                    await Reopen();
                    await Open("act:ai:translate");
                    await Key(0x1B);
                    Check(!view.ProbeCardOpen && input.Text == source && input.SelectionLength == source.Length, $"{mode}：Esc 回列表，仍是全选");
                    await Open("act:ai:translate");
                    SendMessageW(Native.GetFocus(), 0x102, 'z', 1);
                    await Task.Delay(80);
                    Check(!view.ProbeCardOpen && input.Text == "z", $"{mode}：卡片里打字替换保留的文字并回到列表");
                }

                // 其他卡片：同样的保留输入
                foreach (var id in (string[])["act:ai:summary", "act:ai:ask"])
                {
                    input.Text = source;
                    await Reopen();
                    await Open(id);
                    var copy = await Copy();
                    Check(copy.Card is { Length: > 0 } text && text == view.ProbeCard.Result && copy.Input is null, $"{id}：Ctrl+C 复制结果");
                    await Key('R', 0x11);
                    Check(!view.ProbeCard.IsDone, $"{id}：Ctrl+R 重新生成");
                    await Until(() => view.ProbeCard.IsDone, "重新生成没有完成");
                }

                // 列表里的文件行（PANE-31）：重开后自动全选同样不算选中文字
                input.Text = "报价模板";
                await Reopen();
                Check(input.Text == "报价模板" && input.SelectionLength == 4, "文件行：重开后保留输入并全选");
                await Until(() => view.ProbeSelectFile(), "没有文件行");
                output.Files.Clear(); typed.Clear();
                await Key('C', 0x11);
                Check(output.Files is [var copied] && copied.EndsWith("报价模板", StringComparison.Ordinal) && typed.Count == 0, $"文件行：直接按 Ctrl+C 复制文件（文件 {output.Files.Count}，输入框 {typed.Count}）");
                await Reopen();
                await Until(() => view.ProbeSelectFile(), "没有文件行");
                output.Files.Clear(); typed.Clear();
                await Key('A', 0x11);
                await Key('C', 0x11);
                Check(output.Files.Count == 0 && typed is ["报价模板"], "文件行：按 Ctrl+A 后复制的是文字");

                // 不保留输入
                Keep(KeepInputMode.Clear);
                await Reopen();
                Check(input.Text.Length == 0, "Clear：重开后清空");
                input.Text = source;
                input.SelectionStart = source.Length;
                await Open("act:ai:translate");
                var plain = await Copy();
                Check(plain == (translated, null), "Clear：Ctrl+C 复制译文");
                input.Select(0, 6);
                await Task.Delay(40);
                plain = await Copy();
                Check(plain == (null, "Export"), "Clear：选中一段后复制这一段");
                await Key('R', 0x11);
                Check(!view.ProbeCard.IsDone, "Clear：Ctrl+R 重新生成");

                // 当前目录（issue 126）：每次呼出都让宿主重读；文件窗口一次搜索的各次查询带同一个目录
                int opened = 0;
                view.Opening += _ => opened++;
                await Reopen();
                await Reopen();
                Check(opened == 2, "每次呼出启动器都通知宿主读当前目录");
                panel.Hide();
                var files = new FolderRecorder();
                using (var window = new FilesView(files, output))
                {
                    async Task Asked(int count) { long end = Environment.TickCount64 + 6000; while (files.Asked.Count < count) { if (Environment.TickCount64 > end) throw new TimeoutException("文件窗口没有查询"); await Task.Delay(20); } }
                    async Task<string?> Slow() { await Task.Delay(30); return @"D:\图片"; }
                    window.Open("报价", null, near: Slow());
                    await Asked(3);
                    Check(files.Asked.All(q => q.Near == @"D:\图片"), "文件窗口等到当前目录，各次查询带同一个");
                    files.Asked.Clear();
                    window.Open("报价", null, near: new TaskCompletionSource<string?>().Task);
                    await Asked(1);
                    Check(files.Asked[0].Near is null, "当前目录读不出来时照常搜索");
                    files.Asked.Clear();
                    window.Open("报价", null);
                    await Asked(1);
                    Check(files.Asked[0].Near is null, "再打开时不沿用上次的目录");
                }
                lines.Add($"checks={lines.Count} failed={failed} systemClipboard=0 network=0");
            }
            catch (Exception e) { failed++; lines.Add("FAIL " + e); }
            File.WriteAllLines(this.output + ".launcher-copy-result", lines);
        }
    }
}
