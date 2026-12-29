using System.Diagnostics;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views;

// 应用库打开时图标和面板是否一起出现（issue 152）：隐藏桌面里反复打开真实的应用库面板，366 个合成应用，每个有独立的 PNG。
// 「原来」= 不等首屏、全部图标一起加载；「现在」= 产品里的做法。两种交替打开，同一进程、同一批图片。
namespace Pane.Hosting
{
    public sealed partial class GlassPanel
    {
        internal GlassPanel(AppLibraryView content, IPanelView view, GlassParameters glass) : this("Pane 152", content, view, glass) { }
        internal bool ProbeRevealed => Shown && !revealing && opacity >= 0.3f;
    }
}

namespace Pane.Views
{
    public sealed partial class AppLibraryView
    {
        internal void ProbeLoadAll() => LoadRestIcons();
        // 图标真正解码完（ImageOpened）才算到齐；PixelWidth 读到文件头就有值。回调都在界面线程，OnShowing 返回后再挂不会漏
        readonly HashSet<string> opened = new(StringComparer.OrdinalIgnoreCase);
        internal void ProbeWatch()
        {
            opened.Clear();
            foreach (var (path, image) in pictures) image.ImageOpened += (_, _) => opened.Add(path);
        }
        internal (int First, int FirstMissing, int Missing, int Tiles) ProbeIcons()
        {
            int first = 0, firstMissing = 0, missing = 0;
            foreach (var t in tiles)
            {
                if (t.App?.Item.Icon.ImagePath is not { } path) continue;
                bool empty = !opened.Contains(path);
                if (empty) missing++;
                if (t.At.Y >= Scroller.ViewportHeight) continue;
                first++;
                if (empty) firstMissing++;
            }
            return (first, firstMissing, missing, tiles.Count);
        }
    }
}

namespace Pane
{
    public sealed partial class App
    {
        sealed class IconLibrary(IReadOnlyList<AppLibraryApp> apps) : IAppLibrary
        {
            public AppLibrarySnapshot Current { get; } = new(apps, [], [.. apps.Select(a => a.Item.Id)], new HashSet<string>(), true);
            public event EventHandler? Changed { add { } remove { } }
            public void Refresh() { }
            public IReadOnlyList<AppLibraryApp> Search(string query) => [];
            public string CreateFolder(string name, IReadOnlyList<string> items, int index = -1) => "";
            public void RenameFolder(string folderId, string name) { }
            public void Dissolve(string folderId) { }
            public void MoveToFolder(string appId, string folderId, int index = -1) { }
            public void MoveOut(string appId, int index = -1) { }
            public void Move(string id, int index) { }
            public void SetHidden(string appId, bool hidden) { }
            public void ResetLayout() { }
        }

        // 只转发面板接口，不实现 IPanelFirstContent：宿主不等，视图也不分先后
        class LegacyLibrary(AppLibraryView view) : IPanelView
        {
            public Windows.Foundation.Size PreferredSize => view.PreferredSize;
            public event EventHandler<Windows.Foundation.Size>? SizeRequested { add => view.SizeRequested += value; remove => view.SizeRequested -= value; }
            public event EventHandler? CloseRequested { add => view.CloseRequested += value; remove => view.CloseRequested -= value; }
            public virtual void OnShowing(PanelShowContext context) { view.OnShowing(context); view.ProbeWatch(); view.ProbeLoadAll(); }
            public void OnShown() => view.OnShown();
            public void OnHidden() => view.OnHidden();
            public Microsoft.UI.Xaml.UIElement? DragRegion => view.DragRegion;
        }

        sealed class CurrentLibrary(AppLibraryView view) : LegacyLibrary(view), IPanelFirstContent
        {
            public override void OnShowing(PanelShowContext context) { view.OnShowing(context); view.ProbeWatch(); }
            public Task FirstContent => view.FirstContent;
        }

        async Task AppLibraryIconsProbe(string folder)
        {
            var lines = new List<string>();
            int failed = 0;
            void Check(bool ok, string label) { lines.Add((ok ? "PASS " : "FAIL ") + label); if (!ok) failed++; }
            try
            {
                Diagnostics.SetupProbe.RequireHiddenDesktop();
                if (!demo || !controlsEnabled) throw new InvalidOperationException("需要隔离的演示实例");
                var apps = Directory.GetFiles(folder, "*.png").Order(StringComparer.Ordinal).Select((path, i) =>
                {
                    char letter = (char)('A' + i * 26 / 400);
                    string name = $"{letter} 应用 {i:D3}";
                    return new AppLibraryApp(new LauncherItem("app:probe-" + i, LauncherItemKind.App, LauncherGroups.Applications, name, null, new("app", path)), name.ToLowerInvariant(), letter, null);
                }).ToArray();
                AppLibraryView New() => new(new IconLibrary(apps), new AppLibraryHost(_ => Task.CompletedTask, null, null, _ => Task.CompletedTask));
                var views = new[] { New(), New() };
                using var before = new GlassPanel(views[0], new LegacyLibrary(views[0]), Glass) { Placement = PanelPlacement.Center };
                using var now = new GlassPanel(views[1], new CurrentLibrary(views[1]), Glass) { Placement = PanelPlacement.Center };
                // 这两个面板不在应用的面板表里，动画（含收起后的清理）由探针自己逐帧推动
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Frame;
                void Frame(object? sender, object e) { before.Tick(); now.Tick(); }

                // 返回：现身时刻、现身时首屏还缺几张、首屏到齐、全部到齐（毫秒，从请求算起）
                async Task<(double Visible, int Missing, double First, double All)> Open(GlassPanel panel, AppLibraryView view)
                {
                    double visible = -1, first = -1;
                    int missing = 0;
                    var clock = Stopwatch.StartNew();
                    panel.Show(true);
                    while (true)
                    {
                        var icons = view.ProbeIcons();
                        double at = clock.Elapsed.TotalMilliseconds;
                        if (visible < 0 && panel.ProbeRevealed) { visible = at; missing = icons.FirstMissing; }
                        if (first < 0 && icons.First > 0 && icons.FirstMissing == 0) first = at;
                        if (visible >= 0 && first >= 0 && icons.Missing == 0)
                        {
                            Check(icons.Tiles == apps.Length && icons.First > 20, $"格子 {icons.Tiles} 个，首屏图标 {icons.First} 张");
                            await Task.Delay(400);
                            panel.Hide();
                            await Hidden(view);
                            return (visible, missing, first, at);
                        }
                        if (at > 8000) throw new TimeoutException($"现身 {visible}，首屏 {first}，缺 {icons.Missing}");
                        await Task.Delay(1);
                    }
                }

                async Task Hidden(AppLibraryView view)
                {
                    long end = Environment.TickCount64 + 3000;
                    while (view.ProbeIcons().Tiles > 0) { if (Environment.TickCount64 > end) throw new TimeoutException("面板没有收完"); await Task.Delay(20); }
                    await Task.Delay(100);
                }

                await Open(before, views[0]); await Open(now, views[1]);   // 热身：窗口第一次显示、即时编译都不计入
                var old = new List<(double Visible, int Missing, double First, double All)>();
                var fresh = new List<(double Visible, int Missing, double First, double All)>();
                for (int i = 0; i < 9; i++)
                {
                    if (i % 2 == 0) { old.Add(await Open(before, views[0])); fresh.Add(await Open(now, views[1])); }
                    else { fresh.Add(await Open(now, views[1])); old.Add(await Open(before, views[0])); }
                }
                // 打开后马上收起，再打开：迟到的加载不影响下一次
                now.Show(true); now.Hide(); await Hidden(views[1]);
                var again = await Open(now, views[1]);
                Check(again.Missing == 0, "快速开合后再打开，图标仍和面板一起出现");
                static string Row(string name, IEnumerable<(double Visible, int Missing, double First, double All)> all)
                {
                    double Mid(Func<(double Visible, int Missing, double First, double All), double> pick) { var s = all.Select(pick).Order().ToArray(); return s[s.Length / 2]; }
                    return $"INFO {name}：现身 {Mid(r => r.Visible):F0} ms，现身时首屏缺 {Mid(r => r.Missing):F0} 张（最多 {all.Max(r => r.Missing)}），现身到首屏到齐 {Mid(r => Math.Max(0, r.First - r.Visible)):F0} ms（最多 {all.Max(r => Math.Max(0, r.First - r.Visible)):F0}），全部到齐 {Mid(r => r.All):F0} ms";
                }
                lines.Add(Row("原来", old)); lines.Add(Row("现在", fresh));
                Check(fresh.All(r => r.Missing == 0), "每次打开时，面板现身那一刻首屏图标已经全部到齐");
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
                Check(fresh.All(r => r.Visible < 700), "等图标不会让面板迟迟不出现");
                lines.Add($"checks={lines.Count(l => !l.StartsWith("INFO"))} failed={failed}");
            }
            catch (Exception e) { failed++; lines.Add("FAIL " + e); }
            File.WriteAllLines(output + ".app-library-icons-result", lines);
        }
    }
}
