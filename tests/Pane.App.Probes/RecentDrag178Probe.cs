using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Pane.Hosting;
using Windows.ApplicationModel.DataTransfer;

namespace Pane.Hosting
{
    public sealed partial class GlassPanel
    {
        // 隐藏桌面的测试窗口使用真实的激活、失焦和焦点路径，应用其余部分仍用演示数据。
        internal GlassPanel(TextBox editor, IPanelView fixture, GlassParameters glass)
            : this("Pane 178", editor, fixture, glass)
        {
            demo = false;
            windows.SetPassive(false);
        }

        internal (float Material, float Content, bool Through) ProbeDragState(int x, int y)
        {
            CheckDragOutAt(x, y);
            return (ReadWindowOpacity(Visual), ReadWindowOpacity(Input),
                (GetWindowLongPtrW(Input, -20) & TransparentStyle) != 0 &&
                (GetWindowLongPtrW(Visual, -20) & TransparentStyle) != 0);
        }
    }
}

namespace Pane
{
    public sealed partial class App
    {
        sealed class DragFixture : IPanelView, IPanelDragSource
        {
            public Windows.Foundation.Size PreferredSize => new(240, 80);
            public UIElement? DragRegion => null;
            public event EventHandler<Windows.Foundation.Size>? SizeRequested { add { } remove { } }
            public event EventHandler? CloseRequested;
            public event EventHandler? DragOutStarted;
            public event EventHandler<bool>? DragOutEnded;
            public void OnShowing(PanelShowContext context) { }
            public void OnShown() { }
            public void OnHidden() { }
            public void Start() => DragOutStarted?.Invoke(this, EventArgs.Empty);
            public void End(bool dropped, bool close = true)
            {
                DragOutEnded?.Invoke(this, dropped);
                if (dropped && close) CloseRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nuint w, nint l);

        async Task RecentDragProbe()
        {
            int checks = 0;
            void Check(bool condition, string label)
            {
                if (!condition) throw new InvalidOperationException(label);
                checks++;
            }
            try
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (!demo || !controlsEnabled) throw new InvalidOperationException("需要演示数据");
                nint receiver = (nint)long.Parse(Environment.GetEnvironmentVariable("PANE_DRAG_TEST_RECEIVER")!);
                Check(receiver != 0, "接收窗口");
                var fixture = new DragFixture();
                var editor = new TextBox();
                using var panel = new GlassPanel(editor, fixture, Glass) { Placement = PanelPlacement.Exact };
                Check(Native.GetWindowRect(receiver, out var bounds) && Native.IsWindowVisible(receiver), "接收窗口就绪");
                panel.Show(true, bounds.Left + 40, bounds.Top + 60);
                await Task.Delay(750);
                panel.Tick();
                await Task.Delay(350);
                panel.Tick();
                var (x, y) = panel.Origin;
                var inside = new Native.Point { X = x + 12, Y = y + 12 };
                bool covered = Native.IsWindowVisible(receiver) && inside.X >= bounds.Left && inside.Y >= bounds.Top &&
                    inside.X < bounds.Right && inside.Y < bounds.Bottom;
                string HitWindow()
                {
                    nint hit = PinWindowFromPoint(inside);
                    if (hit == 0) return "none";
                    if (hit == receiver || Native.IsChild(receiver, hit)) return "receiver";
                    if (hit == panel.Input || Native.IsChild(panel.Input, hit)) return "input";
                    return hit == panel.Visual ? "material" : "other";
                }
                string beforeHit = HitWindow();
                fixture.Start();
                SendMessageW(panel.Input, 6, 0, receiver);
                Check(panel.Shown, "拖动失焦收起了窗口");
                panel.ProbeDragState(x - 1, y);
                await Task.Delay(300);
                var faded = panel.ProbeDragState(x + 1, y);
                Check(faded.Through, "两扇窗口的穿透样式");
                string dragHit = HitWindow();
                fixture.End(false);
                var restored = panel.ProbeDragState(x, y);
                Check(panel.Shown && !restored.Through && restored.Material == 1 && restored.Content == 1, "取消后恢复");
                var focus = Native.GetFocus();
                if (focus != 0 && Native.IsChild(panel.Input, focus)) SendMessageW(focus, 0x102, 'A', 0);
                bool typed = editor.Text.Contains('A');
                // 钉住的剪贴板（PANE-115）：放下后不收起，恢复显示和点击
                bool pinned = true;
                panel.Pinned = () => pinned;
                fixture.Start();
                panel.ProbeDragState(x - 1, y);
                await Task.Delay(300);
                Check(panel.ProbeDragState(x + 1, y) is { Through: true, Material: 0, Content: 0 }, "钉住时拖出也让位");
                fixture.End(true, close: false);
                Check(panel.Shown && panel.ProbeDragState(x, y) is { Through: false, Material: 1, Content: 1 }, "钉住时放下后恢复显示");
                pinned = false;
                fixture.Start();
                panel.ProbeDragState(x - 1, y);
                fixture.End(true);
                Check(!panel.Shown, "放下后关闭请求");
                await Task.Delay(250);
                panel.Tick();
                Check(!Native.IsWindowVisible(panel.Input) && !Native.IsWindowVisible(panel.Visual), "两个宿主窗口均收起");
                string hiddenHit = HitWindow();

                // 最后只向测试内容岛投递窗口消息，记录 WinUI 是否给出能启动真实 OLE 拖放的 PointerPoint。
                panel.Show(true, x, y);
                await Task.Delay(350);
                panel.Tick();
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(
                    Path.Combine(Store.DirectoryPath, "drag-fixture.txt"));
                bool pointer = false, starting = false, finished = false, dropped = false;
                editor.DragStarting += (_, e) => { starting = true; e.Data.SetStorageItems([file]); e.Data.RequestedOperation = DataPackageOperation.Copy; };
                editor.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(async (_, e) =>
                {
                    pointer = true;
                    fixture.Start();
                    try { dropped = await editor.StartDragAsync(e.GetCurrentPoint(editor)) != DataPackageOperation.None; }
                    catch (Exception) { }
                    finally { finished = true; fixture.End(dropped); }
                }), true);
                var child = Native.GetFocus();
                if (child != 0 && Native.IsChild(panel.Input, child))
                {
                    PostMessageW(child, 0x201, 1, 0x000C000C);
                    PostMessageW(child, 0x200, 1, 0x001C001C);
                    PostMessageW(child, 0x202, 0, 0x001C001C);
                }
                await Task.Delay(350);
                File.WriteAllText(output + ".recent-drag-result", $"checks={checks} covered={covered} beforeHit={beforeHit} dragHit={dragHit} hiddenHit={hiddenHit} faded={faded.Material}/{faded.Content} typed={typed} pointer={pointer} dragStarting={starting} finished={finished} dropped={dropped}");
            }
            catch (Exception e) { File.WriteAllText(output + ".error", $"checks={checks} error={e.GetType().Name} hr={e.HResult:X8}"); }
        }
    }
}
