// 截图层上的延时截图（设计负责人，2026-12-09，任务 194，docs/design.md「截图二期 → 延时截图」，原型 prototype/screenshot.html）：
// - 截图工具条「美化」后面那组的第一个「延时截图」（timer 图标），有标注、恢复的上次截图时变灰；
// - 延时模式：工具条换成延时条（同位置同样式）：3 秒 | 5 秒 | 10 秒 分段 | 退出 | 开始倒计时（主按钮，Enter）；
// - 延时模式的底部提示换一套。
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;

namespace Pane.Views.Screenshot;

public sealed partial class ScreenshotOverlay
{
    Grid? delayButton;
    StackPanel? delayItems;
    readonly Dictionary<int, Grid> delayChips = [];

    /// <summary>截图工具条：「美化」后面那组的第一个（延时截图不靠服务支持才出：工程实现前用整屏倒计时代替）。</summary>
    void BuildDelayButton()
    {
        delayButton = BarButton("timer", Strings.Tray_DelayScreenshot, Session.EnterDelayMode).Button;
        BarItems.Children.Add(delayButton);
    }

    void BuildDelayItems()
    {
        delayItems = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        // 秒数：3 秒 | 5 秒 | 10 秒（同设置「倒计时」）
        var seg = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var seconds in ScreenshotSettings.DelayChoices)
        {
            int s = seconds;
            var chip = Chip(null, string.Format(Strings.Settings_Screenshot_Seconds, s), 28, () => Session.SetDelaySeconds(s), out _);
            delayChips[s] = chip;
            seg.Children.Add(chip);
        }
        ToolTipService.SetToolTip(seg, Strings.Screenshot_DelaySecondsHint);
        delayItems.Children.Add(seg);
        delayItems.Children.Add(Separator());
        delayItems.Children.Add(BarButton("close", Strings.Screenshot_ExitHint, Session.Close).Button);

        // 主按钮「开始倒计时 Enter」（同截图工具条的「复制 Enter」、录屏条的「开始录制 Enter」）
        var start = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        start.Children.Add(new PaneIcon { Glyph = "timer", Width = 15, Height = 15, Foreground = white, VerticalAlignment = VerticalAlignment.Center });
        start.Children.Add(new TextBlock { Text = Strings.Screenshot_DelayStart, Foreground = white, FontSize = 12, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        start.Children.Add(new TextBlock { Text = "Enter", Foreground = white, Opacity = 0.7, FontSize = 11, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        var primary = new Border { Height = 32, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 0, 0), CornerRadius = new CornerRadius(9), Background = (SolidColorBrush)Application.Current.Resources["PaneAccentBrush"], Child = start };
        primary.PointerEntered += (_, _) => primary.Opacity = 0.9;
        primary.PointerExited += (_, _) => primary.Opacity = 1;
        primary.Tapped += (_, e) => { e.Handled = true; Session.StartDelay(); };
        Swallow(primary);
        delayItems.Children.Add(primary);
    }

    /// <summary>延时模式：换成延时条并刷新秒数分段；返回 true 表示已经处理。截图模式更新「延时截图」能不能点。</summary>
    bool UpdateDelayBar()
    {
        if (!Session.DelayMode)
        {
            if (delayButton != null) Enable(delayButton, !Session.HasMarks && !Session.Restored, Strings.Tray_DelayScreenshot, Strings.Screenshot_DelayDisabled);
            return false;
        }
        if (delayItems == null) BuildDelayItems();
        if (!ReferenceEquals(Bar.Child, delayItems)) Bar.Child = delayItems;
        foreach (var (seconds, chip) in delayChips)
            Toggle(chip, null, seconds == Session.DelaySeconds, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        return true;
    }

    /// <summary>延时模式的底部提示：拖动 框选截图区域 · 单击 选中窗口或整个屏幕 · 双击 直接开始倒计时 · Esc 退出。</summary>
    void BuildDelayHint(Action<string, string> mouse, Action<string, string> key)
    {
        mouse(Strings.Screenshot_Drag, Strings.Screenshot_HintDelaySelect);
        mouse(Strings.Screenshot_Click, Strings.Screenshot_HintRecordWindow);
        mouse(Strings.Screenshot_DoubleClick, Strings.Screenshot_HintDelayStart);
        key("Esc", Strings.Screenshot_HintExit);
    }
}
