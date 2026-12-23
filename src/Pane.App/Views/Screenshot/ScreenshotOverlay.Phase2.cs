// 截图层二期（设计负责人，2026-12-02，PANE-26 / 27，docs/design.md「截图二期」，原型 prototype/screenshot.html）：
// 尺寸菜单、美化条和美化预览、二维码（后台扫描、小片、虚线框）、恢复上次截图的补丁图。
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views.Screenshot;

public sealed partial class ScreenshotOverlay
{
    internal ScreenRect Bounds => bounds;
    /// <summary>这块屏的缩放（物理像素 / DIP）。</summary>
    internal double DpiScale => scale;

    // ---------------- 恢复上次截图 ----------------

    /// <summary>选区里的冻结原图（BGRA，没打码、没标注）；选区不在这块屏里时为 null。</summary>
    internal byte[]? CropFrame(ScreenRect rect)
    {
        var image = Monitor.Image;
        int lx = rect.X - bounds.X, ly = rect.Y - bounds.Y;
        if (lx < 0 || ly < 0 || rect.Width <= 0 || rect.Height <= 0 || lx + rect.Width > image.Width || ly + rect.Height > image.Height) return null;
        var pixels = new byte[rect.Width * rect.Height * 4];
        for (int y = 0; y < rect.Height; y++) Buffer.BlockCopy(image.Pixels, ((ly + y) * image.Width + lx) * 4, pixels, y * rect.Width * 4, rect.Width * 4);
        return pixels;
    }

    /// <summary>把上次截图的原图写回这次冻结画面的那一块（合成、马赛克、放大镜都取它），再盖一张补丁图显示。</summary>
    internal void PatchFrame(ScreenRect rect, byte[] pixels)
    {
        var image = Monitor.Image;
        int lx = rect.X - bounds.X, ly = rect.Y - bounds.Y;
        if (lx < 0 || ly < 0 || lx + rect.Width > image.Width || ly + rect.Height > image.Height || pixels.Length != rect.Width * rect.Height * 4) return;
        for (int y = 0; y < rect.Height; y++) Buffer.BlockCopy(pixels, y * rect.Width * 4, image.Pixels, ((ly + y) * image.Width + lx) * 4, rect.Width * 4);
        var bitmap = new WriteableBitmap(rect.Width, rect.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        bitmap.Invalidate();
        RestorePatch.Source = bitmap;
        var r = ToDip(rect);
        Canvas.SetLeft(RestorePatch, r.X);
        Canvas.SetTop(RestorePatch, r.Y);
        RestorePatch.Width = r.Width;
        RestorePatch.Height = r.Height;
        RestorePatch.Visibility = Visibility.Visible;
        mosaicPixels = null;
    }

    // ---------------- 尺寸标牌和尺寸菜单 ----------------

    static readonly ScreenshotPreset[] BuiltinPresets = [new(1920, 1080), new(1280, 720), new(800, 600)];

    void PlaceSizeTag(ScreenRect size, Rect hole)
    {
        SizeText.Text = $"{size.Width} × {size.Height}" + GifSuffix(size);
        bool menu = drag == DragKind.None && !Session.Restored;
        SizeChevron.Visibility = menu ? Visibility.Visible : Visibility.Collapsed;
        SizeTag.IsHitTestVisible = menu;
        SizeTag.Visibility = Visibility.Visible;
        // 录 GIF 时标牌更长（带输出尺寸）：按实际宽度留边
        SizeTag.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(SizeTag, Math.Min(hole.Left, width - Math.Max(110, SizeTag.DesiredSize.Width + 8)));
        Canvas.SetTop(SizeTag, hole.Top >= 28 ? hole.Top - 26 : hole.Top + 4);
        if (SizeMenu.Visibility == Visibility.Visible) PlaceSizeMenu();
    }

    void WireSizeTag()
    {
        SizeTag.Tapped += (_, e) =>
        {
            e.Handled = true;
            if (SizeMenu.Visibility == Visibility.Visible) HideSizeMenu();
            else ShowSizeMenu();
        };
        SizeTag.PointerEntered += (_, _) => SizeTag.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0, 0, 0));
        SizeTag.PointerExited += (_, _) => SizeTag.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xA6, 0, 0, 0));
        Swallow(SizeTag);
        Swallow(SizeMenu);
        Swallow(QrChip);
        Swallow(Beauty);
        SizeMenu.Background = Bar.Background;
        QrChip.Background = Bar.Background;
        Beauty.Background = Bar.Background;
    }

    internal void HideSizeMenu()
    {
        if (SizeMenu.Visibility != Visibility.Visible) return;
        SizeMenu.Visibility = Visibility.Collapsed;
        Focus(FocusState.Programmatic);
    }

    void ShowSizeMenu()
    {
        if (Session.Selection is not { } sel || Session.Restored) return;
        SizeMenuItems.Children.Clear();

        // 第一行：宽 × 高（物理像素），回车生效
        TextBox Box(int value, string name)
        {
            var box = new TextBox { Style = (Style)Resources["SizeBox"], Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 84, InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.Number) } } };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, name);
            return box;
        }
        var w = Box(sel.Width, Strings.Screenshot_Width);
        var h = Box(sel.Height, Strings.Screenshot_Height);
        void Apply()
        {
            if (int.TryParse(w.Text.Trim(), out var nw) && int.TryParse(h.Text.Trim(), out var nh) && nw >= 4 && nh >= 4)
            {
                HideSizeMenu();
                Session.Resize(nw, nh);
            }
        }
        foreach (var box in new[] { w, h })
            box.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter) { e.Handled = true; Apply(); }
                else if (e.Key == VirtualKey.Escape) { e.Handled = true; HideSizeMenu(); }
            };
        var inputs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(6, 4, 6, 6), HorizontalAlignment = HorizontalAlignment.Left };
        inputs.Children.Add(w);
        inputs.Children.Add(new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center, Foreground = Text3Proto.Foreground, FontFamily = Text1Proto.FontFamily });
        inputs.Children.Add(h);
        SizeMenuItems.Children.Add(inputs);

        if (Session.App.LastSelectionSize is { } last)
            SizeMenuItems.Children.Add(MenuRow("history", Strings.Screenshot_LastSelection, $"{last.W} × {last.H}", () => { HideSizeMenu(); Session.Resize(last.W, last.H); }));
        SizeMenuItems.Children.Add(MenuSeparator());
        SizeMenuItems.Children.Add(new TextBlock { Text = Strings.Screenshot_Presets, Margin = new Thickness(10, 2, 10, 4), FontSize = 11, Foreground = Text3Proto.Foreground, FontFamily = Text1Proto.FontFamily });
        foreach (var p in BuiltinPresets)
            SizeMenuItems.Children.Add(MenuRow("ruler", $"{p.Width} × {p.Height}", null, () => { HideSizeMenu(); Session.Resize(p.Width, p.Height); }));
        foreach (var p in Session.App.Store.Current.Screenshot.SizePresets)
        {
            var row = MenuRow("ruler", $"{p.Width} × {p.Height}", null, () => { HideSizeMenu(); Session.Resize(p.Width, p.Height); });
            var remove = new Grid { Width = 22, Height = 22, CornerRadius = new CornerRadius(6), Background = Transparent };
            remove.Children.Add(new PaneIcon { Glyph = "close", Width = 12, Height = 12, Foreground = Text3Proto.Foreground, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            ToolTipService.SetToolTip(remove, Strings.Common_Remove);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, Strings.Common_Remove);
            remove.PointerEntered += (_, _) => remove.Background = HoverProto.Background;
            remove.PointerExited += (_, _) => remove.Background = Transparent;
            remove.Tapped += (_, e) => { e.Handled = true; Session.RemovePreset(p); ShowSizeMenu(); };
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            SizeMenuItems.Children.Add(row);
        }
        SizeMenuItems.Children.Add(MenuSeparator());
        SizeMenuItems.Children.Add(MenuRow("plus", Strings.Screenshot_SavePreset, $"{sel.Width} × {sel.Height}", () => { HideSizeMenu(); Session.SavePreset(); }));

        SizeMenu.Visibility = Visibility.Visible;
        PlaceSizeMenu();
        w.Loaded += (_, _) => { w.Focus(FocusState.Programmatic); w.SelectAll(); };
    }

    void PlaceSizeMenu()
    {
        SizeMenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double mh = SizeMenu.DesiredSize.Height;
        double left = Math.Min(Canvas.GetLeft(SizeTag), width - 236 - 8);
        double top = Canvas.GetTop(SizeTag) + 26 + 4;
        if (top + mh > height - 8) top = Math.Max(8, Canvas.GetTop(SizeTag) - mh - 4);
        Canvas.SetLeft(SizeMenu, Math.Max(8, left));
        Canvas.SetTop(SizeMenu, top);
    }

    Grid MenuRow(string glyph, string text, string? sub, Action run)
    {
        var row = new Grid { Height = 32, Padding = new Thickness(10, 0, 6, 0), ColumnSpacing = 10, CornerRadius = new CornerRadius(8), Background = Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new PaneIcon { Glyph = glyph, Width = 15, Height = 15, Foreground = Text3Proto.Foreground, VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = Text1Proto.Foreground, FontFamily = Text1Proto.FontFamily };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        if (sub != null)
        {
            var s = new TextBlock { Text = sub, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Text3Proto.Foreground, FontFamily = Text1Proto.FontFamily, Margin = new Thickness(0, 0, 4, 0) };
            Grid.SetColumn(s, 2);
            row.Children.Add(s);
        }
        row.PointerEntered += (_, _) => row.Background = HoverProto.Background;
        row.PointerExited += (_, _) => row.Background = Transparent;
        row.Tapped += (_, e) => { e.Handled = true; run(); };
        return row;
    }

    Border MenuSeparator() => new() { Height = 1, Margin = new Thickness(10, 4, 10, 4), Background = HoverProto.BorderBrush };

    // ---------------- 美化条 ----------------

    static readonly Func<string>[] BackgroundNames =
    [
        () => Strings.Screenshot_BackgroundNone, () => Strings.Screenshot_BackgroundMist, () => Strings.Screenshot_BackgroundTeal,
        () => Strings.Screenshot_BackgroundSunset, () => Strings.Screenshot_BackgroundGraphite, () => Strings.Screenshot_BackgroundCloud,
    ];

    static Windows.UI.Color Rgb(uint v) => Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);

    static LinearGradientBrush Gradient(int background)
    {
        var (from, to) = ScreenshotBeautify.Backgrounds[background - 1];
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop { Color = Rgb(from), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Rgb(to), Offset = 1 });
        return brush;
    }

    void BuildBeauty()
    {
        var look = Session.Look;
        var text = Session.App.Store.Current.Screenshot.Beautify?.WatermarkText;
        BeautyItems.Children.Clear();
        BeautyItems.Children.Add(BeautyChip(Strings.Screenshot_Rounded, look.Rounded, true, null, () => Session.SetLook(look with { Rounded = !look.Rounded })));
        BeautyItems.Children.Add(BeautyChip(Strings.Screenshot_Shadow, look.Shadow, true, null, () => Session.SetLook(look with { Shadow = !look.Shadow })));
        BeautyItems.Children.Add(new Border { Width = 1, Height = 16, Margin = new Thickness(2, 0, 2, 0), Background = HoverProto.BorderBrush, VerticalAlignment = VerticalAlignment.Center });
        for (int i = 0; i <= ScreenshotBeautify.Backgrounds.Length; i++)
        {
            int index = i;
            bool on = look.Background == i || i == 0 && look.Background is < 1 or > 5;
            var swatch = new Grid { Width = 24, Height = 24 };
            if (on) swatch.Children.Add(new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), BorderBrush = (Brush)Application.Current.Resources["PaneAccentBrush"] });
            var face = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 0, 0, 0)) };
            if (i == 0)
            {
                // 无：空心框加一道斜线
                face.BorderBrush = Text3Proto.Foreground;
                face.Child = new Line { X1 = 3, Y1 = 13, X2 = 13, Y2 = 3, Stroke = Text3Proto.Foreground, StrokeThickness = 1.2 };
            }
            else face.Background = Gradient(i);
            swatch.Children.Add(face);
            var name = BackgroundNames[i]();
            ToolTipService.SetToolTip(swatch, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatch, name);
            swatch.Tapped += (_, e) => { e.Handled = true; Session.SetLook(look with { Background = index }); };
            Swallow(swatch);
            BeautyItems.Children.Add(swatch);
        }
        BeautyItems.Children.Add(new Border { Width = 1, Height = 16, Margin = new Thickness(2, 0, 2, 0), Background = HoverProto.BorderBrush, VerticalAlignment = VerticalAlignment.Center });
        bool canMark = !string.IsNullOrWhiteSpace(text);
        BeautyItems.Children.Add(BeautyChip(Strings.Screenshot_Watermark, look.Watermark && canMark, canMark,
            canMark ? string.Format(Strings.Screenshot_WatermarkTip, text) : Strings.Screenshot_WatermarkUnset,
            () => Session.SetLook(look with { Watermark = !look.Watermark })));
    }

    Grid BeautyChip(string label, bool on, bool enabled, string? tip, Action run)
    {
        var chip = new Grid { Height = 26, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        chip.Children.Add(new TextBlock { Text = label, FontSize = 12, FontFamily = Text1Proto.FontFamily, Foreground = Text1Proto.Foreground, VerticalAlignment = VerticalAlignment.Center });
        Toggle(chip, null, on, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        chip.Opacity = enabled ? 1 : 0.35;
        if (tip != null) ToolTipService.SetToolTip(chip, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, label);
        chip.Tapped += (_, e) => { e.Handled = true; if (enabled) run(); };
        Swallow(chip);
        return chip;
    }

    // ---------------- 美化预览 ----------------

    /// <summary>美化开着时压暗的挖空：有背景时挖到背景外沿。</summary>
    Rect? BeautyHole(Rect selection)
    {
        var look = Session.Look;
        if (!look.Any || look.Background is < 1 or > 5) return null;
        double pad = ScreenshotBeautify.Padding;
        return new Rect(selection.X - pad, selection.Y - pad, selection.Width + pad * 2, selection.Height + pad * 2);
    }

    static Geometry RoundedRect(Rect r, double radius)
    {
        var figure = new PathFigure { StartPoint = new Point(r.Left + radius, r.Top), IsClosed = true };
        void Line(double x, double y) => figure.Segments.Add(new LineSegment { Point = new Point(x, y) });
        void Arc(double x, double y) => figure.Segments.Add(new ArcSegment { Point = new Point(x, y), Size = new Size(radius, radius), SweepDirection = SweepDirection.Clockwise });
        Line(r.Right - radius, r.Top); Arc(r.Right, r.Top + radius);
        Line(r.Right, r.Bottom - radius); Arc(r.Right - radius, r.Bottom);
        Line(r.Left + radius, r.Bottom); Arc(r.Left, r.Bottom - radius);
        Line(r.Left, r.Top + radius); Arc(r.Left + radius, r.Top);
        var g = new PathGeometry();
        g.Figures.Add(figure);
        return g;
    }

    static Geometry Hole(Rect outer, Rect inner, double radius)
    {
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry { Rect = outer });
        group.Children.Add(radius > 0 ? RoundedRect(inner, radius) : new RectangleGeometry { Rect = inner });
        return group;
    }

    /// <summary>
    /// 预览（近似，出图以工程的 BeautifyAsync 为准）：背景渐变、圆角外（没背景时按压暗色补）、阴影（选区外三条渐变带）、水印。
    /// </summary>
    void RenderBeauty(Rect? hole)
    {
        BeautyLayer.Children.Clear();
        var look = Session.Look;
        if (hole is not { } r || !IsOwner || Session.Finishing || !look.Any) return;
        double rad = look.Rounded ? ScreenshotBeautify.Radius : 0;
        bool bg = look.Background is >= 1 and <= 5;
        if (bg)
        {
            double pad = ScreenshotBeautify.Padding;
            var outer = new Rect(r.X - pad, r.Y - pad, r.Width + pad * 2, r.Height + pad * 2);
            BeautyLayer.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = Hole(outer, r, rad), Fill = Gradient(look.Background) });
        }
        else if (rad > 0)
            BeautyLayer.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = Hole(r, r, rad), Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x6B, 0, 0, 0)) });
        if (look.Shadow) AddShadow(r, rad);
        if (look.HasWatermark) AddWatermark(r, look);
    }

    void AddShadow(Rect r, double rad)
    {
        byte a = (byte)Math.Round(ScreenshotBeautify.ShadowOpacity * 255);
        double blur = ScreenshotBeautify.ShadowBlur, off = ScreenshotBeautify.ShadowOffset;
        Rectangle Strip(double x, double y, double w, double h, Point from, Point to, byte alpha)
        {
            var brush = new LinearGradientBrush { StartPoint = from, EndPoint = to };
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(alpha, 0, 0, 0), Offset = 0 });
            brush.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 1 });
            var s = new Rectangle { Width = Math.Max(0, w), Height = Math.Max(0, h), Fill = brush };
            Canvas.SetLeft(s, x);
            Canvas.SetTop(s, y);
            return s;
        }
        // 下边：阴影向下偏移，最浓；左右两边从偏移处开始，淡一些
        BeautyLayer.Children.Add(Strip(r.Left + rad / 2, r.Bottom, r.Width - rad, off + blur / 2, new Point(0, 0), new Point(0, 1), a));
        BeautyLayer.Children.Add(Strip(r.Left - blur / 2, r.Top + off + rad, blur / 2, r.Height - off - rad, new Point(1, 0), new Point(0, 0), (byte)(a / 2)));
        BeautyLayer.Children.Add(Strip(r.Right, r.Top + off + rad, blur / 2, r.Height - off - rad, new Point(0, 0), new Point(1, 0), (byte)(a / 2)));
    }

    void AddWatermark(Rect r, ScreenshotBeautify look)
    {
        var text = look.WatermarkText!.Trim();
        var clip = new Canvas { Width = r.Width, Height = r.Height, Clip = new RectangleGeometry { Rect = new Rect(0, 0, r.Width, r.Height) } };
        Canvas.SetLeft(clip, r.X);
        Canvas.SetTop(clip, r.Y);
        TextBlock Mark(Windows.UI.Color color) => new() { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, FontFamily = Text1Proto.FontFamily, Foreground = new SolidColorBrush(color) };
        if (look.WatermarkTiled)
        {
            // 铺满：灰 26%，旋转 -30°，横 180、竖 96 一格，错行
            for (double y = -40, row = 0; y < r.Height + 40; y += 96, row++)
                for (double x = row % 2 * 90 - 60; x < r.Width + 60; x += 180)
                {
                    var t = Mark(Windows.UI.Color.FromArgb(0x42, 0x80, 0x80, 0x80));
                    t.RenderTransform = new RotateTransform { Angle = -30 };
                    Canvas.SetLeft(t, x);
                    Canvas.SetTop(t, y);
                    clip.Children.Add(t);
                }
        }
        else
        {
            // 右下角，离边 12：白 78% + 1 像素深色投影
            var shadow = Mark(Windows.UI.Color.FromArgb(0x59, 0, 0, 0));
            var mark = Mark(Windows.UI.Color.FromArgb(0xC7, 0xFF, 0xFF, 0xFF));
            mark.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double x = r.Width - 12 - mark.DesiredSize.Width, y = r.Height - 12 - mark.DesiredSize.Height;
            Canvas.SetLeft(shadow, x);
            Canvas.SetTop(shadow, y + 1);
            Canvas.SetLeft(mark, x);
            Canvas.SetTop(mark, y);
            clip.Children.Add(shadow);
            clip.Children.Add(mark);
        }
        BeautyLayer.Children.Add(clip);
    }

    // ---------------- 二维码 ----------------

    DispatcherTimer? qrTimer;
    ScreenRect? qrPending;
    CancellationTokenSource? qrScan;

    /// <summary>选区停稳 300 ms 后在后台扫一次（只扫选区原图）；选区一变就取消。</summary>
    void ScheduleQr()
    {
        var sel = Session.Selection;
        bool want = IsOwner && drag == DragKind.None && !Session.Finishing && !Session.LiveMode && !Session.TextMode && sel != null && Session.App.Screenshot != null && Session.App.Store.Current.Screenshot.DetectQr;
        if (!want) { CancelQr(); return; }
        if (sel == qrPending || sel == Session.QrFor) return;
        CancelQr();
        qrPending = sel;
        if (qrTimer == null)
        {
            qrTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            qrTimer.Tick += (_, _) => { qrTimer.Stop(); _ = ScanQr(); };
        }
        qrTimer.Start();
    }

    void CancelQr()
    {
        qrTimer?.Stop();
        qrScan?.Cancel();
        qrScan = null;
        qrPending = null;
    }

    async Task ScanQr()
    {
        if (qrPending is not { } sel || Session.App.Screenshot is not { } service || CropFrame(sel) is not { } pixels) return;
        var scan = new CancellationTokenSource();
        qrScan = scan;
        try
        {
            var codes = await service.ScanQrAsync(new ScreenshotImage(sel.Width, sel.Height, pixels), scan.Token);
            if (scan.IsCancellationRequested || Session.Selection != sel) return;
            Session.SetQr(sel, codes.Select(c => c with { Bounds = c.Bounds with { X = c.Bounds.X + sel.X, Y = c.Bounds.Y + sel.Y } }).ToList());
        }
        catch (Exception) { }
        finally { if (qrScan == scan) { qrScan = null; qrPending = null; } }
    }

    /// <summary>二维码小片和虚线框：只对当前选区的结果、工具条显示着时出。</summary>
    void UpdateQr(bool barShown, double barLeft, double barTop, double barWidth, double barHeight, bool above, double secondHeight)
    {
        QrFrames.Children.Clear();
        var codes = barShown && Session.QrFor == Session.Selection ? Session.Qr : [];
        if (codes.Count == 0) { QrChip.Visibility = Visibility.Collapsed; return; }
        foreach (var c in codes)
        {
            var r = ToDip(c.Bounds);
            var frame = new Rectangle { Width = r.Width + 6, Height = r.Height + 6, Stroke = (Brush)Application.Current.Resources["PaneAccentBrush"], StrokeThickness = 1.5, StrokeDashArray = [4, 3], RadiusX = 4, RadiusY = 4 };
            Canvas.SetLeft(frame, r.X - 3);
            Canvas.SetTop(frame, r.Y - 3);
            QrFrames.Children.Add(frame);
        }
        var code = codes[0];
        if (!ReferenceEquals(QrChip.Tag, code)) BuildQrChip(code);
        QrChip.Visibility = Visibility.Visible;
        QrChip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double qw = QrChip.DesiredSize.Width, qh = QrChip.DesiredSize.Height;
        double left = barLeft - qw - 8, top = barTop + (barHeight - qh) / 2;
        if (left < 8)
        {
            left = Math.Clamp(barLeft, 8, Math.Max(8, width - qw - 8));
            top = above ? barTop - qh - 8 - secondHeight : barTop + barHeight + 8 + secondHeight;
        }
        Canvas.SetLeft(QrChip, left);
        Canvas.SetTop(QrChip, Math.Clamp(top, 8, Math.Max(8, height - qh - 8)));
    }

    void BuildQrChip(ScreenshotQrCode code)
    {
        QrChip.Tag = code;
        QrItems.Children.Clear();
        var text = code.Text.Trim();
        bool link = Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
        QrItems.Children.Add(new PaneIcon { Glyph = "qr", Width = 15, Height = 15, Foreground = Text1Proto.Foreground, VerticalAlignment = VerticalAlignment.Center });
        var shown = link ? System.Text.RegularExpressions.Regex.Replace(text, "^https?://", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase) : text.ReplaceLineEndings(" ");
        var label = new TextBlock { Text = shown, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = Text1Proto.Foreground, FontFamily = Text1Proto.FontFamily };
        ToolTipService.SetToolTip(label, text);
        QrItems.Children.Add(label);
        if (link) QrItems.Children.Add(QrButton(Strings.Common_Open, () => Session.UseQr(text, true)));
        QrItems.Children.Add(QrButton(Strings.Common_Copy, () => Session.UseQr(text, false)));
    }

    Grid QrButton(string label, Action run)
    {
        var b = new Grid { Height = 28, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(8), Background = HoverProto.Background, VerticalAlignment = VerticalAlignment.Center };
        b.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = Text1Proto.Foreground, FontFamily = Text1Proto.FontFamily });
        b.PointerEntered += (_, _) => b.Background = SelectedProto.Background;
        b.PointerExited += (_, _) => b.Background = HoverProto.Background;
        b.Tapped += (_, e) => { e.Handled = true; run(); };
        Swallow(b);
        return b;
    }
}
