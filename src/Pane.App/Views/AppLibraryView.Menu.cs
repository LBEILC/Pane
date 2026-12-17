// 应用库：文件夹卡片、右键 / Ctrl+K 操作列表（设计负责人，2026-12-09，任务 196，原型 prototype/app-library.html，docs/design.md「应用库」）。
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    // ---------------- 文件夹卡片 ----------------
    // 从格子打开：主体压暗，中间一张卡片（缩放 0.96 → 1 + 淡入）；标题直接点着改名（新建时自动进入改名并全选）。
    // Esc / 点卡片外关闭；卡片里两种排列都能拖动排序，拖到卡片外就移出文件夹（Drag.cs）。
    // 卡片和操作列表都是「面板内浮层」：压着的格子局部模糊（RegionFrost）+ 着色 PaneOverlayTintOpacity，磨砂失败时用 0.96 的着色
    // （docs/design.md「面板内浮层的磨砂」）。
    // 出现：浮层先在合成层透明度 0 下排好版，磨砂（快照、拼图、模糊）准备好以后，同一帧挂上磨砂并开始淡入；
    // 磨砂的模糊程度绑在浮层的合成透明度上，淡入淡出逐帧同步，不会先看到实色、再看到清楚的原图、最后才糊掉。
    // 收起：浮层淡到 0（这时磨砂已经和原格子一样）再还原原格子；菜单一下就收，透明度归零和还原在同一帧。

    readonly RegionFrost cardFrost, menuFrost, cardMenuFrost;
    readonly Microsoft.UI.Composition.Visual cardVisual, dimVisual, menuVisual;
    bool cardShown, menuShown;
    int cardFade;

    // 只为当前一次按下保留快照。估算范围只决定提前拍哪些格子，最终拼图仍用排版后的精确范围。
    sealed record FrostPress(Tile Tile, bool Menu, Point Start, uint? Pointer, long Images, RegionFrost.Prefetch Batch);
    FrostPress? frostPress;
    long layoutSettlesAt;
    static long imageRevision;

    void DiscardFrostPress()
    {
        frostPress?.Batch.Dispose();
        frostPress = null;
    }

    void PrepareFrostPress(Tile tile, bool menu, Point point, uint? pointer)
    {
        EndMorph();   // 解散过渡中的格子图标藏着，拍快照前先落定
        DiscardFrostPress();
        if (!showing || drag is not null || menuFor is not null || Environment.TickCount64 < layoutSettlesAt) return;
        bool inCard = openFolder is not null;
        var board = inCard ? CardBoard : Board;
        var layer = menu ? (inCard ? CardMenuFrost : MenuFrost) : CardFrost;
        var frost = menu ? (inCard ? cardMenuFrost : menuFrost) : cardFrost;
        Rect estimate;
        if (menu)
        {
            // 操作列表的行数还可能随异步系统操作改变，估算格子范围即可。
            double h = tile.Folder is null ? (tile.App?.Item.Kind == LauncherItemKind.App ? 480 : 320) : 160;
            var pos = Root.TransformToVisual(layer).TransformPoint(MenuOrigin(point, Menu.Width, h));
            estimate = new Rect(pos.X, pos.Y, Menu.Width, h);
        }
        else
        {
            if (tile.Folder is not { } folder || inCard) return;
            double width = FolderWidth;
            int cols = Math.Max(1, (int)Math.Floor((width - 26) / CardCell));
            int rows = (FolderVisibleItems(folder).Count() + cols - 1) / cols;
            // 标题、提示和留白先按一行估算；大文件夹按现有的卡片限高截住。
            double height = Math.Min(Math.Max(240, Body.ActualHeight - 48), (rows + 1) * CellHeight);
            var pos = CardShell.TransformToVisual(layer).TransformPoint(new Point((CardShell.ActualWidth - width) / 2, (CardShell.ActualHeight - height) / 2));
            estimate = new Rect(pos.X, pos.Y, width, height);
        }
        long now = Environment.TickCount64;
        var moving = ActiveTiles.Where(t => t.ScaleSettlesAt > now).Select(t => (FrameworkElement)t.Root).ToHashSet();
        if (frost.Prepare(board.Children.OfType<FrameworkElement>(), estimate, el => !moving.Contains(el)) is { } batch)
            frostPress = new(tile, menu, point, pointer, imageRevision, batch);
    }

    RegionFrost.Prefetch? TakeFrostPress(FrostPress? expected)
    {
        if (expected is null || !ReferenceEquals(expected, frostPress)) return null;
        frostPress = null;
        if (expected.Images == imageRevision) return expected.Batch;
        expected.Batch.Dispose();
        return null;
    }

    double FolderWidth => Math.Min(520, Math.Max(CardCell * 2 + 26, Body.ActualWidth - 64));

    Point MenuOrigin(Point point, double width, double height) => new(
        Math.Max(8, Math.Min(point.X, Root.ActualWidth - width - 8)),
        Math.Max(8, Math.Min(point.Y, Root.ActualHeight - height - 8)));

    Point MenuAnchor(Tile tile) => tile.Root.TransformToVisual(Root).TransformPoint(new Point(tile.At.Width / 2 - 20, 72));

    // 浮层的合成透明度过渡（--ease-smooth）；done 在过渡结束（或被新的过渡打断）时调用
    static void Fade(Microsoft.UI.Composition.Visual v, float to, TimeSpan duration, Action? done = null)
    {
        var c = v.Compositor;
        var batch = done is null ? null : c.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        var a = c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, to, c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0), new Vector2(0, 1)));
        a.Duration = duration;
        v.StartAnimation("Opacity", a);
        a.Dispose();
        if (batch is null) return;
        batch.End();
        batch.Completed += (_, _) => { batch.Dispose(); done!(); };
    }

    // 乘动效速度（「动效：关闭」是 0.01 倍，过渡几乎立即完成）
    static TimeSpan Dur(string token) => TimeSpan.FromMilliseconds(Math.Max(1, GlassParameters.Token(token) * Speed));

    string? openFolder;
    List<Tile> cardTiles = [];
    List<string> cardItems = [];
    int cardSelected = -1;
    bool titleEditing;

    void OpenFolder(string id, bool rename = false)
    {
        if (!folders.ContainsKey(id)) return;
        var pending = frostPress is { Menu: false } f && f.Tile.Id == id ? f : null;
        HideMenu();
        // 上一张还在淡出：直接收掉（透明度归零、磨砂还原，同一帧），重新来
        cardFade++;
        cardVisual.StopAnimation("Opacity");
        cardVisual.Opacity = 0;
        cardFrost.Clear();
        cardShown = false;
        openFolder = id;
        cardItems = [.. folders[id].Items];
        cardSelected = 0;
        highlight.Hide();
        // 看不见的时候排好版：压暗层和卡片等磨砂好了一起出来（RevealCard）
        Dim.Visibility = Visibility.Visible;
        Card.Visibility = Visibility.Visible;
        Card.IsHitTestVisible = false;
        Card.Scale = new Vector3(0.96f, 0.96f, 1);
        RenderCard(flip: false);
        Card.UpdateLayout();
        Card.CenterPoint = new Vector3((float)Card.ActualWidth / 2, (float)Card.ActualHeight / 2, 0);
        CardScroller.ChangeView(null, 0, null, true);
        Select(0, scroll: false, animate: false);
        FrostCard(TakeFrostPress(pending));
        if (rename) { TitleBox.Focus(FocusState.Programmatic); TitleBox.SelectAll(); }
        else Input.Focus(FocusState.Programmatic);
    }

    // 卡片出现：压暗（--dur-normal）、缩放 0.96 → 1（--dur-normal）、淡入（--dur-fast），同一帧开始；磨砂跟着卡片淡入走
    void RevealCard()
    {
        if (cardShown) return;
        cardShown = true;
        Card.IsHitTestVisible = true;
        Card.Scale = Vector3.One;
        Fade(dimVisual, 1, Dur("PaneDurNormal"));
        Fade(cardVisual, 1, Dur("PaneDurFast"));
    }

    void CloseFolder(bool reselect = true, bool render = true)
    {
        if (openFolder is not { } id) return;
        HideMenu();
        CommitTitle();
        openFolder = null;
        cardTiles = [];
        cardHighlight.Hide();
        HideCard();
        if (!render) return;
        Render(flip: false);
        if (reselect) { int i = tiles.FindIndex(t => t.Id == id); Select(i >= 0 ? i : 0); }
        Input.Focus(FocusState.Programmatic);
    }

    // 卡片和压暗层淡出后再收起，还在打开的就不收。磨砂跟着卡片透明度淡回清楚，卡片淡到 0 再还原原格子
    async void HideCard()
    {
        Fade(dimVisual, 0, Dur("PaneDurNormal"));
        Card.Scale = new Vector3(0.96f, 0.96f, 1);
        Card.IsHitTestVisible = false;
        frostCardQueued = false;
        refreshingCard = false;
        cardFrost.CancelPending();
        cardShown = false;
        int mine = ++cardFade;
        Fade(cardVisual, 0, Dur("PaneDurFast"), () => { if (mine == cardFade && openFolder is null) cardFrost.Clear(); });
        await Task.Delay(Dur("PaneDurNormal"));
        if (openFolder is not null || mine != cardFade) return;
        cardFrost.Clear();
        Dim.Visibility = Visibility.Collapsed;
        Card.Visibility = Visibility.Collapsed;
        CardBoard.Children.Clear();
        cardPool.Clear();
    }

    // 卡片重拍期间换页、打开菜单，都要带上这次重拍，直到当前页提交成功或降级。
    bool refreshingCard;

    void FinishCard(bool ok)
    {
        refreshingCard = false;
        Card.Background = ok ? OverlayFrostProto.Background : OverlaySolidProto.Background;
        RevealCard();
    }

    // 卡片压着的格子换成磨砂。第一次（卡片还看不见）准备好以后同一帧挂上磨砂、卡片开始出现；
    // 重拍（主体重画、卡片变大小）时卡片开着，新的建好了直接换下旧的（模糊程度都跟着卡片透明度，换的那一帧一样）。
    async void FrostCard(RegionFrost.Prefetch? prepared = null)
    {
        if (openFolder is not { } id) { prepared?.Dispose(); return; }
        Card.UpdateLayout();
        if (!showing || drag is not null || Card.ActualWidth <= 0)
        {
            prepared?.Dispose();
            if (!cardShown) { Card.Background = OverlaySolidProto.Background; RevealCard(); }
            return;
        }
        refreshingCard = true;
        if (menuFor != null)
        {
            prepared?.Dispose();
            LayoutMenu();
            return;
        }
        var at = CardShell.TransformToVisual(CardFrost).TransformPoint(new Point(Card.ActualOffset.X, Card.ActualOffset.Y));   // 卡片自己的缩放还在 0.96，按排版位置算
        var region = new Rect(at.X, at.Y, Card.ActualWidth, Card.ActualHeight);
        await cardFrost.Apply(Board.Children.OfType<FrameworkElement>(), region, Card.CornerRadius.TopLeft, cardVisual, ok =>
        {
            if (openFolder != id) return;
            FinishCard(ok);
        }, prepared);
    }

    // 主体重画后（改名、库变了）卡片底下的格子可能换了：这一轮布局之后重拍一次（同一轮里多次请求只拍一次）
    bool frostCardQueued;
    void FrostCardSoon()
    {
        cardFrost.CancelPending();
        if (frostCardQueued) return;
        frostCardQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!frostCardQueued) return;
            frostCardQueued = false;
            FrostCard();
        });
    }

    void RenderCard(bool flip)
    {
        if (openFolder is not { } id || !folders.TryGetValue(id, out var folder)) return;
        if (!titleEditing) TitleBox.Text = folder.Name;
        if (drag is null) cardItems = [.. folder.Items];
        var entries = new List<(FrameworkElement El, Tile? Tile)>();
        var next = new List<Tile>();
        foreach (var item in cardItems.Where(x => apps.ContainsKey(x) && Visible(x)))
            if (TileFor(cardPool, item, false) is { } t) { next.Add(t); entries.Add((t.Root, t)); }
        // 宽 min(520, 主体 - 64)，格子固定 96、居中；高最多主体 - 48，多了在卡片里滚动
        double width = FolderWidth;
        Card.Width = width;
        Card.MaxHeight = Math.Max(240, Body.ActualHeight - 48);
        int cols = Math.Max(1, (int)Math.Floor((width - 26) / CardCell));
        Place(CardBoard, entries, Math.Min(cols, Math.Max(1, entries.Count)), CardCell, CellHeight, flip);
        cardTiles = next;
        Card.UpdateLayout();
        if (drag is { InCard: true } d && cardPool.TryGetValue(d.Id, out var lifted)) Lifted(lifted, 0);
        KeepLanding(true);
        if (cardSelected >= cardTiles.Count) cardSelected = cardTiles.Count - 1;
        if (menuFor is { } target)
        {
            int index = cardTiles.FindIndex(t => t.Id == target);
            if (index < 0)
            {
                HideMenu();
                if (cardSelected < 0) cardHighlight.Hide();
            }
            else
            {
                // 同一应用可能换了位置或图标，按身份跟随，保留菜单页和当前操作。
                menuTile = cardTiles[index];
                cardSelected = index;
                cardHighlight.MoveTo(menuTile.Root, false);
            }
        }
        if (drag is null && landing is null && menuFor is null && cardSelected >= 0) cardHighlight.MoveTo(cardTiles[cardSelected].Root, flip);
        Foot();
    }

    void OnDimPressed(object sender, PointerRoutedEventArgs e)
    {
        if (drag is not null) return;
        e.Handled = true;
        CloseFolder();
    }

    // 文件夹改名：Enter / 点别处保存，Esc 还原；清空了就还原
    void OnTitleFocus(object sender, RoutedEventArgs e)
    {
        titleEditing = true;
        HideClearButton(TitleBox);
        TitleFrame.Background = FillProto.Background;
        TitleFrame.BorderBrush = HoverProto.BorderBrush;
    }

    void OnTitleLostFocus(object sender, RoutedEventArgs e)
    {
        CommitTitle();
        TitleFrame.Background = null;
        TitleFrame.BorderBrush = null;
    }

    void OnTitleEntered(object sender, PointerRoutedEventArgs e) { if (!titleEditing) TitleFrame.Background = HoverProto.Background; }
    void OnTitleExited(object sender, PointerRoutedEventArgs e) { if (!titleEditing) TitleFrame.Background = null; }

    void OnTitleKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) { e.Handled = true; CommitTitle(); Input.Focus(FocusState.Programmatic); }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            titleEditing = false;
            if (openFolder is { } id && folders.TryGetValue(id, out var f)) TitleBox.Text = f.Name;
            Input.Focus(FocusState.Programmatic);
        }
    }

    void CommitTitle()
    {
        if (!titleEditing) return;
        titleEditing = false;
        if (openFolder is not { } id || !folders.TryGetValue(id, out var f)) return;
        var name = TitleBox.Text.Trim();
        if (name.Length == 0 || name == f.Name) { TitleBox.Text = f.Name; return; }
        library?.RenameFolder(id, name);
        Update(flip: false);
    }

    // ---------------- 操作列表 ----------------
    // 右键 / Ctrl+K，样式同托盘菜单（画在面板里）。键盘 ↑↓ 选、Enter 执行、→ 进子菜单、← / Esc 返回或收起。
    // 应用：打开、以管理员身份运行 | 固定到启动器首页、设置快捷键 | 移到文件夹、移出文件夹、在应用库中隐藏 | 打开所在文件夹、复制路径、属性 | 卸载（点两次）。
    // Pane 能力：打开 | 固定、设置快捷键、在托盘菜单中显示 | 移到文件夹、移出文件夹。文件夹：打开、重命名 | 解散文件夹（Pane 文件夹没有）。

    sealed record MenuRow(string Id, string Glyph = "", string Label = "", string? Keys = null, bool Check = false, bool Chev = false, bool Danger = false, LauncherItemAction? Action = null)
    {
        public bool Separator => Id == "-";
    }

    static readonly MenuRow Sep = new("-");
    string? menuFor;
    string? menuSub;
    int menuSel;
    bool uninstallArmed;
    List<MenuRow> menuRows = [];
    readonly List<FrameworkElement?> menuEls = [];
    IReadOnlyList<LauncherItemAction> menuActions = [];
    Point? menuPoint;
    Tile? menuTile;
    int menuRequest;

    async Task OpenMenu(Tile tile, Point? at)
    {
        HideMenu();
        int request = menuRequest;
        if (frostPress is not { Menu: true } existing || existing.Tile != tile)
            PrepareFrostPress(tile, true, at ?? MenuAnchor(tile), null);
        // RightTapped 已经认领这次按下。系统操作仍在查询期间，重画或滚动照常使这一批失效。
        var pending = frostPress = frostPress is { } f ? f with { Pointer = null } : null;
        IReadOnlyList<LauncherItemAction> available = [];
        if (tile.App is { Item.Kind: LauncherItemKind.App } app && host.Actions is { } actions)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try { available = await actions.GetActionsAsync(app.Item, cts.Token).WaitAsync(cts.Token); }
            catch (Exception) { }
            if (request != menuRequest || !showing || drag is not null || !ActiveTiles.Contains(tile))
            {
                TakeFrostPress(pending)?.Dispose();
                return;
            }
        }
        menuActions = available;
        menuFor = tile.Id;
        menuTile = tile;
        menuSub = null;
        menuSel = 0;
        menuPoint = at;
        uninstallArmed = false;
        menuShown = false;
        menuVisual.Opacity = 0;
        Menu.IsHitTestVisible = false;
        Menu.Visibility = Visibility.Visible;
        LayoutMenu(TakeFrostPress(pending));
    }

    // 建好这一页的行、量出高度、定位置，再准备磨砂：磨砂好了以后同一帧换上新的行、挂上磨砂（第一次再开始淡入，--dur-fast）。
    // 换子菜单时菜单开着：新的行先不放进去，免得菜单先变高、底下的磨砂过几帧才跟上。
    // 菜单按整个面板定位。文件夹开着时，在两块滚动画布各算一次实际位置，主体只补卡片轮廓外那一截。
    void LayoutMenu(RegionFrost.Prefetch? prepared = null)
    {
        if (menuTile is not { } t || menuFor is not { } id) { prepared?.Dispose(); return; }
        var built = BuildMenu(t);
        var border = Menu.BorderThickness;
        var probe = new StackPanel { Padding = MenuRows.Padding };
        foreach (var el in built.Children) probe.Children.Add(el);
        probe.Measure(new Size(Menu.Width - border.Left - border.Right, double.PositiveInfinity));
        double w = Menu.Width, h = probe.DesiredSize.Height + border.Top + border.Bottom;
        probe.Children.Clear();
        var origin = MenuOrigin(menuPoint ?? MenuAnchor(t), w, h);
        double left = origin.X, top = origin.Y;
        bool refresh = openFolder != null && refreshingCard;
        void Commit(bool frosted)
        {
            if (menuFor != id) return;
            if (refresh) FinishCard(frosted);
            Canvas.SetLeft(Menu, left);
            Canvas.SetTop(Menu, top);
            if (!refresh || !menuShown || !built.Rows.SequenceEqual(menuRows) ||
                MenuRows.Children[0] is not TextBlock header || header.Text != ((TextBlock)built.Children[0]).Text)
            {
                // 同一页刷新时按提交这一刻选中的操作定位，保留等待期间的方向键选择。
                if (refresh && menuShown && menuRows[0].Id == built.Rows[0].Id && menuSel >= 0 && menuSel < menuRows.Count)
                {
                    var selectedRow = menuRows[menuSel];
                    menuSel = built.Rows.FindIndex(r => r.Id == selectedRow.Id && r.Action == selectedRow.Action);
                }
                PutMenu(built);
            }
            Menu.Background = frosted ? OverlayFrostProto.Background : OverlaySolidProto.Background;
            if (menuShown) return;
            menuShown = true;
            Menu.IsHitTestVisible = true;
            Fade(menuVisual, 1, Dur("PaneDurFast"));
        }
        if (!showing) { prepared?.Dispose(); Commit(false); return; }
        bool inCard = openFolder is not null;
        var frost = inCard ? cardMenuFrost : menuFrost;
        var layer = inCard ? CardMenuFrost : MenuFrost;
        var board = inCard ? CardBoard : Board;
        var at = Root.TransformToVisual(layer).TransformPoint(new Point(left, top));
        RegionFrost.Outside? outside = null;
        if (inCard)
        {
            var pos = Root.TransformToVisual(MenuFrost).TransformPoint(origin);
            var card = CardShell.TransformToVisual(MenuFrost).TransformPoint(new Point(Card.ActualOffset.X, Card.ActualOffset.Y));
            outside = new(menuFrost, Board.Children.OfType<FrameworkElement>(), new Rect(pos.X, pos.Y, w, h),
                cardFrost, new Rect(card.X, card.Y, Card.ActualWidth, Card.ActualHeight), Card.CornerRadius.TopLeft,
                refresh ? cardVisual : null);
        }
        // 选中高亮也压在菜单底下：一起画进磨砂（换子菜单重拍时照样带上）
        _ = frost.Apply(board.Children.OfType<FrameworkElement>(), new Rect(at.X, at.Y, w, h), Menu.CornerRadius.TopLeft,
            menuVisual, Commit, prepared, inCard ? cardHighlight : highlight, outside);
    }

    void OnCardViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) {
        if (frostPress is { Menu: true } && openFolder is not null) DiscardFrostPress();
        if (openFolder is not null) HideMenu();
    }

    List<MenuRow> Rows(Tile t)
    {
        var rows = new List<MenuRow>();
        if (menuSub == "folders")
        {
            rows.Add(new("back", "L", Strings.Common_Back));
            rows.Add(Sep);
            var parent = parentOf.GetValueOrDefault(t.Id);
            foreach (var f in snap.Folders.Where(f => f.Id != parent).OrderBy(f => FolderKey(f.Name), StringComparer.Ordinal))
                rows.Add(new("to:" + f.Id, "folder", f.Name));
            return rows;
        }
        if (t.Folder is { } folder)
        {
            rows.Add(new("open", "folder-open", Strings.Common_Open, "Enter"));
            rows.Add(new("rename", "pencil", Strings.AppLibrary_RenameFolder, "F2"));
            if (folder.Id != AppLibraryIds.PaneFolder) { rows.Add(Sep); rows.Add(new("ungroup", "unfold", Strings.AppLibrary_Ungroup)); }
            return rows;
        }
        var item = t.App!.Item;
        bool command = item.Kind == LauncherItemKind.Command;
        rows.Add(new("open", "external", Strings.Common_Open, "Enter"));
        if (menuActions.Contains(LauncherItemAction.RunAsAdmin)) rows.Add(new("action", "shield", Strings.Launcher_RunAsAdmin, Action: LauncherItemAction.RunAsAdmin));
        rows.Add(Sep);
        if (!command || LauncherView.PinnableCommand(item))
            rows.Add(Pinned(item) ? new("pin", "pin-off", Strings.AppLibrary_UnpinFromLauncher) : new("pin", "pin", Strings.AppLibrary_PinToLauncher));
        if (host.SetHotkey is not null && (command || item.Id.StartsWith("app:", StringComparison.Ordinal)))
            rows.Add(new("hotkey", "keyboard", Strings.Launcher_SetAppHotkey));
        if (command && LauncherView.TrayFeature(item.Id) is not null) rows.Add(new("tray", "app", Strings.AppLibrary_ShowInTray, Check: InTray(item)));
        rows.Add(Sep);
        if (!t.Hidden) rows.Add(new("move", "folder", Strings.AppLibrary_MoveToFolder, Chev: true));
        if (parentOf.ContainsKey(t.Id) && !t.Hidden) rows.Add(new("out", "folder-open", Strings.AppLibrary_MoveOut));
        if (!command) rows.Add(t.Hidden ? new("unhide", "eye", Strings.AppLibrary_Unhide) : new("hide", "eye-off", Strings.AppLibrary_Hide));
        var more = new List<MenuRow>();
        if (menuActions.Contains(LauncherItemAction.OpenLocation)) more.Add(new("action", "folder", Strings.Common_OpenContainingFolder, Action: LauncherItemAction.OpenLocation));
        if (menuActions.Contains(LauncherItemAction.CopyPath)) more.Add(new("action", "link", Strings.Common_CopyPath, Action: LauncherItemAction.CopyPath));
        if (menuActions.Contains(LauncherItemAction.Properties)) more.Add(new("action", "info", Strings.Launcher_Properties, Action: LauncherItemAction.Properties));
        if (more.Count > 0) { rows.Add(Sep); rows.AddRange(more); }
        if (menuActions.Contains(LauncherItemAction.Uninstall))
        {
            rows.Add(Sep);
            rows.Add(new("uninstall", "trash", uninstallArmed ? Strings.AppLibrary_ConfirmUninstall : Strings.Launcher_Uninstall, Danger: true, Action: LauncherItemAction.Uninstall));
        }
        // 去掉开头、结尾和连着的分隔线
        var clean = new List<MenuRow>();
        foreach (var r in rows)
            if (!r.Separator || clean.Count > 0 && !clean[^1].Separator) clean.Add(r);
        if (clean.Count > 0 && clean[^1].Separator) clean.RemoveAt(clean.Count - 1);
        return clean;
    }

    sealed record BuiltMenu(List<MenuRow> Rows, List<UIElement> Children, List<FrameworkElement?> Els);

    // 原地重画（行数、高度不变：卸载要点第二次）
    void DrawMenu()
    {
        if (menuTile is { } t) PutMenu(BuildMenu(t));
    }

    void PutMenu(BuiltMenu built)
    {
        menuRows = built.Rows;
        MenuRows.Children.Clear();
        foreach (var el in built.Children) MenuRows.Children.Add(el);
        menuEls.Clear();
        menuEls.AddRange(built.Els);
        int first = menuRows.FindIndex(r => !r.Separator);
        Menu.UpdateLayout();
        MarkMenu(menuSel >= 0 && menuSel < menuRows.Count && !menuRows[menuSel].Separator ? menuSel : first, animate: false);
    }

    BuiltMenu BuildMenu(Tile t)
    {
        var rows = Rows(t);
        var children = new List<UIElement>();
        var els = new List<FrameworkElement?>();
        children.Add(new TextBlock
        {
            Text = menuSub == "folders" ? Strings.AppLibrary_MoveToFolder + " · " + t.Name : t.Name, Margin = new Thickness(10, 6, 10, 4),
            FontFamily = MenuHeadProto.FontFamily, FontSize = MenuHeadProto.FontSize, Foreground = MenuHeadProto.Foreground,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        });
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r.Separator)
            {
                children.Add(new Border { Height = 1, Margin = new Thickness(10, 5, 10, 5), Background = SepProto.Background });
                els.Add(null);
                continue;
            }
            var row = new Grid { Height = 34, Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 10, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var danger = r.Danger ? PaneTokens.Danger : null;
            row.Children.Add(Glyph(r.Glyph, 16, danger ?? IconProto.Foreground));
            var label = new TextBlock
            {
                Text = r.Label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
                FontFamily = MenuTextProto.FontFamily, FontSize = MenuTextProto.FontSize, Foreground = danger ?? MenuTextProto.Foreground,
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            FrameworkElement? tail = r.Check ? Glyph("check", 15, HoverProto.BorderBrush)
                : r.Chev ? Glyph("chev-r", 14, IconDimProto.Foreground)
                : r.Keys is { } k ? new Border { Style = KbdProto.Style, VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Style = ((TextBlock)KbdProto.Child).Style, Text = k } }
                : null;
            if (tail is not null) { Grid.SetColumn(tail, 2); row.Children.Add(tail); }
            int index = i;
            row.PointerMoved += (_, _) => { if (menuSel != index) MarkMenu(index); };
            row.Tapped += (_, e) => { e.Handled = true; _ = RunMenu(index); };
            children.Add(row);
            els.Add(row);
        }
        return new BuiltMenu(rows, children, els);
    }

    void MarkMenu(int i, bool animate = true)
    {
        menuSel = i;
        if (i >= 0 && i < menuEls.Count && menuEls[i] is { } el) menuHighlight.MoveTo(el, animate);
    }

    void HideMenu()
    {
        menuRequest++;
        if (menuFor is null) return;
        RegionFrost.Trace?.Invoke("menu.hide");
        menuFor = null;
        menuTile = null;
        menuSub = null;
        menuShown = false;
        // 菜单一下就收起：合成透明度归零和磨砂还原是同一次合成提交，同一帧消失
        menuVisual.StopAnimation("Opacity");
        menuVisual.Opacity = 0;
        menuFrost.Clear();
        cardMenuFrost.Clear();
        // 收起打断了联合重拍，卡片仍要独自跟进新快照。关文件夹时 HideCard 会取消排队。
        if (refreshingCard && showing && openFolder != null) FrostCardSoon();
        Menu.IsHitTestVisible = false;
        Menu.Visibility = Visibility.Collapsed;
        menuHighlight.Hide();
        if (showing && drag is null && Selected is { } t) (openFolder is null ? highlight : cardHighlight).MoveTo(t.Root, false);
    }

    void MenuKey(KeyRoutedEventArgs e)
    {
        if (HandleMenuKey(e.Key)) e.Handled = true;
    }

    bool HandleMenuKey(VirtualKey key)
    {
        var idx = menuRows.Select((r, i) => r.Separator ? -1 : i).Where(i => i >= 0).ToList();
        int at = idx.IndexOf(menuSel);
        switch (key)
        {
            case VirtualKey.Down: MarkMenu(idx[(at + 1) % idx.Count]); break;
            case VirtualKey.Up: MarkMenu(idx[(at - 1 + idx.Count) % idx.Count]); break;
            case VirtualKey.Enter: _ = RunMenu(menuSel); break;
            case VirtualKey.Right when menuSel >= 0 && menuRows[menuSel].Chev: _ = RunMenu(menuSel); break;
            case VirtualKey.Escape or VirtualKey.Left:
                if (menuSub is not null) { menuSub = null; menuSel = 0; LayoutMenu(); }
                else HideMenu();
                break;
            default: return false;
        }
        return true;
    }

    // 点菜单外面收起；拖动、改名不受影响
    void OnRootPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Menu.Visibility != Visibility.Visible) return;
        var p = e.GetCurrentPoint(Menu).Position;
        if (p.X >= 0 && p.Y >= 0 && p.X < Menu.ActualWidth && p.Y < Menu.ActualHeight) return;
        HideMenu();
    }

    async Task RunMenu(int index)
    {
        if (menuTile is not { } t || index < 0 || index >= menuRows.Count || menuRows[index].Separator || library is null && menuRows[index].Id != "open") return;
        var r = menuRows[index];
        switch (r.Id)
        {
            case "back": menuSub = null; menuSel = 0; LayoutMenu(); return;
            case "move": menuSub = "folders"; menuSel = 2; LayoutMenu(); return;
            case "uninstall" when !uninstallArmed: uninstallArmed = true; DrawMenu(); return;
        }
        HideMenu();
        var item = t.App?.Item;
        switch (r.Id)
        {
            case "open": await Activate(t); break;
            case "rename":
                if (openFolder != t.Id) OpenFolder(t.Id, rename: true);
                else { TitleBox.Focus(FocusState.Programmatic); TitleBox.SelectAll(); }
                break;
            case "ungroup":
            {
                // 几个应用从文件夹的位置展开回各自的格子；选中框原来在文件夹上，跟着第一个应用走
                var shot = ShotFolder(t.Id);
                if (openFolder == t.Id) CloseFolder(reselect: false, render: false);
                library!.Dissolve(t.Id);
                Update(flip: true);
                Dissolve(shot, want: shot?.Items.FirstOrDefault());
                break;
            }
            case "pin": TogglePin(item!); break;
            case "tray": ToggleTray(item!); break;
            case "hotkey": CloseRequested?.Invoke(this, EventArgs.Empty); host.SetHotkey?.Invoke(item!); break;
            case "out":
            {
                // 文件夹只剩一个应用时自动解散：卡片收起（Update 里），两个应用从文件夹的位置出来，选中框等移出的这个到位再淡入
                var shot = ShotFolder(parentOf.GetValueOrDefault(t.Id));
                library!.MoveOut(t.Id);
                AfterTake(shot, t.Id);
                if (openFolder is not null && cardTiles.Count == 0) CloseFolder();
                break;
            }
            case "hide" or "unhide":
                library!.SetHidden(t.Id, r.Id == "hide");
                Update(flip: true);
                break;
            case var s when s.StartsWith("to:", StringComparison.Ordinal):
                var folder = s[3..];
                var source = ShotFolder(parentOf.GetValueOrDefault(t.Id));
                library!.MoveToFolder(t.Id, folder);
                AfterTake(source, t.Id);
                if (openFolder is not null && cardTiles.Count == 0) CloseFolder(reselect: false);
                Pulse(folder);
                break;
            case "action" or "uninstall" when r.Action is { } action && host.Actions is { } actions && item is not null:
                try { await actions.RunAsync(item, action, CancellationToken.None); }
                catch (Exception e)
                {
                    footNote = string.Format(Strings.Common_ActionFailed, r.Label, App.FailureReason(e) ?? e.Message);
                    Foot();
                    return;
                }
                CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    // 菜单「移出」「移到」之后重排一次；原文件夹没了（只剩一个应用自动解散）就播解散过渡，
    // 选中框不在重排时出现，等出来的应用到位再淡入（这个应用自己出来了就选它，否则选剩下的那个）
    void AfterTake(FolderShot? shot, string id)
    {
        holdSelect = shot is not null;
        try { Update(flip: true); }
        finally { holdSelect = false; }
        if (shot is not null && !folders.ContainsKey(shot.Id)) Dissolve(shot, want: id, reveal: true);
        else if (shot is not null && openFolder is null) Select(selected, scroll: false, animate: false);
    }

    /// <summary>放进文件夹后，文件夹图标轻轻放大一下。</summary>
    async void Pulse(string folderId)
    {
        if (!pool.TryGetValue(folderId, out var t)) return;
        t.Icon.Scale = new Vector3(1.12f, 1.12f, 1);
        await Task.Delay(160);
        t.Icon.Scale = hovered == t ? new Vector3(HoverScale, HoverScale, 1) : Vector3.One;
    }

    // 固定到启动器首页 / 在托盘菜单中显示：同启动器的操作列表，直接改设置，底栏说一声
    static SettingsStore Store => ((App)Application.Current).Store;
    static bool Pinned(LauncherItem item) => Store.Current.Launcher.PinnedApps.Contains(item.Id, StringComparer.Ordinal);
    static IReadOnlyList<string> TrayItems => Store.Current.General.TrayItems ?? PaneFeatureIds.Default;
    static bool InTray(LauncherItem item) => LauncherView.TrayFeature(item.Id) is { } id && TrayItems.Contains(id);

    void TogglePin(LauncherItem item)
    {
        var launcher = Store.Current.Launcher;
        bool pin = !Pinned(item);
        string[] next = pin ? [.. launcher.PinnedApps, item.Id] : [.. launcher.PinnedApps.Where(id => !string.Equals(id, item.Id, StringComparison.Ordinal))];
        try { Store.Save(Store.Current with { Launcher = launcher with { PinnedApps = next } }); footNote = pin ? Strings.Launcher_PinnedToHome : Strings.Launcher_UnpinnedFromHome; }
        catch (Exception e) { footNote = App.FailureReason(e) ?? Strings.Settings_SaveFailed; }
        Foot();
    }

    void ToggleTray(LauncherItem item)
    {
        if (LauncherView.TrayFeature(item.Id) is not { } id) return;
        bool show = !TrayItems.Contains(id);
        string[] next = show ? [.. TrayItems, id] : [.. TrayItems.Where(x => x != id)];
        try { Store.Save(Store.Current with { General = Store.Current.General with { TrayItems = next } }); footNote = show ? Strings.Launcher_ShownInTray : Strings.Launcher_HiddenFromTray; }
        catch (Exception e) { footNote = App.FailureReason(e) ?? Strings.Settings_SaveFailed; }
        Foot();
    }

    void OnBoardRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (drag is not null) return;
        bool card = ReferenceEquals(sender, CardBoard);
        if (!card && openFolder is not null) return;
        var p = e.GetPosition((UIElement)sender);
        if (HitTile(card, p) is not { } t) return;
        e.Handled = true;
        Select((card ? cardTiles : tiles).IndexOf(t), scroll: false);
        _ = OpenMenu(t, e.GetPosition(Root));
    }
}
