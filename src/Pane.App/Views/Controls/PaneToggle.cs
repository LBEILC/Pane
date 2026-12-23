// 标签开关（原型 pane-toggle）：一枚小胶囊，开着时描强调色边、底色加深；点一下或按空格切换。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Pane.Views.Controls;

public sealed partial class PaneToggle : UserControl
{
    bool on;

    /// <param name="onProto">开着时的文字样板（字体、字号、颜色）；<paramref name="offProto"/> 只取关着时的文字颜色。</param>
    public PaneToggle(string label, bool on, TextBlock onProto, TextBlock offProto, Brush stroke, Brush hover, Brush selected, Brush accent)
    {
        this.on = on;
        IsTabStop = true;
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontFamily = onProto.FontFamily, FontSize = onProto.FontSize };
        var body = new Border { Height = PaneTokens.ControlXs, Padding = new Thickness(9, 0, 9, 0), CornerRadius = new CornerRadius(PaneTokens.ControlXs / 2), BorderThickness = new Thickness(1), Child = text };
        var shell = new Grid();
        shell.Children.Add(body);
        Content = shell;
        FocusRing.Attach(this, shell, PaneTokens.ControlXs / 2);
        void Paint()
        {
            body.Background = this.on ? selected : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            body.BorderBrush = this.on ? accent : stroke;
            text.Foreground = this.on ? onProto.Foreground : offProto.Foreground;
        }
        void Flip() { this.on = !this.on; Paint(); Changed?.Invoke(this, this.on); }
        Tapped += (_, e) => { Flip(); e.Handled = true; };
        KeyDown += (_, e) => { if (e.Key == VirtualKey.Space) { Flip(); e.Handled = true; } };
        PointerEntered += (_, _) => { if (!this.on) body.Background = hover; };
        PointerExited += (_, _) => Paint();
        Paint();
    }

    public event EventHandler<bool>? Changed;
}
