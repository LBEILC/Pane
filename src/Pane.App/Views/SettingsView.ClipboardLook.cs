// 设置窗口：剪贴板的「外观」和「标签」两组（设计负责人，2026-11-23）。docs/design.md「剪贴板操作列表、富文本、标签、编辑、高度」，原型 prototype/settings.html#clipboard。
// 外观：按键提示三档（默认收起为按钮）、宽度三档（拖动面板左右边缘可自由调宽，issue 124）、高度随内容 / 固定（拖动面板边缘改，这里显示当前值和恢复默认；PANE-24 剪贴板二期）。
// 标签：改名（输入框，回车或离开时保存）、色点（无 + 6 个低饱和色，选中的外面一圈主题色环）、删除（只去掉标签，不删内容）；
// 最后一行「新建标签」（2026-12-10，同 198 备忘录的「新建标签」，NewTagRow 两处共用，备忘录那边原来的 NewMemoTagRow 并进来了）。
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Clipboard;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Pane.Views;

public sealed partial class SettingsView
{
    string? tagError;

    void RenderClipboardLook(ClipboardSettings c)
    {
        var hints = Seg([("Always", Strings.Settings_Clipboard_HintsAlways), ("Button", Strings.Settings_Clipboard_HintsButton), ("Off", Strings.Settings_Clipboard_HintsOff)],
            c.KeyHints.ToString(), v => SaveClipboard(x => x with { KeyHints = Enum.Parse<ClipKeyHints>(v) }));
        // 剪贴板二期（PANE-24）：宽度三档；高度「随内容 / 固定」，拖面板上下边缘改的是固定高度，随内容时是最高高度
        // issue 124：拖动面板左右边缘调出来的自定义宽度存在 PanelWidth；点档位、点恢复默认都把它归零，档位立刻生效
        var width = Seg([("Compact", Strings.Settings_Launcher_WidthCompact), ("Standard", Strings.Settings_Launcher_WidthStandard), ("Wide", Strings.Settings_Launcher_WidthWide)],
            c.Width.ToString(), v => { SaveClipboard(x => x with { Width = Enum.Parse<ClipWidth>(v), PanelWidth = 0 }); Later(); });
        var widthControls = new List<FrameworkElement> { width };
        if (c.PanelWidth > 0) widthControls.Add(IconButton("undo", Strings.Common_ResetDefaults, () => { SaveClipboard(x => x with { PanelWidth = 0 }); Render(); }));
        var widthRow = Row(Strings.Settings_Clipboard_Width, string.Format(Strings.Settings_Clipboard_WidthDescription, (object?)c.EffectiveWidth()), widthControls);
        double h = c.PanelHeight > 0 ? Math.Round(c.PanelHeight) : 640;
        var fit = c.HeightMode == ClipHeightMode.Fit;
        var mode = Seg([("Fit", Strings.Settings_Clipboard_HeightFit), ("Fixed", Strings.Settings_Clipboard_HeightFixed)], c.HeightMode.ToString(),
            v => { SaveClipboard(x => x with { HeightMode = Enum.Parse<ClipHeightMode>(v) }); Later(); });
        var heightControls = new List<FrameworkElement> { mode };
        if (c.PanelHeight > 0) heightControls.Add(IconButton("undo", Strings.Common_ResetDefaults, () => { SaveClipboard(x => x with { PanelHeight = 0 }); Render(); }));
        var heightRow = Row(Strings.Settings_Clipboard_PanelHeight, string.Format(fit ? Strings.Settings_Clipboard_HeightFitDescription : Strings.Settings_Clipboard_HeightFixedDescription, (object?)h), heightControls);
        Group(Strings.Settings_Appearance, Row(Strings.Settings_Clipboard_KeyHints, Strings.Settings_Clipboard_KeyHintsDescription, hints), widthRow, heightRow);
    }

    void RenderClipboardTags()
    {
        var history = app.ClipboardHistory;
        var tags = history.Tags();
        var counts = history.Snapshot().SelectMany(e => e.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var rows = new List<FrameworkElement>();
        if (tagError != null) rows.Add(Row(Strings.Settings_Clipboard_Tags, null, Status(false, tagError)));
        foreach (var t in tags)
        {
            var name = t.Name;
            var box = Field(name, 150);
            box.Text = name;
            void Commit()
            {
                var v = box.Text.Trim();
                if (v == name) return;
                if (v.Length == 0) { tagError = Strings.Settings_Clipboard_TagInvalid; Later(0); return; }
                try { history.UpdateTag(name, v, t.Color); tagError = null; }
                catch (ArgumentException e) { tagError = e.Message; }
                Later(0);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
            var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i <= 6; i++)
            {
                int? color = i == 0 ? null : i;
                dots.Children.Add(TagDotButton(color, t.Color == color, () =>
                {
                    try { history.UpdateTag(name, name, color); tagError = null; } catch (ArgumentException e) { tagError = e.Message; }
                    Later(0);
                }));
            }
            var field = Wrap(box);
            field.HorizontalAlignment = HorizontalAlignment.Left;
            rows.Add(Appear("cliptag:" + name, ListRow(TagLead(t.Color), field, string.Format(Strings.Clipboard_TagCount, counts.GetValueOrDefault(name)), false,
                dots, IconButton("trash", Strings.Common_Delete, () => { history.DeleteTag(name); tagError = null; Render(); }))));
        }
        // 「新建标签」代替原来没有标签时的「尚无标签」一行（同备忘录）
        rows.Add(NewTagRow("cliptag", tags.Select(t => t.Name), (n, color) => history.CreateTag(n, color), e => tagError = e));
        // 演示预览 PANE_DESIGN_REVEAL=cliptag：每一下新建一个演示标签（看新标签长出来）
        designToggles["cliptag"] = () =>
        {
            int n = 1;
            while (history.Tags().Any(t => t.Name == "演示" + n)) n++;   // 不翻译：演示数据
            try { history.CreateTag("演示" + n, n % 6 + 1); appearing.Add("cliptag:演示" + n); } catch (Exception) { }   // 不翻译：演示数据
            Render();
        };
        Group(Strings.Settings_Clipboard_Tags, rows.ToArray(), Strings.Settings_Clipboard_TagsNote);
    }

    // 「新建标签」那一行选中的色点和打了一半的名字，按标签组分开（cliptag 剪贴板、memotag 备忘录）。null = 无
    readonly Dictionary<string, int?> newTagColors = [];
    readonly Dictionary<string, string> newTagNames = [];

    // 「新建标签」一行（2026-12-10，样式、文案同 198 备忘录：加号图标格、名字框（占位「标签名」）、说明「新建标签」、色点 + 无、「添加」）。
    // Enter 同点「添加」；名字为空提示「请输入标签名」、和已有的重名（不分大小写）提示「已有同名标签」，不新建；提示显示在组顶（setError）。
    // 添加后名字清空、色点回到「无」，新标签在这一行上面长出来（Appear，id = scope:名字）。
    // 选色点只换色点那一格，不整页重建（免得打了一半的名字丢掉）。create：存储的新建方法，名字不合规时抛 ArgumentException（Message 给用户看）
    FrameworkElement NewTagRow(string scope, IEnumerable<string> names, Action<string, int?> create, Action<string?> setError)
    {
        var box = Field(Strings.Settings_Memo_TagPlaceholder, 150);
        box.Text = newTagNames.GetValueOrDefault(scope) ?? "";   // 提示重名、为空后整页重建：打的名字留着
        box.TextChanged += (_, _) => newTagNames[scope] = box.Text;
        void Add()
        {
            var v = box.Text.Trim();
            string? error = v.Length == 0 ? Strings.Settings_Clipboard_TagInvalid
                : names.Any(n => string.Equals(n, v, StringComparison.OrdinalIgnoreCase)) ? Strings.Settings_Clipboard_TagRenameFailed
                : null;
            if (error == null)
            {
                try { create(v, newTagColors.GetValueOrDefault(scope)); newTagColors.Remove(scope); newTagNames.Remove(scope); appearing.Add(scope + ":" + v); }
                catch (ArgumentException e) { error = e.Message; }
                catch (NotSupportedException) { error = Strings.SuperPanel_ActionNotReady; }   // 存储还没实现新建（交给工程）
            }
            setError(error);
            Render();
        }
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Add(); e.Handled = true; } };
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        void Dots()
        {
            dots.Children.Clear();
            for (int i = 0; i <= 6; i++)
            {
                int? color = i == 0 ? null : i;
                dots.Children.Add(TagDotButton(color, newTagColors.GetValueOrDefault(scope) == color, () => { newTagColors[scope] = color; Dots(); }));
            }
        }
        Dots();
        var field = Wrap(box);
        field.HorizontalAlignment = HorizontalAlignment.Left;
        return ListRow(TagLead(null, "plus"), field, Strings.Settings_Memo_NewTag, false, dots, Button(Strings.Common_Add, null, Add));
    }

    // 色点按钮：20 见方；「无」是一圈细描边的空心圆；选中的外面隔 2 再套一圈 2 的主题色环（同「选中式小标签」用主题色描边）
    Border TagDotButton(int? color, bool selected, Action pick)
    {
        var fill = TagColors.Dot(color);
        var inner = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = fill, BorderBrush = fill is null ? IconProto.Foreground : null, BorderThickness = new Thickness(fill is null ? 1 : 0) };
        var ring = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(2), Child = inner,
            BorderBrush = selected ? (Brush)Application.Current.Resources["PaneAccentBrush"] : null, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ToolTipService.SetToolTip(ring, color is null ? Strings.Settings_Clipboard_TagNoColor : $"{Strings.Settings_Clipboard_TagColor} {color}");
        ring.Tapped += (_, _) => pick();
        return ring;
    }
}
