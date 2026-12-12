using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

namespace Pane.Views.Screenshot;

/// <summary>
/// 长截图面板（PANE-29；四向排版 PANE-42 / 任务 185）。宿主（App.ScreenshotCapture.cs）每次 <see cref="ILongShot.Changed"/> 调 <see cref="Apply"/>；按钮只发事件，宿主去做。
/// 同一张面板按 <see cref="LongShotProgress.Direction"/> 切纵向 / 横向两种排版（<see cref="ApplyLayout"/>），不另开窗口。
/// </summary>
public sealed partial class LongShotView : UserControl, IPanelView
{
    /// <summary>纵向预览区内框（DIP）：宿主按它乘缩放比向服务要预览图（StartLongShot 的 previewWidth × previewHeight）。</summary>
    public const double PreviewWidth = 198, PreviewHeight = 278;
    /// <summary>横向预览条内框（DIP）：宿主按它乘缩放比传给服务（StartLongShot 的 stripWidth × stripHeight）。</summary>
    public const double StripWidth = 338, StripHeight = 118;
    /// <summary>面板宽：纵向 220、横向 360。</summary>
    const double VerticalWidth = 220, HorizontalWidth = 360;
    /// <summary>起始端淡出的长度、拼缝刻度的长和宽（DIP）。</summary>
    const double FadeLength = 28, TickLength = 8, TickThickness = 2;

    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler? AutoClicked, CancelClicked, SaveClicked, CopyClicked;
    public UIElement? DragRegion => null;

    ScreenshotImage? shown;
    Storyboard? flash;
    LongShotDirection? layout;
    readonly Windows.UI.Color fill;

    public LongShotView()
    {
        InitializeComponent();
        ToolTipService.SetToolTip(CancelButton, Strings.Screenshot_LongShotCancelHint);
        ToolTipService.SetToolTip(SaveButton, Strings.Common_Save);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CancelButton, Strings.Common_Cancel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SaveButton, Strings.Common_Save);
        fill = FillProto.Background is SolidColorBrush b ? b.Color : Microsoft.UI.Colors.Transparent;
        ApplyLayout(LongShotDirection.Down);
    }

    /// <summary>当前排版是不是横向（宿主据此决定停靠在选区右侧还是下方）。</summary>
    public bool Horizontal => layout is LongShotDirection.Left or LongShotDirection.Right;

    public Size PreferredSize
    {
        get
        {
            double width = Root.Width;
            Root.Measure(new Size(width, double.PositiveInfinity));
            return new Size(width, Math.Ceiling(Root.DesiredSize.Height));
        }
    }

    /// <summary>
    /// 按拼接方向切排版：预览框大小、预览图贴哪一端、闪新和淡出在哪一端、按钮一行还是两行。方向没变不动。
    /// 预览图总贴着最新的一端（Down 底、Up 顶、Right 右、Left 左），闪新在同一端，淡出在对面的起始端。
    /// </summary>
    void ApplyLayout(LongShotDirection direction)
    {
        if (layout == direction) return;
        layout = direction;
        bool horizontal = Horizontal;
        double boxWidth = horizontal ? StripWidth : PreviewWidth, boxHeight = horizontal ? StripHeight : PreviewHeight;

        Root.Width = horizontal ? HorizontalWidth : VerticalWidth;
        PreviewFrame.Height = boxHeight + 2;   // 内框 + 上下各 1 的描边
        PreviewHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, boxWidth, boxHeight) };

        var newest = direction switch
        {
            LongShotDirection.Up => (H: HorizontalAlignment.Stretch, V: VerticalAlignment.Top),
            LongShotDirection.Right => (H: HorizontalAlignment.Right, V: VerticalAlignment.Stretch),
            LongShotDirection.Left => (H: HorizontalAlignment.Left, V: VerticalAlignment.Stretch),
            _ => (H: HorizontalAlignment.Stretch, V: VerticalAlignment.Bottom),
        };
        PreviewImage.HorizontalAlignment = newest.H == HorizontalAlignment.Stretch ? HorizontalAlignment.Left : newest.H;
        PreviewImage.VerticalAlignment = newest.V == VerticalAlignment.Stretch ? VerticalAlignment.Top : newest.V;

        // 闪新：纵向占满宽、高随新写入；横向占满高、宽随新写入
        Flash.HorizontalAlignment = newest.H;
        Flash.VerticalAlignment = newest.V;
        Flash.Width = horizontal ? 0 : double.NaN;
        Flash.Height = horizontal ? double.NaN : 0;

        // 起始端淡出：预览底色 → 透明（预览比预览框长时才出）
        var (from, to) = direction switch
        {
            LongShotDirection.Up => (new Point(0, 1), new Point(0, 0)),
            LongShotDirection.Right => (new Point(0, 0), new Point(1, 0)),
            LongShotDirection.Left => (new Point(1, 0), new Point(0, 0)),
            _ => (new Point(0, 0), new Point(0, 1)),
        };
        var fade = new LinearGradientBrush { StartPoint = from, EndPoint = to };
        fade.GradientStops.Add(new GradientStop { Color = fill, Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, fill.R, fill.G, fill.B), Offset = 1 });
        Fade.Fill = fade;
        Fade.Width = horizontal ? FadeLength : double.NaN;
        Fade.Height = horizontal ? double.NaN : FadeLength;
        Fade.HorizontalAlignment = direction switch
        {
            LongShotDirection.Right => HorizontalAlignment.Left, LongShotDirection.Left => HorizontalAlignment.Right, _ => HorizontalAlignment.Stretch,
        };
        Fade.VerticalAlignment = direction switch
        {
            LongShotDirection.Down => VerticalAlignment.Top, LongShotDirection.Up => VerticalAlignment.Bottom, _ => VerticalAlignment.Stretch,
        };

        // 按钮：纵向两行（自动滚动 / 取消、保存、复制），横向并成一行各占一半
        Grid.SetColumnSpan(AutoButton, horizontal ? 1 : 2);
        Grid.SetRow(Actions, horizontal ? 0 : 1);
        Grid.SetColumn(Actions, horizontal ? 1 : 0);
        Grid.SetColumnSpan(Actions, horizontal ? 1 : 2);
        Actions.Margin = horizontal ? new Thickness(8, 0, 0, 0) : new Thickness(0, 8, 0, 0);

        // 换了排版：旧的位图尺寸不对，等服务按新框给新的
        shown = null;
        PreviewImage.Source = null;
        Seams.Children.Clear();
        flash?.Stop();
        Flash.Opacity = 0;
    }

    /// <summary>按服务的进度刷新。<paramref name="scale"/> 是面板所在屏的缩放比（预览图是物理像素）。</summary>
    public void Apply(LongShotProgress p, bool autoScroll, double scale)
    {
        if (scale <= 0) scale = 1;
        ApplyLayout(p.Direction);
        bool horizontal = Horizontal;
        double boxWidth = horizontal ? StripWidth : PreviewWidth, boxHeight = horizontal ? StripHeight : PreviewHeight;
        SizeText.Text = $"{p.Width} × {p.Height}";

        // 预览：同一个对象说明没变，不重建位图
        if (p.Preview is { } image && !ReferenceEquals(image, shown))
        {
            shown = image;
            var bitmap = new WriteableBitmap(image.Width, image.Height);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(image.Pixels);
            bitmap.Invalidate();
            PreviewImage.Source = bitmap;
            PreviewImage.Width = image.Width / scale;
            PreviewImage.Height = image.Height / scale;
        }
        double shownWidth = shown is { } sw ? sw.Width / scale : 0, shownHeight = shown is { } sh ? sh.Height / scale : 0;
        bool longer = horizontal
            ? (double)p.Width / Math.Max(1, p.Height) * boxHeight > boxWidth
            : (double)p.Height / Math.Max(1, p.Width) * boxWidth > boxHeight;
        Fade.Visibility = longer ? Visibility.Visible : Visibility.Collapsed;

        // 拼缝：主题色刻度。纵向在右边缘（8 × 2），横向在上下边缘（2 × 8）；坐标从预览图的左上角算，预览图贴最新的一端
        Seams.Children.Clear();
        var accent = (Brush)Application.Current.Resources["PaneAccentBrush"];
        double origin = p.Direction switch
        {
            LongShotDirection.Down => boxHeight - shownHeight,
            LongShotDirection.Right => boxWidth - shownWidth,
            _ => 0,
        };
        foreach (int at in p.Seams)
        {
            double pos = origin + at / scale - TickThickness / 2;
            if (horizontal)
            {
                foreach (double top in new[] { 0, boxHeight - TickLength })
                {
                    var tick = new Rectangle { Width = TickThickness, Height = TickLength, RadiusX = 1, RadiusY = 1, Fill = accent };
                    Canvas.SetLeft(tick, pos);
                    Canvas.SetTop(tick, top);
                    Seams.Children.Add(tick);
                }
            }
            else
            {
                var tick = new Rectangle { Width = TickLength, Height = TickThickness, RadiusX = 1, RadiusY = 1, Fill = accent };
                Canvas.SetLeft(tick, boxWidth - TickLength);
                Canvas.SetTop(tick, pos);
                Seams.Children.Add(tick);
            }
        }

        // 新写入的那一截：主题色 18% 闪一下（0.6 秒淡出），在最新的一端
        if (p.Appended > 0) Blink(Math.Min(horizontal ? boxWidth : boxHeight, p.Appended / scale), horizontal);

        // 状态一行
        var (glyph, text, warn) = Status(p.Status);
        StatusIcon.Glyph = glyph;
        StatusText.Text = text;
        var color = warn ? WarnProto.Foreground : NormalProto.Foreground;
        StatusText.Foreground = color;
        StatusIcon.Foreground = warn ? color : p.Status is LongShotStatus.Stitching or LongShotStatus.AutoScrolling or LongShotStatus.Bottom
            ? accent : color;

        // 自动滚动：自动中 = 停止；暂停了 = 继续；到上限、停止采集、没法替它滚 = 不可用
        bool running = autoScroll && p.Status == LongShotStatus.AutoScrolling;
        AutoIcon.Glyph = running ? "pause" : "auto-scroll";
        AutoIcon.Foreground = running ? accent : NormalProto.Foreground;
        AutoText.Text = running ? Strings.Screenshot_LongShotAutoStop : p.Status == LongShotStatus.AutoPaused ? Strings.Screenshot_LongShotAutoResume : Strings.Screenshot_LongShotAuto;
        bool autoOk = p.Status is not (LongShotStatus.Limit or LongShotStatus.SourceLost or LongShotStatus.AutoBlocked);
        AutoButton.IsEnabled = autoOk;
        AutoButton.Opacity = autoOk ? 1 : 0.35;

        // 复制：超过能放进剪贴板的大小时不可用，只能保存
        bool big = (long)p.Width * p.Height > LongShotLimits.MaxComposePixels;
        CopyButton.IsEnabled = !big;
        CopyButton.Opacity = big ? 0.35 : 1;
        ToolTipService.SetToolTip(CopyButton, big ? Strings.Screenshot_LongShotTooBig : Strings.Common_Copy);
    }

    static (string Glyph, string Text, bool Warn) Status(LongShotStatus status) => status switch
    {
        LongShotStatus.Stitching => ("check", Strings.Screenshot_LongShotStitching, false),
        LongShotStatus.AutoScrolling => ("auto-scroll", Strings.Screenshot_LongShotAutoScrolling, false),
        LongShotStatus.AutoPaused => ("pause", Strings.Screenshot_LongShotAutoPaused, false),
        LongShotStatus.Mismatch => ("warn", Strings.Screenshot_LongShotMismatch, true),
        LongShotStatus.TooFast => ("warn", Strings.Screenshot_LongShotTooFast, true),
        LongShotStatus.Bottom => ("check", Strings.Screenshot_LongShotBottom, false),
        LongShotStatus.Limit => ("warn", Strings.Screenshot_LongShotLimit, true),
        LongShotStatus.SourceLost => ("warn", Strings.Screenshot_LongShotSourceLost, true),
        LongShotStatus.AutoBlocked => ("warn", Strings.Screenshot_LongShotAutoBlocked, true),
        _ => ("longshot", Strings.Screenshot_LongShotReady, false),
    };

    void Blink(double length, bool horizontal)
    {
        flash?.Stop();
        if (horizontal) Flash.Width = length; else Flash.Height = length;
        var fade = new DoubleAnimation { From = 0.18, To = 0, Duration = TimeSpan.FromMilliseconds(600), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(fade, Flash);
        Storyboard.SetTargetProperty(fade, "Opacity");
        flash = new Storyboard();
        flash.Children.Add(fade);
        flash.Begin();
    }

    /// <summary>换了一次长截图：清掉上一次的预览，回到纵向排版（Ready 还没锁定方向）。</summary>
    public void Reset()
    {
        shown = null;
        PreviewImage.Source = null;
        Seams.Children.Clear();
        flash?.Stop();
        Flash.Opacity = 0;
        ApplyLayout(LongShotDirection.Down);
    }

    void OnAuto(object sender, RoutedEventArgs e) => AutoClicked?.Invoke(this, EventArgs.Empty);
    void OnCancel(object sender, RoutedEventArgs e) => CancelClicked?.Invoke(this, EventArgs.Empty);
    void OnSave(object sender, RoutedEventArgs e) => SaveClicked?.Invoke(this, EventArgs.Empty);
    void OnCopy(object sender, RoutedEventArgs e) => CopyClicked?.Invoke(this, EventArgs.Empty);

    public void OnShowing(PanelShowContext context) { }
    public void OnShown() { }
    public void OnHidden() { }
    internal void RequestSize() => SizeRequested?.Invoke(this, PreferredSize);
    internal void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
