// 应用库：解散文件夹的过渡（设计负责人，2026-12-11，原型 prototype/app-library.html「解散文件夹的过渡」，docs/design.md「应用库 · 解散」）。
// 用户反馈「文件夹里只有两个应用，拖出一个后文件夹直接消失，没有过渡」。参考 iOS / Launchpad：
//   文件夹底（连同不出来的小图标）淡出、缩到 0.92（--dur-normal --ease-smooth），文件夹名淡出（--dur-fast --ease-smooth）；
//   出来的每个应用从 2 × 2 拼图里自己那一小格（18 / 52；不在前四个就从文件夹中心淡入）放大飞到自己的最终格子
//   （--ease-glide，时长按距离同拖动落点：--dur-normal ～ --dur-slow），名字在飞行的最后 --dur-fast 里淡入、和图标同时到位
//   （原地变回应用时就是文件夹名淡成应用名）；到位那一帧拆掉飞的图标、换回格子里的图标。周围的格子、字母格照常让位（Place 的滑动）。
//   选中框：原来就在文件夹上（右键「解散文件夹」）→ 跟着出来的第一个应用滑过去（自定义时原地不动）；
//   原来没有（卡片开着时「移出」「移到」）→ 那个应用到位时淡入；拖出导致的解散 → 选中框跟拖出的那个走（拖动落点的规则），这里不管。
//   再按下、开始拖动、重画挪了位置、收起、换主题：立刻落定。动效关闭时直接换。
// 动画都在合成层上（飞的图标的 Translation / Scale / Opacity，文件夹底、名字的透明度和缩放），格子只重排一次（Update），不整页重建。
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Pane.Contracts;
using Pane.Views.Controls;
using Windows.Foundation;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    /// <summary>解散前的文件夹格子：位置按排版（Board 坐标，不含滑动中的偏移），Items 是可见的应用，Shown 是拼图里的前四个。</summary>
    sealed record FolderShot(string Id, string Name, AppLibraryFolder Folder, List<string> Items, List<string> Shown, Rect At);

    sealed class Morph
    {
        public readonly List<FrameworkElement> Parts = [];
        public readonly Dictionary<Tile, (FrameworkElement Fly, Point Final)> Flying = [];
        public Tile? Reveal;          // 到位时选中框淡入的那一格
        public int Pending;           // 还没播完的合成批次
    }

    Morph? morph;
    /// <summary>这一次重画不选中：解散后选中框等出来的那个应用到位再淡入。</summary>
    bool holdSelect;
    /// <summary>最近一次解散从改服务到挂好过渡用的时间（重排 + 建过渡层），毫秒；录帧探针读它写进结果。</summary>
    internal double LastDissolveMs { get; private set; }
    long dissolveStart;

    static double Speed => ((App)Application.Current).Glass.Current.MotionSpeed;

    /// <summary>状态改之前记下文件夹格子的样子（搜索中、Pane 文件夹、看不到的不算）。</summary>
    FolderShot? ShotFolder(string? id)
    {
        if (id is null || Searching || id == AppLibraryIds.PaneFolder || !folders.TryGetValue(id, out var f) || tiles.Find(t => t.Id == id) is not { } tile) return null;
        var items = FolderVisibleItems(f).ToList();
        dissolveStart = Stopwatch.GetTimestamp();
        return new(id, f.Name, f, items, [.. items.Take(4)], tile.At);
    }

    /// <summary>
    /// 重画以后：文件夹真的没了就播过渡。exclude：拖出的那个（它有自己的浮起图标）；want：要选中的（不在出来的里面就选第一个）；
    /// reveal：选中框等它到位再淡入（否则跟着滑过去）。
    /// </summary>
    void Dissolve(FolderShot? shot, string? exclude = null, string? want = null, bool reveal = false)
    {
        if (shot is null || folders.ContainsKey(shot.Id) || !showing) return;
        var outs = shot.Items.Where(id => id != exclude).Select(id => tiles.Find(t => t.Id == id)).OfType<Tile>().ToList();
        var pick = outs.Find(t => t.Id == want) ?? outs.FirstOrDefault();
        int pickAt = pick is null ? -1 : tiles.IndexOf(pick);
        if (outs.Count == 0 || Speed <= 0.05)
        {
            if ((reveal || want is not null) && openFolder is null) Select(pickAt >= 0 ? pickAt : selected, scroll: false, animate: false);
            LastDissolveMs = Stopwatch.GetElapsedTime(dissolveStart).TotalMilliseconds;
            return;
        }
        EndMorph();
        if (hovered is { } h && h.Id == shot.Id) Hover(null);
        var m = morph = new Morph { Reveal = reveal ? pick : null };
        var origin = Board.TransformToVisual(MorphLayer).TransformPoint(default);
        Point icon = new(shot.At.X + (shot.At.Width - IconSize) / 2, shot.At.Y + 12);
        var c = ElementCompositionPreview.GetElementVisual(MorphLayer).Compositor;
        var smooth = PaneSwitch.Ease(c, "PaneEaseSmooth");
        var glide = PaneSwitch.Ease(c, "PaneEaseGlide");

        // 文件夹底：照解散前的样子（出来的那几个小图标挖空，换成下面飞的图标），淡出、略缩
        var plate = new Grid { Width = IconSize, Height = IconSize, IsHitTestVisible = false };
        FillIcon(plate, null, shot.Folder);
        if (plate.Children.Count > 1 && plate.Children[1] is Grid minis)
            for (int i = 0; i < minis.Children.Count && i < shot.Shown.Count; i++)
                if (outs.Exists(t => t.Id == shot.Shown[i])) minis.Children[i].Opacity = 0;
        Put(plate, origin.X + icon.X, origin.Y + icon.Y);
        var pv = ElementCompositionPreview.GetElementVisual(plate);
        pv.CenterPoint = new Vector3((float)IconSize / 2, (float)IconSize / 2, 0);
        var shrink = c.CreateVector3KeyFrameAnimation();
        shrink.InsertKeyFrame(1, new Vector3(0.92f, 0.92f, 1), smooth);
        shrink.Duration = Dur("PaneDurNormal");
        var gone = c.CreateScalarKeyFrameAnimation();
        gone.InsertKeyFrame(1, 0, smooth);
        gone.Duration = Dur("PaneDurNormal");
        Batch(c, m, () => { pv.StartAnimation("Scale", shrink); pv.StartAnimation("Opacity", gone); }, null);

        // 文件夹名：格子里名字的位置（上 12 + 图标 52 + 间距 7），淡出
        var name = new TextBlock
        {
            Text = shot.Name, Width = Math.Max(0, shot.At.Width - 8), FontFamily = NameProto.FontFamily, FontSize = NameProto.FontSize, Foreground = NameProto.Foreground,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 15.6, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, IsHitTestVisible = false,
        };
        Put(name, origin.X + shot.At.X + 4, origin.Y + shot.At.Y + 71);
        var nv = ElementCompositionPreview.GetElementVisual(name);
        Batch(c, m, () => Fade(nv, 0, Dur("PaneDurFast")), null);

        // 出来的应用：从小格中心放大飞到自己的格子
        var fast = Dur("PaneDurFast");
        foreach (var t in outs)
        {
            int i = shot.Shown.IndexOf(t.Id);
            Point start = i >= 0 ? new(icon.X + 15 + i % 2 * 22, icon.Y + 15 + i / 2 * 22) : new(icon.X + IconSize / 2, icon.Y + IconSize / 2);
            Point final = new(t.At.X + (t.At.Width - IconSize) / 2, t.At.Y + 12);
            double dx = start.X - IconSize / 2 - final.X, dy = start.Y - IconSize / 2 - final.Y;
            var time = FlightTime(Math.Sqrt(dx * dx + dy * dy));
            var fly = new Grid { Width = IconSize, Height = IconSize, IsHitTestVisible = false };
            FillIcon(fly, t.App, null);
            Put(fly, origin.X + final.X, origin.Y + final.Y);
            ElementCompositionPreview.SetIsTranslationEnabled(fly, true);
            var fv = ElementCompositionPreview.GetElementVisual(fly);
            fv.CenterPoint = new Vector3((float)IconSize / 2, (float)IconSize / 2, 0);
            float mini = (float)(18 / IconSize);
            fv.Properties.InsertVector3("Translation", new Vector3((float)dx, (float)dy, 0));
            fv.Scale = new Vector3(mini, mini, 1);
            if (i < 0) fv.Opacity = 0;
            m.Flying[t] = (fly, final);
            // 格子：图标藏着等交接，名字在飞行的最后 --dur-fast 里淡入
            t.Icon.Opacity = 0;
            var lv = ElementCompositionPreview.GetElementVisual(t.Label);
            lv.StopAnimation("Opacity");
            lv.Opacity = 0;
            var show = c.CreateScalarKeyFrameAnimation();
            show.InsertKeyFrame(0, 0);
            show.InsertKeyFrame(1, 1, smooth);
            show.Duration = fast;
            show.DelayTime = time > fast ? time - fast : TimeSpan.Zero;
            show.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            lv.StartAnimation("Opacity", show);
            var move = c.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(1, Vector3.Zero, glide);
            move.Duration = time;
            var grow = c.CreateVector3KeyFrameAnimation();
            grow.InsertKeyFrame(1, Vector3.One, glide);
            grow.Duration = time;
            var tile = t;
            Batch(c, m, () =>
            {
                fv.StartAnimation("Translation", move);
                fv.StartAnimation("Scale", grow);
                if (i < 0)
                {
                    var appear = c.CreateScalarKeyFrameAnimation();
                    appear.InsertKeyFrame(0.45f, 1, smooth);
                    appear.Duration = time;
                    fv.StartAnimation("Opacity", appear);
                }
            }, () => Arrive(m, tile));
        }
        // 选中框原来就在文件夹上：跟着滑过去（原地就不动）
        if (pick is not null && m.Reveal is null && want is not null && openFolder is null) Select(pickAt, scroll: false);
        LastDissolveMs = Stopwatch.GetElapsedTime(dissolveStart).TotalMilliseconds;

        void Put(FrameworkElement el, double x, double y)
        {
            Canvas.SetLeft(el, x);
            Canvas.SetTop(el, y);
            MorphLayer.Children.Add(el);
            m.Parts.Add(el);
        }
    }

    // 一组动画装进一个合成批次，播完调 done；全部批次都播完就拆掉过渡层
    void Batch(Compositor c, Morph m, Action start, Action? done)
    {
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        start();
        batch.End();
        m.Pending++;
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (!ReferenceEquals(morph, m)) return;
            done?.Invoke();
            if (--m.Pending == 0) EndMorph();
        };
    }

    // 到位那一帧：拆掉飞的图标、换回格子里的图标（名字已经淡入）；它是要选中的就让选中框淡入
    void Arrive(Morph m, Tile t)
    {
        if (!m.Flying.Remove(t, out var f)) return;
        MorphLayer.Children.Remove(f.Fly);
        m.Parts.Remove(f.Fly);
        t.Icon.Opacity = t.Hidden ? 0.45 : 1;
        if (m.Reveal == t) { m.Reveal = null; RevealAt(t); }
    }

    void RevealAt(Tile t)
    {
        if (!showing || drag is not null || openFolder is not null || menuFor is not null) return;
        int i = tiles.IndexOf(t);
        if (i >= 0) Select(i, scroll: false, animate: false, fade: true);
    }

    /// <summary>落定：拆掉过渡层，格子换回自己的图标、名字直接出现；follow 时还在等淡入的选中框照样淡入（新的拖动、收起不出）。</summary>
    void EndMorph(bool follow = true)
    {
        if (morph is not { } m) return;
        morph = null;
        foreach (var el in m.Parts)
        {
            ElementCompositionPreview.GetElementVisual(el).StopAnimation("Opacity");
            MorphLayer.Children.Remove(el);
        }
        foreach (var t in m.Flying.Keys)
        {
            t.Icon.Opacity = t.Hidden ? 0.45 : 1;
            var lv = ElementCompositionPreview.GetElementVisual(t.Label);
            lv.StopAnimation("Opacity");
            lv.Opacity = 1;
        }
        if (follow && m.Reveal is { } r) RevealAt(r);
    }

    /// <summary>解散过渡中重画（服务变更、窗口变宽、切换排列、搜索）：出来的格子换了或挪了位置就直接落定，不飞到旧位置去。</summary>
    void KeepMorph()
    {
        if (morph is not { } m) return;
        foreach (var (t, f) in m.Flying)
        {
            if (!tiles.Contains(t)) { EndMorph(); return; }
            double x = t.At.X + (t.At.Width - IconSize) / 2, y = t.At.Y + 12;
            if (Math.Abs(x - f.Final.X) > 0.5 || Math.Abs(y - f.Final.Y) > 0.5) { EndMorph(); return; }
        }
    }

    // 字母格：按字母时解散、移出常常让一个字母段新出现或没了。新冒出来的淡入（--dur-normal），没了的挪到过渡层上淡出（--dur-fast），不一帧出现 / 消失
    void LetterAppear(UIElement cell)
    {
        if (Speed <= 0.05) return;
        var v = ElementCompositionPreview.GetElementVisual(cell);
        v.Opacity = 0;
        Fade(v, 1, Dur("PaneDurNormal"));
    }

    void LetterLeave(Grid cell, Canvas board)
    {
        foreach (var (l, g) in letterCells) if (g == cell) { letterCells.Remove(l); break; }
        if (Speed <= 0.05 || !ReferenceEquals(board, Board)) return;
        var at = Board.TransformToVisual(MorphLayer).TransformPoint(new Point(Canvas.GetLeft(cell), Canvas.GetTop(cell)));
        Canvas.SetLeft(cell, at.X);
        Canvas.SetTop(cell, at.Y);
        MorphLayer.Children.Add(cell);
        var v = ElementCompositionPreview.GetElementVisual(cell);
        v.StopAnimation("Translation");
        Fade(v, 0, Dur("PaneDurFast"), () => MorphLayer.Children.Remove(cell));
    }
}
