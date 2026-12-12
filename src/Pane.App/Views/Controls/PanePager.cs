// 页码点（设计负责人，2026-12-10，Issue #127；原型 ui/pager.js <pane-pager>）：分页内容（超级面板常用应用多于一页时）下面的一排小圆点。
// 每页一个 6 的圆点（text-3、半透明），当前页的点（text-1）滑过去（--dur-normal + --ease-glide，同选中高亮）；
// 每个点占 14 × 16 的点击区，点一下翻到那一页（Picked）。只有 1 页时不显示。不用主题色（只是位置指示）。
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Pane.Hosting;

namespace Pane.Views.Controls;

public sealed partial class PanePager : Grid
{
    const double Cell = 14, Dot = 6;
    readonly StackPanel dots = new() { Orientation = Orientation.Horizontal };
    readonly Ellipse current;
    readonly Brush dotBrush;
    readonly Func<int, string>? label;

    /// <summary>点了某一页的点（不是当前页时才触发），参数是页号（从 0 起）。</summary>
    public event Action<int>? Picked;
    public int Count { get; private set; }
    public int Index { get; private set; }

    /// <param name="dot">其余页的点（text-3，画出来再半透明）。</param>
    /// <param name="active">当前页的点（text-1）。</param>
    /// <param name="label">每个点的提示文字（「第 N 页」），参数从 1 起。</param>
    public PanePager(Brush dot, Brush active, Func<int, string>? label = null)
    {
        dotBrush = dot;
        this.label = label;
        Height = 16;
        HorizontalAlignment = HorizontalAlignment.Center;
        Children.Add(dots);
        current = new Ellipse { Width = Dot, Height = Dot, Fill = active, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness((Cell - Dot) / 2, 0, 0, 0) };
        Children.Add(current);
        ElementCompositionPreview.SetIsTranslationEnabled(current, true);
    }

    /// <summary>设页数和当前页；animate 时当前页的点滑过去，页数变了时直接摆好。</summary>
    public void Set(int count, int index, bool animate = true)
    {
        index = Math.Clamp(index, 0, Math.Max(0, count - 1));
        if (count != Count)
        {
            Count = count;
            animate = false;
            dots.Children.Clear();
            for (int i = 0; i < count; i++)
            {
                int page = i;
                var cell = new Grid { Width = Cell, Height = 16, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
                var mark = new Ellipse { Width = Dot, Height = Dot, Fill = dotBrush, Opacity = 0.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                cell.Children.Add(mark);
                cell.PointerEntered += (_, _) => mark.Opacity = 0.9;
                cell.PointerExited += (_, _) => mark.Opacity = 0.5;
                cell.Tapped += (_, e) => { e.Handled = true; if (page != Index) Picked?.Invoke(page); };
                if (label != null) ToolTipService.SetToolTip(cell, label(i + 1));
                dots.Children.Add(cell);
            }
        }
        Visibility = count < 2 ? Visibility.Collapsed : Visibility.Visible;
        Index = index;
        var visual = ElementCompositionPreview.GetElementVisual(current);
        var to = new Vector3((float)(index * Cell), 0, 0);
        if (!animate)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", to);
            return;
        }
        var c = visual.Compositor;
        var move = c.CreateVector3KeyFrameAnimation();
        move.InsertKeyFrame(1, to, PaneSwitch.Ease(c, "PaneEaseGlide"));
        move.Duration = TimeSpan.FromMilliseconds(Math.Max(1, GlassParameters.Token("PaneDurNormal") * ((App)Application.Current).Glass.Current.MotionSpeed));
        visual.StartAnimation("Translation", move);
    }
}
