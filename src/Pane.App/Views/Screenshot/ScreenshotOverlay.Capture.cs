// 截图层上的长截图与录屏（设计负责人，2026-12-02，PANE-29，docs/design.md「长截图与录屏」，原型 prototype/screenshot.html）：
// - 截图工具条「美化」之后加「长截图」「录屏」（服务不支持就不出；有标注、恢复的上次截图时变灰）；
// - 录屏模式：工具条换成录屏条（同位置同样式）：MP4 | GIF 分段 |（任务 181 验收后）系统声音、麦克风 | 键鼠 | 退出、开始录制（主按钮，Enter）；
// - 录屏模式的底部提示换一套；录 GIF 且超过画质上限时尺寸标牌写出实际输出尺寸。
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;

namespace Pane.Views.Screenshot;

public sealed partial class ScreenshotOverlay
{
    Grid? longShotButton, recordButton;
    Border? captureSeparator;
    StackPanel? recordItems;
    Grid? mp4Chip, gifChip, systemAudioChip, microphoneChip, inputChip;
    PaneIcon? inputIcon, systemAudioIcon, microphoneIcon;
    int hintMode;

    /// <summary>截图工具条：「美化」后面一组「延时截图」（任务 194，总是有）「长截图」「录屏」（服务支持才出）。</summary>
    void BuildCaptureButtons()
    {
        var app = Session.App;
        captureSeparator = Separator();
        BarItems.Children.Add(captureSeparator);
        BuildDelayButton();
        if (app.CanLongShot)
        {
            longShotButton = BarButton("longshot", Strings.Screenshot_LongShot, Session.LongShot).Button;
            BarItems.Children.Add(longShotButton);
        }
        if (app.CanRecord)
        {
            recordButton = BarButton("video", Strings.Screenshot_Record, Session.EnterRecordMode).Button;
            BarItems.Children.Add(recordButton);
        }
    }

    /// <summary>工具条刷新时：录屏模式换成录屏条、延时模式换成延时条；截图模式更新「延时截图」「长截图」「录屏」能不能点。</summary>
    void UpdateCaptureBar()
    {
        if (UpdateDelayBar()) return;
        if (Session.RecordMode)
        {
            if (recordItems == null) BuildRecordItems();
            if (!ReferenceEquals(Bar.Child, recordItems)) Bar.Child = recordItems;
            UpdateRecordItems();
            return;
        }
        if (!ReferenceEquals(Bar.Child, BarItems)) Bar.Child = BarItems;
        bool free = !Session.HasMarks && !Session.Restored;
        if (longShotButton != null) Enable(longShotButton, free, Strings.Screenshot_LongShot, Strings.Screenshot_LongShotDisabled);
        if (recordButton != null) Enable(recordButton, free, Strings.Screenshot_Record, Strings.Screenshot_RecordDisabled);
    }

    static void Enable(Grid button, bool on, string tip, string disabledTip)
    {
        button.Opacity = on ? 1 : 0.35;
        if (!on) button.Background = Transparent;
        ToolTipService.SetToolTip(button, on ? tip : disabledTip);
    }

    // ---------------- 录屏条 ----------------

    void BuildRecordItems()
    {
        recordItems = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        // 格式：MP4 | GIF（系统没有 MP4 编码时 MP4 不可用）
        var seg = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
        mp4Chip = Chip(null, "MP4", 28, () => Session.SetRecording(r => r with { Format = RecordFormat.Mp4 }), out _);
        gifChip = Chip(null, "GIF", 28, () => Session.SetRecording(r => r with { Format = RecordFormat.Gif }), out _);
        seg.Children.Add(mp4Chip);
        seg.Children.Add(gifChip);
        recordItems.Children.Add(seg);
        // 声音（任务 181 验收、服务报告能录以后才出）
        var support = Session.App.RecordSupport;
        if (support.HasFlag(RecordSupport.SystemAudio) || support.HasFlag(RecordSupport.Microphone))
        {
            recordItems.Children.Add(Separator());
            if (support.HasFlag(RecordSupport.SystemAudio))
                recordItems.Children.Add(systemAudioChip = Chip("volume", Strings.Screenshot_RecordSystemAudio, 32, () => Session.SetRecording(r => r with { SystemAudio = !r.SystemAudio }), out systemAudioIcon));
            if (support.HasFlag(RecordSupport.Microphone))
                recordItems.Children.Add(microphoneChip = Chip("mic", Strings.Screenshot_RecordMicrophone, 32, () => Session.SetRecording(r => r with { Microphone = !r.Microphone }), out microphoneIcon));
        }
        recordItems.Children.Add(Separator());
        recordItems.Children.Add(inputChip = Chip("pointer", Strings.Screenshot_RecordInput, 32, () => Session.SetRecording(r => r with { ShowInput = !r.ShowInput }), out inputIcon));
        ToolTipService.SetToolTip(inputChip, Strings.Screenshot_RecordInputHint);
        recordItems.Children.Add(Separator());
        recordItems.Children.Add(BarButton("close", Strings.Screenshot_ExitHint, Session.Close).Button);

        // 主按钮「开始录制 Enter」（同截图工具条的「复制 Enter」）
        var start = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        start.Children.Add(new PaneIcon { Glyph = "record", Width = 15, Height = 15, Foreground = white, VerticalAlignment = VerticalAlignment.Center });
        start.Children.Add(new TextBlock { Text = Strings.Screenshot_RecordStart, Foreground = white, FontSize = 12, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        start.Children.Add(new TextBlock { Text = "Enter", Foreground = white, Opacity = 0.7, FontSize = 11, FontFamily = Text1Proto.FontFamily, VerticalAlignment = VerticalAlignment.Center });
        var primary = new Border { Height = 32, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 0, 0), CornerRadius = new CornerRadius(9), Background = (SolidColorBrush)Application.Current.Resources["PaneAccentBrush"], Child = start };
        primary.PointerEntered += (_, _) => primary.Opacity = 0.9;
        primary.PointerExited += (_, _) => primary.Opacity = 1;
        primary.Tapped += (_, e) => { e.Handled = true; Session.StartRecord(); };
        Swallow(primary);
        recordItems.Children.Add(primary);
    }

    /// <summary>录屏条上的小片：分段（无图标，高 28）或开关（图标 + 文字，高 32）。点了切换，变灰（Opacity 0.35）时不响应。</summary>
    Grid Chip(string? glyph, string label, double height, Action run, out PaneIcon? icon)
    {
        var chip = new Grid { Height = height, Padding = new Thickness(glyph == null ? 12 : 10, 0, glyph == null ? 12 : 10, 0), CornerRadius = new CornerRadius(glyph == null ? 7 : 9), BorderThickness = new Thickness(1), BorderBrush = Transparent, Background = Transparent, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        icon = glyph == null ? null : new PaneIcon { Glyph = glyph, Width = 15, Height = 15, Foreground = Text1Proto.Foreground, VerticalAlignment = VerticalAlignment.Center };
        if (icon != null) row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label, FontSize = 12, FontFamily = Text1Proto.FontFamily, Foreground = Text1Proto.Foreground, VerticalAlignment = VerticalAlignment.Center, FontWeight = glyph == null ? FontWeights.SemiBold : FontWeights.Normal });
        chip.Children.Add(row);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, label);
        chip.PointerEntered += (_, _) => { if (chip.Opacity == 1 && chip.Tag is not true) chip.Background = HoverProto.Background; };
        chip.PointerExited += (_, _) => { if (chip.Tag is not true) chip.Background = Transparent; };
        chip.Tapped += (_, e) => { e.Handled = true; if (chip.Opacity == 1) run(); };
        Swallow(chip);
        return chip;
    }

    void UpdateRecordItems()
    {
        var r = Session.Recording;
        var support = Session.App.RecordSupport;
        bool gif = r.Format == RecordFormat.Gif, mp4Ok = support.HasFlag(RecordSupport.Mp4);
        Toggle(mp4Chip!, null, !gif, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        Toggle(gifChip!, null, gif, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
        mp4Chip!.Opacity = mp4Ok ? 1 : 0.35;
        ToolTipService.SetToolTip(mp4Chip, mp4Ok ? null : Strings.Screenshot_RecordNoMp4);
        // 声音：GIF 不含声音（变灰、显示为关）
        if (systemAudioChip != null)
        {
            Toggle(systemAudioChip, systemAudioIcon, r.SystemAudio && !gif, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
            systemAudioChip.Opacity = gif ? 0.35 : 1;
            ToolTipService.SetToolTip(systemAudioChip, gif ? Strings.Screenshot_RecordNoAudioInGif : Strings.Screenshot_RecordSystemAudioHint);
        }
        if (microphoneChip != null)
        {
            Toggle(microphoneChip, microphoneIcon, r.Microphone && !gif, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
            microphoneChip.Opacity = gif ? 0.35 : 1;
            ToolTipService.SetToolTip(microphoneChip, gif ? Strings.Screenshot_RecordNoAudioInGif : Strings.Screenshot_RecordMicrophoneHint);
        }
        Toggle(inputChip!, inputIcon, r.ShowInput, SelectedProto.Background, SelectedProto.BorderBrush, Text1Proto.Foreground);
    }

    // ---------------- 底部提示、尺寸标牌 ----------------

    /// <summary>截图模式、录屏模式、延时模式、取字模式的底部提示不同：模式变了就重建。</summary>
    void SyncHintMode()
    {
        if (hintMode == HintMode) return;
        HintItems.Children.Clear();
        MagnifierHint.Children.Clear();
        BuildHint();
    }

    int HintMode => Session.RecordMode ? 1 : Session.DelayMode ? 2 : Session.TextMode ? 3 : 0;

    /// <summary>录屏模式的底部提示：拖动 框选录制区域 · 单击 选中窗口或整个屏幕 · 双击 直接开始录制 · Esc 退出（延时模式见 BuildDelayHint）。返回 true 表示已经建好。</summary>
    bool BuildRecordHint(Action<string, string> mouse, Action<string, string> key)
    {
        hintMode = HintMode;
        if (hintMode == 0) return false;
        lastHint = null;
        if (Session.DelayMode) { BuildDelayHint(mouse, key); return true; }
        if (Session.TextMode) { BuildTextHint(mouse, key); return true; }
        mouse(Strings.Screenshot_Drag, Strings.Screenshot_HintRecordSelect);
        mouse(Strings.Screenshot_Click, Strings.Screenshot_HintRecordWindow);
        mouse(Strings.Screenshot_DoubleClick, Strings.Screenshot_HintRecordStart);
        key("Esc", Strings.Screenshot_HintExit);
        lastHint = null;
        return true;
    }

    /// <summary>尺寸标牌后面：录 GIF 且超过画质上限时写「→ GIF 宽 × 高」。</summary>
    string GifSuffix(ScreenRect size) => Session.GifOutput(size) is { } o ? $"  → GIF {o.Width} × {o.Height}" : "";
}
