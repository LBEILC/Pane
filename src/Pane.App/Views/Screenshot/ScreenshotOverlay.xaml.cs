// 截图层（设计负责人，2026-11-27，docs/design.md「截图第一期」，原型 prototype/screenshot.html）。
// 每块显示器一张，状态在 ScreenshotSession 里共用。坐标：界面里用这块屏的 DIP，选区和标注用虚拟桌面物理像素，
// 换算 物理 = Bounds.X + DIP × Scale（宿主约定，165 汇报）。
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views.Screenshot;

public sealed partial class ScreenshotOverlay : UserControl
{
    internal readonly ScreenshotSession Session;
    internal readonly ScreenshotMonitor Monitor;
    readonly ScreenRect bounds;
    readonly double scale;
    readonly double width, height;   // 这块屏的 DIP 尺寸

    enum DragKind { None, Pending, Selecting, Moving, Resizing, Drawing, MovingMark }
    DragKind drag;
    Point downDip;
    ScreenRect startSelection;
    string handle = "";
    ScreenMark? drawing, moving, movingBase;
    bool pressedOutside;
    bool wasIdle;

    ScreenRect? snap;
    /// <summary>吸附框所在的顶层窗口（实时贴图用），桌面为 0。</summary>
    nint snapWindow;
    CancellationTokenSource? snapQuery;
    (int X, int Y) pointer = (int.MinValue, int.MinValue);
    bool hovering;

    TextBox? editor;
    ScreenMark? editing;
    bool editingNew;

    WriteableBitmap? mosaicBitmap;
    byte[]? mosaicPixels;
    WriteableBitmap? magnifierBitmap;
    byte[]? magnifierPixels;
    int magnifierCell;

    static readonly InputCursor CrossCursor = InputSystemCursor.Create(InputSystemCursorShape.Cross);
    static readonly InputCursor MoveCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    static readonly InputCursor ArrowCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    static readonly InputCursor TextCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam);
    static readonly InputCursor NsCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
    static readonly InputCursor WeCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    static readonly InputCursor NwseCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast);
    static readonly InputCursor NeswCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest);

    internal ScreenshotOverlay(ScreenshotSession session, ScreenshotMonitor monitor, bool dark)
    {
        Session = session;
        Monitor = monitor;
        bounds = monitor.Bounds;
        scale = monitor.Scale <= 0 ? 1 : monitor.Scale;
        width = bounds.Width / scale;
        height = bounds.Height / scale;
        RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        InitializeComponent();
        Bar.Background = (Brush)Resources[dark ? "BarAcrylicDark" : "BarAcrylicLight"];
        Props.Background = Bar.Background;
        MarksHost.RenderTransform = new ScaleTransform { ScaleX = 1 / scale, ScaleY = 1 / scale };
        MarksLayer.Width = bounds.Width;
        MarksLayer.Height = bounds.Height;
        DimOuter.Rect = new Rect(0, 0, width, height);
        ProtectedCursor = CrossCursor;
        BuildHint();
        BuildBar();

        Root.PointerPressed += OnPressed;
        Root.PointerMoved += OnMoved;
        Root.PointerReleased += OnReleased;
        Root.PointerCaptureLost += (_, _) => { middleDown = null; if (drag != DragKind.None) EndDrag(); };
        Root.PointerExited += (_, _) => { hovering = false; Magnifier.Visibility = Visibility.Collapsed; };
        Root.PointerEntered += (_, _) => hovering = true;
        Root.DoubleTapped += OnDoubleTapped;
        KeyDown += OnKey;
        session.Changed += Refresh;
        session.MosaicChanged += RenderMosaic;
        Loaded += (_, _) =>
        {
            // 鼠标在哪块屏，那块先吸附、出放大镜（不等第一次移动）
            Native.GetCursorPos(out var p);
            if (bounds.Contains(p.X, p.Y)) { hovering = true; Focus(FocusState.Programmatic); UpdatePointer(p.X, p.Y); }
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            session.Changed -= Refresh;
            session.MosaicChanged -= RenderMosaic;
            snapQuery?.Cancel();
            CancelQr();
        };
    }

    // ---------------- 坐标 ----------------

    (double X, double Y) ToPhysical(Point dip) => (bounds.X + dip.X * scale, bounds.Y + dip.Y * scale);
    Rect ToDip(ScreenRect r) => new((r.X - bounds.X) / scale, (r.Y - bounds.Y) / scale, r.Width / scale, r.Height / scale);
    Rect ToDip(Rect r) => new((r.X - bounds.X) / scale, (r.Y - bounds.Y) / scale, r.Width / scale, r.Height / scale);

    ScreenRect ClipToScreen(ScreenRect r)
    {
        int l = Math.Max(r.X, bounds.X), t = Math.Max(r.Y, bounds.Y), rr = Math.Min(r.Right, bounds.Right), b = Math.Min(r.Bottom, bounds.Bottom);
        return new ScreenRect(l, t, Math.Max(0, rr - l), Math.Max(0, b - t));
    }

    static ScreenRect FromEdges(double l, double t, double r, double b)
    {
        int x1 = (int)Math.Round(Math.Min(l, r)), y1 = (int)Math.Round(Math.Min(t, b));
        int x2 = (int)Math.Round(Math.Max(l, r)), y2 = (int)Math.Round(Math.Max(t, b));
        return new ScreenRect(x1, y1, x2 - x1, y2 - y1);
    }

    bool IsOwner => Session.Owner == this && Session.Selection != null;

    // ---------------- 吸附 ----------------

    void UpdatePointer(int x, int y)
    {
        if (pointer == (x, y)) return;
        pointer = (x, y);
        if (Session.Selection == null) RefreshSnap();
        ShowMagnifier();
    }

    /// <summary>先用冻结时的窗口表吸到窗口，再等后台查到控件后细化到最内层控件；指在桌面上 = 整块屏；按住 Ctrl 只吸顶层窗口。</summary>
    internal void RefreshSnap()
    {
        if (Session.Selection != null || !hovering) return;
        var (x, y) = pointer;
        snapQuery?.Cancel();
        snapQuery = null;
        var windows = Session.Frame.WindowsAt(x, y);
        bool windowsOnly = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        snap = windows.Count == 0 ? bounds : ClipToScreen(windowsOnly ? windows[^1].Bounds : windows[0].Bounds);
        snapWindow = windows.Count == 0 ? 0 : windows[^1].Window;
        if (snap is { Width: < 4 } or { Height: < 4 }) { snap = bounds; snapWindow = 0; }
        Refresh();
        if (windows.Count == 0 || windowsOnly) return;
        var query = new CancellationTokenSource();
        snapQuery = query;
        _ = RefineSnap(x, y, query);
    }

    async Task RefineSnap(int x, int y, CancellationTokenSource query)
    {
        IReadOnlyList<ScreenshotElement> elements;
        try { elements = await Session.Frame.ElementsAtAsync(x, y, query.Token); }
        catch (Exception) { return; }
        if (query.IsCancellationRequested || snapQuery != query || Session.Selection != null || pointer != (x, y)) return;
        var inner = elements.Select(e => ClipToScreen(e.Bounds)).FirstOrDefault(r => r.Width >= 4 && r.Height >= 4 && r.Contains(x, y));
        if (inner.Width == 0) return;
        snap = inner;
        Refresh();
    }

    /// <summary>Enter / 单击：选中吸到的那块。</summary>
    internal bool SelectSnap()
    {
        if (snap is not { } r) return false;
        Session.SetSelection(this, r, snapWindow);
        Session.Notify();
        return true;
    }

    // ---------------- 指针 ----------------

    void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Session.Finishing) return;
        var point = e.GetCurrentPoint(Root);
        Focus(FocusState.Programmatic);
        if (SizeMenu.Visibility == Visibility.Visible) { HideSizeMenu(); e.Handled = true; return; }
        if (point.Properties.IsRightButtonPressed) { e.Handled = true; RightClick(); return; }
        if (point.Properties.IsMiddleButtonPressed) { e.Handled = true; MiddlePressed(e, point); return; }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (EditingText) { CommitText(); e.Handled = true; return; }
        downDip = point.Position;
        var (px, py) = ToPhysical(downDip);
        wasIdle = Session.Selection == null;
        pressedOutside = false;
        Root.CapturePointer(e.Pointer);
        e.Handled = true;

        if (Session.Selection is not { } sel || Session.Owner != this)
        {
            // 还没框选；或者选区在另一块屏、还没画标注：在这块屏重新框选
            if (Session.Selection != null && Session.HasMarks) { drag = DragKind.None; return; }
            drag = DragKind.Pending;
            return;
        }
        var hit = Session.Restored ? null : HandleAt(downDip);   // 恢复的上次截图不改选区
        if (hit != null) { handle = hit; startSelection = sel; drag = DragKind.Resizing; return; }
        var mark = MarkAt(px, py);
        bool inside = sel.Contains((int)px, (int)py);
        if (mark != null && (Session.Tool == MarkTool.None || mark == Session.Picked || inside))
        {
            Session.Picked = mark;
            Session.Snapshot();
            moving = mark;
            movingBase = mark.Clone();
            drag = DragKind.MovingMark;
            Session.Notify();
            return;
        }
        if (Session.Tool != MarkTool.None && inside) { StartDrawing(px, py); return; }
        if (Session.Picked != null) { Session.Picked = null; Session.Notify(); }
        if (inside) { startSelection = sel; drag = Session.Restored ? DragKind.None : DragKind.Moving; return; }
        // 选区外：没画标注时可以重新框选
        pressedOutside = true;
        drag = Session.HasMarks ? DragKind.None : DragKind.Pending;
    }

    void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(Root).Position;
        var (px, py) = ToPhysical(position);
        hovering = true;
        if (drag == DragKind.None)
        {
            UpdatePointer((int)Math.Floor(px), (int)Math.Floor(py));
            UpdateCursor(position, px, py);
            return;
        }
        pointer = ((int)Math.Floor(px), (int)Math.Floor(py));
        bool shift = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0;
        switch (drag)
        {
            case DragKind.Pending:
                if (Math.Abs(position.X - downDip.X) < 4 && Math.Abs(position.Y - downDip.Y) < 4) break;
                drag = DragKind.Selecting;
                snap = null;
                snapQuery?.Cancel();
                goto case DragKind.Selecting;
            case DragKind.Selecting:
            {
                var (sx, sy) = ToPhysical(downDip);
                var r = ClipToScreen(FromEdges(sx, sy, px, py));
                Session.Picked = null;
                Session.Tool = MarkTool.None;
                Session.SetSelection(this, r);
                Session.Notify();
                break;
            }
            case DragKind.Moving:
            {
                double dx = (position.X - downDip.X) * scale, dy = (position.Y - downDip.Y) * scale;
                int nx = (int)Math.Round(Math.Clamp(startSelection.X + dx, bounds.X, bounds.Right - startSelection.Width));
                int ny = (int)Math.Round(Math.Clamp(startSelection.Y + dy, bounds.Y, bounds.Bottom - startSelection.Height));
                Session.SetSelection(this, startSelection with { X = nx, Y = ny });
                Session.Notify();
                break;
            }
            case DragKind.Resizing:
            {
                double l = startSelection.X, t = startSelection.Y, r = startSelection.Right, b = startSelection.Bottom;
                double cx = Math.Clamp(px, bounds.X, bounds.Right), cy = Math.Clamp(py, bounds.Y, bounds.Bottom);
                if (handle.Contains('w')) l = cx;
                if (handle.Contains('e')) r = cx;
                if (handle.Contains('n')) t = cy;
                if (handle.Contains('s')) b = cy;
                var next = FromEdges(l, t, r, b);
                Session.SetSelection(this, next with { Width = Math.Max(1, next.Width), Height = Math.Max(1, next.Height) });
                Session.Notify();
                break;
            }
            case DragKind.Drawing when drawing != null:
                UpdateDrawing(drawing, px, py, shift);
                if (drawing.IsMosaic) RenderMosaic();
                Session.Notify();
                break;
            case DragKind.MovingMark when moving != null && movingBase != null:
            {
                double dx = (position.X - downDip.X) * scale, dy = (position.Y - downDip.Y) * scale;
                var m = movingBase.Clone();
                m.Offset(dx, dy);
                moving.X1 = m.X1; moving.Y1 = m.Y1; moving.X2 = m.X2; moving.Y2 = m.Y2; moving.Points = m.Points;
                if (moving.IsMosaic) RenderMosaic();
                Session.Notify();
                break;
            }
        }
        ShowMagnifier();
    }

    void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (middleDown is { } at) { MiddleReleased(e, at); return; }
        if (drag == DragKind.None) return;
        bool framed = drag is DragKind.Pending or DragKind.Selecting or DragKind.Moving or DragKind.Resizing;
        Root.ReleasePointerCapture(e.Pointer);
        EndDrag();
        // 取字模式（PANE-119）：框好（或单击吸附）松开就识别；丢失鼠标捕获走不到这里，不会误触发
        if (framed && Session.TextMode && IsOwner) Session.ExtractText();
    }

    void EndDrag()
    {
        var kind = drag;
        drag = DragKind.None;
        switch (kind)
        {
            case DragKind.Pending:
                // 单击：还没框选时直接选中吸到的那块；在选区外单击不动
                if (wasIdle && !pressedOutside) SelectSnap();
                else if (Session.Owner != this && !Session.HasMarks) { Session.ClearSelection(); RefreshSnap(); }
                break;
            case DragKind.Selecting:
                if (Session.Selection is { } s && (s.Width < 4 || s.Height < 4))
                {
                    Session.ClearSelection();
                    RefreshSnap();
                }
                break;
            case DragKind.Drawing when drawing != null:
                FinishDrawing(drawing);
                drawing = null;
                break;
            case DragKind.MovingMark:
                if (moving != null && movingBase != null && moving.X1 == movingBase.X1 && moving.Y1 == movingBase.Y1 && moving.Points.SequenceEqual(movingBase.Points))
                    Session.DropSnapshot();   // 只是点了一下选中，不算一次修改
                moving = movingBase = null;
                break;
        }
        Session.Notify();
        ShowMagnifier();
    }

    void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Session.Finishing) return;
        var p = e.GetPosition(Root);
        var (px, py) = ToPhysical(p);
        e.Handled = true;
        if (MarkAt(px, py) is { Kind: MarkTool.Text } text && IsOwner) { EditText(text, false); return; }
        // 双击吸到的窗口 / 选区：直接复制（选了工具时双击是在画）；录屏模式 = 开始录制；延时模式 = 开始倒计时（任务 194）
        if (Session.Selection is { } sel && Session.Owner == this && Session.Tool == MarkTool.None && sel.Contains((int)px, (int)py))
        {
            if (Session.RecordMode) Session.StartRecord();
            else if (Session.DelayMode) Session.StartDelay();
            else Session.Copy();
        }
    }

    // 选区内中键贴图（195，PANE-51）：按下记住位置，松开时 4 DIP 内算点击。
    // 有选区：在选区内点击 = 贴图（带标注，正在输入文字先确认）；没选区：选中鼠标下吸附的那块并贴图。
    // 左键拖动中、录屏模式、取字模式、设置关掉时不响应。鼠标钩子在截图层上整次放行中键，这里是唯一的处理者。
    Point? middleDown;

    void MiddlePressed(PointerRoutedEventArgs e, PointerPoint point)
    {
        middleDown = null;
        if (drag != DragKind.None || Session.RecordMode || Session.TextMode || !Session.App.Store.Current.Screenshot.SelectionMiddlePin) return;
        if (Root.CapturePointer(e.Pointer)) middleDown = point.Position;
    }

    void MiddleReleased(PointerRoutedEventArgs e, Point at)
    {
        middleDown = null;
        e.Handled = true;
        var position = e.GetCurrentPoint(Root).Position;
        Root.ReleasePointerCapture(e.Pointer);
        if (Session.Finishing || Math.Abs(position.X - at.X) >= 4 || Math.Abs(position.Y - at.Y) >= 4) return;
        var (px, py) = ToPhysical(position);
        if (Session.Selection is { } sel)
        {
            if (!IsOwner || !sel.Contains((int)px, (int)py)) return;
            if (EditingText) CommitText();
            Session.Pin();
        }
        else if (SelectSnap()) Session.Pin();
    }

    void RightClick()
    {
        if (EditingText) { CommitText(); return; }
        if (Session.Selection == null) { Session.Close(); return; }
        if (Session.Picked != null) { Session.Picked = null; Session.Notify(); return; }
        if (Session.Tool != MarkTool.None) { Session.Tool = MarkTool.None; Session.Notify(); return; }
        // 框了还没画：退回重框；画了标注就不丢
        if (!Session.HasMarks) { Session.ClearSelection(); RefreshSnap(); }
    }

    void UpdateCursor(Point dip, double px, double py)
    {
        InputCursor cursor = CrossCursor;
        if (IsOwner && Session.Selection is { } sel)
        {
            var h = HandleAt(dip);
            if (h != null) cursor = h switch { "n" or "s" => NsCursor, "e" or "w" => WeCursor, "nw" or "se" => NwseCursor, _ => NeswCursor };
            else if (MarkAt(px, py) is { } m && (Session.Tool == MarkTool.None || m == Session.Picked)) cursor = MoveCursor;
            else if (sel.Contains((int)px, (int)py)) cursor = Session.Tool switch { MarkTool.None => Session.Restored ? ArrowCursor : MoveCursor, MarkTool.Text => TextCursor, _ => CrossCursor };
            else cursor = Session.HasMarks ? ArrowCursor : CrossCursor;
        }
        else if (Session.Selection != null && Session.HasMarks) cursor = ArrowCursor;
        if (ProtectedCursor != cursor) ProtectedCursor = cursor;
    }

    string? HandleAt(Point dip)
    {
        if (!IsOwner || Session.Selection is not { } sel) return null;
        var r = ToDip(sel);
        double[] xs = [r.Left, r.Left + r.Width / 2, r.Right], ys = [r.Top, r.Top + r.Height / 2, r.Bottom];
        string[,] names = { { "nw", "n", "ne" }, { "w", "", "e" }, { "sw", "s", "se" } };
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                if (names[row, col].Length == 0) continue;
                if (Math.Abs(dip.X - xs[col]) <= 6 && Math.Abs(dip.Y - ys[row]) <= 6) return names[row, col];
            }
        return null;
    }

    ScreenMark? MarkAt(double px, double py)
    {
        var marks = Session.Marks;
        for (int i = marks.Count - 1; i >= 0; i--) if (!marks[i].IsMosaic && marks[i].Hit(px, py)) return marks[i];
        for (int i = marks.Count - 1; i >= 0; i--) if (marks[i].IsMosaic && marks[i].Hit(px, py)) return marks[i];
        return null;
    }

    // ---------------- 画标注 ----------------

    void StartDrawing(double px, double py)
    {
        var tool = Session.Tool;
        Session.Picked = null;
        Session.Snapshot();
        var mark = new ScreenMark { Kind = tool, X1 = px, Y1 = py, X2 = px, Y2 = py, Color = Session.Color, Level = Session.Level, Scale = scale, Brush = Session.MosaicBrush };
        if (tool == MarkTool.Number)
        {
            mark.Number = Session.TakeNumber();
            Session.Marks.Add(mark);
            Session.Notify();
            return;
        }
        if (tool == MarkTool.Text)
        {
            mark.Y1 = py - mark.FontSize * 0.7;
            mark.X1 = px - 4 * scale;
            Session.DropSnapshot();
            EditText(mark, true);
            return;
        }
        if (tool is MarkTool.Pen or MarkTool.Highlighter || tool == MarkTool.Mosaic && mark.Brush) mark.Points.Add(new Point(px, py));
        Session.Marks.Add(mark);
        drawing = mark;
        drag = DragKind.Drawing;
        if (mark.IsMosaic) RenderMosaic();
        Session.Notify();
    }

    static void UpdateDrawing(ScreenMark m, double px, double py, bool shift)
    {
        switch (m.Kind)
        {
            case MarkTool.Pen or MarkTool.Highlighter or MarkTool.Mosaic when m.Kind != MarkTool.Mosaic || m.Brush:
                // Shift：画成直线（荧光笔划一行字最常用）
                if (shift && m.Points.Count > 0) { var first = m.Points[0]; m.Points = [first, new Point(px, py)]; }
                else if (m.Points.Count == 0 || Math.Abs(m.Points[^1].X - px) + Math.Abs(m.Points[^1].Y - py) >= 1.5) m.Points.Add(new Point(px, py));
                break;
            case MarkTool.Arrow:
                if (shift)
                {
                    // 45° 一档
                    double dx = px - m.X1, dy = py - m.Y1, len = Math.Sqrt(dx * dx + dy * dy);
                    double angle = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
                    m.X2 = m.X1 + Math.Cos(angle) * len; m.Y2 = m.Y1 + Math.Sin(angle) * len;
                }
                else { m.X2 = px; m.Y2 = py; }
                break;
            default:
                if (shift && m.Kind is MarkTool.Rect or MarkTool.Ellipse)
                {
                    double s = Math.Max(Math.Abs(px - m.X1), Math.Abs(py - m.Y1));
                    m.X2 = m.X1 + Math.Sign(px - m.X1) * s; m.Y2 = m.Y1 + Math.Sign(py - m.Y1) * s;
                }
                else { m.X2 = px; m.Y2 = py; }
                break;
        }
    }

    void FinishDrawing(ScreenMark m)
    {
        bool tiny = m.Kind switch
        {
            MarkTool.Pen or MarkTool.Highlighter => m.Points.Count < 2 && false,
            MarkTool.Mosaic when m.Brush => false,
            _ => Math.Abs(m.X2 - m.X1) < 4 && Math.Abs(m.Y2 - m.Y1) < 4,
        };
        if (tiny)
        {
            Session.Marks.Remove(m);
            Session.DropSnapshot();
            if (m.IsMosaic) RenderMosaic();
        }
    }

    // ---------------- 文字 ----------------

    internal bool EditingText => editor != null;

    void EditText(ScreenMark mark, bool isNew)
    {
        editing = mark;
        editingNew = isNew;
        if (!isNew) { Session.Snapshot(); Session.Picked = null; }
        var box = new TextBox
        {
            Style = (Style)Resources["MarkTextBox"],
            Text = mark.Text,
            FontSize = mark.FontSize / scale,
            Foreground = new SolidColorBrush(Session.ColorOf(mark.Color)),
            MinWidth = 24,
        };
        var frame = new Border { BorderBrush = (Brush)Application.Current.Resources["PaneAccentBrush"], BorderThickness = new Thickness(1), Padding = new Thickness(4, 2, 4, 2), Child = box };
        Canvas.SetLeft(frame, (mark.X1 - bounds.X) / scale - 1);
        Canvas.SetTop(frame, (mark.Y1 - bounds.Y) / scale - 1);
        EditLayer.Children.Clear();
        EditLayer.Children.Add(frame);
        editor = box;
        Session.Notify();
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectionStart = box.Text.Length; };
    }

    internal void CommitText()
    {
        if (editor is not { } box || editing is not { } mark) return;
        editor = null;
        editing = null;
        EditLayer.Children.Clear();
        var text = box.Text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
        if (text.Trim().Length == 0)
        {
            if (!editingNew) { Session.Marks.Remove(mark); }
            else Session.DropSnapshot();
        }
        else
        {
            if (editingNew) { Session.Snapshot(); Session.Marks.Add(mark); }
            mark.Text = text;
            var measure = MarkText(mark);
            measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            mark.X2 = mark.X1 + measure.DesiredSize.Width;
            mark.Y2 = mark.Y1 + measure.DesiredSize.Height;
        }
        Focus(FocusState.Programmatic);
        Session.Notify();
    }

    // 设计预览（App.ScreenshotDesign.cs）：鼠标停在某处、正在输入一段文字
    internal void DesignPointer(int x, int y) { hovering = true; UpdatePointer(x, y); }
    internal void DesignEditText(ScreenMark mark) => EditText(mark, true);
    internal void DesignSizeMenu() => ShowSizeMenu();

    // ---------------- 键盘 ----------------

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (EditingText)
        {
            // 输入文字时只认 Esc（写完）和 Ctrl+Enter（写完）；其余按键交给输入框
            bool ctrlDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (e.Key == VirtualKey.Escape || e.Key == VirtualKey.Enter && ctrlDown) { CommitText(); e.Handled = true; }
            return;
        }
        // 尺寸菜单的宽高输入框：按键交给输入框（回车、Esc 它自己处理）
        if (e.OriginalSource is TextBox) return;
        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (Session.Key(this, e.Key, ctrl, shift)) e.Handled = true;
    }

    /// <summary>方向键：没框选时把鼠标挪 1 个物理像素（对准像素看放大镜）；选中了标注时挪标注；框好了挪选区（Shift 一次 10）。</summary>
    internal void Nudge(VirtualKey key, bool shift)
    {
        int step = shift ? 10 : 1;
        int dx = key == VirtualKey.Left ? -step : key == VirtualKey.Right ? step : 0, dy = key == VirtualKey.Up ? -step : key == VirtualKey.Down ? step : 0;
        if (Session.Selection is not { } sel || Session.Owner is not { } owner)
        {
            Native.GetCursorPos(out var p);
            SetCursorPos(p.X + dx, p.Y + dy);
            return;
        }
        if (Session.Picked is { } mark)
        {
            Session.Snapshot();
            mark.Offset(dx, dy);
            if (mark.IsMosaic) owner.RenderMosaic();
            Session.Notify();
            return;
        }
        var b = owner.bounds;
        Session.SetSelection(owner, sel with { X = Math.Clamp(sel.X + dx, b.X, b.Right - sel.Width), Y = Math.Clamp(sel.Y + dy, b.Y, b.Bottom - sel.Height) });
        Session.Notify();
    }

    internal void CopyColor()
    {
        // 按设置的颜色格式复制（PANE-27）
        if (ColorAt(pointer.X, pointer.Y) is not { } c) return;
        var value = Session.FormatColor(c);
        Session.Close();
        Session.App.CopyScreenshotColor(value);
    }

    Windows.UI.Color? ColorAt(int x, int y)
    {
        if (!bounds.Contains(x, y)) return null;
        var image = Monitor.Image;
        int lx = (int)((x - bounds.X) * (double)image.Width / bounds.Width), ly = (int)((y - bounds.Y) * (double)image.Height / bounds.Height);
        if (lx < 0 || ly < 0 || lx >= image.Width || ly >= image.Height) return null;
        int i = (ly * image.Width + lx) * 4;
        return Windows.UI.Color.FromArgb(255, image.Pixels[i + 2], image.Pixels[i + 1], image.Pixels[i]);
    }
}
