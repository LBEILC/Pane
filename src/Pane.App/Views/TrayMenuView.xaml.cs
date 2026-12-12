using Pane.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Hosting;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views;

/// <summary>托盘菜单每次弹出时的状态（App 填）。热键为空就不显示键帽。</summary>
public sealed record TrayMenuState(string? UpdateVersion, IReadOnlyList<string> LauncherKeys, IReadOnlyList<string> ClipboardKeys,
    bool GesturesAvailable, bool GesturesPaused, IReadOnlyList<string> PauseKeys, bool ClipboardAvailable = true,
    bool LauncherAvailable = true, bool RenameAvailable = false,
    bool TimerAvailable = false, string? TimerStatus = null,
    IReadOnlyList<string>? ScreenshotKeys = null,
    IReadOnlyList<string>? DelayKeys = null, TrayPins? Pins = null,
    IReadOnlyList<string>? RecordKeys = null, string? RecordingTime = null,
    IReadOnlyList<TrayItem>? Items = null);   // 2026-12-09（任务 196）：托盘菜单自定义。非 null 时按它的顺序列用户选的项（已去掉停用的能力），上面那些单项开关只管进行中的状态；null = 旧的固定菜单   // 2026-12-02（PANE-29）：RecordKeys 非 null 就列「录屏」（热键没设时是空列表）；RecordingTime 非 null = 正在录制，这一项变成「停止录制」+ 已录时长
      // 2026-12-02（PANE-26 / 28）：DelayKeys 非 null 就列「延时截图」（热键没设时是空列表）；Pins 非 null 就列「贴图」段   // 截图（2026-11-27）：截图能力运行时给热键（如 Ctrl + F1）就列「截图」，null = 不列   // 058：定时关机能力在运行时列出；有定时时 TimerStatus =「23:00 关机 · 还剩 42 分钟」   // 055：停用的能力不列；RenameAvailable = 批量重命名启用、但启动器和超级面板都停用了

/// <summary>
/// 托盘菜单里用户选的一项（任务 196）：Id 是 <c>PaneFeatureIds</c> 里的值（launcher / app-library / clipboard / memo / screenshot /
/// delay-screenshot / record / timer / rename / pause，和 App.Tray.cs 里原来的分派 Id 一致），Keys 是它现在的热键（没有就空列表），点了照 Id 触发 <c>TrayInvoked</c>。
/// </summary>
public sealed record TrayItem(string Id, IReadOnlyList<string> Keys);

/// <summary>
/// 托盘「贴图」段（PANE-28）：Count = 现有贴图张数；Hidden = 全部隐藏着；Groups = 用到的分组色（1～6）和这一组是否显示着；
/// CanManage = 宿主支持隐藏、穿透（不支持时只列恢复和关闭全部）。
/// </summary>
public sealed record TrayPins(int Count, bool Hidden, IReadOnlyList<(int Group, bool Shown)> Groups, bool AnyPassThrough, bool CanRestore, bool CanManage);

public sealed partial class TrayMenuView : UserControl, IPanelView
{
    /// <summary>
    /// 选了哪一项：update / launcher / clipboard / screenshot / delay-screenshot / rename / timer / timer-cancel / settings / pause / exit，
    /// 贴图段 pins-toggle / pins-through / pins-restore / pins-close。菜单先收起，App 再执行。
    /// </summary>
    public event EventHandler<string>? Invoked;
    /// <summary>点了贴图段的分组色点（菜单不收起，App 切换后重新 Apply）。</summary>
    public event EventHandler<int>? PinGroupToggled;
    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;
    public UIElement? DragRegion => null;
    readonly List<Grid> items;
    readonly List<UIElement> fixedOrder;   // XAML 里的顺序 = 固定菜单
    int selected = -1;

    public TrayMenuView()
    {
        InitializeComponent();
        items = Root.Children.OfType<Grid>().ToList();
        fixedOrder = [.. Root.Children];
        foreach (var item in items)
        {
            item.PointerEntered += (_, _) => Select(items.IndexOf(item));
            item.PointerExited += (_, _) => { if (selected == items.IndexOf(item)) Select(-1); };
            item.Tapped += (_, _) => Run((string)item.Tag);
        }
        KeyDown += OnKeyDown;
    }

    /// <summary>弹出前按当前状态填好；宿主据此量尺寸、算位置。</summary>
    public void Apply(TrayMenuState state)
    {
        var update = state.UpdateVersion is { Length: > 0 } v;
        UpdateHead.Text = update ? string.Format(Strings.Tray_UpdateReady, state.UpdateVersion) : "";
        UpdateHead.Visibility = UpdateItem.Visibility = UpdateSeparator.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        Keys(LauncherKeys, state.LauncherKeys);
        Keys(ClipboardKeys, state.ClipboardKeys);
        ClipboardItem.Visibility = state.ClipboardAvailable ? Visibility.Visible : Visibility.Collapsed;   // 剪贴板关了就不列这一项（033）
        LauncherItem.Visibility = state.LauncherAvailable ? Visibility.Visible : Visibility.Collapsed;
        RenameItem.Visibility = state.RenameAvailable ? Visibility.Visible : Visibility.Collapsed;
        ScreenshotItem.Visibility = state.ScreenshotKeys is null ? Visibility.Collapsed : Visibility.Visible;
        Keys(ScreenshotKeys, state.ScreenshotKeys ?? []);
        DelayItem.Visibility = state.DelayKeys is null ? Visibility.Collapsed : Visibility.Visible;
        Keys(DelayKeys, state.DelayKeys ?? []);
        // 录屏（PANE-29）：录制中变成「停止录制 00:12」，图标换成停止
        bool recording = state.RecordingTime is not null;
        RecordItem.Visibility = state.RecordKeys is null && !recording ? Visibility.Collapsed : Visibility.Visible;
        RecordItem.Tag = recording ? "stop-recording" : "record";
        RecordIcon.Glyph = recording ? "stop" : "video";
        RecordText.Text = recording ? Strings.Tray_StopRecording : Strings.Screenshot_Record;
        RecordTime.Text = state.RecordingTime ?? "";
        RecordTime.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        RecordKeys.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        Keys(RecordKeys, state.RecordKeys ?? []);
        ApplyPins(state.Pins);
        TimerItem.Visibility = state.TimerAvailable ? Visibility.Visible : Visibility.Collapsed;
        TimerText.Text = state.TimerStatus ?? Strings.Tray_TimerOpen;
        TimerCancelItem.Visibility = state.TimerAvailable && state.TimerStatus is not null ? Visibility.Visible : Visibility.Collapsed;
        PauseSeparator.Visibility = PauseItem.Visibility = state.GesturesAvailable ? Visibility.Visible : Visibility.Collapsed;
        PauseIcon.Glyph = state.GesturesPaused ? "check" : "gesture";
        PauseIcon.Foreground = state.GesturesPaused ? AccentProto.Background : IconProto.Background;
        Keys(PauseKeys, state.PauseKeys);
        SettingsSeparator.Visibility = Visibility.Collapsed;
        if (state.Items is { } custom) ApplyItems(custom, state, recording);
        else { AppLibraryItem.Visibility = MemoItem.Visibility = Visibility.Collapsed; Reorder(fixedOrder); }
        // 宽度默认 264；热键很长（如 Ctrl + Alt + Shift + W）时按内容放宽，免得名字被挤成「暂…」（issue 11），最宽 400
        Root.Width = double.NaN;
        Root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        width = Math.Clamp(Math.Ceiling(Root.DesiredSize.Width), 264, 400);
        Root.Width = width;
        SizeRequested?.Invoke(this, PreferredSize);
    }

    /// <summary>
    /// 托盘菜单自定义（任务 196）：用户选的项按顺序排，各行的显隐只看 Items（宿主已去掉停用、不可用的）；
    /// 进行中的状态（录制中、有定时）不管选没选都接在后面；贴图段照旧；然后分隔、设置、退出。
    /// </summary>
    void ApplyItems(IReadOnlyList<TrayItem> custom, TrayMenuState state, bool recording)
    {
        var rows = new Dictionary<string, (Grid Row, StackPanel? Keys)>
        {
            ["launcher"] = (LauncherItem, LauncherKeys), ["app-library"] = (AppLibraryItem, AppLibraryKeys), ["clipboard"] = (ClipboardItem, ClipboardKeys),
            ["memo"] = (MemoItem, MemoKeys), ["screenshot"] = (ScreenshotItem, ScreenshotKeys), ["delay-screenshot"] = (DelayItem, DelayKeys),
            ["record"] = (RecordItem, RecordKeys), ["timer"] = (TimerItem, null), ["rename"] = (RenameItem, null), ["pause"] = (PauseItem, PauseKeys),
        };
        foreach (var (row, _) in rows.Values) row.Visibility = Visibility.Collapsed;
        TimerCancelItem.Visibility = PauseSeparator.Visibility = Visibility.Collapsed;
        var order = new List<UIElement> { UpdateHead, UpdateItem, UpdateSeparator };
        void Add(Grid row)
        {
            if (order.Contains(row)) return;
            row.Visibility = Visibility.Visible;
            order.Add(row);
            if (row == TimerItem && state.TimerStatus is not null) { TimerCancelItem.Visibility = Visibility.Visible; order.Add(TimerCancelItem); }
        }
        foreach (var item in custom)
        {
            if (!rows.TryGetValue(item.Id, out var entry)) continue;
            if (entry.Keys is { } keys && !(entry.Row == RecordItem && recording)) Keys(keys, item.Keys);
            Add(entry.Row);
        }
        if (recording) Add(RecordItem);   // 进行中的状态总会显示
        if (state.TimerAvailable && state.TimerStatus is not null) Add(TimerItem);
        bool anyRow = order.Count > 3;
        order.AddRange([PinsSeparator, PinsToggleItem, PinGroups, PinsThroughItem, PinsRestoreItem, PinsCloseItem, PinsEndSeparator]);
        // 贴图段末尾已有分隔线时不再加一条
        SettingsSeparator.Visibility = PinsEndSeparator.Visibility == Visibility.Visible || !anyRow ? Visibility.Collapsed : Visibility.Visible;
        order.AddRange([SettingsSeparator, SettingsItem, ExitSeparator, ExitItem]);
        foreach (var child in fixedOrder) if (!order.Contains(child)) { child.Visibility = Visibility.Collapsed; order.Add(child); }
        Reorder(order);
    }

    void Reorder(IReadOnlyList<UIElement> order)
    {
        if (Root.Children.SequenceEqual(order)) return;
        Root.Children.Clear();
        foreach (var child in order) Root.Children.Add(child);
    }

    // 高度按显示的行算：内边距 6 × 2，每项 34，分隔线 11，更新标题 26
    public Size PreferredSize
    {
        get
        {
            double h = 12;
            foreach (var child in Root.Children)
            {
                if (child.Visibility != Visibility.Visible) continue;
                h += child switch { Grid => 34, Border => 11, FrameworkElement { Height: > 0 } f => f.Height, _ => 26 };
            }
            return new Size(width, h);
        }
    }

    double width = 264;

    void ApplyPins(TrayPins? pins)
    {
        bool any = pins is { Count: > 0 };
        bool section = any || pins is { CanRestore: true };
        PinsSeparator.Visibility = PinsEndSeparator.Visibility = section ? Visibility.Visible : Visibility.Collapsed;
        bool manage = any && pins!.CanManage;
        PinsToggleItem.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        if (manage)
        {
            PinsToggleIcon.Glyph = pins!.Hidden ? "eye" : "eye-off";
            PinsToggleText.Text = pins.Hidden ? Strings.Screenshot_ShowAllPins : Strings.Screenshot_HideAllPins;
            PinsCount.Text = string.Format(Strings.Tray_PinCount, pins.Count);
        }
        PinGroups.Children.Clear();
        PinGroups.Visibility = manage && pins!.Groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (PinGroups.Visibility == Visibility.Visible)
            foreach (var (group, shown) in pins!.Groups)
            {
                int g = group;
                // 显示着：实心色点；隐藏着：同色空心圈
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var brush = Clipboard.TagColors.Dot(g);
                if (shown) dot.Fill = brush;
                else { dot.Stroke = brush; dot.StrokeThickness = 1.5; }
                var button = new Grid { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), VerticalAlignment = VerticalAlignment.Center };
                button.Children.Add(dot);
                var tip = string.Format(Strings.Tray_PinGroupTip, g);
                ToolTipService.SetToolTip(button, tip);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
                button.PointerEntered += (_, _) => button.Background = HoverProto.Background;
                button.PointerExited += (_, _) => button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                button.Tapped += (_, e) => { e.Handled = true; PinGroupToggled?.Invoke(this, g); };
                PinGroups.Children.Add(button);
            }
        PinsThroughItem.Visibility = manage && pins!.AnyPassThrough ? Visibility.Visible : Visibility.Collapsed;
        PinsRestoreItem.Visibility = pins is { CanRestore: true } ? Visibility.Visible : Visibility.Collapsed;
        PinsCloseItem.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    void Keys(StackPanel target, IReadOnlyList<string> keys)
    {
        target.Children.Clear();
        var text = ((TextBlock)KbdProto.Child).Style;
        for (int i = 0; i < keys.Count; i++)
        {
            // 双击热键：「左 Ctrl」键帽后跟普通文字「×2」
            if (keys[i] == Controls.HotkeyBox.TwiceMark) { target.Children.Add(new TextBlock { Text = keys[i], VerticalAlignment = VerticalAlignment.Center, FontFamily = PlusProto.FontFamily, FontSize = PlusProto.FontSize, Foreground = PlusProto.Foreground }); continue; }
            if (i > 0) target.Children.Add(new TextBlock { Text = "+", VerticalAlignment = VerticalAlignment.Center, FontFamily = PlusProto.FontFamily, FontSize = PlusProto.FontSize, Foreground = PlusProto.Foreground });
            target.Children.Add(new Border { Style = KbdProto.Style, VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Style = text, Text = keys[i] } });
        }
    }

    // 按屏幕上的先后（自定义菜单会重排）
    List<Grid> Visible => Root.Children.OfType<Grid>().Where(i => items.Contains(i) && i.Visibility == Visibility.Visible).ToList();

    void Select(int index)
    {
        selected = index;
        for (int i = 0; i < items.Count; i++)
            items[i].Background = i == index ? HoverProto.Background : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    void Move(int step)
    {
        var visible = Visible;
        if (visible.Count == 0) return;
        int at = selected >= 0 ? visible.IndexOf(items[selected]) : (step > 0 ? -1 : 0);
        at = ((at + step) % visible.Count + visible.Count) % visible.Count;
        Select(items.IndexOf(visible[at]));
    }

    void Run(string id)
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        Invoked?.Invoke(this, id);
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down: Move(1); break;
            case VirtualKey.Up: Move(-1); break;
            case VirtualKey.Enter when selected >= 0: Run((string)items[selected].Tag); break;
            case VirtualKey.Escape: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }

    public void OnShowing(PanelShowContext context) => Select(-1);
    public void OnShown() => Focus(FocusState.Programmatic);
    public void OnHidden() => Select(-1);
}
