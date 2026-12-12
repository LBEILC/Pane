// 选中高亮平滑滑动（原型 makeHl / moveHl）：圆角矩形 + 1px 描边，画在列表下面的一层（Composition），
// 位置和尺寸用 --dur-normal + --ease-glide 过渡；第一次出现直接定位，不从别处滑过来。
// 淡入淡出（2026-12-11，应用库拖动放下后高亮突然出现，原型 Pane.highlight 的 fade）：默认仍是直接出现、直接消失，
// 只有调用方要求时才淡（MoveTo fade、Hide fade，--dur-fast --ease-smooth，同格子名字的淡入淡出），其他面板行为不变。
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Pane.Hosting;
using Windows.Foundation;

namespace Pane.Views.Controls;

public sealed class SlidingHighlight
{
    readonly FrameworkElement layer;
    readonly Compositor compositor;
    readonly CompositionRoundedRectangleGeometry geometry;
    readonly CompositionSpriteShape shape;
    readonly ShapeVisual visual;
    readonly Func<Size, double> radius;
    readonly bool hover;
    bool visible;
    bool fading;   // 正在淡入（visible 为真）或淡出（visible 为假）；Sync 直接落定时停掉
    int suppressed;
    // 最终位置（滑动中按终点算）和当前颜色：面板内浮层的磨砂（RegionFrost）把高亮画进模糊里时照它画
    Vector2 targetOffset, targetSize;
    float targetRadius;
    Windows.UI.Color fill, stroke;

    /// <param name="layer">放在列表下面、和列表同一坐标系的空元素（通常是 Canvas）。</param>
    /// <param name="radius">按高亮尺寸给圆角；不给就用令牌 PaneRadiusItem。</param>
    /// <param name="hover">悬停层：只用 --fill-hover 淡填充、不描边，叠在选中层下面跟着鼠标走（文件窗口左侧分类）。</param>
    public SlidingHighlight(FrameworkElement layer, Func<Size, double>? radius = null, bool hover = false)
    {
        this.layer = layer;
        this.hover = hover;
        this.radius = radius ?? (_ => ((CornerRadius)Application.Current.Resources["PaneRadiusItem"]).TopLeft);
        compositor = ElementCompositionPreview.GetElementVisual(layer).Compositor;
        geometry = compositor.CreateRoundedRectangleGeometry();
        shape = compositor.CreateSpriteShape(geometry);
        shape.StrokeThickness = 1;
        visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2(4096, 8192);
        visual.Shapes.Add(shape);
        visual.Opacity = 0;
        ElementCompositionPreview.SetElementChildVisual(layer, visual);
        layer.ActualThemeChanged += OnThemeChanged;
        layer.Loaded += OnLoaded;
        ApplyColors();
    }

    void OnThemeChanged(FrameworkElement sender, object args) => ApplyColors();
    void OnLoaded(object sender, RoutedEventArgs e) => ApplyColors();

    /// <summary>元素要永久丢弃时调用（设置窗口关闭、分段选择被重建）：摘掉附着的 Composition 视觉并释放。</summary>
    bool disposed;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        layer.ActualThemeChanged -= OnThemeChanged;
        layer.Loaded -= OnLoaded;
        ElementCompositionPreview.SetElementChildVisual(layer, null);
        visual.Shapes.Clear();
        shape.FillBrush?.Dispose(); shape.StrokeBrush?.Dispose();
        shape.Dispose(); geometry.Dispose(); visual.Dispose();
    }

    /// <param name="fade">当前看不见时：直接放到目标上，透明度从 0 淡入（--dur-fast --ease-smooth），不从别处滑过来。看得见时同普通移动。</param>
    public void MoveTo(FrameworkElement target, bool animate = true, bool fade = false)
    {
        if (disposed) return;
        var p = target.TransformToVisual(layer).TransformPoint(new Point(0, 0));
        var size = new Size(target.ActualWidth, target.ActualHeight);
        var offset = new Vector2((float)p.X, (float)p.Y);
        var extent = new Vector2((float)size.Width, (float)size.Height);
        geometry.CornerRadius = new Vector2((float)Math.Min(radius(size), Math.Min(size.Width, size.Height) / 2));
        targetOffset = offset;
        targetSize = extent;
        targetRadius = geometry.CornerRadius.X;
        if (!visible || !animate)
        {
            geometry.Offset = offset;
            geometry.Size = extent;
            if (!visible && fade && suppressed == 0) { visible = true; FadeTo(1); return; }
            // 已经在淡入：原地换位置，淡入接着播（不一下子跳到不透明）
            if (visible && fading) return;
            visible = true;
            Sync();
            return;
        }
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 1.05f), new Vector2(0.35f, 1f));
        var duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurNormal"));
        var move = compositor.CreateVector2KeyFrameAnimation();
        move.InsertKeyFrame(1, offset, ease);
        move.Duration = duration;
        var grow = compositor.CreateVector2KeyFrameAnimation();
        grow.InsertKeyFrame(1, extent, ease);
        grow.Duration = duration;
        geometry.StartAnimation("Offset", move);
        geometry.StartAnimation("Size", grow);
    }

    /// <param name="fade">淡出（--dur-fast --ease-smooth），不一下子消失。已经藏着（或正在淡出）时什么都不做。</param>
    public void Hide(bool fade = false)
    {
        if (disposed || !visible) return;
        visible = false;
        if (fade && suppressed == 0) FadeTo(0);
        else Sync();
    }

    void Sync()
    {
        if (fading) { visual.StopAnimation("Opacity"); fading = false; }
        visual.Opacity = visible && suppressed == 0 ? 1 : 0;
    }

    void FadeTo(float to)
    {
        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(1, to, PaneSwitch.Ease(compositor, "PaneEaseSmooth"));
        fadeAnim.Duration = TimeSpan.FromMilliseconds(GlassParameters.Token("PaneDurFast"));
        visual.StartAnimation("Opacity", fadeAnim);
        fadeAnim.Dispose();
        fading = true;
    }

    /// <summary>
    /// 磨砂要用的样子：最终位置（换算到 host 坐标）、圆角、填充和描边颜色（描边 1 像素，压在边上）。看不见时为空。
    /// 面板内浮层的磨砂把它画进快照拼图、格子的下面，再藏起真的高亮（Suppress），浮层收起时放回来。
    /// </summary>
    internal (Rect Bounds, double Radius, Windows.UI.Color Fill, Windows.UI.Color Stroke)? Backdrop(UIElement host)
    {
        if (disposed || !visible || targetSize.X <= 0 || targetSize.Y <= 0) return null;
        var p = layer.TransformToVisual(host).TransformPoint(new Point(targetOffset.X, targetOffset.Y));
        return (new Rect(p.X, p.Y, targetSize.X, targetSize.Y), targetRadius, fill, stroke);
    }

    /// <summary>磨砂替它画着的时候藏起真的高亮（按次数：新磨砂先挂上、旧的再拆，中间不露一帧；不改它的位置和显隐状态，放回来照常）。</summary>
    internal void Suppress(bool on)
    {
        suppressed = Math.Max(0, suppressed + (on ? 1 : -1));
        if (!disposed) Sync();
    }

    void ApplyColors()
    {
        var theme = (ResourceDictionary)GlassParameters.Tokens.ThemeDictionaries[layer.ActualTheme == ElementTheme.Dark ? "Dark" : "Light"];
        fill = (Windows.UI.Color)theme[hover ? "PaneFillHoverColor" : "PaneFillSelectedColor"];
        stroke = hover ? Microsoft.UI.Colors.Transparent : (Windows.UI.Color)theme["PaneStrokeColor"];
        shape.FillBrush = compositor.CreateColorBrush(fill);
        shape.StrokeBrush = compositor.CreateColorBrush(stroke);
    }
}

/// <summary>悬停层用：PointerExited 会从子元素冒泡上来，只在鼠标真的离开了整个列表时才收起悬停块。</summary>
public static class PaneHover
{
    public static bool Inside(FrameworkElement list, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(list).Position;
        return p.X >= 0 && p.Y >= 0 && p.X < list.ActualWidth && p.Y < list.ActualHeight;
    }
}
