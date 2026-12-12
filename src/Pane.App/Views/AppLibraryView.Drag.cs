// 应用库：点击与拖动（设计负责人，2026-12-09，任务 196，原型 prototype/app-library.html「拖动」，docs/design.md「应用库 · 拖动」）。
// 按住挪动 6 像素才开始拖（单击照常打开）。拖动中图标跟着指针走（保持按下时指针在图标里的位置），原位留淡影（按字母）或空位（自定义、卡片里）：
//   落在另一个应用的图标上停 450 ms → 那一格长出文件夹底板，松开合成文件夹并打开改名；
//   落在文件夹上 → 文件夹放大，松开放进去；
//   自定义排列和文件夹卡片里：落在格子两侧或空隙 → 其他格子让位，松开就放在这里；按字母时只能合成 / 放入 / 移出，松开回原位；
//   从卡片里拖到卡片外 → 卡片收起，松开移出文件夹（自定义放在松开的位置，按字母回到自己的字母段）；
//   靠近滚动区上下边缘自动滚动；Esc 取消。
// 拿起和放下是一段连贯的物理过程（2026-12-10 重做，用户录屏反馈「松手瞬间跳回格子、名字瞬间消失和出现」）：
//   拿起：浮起的图标从原位、原大小（悬停时 1.05）出现，弹到 1.08（--dur-normal --ease-spring），阴影淡入；原格图标同一帧换掉（被浮起的图标盖着），名字淡出（--dur-fast）。
//   放下：浮起的图标从松手处飞到最终格子（服务改完、重排以后再量，让位后的新位置、滚动偏移都算在内），同时缩回 1 倍、阴影淡出
//     （--ease-glide，时长按距离在 --dur-normal 到 --dur-slow 之间）；到位那一帧拆掉浮起的图标、换回格子里的图标，名字再淡入。
//     放进 / 合成文件夹：缩进文件夹图标里这个应用的小格（缩到 18/52、后半程淡出），到了再放大一下文件夹 / 打开改名。
//   飞回途中再按下、开始新的拖动、收起面板或落点被重排挪走：立刻收尾（拖动层清空、格子恢复）。
//   选中框（2026-12-11，用户反馈「飞回格子后高亮框突然出现」）：拿起时淡出（--dur-fast --ease-smooth，和名字淡出同一节奏）；
//     飞行中藏着；到位那一帧在选中的格子上淡入（--dur-fast --ease-smooth，和名字淡入同一节奏、同一帧开始），不从别处滑过来。
//     飞行中指针挪到了别的格子上：到位时直接在指针下那一格淡入（选中它，图标悬停放大），不先在落点出现再滑过去；指针没动就在落点。
//     合成文件夹：主区不出选中框，等改名卡片打开（卡片里的选中框随卡片出现）。
//     被打断：再按下、落点挪走 → 照样和名字一起淡入（按下后接着拖，就从当时的透明度淡出，不闪一下）；新的拖动、收起 → 不出现。
//     淡入淡出都在合成层上，结束值确定（0 或 1），中途被新的动作接手也从当时的值接着走，不会停在半透明。
//   动画都在合成层上（浮起的图标的 Translation / Scale / Opacity、阴影、名字的透明度），不逐帧重排。
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;
using Windows.Foundation;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    /// <summary>拿起后浮起的图标比原来大 8%。</summary>
    const float LiftScale = 1.08f;
    const double IconSize = 52;

    /// <summary>浮起的图标：XAML 只管跟手的位置（DragLayer 里的 Canvas.Left / Top），拿起、飞回的缩放、位移、透明度和阴影都在合成层上。</summary>
    sealed class Ghost
    {
        public required Grid El;
        public required Border ShadowHost;
        public required Visual Visual;
        public required DropShadow Shadow;
        public required List<IDisposable> Parts;
        public Point At;   // 左上角（Root 坐标，跟手的位置）
    }

    sealed class DragState
    {
        public required string Id;
        public required Tile Source;
        public required Point Offset;
        public required Ghost Ghost;
        public string? From;          // 从哪个文件夹拖出来的
        public bool InCard;           // 还在卡片里拖
        public bool Left;             // 拖出了卡片
        public Tile? Target;
        public string? Zone;          // into / merge / edge
        public bool Merge;            // 停够 450 ms，松开就合成
        public DispatcherQueueTimer? Timer;
        public long LastReorder;
        public List<string> StartOrder = [];
        public List<string> StartCard = [];
    }

    /// <summary>飞回途中：浮起的图标飞向 Target（图标左上角，Root 坐标），到了交给 Tile（放入 / 合成时 Tile 为空，缩进文件夹）。</summary>
    sealed class Landing
    {
        public required Ghost Ghost;
        public Tile? Tile;
        public bool Card;
        public double Icon;           // 飞行中落点格子图标的透明度：按字母回原位时留着 0.3 的淡影，其余空着等交接
        public Point? Target;
        public Action? Then;          // 到位以后：放大文件夹、打开新文件夹改名
        public bool Opens;            // 到位以后打开文件夹卡片（合成）：主区不出选中框
        public Tile? Hover;           // 飞行中指针停到的格子（指针动过才记）：到位时选中框出现在这一格
        public bool Hovered;          // 飞行中指针动过（Hover 为空 = 挪到了格子以外）
    }

    sealed record PressState(Tile Tile, Point Start, bool Card);

    DragState? drag;
    PressState? press;
    Landing? landing;
    /// <summary>图标或名字被藏起来的格子（拿起的原格、飞回途中的落点），收尾时全部还原。</summary>
    readonly HashSet<Tile> dimmed = [];

    Tile? HitTile(bool card, Point p)
    {
        foreach (var t in card ? cardTiles : tiles)
            if (t.At.Contains(p)) return t;
        return null;
    }

    void OnBoardPressed(object sender, PointerRoutedEventArgs e)
    {
        Land();   // 飞回途中又按下：立刻收尾
        EndMorph();   // 解散过渡也是
        var point = e.GetCurrentPoint((UIElement)sender);
        DiscardFrostPress();
        if (drag is not null) return;
        bool card = ReferenceEquals(sender, CardBoard);
        if (!card && openFolder is not null) return;
        if (HitTile(card, point.Position) is not { } t) return;
        var start = e.GetCurrentPoint(Root).Position;
        if (!point.Properties.IsLeftButtonPressed)
        {
            if (point.Properties.IsRightButtonPressed) PrepareFrostPress(t, true, start, e.Pointer.PointerId);
            return;
        }
        if (t.Folder is not null) PrepareFrostPress(t, false, start, e.Pointer.PointerId);
        press = new(t, start, card);
        Root.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    void OnRootMoved(object sender, PointerRoutedEventArgs e)
    {
        MovePress(e.Pointer.PointerId, e.GetCurrentPoint(Root).Position);
    }

    void MovePress(uint pointer, Point p)
    {
        DiscardMovedFrost(pointer, p);
        if (press is { } pr && drag is null)
        {
            double dx = p.X - pr.Start.X, dy = p.Y - pr.Start.Y;
            if (dx * dx + dy * dy > 36 && !Searching && !pr.Tile.Hidden && library is not null) BeginDrag(pr, p);
        }
        if (drag is not null) MoveDrag(p);
    }

    void OnRootReleased(object sender, PointerRoutedEventArgs e)
    {
        ReleasePress(e.Pointer.PointerId, e.GetCurrentPoint(Root).Position);
        Root.ReleasePointerCaptures();
    }

    void ReleasePress(uint pointer, Point p)
    {
        if (drag is not null) { EndDrag(); }
        else if (press is { } pr)
        {
            // 松开时还在同一格上：选中并打开
            var board = pr.Card ? CardBoard : Board;
            var local = Root.TransformToVisual(board).TransformPoint(p);
            if (HitTile(pr.Card, local) == pr.Tile)
            {
                var list = pr.Card ? cardTiles : tiles;
                Select(list.IndexOf(pr.Tile), scroll: false);
                _ = Activate(pr.Tile);
            }
        }
        press = null;
        EndFrostPress(pointer);
    }

    void OnRootCaptureLost(object sender, PointerRoutedEventArgs e) => LoseCapture(e.Pointer.PointerId);

    // 失去捕获（别的窗口抢走鼠标、系统取消）：同 Esc，取消拖动、飞回原位
    void LoseCapture(uint pointer)
    {
        EndFrostPress(pointer);
        press = null;
        if (drag is not null) CancelDrag(render: true);
    }

    void DiscardMovedFrost(uint pointer, Point point)
    {
        if (frostPress is not { Pointer: { } id } f || id != pointer) return;
        double dx = point.X - f.Start.X, dy = point.Y - f.Start.Y;
        if (dx * dx + dy * dy > 36) DiscardFrostPress();
    }

    void EndFrostPress(uint pointer)
    {
        if (frostPress is not { Pointer: { } id } f || id != pointer) return;
        // 左键在 Released 内打开。右键由同一轮输入的 RightTapped 认领，排在它之后清理未认领的批次。
        if (!f.Menu) DiscardFrostPress();
        else DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (ReferenceEquals(f, frostPress)) DiscardFrostPress();
        });
    }

    // ---------------- 拿起 ----------------

    void BeginDrag(PressState pr, Point p)
    {
        var t = pr.Tile;
        // 按字母时文件夹的位置由名字决定，不能拖
        if (t.Folder is not null && !custom) { press = null; return; }
        Land(reveal: false);   // 飞回途中开始新的拖动：选中框不在落点闪一下，直接接着藏
        EndMorph(follow: false);
        HideMenu();
        float from = hovered == t ? HoverScale : 1;   // 从看到的大小开始浮起，不先缩一下
        Hover(null);
        var at = IconAt(t);
        var g = MakeGhost(t);
        DragLayer.Children.Add(g.El);
        drag = new DragState
        {
            Id = t.Id, Source = t, Ghost = g, Offset = new Point(pr.Start.X - at.X, pr.Start.Y - at.Y),
            From = parentOf.GetValueOrDefault(t.Id), InCard = pr.Card, StartOrder = [.. order], StartCard = [.. cardItems],
        };
        Look(t, pr.Card || custom ? 0 : 0.3, 0, animate: true);
        highlight.Hide(fade: true);   // 和名字一起淡出（--dur-fast），不一下子消失
        cardHighlight.Hide(fade: true);
        Lift(g, from);
        MoveDrag(p);
    }

    /// <summary>
    /// 格子图标在 Root 里的左上角：按排版位置算（不含悬停放大、不含让位滑动中的偏移），也就是它最终停下的地方。
    /// 从格子所在的画布 + 格子的排版位置 At 算，不量格子自己：刚重排的格子身上挂着让位滑动（合成层 Translation，起点是旧位置），
    /// 量格子自己会量到滑动起点（取消 / 失去捕获时复原顺序、格子大段滑回原位，飞到了旧位置，2026-12-10 落点录帧探针查出）。
    /// </summary>
    Point IconAt(Tile t)
    {
        var board = t.Root.Parent as UIElement ?? (cardTiles.Contains(t) ? CardBoard : Board);
        return board.TransformToVisual(Root).TransformPoint(new Point(t.At.X + (t.At.Width - IconSize) / 2, t.At.Y + 12));
    }

    Ghost MakeGhost(Tile t)
    {
        var icon = new Grid { Width = IconSize, Height = IconSize };
        FillIcon(icon, t.App, t.Folder);
        var shadowHost = new Border { Width = IconSize, Height = IconSize };
        var el = new Grid { Width = IconSize, Height = IconSize, IsHitTestVisible = false };
        el.Children.Add(shadowHost);
        el.Children.Add(icon);
        var visual = ElementCompositionPreview.GetElementVisual(el);
        var c = visual.Compositor;
        var parts = new List<IDisposable>();
        T Keep<T>(T value) where T : IDisposable { parts.Add(value); return value; }
        // 阴影（原型 0 12px 28px rgb(0 0 0 / 0.3)）：真实图标照它自己的透明边，渐变图块、Pane 能力、文件夹是圆角 13 的方块
        var shadow = Keep(c.CreateDropShadow());
        shadow.Color = Microsoft.UI.Colors.Black;
        shadow.BlurRadius = 28;
        shadow.Offset = new Vector3(0, 12, 0);
        shadow.Opacity = 0;
        if (icon.Children is [Image image]) shadow.Mask = Keep(image.GetAlphaMask());
        else
        {
            var shape = Keep(c.CreateRoundedRectangleGeometry());
            shape.Size = new Vector2((float)IconSize);
            shape.CornerRadius = new Vector2(13);
            var fill = Keep(c.CreateSpriteShape(shape));
            fill.FillBrush = Keep(c.CreateColorBrush(Microsoft.UI.Colors.White));
            var mask = Keep(c.CreateShapeVisual());
            mask.Size = new Vector2((float)IconSize);
            mask.Shapes.Add(fill);
            var surface = Keep(c.CreateVisualSurface());
            surface.SourceVisual = mask;
            surface.SourceSize = new Vector2((float)IconSize);
            shadow.Mask = Keep(c.CreateSurfaceBrush(surface));
        }
        var sprite = Keep(c.CreateSpriteVisual());
        sprite.Size = new Vector2((float)IconSize);
        sprite.Shadow = shadow;
        ElementCompositionPreview.SetElementChildVisual(shadowHost, sprite);
        ElementCompositionPreview.SetIsTranslationEnabled(el, true);
        visual.CenterPoint = new Vector3((float)IconSize / 2, (float)IconSize / 2, 0);
        return new Ghost { El = el, ShadowHost = shadowHost, Visual = visual, Shadow = shadow, Parts = parts };
    }

    // 拿起：从原大小弹到 1.08（--dur-normal --ease-spring），阴影淡入（--dur-normal --ease-smooth）
    static void Lift(Ghost g, float from)
    {
        var c = g.Visual.Compositor;
        g.Visual.Scale = new Vector3(from, from, 1);
        var scale = c.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1, new Vector3(LiftScale, LiftScale, 1), PaneSwitch.Ease(c, "PaneEaseSpring"));
        scale.Duration = Dur("PaneDurNormal");
        g.Visual.StartAnimation("Scale", scale);
        var shade = c.CreateScalarKeyFrameAnimation();
        shade.InsertKeyFrame(1, 0.3f, PaneSwitch.Ease(c, "PaneEaseSmooth"));
        shade.Duration = Dur("PaneDurNormal");
        g.Shadow.StartAnimation("Opacity", shade);
    }

    void DropGhost(Ghost g)
    {
        DragLayer.Children.Remove(g.El);
        ElementCompositionPreview.SetElementChildVisual(g.ShadowHost, null);
        for (int i = g.Parts.Count - 1; i >= 0; i--) g.Parts[i].Dispose();
        g.Parts.Clear();
    }

    /// <summary>
    /// 格子的样子：图标透明度直接换（这时浮起的图标正盖在它上面，换的那一帧看不出来），名字在合成层上淡入淡出（--dur-fast --ease-smooth）。
    /// 图标用 XAML 透明度（它的缩放用了 XAML 的 Scale，同一元素不能再动合成视觉），名字用合成视觉的透明度。
    /// </summary>
    void Look(Tile t, double icon, float name, bool animate)
    {
        t.Icon.Opacity = icon * (t.Hidden ? 0.45 : 1);
        var v = ElementCompositionPreview.GetElementVisual(t.Label);
        if (animate) Fade(v, name, Dur("PaneDurFast"));
        else { v.StopAnimation("Opacity"); v.Opacity = name; }
        if (icon >= 1 && name >= 1) dimmed.Remove(t); else dimmed.Add(t);
    }

    // 拖动中的原格（重画后可能是新建的格子）：图标空着或留淡影、名字直接藏起来；已经是这个样子就不动（不打断正在播的淡出）
    void Lifted(Tile t, double icon)
    {
        if (dimmed.Contains(t) && Math.Abs(t.Icon.Opacity - icon) < 0.01) return;
        Look(t, icon, 0, animate: false);
    }

    void RestoreLooks(Tile? except = null)
    {
        foreach (var t in dimmed.ToList())
            if (t != except) Look(t, 1, 1, animate: false);
    }

    void MoveDrag(Point p)
    {
        if (drag is not { } d) return;
        d.Ghost.At = new Point(p.X - d.Offset.X, p.Y - d.Offset.Y);
        Canvas.SetLeft(d.Ghost.El, d.Ghost.At.X);
        Canvas.SetTop(d.Ghost.El, d.Ghost.At.Y);

        // 从卡片里拖到卡片外：卡片收起，之后就在主区里拖
        if (d.InCard && openFolder is not null)
        {
            var at = Card.TransformToVisual(Root).TransformPoint(default);
            if (p.X < at.X - 8 || p.X > at.X + Card.ActualWidth + 8 || p.Y < at.Y - 8 || p.Y > at.Y + Card.ActualHeight + 8)
            {
                d.InCard = false;
                d.Left = true;
                SetTarget(null, null);
                openFolder = null;
                cardTiles = [];
                cardHighlight.Hide();
                HideCard();
                if (custom && !order.Contains(d.Id)) order.Add(d.Id);
                Render(flip: true);
            }
        }
        AutoScroll(p);

        bool inCard = d.InCard;
        var board = inCard ? CardBoard : Board;
        var local = Root.TransformToVisual(board).TransformPoint(p);
        var over = HitTile(inCard, local);
        if (over?.Id == d.Id) over = null;
        string? zone = null;
        if (over is not null)
        {
            // 图标中心区（左右各放宽 4、上下 6）算「落在上面」，其余算格子两侧
            double cx = over.At.X + over.At.Width / 2, top = over.At.Y + 12;
            bool center = local.X > cx - 30 && local.X < cx + 30 && local.Y > top - 6 && local.Y < top + 58;
            bool draggingFolder = d.Source.Folder is not null;
            zone = !center ? "edge"
                : draggingFolder ? null                       // 文件夹不能放进文件夹，也不和应用合成
                : over.Folder is not null ? "into"
                : inCard ? null : "merge";
        }
        SetTarget(over, zone);
        bool free = inCard || custom;
        if (free && (zone == "edge" || over is null)) Reorder(local, inCard);
        Foot();
    }

    void SetTarget(Tile? t, string? zone)
    {
        if (drag is not { } d || d.Target == t && d.Zone == zone) return;
        if (d.Target is { } old) { old.Plate.Opacity = 0; old.Plate.Scale = new Vector3(0.8f, 0.8f, 1); old.Icon.Scale = Vector3.One; }
        d.Timer?.Stop();
        d.Merge = false;
        d.Target = t;
        d.Zone = zone;
        if (t is null) return;
        if (zone == "into") { t.Plate.Opacity = 1; t.Plate.Scale = Vector3.One; t.Icon.Scale = new Vector3(1.1f, 1.1f, 1); }
        if (zone == "merge")
        {
            d.Timer ??= DispatcherQueue.CreateTimer();
            d.Timer.Interval = TimeSpan.FromMilliseconds(450);
            d.Timer.IsRepeating = false;
            d.Timer.Tick -= OnMergeTick;
            d.Timer.Tick += OnMergeTick;
            d.Timer.Start();
        }
    }

    void OnMergeTick(DispatcherQueueTimer sender, object args)
    {
        if (drag is not { Zone: "merge", Target: { } t } d) return;
        d.Merge = true;
        t.Plate.Opacity = 1;
        t.Plate.Scale = Vector3.One;
        t.Icon.Scale = new Vector3(0.86f, 0.86f, 1);
        Foot();
    }

    // 让位：按指针找最近的格子，放在它前面或后面（140 ms 内只挪一次，免得来回抖）
    void Reorder(Point local, bool inCard)
    {
        if (drag is not { } d || Environment.TickCount64 - d.LastReorder < 140) return;
        var list = (inCard ? cardTiles : tiles).Where(t => t.Id != d.Id && !t.Hidden).ToList();
        if (list.Count == 0) return;
        Tile? best = null;
        double bd = double.MaxValue;
        foreach (var t in list)
        {
            double dx = local.X - (t.At.X + t.At.Width / 2), dy = local.Y - (t.At.Y + t.At.Height / 2), dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < bd) { bd = dist; best = t; }
        }
        if (best is null || bd > 140) return;
        bool after = local.X > best.At.X + best.At.Width / 2;
        var arr = inCard ? cardItems : order;
        int from = arr.IndexOf(d.Id);
        if (from < 0) return;
        arr.RemoveAt(from);
        int to = arr.IndexOf(best.Id) + (after ? 1 : 0);
        arr.Insert(to, d.Id);
        if (to == from) return;
        d.LastReorder = Environment.TickCount64;
        if (inCard) RenderCard(flip: true); else Render(flip: true);
    }

    void AutoScroll(Point p)
    {
        if (drag is not { } d) return;
        var sv = d.InCard ? CardScroller : Scroller;
        var at = sv.TransformToVisual(Root).TransformPoint(default);
        if (p.Y < at.Y + 40) sv.ChangeView(null, Math.Max(0, sv.VerticalOffset - 12), null, true);
        else if (p.Y > at.Y + sv.ActualHeight - 40) sv.ChangeView(null, sv.VerticalOffset + 12, null, true);
    }

    string DropText()
    {
        if (drag is not { } d) return "";
        if (d.Zone == "into" && d.Target is { } t) return string.Format(Strings.AppLibrary_DropInto, t.Name);
        if (d.Merge) return Strings.AppLibrary_DropMerge;
        if (d.Left && d.From is { } f && folders.TryGetValue(f, out var folder)) return string.Format(Strings.AppLibrary_DropOut, folder.Name);
        if (d.InCard || custom) return Strings.AppLibrary_DropReorder;
        return Strings.AppLibrary_DragHint;
    }

    // ---------------- 放下 ----------------

    void EndDrag()
    {
        if (drag is not { } d || library is null) return;
        // 落点先记下来：Release 会复原落点格子的样子，顺带清掉 Target / Zone / Merge（以前就是先清后读，拖进、合成文件夹从没生效过）
        var (target, zone, merge) = (d.Target, d.Zone, d.Merge);
        // 拖出了卡片（移出、放进别的文件夹、和别的应用合成）：原文件夹可能因此只剩一个应用而解散，先记下它现在的样子（重排后播解散过渡）
        var shot = d.Left ? ShotFolder(d.From) : null;
        var g = Release(d);
        string? open = null, into = null;
        if (zone == "into" && target is { Folder: { } folder })
        {
            library.MoveToFolder(d.Id, folder.Id);
            into = folder.Id;
        }
        else if (merge && target is { App: { } other })
        {
            // 名字：两个应用在开始菜单的同一个文件夹里就用它，否则「新建文件夹」
            var mine = d.Source.App?.StartMenuFolder;
            var name = mine is not null && string.Equals(mine, other.StartMenuFolder, StringComparison.OrdinalIgnoreCase) ? mine : Strings.AppLibrary_NewFolder;
            open = library.CreateFolder(name, [other.Item.Id, d.Id]);
            if (open is { Length: 0 }) open = null;
        }
        else if (d.Left) library.MoveOut(d.Id, custom ? order.IndexOf(d.Id) : -1);
        else if (d.InCard)
        {
            int i = cardItems.IndexOf(d.Id);
            if (i >= 0 && !cardItems.SequenceEqual(d.StartCard)) library.Move(d.Id, i);
        }
        else if (custom)
        {
            int i = order.IndexOf(d.Id);
            if (i >= 0 && !order.SequenceEqual(d.StartOrder)) library.Move(d.Id, i);
        }
        // 先让服务改完、格子重排好，再按最终位置飞；选中落点，选中框等到位了再出现
        Update(flip: true);
        Dissolve(shot, exclude: d.Id);   // 拖出的这个照常飞到落点，选中框跟它走
        var list = ActiveTiles;
        int at = list.FindIndex(t => t.Id == (open ?? into ?? d.Id));
        Select(at >= 0 ? at : ActiveSelected, scroll: false, animate: false);
        HideHighlight();
        if (open is not null) FlyInto(g, open, d.Id, () => OpenFolder(open, rename: true), opens: true);   // 飞进新文件夹，到了再打开改名
        else if (into is not null) FlyInto(g, into, d.Id, () => Pulse(into));               // 缩进文件夹，到了再轻轻放大一下
        else FlyHome(g, d);
    }

    void CancelDrag(bool render)
    {
        if (drag is not { } d) return;
        var g = Release(d);
        order = d.StartOrder;
        cardItems = d.StartCard;
        if (!render) { DropGhost(g); return; }
        Update(flip: true);
        // 选中飞回的那一格（拖出卡片后取消：缩回的那个文件夹），选中框到位后在那里淡入；以前留在拖动前的选中项上，选中框会在别处冒出来
        var list = ActiveTiles;
        int at = list.FindIndex(t => t.Id == d.Id);
        if (at < 0 && parentOf.GetValueOrDefault(d.Id) is { } parent) at = list.FindIndex(t => t.Id == parent);
        Select(at >= 0 ? at : ActiveSelected, scroll: false, animate: false);
        HideHighlight();
        FlyHome(g, d);
    }

    // 松手 / 取消：停掉合成计时、复原落点的样子和原格，交出浮起的图标（接着飞）。
    // 原格先恢复、飞的时候再把落点格子藏起来，都在同一段同步代码里，不露一帧
    Ghost Release(DragState d)
    {
        d.Timer?.Stop();
        SetTarget(null, null);
        drag = null;
        press = null;
        RestoreLooks();
        return d.Ghost;
    }

    // 飞回自己的格子：卡片里的回卡片，主区的回主区；拖出卡片后取消（又回到了文件夹里）就缩回那个文件夹
    void FlyHome(Ghost g, DragState d)
    {
        bool card = d.InCard && openFolder is not null;
        var home = (card ? cardTiles : tiles).Find(t => t.Id == d.Id);
        if (home is null)
        {
            var parent = parentOf.GetValueOrDefault(d.Id);
            if (parent is not null && tiles.Exists(t => t.Id == parent)) FlyInto(g, parent, d.Id, null);
            else Fly(g, new Landing { Ghost = g }, null, 1);
            return;
        }
        // 按字母在主区里拖：原格一直留着 0.3 的淡影，飞回到淡影上再换（不先把淡影抹掉）
        bool faint = !card && !custom && !d.Left;
        Fly(g, new Landing { Ghost = g, Tile = home, Card = card, Icon = faint ? 0.3 : 0 }, IconAt(home), 1);
    }

    // 缩进文件夹：飞到文件夹图标里这个应用的小格（2 × 2 拼图，18 见方、间距 4、左上 6），不在前四个就飞到中心；缩到小格大小
    void FlyInto(Ghost g, string folderId, string appId, Action? then, bool opens = false)
    {
        var l = new Landing { Ghost = g, Then = then, Opens = opens };
        if (tiles.Find(t => t.Id == folderId) is not { } ft) { Fly(g, l, null, 1); return; }
        var at = IconAt(ft);
        int i = folders.TryGetValue(folderId, out var f) ? FolderVisibleItems(f).ToList().IndexOf(appId) : -1;
        const double mini = 18;
        var slot = i is >= 0 and < 4 ? new Point(at.X + 6 + i % 2 * 22, at.Y + 6 + i / 2 * 22) : new Point(at.X + 17, at.Y + 17);
        // 浮起的图标绕中心缩放：中心对准小格中心
        Fly(g, l, new Point(slot.X + mini / 2 - IconSize / 2, slot.Y + mini / 2 - IconSize / 2), (float)(mini / IconSize));
    }

    /// <summary>
    /// 从跟手的位置飞到 to（缩放 1 时图标的左上角），同时缩到 scale、阴影淡出；to 为空时原地淡出（落点看不见）。
    /// 位移、缩放 --ease-glide（缩进文件夹时缩放 --ease-smooth、后半程淡出），时长按距离；全部结束后收尾（Land）。
    /// </summary>
    void Fly(Ghost g, Landing l, Point? to, float scale)
    {
        landing = l;
        l.Target = to;
        if (l.Tile is { } home) Look(home, l.Icon, 0, animate: false);
        var v = g.Visual;
        var c = v.Compositor;
        var smooth = PaneSwitch.Ease(c, "PaneEaseSmooth");
        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        TimeSpan time;
        if (to is not { } target)
        {
            time = Dur("PaneDurFast");
            var shrink = c.CreateVector3KeyFrameAnimation();
            shrink.InsertKeyFrame(1, new Vector3(0.9f, 0.9f, 1), smooth);
            shrink.Duration = time;
            v.StartAnimation("Scale", shrink);
            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1, 0, smooth);
            fade.Duration = time;
            v.StartAnimation("Opacity", fade);
        }
        else
        {
            double dx = target.X - g.At.X, dy = target.Y - g.At.Y;
            time = FlightTime(Math.Sqrt(dx * dx + dy * dy));
            bool absorb = l.Tile is null;
            var glide = PaneSwitch.Ease(c, "PaneEaseGlide");
            var move = c.CreateVector3KeyFrameAnimation();
            move.InsertKeyFrame(1, new Vector3((float)dx, (float)dy, 0), glide);
            move.Duration = time;
            v.StartAnimation("Translation", move);
            var size = c.CreateVector3KeyFrameAnimation();
            size.InsertKeyFrame(1, new Vector3(scale, scale, 1), absorb ? smooth : glide);
            size.Duration = time;
            v.StartAnimation("Scale", size);
            if (absorb)
            {
                var fade = c.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0.45f, 1);
                fade.InsertKeyFrame(1, 0, smooth);
                fade.Duration = time;
                v.StartAnimation("Opacity", fade);
            }
            // 落点不在滚动区的可见范围里（按字母移出到别的字母段、取消时原位已滚走）：拖动层按滚动区裁切，像滑进内容里
            var sv = l.Card ? CardScroller : Scroller;
            var view = sv.TransformToVisual(Root).TransformBounds(new Rect(0, 0, sv.ActualWidth, sv.ActualHeight));
            double half = IconSize * scale / 2, cx = target.X + IconSize / 2, cy = target.Y + IconSize / 2;
            if (cx - half < view.Left || cy - half < view.Top || cx + half > view.Right || cy + half > view.Bottom)
                DragLayer.Clip = new RectangleGeometry { Rect = view };
        }
        var shade = c.CreateScalarKeyFrameAnimation();
        shade.InsertKeyFrame(1, 0, smooth);
        shade.Duration = time;
        g.Shadow.StartAnimation("Opacity", shade);
        batch.End();
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            if (ReferenceEquals(landing, l)) Land(settle: true);
        };
    }

    // 飞行时长：近处（120 以内）--dur-normal，远处（480 以上）--dur-slow，中间按距离插值
    static TimeSpan FlightTime(double distance)
    {
        double near = Dur("PaneDurNormal").TotalMilliseconds, far = Dur("PaneDurSlow").TotalMilliseconds;
        return TimeSpan.FromMilliseconds(near + (far - near) * Math.Clamp((distance - 120) / 360, 0, 1));
    }

    /// <summary>
    /// 收尾：拆掉浮起的图标，落点格子同一帧换回自己的图标（没有过渡），名字淡入，选中框和名字同一帧开始淡入（reveal，新的拖动接手时不出）；接着做到位后的事（follow，收起面板时不做）。
    /// 飞到一半被打断（再按下、新的拖动、收起、落点挪走）也走这里，立刻落定。
    /// 自然飞到（settle）时，到位后的事等交接这一帧画出去再做：合成文件夹后打开改名卡片要排版卡片、拍磨砂快照，
    /// JIT 下 40～80 ms（NativeAOT 15～28 ms），放在同一帧会把交接那一帧一起拖住（PANE-59 实测）。
    /// 还没做就被打断（再按下、新的拖动），打断时先补做，先后顺序和以前一样；收起面板就不做了。
    /// </summary>
    void Land(bool follow = true, bool settle = false, bool reveal = true)
    {
        if (settling is { } pending) { settling = null; if (follow) pending(); }
        if (landing is not { } l) return;
        landing = null;
        DropGhost(l.Ghost);
        DragLayer.Clip = null;
        var home = l.Tile;
        RestoreLooks(home);
        if (home is not null) Look(home, 1, 1, animate: follow);
        // 选中框（飞行中藏着）：出现在选中的格子上，不从别处滑过来；自然到位时和名字同一帧开始淡入。
        // 飞行中指针挪到了别的格子上：选中指针下那一格（同悬停），选中框直接在那里出现
        bool opens = follow && l.Opens && l.Then is not null;
        if (reveal && showing && drag is null && menuFor is null && !opens)
        {
            int at = ActiveSelected;
            if (l.Hovered && l.Hover is { } h && ActiveTiles.IndexOf(h) is >= 0 and var hi) { at = hi; Hover(h); }
            Select(at, scroll: false, animate: false, fade: true);
        }
        if (!follow || l.Then is not { } then) return;
        if (!settle) { then(); return; }
        settling = then;
        AfterFrame(() =>
        {
            if (!ReferenceEquals(settling, then)) return;
            settling = null;
            then();
        });
    }

    /// <summary>飞到以后、等交接那一帧画出去再做的事（见 Land）。</summary>
    Action? settling;

    // 下一帧画完再做：Rendering 在这一帧排版、提交之前触发，从这里排进队列的活要等这一帧提交以后才轮到
    void AfterFrame(Action action)
    {
        EventHandler<object>? tick = null;
        tick = (_, _) =>
        {
            CompositionTarget.Rendering -= tick;
            DispatcherQueue.TryEnqueue(() => action());
        };
        CompositionTarget.Rendering += tick;
    }

    void HideHighlight() { highlight.Hide(); cardHighlight.Hide(); }

    // 飞回途中重画（服务发来变更、窗口变宽、切换排列……）：落点格子可能重建了，照样藏着；落点挪了位置就直接收尾，不飞到旧位置去
    void KeepLanding(bool card)
    {
        if (landing is not { Tile: { } t } l || l.Card != card) return;
        var now = (card ? cardTiles : tiles).Find(x => x.Id == t.Id);
        if (now is null || l.Target is not { } target) { Land(); return; }
        if (now != t)
        {
            dimmed.Remove(t);
            l.Tile = now;
            Look(now, l.Icon, 0, animate: false);
        }
        var at = IconAt(now);
        if (Math.Abs(at.X - target.X) > 0.5 || Math.Abs(at.Y - target.Y) > 0.5) Land();
    }

    // ---------------- 设计预览：PANE_DESIGN_APPLIBRARY=drop=种类 ----------------
    // 用真的按下 / 移动 / 松开流程模拟一次拖动，看拿起和每一种落点的收尾（录连续帧逐帧看）：
    // reorder 自定义换位、alpha 按字母松手回原位、cancel Esc 取消、lost 失去捕获、into 放进文件夹、merge 合成文件夹、
    // out 从卡片拖出移出文件夹、card 卡片里换位、press 飞回途中又按下、redrag 飞回途中开始新的拖动、close 飞回途中收起面板；
    // 解散文件夹的过渡（Dissolve.cs）：dissolve 从只有两个应用的文件夹里拖一个到卡片外松手（文件夹自动解散），
    // ungroup 对一个三个以上应用的文件夹点右键「解散文件夹」（先开合一次操作列表，菜单收起后再执行，录帧里不混进菜单一下消失的那一帧）。
    internal async Task DesignDrop(string kind)
    {
        if (kind != "alpha" && !custom) SetMode(true, save: false);
        if (kind == "alpha" && custom) SetMode(false, save: false);
        await Task.Delay(400);
        var apps = tiles.Where(t => t.Folder is null && !t.Hidden).ToList();
        var dirs = tiles.Where(t => t.Folder is not null).ToList();
        Point Center(Tile t) { var p = IconAt(t); return new Point(p.X + IconSize / 2, p.Y + IconSize / 2); }
        Point Edge(Tile t, bool after = false) { var p = t.Root.TransformToVisual(Root).TransformPoint(default); return new Point(p.X + (after ? t.At.Width - 6 : 6), p.Y + 40); }
        // 目标每一步重新量（自定义排列里经过别的格子会让位，目标格子可能挪了），停在目标上再等 hold
        async Task Move(Tile t, bool card, Func<Point> target, int hold = 120)
        {
            var from = Center(t);
            press = new(t, from, card);
            const int steps = 18;
            for (int i = 1; i <= steps; i++)
            {
                double k = i / (double)steps, e = 1 - (1 - k) * (1 - k);
                var to = target();
                MovePress(1, new Point(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e));
                await Task.Delay(16);
            }
            for (int i = 0; i < 3; i++) { await Task.Delay(160); MovePress(1, target()); }
            await Task.Delay(hold);
        }
        Tile? Folder(int min) => dirs.FirstOrDefault(f => f.Folder!.Items.Count >= min && f.Folder.Id != AppLibraryIds.PaneFolder);
        switch (kind)
        {
            case "reorder" or "press" or "redrag" or "close":
                await Move(apps[0], false, () => Edge(apps[Math.Min(5, apps.Count - 1)], after: true));
                ReleasePress(1, default);
                await Task.Delay(kind == "reorder" ? 600 : 70);
                if (kind == "press") { Land(); await Task.Delay(500); }   // 同 OnBoardPressed 的第一步
                if (kind == "redrag") { await Move(apps[3], false, () => Edge(apps[1])); ReleasePress(1, default); await Task.Delay(600); }
                if (kind == "close") CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "alpha":
                var a = apps[Math.Min(2, apps.Count - 1)];
                var c0 = Center(a);
                await Move(a, false, () => new Point(c0.X + 260, c0.Y + 150));
                ReleasePress(1, default);
                await Task.Delay(600);
                break;
            case "cancel" or "lost":
                await Move(apps[1], false, () => Edge(apps[Math.Min(8, apps.Count - 1)]));
                if (kind == "cancel") CancelDrag(render: true);   // 同 Esc
                else LoseCapture(1);
                await Task.Delay(600);
                break;
            case "into" when dirs.Count > 0:
                await Move(apps[1], false, () => Center(dirs[0]), hold: 160);
                ReleasePress(1, default);
                await Task.Delay(700);
                break;
            case "merge" when apps.Count > 3:
                await Move(apps[1], false, () => Center(apps[3]), hold: 560);
                ReleasePress(1, default);
                await Task.Delay(900);
                break;
            case "dissolve" when dirs.FirstOrDefault(x => x.Folder!.Items.Count == 2 && x.Folder.Id != AppLibraryIds.PaneFolder) is { } two:
                OpenFolder(two.Id);
                await Task.Delay(700);
                await Move(cardTiles[0], true, () => Edge(tiles[1]));
                ReleasePress(1, default);
                await Task.Delay(800);
                break;
            case "ungroup" when Folder(3) is { } g:
                Select(tiles.IndexOf(g), scroll: false, animate: false);
                await OpenMenu(g, null);
                await Task.Delay(500);
                HideMenu();
                await Task.Delay(300);
                menuTile = g;
                menuRows = Rows(g);
                await RunMenu(menuRows.FindIndex(r => r.Id == "ungroup"));
                menuTile = null;
                await Task.Delay(800);
                break;
            case "out" or "card" when Folder(3) is { } f:
                OpenFolder(f.Id);
                await Task.Delay(700);
                var first = cardTiles[0];
                if (kind == "out") await Move(first, true, () => Edge(tiles[1]));
                else { var third = cardTiles[2]; await Move(first, true, () => Edge(third, after: true)); }
                ReleasePress(1, default);
                await Task.Delay(700);
                break;
        }
    }
}
