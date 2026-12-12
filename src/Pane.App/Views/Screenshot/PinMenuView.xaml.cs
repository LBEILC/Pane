using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Pane.Hosting;
using Pane.Localization;
using Pane.Views.Clipboard;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;

namespace Pane.Views.Screenshot;

/// <summary>
/// 贴图右键菜单。宿主（App.ShowPinMenu）每次弹出前 <see cref="Apply"/> 当前那张贴图，行按贴图内容重建：
/// 文字贴图「复制文字」、色卡「复制色值」，没有保存 / 识别 / 翻译 / 旋转；实时贴图没有复制。穿透、隐藏全部要宿主支持（<see cref="IPinTarget.CanManage"/>）。
/// </summary>
public sealed partial class PinMenuView : UserControl, IPanelView
{
    static readonly int[] Levels = [100, 80, 60, 40];
    public event EventHandler<Size>? SizeRequested;
    public event EventHandler? CloseRequested;
    public UIElement? DragRegion => null;
    readonly List<Grid> items = [];
    int selected = -1;
    IPinTarget? target;
    App? app;

    public PinMenuView()
    {
        InitializeComponent();
        KeyDown += OnKeyDown;
    }

    static readonly Brush Transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    internal void Apply(App owner, IPinTarget pin, bool canAi)
    {
        app = owner;
        target = pin;
        Build(pin, canAi);
        SizeRequested?.Invoke(this, PreferredSize);
    }

    internal IPinTarget? Target => target;

    // ---------------- 建行 ----------------

    void Build(IPinTarget pin, bool canAi)
    {
        Root.Children.Clear();
        items.Clear();
        selected = -1;
        var kind = pin.Kind;
        bool picture = kind is PinKind.Image or PinKind.Animation;
        if (kind != PinKind.Live)
            Item("copy", "copy", kind switch { PinKind.Text => Strings.Screenshot_CopyText, PinKind.Color => Strings.Screenshot_CopyColor, _ => Strings.Common_Copy }, ["Ctrl", "+", "C"]);
        if (picture) Item("save", "save", Strings.Common_Save, ["Ctrl", "+", "S"]);
        // 提取文字（PANE-46）：不看 AI 开关
        if (picture) Item("extract", "scan-text", Strings.Screenshot_ExtractText);
        if (picture && canAi) Item("recognize", "ai", Strings.Screenshot_AiImage);
        // 翻译归「翻译」能力（任务 196），AI 停用时照样出
        if (picture && app?.ScreenshotTranslateOn != false)
        {
            // 原位译文（PANE-47）：有译文时「翻译」换成切换译文 / 原图，并多出复制译文、对照阅读
            if (pin.TranslateState == PinTranslateState.Shown)
            {
                Item("translate", pin.ShowingOriginal ? "translate" : "image", pin.ShowingOriginal ? Strings.Pin_ShowTranslation : Strings.Pin_ShowOriginal, pin.ShowingOriginal ? null : [Strings.Common_SpaceKey]);
                Item("copy-translation", "copy", Strings.Pin_TranslateCopy);
                Item("compare", "compare", Strings.Pin_TranslateCompare);
            }
            else Item("translate", "translate", Strings.Common_Translate);
        }
        if (Root.Children.Count > 0) Separator();

        // 透明度：一行四个小片，←→ 也能换
        var opacity = Chips("opacity", "drop", Strings.Screenshot_Opacity, Levels.Select(level => Chip(40, new TextBlock
        {
            Text = $"{level}%", FontFamily = ChipProto.FontFamily, FontSize = ChipProto.FontSize, Foreground = ChipProto.Foreground,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, Math.Round(pin.Opacity100 * 100) == level, () => { pin.SetOpacity(level / 100.0); Refresh(); })).ToArray());
        _ = opacity;

        // 旋转（只有图片）：向左、向右 90°，水平、垂直翻转；点了菜单不收，接着能转
        if (kind == PinKind.Image)
            Chips("turn", "rotate-r", Strings.Screenshot_Rotate, [
                IconChip("rotate-l", Strings.Screenshot_RotateLeft, () => pin.Turn(PinTurn.Left)),
                IconChip("rotate-r", Strings.Screenshot_RotateRight, () => pin.Turn(PinTurn.Right)),
                IconChip("flip-h", Strings.Screenshot_FlipHorizontal, () => pin.Turn(PinTurn.FlipH)),
                IconChip("flip-v", Strings.Screenshot_FlipVertical, () => pin.Turn(PinTurn.FlipV)),
            ]);

        // 分组：不分组 + 6 个标签色（同剪贴板标签色点）
        var dots = new List<Border> { DotChip(null, pin.Group == null, () => { pin.SetGroup(null); Refresh(); }) };
        for (int g = 1; g <= 6; g++)
        {
            int group = g;
            dots.Add(DotChip(group, pin.Group == group, () => { pin.SetGroup(group); Refresh(); }));
        }
        Chips("group", "layers", Strings.Screenshot_Group, dots.ToArray());
        Separator();

        if (pin.CanManage) Item("pass-through", "click-through", Strings.Screenshot_PassThrough);
        Item("fold", "fold", Strings.Screenshot_Fold);
        if (kind != PinKind.Color) Item("reset", "refresh", Strings.Screenshot_ResetSize);
        Separator();
        if (pin.CanManage) Item("hide-all", "eye-off", Strings.Screenshot_HideAllPins);
        Item("close-all", "close", Strings.Screenshot_CloseAllPins);
        Item("close", "close", Strings.Common_Close, ["Esc"]);
    }

    void Refresh() { if (target is { } t && app is { } a) { int keep = selected; Build(t, a.ScreenshotAiOn); Select(keep); } }

    Grid NewRow(string id, string glyph, string label, bool chips)
    {
        var row = new Grid { Style = RowProto.Style, Tag = id };
        if (chips) row.Padding = new Thickness(10, 0, 4, 0);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new PaneIcon { Glyph = glyph, Style = IconProto.Style });
        var text = new TextBlock { Text = label, Style = TextProto.Style };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        row.PointerEntered += (_, _) => Select(items.IndexOf(row));
        row.PointerExited += (_, _) => { if (selected == items.IndexOf(row)) Select(-1); };
        items.Add(row);
        Root.Children.Add(row);
        return row;
    }

    void Item(string id, string glyph, string label, string[]? keys = null)
    {
        var row = NewRow(id, glyph, label, false);
        if (keys != null)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            Keys(panel, keys);
            Grid.SetColumn(panel, 2);
            row.Children.Add(panel);
        }
        row.Tapped += (_, _) => Run(id);
    }

    Grid Chips(string id, string glyph, string label, Border[] chips)
    {
        var row = NewRow(id, glyph, label, true);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in chips) panel.Children.Add(c);
        Grid.SetColumn(panel, 2);
        row.Children.Add(panel);
        return row;
    }

    Border Chip(double width, UIElement face, bool on, Action run)
    {
        var chip = new Border { Width = width, Height = 24, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Child = face, Tag = on };
        chip.Background = on ? SelectedProto.Background : Transparent;
        chip.BorderBrush = on ? SelectedProto.BorderBrush : Transparent;
        chip.Tapped += (_, e) => { e.Handled = true; run(); };
        chip.PointerEntered += (_, _) => { if (chip.Tag is not true) chip.Background = HoverProto.Background; };
        chip.PointerExited += (_, _) => { if (chip.Tag is not true) chip.Background = Transparent; };
        return chip;
    }

    Border IconChip(string glyph, string tip, Action run)
    {
        var chip = Chip(26, new PaneIcon { Glyph = glyph, Width = 15, Height = 15, Foreground = IconProto.Foreground, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, false, run);
        ToolTipService.SetToolTip(chip, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, tip);
        return chip;
    }

    Border DotChip(int? group, bool on, Action run)
    {
        // 不分组：空心圆；其余：标签色实心点（同剪贴板标签）
        var dot = new Ellipse { Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (TagColors.Dot(group) is { } b) dot.Fill = b;
        else { dot.Stroke = RingProto.BorderBrush; dot.StrokeThickness = 1.5; }
        var chip = Chip(22, dot, on, run);
        var name = group is { } g ? string.Format(Strings.Screenshot_GroupN, g) : Strings.Screenshot_NoGroup;
        ToolTipService.SetToolTip(chip, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, name);
        return chip;
    }

    void Separator() => Root.Children.Add(new Border { Style = SeparatorProto.Style });

    public Size PreferredSize
    {
        get
        {
            double h = 12;
            foreach (var child in Root.Children)
            {
                if (child.Visibility != Visibility.Visible) continue;
                h += child is Grid ? 34 : 11;
            }
            return new Size(272, h);
        }
    }

    void Keys(StackPanel panel, string[] keys)
    {
        var text = ((TextBlock)KbdProto.Child).Style;
        foreach (var k in keys)
        {
            if (k == "+") { panel.Children.Add(new TextBlock { Text = "+", VerticalAlignment = VerticalAlignment.Center, FontFamily = PlusProto.FontFamily, FontSize = PlusProto.FontSize, Foreground = PlusProto.Foreground }); continue; }
            panel.Children.Add(new Border { Style = KbdProto.Style, VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Style = text, Text = k } });
        }
    }

    // ---------------- 选择和执行 ----------------

    void Select(int index)
    {
        selected = index >= 0 && index < items.Count ? index : -1;
        for (int i = 0; i < items.Count; i++)
            items[i].Background = i == selected ? HoverProto.Background : Transparent;
    }

    void Move(int step)
    {
        if (items.Count == 0) return;
        int at = selected >= 0 ? selected : (step > 0 ? -1 : 0);
        Select(((at + step) % items.Count + items.Count) % items.Count);
    }

    void Run(string id)
    {
        var pin = target;
        var owner = app;
        CloseRequested?.Invoke(this, EventArgs.Empty);
        if (pin == null) return;
        switch (id)
        {
            case "copy": pin.Copy(); break;
            case "save": pin.Save(); break;
            case "extract": pin.ExtractText(); break;
            case "recognize": pin.Recognize(); break;
            case "translate": pin.Translate(); break;
            case "copy-translation": pin.CopyTranslation(); break;
            case "compare": pin.CompareTranslation(); break;
            case "pass-through":
                pin.SetPassThrough(true);
                owner?.ScreenshotNotice(Strings.Screenshot_PassThroughOn);
                break;
            case "fold": pin.SetFolded(true); break;
            case "reset": pin.ResetSize(); break;
            case "hide-all": owner?.SetPinsHidden(true); break;
            case "close-all": owner?.CloseAllPins(); break;
            case "close": pin.Close(); break;
        }
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        string? row = selected >= 0 ? (string)items[selected].Tag : null;
        int step = e.Key == VirtualKey.Right ? 1 : -1;
        switch (e.Key)
        {
            case VirtualKey.Down: Move(1); break;
            case VirtualKey.Up: Move(-1); break;
            case VirtualKey.Left or VirtualKey.Right when row == "opacity" && target is { } t:
            {
                int current = Array.IndexOf(Levels, (int)Math.Round(t.Opacity100 * 100));
                t.SetOpacity(Levels[Math.Clamp((current < 0 ? 0 : current) + step, 0, Levels.Length - 1)] / 100.0);
                Refresh();
                break;
            }
            case VirtualKey.Left or VirtualKey.Right when row == "turn" && target is { } t:
                t.Turn(step > 0 ? PinTurn.Right : PinTurn.Left);
                break;
            case VirtualKey.Left or VirtualKey.Right when row == "group" && target is { } t:
            {
                int g = ((t.Group ?? 0) + step + 7) % 7;
                t.SetGroup(g == 0 ? null : g);
                Refresh();
                break;
            }
            case VirtualKey.Enter when row is not null and not "opacity" and not "turn" and not "group": Run(row); break;
            case VirtualKey.Escape: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }

    public void OnShowing(PanelShowContext context) => Select(-1);
    public void OnShown() => Focus(FocusState.Programmatic);
    public void OnHidden()
    {
        Select(-1);
        if (target != null) target.MenuOpen = false;
        target = null;
    }
}
