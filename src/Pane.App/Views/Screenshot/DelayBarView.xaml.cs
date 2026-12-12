using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pane.Hosting;
using Pane.Localization;
using Windows.Foundation;

namespace Pane.Views.Screenshot;

/// <summary>
/// 延时截图的倒计时条（任务 194）。宿主每次 <see cref="Pane.Contracts.IScreenshotService.Countdown"/> 调 <see cref="Apply"/>；「取消」只发事件，宿主去做。
/// </summary>
public sealed partial class DelayBarView : UserControl, IPanelView
{
    public const double BarHeight = 44;

    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;
    public event EventHandler? CancelClicked;
    public UIElement? DragRegion => null;

    public DelayBarView()
    {
        InitializeComponent();
        var tip = Strings.Screenshot_DelayCancelHint;
        ToolTipService.SetToolTip(CancelButton, tip);
    }

    public Size PreferredSize
    {
        get
        {
            Root.Measure(new Size(double.PositiveInfinity, BarHeight));
            return new Size(Math.Ceiling(Root.DesiredSize.Width), BarHeight);
        }
    }

    /// <summary>还剩几秒（&gt; 0）。宽度变了（10 → 9）会发 <see cref="SizeRequested"/>，宿主据此重新居中。</summary>
    public void Apply(int remaining)
    {
        var before = PreferredSize.Width;
        CountText.Text = remaining.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Math.Abs(PreferredSize.Width - before) > 0.5) SizeRequested?.Invoke(this, PreferredSize);
    }

    void OnCancel(object sender, RoutedEventArgs e) => CancelClicked?.Invoke(this, EventArgs.Empty);

    public void OnShowing(PanelShowContext context) { }
    public void OnShown() { }
    public void OnHidden() { }
    internal void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
