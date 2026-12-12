// 贴图（设计负责人，2026-11-27，docs/design.md「截图第一期」「贴图」；2026-12-02 贴图进阶 PANE-28，「贴图进阶」，原型 prototype/screenshot.html 的 .pin）。
// 无边框置顶小窗，内容就是贴上去的东西（不用玻璃）；系统阴影由宿主给（166）。
// 四种内容：图片（截图、剪贴板图片）、动图（GIF，播放；复制给第一帧、保存存原 GIF）、文字卡片、色卡。
// 拖动移动；滚轮缩放 20%～400%（文字超出时滚轮滚动、Ctrl+滚轮缩放），右下角短暂显示比例；双击或 Esc 关；右键菜单；Ctrl+C 复制、Ctrl+S 保存。
// 当前激活那张描主题色 1px，其余描白色半透明；穿透时换成白色虚线；分组在左上角画一个标签色点；折叠成 64 × 64 缩略图，单击展开。
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views.Clipboard;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views.Screenshot;

/// <summary>贴图里放的是什么。Live = 实时窗口贴图（DWM 缩略图，原生窗口，任务 175）。</summary>
public enum PinKind { Image, Animation, Text, Color, Live }

/// <summary>旋转 / 翻转（只有图片贴图）。</summary>
public enum PinTurn { Left, Right, FlipH, FlipV }

/// <summary>一张贴图（普通贴图或实时贴图）。右键菜单（PinMenuView）和集中管理（App.ScreenshotUi.cs）只认这个。</summary>
internal interface IPinTarget
{
    PinKind Kind { get; }
    double Opacity100 { get; }
    /// <summary>分组：标签色 1～6，null = 不分组。</summary>
    int? Group { get; }
    bool PassThrough { get; }
    bool Folded { get; }
    /// <summary>宿主能不能穿透、隐藏（IPinWindowHost，任务 175 实现前为 false，菜单里不出这几项）。</summary>
    bool CanManage { get; }
    bool MenuOpen { set; }
    void SetOpacity(double value);
    void SetGroup(int? group);
    void SetPassThrough(bool on);
    void SetFolded(bool on);
    /// <summary>集中管理用：隐藏全部 / 隐藏某一组。</summary>
    void SetHidden(bool hidden);
    void Copy();
    void Save();
    void Recognize();
    void Translate();
    /// <summary>原位译文（PANE-47，任务 196）的状态；只有静态图片贴图会不是 None。</summary>
    PinTranslateState TranslateState => PinTranslateState.None;
    /// <summary>有译文时正在看原图。</summary>
    bool ShowingOriginal => false;
    /// <summary>有译文时在「译文」和「原图」之间切换。</summary>
    void ToggleOriginal() { }
    /// <summary>复制译文（文字，按阅读顺序每块一行）。</summary>
    void CopyTranslation() { }
    /// <summary>对照阅读：打开翻译窗口，原文和这次的译文并排。</summary>
    void CompareTranslation() { }
    /// <summary>提取文字（PANE-46，任务 190）：图片、动图贴图打开提取文字窗口，不看 AI 开关。</summary>
    void ExtractText();
    void Turn(PinTurn turn);
    void ResetSize();
    void Close();
}

/// <summary>关掉的一张贴图，用来「恢复关闭的贴图」：内容（图片是转过以后的）、位置、缩放、透明度、分组。只在内存里。</summary>
internal sealed record PinMemo(PinContent Content, ScreenRect Bounds, double Zoom, double Opacity, int? Group);

public sealed partial class ScreenshotPinView : UserControl, IPinTarget
{
    readonly App app;
    readonly ScreenshotWindow host;
    readonly PinContent content;
    internal ScreenshotImage Image { get; private set; }
    readonly Grid root;
    readonly Border frame;
    readonly Rectangle dashed;
    readonly Ellipse groupDot;
    readonly Border zoomTag;
    readonly TextBlock zoomText;
    readonly DispatcherTimer zoomTimer = new() { Interval = TimeSpan.FromMilliseconds(800) };
    readonly Microsoft.UI.Xaml.Controls.Image? picture;
    readonly ScrollViewer? scroller;
    BitmapImage? animation;
    bool active, menuOpen, closing, dragged;
    Point? down;
    (int X, int Y) pressAt, windowAt;
    double zoom = 1;
    /// <summary>不缩放时的大小（物理像素）：图片 = 原图，文字 / 色卡 = 排好版的 DIP × 屏幕缩放。</summary>
    (int W, int H) natural;
    internal double Opacity100 { get; private set; } = 1;
    public int? Group { get; private set; }
    public bool PassThrough { get; private set; }
    public bool Folded { get; private set; }
    bool hidden;
    /// <summary>原位译文（PANE-47）：第一次在这张贴图上翻译时建，旋转后去掉。</summary>
    PinTranslation? translation;
    bool hovering;

    /// <summary>文字卡片最宽、最高（DIP），色卡大小。</summary>
    const double TextMaxWidth = 420, TextMaxHeight = 560, ColorWidth = 180, ColorHeight = 120, ThumbSize = 64;

    internal ScreenshotPinView(App app, ScreenshotWindow host, ScreenshotImage image) : this(app, host, new PinContent(PinContentKind.Image, image)) { }

    internal ScreenshotPinView(App app, ScreenshotWindow host, PinContent content, PinMemo? memo = null)
    {
        this.app = app;
        this.host = host;
        this.content = content;
        Image = content.Image ?? new ScreenshotImage(1, 1, [0, 0, 0, 255]);
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        bool dark = app.Glass.Dark;
        root = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        double scale = DpiScale();

        switch (Kind)
        {
            case PinKind.Image:
                picture = new Microsoft.UI.Xaml.Controls.Image { Source = Bitmap(Image), Stretch = Stretch.Fill };
                root.Children.Add(picture);
                natural = (Image.Width, Image.Height);
                break;
            case PinKind.Animation:
                animation = new BitmapImage { AutoPlay = true };
                picture = new Microsoft.UI.Xaml.Controls.Image { Source = animation, Stretch = Stretch.Fill };
                root.Children.Add(picture);
                natural = (Image.Width, Image.Height);
                _ = LoadAnimation(content.Gif!);
                break;
            case PinKind.Text:
            {
                // 跟主题的实心卡片：14 号字、行高 1.65，内边距 12 / 14；最宽 420、最高 560，超出滚动
                var text = new TextBlock
                {
                    Text = content.Text ?? "", TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 23, FontFamily = (FontFamily)Application.Current.Resources["PaneFontUi"],
                    Foreground = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(0xEB, 0xF2, 0xF2, 0xF5) : Windows.UI.Color.FromArgb(0xEB, 0x14, 0x14, 0x18)),
                    IsTextSelectionEnabled = false, MaxWidth = TextMaxWidth - 28,
                };
                text.Measure(new Size(TextMaxWidth - 28, double.PositiveInfinity));
                double w = Math.Ceiling(Math.Min(TextMaxWidth, text.DesiredSize.Width + 28)), h = Math.Ceiling(Math.Min(TextMaxHeight, text.DesiredSize.Height + 24));
                scroller = new ScrollViewer
                {
                    Content = text, Padding = new Thickness(14, 12, 14, 12), Width = w, Height = h,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Disabled, ZoomMode = ZoomMode.Disabled,
                };
                root.Background = Card(dark);
                root.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = scroller });
                natural = ((int)Math.Round(w * scale), (int)Math.Round(h * scale));
                break;
            }
            case PinKind.Color:
            {
                // 色卡：上面色块，下面 36 高的一条写色值（设置里的格式）和 HEX
                var c = Hex(content.Text);
                var card = new Grid { Width = ColorWidth, Height = ColorHeight, Background = Card(dark) };
                card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
                card.Children.Add(new Border { Background = new SolidColorBrush(c) });
                var strip = new Grid { Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 8 };
                strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                strip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text1 = dark ? Windows.UI.Color.FromArgb(0xEB, 0xF2, 0xF2, 0xF5) : Windows.UI.Color.FromArgb(0xEB, 0x14, 0x14, 0x18);
                var value = new TextBlock { Text = ColorValue, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = (FontFamily)Application.Current.Resources["PaneFontUi"], Foreground = new SolidColorBrush(text1) };
                strip.Children.Add(value);
                var hex = HexText;
                if (hex != ColorValue)
                {
                    var sub = new TextBlock { Text = hex, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, FontFamily = value.FontFamily, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0x6B, text1.R, text1.G, text1.B)) };
                    Grid.SetColumn(sub, 1);
                    strip.Children.Add(sub);
                }
                Grid.SetRow(strip, 1);
                card.Children.Add(strip);
                root.Background = Card(dark);
                root.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = card });
                natural = ((int)Math.Round(ColorWidth * scale), (int)Math.Round(ColorHeight * scale));
                break;
            }
        }

        zoomText = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 11, LineHeight = 16, FontFamily = (FontFamily)Application.Current.Resources["PaneFontUi"] };
        zoomTag = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6), Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 0, 0, 0)), Child = zoomText, Opacity = 0, IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) },
        };
        frame = new Border { BorderThickness = new Thickness(1), IsHitTestVisible = false };
        dashed = new Rectangle { Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(0xBF, 0xFF, 0xFF, 0xFF)), StrokeThickness = 1, StrokeDashArray = [4, 3], IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        // 分组色点：左上角 8 × 8，白色 1.5 描边（压在图片上也看得清）
        groupDot = new Ellipse
        {
            Width = 11, Height = 11, Margin = new Thickness(5), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Stroke = new SolidColorBrush(Microsoft.UI.Colors.White), StrokeThickness = 1.5, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        root.Children.Add(frame);
        root.Children.Add(dashed);
        root.Children.Add(groupDot);
        root.Children.Add(zoomTag);
        Content = root;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        UpdateFrame();

        zoomTimer.Tick += (_, _) => { zoomTimer.Stop(); zoomTag.Opacity = 0; };
        host.ActiveChanged += OnActive;
        // 文字卡片的滚动区会把按下标成已处理，所以三个都用 handledEventsToo
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnReleased), true);
        PointerCaptureLost += (_, _) => { down = null; dragged = false; };
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        DoubleTapped += (_, e) => { e.Handled = true; Close(); };
        RightTapped += (_, e) => { e.Handled = true; ShowMenu(); };
        KeyDown += OnKey;
        KeyUp += (_, e) => { if (e.Key == VirtualKey.Space) translation?.Peek(false); };
        PointerEntered += (_, _) => { hovering = true; UpdateTranslationChrome(); };
        PointerExited += (_, _) => { hovering = false; UpdateTranslationChrome(); };
        Unloaded += (_, _) =>
        {
            translation?.Cancel();
            host.ActiveChanged -= OnActive;
            zoomTimer.Stop();
            if (animation != null) { animation.Stop(); picture!.Source = null; animation = null; }
            app.PinGone(this);
        };

        if (memo != null) { zoom = memo.Zoom; Opacity100 = memo.Opacity; Group = memo.Group; }
        // 文字、色卡：宿主先按估计大小建窗，这里按真实大小改；缩放、透明度、分组照恢复的值
        if (Kind is PinKind.Text or PinKind.Color || memo != null) ApplySize();
        if (Opacity100 < 1) host.SetOpacity(Opacity100);
        UpdateGroup();
        app.RegisterPin(this);
    }

    public PinKind Kind => content switch
    {
        { Kind: PinContentKind.Text } => PinKind.Text,
        { Kind: PinContentKind.Color } => PinKind.Color,
        { Gif: { Length: > 0 } } => PinKind.Animation,
        _ => PinKind.Image,
    };

    double IPinTarget.Opacity100 => Opacity100;
    public bool CanManage => (object)host is IPinWindowHost;

    static Brush Card(bool dark) => new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 0x23, 0x24, 0x28) : Microsoft.UI.Colors.White);

    static WriteableBitmap Bitmap(ScreenshotImage image)
    {
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(image.Pixels);
        bitmap.Invalidate();
        return bitmap;
    }

    async Task LoadAnimation(byte[] gif)
    {
        try
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(gif.AsBuffer());
            stream.Seek(0);
            if (animation != null) await animation.SetSourceAsync(stream);
        }
        catch (Exception)
        {
            // 动图解不开：退回第一帧
            if (picture != null) picture.Source = Bitmap(Image);
        }
    }

    double DpiScale()
    {
        uint dpi = GetDpiForWindow(host.Handle);
        return dpi > 0 ? dpi / 96.0 : 1;
    }

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint window);

    static Windows.UI.Color Hex(string? text)
    {
        if (text is { Length: 7 } t && t[0] == '#' && uint.TryParse(t.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var v))
            return Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        return Microsoft.UI.Colors.Gray;
    }

    string HexText => Kind == PinKind.Color ? (content.Text ?? "#808080").ToUpperInvariant() : "";

    /// <summary>色卡上写的色值：按设置的颜色格式（工程实现 FormatColor 前只有 HEX）。</summary>
    string ColorValue
    {
        get
        {
            var c = Hex(content.Text);
            var s = app.Store.Current.Screenshot;
            return app.Screenshot?.FormatColor(c.R, c.G, c.B, s.ColorFormat, s.ColorTemplate) ?? HexText;
        }
    }

    void OnActive(bool on)
    {
        active = on;
        if (on) Focus(FocusState.Programmatic);
        UpdateFrame();
        UpdateTranslationChrome();
    }

    /// <summary>右键菜单开着时这张仍算选中（菜单抢走了激活）。</summary>
    public bool MenuOpen { get => menuOpen; set { menuOpen = value; UpdateFrame(); UpdateTranslationChrome(); } }

    void UpdateFrame()
    {
        frame.BorderBrush = active || menuOpen
            ? (Brush)Application.Current.Resources["PaneAccentBrush"]
            : new SolidColorBrush(Windows.UI.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
        frame.Visibility = PassThrough ? Visibility.Collapsed : Visibility.Visible;
        dashed.Visibility = PassThrough ? Visibility.Visible : Visibility.Collapsed;
    }

    void UpdateGroup()
    {
        var brush = TagColors.Dot(Group);
        groupDot.Fill = brush;
        groupDot.Visibility = brush is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // 拖动（2026-12-02 改，Issue #103 真机问题）：不再走系统的模态移动循环（WM_NCLBUTTONDOWN，XAML 内容岛的指针状态清不掉，
    // 按住时不动、松手后反而跟着走、再点一下才停）。改成和面板拖动（PanelPosition）一样的指针拖动：
    // 按下记住鼠标的屏幕物理坐标和窗口左上角，挪过 3 DIP 才捕获指针开始拖（单击、双击照常），之后窗口左上角 = 按下时 + 鼠标位移；
    // 松手、丢失捕获立即停。用屏幕坐标算，跨屏换 DPI 时不受内容岛坐标变化影响。
    void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        if (!p.Properties.IsLeftButtonPressed || PassThrough) return;
        Focus(FocusState.Programmatic);
        down = p.Position;
        dragged = false;
        Native.GetCursorPos(out var cursor);
        pressAt = (cursor.X, cursor.Y);
        windowAt = Native.GetWindowRect(host.Handle, out var r) ? (r.Left, r.Top) : (0, 0);
    }

    void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (down is null && !dragged) return;
        var p = e.GetCurrentPoint(this);
        if (!p.Properties.IsLeftButtonPressed) { EndDrag(e.Pointer); return; }
        Native.GetCursorPos(out var cursor);
        int dx = cursor.X - pressAt.X, dy = cursor.Y - pressAt.Y;
        if (!dragged)
        {
            double slop = 3 * DpiScale();
            if (Math.Abs(dx) < slop && Math.Abs(dy) < slop) return;
            if (!CapturePointer(e.Pointer)) { down = null; return; }
            dragged = true;
        }
        e.Handled = true;
        MoveWindow(windowAt.X + dx, windowAt.Y + dy);
    }

    // 缩略图：单击（没拖动）展开
    void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        bool click = down != null && !dragged;
        if (dragged) { OnMoved(sender, e); e.Handled = true; }
        EndDrag(e.Pointer);
        if (click && Folded) SetFolded(false);
    }

    void EndDrag(Pointer? pointer)
    {
        bool was = dragged;
        down = null;
        dragged = false;
        if (was && pointer != null) ReleasePointerCapture(pointer);
    }

    /// <summary>把贴图窗口左上角挪到屏幕物理坐标 (x, y)，走宿主 <see cref="IPinWindowHost.MoveTo"/>（任务 175）。</summary>
    void MoveWindow(int x, int y)
    {
        if ((object)host is IPinWindowHost h) h.MoveTo(x, y);
    }

    void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (Folded) return;
        bool ctrl = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0;
        // 文字超出卡片时滚轮滚动内容（ScrollViewer 自己处理），Ctrl+滚轮缩放
        if (scroller is { ScrollableHeight: > 0 } && !ctrl) return;
        e.Handled = true;
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0) return;
        Zoom(Math.Round(zoom * (delta > 0 ? 1.1 : 1 / 1.1), 2));
    }

    internal void Zoom(double value)
    {
        zoom = Math.Clamp(value, 0.2, 4);
        ApplySize();
        zoomText.Text = $"{Math.Round(zoom * 100)}%";
        zoomTag.Opacity = 1;
        zoomTimer.Stop();
        zoomTimer.Start();
    }

    void ApplySize()
    {
        if (Folded)
        {
            int t = (int)Math.Round(ThumbSize * DpiScale());
            host.Resize(t, t);
            return;
        }
        host.Resize(Math.Max(1, (int)Math.Round(natural.W * zoom)), Math.Max(1, (int)Math.Round(natural.H * zoom)));
    }

    public void ResetSize() => Zoom(1);

    public void SetOpacity(double value)
    {
        Opacity100 = value;
        host.SetOpacity(value);
    }

    public void SetGroup(int? group)
    {
        Group = group is >= 1 and <= 6 ? group : null;
        UpdateGroup();
        app.PinsChanged(this);
    }

    public void SetPassThrough(bool on)
    {
        if ((object)host is not IPinWindowHost h || PassThrough == on) return;
        PassThrough = on;
        down = null;
        h.SetClickThrough(on);
        UpdateFrame();
        UpdateTranslationChrome();
        app.PinsChanged(this);
    }

    public void SetFolded(bool on)
    {
        if (Folded == on) return;
        Folded = on;
        // 缩略图：内容等比铺满裁切，动图停在当前帧，比例标签不出
        if (picture != null) picture.Stretch = on ? Stretch.UniformToFill : Stretch.Fill;
        if (animation != null) { if (on) animation.Stop(); else animation.Play(); }
        ApplySize();
        UpdateTranslationChrome();
    }

    public void SetHidden(bool value)
    {
        if (hidden == value || (object)host is not IPinWindowHost h) return;
        hidden = value;
        if (animation != null) { if (value) animation.Stop(); else if (!Folded) animation.Play(); }
        h.SetVisible(!value);
    }

    /// <summary>旋转 / 翻转：直接换像素（复制、保存、识别都是转过以后的样子），窗口宽高跟着换，左上角不动。</summary>
    public void Turn(PinTurn turn)
    {
        if (Kind != PinKind.Image) return;
        // 转过以后坐标全变了：去掉译文，需要时重新翻译
        RemoveTranslation();
        Image = Turned(Image, turn);
        natural = (Image.Width, Image.Height);
        picture!.Source = Bitmap(Image);
        ApplySize();
    }

    internal void RemoveTranslation()
    {
        if (translation is null) return;
        translation.Remove();
        translation.CopyRequested -= CopyTranslation;
        root.Children.Remove(translation.Layer);
        root.Children.Remove(translation.Chrome);
        translation = null;
    }

    static ScreenshotImage Turned(ScreenshotImage s, PinTurn turn)
    {
        int w = s.Width, h = s.Height;
        bool swap = turn is PinTurn.Left or PinTurn.Right;
        int nw = swap ? h : w, nh = swap ? w : h;
        var src = MemoryMarshal.Cast<byte, uint>(s.Pixels);
        var bytes = new byte[s.Pixels.Length];
        var dst = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var (nx, ny) = turn switch
                {
                    PinTurn.Right => (h - 1 - y, x),
                    PinTurn.Left => (y, w - 1 - x),
                    PinTurn.FlipH => (w - 1 - x, y),
                    _ => (x, h - 1 - y),
                };
                dst[ny * nw + nx] = src[y * w + x];
            }
        return new ScreenshotImage(nw, nh, bytes, s.Alpha);
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        switch (e.Key)
        {
            case VirtualKey.Escape: Close(); break;
            case VirtualKey.Space when translation is { State: PinTranslateState.Shown }: translation.Peek(true); break;
            case VirtualKey.C when ctrl: Copy(); break;
            case VirtualKey.S when ctrl: Save(); break;
            default: return;
        }
        e.Handled = true;
    }

    void ShowMenu()
    {
        Native.GetCursorPos(out var p);
        app.ShowPinMenu(this, p.X, p.Y);
    }

    public void Copy()
    {
        switch (Kind)
        {
            case PinKind.Text: app.CopyPinText(content.Text ?? "", Pane.Localization.Strings.Screenshot_TextCopied); break;
            case PinKind.Color: app.CopyScreenshotColor(ColorValue); break;
            case PinKind.Image when translation is { ShowingTranslation: true } t: _ = CopyComposed(t); break;   // 显示译文时复制带译文的图
            default: app.CopyPin(Image); break;   // 动图复制第一帧
        }
    }

    async Task CopyComposed(PinTranslation t) => app.CopyPin(await t.ComposeAsync(Image));
    async Task SaveComposed(PinTranslation t) => app.SavePin(await t.ComposeAsync(Image));

    public void Save()
    {
        if (Kind == PinKind.Animation) app.SavePinAnimation(content.Gif!);
        else if (Kind == PinKind.Image && translation is { ShowingTranslation: true } t) _ = SaveComposed(t);
        else if (Kind == PinKind.Image) app.SavePin(Image);
    }

    public void Recognize() { if (Kind is PinKind.Image or PinKind.Animation) _ = app.RecognizeScreenshot(Image); }

    /// <summary>
    /// 翻译（PANE-47 起）：静态图片且原位译文可用（设置 → 截图「截图翻译」选原位译文、服务就绪）时在这张贴图上原位显示译文；
    /// 已有译文时切换译文 / 原图，失败后再点就是重试。动图和关掉原位译文时照旧识别文字后打开翻译窗口。
    /// </summary>
    public void Translate()
    {
        if (Kind == PinKind.Image && app.InPlaceTranslation)
        {
            switch (translation?.State)
            {
                case PinTranslateState.Shown: ToggleOriginal(); return;
                case PinTranslateState.Recognizing or PinTranslateState.Translating: return;
            }
            TranslateInPlace();
            return;
        }
        if (Kind is PinKind.Image or PinKind.Animation) _ = app.TranslateScreenshot(Image);
    }

    /// <summary>开始原位翻译：第一次建译文层（覆盖层放在图片上面，胶囊放在最上面），之后复用。</summary>
    internal void TranslateInPlace()
    {
        if (Kind != PinKind.Image) return;
        if (translation == null)
        {
            translation = new PinTranslation(app, Image, DpiScale());
            translation.CopyRequested += CopyTranslation;
            root.Children.Insert(picture is null ? 0 : root.Children.IndexOf(picture) + 1, translation.Layer);
            root.Children.Add(translation.Chrome);
        }
        translation.Start();
        UpdateTranslationChrome();
    }

    void UpdateTranslationChrome()
    {
        if (translation is not { } t) return;
        bool show = !Folded && !PassThrough;
        t.Layer.Visibility = Folded ? Visibility.Collapsed : Visibility.Visible;
        t.Chrome.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        t.SetExpanded(hovering || active || menuOpen);
    }

    /// <summary>设计预览：当作鼠标悬停（胶囊展开）。</summary>
    internal void DesignHover() { hovering = true; UpdateTranslationChrome(); }

    public PinTranslateState TranslateState => translation?.State ?? PinTranslateState.None;
    public bool ShowingOriginal => translation?.ShowingOriginal ?? false;
    public void ToggleOriginal() => translation?.SetOriginal(!translation.ShowingOriginal);
    public void CopyTranslation() { if (translation is { State: PinTranslateState.Shown } t) app.CopyPinText(t.TranslatedText, Pane.Localization.Strings.Pin_TranslationCopied); }
    public void CompareTranslation() => translation?.Compare();
    public void ExtractText() { if (Kind is PinKind.Image or PinKind.Animation) app.ExtractScreenshotText(Image); }

    /// <summary>关闭：先记下来（10 分钟内能恢复），在这一轮输入事件处理完后再关（双击、Esc 都在贴图自己的内容岛里派发）。</summary>
    public void Close()
    {
        if (closing) return;
        closing = true;
        app.PinClosing(this, Memo());
        DispatcherQueue.TryEnqueue(host.Close);
    }

    PinMemo Memo()
    {
        var at = Native.GetWindowRect(host.Handle, out var r) ? new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : new ScreenRect(0, 0, natural.W, natural.H);
        var saved = content with { Image = content.Kind == PinContentKind.Image ? Image : content.Image };
        return new PinMemo(saved, at, zoom, Opacity100, Group);
    }
}
