// 截图层的绘制（设计负责人，2026-11-27）：压暗、吸附框、选区和手柄、尺寸标牌、标注、马赛克、放大镜、工具条、参数条，以及按物理像素合成出图。
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

namespace Pane.Views.Screenshot;

public sealed partial class ScreenshotOverlay
{
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);

    internal void Refresh()
    {
        var sel = Session.Selection;
        bool owner = IsOwner;
        // 压暗：选区（或还没框选时的吸附框）挖空；选区在别的屏上时整屏压暗
        Rect? hole = owner && sel is { } s ? ToDip(s) : sel == null && snap is { } n ? ToDip(n) : null;
        // 美化开着且有背景：压暗挖到背景外沿（背景本身由美化预览层画）
        DimHole.Rect = (owner && hole is { } bh ? BeautyHole(bh) : null) ?? hole ?? new Rect(0, 0, 0, 0);

        Place(SnapFrame, sel == null && snap is { } sn && hovering ? ToDip(sn) : null, 0);
        Place(SelectionFrame, owner ? hole : null, -1);
        // 恢复的上次截图只改标注：不出手柄
        Handles.Visibility = owner && drag != DragKind.Selecting && !Session.Finishing && !Session.Restored ? Visibility.Visible : Visibility.Collapsed;
        if (owner && hole is { } h) PlaceHandles(h);

        // 尺寸标牌：选区左上角外侧，上面放不下放进选区里；框好后可点开尺寸菜单
        if (owner && sel is { } size && hole is { } hr && !Session.Finishing) PlaceSizeTag(size, hr);
        else { SizeTag.Visibility = Visibility.Collapsed; HideSizeMenu(); }

        SyncHintMode();
        Hint.Visibility = sel == null && hovering ? Visibility.Visible : Visibility.Collapsed;
        if (lastHint != null) lastHint.Visibility = Session.App.LastCapture != null ? Visibility.Visible : Visibility.Collapsed;
        RenderBeauty(owner && sel != null ? hole : null);
        RenderMarks();
        UpdateBar();
        ShowMagnifier();
        ScheduleQr();
    }

    static void Place(FrameworkElement e, Rect? r, double grow)
    {
        if (r is not { } v || v.Width <= 0 || v.Height <= 0) { e.Visibility = Visibility.Collapsed; return; }
        e.Visibility = Visibility.Visible;
        Canvas.SetLeft(e, v.Left + grow);
        Canvas.SetTop(e, v.Top + grow);
        e.Width = v.Width - grow * 2;
        e.Height = v.Height - grow * 2;
    }

    void PlaceHandles(Rect r)
    {
        if (Handles.Children.Count == 0)
            for (int i = 0; i < 8; i++)
                Handles.Children.Add(new Border
                {
                    Width = 8, Height = 8, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    BorderBrush = (Brush)Application.Current.Resources["PaneAccentBrush"], BorderThickness = new Thickness(1),
                });
        double[] xs = [r.Left, r.Left + r.Width / 2, r.Right], ys = [r.Top, r.Top + r.Height / 2, r.Bottom];
        (int C, int R)[] at = [(0, 0), (1, 0), (2, 0), (2, 1), (2, 2), (1, 2), (0, 2), (0, 1)];
        for (int i = 0; i < 8; i++)
        {
            Canvas.SetLeft(Handles.Children[i], xs[at[i].C] - 4);
            Canvas.SetTop(Handles.Children[i], ys[at[i].R] - 4);
        }
    }

    // ---------------- 标注 ----------------

    void RenderMarks()
    {
        MarksLayer.Children.Clear();
        PickedFrame.Visibility = Visibility.Collapsed;
        if (Session.Owner != this) return;
        // 铺满整屏的透明底：合成时 RenderTargetBitmap 只画子元素的包围盒再拉伸到要的尺寸，垫上它包围盒才等于整屏、1:1 不缩放
        MarksLayer.Children.Add(new Rectangle { Width = bounds.Width, Height = bounds.Height, Fill = Transparent });
        // 标注存的是虚拟桌面物理像素，画布原点是这块屏左上角：统一在这里换成本屏局部坐标再画（显示和合成共用这一层）。
        // 命中测试、选中框、拖动、撤销、马赛克仍按虚拟桌面坐标，不受影响（issue 111）
        foreach (var m in Session.Marks)
        {
            if (m.IsMosaic || m == editing) continue;
            if (MarkElement(m.ToLocal(bounds.X, bounds.Y)) is { } e) MarksLayer.Children.Add(e);
        }
        if (Session.Picked is { } p && !Session.Finishing)
        {
            var r = ToDip(p.Bounds);
            Place(PickedFrame, new Rect(r.X - 3, r.Y - 3, r.Width + 6, r.Height + 6), 0);
        }
    }

    /// <summary>一个标注的界面元素。<paramref name="m"/> 必须是本屏局部物理像素（<see cref="ScreenMark.ToLocal"/>）。</summary>
    UIElement? MarkElement(ScreenMark m)
    {
        var brush = new SolidColorBrush(Session.ColorOf(m.Color));
        switch (m.Kind)
        {
            case MarkTool.Rect or MarkTool.Ellipse:
            {
                // 描边压在边线中间（同原型 SVG），所以矩形向外扩半个线宽
                var r = m.Bounds;
                double w = m.StrokeWidth;
                Shape shape = m.Kind == MarkTool.Rect
                    ? new Rectangle { RadiusX = 3 * m.Scale, RadiusY = 3 * m.Scale }
                    : new Ellipse();
                shape.Stroke = brush;
                shape.StrokeThickness = w;
                shape.Width = r.Width + w;
                shape.Height = r.Height + w;
                Canvas.SetLeft(shape, r.Left - w / 2);
                Canvas.SetTop(shape, r.Top - w / 2);
                return shape;
            }
            case MarkTool.Arrow:
            {
                double w = m.StrokeWidth, dx = m.X2 - m.X1, dy = m.Y2 - m.Y1, len = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                double ux = dx / len, uy = dy / len, head = Math.Min(m.ArrowHead, len * 0.9);
                double bx = m.X2 - ux * head, by = m.Y2 - uy * head, nx = -uy * head * 0.55, ny = ux * head * 0.55;
                var canvas = new Canvas();
                canvas.Children.Add(new Line { X1 = m.X1, Y1 = m.Y1, X2 = bx + ux * w * 0.5, Y2 = by + uy * w * 0.5, Stroke = brush, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Flat });
                var headShape = new Polygon { Fill = brush, StrokeLineJoin = PenLineJoin.Round, Stroke = brush, StrokeThickness = Math.Max(1, w * 0.3) };
                headShape.Points.Add(new Point(m.X2, m.Y2));
                headShape.Points.Add(new Point(bx + nx, by + ny));
                headShape.Points.Add(new Point(bx - nx, by - ny));
                canvas.Children.Add(headShape);
                return canvas;
            }
            case MarkTool.Pen or MarkTool.Highlighter:
            {
                bool hl = m.Kind == MarkTool.Highlighter;
                var line = new Polyline
                {
                    Stroke = brush, StrokeThickness = hl ? m.HighlighterWidth : m.StrokeWidth, Opacity = hl ? 0.42 : 1,
                    StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                };
                foreach (var p in m.Points) line.Points.Add(p);
                if (m.Points.Count == 1) line.Points.Add(new Point(m.Points[0].X + 0.01, m.Points[0].Y));
                return line;
            }
            case MarkTool.Text:
            {
                var t = MarkText(m);
                Canvas.SetLeft(t, m.X1);
                Canvas.SetTop(t, m.Y1);
                return t;
            }
            case MarkTool.Number:
            {
                double size = m.NumberSize, ring = 2 * m.Scale;
                // 白色序号放在白底上看不见：白色时圆底换成深色
                var fill = m.Color == 4 ? new SolidColorBrush(Session.ColorOf(5)) : brush;
                var grid = new Grid { Width = size + ring * 2, Height = size + ring * 2 };
                grid.Children.Add(new Ellipse { Fill = new SolidColorBrush(Microsoft.UI.Colors.White) });
                grid.Children.Add(new Ellipse { Fill = fill, Margin = new Thickness(ring) });
                grid.Children.Add(new TextBlock
                {
                    Text = m.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    FontSize = size * 0.55, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Segoe UI"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
                });
                Canvas.SetLeft(grid, m.X1 - size / 2 - ring);
                Canvas.SetTop(grid, m.Y1 - size / 2 - ring);
                return grid;
            }
        }
        return null;
    }

    TextBlock MarkText(ScreenMark m) => new()
    {
        Text = m.Text, Foreground = new SolidColorBrush(Session.ColorOf(m.Color)), FontSize = m.FontSize, FontWeight = FontWeights.SemiBold,
        FontFamily = Text1Proto.FontFamily, Padding = new Thickness(4 * m.Scale, 2 * m.Scale, 4 * m.Scale, 2 * m.Scale), LineHeight = m.FontSize * 1.3,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
    };

    // ---------------- 马赛克：按屏幕物理像素格子取平均色 ----------------

    internal void RenderMosaic()
    {
        if (Session.Owner != this || !Session.Marks.Any(m => m.IsMosaic))
        {
            if (mosaicPixels != null) { mosaicPixels = null; mosaicBitmap = null; MosaicImage.Source = null; }
            return;
        }
        var image = Monitor.Image;
        int w = image.Width, h = image.Height;
        mosaicPixels ??= new byte[w * h * 4];
        Array.Clear(mosaicPixels);
        foreach (var m in Session.Marks.Where(m => m.IsMosaic)) Pixelate(m);
        if (mosaicBitmap == null)
        {
            mosaicBitmap = new WriteableBitmap(w, h);
            MosaicImage.Source = mosaicBitmap;
            MosaicImage.Width = width;
            MosaicImage.Height = height;
        }
        using (var stream = mosaicBitmap.PixelBuffer.AsStream()) stream.Write(mosaicPixels);
        mosaicBitmap.Invalidate();
    }

    void Pixelate(ScreenMark m)
    {
        var image = Monitor.Image;
        int cell = m.CellSize, w = image.Width, h = image.Height;
        if (!m.Brush)
        {
            var r = m.Bounds;
            int l = Math.Max(0, (int)Math.Floor(r.Left - bounds.X)), t = Math.Max(0, (int)Math.Floor(r.Top - bounds.Y));
            int rr = Math.Min(w, (int)Math.Ceiling(r.Right - bounds.X)), b = Math.Min(h, (int)Math.Ceiling(r.Bottom - bounds.Y));
            if (rr <= l || b <= t) return;
            // 格子对齐整块屏的物理像素（不跟着框的位置变）
            for (int cy = FloorDiv(t, cell) * cell; cy < b; cy += cell)
                for (int cx = FloorDiv(l, cell) * cell; cx < rr; cx += cell)
                    Fill(cx, cy, cell, Math.Max(l, cx), Math.Max(t, cy), Math.Min(rr, cx + cell), Math.Min(b, cy + cell));
            return;
        }
        // 涂抹：沿轨迹每半格取一个点，半径内的格子整格打码
        var cells = new HashSet<(int, int)>();
        double radius = m.BrushRadius;
        void Stamp(double x, double y)
        {
            double lx = x - bounds.X, ly = y - bounds.Y;
            for (int gy = FloorDiv((int)Math.Floor(ly - radius), cell); gy * cell <= ly + radius; gy++)
                for (int gx = FloorDiv((int)Math.Floor(lx - radius), cell); gx * cell <= lx + radius; gx++)
                {
                    double ccx = gx * cell + cell / 2.0, ccy = gy * cell + cell / 2.0;
                    if ((ccx - lx) * (ccx - lx) + (ccy - ly) * (ccy - ly) <= radius * radius) cells.Add((gx, gy));
                }
        }
        for (int i = 0; i < m.Points.Count; i++)
        {
            var p = m.Points[i];
            if (i == 0) { Stamp(p.X, p.Y); continue; }
            var q = m.Points[i - 1];
            double len = Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));
            int steps = Math.Max(1, (int)Math.Ceiling(len / (cell / 2.0)));
            for (int s = 1; s <= steps; s++) Stamp(q.X + (p.X - q.X) * s / steps, q.Y + (p.Y - q.Y) * s / steps);
        }
        foreach (var (gx, gy) in cells)
        {
            int cx = gx * cell, cy = gy * cell;
            Fill(cx, cy, cell, Math.Max(0, cx), Math.Max(0, cy), Math.Min(w, cx + cell), Math.Min(h, cy + cell));
        }
    }

    static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>格子 (cx, cy, cell) 里冻结画面的平均色，涂到 [x1, x2) × [y1, y2)。</summary>
    void Fill(int cx, int cy, int cell, int x1, int y1, int x2, int y2)
    {
        var image = Monitor.Image;
        int w = image.Width, h = image.Height;
        int ax = Math.Max(0, cx), ay = Math.Max(0, cy), bx = Math.Min(w, cx + cell), by = Math.Min(h, cy + cell);
        if (bx <= ax || by <= ay || x2 <= x1 || y2 <= y1) return;
        long sb = 0, sg = 0, sr = 0;
        var src = image.Pixels;
        for (int y = ay; y < by; y++)
            for (int x = ax, i = (y * w + ax) * 4; x < bx; x++, i += 4) { sb += src[i]; sg += src[i + 1]; sr += src[i + 2]; }
        long n = (long)(bx - ax) * (by - ay);
        byte b = (byte)(sb / n), g = (byte)(sg / n), r = (byte)(sr / n);
        var dst = mosaicPixels!;
        for (int y = y1; y < y2; y++)
            for (int x = x1, i = (y * w + x1) * 4; x < x2; x++, i += 4) { dst[i] = b; dst[i + 1] = g; dst[i + 2] = r; dst[i + 3] = 255; }
    }

    // ---------------- 放大镜 ----------------

    const int MagCols = 11, MagRows = 9, MagCellDip = 12;

    void ShowMagnifier()
    {
        bool show = hovering && !Session.Finishing && (Session.Selection == null || drag is DragKind.Selecting or DragKind.Resizing) && bounds.Contains(pointer.X, pointer.Y);
        if (!show) { Magnifier.Visibility = Visibility.Collapsed; return; }
        int cell = Math.Max(1, (int)Math.Round(MagCellDip * scale));
        int bw = MagCols * cell, bh = MagRows * cell;
        if (magnifierBitmap == null || magnifierCell != cell)
        {
            magnifierCell = cell;
            magnifierBitmap = new WriteableBitmap(bw, bh);
            magnifierPixels = new byte[bw * bh * 4];
            MagnifierImage.Source = magnifierBitmap;
            MagnifierImage.Width = bw / scale;
            MagnifierImage.Height = bh / scale;
            Magnifier.Width = bw / scale;
        }
        var image = Monitor.Image;
        var px = magnifierPixels!;
        int ox = pointer.X - bounds.X - MagCols / 2, oy = pointer.Y - bounds.Y - MagRows / 2;
        for (int row = 0; row < MagRows; row++)
            for (int col = 0; col < MagCols; col++)
            {
                int sx = ox + col, sy = oy + row;
                byte b = 0x14, g = 0x14, r = 0x18;
                if (sx >= 0 && sy >= 0 && sx < image.Width && sy < image.Height)
                {
                    int i = (sy * image.Width + sx) * 4;
                    b = image.Pixels[i]; g = image.Pixels[i + 1]; r = image.Pixels[i + 2];
                }
                for (int y = 0; y < cell; y++)
                    for (int x = 0; x < cell; x++)
                    {
                        int o = ((row * cell + y) * bw + col * cell + x) * 4;
                        // 像素格线：白 12%
                        bool line = x == 0 || y == 0;
                        bool center = row == MagRows / 2 && col == MagCols / 2 && (x == 0 || y == 0 || x == cell - 1 || y == cell - 1);
                        if (center) { px[o] = px[o + 1] = px[o + 2] = 255; }
                        else if (line) { px[o] = (byte)(b + (255 - b) * 12 / 100); px[o + 1] = (byte)(g + (255 - g) * 12 / 100); px[o + 2] = (byte)(r + (255 - r) * 12 / 100); }
                        else { px[o] = b; px[o + 1] = g; px[o + 2] = r; }
                        px[o + 3] = 255;
                    }
            }
        using (var stream = magnifierBitmap!.PixelBuffer.AsStream()) stream.Write(px);
        magnifierBitmap.Invalidate();
        var c = ColorAt(pointer.X, pointer.Y) ?? Windows.UI.Color.FromArgb(255, 0, 0, 0);
        MagnifierPos.Text = $"{pointer.X}, {pointer.Y}";
        MagnifierHex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        MagnifierSwatch.Background = new SolidColorBrush(c);
        // 第三行：按设置的颜色格式写（HEX 时不重复）
        bool formatted = Session.Format != Pane.Settings.ColorFormat.Hex;
        MagnifierFormat.Text = formatted ? Session.FormatColor(c) : "";
        MagnifierFormat.Visibility = formatted ? Visibility.Visible : Visibility.Collapsed;
        MagnifierHint.Visibility = Session.Selection == null ? Visibility.Visible : Visibility.Collapsed;
        Magnifier.Visibility = Visibility.Visible;
        // 鼠标右下 18，放不下翻到左边 / 上边
        double dx = (pointer.X - bounds.X) / scale, dy = (pointer.Y - bounds.Y) / scale;
        double mw = Magnifier.Width, mh = bh / scale + (Session.Selection == null ? 84 : 44) + (formatted ? 18 : 0);
        double left = dx + 18 + mw > width - 4 ? dx - 18 - mw : dx + 18;
        double top = dy + 18 + mh > height - 4 ? dy - 18 - mh : dy + 18;
        Canvas.SetLeft(Magnifier, Math.Max(4, left));
        Canvas.SetTop(Magnifier, Math.Max(4, top));
    }

    // ---------------- 底部提示 ----------------

    void BuildHint()
    {
        void Mouse(string action, string what)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            group.Children.Add(HintText(action, true));
            group.Children.Add(HintText(what, false));
            HintItems.Children.Add(group);
        }
        void Key(string key, string what, Panel target)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            group.Children.Add(Cap(key));
            group.Children.Add(HintText(what, false));
            target.Children.Add(group);
        }
        // 录屏模式（PANE-29）换一套提示
        if (BuildRecordHint(Mouse, (key, what) => Key(key, what, HintItems))) return;
        Mouse(Strings.Screenshot_Drag, Strings.Screenshot_HintSelect);
        Mouse(Strings.Screenshot_Click, Strings.Screenshot_HintWindow);
        Mouse(Strings.Screenshot_DoubleClick, Strings.Screenshot_HintCopy);
        if (Session.App.Store.Current.Screenshot.SelectionMiddlePin) Mouse(Strings.Screenshot_MiddleClick, Strings.Screenshot_HintPin);   // 195
        Key("C", Strings.Screenshot_HintColor, HintItems);
        // 上次截图还在（10 分钟内）时：Ctrl+Z 恢复
        Key("Ctrl+Z", Strings.Screenshot_HintLast, HintItems);
        lastHint = (FrameworkElement)HintItems.Children[^1];
        Key("Esc", Strings.Screenshot_HintExit, HintItems);
        TextBlock Small(string text) => new() { Text = text, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 11, LineHeight = 16, VerticalAlignment = VerticalAlignment.Center, FontFamily = Text1Proto.FontFamily };
        // 两行：C 复制颜色 / Tab 切换格式（放大镜只有 132 宽）
        foreach (var (key, what) in new[] { ("C", Strings.Screenshot_HintColor), ("Tab", Strings.Screenshot_HintFormat) })
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            line.Children.Add(Cap(key, 10));
            line.Children.Add(Small(what));
            MagnifierHint.Children.Add(line);
        }
    }

    FrameworkElement? lastHint;

    TextBlock HintText(string text, bool strong) => new()
    {
        Text = text, FontSize = 12, LineHeight = 18, VerticalAlignment = VerticalAlignment.Center, FontFamily = Text1Proto.FontFamily,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = new SolidColorBrush(strong ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF)),
    };

    /// <summary>深色底上的键帽（提示条、放大镜都压在压暗的画面上，不跟主题）。</summary>
    Border Cap(string key, double size = 11) => new()
    {
        MinWidth = 18, Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = key, FontSize = size, LineHeight = 16, TextAlignment = TextAlignment.Center, FontFamily = Text1Proto.FontFamily, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)) },
    };

    // ---------------- 工具条 ----------------

    static readonly (MarkTool Tool, string Glyph, Func<string> Tip)[] Tools =
    [
        (MarkTool.Rect, "square", () => Strings.Screenshot_Rect), (MarkTool.Ellipse, "circle", () => Strings.Screenshot_Ellipse),
        (MarkTool.Arrow, "9", () => Strings.Screenshot_Arrow), (MarkTool.Pen, "pencil", () => Strings.Screenshot_Pen),
        (MarkTool.Highlighter, "highlighter", () => Strings.Screenshot_Highlighter), (MarkTool.Text, "text", () => Strings.Screenshot_Text),
        (MarkTool.Number, "list-ordered", () => Strings.Screenshot_Number), (MarkTool.Mosaic, "mosaic", () => Strings.Screenshot_Mosaic),
    ];

    readonly Dictionary<MarkTool, (Grid Button, PaneIcon Icon)> toolButtons = [];
    Grid? undoButton, redoButton, liveButton;
    (Grid Button, PaneIcon Icon) beautyButton;

    void BuildBar()
    {
        foreach (var (tool, glyph, tip) in Tools)
        {
            var (button, icon) = BarButton(glyph, tip(), () => Session.SetTool(tool));
            toolButtons[tool] = (button, icon);
            BarItems.Children.Add(button);
        }
        BarItems.Children.Add(Separator());
        undoButton = BarButton("undo", Strings.Screenshot_UndoHint, Session.Undo).Button;
        redoButton = BarButton("redo", Strings.Screenshot_RedoHint, Session.Redo).Button;
        BarItems.Children.Add(undoButton);
        BarItems.Children.Add(redoButton);
        BarItems.Children.Add(Separator());
        // 美化（PANE-27）：打开美化条；美化开着（有任意一项）时图标是主题色
        beautyButton = BarButton("beautify", Strings.Screenshot_Beautify, Session.ToggleBeautify);
        BarItems.Children.Add(beautyButton.Button);
        // 长截图、录屏（PANE-29）：服务支持才出
        BuildCaptureButtons();
        BarItems.Children.Add(Separator());
        BarItems.Children.Add(BarButton("pin", Session.App.Store.Current.Screenshot.SelectionMiddlePin ? Strings.Screenshot_PinHintMiddle : Strings.Screenshot_PinHint, Session.Pin).Button);
        // 实时贴图（PANE-28）：选区是单击吸附的窗口、没有改动时才出
        liveButton = BarButton("live", Strings.Screenshot_LivePin, Session.PinLive).Button;
        BarItems.Children.Add(liveButton);
        // 提取文字（PANE-46，issue 117）：本机识别（离线增强模型或系统自带），不看 AI 开关
        BarItems.Children.Add(BarButton("scan-text", Strings.Screenshot_ExtractTextHint, Session.ExtractText).Button);
        if (ModuleGate.On(ModuleIds.Ai))
            BarItems.Children.Add(BarButton("ai", Strings.Screenshot_AiImage, Session.Recognize).Button);
        // 翻译（issue 104；任务 196 起归「翻译」能力，AI 停用也在）：原位译文或识别文字后打开翻译窗口
        if (ModuleGate.On(ModuleIds.Translation))
            BarItems.Children.Add(BarButton("translate", Strings.Common_Translate, Session.Translate).Button);
        BarItems.Children.Add(BarButton("save", Strings.Screenshot_SaveHint, Session.Save).Button);
        BarItems.Children.Add(BarButton("close", Strings.Screenshot_ExitHint, Session.Close).Button);

        // 主按钮「复制 Enter」：快捷键写成按钮里 70% 的小字（照 WinUI 主按钮的规矩）
        var copy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        copy.Children.Add(new PaneIcon { Glyph = "copy", Width = 15, Height = 15, Foreground = white, VerticalAlignment = VerticalAlignment.Center });
        copy.Children.Add(new TextBlock { Text = Strings.Common_Copy, Foreground = white, FontSize = 12, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        copy.Children.Add(new TextBlock { Text = "Enter", Foreground = white, Opacity = 0.7, FontSize = 11, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        var accent = (SolidColorBrush)Application.Current.Resources["PaneAccentBrush"];
        var primary = new Border { Height = 32, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 0, 0), CornerRadius = new CornerRadius(9), Background = accent, Child = copy };
        primary.PointerEntered += (_, _) => primary.Opacity = 0.9;
        primary.PointerExited += (_, _) => primary.Opacity = 1;
        primary.Tapped += (_, e) => { e.Handled = true; Session.Copy(); };
        Swallow(primary);
        BarItems.Children.Add(primary);
        Swallow(Bar);
        Swallow(Props);
        WireSizeTag();
    }

    /// <summary>工具条、参数条上的点击不传到截图层（不当成框选或画标注）。</summary>
    static void Swallow(UIElement e)
    {
        e.PointerPressed += (_, a) => a.Handled = true;
        e.PointerReleased += (_, a) => a.Handled = true;
        e.DoubleTapped += (_, a) => a.Handled = true;
        e.RightTapped += (_, a) => a.Handled = true;
    }

    (Grid Button, PaneIcon Icon) BarButton(string glyph, string tip, Action run)
    {
        var icon = new PaneIcon { Glyph = glyph, Width = 17, Height = 17, Foreground = Text1Proto.Foreground, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var button = new Grid { Width = 32, Height = 32, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), BorderBrush = Transparent, Background = Transparent };
        button.Children.Add(icon);
        ToolTipService.SetToolTip(button, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
        button.PointerEntered += (_, _) => { if (button.Opacity == 1 && button.Tag is not true) button.Background = HoverProto.Background; };
        button.PointerExited += (_, _) => { if (button.Tag is not true) button.Background = Transparent; };
        button.Tapped += (_, e) => { e.Handled = true; if (button.Opacity == 1) run(); };
        Swallow(button);
        return (button, icon);
    }

    static readonly Brush Transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    Border Separator() => new() { Width = 1, Height = 18, Margin = new Thickness(4, 0, 4, 0), Background = HoverProto.BorderBrush, VerticalAlignment = VerticalAlignment.Center };

    static void Toggle(Grid button, PaneIcon? icon, bool on, Brush selected, Brush stroke, Brush text)
    {
        button.Tag = on;
        button.Background = on ? selected : Transparent;
        button.BorderBrush = on ? stroke : Transparent;
        if (icon != null) icon.Foreground = on ? (Brush)Application.Current.Resources["PaneAccentBrush"] : text;
    }

    void UpdateBar()
    {
        bool show = IsOwner && drag is not DragKind.Selecting && !Session.Finishing && !Session.TextMode;   // 取字模式松开就识别，不出工具条
        if (!show)
        {
            Bar.Visibility = Props.Visibility = Beauty.Visibility = Visibility.Collapsed;
            UpdateQr(false, 0, 0, 0, 0, false, 0);
            return;
        }
        UpdateCaptureBar();
        foreach (var (tool, (button, icon)) in toolButtons) Toggle(button, icon, Session.Tool == tool, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        Toggle(beautyButton.Button, beautyButton.Icon, Session.Beautifying, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        if (!Session.Beautifying && Session.Look.Any) beautyButton.Icon.Foreground = (Brush)Application.Current.Resources["PaneAccentBrush"];
        liveButton!.Visibility = Session.SnapWindow != 0 && !Session.HasMarks && !Session.Restored ? Visibility.Visible : Visibility.Collapsed;
        undoButton!.Opacity = Session.CanUndo ? 1 : 0.35;
        redoButton!.Opacity = Session.CanRedo ? 1 : 0.35;
        Bar.Visibility = Visibility.Visible;
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double bw = Bar.DesiredSize.Width, bh = Bar.DesiredSize.Height;
        var s = ToDip(Session.Selection!.Value);
        // 第二条：美化条和参数条在同一位置，二选一
        BuildProps();
        if (Session.Beautifying) { Props.Visibility = Visibility.Collapsed; BuildBeauty(); Beauty.Visibility = Visibility.Visible; }
        else Beauty.Visibility = Visibility.Collapsed;
        var second = Session.Beautifying ? Beauty : Props;
        double ph = second.Visibility == Visibility.Visible ? 40 : 0;
        // 选区右下外侧；放不下放上方；都放不下放进选区里
        double left = Math.Clamp(s.Right - bw, 8, Math.Max(8, width - bw - 8));
        double top = s.Bottom + 8;
        bool above = false, inside = false;
        if (top + bh + ph + 8 > height)
        {
            top = s.Top - bh - 8;
            above = true;
            if (top - ph < 8) { top = s.Bottom - bh - 8; inside = true; above = false; }
        }
        Canvas.SetLeft(Bar, left);
        Canvas.SetTop(Bar, Math.Max(8, top));
        double secondHeight = 0;
        if (second.Visibility == Visibility.Visible)
        {
            second.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double pw = second.DesiredSize.Width, ph2 = second.DesiredSize.Height;
            secondHeight = ph2 + 6;
            Canvas.SetLeft(second, Math.Clamp(left, 8, Math.Max(8, width - pw - 8)));
            Canvas.SetTop(second, above || inside ? Math.Max(8, top) - ph2 - 6 : Math.Max(8, top) + bh + 6);
        }
        UpdateQr(true, left, Math.Max(8, top), bw, bh, above || inside, secondHeight);
    }

    // ---------------- 参数条：6 色 + 3 档粗细（文字是字号；马赛克是框选 / 涂抹 + 格子大小） ----------------

    void BuildProps()
    {
        var target = Session.Picked;
        var kind = target?.Kind ?? Session.Tool;
        if (kind == MarkTool.None) { Props.Visibility = Visibility.Collapsed; return; }
        int color = target?.Color ?? Session.Color, level = target?.Level ?? Session.Level;
        PropsItems.Children.Clear();
        if (kind == MarkTool.Mosaic)
        {
            bool brush = target?.Brush ?? Session.MosaicBrush;
            foreach (var (value, label) in new[] { (false, Strings.Screenshot_MosaicBox), (true, Strings.Screenshot_MosaicBrush) })
            {
                var chip = new Grid { Height = 26, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
                chip.Children.Add(new TextBlock { Text = label, FontSize = 12, FontFamily = Text1Proto.FontFamily, Foreground = Text1Proto.Foreground, VerticalAlignment = VerticalAlignment.Center });
                Toggle(chip, null, brush == value, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
                bool enabled = target == null;   // 画好的马赛克不改方式
                chip.Opacity = enabled || brush == value ? 1 : 0.35;
                chip.Tapped += (_, e) => { e.Handled = true; if (enabled) Session.SetStyle(null, null, value); };
                Swallow(chip);
                PropsItems.Children.Add(chip);
            }
        }
        else
        {
            for (int i = 0; i < MarkStyle.Colors.Length; i++)
            {
                int index = i;
                var c = Session.ColorOf(i);
                var dot = new Grid { Width = 24, Height = 24, Background = Transparent };
                if (i == color) dot.Children.Add(new Ellipse { Width = 22, Height = 22, Stroke = (Brush)Application.Current.Resources["PaneAccentBrush"], StrokeThickness = 2 });
                dot.Children.Add(new Ellipse { Width = 16, Height = 16, Fill = new SolidColorBrush(c), Stroke = i == 5 ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)) : new SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 0, 0, 0)), StrokeThickness = 1 });
                var name = i switch { 0 => Strings.Screenshot_Red, 1 => Strings.Screenshot_Orange, 2 => Strings.Screenshot_Green, 3 => Strings.Screenshot_Blue, 4 => Strings.Screenshot_White, _ => Strings.Screenshot_Black };
                ToolTipService.SetToolTip(dot, name);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dot, name);
                dot.Tapped += (_, e) => { e.Handled = true; Session.SetStyle(index, null); };
                Swallow(dot);
                PropsItems.Children.Add(dot);
            }
        }
        PropsItems.Children.Add(new Border { Width = 1, Height = 16, Margin = new Thickness(2, 0, 2, 0), Background = HoverProto.BorderBrush, VerticalAlignment = VerticalAlignment.Center });
        string[] names = kind == MarkTool.Text ? [Strings.Screenshot_Small, Strings.Screenshot_Medium, Strings.Screenshot_Large] : [Strings.Screenshot_Thin, Strings.Screenshot_Medium, Strings.Screenshot_Thick];
        for (int i = 0; i < 3; i++)
        {
            int index = i;
            var b = new Grid { Width = 26, Height = 26, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
            UIElement face = kind == MarkTool.Text
                ? new TextBlock { Text = "A", FontSize = 11 + i * 3, FontWeight = FontWeights.SemiBold, FontFamily = Text1Proto.FontFamily, Foreground = Text1Proto.Foreground, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : kind == MarkTool.Mosaic
                    ? MosaicGlyph(i)
                    : new Ellipse { Width = 4 + i * 4, Height = 4 + i * 4, Fill = Text1Proto.Foreground, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            b.Children.Add(face);
            Toggle(b, null, level == i, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
            ToolTipService.SetToolTip(b, names[i]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, names[i]);
            b.Tapped += (_, e) => { e.Handled = true; Session.SetStyle(null, index); };
            Swallow(b);
            PropsItems.Children.Add(b);
        }
        Props.Visibility = Visibility.Visible;
    }

    // 马赛克的格子大小：2×2 小方块，三档越来越大
    UIElement MosaicGlyph(int level)
    {
        double s = 3 + level * 2;
        var g = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, ColumnSpacing = 1, RowSpacing = 1 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(s) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(s) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(s) });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(s) });
        for (int i = 0; i < 4; i++)
        {
            var r = new Rectangle { Fill = Text1Proto.Foreground, Opacity = i is 0 or 3 ? 1 : 0.45 };
            Grid.SetRow(r, i / 2);
            Grid.SetColumn(r, i % 2);
            g.Children.Add(r);
        }
        return g;
    }

    // ---------------- 合成：冻结画面裁剪 + 马赛克 + 标注，按物理像素，不重采样 ----------------

    internal async Task<ScreenshotImage> ComposeAsync(ScreenRect rect, IReadOnlyList<ScreenMark> marks)
    {
        var image = Monitor.Image;
        var clip = ClipToScreen(rect);
        int lx = clip.X - bounds.X, ly = clip.Y - bounds.Y, w = clip.Width, h = clip.Height;
        // 宿主保证冻结图和显示器同尺寸（物理像素）；保险起见再夹一次
        w = Math.Min(w, image.Width - lx);
        h = Math.Min(h, image.Height - ly);
        if (w <= 0 || h <= 0) throw new InvalidOperationException(Strings.Common_TryAgain);
        var pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(image.Pixels, ((ly + y) * image.Width + lx) * 4, pixels, y * w * 4, w * 4);
        if (mosaicPixels is { } mosaic)
            for (int y = 0; y < h; y++)
                for (int x = 0, s = ((ly + y) * image.Width + lx) * 4, d = y * w * 4; x < w; x++, s += 4, d += 4)
                    if (mosaic[s + 3] != 0) { pixels[d] = mosaic[s]; pixels[d + 1] = mosaic[s + 1]; pixels[d + 2] = mosaic[s + 2]; }
        if (marks.Any(m => !m.IsMosaic))
        {
            RenderMarks();
            MarksLayer.UpdateLayout();
            var target = new RenderTargetBitmap();
            await target.RenderAsync(MarksLayer, image.Width, image.Height);
            var buffer = (await target.GetPixelsAsync()).ToArray();
            int tw = target.PixelWidth, th = target.PixelHeight;
            double fx = (double)tw / image.Width, fy = (double)th / image.Height;
            bool exact = tw == image.Width && th == image.Height;
            for (int y = 0; y < h; y++)
                for (int x = 0, d = y * w * 4; x < w; x++, d += 4)
                {
                    int sx = exact ? lx + x : (int)((lx + x) * fx), sy = exact ? ly + y : (int)((ly + y) * fy);
                    if (sx >= tw || sy >= th) continue;
                    int s = (sy * tw + sx) * 4;
                    int a = buffer[s + 3];
                    if (a == 0) continue;
                    // 预乘 alpha：结果 = 标注 + 底 × (1 - a)
                    int inv = 255 - a;
                    pixels[d] = (byte)Math.Min(255, buffer[s] + pixels[d] * inv / 255);
                    pixels[d + 1] = (byte)Math.Min(255, buffer[s + 1] + pixels[d + 1] * inv / 255);
                    pixels[d + 2] = (byte)Math.Min(255, buffer[s + 2] + pixels[d + 2] * inv / 255);
                }
        }
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new ScreenshotImage(w, h, pixels);
    }
}
