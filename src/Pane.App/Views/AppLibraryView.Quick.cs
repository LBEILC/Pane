// 应用库底栏两头的快捷入口（设计负责人，2026-12-23，issue 136，PANE-116）：左边账号、设置、资源管理器，右边睡眠、重启、关机。
// 照原型 prototype/app-library.html「底部快捷入口」，规则见 docs/design.md「应用库 → 底部快捷入口」。
// 电源三项点两次：第一次变成「再点一次…」（危险色），3 秒没点、指针移出电源组、换到别的入口、收起面板都还原。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Pane.Localization;
using Pane.Views.Controls;
using Windows.System;

namespace Pane.Views;

/// <summary>应用库底栏的快捷入口，按显示顺序（Sleep 起是电源组）。</summary>
internal enum AppLibraryQuick { Account, Settings, Explorer, Sleep, Restart, Shutdown }

public sealed partial class AppLibraryView
{
    /// <summary>面板窄到这个宽度，入口只留图标；再窄到 <see cref="HintsWidth"/> 就不列按键提示。</summary>
    const double IconsWidth = 860, HintsWidth = 620;
    /// <summary>「打开 X」至少留这么宽，放不下时先减按键提示。</summary>
    const double WhatMin = 80;
    /// <summary>双击不算「再点一次」：两下隔得比这还近时，第二下不执行。</summary>
    const long DoubleClickGuard = 500;

    sealed record QuickEntry(AppLibraryQuick Id, Button Button, PaneIcon Icon, TextBlock Text);

    readonly List<QuickEntry> quicks = [];
    bool quickNarrow;
    double quickWidth;   // 两组入口没点过时的总宽
    QuickEntry? quickArmed;
    long quickArmedAt;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? quickTimer;

    static bool IsPower(AppLibraryQuick id) => id >= AppLibraryQuick.Sleep;

    internal static string QuickName(AppLibraryQuick id) => id switch
    {
        AppLibraryQuick.Account => Strings.Settings_Account,
        AppLibraryQuick.Settings => Strings.Common_Settings,
        AppLibraryQuick.Explorer => Strings.AppLibrary_Explorer,
        AppLibraryQuick.Sleep => Strings.Launcher_CommandSleep,
        AppLibraryQuick.Restart => Strings.Launcher_CommandRestart,
        _ => Strings.Launcher_CommandShutdown,
    };

    static string QuickGlyph(AppLibraryQuick id) => id switch
    {
        AppLibraryQuick.Account => "user",
        AppLibraryQuick.Settings => "gear",
        AppLibraryQuick.Explorer => "folder",
        AppLibraryQuick.Sleep => "moon",
        AppLibraryQuick.Restart => "restart",
        _ => "power",
    };

    // 图标拿的是建它那一刻的主题画刷：每次打开、换主题时重建（同 MakeMode）
    void MakeQuick(bool narrow = false)
    {
        Disarm();
        quickNarrow = narrow || PreferredSize.Width <= IconsWidth;
        quicks.Clear();
        QuickBar.Children.Clear();
        PowerBar.Children.Clear();
        foreach (var id in Enum.GetValues<AppLibraryQuick>())
        {
            var name = QuickName(id);
            var icon = Glyph(QuickGlyph(id), 16, IconProto.Foreground);
            var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Visibility = quickNarrow ? Visibility.Collapsed : Visibility.Visible };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, Children = { icon, text } };
            var host = new Grid { Children = { row } };
            var button = new Button { Style = QuickProto.Style, Content = host };
            FocusRing.Attach(button, host, button.CornerRadius.TopLeft);
            AutomationProperties.SetName(button, name);
            if (quickNarrow) ToolTipService.SetToolTip(button, name);
            var entry = new QuickEntry(id, button, icon, text);
            button.Click += (_, _) => RunQuick(entry);
            button.LostFocus += (_, _) => { if (quickArmed == entry) Disarm(); };
            quicks.Add(entry);
            (IsPower(id) ? PowerBar : QuickBar).Children.Add(button);
        }
    }

    void RunQuick(QuickEntry entry)
    {
        if (!showing || drag is not null) return;
        if (IsPower(entry.Id))
        {
            if (quickArmed != entry) { Arm(entry.Id); return; }
            if (Environment.TickCount64 - quickArmedAt < DoubleClickGuard) return;
        }
        Disarm();
        _ = host.Quick(entry.Id);
    }

    /// <param name="hold">设计预览截图用：不自动还原。</param>
    void Arm(AppLibraryQuick id, bool hold = false)
    {
        Disarm();
        if (quicks.Find(q => q.Id == id) is not { } entry || !IsPower(id)) return;
        quickArmed = entry;
        quickArmedAt = Environment.TickCount64;
        var ask = string.Format(Strings.AppLibrary_ConfirmPower, QuickName(id));
        entry.Text.Text = ask;
        entry.Text.Visibility = Visibility.Visible;
        entry.Icon.Foreground = DangerProto.BorderBrush;
        entry.Button.Foreground = DangerProto.BorderBrush;
        entry.Button.Background = DangerProto.Background;
        AutomationProperties.SetName(entry.Button, ask);
        if (hold) return;
        if (quickTimer is null)
        {
            quickTimer = DispatcherQueue.CreateTimer();
            quickTimer.Interval = TimeSpan.FromSeconds(3);
            quickTimer.IsRepeating = false;
            quickTimer.Tick += (_, _) => Disarm();
        }
        quickTimer.Start();
    }

    void Disarm()
    {
        quickTimer?.Stop();
        if (quickArmed is not { } entry) return;
        quickArmed = null;
        var name = QuickName(entry.Id);
        entry.Text.Text = name;
        entry.Text.Visibility = quickNarrow ? Visibility.Collapsed : Visibility.Visible;
        entry.Icon.Foreground = IconProto.Foreground;
        entry.Button.ClearValue(Control.ForegroundProperty);
        entry.Button.ClearValue(Control.BackgroundProperty);
        AutomationProperties.SetName(entry.Button, name);
    }

    // 触摸抬手也会发「离开」，那不算移开（不然第二下永远点不到）
    void OnPowerLeave(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch && !PaneHover.Inside(PowerBar, e)) Disarm();
    }

    /// <summary>键盘焦点在入口上（Tab 走过来）：←→ 在六个之间循环，Enter / 空格执行，Esc、↑ 回搜索框。返回 true 表示这一下已处理。</summary>
    bool QuickKey(KeyRoutedEventArgs e)
    {
        int at = quicks.FindIndex(q => ReferenceEquals(q.Button, FocusManager.GetFocusedElement(XamlRoot)));
        if (at < 0) return false;
        switch (e.Key)
        {
            case VirtualKey.Enter or VirtualKey.Space:
                if (!e.KeyStatus.WasKeyDown) RunQuick(quicks[at]);   // 按住不放的重复不算第二下
                return true;
            case VirtualKey.Left or VirtualKey.Right:
                quicks[(at + (e.Key == VirtualKey.Left ? quicks.Count - 1 : 1)) % quicks.Count].Button.Focus(FocusState.Keyboard);
                return true;
            case VirtualKey.Escape or VirtualKey.Up:
                Input.Focus(FocusState.Programmatic);
                return true;
            case VirtualKey.Down:
                return true;
            default:
                return false;
        }
    }

    /// <summary>底栏的按键提示：两头的入口占了地方，放不下时依次去掉「打开」（左边已经写着「打开 X」）、「移动位置」、「更多操作」，Esc 留到最后。</summary>
    void FillKeys(List<(string[] Keys, string Label)> keys)
    {
        FootKeys.Visibility = PreferredSize.Width <= HintsWidth ? Visibility.Collapsed : Visibility.Visible;
        if (FootKeys.Visibility == Visibility.Collapsed) { FootKeys.Children.Clear(); return; }
        if (footNote is not null && drag is null) keys = [keys[^1]];   // 有话要说（固定成功、操作失败）时让出地方
        KeyHints.Fill(FootKeys, keys, HintLabelProto, KbdProto);
        // 按没点过的样子算，免得「再点一次…」变宽时提示跟着增减
        if (quickArmed is null)
        {
            quickWidth = 0;
            foreach (var bar in new[] { QuickBar, PowerBar })
            {
                bar.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
                quickWidth += bar.DesiredSize.Width;
            }
        }
        double room = PreferredSize.Width - FootBar.Padding.Left - FootBar.Padding.Right - FootBar.ColumnSpacing * 3 - WhatMin - quickWidth;
        while (FootKeys.Children.Count > 1)
        {
            FootKeys.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            if (FootKeys.DesiredSize.Width <= room) break;
            FootKeys.Children.RemoveAt(FootKeys.Children.Count > 3 ? 0 : FootKeys.Children.Count - 2);
        }
    }
}
