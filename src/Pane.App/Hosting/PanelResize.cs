// 拖动边缘改面板尺寸的几何（设计负责人，2026-12-10，issue 124 剪贴板左右边缘调宽）。纯逻辑，不碰窗口，测试直接引用。
namespace Pane.Hosting;

internal static class PanelResize
{
    /// <summary>面板四周和工作区边缘至少留的距离（DIP），同 GlassPanel.ClampPosition。</summary>
    public const double Edge = 8;

    /// <summary>
    /// 拖左 / 右边缘改宽度：requested 夹到 [min, 工作区宽 × fraction]（工作区窄到放不下 min 时以工作区为准）。
    /// keepRight：拖左边缘，面板右边不动（锚点跟着左右移）。锚点再夹进工作区（四周留 8）。
    /// anchorX、返回的 AnchorX 都是相对工作区左边的 DIP。
    /// </summary>
    public static (double Width, double AnchorX) Width(double requested, double current, double anchorX, double workWidth, bool keepRight,
        double min = 320, double fraction = 0.9)
    {
        double max = Math.Max(1, workWidth * fraction);
        double w = Math.Round(Math.Clamp(double.IsFinite(requested) ? requested : current, Math.Min(min, max), max));
        double x = keepRight ? anchorX + current - w : anchorX;
        x = Math.Clamp(x, Edge, Math.Max(Edge, workWidth - Edge - w));
        return (w, x);
    }

    /// <summary>
    /// 拖动中的新尺寸：start 是按下时的尺寸，delta 是光标从按下起的位移（DIP，往右 / 往下为正）。
    /// fromStart：拖的是左 / 上边缘，往左 / 往上拖是变大。
    /// </summary>
    public static double Dragged(double start, double delta, bool fromStart) => fromStart ? start - delta : start + delta;
}
