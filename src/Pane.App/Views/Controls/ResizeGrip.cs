// 拖动边缘调整尺寸（设计负责人，2026-11-23，原型 ui/clipboard.css .clip-grip）：
// - 上下边缘（默认）改高度：8 高的拖动区，光标上下箭头；靠近或拖动时浮出一条居中细线（36 × 3，次要文字色 70%）。
// - 左右边缘（Horizontal，2026-12-10，issue 124）改宽度：8 宽的拖动区，光标左右箭头，居中竖线 3 × 36。
// 面板自己处理拖动，不走系统缩放、不激活面板。
// Dragged 报累计位移（屏幕物理像素，往下 / 往右为正；按 DPI 换算由使用方做），Completed 在松手时，Reset 在双击时。
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Pane.Views.Controls;

public sealed partial class ResizeGrip : Grid
{
    readonly Border line;
    bool dragging, hovering, horizontal, fromTop, fromLeft;

    public ResizeGrip()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);   // 透明也要命中
        line = new Border { CornerRadius = new CornerRadius(1.5), Opacity = 0, IsHitTestVisible = false };
        line.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) };
        line.SetValue(Border.BackgroundProperty, Application.Current.Resources.TryGetValue("PaneText3Brush", out var b) ? b : null);
        Children.Add(line);
        Shape();
        PointerEntered += (_, _) => { hovering = true; Sync(); };
        PointerExited += (_, _) => { hovering = false; Sync(); };
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += (_, e) => End(e);
        PointerCaptureLost += (_, e) => End(e);
        DoubleTapped += (_, e) => { e.Handled = true; Reset?.Invoke(this, EventArgs.Empty); };
    }

    /// <summary>上边缘：往上拖是变高，面板下边不动。</summary>
    public bool FromTop { get => fromTop; set { fromTop = value; Shape(); } }
    /// <summary>左右边缘改宽度（issue 124）；false = 上下边缘改高度。</summary>
    public bool Horizontal { get => horizontal; set { horizontal = value; Shape(); } }
    /// <summary>左边缘（Horizontal 时）：往左拖是变宽，面板右边不动。</summary>
    public bool FromLeft { get => fromLeft; set { fromLeft = value; Shape(); } }
    /// <summary>拖的是起始边（上 / 左），往起始方向拖是变大。</summary>
    public bool FromStart => horizontal ? fromLeft : fromTop;

    public event EventHandler<double>? Dragged;
    public event EventHandler? Started;
    public event EventHandler? Completed;
    public event EventHandler? Reset;

    // 拖动区和细线跟着方向走：细线贴着面板边缘、离边 3
    void Shape()
    {
        if (horizontal)
        {
            Width = 8; Height = double.NaN;
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            line.Width = 3; line.Height = 36;
            line.HorizontalAlignment = fromLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            line.VerticalAlignment = VerticalAlignment.Center;
            line.Margin = new Thickness(3, 0, 3, 0);
        }
        else
        {
            Height = 8; Width = double.NaN;
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
            line.Width = 36; line.Height = 3;
            line.HorizontalAlignment = HorizontalAlignment.Center;
            line.VerticalAlignment = fromTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            line.Margin = new Thickness(0, 3, 0, 3);
        }
    }

    void Sync() => line.Opacity = hovering || dragging ? 0.7 : 0;

    void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(null);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (!CapturePointer(e.Pointer)) return;
        dragging = true;
        screenStart = Screen();
        Sync();
        Started?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!dragging) return;
        // 窗口跟着变大 / 挪动时，窗口内坐标也跟着动；用屏幕上的光标位置算位移才稳
        Dragged?.Invoke(this, Screen() - screenStart);
        e.Handled = true;
    }

    double screenStart;
    double Screen() { global::Native.GetCursorPos(out var p); return horizontal ? p.X : p.Y; }

    void End(PointerRoutedEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        ReleasePointerCaptures();
        Sync();
        Completed?.Invoke(this, EventArgs.Empty);
    }
}
