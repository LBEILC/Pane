// 截图标注（设计负责人，2026-11-27，docs/design.md「截图第一期」，原型 prototype/screenshot.html）。
// 标注是对象：画完还能点中、拖动、改颜色和粗细、Delete 删除。坐标一律是虚拟桌面的物理像素，
// 跟着屏幕走、不跟着选区走（选区挪动、改大小时标注留在原地），合成时按物理像素直接叠，不重采样。
using Windows.Foundation;

namespace Pane.Views.Screenshot;

enum MarkTool { None, Rect, Ellipse, Arrow, Pen, Highlighter, Text, Number, Mosaic }

sealed class ScreenMark
{
    public MarkTool Kind;
    /// <summary>矩形 / 椭圆 / 箭头 / 框选马赛克：起点和终点；文字：左上角（X2、Y2 = 排好版后的右下角）；序号：圆心。</summary>
    public double X1, Y1, X2, Y2;
    /// <summary>画笔、荧光笔、涂抹马赛克的轨迹。</summary>
    public List<Point> Points = [];
    /// <summary>颜色序号（<see cref="MarkStyle.Colors"/>）；马赛克不用。</summary>
    public int Color;
    /// <summary>粗细三档 0～2：线宽、字号、序号大小、马赛克格子。</summary>
    public int Level = 1;
    /// <summary>画的时候那块屏的缩放：三档换成物理像素时乘上它，100% 和 150% 的屏上看着一样粗。</summary>
    public double Scale = 1;
    public string Text = "";
    public int Number;
    /// <summary>马赛克是涂抹（true）还是框选（false）。</summary>
    public bool Brush;

    public ScreenMark Clone()
    {
        var m = (ScreenMark)MemberwiseClone();
        m.Points = [.. Points];
        return m;
    }

    public bool IsMosaic => Kind == MarkTool.Mosaic;

    // ---------- 尺寸（物理像素） ----------
    public double StrokeWidth => MarkStyle.Stroke[Level] * Scale;
    public double HighlighterWidth => (MarkStyle.Stroke[Level] * 3 + 8) * Scale;
    public double FontSize => MarkStyle.Font[Level] * Scale;
    public double NumberSize => MarkStyle.NumberSize[Level] * Scale;
    public int CellSize => Math.Max(2, (int)Math.Round(MarkStyle.Cell[Level] * Scale));
    public double BrushRadius => CellSize * 2;

    public Rect Bounds
    {
        get
        {
            switch (Kind)
            {
                case MarkTool.Pen or MarkTool.Highlighter or MarkTool.Mosaic when Points.Count > 0 && (Kind != MarkTool.Mosaic || Brush):
                {
                    double pad = Kind == MarkTool.Mosaic ? BrushRadius : (Kind == MarkTool.Pen ? StrokeWidth : HighlighterWidth) / 2;
                    double l = Points.Min(p => p.X), t = Points.Min(p => p.Y), r = Points.Max(p => p.X), b = Points.Max(p => p.Y);
                    return new Rect(l - pad, t - pad, r - l + pad * 2, b - t + pad * 2);
                }
                case MarkTool.Number:
                {
                    var s = NumberSize;
                    return new Rect(X1 - s / 2, Y1 - s / 2, s, s);
                }
                case MarkTool.Arrow:
                {
                    var pad = ArrowHead / 2;
                    return new Rect(Math.Min(X1, X2) - pad, Math.Min(Y1, Y2) - pad, Math.Abs(X2 - X1) + pad * 2, Math.Abs(Y2 - Y1) + pad * 2);
                }
                default:
                    return new Rect(Math.Min(X1, X2), Math.Min(Y1, Y2), Math.Abs(X2 - X1), Math.Abs(Y2 - Y1));
            }
        }
    }

    /// <summary>箭头头部的长度（物理像素），同原型 4 + 线宽 × 2.6。</summary>
    public double ArrowHead => 4 * Scale + StrokeWidth * 2.6;

    public void Offset(double dx, double dy)
    {
        X1 += dx; Y1 += dy; X2 += dx; Y2 += dy;
        for (int i = 0; i < Points.Count; i++) Points[i] = new Point(Points[i].X + dx, Points[i].Y + dy);
    }

    /// <summary>
    /// 换到某块屏的局部物理像素（原点 = 那块屏左上角 (originX, originY)）的副本，只给绘制用，原标注不动。
    /// 标注层画布以本屏左上角为 (0, 0)；副屏（原点不是 0，也可能是负数）不换的话标注全画到画布外，看不到也合成不进去（issue 111）。
    /// </summary>
    public ScreenMark ToLocal(double originX, double originY)
    {
        var m = Clone();
        if (originX != 0 || originY != 0) m.Offset(-originX, -originY);
        return m;
    }

    /// <summary>点 (x, y)（物理像素）是否点中这个标注。线条只认线上（框内空白不算），文字、序号、马赛克认整块。</summary>
    public bool Hit(double x, double y)
    {
        double tol = Math.Max(6 * Scale, StrokeWidth / 2 + 3 * Scale);
        switch (Kind)
        {
            case MarkTool.Rect:
            {
                var r = Bounds;
                bool inside = x >= r.Left - tol && x <= r.Right + tol && y >= r.Top - tol && y <= r.Bottom + tol;
                bool core = x > r.Left + tol && x < r.Right - tol && y > r.Top + tol && y < r.Bottom - tol;
                return inside && !core;
            }
            case MarkTool.Ellipse:
            {
                var r = Bounds;
                double rx = Math.Max(1, r.Width / 2), ry = Math.Max(1, r.Height / 2), cx = r.Left + rx, cy = r.Top + ry;
                double d = Math.Sqrt(Math.Pow((x - cx) / rx, 2) + Math.Pow((y - cy) / ry, 2));
                return Math.Abs(d - 1) * Math.Min(rx, ry) <= tol;
            }
            case MarkTool.Arrow:
                return Segment(x, y, X1, Y1, X2, Y2) <= tol + ArrowHead / 3;
            case MarkTool.Pen or MarkTool.Highlighter:
                return Polyline(x, y) <= Math.Max(tol, (Kind == MarkTool.Pen ? StrokeWidth : HighlighterWidth) / 2 + 2 * Scale);
            case MarkTool.Mosaic when Brush:
                return Polyline(x, y) <= BrushRadius;
            default:
                return Bounds.Contains(new Point(x, y));
        }
    }

    double Polyline(double x, double y)
    {
        if (Points.Count == 1) return Math.Sqrt(Math.Pow(x - Points[0].X, 2) + Math.Pow(y - Points[0].Y, 2));
        double best = double.MaxValue;
        for (int i = 1; i < Points.Count; i++) best = Math.Min(best, Segment(x, y, Points[i - 1].X, Points[i - 1].Y, Points[i].X, Points[i].Y));
        return best;
    }

    public static double Segment(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, len = dx * dx + dy * dy;
        double t = len == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len, 0, 1);
        double cx = ax + t * dx - px, cy = ay + t * dy - py;
        return Math.Sqrt(cx * cx + cy * cy);
    }
}

/// <summary>标注的颜色和三档尺寸（原型 COLORS / WIDTHS）。</summary>
static class MarkStyle
{
    /// <summary>红、橙、绿、主题蓝、白、黑。主题蓝在界面里换成当前主题色。</summary>
    public static readonly uint[] Colors = [0xFFE5484D, 0xFFF5A524, 0xFF30A46C, 0xFF5874C9, 0xFFFFFFFF, 0xFF1F2329];
    public const int Accent = 3;
    public static readonly double[] Stroke = [2, 4, 7];
    public static readonly double[] Font = [16, 22, 30];
    public static readonly double[] NumberSize = [20, 26, 34];
    /// <summary>马赛克格子（100% 缩放时的物理像素）。</summary>
    public static readonly double[] Cell = [6, 10, 16];
}
