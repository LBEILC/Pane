using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Pane.Contracts;
using Pane.Hosting;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views
{
    public sealed partial class AppLibraryView
    {
        // 在合成树落定后才新建捕获会话。只允许演示面板自己的内容窗，不能退回到显示器捕获。
        static byte[] MenuFrame(nint window, int width, int height)
        {
            if (window == 0) throw new InvalidOperationException("缺少内容窗");
            var pixels = new byte[checked(width * height * 4)];
            Services.ScreenshotRecordNative.Bounds bounds = default;
            Marshal.ThrowExceptionForHR(Services.ScreenshotRecordNative.RoInitialize(1));
            try
            {
                Marshal.ThrowExceptionForHR(Services.ScreenshotRecordNative.PaneRecordCaptureOpen(window, bounds, width, height, 0, out var capture));
                try
                {
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < 2500)
                    {
                        int hr = Services.ScreenshotRecordNative.PaneRecordRead(capture, pixels, ref bounds);
                        Marshal.ThrowExceptionForHR(hr);
                        if (hr == 0) return pixels;
                        Thread.Sleep(10);
                    }
                    throw new TimeoutException("未收到菜单合成帧");
                }
                finally { Services.ScreenshotRecordNative.PaneRecordCaptureClose(capture); }
            }
            finally { Services.ScreenshotRecordNative.RoUninitialize(); }
        }

        // 只在视图内走按下预拍、命中、右键选中及 OpenMenu，或 Ctrl+K 的空锚点入口。没有向系统投递输入。
        internal async Task RecordFolderMenus(GlassPanel panel, string prefix)
        {
            if (library is not DesignData.AppLibrarySample sample) throw new InvalidOperationException("需要合成应用库");
            await Task.Delay(500);
            var (width, height) = panel.FrostFrameSize();
            var timeline = Stopwatch.StartNew();
            using var events = File.CreateText(prefix + ".events.csv");
            events.WriteLine("ms,case,event,cardShown,cardActive,cardQueued,scroll,menuRequested,menuShown,innerActive,outerActive");
            string phase = "start";
            void Note(string what) => events.WriteLine(FormattableString.Invariant(
                $"{timeline.Elapsed.TotalMilliseconds:F2},{phase},{what},{cardShown},{cardFrost.Active},{frostCardQueued},{CardScroller.VerticalOffset:F2},{menuFor != null},{menuShown},{cardMenuFrost.Active},{menuFrost.Active}"));
            long lastScroll = 0;
            void WatchScroll(object? sender, Microsoft.UI.Xaml.Controls.ScrollViewerViewChangedEventArgs e)
            {
                lastScroll = timeline.ElapsedMilliseconds;
                Note(e.IsIntermediate ? "scroll.moving" : "scroll.end");
            }
            Rect Box(FrameworkElement e) => e.TransformToVisual(Root).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));
            static string Coords(Rect r) => FormattableString.Invariant($"{r.X:F2},{r.Y:F2},{r.Width:F2},{r.Height:F2}");
            static bool Hidden(Tile t) => ElementCompositionPreview.GetElementVisual(t.Root).Opacity == 0;
            async Task Frame(string name)
            {
                if (panel.FrostFrameSize() != (width, height)) throw new InvalidOperationException("内容窗尺寸变化");
                var pixels = await Task.Run(() => MenuFrame(panel.Input, width, height));
                File.WriteAllBytes(prefix + "." + name + ".bgra", pixels);
            }
            async Task WaitFor(string stage, Func<bool> ready, int settle = 350)
            {
                var clock = Stopwatch.StartNew();
                while (!ready())
                {
                    if (clock.ElapsedMilliseconds > 4000)
                    {
                        Note(stage + ".timeout");
                        throw new TimeoutException($"{phase} {stage} 未就绪，菜单请求={menuFor != null}，已显示={menuShown}，参见 events.csv");
                    }
                    await Task.Delay(10);
                }
                Note(stage + ".ready");
                await Task.Delay(settle);
                if (!ready()) throw new InvalidOperationException($"{phase} {stage} 未落定");
            }

            File.WriteAllText(prefix + ".environment.txt", FormattableString.Invariant(
                $"os={Environment.OSVersion.Version} theme={Root.ActualTheme} scale={Root.XamlRoot.RasterizationScale} pixels={width}x{height} root={Coords(Box(Root))}"));
            using var log = File.CreateText(prefix + ".cases.csv");
            log.WriteLine("case,target,pxWidth,pxHeight,dipWidth,dipHeight,cardX,cardY,cardW,cardH,viewX,viewY,viewW,viewH,menuX,menuY,menuW,menuH,cardTint,menuTint,reuse,effect,under,hidden,scroll");
            async Task Pair(string scene, Tile tile)
            {
                bool folder = openFolder != null;
                var board = folder ? CardBoard : Board;
                var active = ActiveTiles;
                Select(active.IndexOf(tile), scroll: false, animate: false);
                foreach (bool pointer in new[] { true, false })
                {
                    string name = phase = scene + (pointer ? "-right" : "-ctrl-k");
                    // 排除上一张卡片淡出、重排、滚动和延迟重拍。开菜单后不重试，任何意外收起均失败。
                    await WaitFor("layout", () => showing && Selected == tile && menuFor == null &&
                        Environment.TickCount64 >= layoutSettlesAt && timeline.ElapsedMilliseconds - lastScroll >= 250 &&
                        (!folder || cardShown && cardFrost.Active && !frostCardQueued && Card.IsHitTestVisible &&
                            CardScroller.ViewportHeight > 0 && cardTiles.Contains(tile)), 100);
                    var prior = tiles.Concat(cardTiles).Where(Hidden).ToHashSet();
                    await Frame(name + "-before");
                    var offset = CardScroller.VerticalOffset;
                    var marks = new List<string>();
                    Controls.RegionFrost.Trace = m => { marks.Add(m); Note(m); };
                    try
                    {
                        if (pointer)
                        {
                            var at = tile.Root.TransformToVisual(Root).TransformPoint(new Point(tile.At.Width / 2, 38));
                            var local = Root.TransformToVisual(board).TransformPoint(at);
                            if (HitTile(folder, local) != tile || !Box(folder ? CardScroller : Scroller).Contains(at))
                                throw new InvalidOperationException("右键落点不在可见格子内");
                            PrepareFrostPress(tile, true, at, 1);
                            await Task.Delay(80);
                            Select(active.IndexOf(tile), scroll: false);
                            await OpenMenu(tile, at);
                        }
                        else await OpenMenu(Selected!, null);
                        await WaitFor("menu", () => menuShown && menuFor == tile.Id);
                        await Frame(name + "-open");
                        if (!menuShown || offset != CardScroller.VerticalOffset || Selected != tile)
                            throw new InvalidOperationException($"{name} 取帧时菜单或底下的格子变了");
                        var card = folder ? Box(Card) : default;
                        var view = Box(folder ? CardScroller : Scroller);
                        var menu = Box(Menu);
                        var under = active.Where(t =>
                        {
                            var r = Box(t.Root);
                            r.Intersect(view);
                            r.Intersect(menu);
                            return r.Width > 0 && r.Height > 0;
                        }).ToArray();
                        var tint = folder ? Card.Background.Opacity : 0;
                        int reuse = marks.Count(m => m == "reuse"), effects = marks.Count(m => m == "effect.end");
                        log.WriteLine(FormattableString.Invariant(
                            $"{name},{tile.Name},{width},{height},{Root.ActualWidth},{Root.ActualHeight},{Coords(card)},{Coords(view)},{Coords(menu)},{tint:F2},{Menu.Background.Opacity:F2},{reuse},{effects},{under.Length},{under.Count(Hidden)},{CardScroller.VerticalOffset:F2}"));
                        log.Flush();
                    }
                    finally { HideMenu(); Controls.RegionFrost.Trace = null; events.Flush(); }
                    await Task.Delay(250);
                    await Frame(name + "-closed");
                    if (menuFrost.Active || cardMenuFrost.Active || Selected != tile || !prior.SetEquals(tiles.Concat(cardTiles).Where(Hidden)))
                        throw new InvalidOperationException("收起菜单后未还原格子或选中项");
                }
            }

            // 发布两次，再让出 UI 线程。Changed 排队处理时只能看到最终的等价新快照。
            void Republish(Tile tile)
            {
                var old = sample.Current;
                sample.SetHidden(tile.Id, true);
                sample.SetHidden(tile.Id, false);
                if (ReferenceEquals(old, sample.Current) || sample.Current.Hidden.Contains(tile.Id))
                    throw new InvalidOperationException("未发布等价快照");
            }

            async Task ExerciseRefresh()
            {
                var tile = Selected!;
                var prior = tiles.Concat(cardTiles).Where(Hidden).ToHashSet();
                var failed = new List<string>();
                foreach (bool sub in new[] { false, true })
                {
                    phase = sub ? "refresh-sub" : "refresh-menu";
                    bool Visible() => menuShown && menuFor == tile.Id && Menu.IsHitTestVisible &&
                        Menu.Visibility == Visibility.Visible && cardMenuFrost.Active && cardFrost.Active;
                    var marks = new List<string>();
                    Controls.RegionFrost.Trace = m => { marks.Add(m); Note(m); };
                    try
                    {
                        await OpenMenu(tile, null);
                        await WaitFor("open", Visible);
                        if (sub)
                        {
                            await RunMenu(menuRows.FindIndex(r => r.Id == "move"));
                            await WaitFor("sub", () => Visible() && menuRows[0].Id == "back");
                        }
                        MarkMenu(sub ? menuRows.Count - 1 : menuRows.FindIndex(r => r.Id == "move"), false);
                        var row = menuRows[menuSel];
                        var page = menuSub;
                        var box = Box(Menu);
                        var outer = menuFrost.Active;
                        var hidden = tiles.Concat(cardTiles).Where(Hidden).ToHashSet();
                        await Frame(phase + "-before");
                        marks.Clear();
                        Republish(tile);
                        await WaitFor("refresh", () => ReferenceEquals(snap, sample.Current) && !frostCardQueued && marks.Contains("revealed"));
                        await Frame(phase + "-after");
                        if (!Visible() || menuTile != tile || Selected != tile || page != menuSub || Box(Menu) != box ||
                            menuRows[menuSel] != row || menuFrost.Active != outer || marks.Contains("menu.hide") ||
                            !hidden.SetEquals(tiles.Concat(cardTiles).Where(Hidden)))
                        {
                            failed.Add(phase);
                            Note("lost");
                        }
                        else Note("preserved");
                    }
                    finally { HideMenu(); Controls.RegionFrost.Trace = null; events.Flush(); }
                    if (menuFrost.Active || cardMenuFrost.Active || !prior.SetEquals(tiles.Concat(cardTiles).Where(Hidden)))
                        throw new InvalidOperationException($"{phase} 收起后未还原");
                }
                if (failed.Count != 0) throw new InvalidOperationException("后台刷新丢失菜单状态 " + string.Join(", ", failed));
            }

            async Task ExerciseInterruptedRefresh()
            {
                phase = "refresh-keys";
                var tile = Selected!;
                var prior = tiles.Concat(cardTiles).Where(Hidden).ToHashSet();
                bool Visible() => menuShown && menuTile == tile && Selected == tile && Menu.IsHitTestVisible &&
                    cardFrost.Active && menuFrost.Active && cardMenuFrost.Active;
                void Key(VirtualKey key)
                {
                    if (!HandleMenuKey(key)) throw new InvalidOperationException($"菜单未接收 {key}");
                    Note("key." + key);
                }
                void StartRefresh()
                {
                    FrostCard();
                    if (!Visible() || !refreshingCard) throw new InvalidOperationException("未进入带菜单的卡片重拍");
                    Note("refresh.pending");
                }
                Controls.RegionFrost.Trace = Note;
                try
                {
                    await OpenMenu(tile, null);
                    await WaitFor("open", Visible);
                    MarkMenu(menuRows.FindIndex(r => r.Id == "move"), false);
                    StartRefresh();
                    Key(VirtualKey.Right);
                    await WaitFor("sub", () => Visible() && !refreshingCard && menuRows[0].Id == "back");
                    int from = menuSel;
                    StartRefresh();
                    Key(VirtualKey.Down);
                    int next = menuSel;
                    if (next == from || menuRows[next].Separator) throw new InvalidOperationException("子菜单方向键选择未更新");
                    await WaitFor("selected", () => Visible() && !refreshingCard && menuSel == next && menuSub == "folders");
                    Key(VirtualKey.Up);
                    if (menuSel != from) throw new InvalidOperationException("子菜单方向键未回到原操作");
                    Key(VirtualKey.Left);
                    await WaitFor("back", () => Visible() && menuRows[0].Id == "open");
                    StartRefresh();
                    Key(VirtualKey.Escape);
                    await WaitFor("restored", () => !refreshingCard && !frostCardQueued && !menuShown && menuFor == null &&
                        !menuFrost.Active && !cardMenuFrost.Active && cardFrost.Active && Selected == tile &&
                        prior.SetEquals(tiles.Concat(cardTiles).Where(Hidden)));

                    // 目标被移走，迟到的联合重拍不能再挂上。仅修改合成数据，用例结束后还原。
                    phase = "refresh-invalid";
                    await OpenMenu(tile, null);
                    await WaitFor("open", Visible);
                    StartRefresh();
                    sample.SetHidden(tile.Id, true);
                    await WaitFor("removed", () => ReferenceEquals(snap, sample.Current) && !cardTiles.Contains(tile) &&
                        !menuShown && menuFor == null && !menuFrost.Active && !cardMenuFrost.Active &&
                        cardFrost.Active && !refreshingCard && !frostCardQueued && !Hidden(tile));
                    sample.SetHidden(tile.Id, false);
                    await WaitFor("returned", () => ReferenceEquals(snap, sample.Current) && cardTiles.Contains(tile) &&
                        !refreshingCard && !frostCardQueued && !menuShown && cardFrost.Active);
                    Select(cardTiles.IndexOf(tile), scroll: false, animate: false);
                    // 文件夹预览会随前四项重建，恢复后比格子身份，不依赖重建前的控件引用。
                    if (!prior.Select(t => t.Id).ToHashSet().SetEquals(tiles.Concat(cardTiles).Where(Hidden).Select(t => t.Id)))
                        throw new InvalidOperationException("目标恢复后仍有隐藏残留");
                }
                finally { Controls.RegionFrost.Trace = null; events.Flush(); }
            }

            async Task ExerciseMenu(bool scroll)
            {
                phase = scroll ? "scroll-close" : "submenu";
                var prior = tiles.Concat(cardTiles).Where(Hidden).ToHashSet();
                var tile = Selected!;
                Task? recording = null;
                Controls.RegionFrost.Trace = Note;
                try
                {
                    if (!scroll && Environment.GetEnvironmentVariable("PANE_FROST_MOTION") == "1")
                    {
                        panel.FrostFrameSize();
                        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        recording = Task.Run(() => RecordFrostFrames(panel.Input, prefix + ".motion.bgra", ready, 150));
                        await Task.WhenAny(ready.Task, recording);
                        if (recording.IsCompleted) await recording;
                        Note("recording");
                        await Task.Delay(120);
                    }
                    bool Visible() => menuShown && menuFor == tile.Id && cardMenuFrost.Active && menuFrost.Active && cardFrost.Active;
                    await OpenMenu(tile, null);
                    await WaitFor("open", Visible, 220);
                    if (scroll)
                    {
                        var start = CardScroller.VerticalOffset;
                        CardScroller.ChangeView(null, 0, null, true);
                        await WaitFor("scrolled", () => CardScroller.VerticalOffset < start && !menuShown);
                    }
                    else
                    {
                        var original = Box(Menu);
                        await RunMenu(menuRows.FindIndex(r => r.Id == "move"));
                        await WaitFor("sub", () => Visible() && menuRows[0].Id == "back" && Box(Menu) != original, 220);
                        await RunMenu(0);
                        await WaitFor("back", () => Visible() && menuRows[0].Id == "open" && Box(Menu) == original, 220);
                        // 在换页尚未提交时立即关闭。旧的两组快照都不能迟到挂回。
                        await RunMenu(menuRows.FindIndex(r => r.Id == "move"));
                        HideMenu();
                        await Task.Delay(350);
                    }
                }
                finally
                {
                    Controls.RegionFrost.Trace = null;
                    if (recording != null) await recording;
                }
                if (menuFor != null || menuShown || menuFrost.Active || cardMenuFrost.Active || !cardFrost.Active ||
                    !prior.SetEquals(tiles.Concat(cardTiles).Where(Hidden)))
                    throw new InvalidOperationException($"{phase} 收起未还原");
                Note("restored");
            }

            // 同一普通应用，主区和小卡片的右边界；再扩充合成文件夹，看多行内部及滚动末端。
            var git = snap.Folders.Single(f => f.Name == "Git");
            var main = tiles.First(t => t.App?.Item.Kind == LauncherItemKind.App && t.At.Y == CellHeight && t.At.X >= Root.ActualWidth / 2);
            async Task Expand(int count)
            {
                phase = "expand-" + count;
                if (openFolder != null)
                {
                    CloseFolder(reselect: false);
                    await WaitFor("close", () => Card.Visibility == Visibility.Collapsed && !cardFrost.Active, 0);
                }
                if (count == 4) sample.MoveToFolder(main.Id, git.Id);
                else foreach (var t in tiles.Where(t => t.App?.Item.Kind == LauncherItemKind.App).Take(count - folders[git.Id].Items.Count).ToList())
                    sample.MoveToFolder(t.Id, git.Id);
                Update(flip: false);
                await Task.Delay(350);
                OpenFolder(git.Id);
                await WaitFor("card", () => cardShown);
                if (cardTiles.Count != count) throw new InvalidOperationException("合成文件夹项数不符");
            }
            CardScroller.ViewChanged += WatchScroll;
            try
            {
                bool refreshOnly = Environment.GetEnvironmentVariable("PANE_FROST_REFRESH_ONLY") == "1";
                if (!refreshOnly) await Pair("main", main);
                await Expand(4);
                var target = cardTiles.Single(t => t.Id == main.Id);
                if (refreshOnly) Select(cardTiles.IndexOf(target), scroll: false, animate: false);
                else await Pair("small", target);
                await ExerciseRefresh();
                if (refreshOnly)
                {
                    CloseFolder();
                    await WaitFor("closed", () => Card.Visibility == Visibility.Collapsed && !cardFrost.Active && !tiles.Any(Hidden));
                    return;
                }
                await ExerciseMenu(scroll: false);
                await ExerciseInterruptedRefresh();
                await Expand(15);
                await Pair("rows", cardTiles[1]);
                await Expand(26);
                CardScroller.ChangeView(null, CardScroller.ScrollableHeight, null, true);
                await WaitFor("bottom", () => CardScroller.VerticalOffset > 0 &&
                    Math.Abs(CardScroller.VerticalOffset - CardScroller.ScrollableHeight) < 1);
                await Pair("scroll", cardTiles[^2]);
                await ExerciseMenu(scroll: true);
                CloseFolder();
                await WaitFor("closed", () => Card.Visibility == Visibility.Collapsed && !cardFrost.Active && !tiles.Any(Hidden));
            }
            finally { CardScroller.ViewChanged -= WatchScroll; }
        }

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
        static void RecordFrostFrames(nint window, string path, TaskCompletionSource ready, int count = 90)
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
                    for (int i = 0; i < count; i++)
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

        internal (int Width, int Height) FrostFrameSize()
        {
            int right = GetSystemMetrics(76) + GetSystemMetrics(78);
            if (!demo || !Shown || Input == 0 || (GetWindowLongPtrW(Input, -20) & 0x08000000) == 0 ||
                Native.GetForegroundWindow() == Input || !Native.GetWindowRect(Visual, out var glass) || glass.Left < right ||
                !Native.GetWindowRect(Input, out var r) || r.Left < right)
                throw new InvalidOperationException("只允许屏外、不激活的演示面板");
            return (r.Right - r.Left, r.Bottom - r.Top);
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
                bool folderMenu = kind == "folder-menu";
                if (folderMenu || drop || kind is "card" or "menu" && !string.IsNullOrEmpty(path))
                {
                    if (!demo || shell != null || clipboardSource != null ||
                        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANE_INSTANCE")) ||
                        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANE_DATA_DIR")))
                        throw new InvalidOperationException("需要隔离的演示实例");
                    var sample = panels[ModuleIds.AppLibrary];
                    bool record = folderMenu || drop || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PANE_FROST_FRAMES"));
                    if (!record) Diagnostics.SetupProbe.RequireHiddenDesktop();
                    Command("show-app-library");
                    if (record) sample.MoveFrostProbeOffscreen();
                    await Until(() => sample.Shown && sample.Settled, "演示面板未就绪");
                    var view = (Views.AppLibraryView)sample.View;
                    string result = "frost=" + kind;
                    if (folderMenu) await view.RecordFolderMenus(sample, output);
                    else if (drop) result = await view.RecordDrop(kind![5..], sample.Input, output);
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
