// 贴图的原位译文（设计负责人，2026-12-09，PANE-47，issue 118，任务 196，docs/design.md「在线翻译与原位译文」，原型 prototype/screenshot.html 的「原位译文」）。
// 只用于静态图片贴图：本机识别带坐标的文字块 → 只把文字按块交给翻译服务 → 按块在原位置排版覆盖。
// - 覆盖层放在图片上面的 Viewbox 里，坐标就是原图物理像素，贴图缩放时跟着缩；原图始终保留，随时切回（胶囊上的「原图」、按住空格、右键菜单）。
// - 背景：Solid / Gradient 用采样色填平后写字；Complex（照片、纹理）用半透明卡片覆盖，不假装擦干净。
// - 字号：从原行距推算起始字号，二分缩小到「原字号的 70%、且不小于 10 DIP」；还排不下就用最小字号截断，计入「未完整显示」，悬停看全文。
// - 竖排、单块翻译失败：不覆盖，留原图并描一圈虚线，计入「未完整显示」；整图倾斜或 AI 块数对不上：不覆盖，直接改开翻译窗口对照阅读。
// - 胶囊（右上角，固定 DIP 大小）：识别中 / 翻译中 / 结果（译文 ｜ 原图、对照阅读、未完整显示数、服务商署名）/ 失败（原因 + 重试或前往设置）。
//   悬停或选中贴图时展开，平时收成一个只写服务商的小标签（署名要求：译文显示时服务商名称始终可见）。
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Controls;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

namespace Pane.Views.Screenshot;

/// <summary>贴图原位译文的状态。None = 没有译文层；Recognizing / Translating = 进行中；Shown = 有结果（显示译文或原图看 <see cref="PinTranslation.ShowingOriginal"/>）；Failed = 失败，胶囊给原因。</summary>
public enum PinTranslateState { None, Recognizing, Translating, Shown, Failed }

internal sealed class PinTranslation
{
    /// <summary>最小可读字号（DIP）。再小就截断、计入「未完整显示」。</summary>
    const double MinReadable = 10, MinRatio = 0.7, LineSpacing = 1.3, AngleLimit = 3;

    readonly App app;
    readonly ScreenshotImage image;
    readonly double dpi;
    readonly Canvas layer;
    readonly Border capsule;
    readonly StackPanel bar;
    CancellationTokenSource? running;
    OcrLayout? layout;
    TranslationBatchResult? result;
    readonly Dictionary<int, string> translated = [];
    int incomplete;
    bool original, peek, expanded;
    (string Text, string? Button, Action? Act)? failure;

    /// <summary>覆盖层（放在图片上面，和图片一起缩放）。</summary>
    internal UIElement Layer { get; }
    /// <summary>右上角的胶囊（不缩放）。</summary>
    internal UIElement Chrome => capsule;
    internal PinTranslateState State { get; private set; }
    internal bool ShowingOriginal => original;
    /// <summary>贴图正在显示译文（复制、保存据此给合成后的图）。</summary>
    internal bool ShowingTranslation => State == PinTranslateState.Shown && !original && !peek;

    internal PinTranslation(App app, ScreenshotImage image, double dpi)
    {
        this.app = app;
        this.image = image;
        this.dpi = dpi;
        layer = new Canvas { Width = image.Width, Height = image.Height };
        Layer = new Viewbox { Stretch = Stretch.Fill, Child = layer, Opacity = 0, OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) } };
        bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        capsule = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6),
            MinHeight = 26, CornerRadius = new CornerRadius(13), Padding = new Thickness(4, 2, 4, 2),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0x1C, 0x1C, 0x20)),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Child = bar, OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) },
        };
    }

    // ---------------- 流程 ----------------

    internal async void Start()
    {
        running?.Cancel();
        var cts = running = new CancellationTokenSource();
        translated.Clear();
        layer.Children.Clear();
        Layer.Opacity = 0;
        failure = null;
        original = false;
        State = PinTranslateState.Recognizing;
        Refresh();
        try
        {
            if (app.LayoutRecognizer is not { } recognizer || app.Translator is not { } translator) { Fallback(null); return; }
            var found = await recognizer.RecognizeLayoutAsync(new OcrRequest(image, app.Store.Current.Screenshot.OcrOptions.Engine), cts.Token);
            if (cts != running) return;
            layout = found;
            switch (found.Result.Outcome)
            {
                case OcrOutcome.Unavailable:
                    Fail(app.OcrModels is { State.Installed: false } ? Strings.Ocr_UnavailableDownload : Strings.Screenshot_TextUnavailable, null, null);
                    return;
                case OcrOutcome.NoText:
                    app.ScreenshotNotice(Strings.Screenshot_NoText);
                    Remove();
                    return;
            }
            // 整图倾斜、大半是竖排：原位排不了，直接对照阅读（识别出的全文交给翻译窗口）
            if (found.Blocks.Count == 0 || found.Angle is { } angle && Math.Abs(angle) > AngleLimit || found.Blocks.Count(b => b.Vertical) * 2 > found.Blocks.Count)
            {
                Fallback(found.Result.Text);
                return;
            }
            State = PinTranslateState.Translating;
            Refresh();
            var items = found.Blocks.Where(b => !b.Vertical).Select(b => new TranslationItem(b.Id, b.Text)).ToList();
            var target = Languages.AutoTarget(found.Result.Text, app.Store.Current.Ai.TranslateTarget);
            var done = await translator.TranslateBlocksAsync(new TranslationRequest(items, target, null, TranslationContext.Pin), cts.Token);
            if (cts != running) return;
            result = done;
            foreach (var item in done.Items) if (item.Text is { Length: > 0 } t) translated[item.Id] = t;
            Paint(found, done);
            State = PinTranslateState.Shown;
            Layer.Opacity = 1;
            Refresh();
        }
        catch (OperationCanceledException) { if (cts == running) Remove(); }
        catch (TranslationException e) when (e.Problem == TranslationProblem.Mismatch) { if (cts == running) Fallback(layout?.Result.Text); }
        catch (Exception e) { if (cts == running) Fail(e); }
    }

    /// <summary>原位排不了：改开翻译窗口（带识别出的全文），去掉覆盖层，提示一句。</summary>
    void Fallback(string? text)
    {
        if (text is { Length: > 0 }) app.ShowTranslate(text);
        app.ScreenshotNotice(Strings.Pin_TranslateFallback);
        Remove();
    }

    void Fail(Exception e)
    {
        switch (e)
        {
            case TranslationException t:
                var message = TranslationText.Message(t);
                // 翻译服务的配置在「翻译」分区（任务 196 起独立）；AI 服务本身的问题（AiCredentialException 等）仍去「AI」
                if (t.Problem is TranslationProblem.NotConfigured or TranslationProblem.Credential or TranslationProblem.AiDisabled) Fail(message, Strings.Common_GoToSettings, () => app.OpenSettings("translate"));
                else if (t.Problem is TranslationProblem.RateLimited or TranslationProblem.Network or TranslationProblem.Other) Fail(message, Strings.Common_Retry, Start);
                else Fail(message, null, null);
                break;
            case AiCloudException c:
                var guide = AiCloudGuide.For(c);
                Fail(guide.Text, guide.Button, () => AiCloudGuide.Open(guide.Section));
                break;
            case AiCredentialException or AiSignInRequiredException:
                Fail(e.Message, Strings.Common_GoToSettings, () => app.OpenSettings("ai"));
                break;
            default:
                Fail(App.FailureReason(e) ?? Strings.Translate_Failed, Strings.Common_Retry, Start);
                break;
        }
    }

    void Fail(string text, string? button, Action? act)
    {
        failure = (text, button, act);
        State = PinTranslateState.Failed;
        Layer.Opacity = 0;
        Refresh();
    }

    /// <summary>去掉整个译文层（失败后关闭、未识别到文字、贴图旋转）。</summary>
    internal void Remove()
    {
        running?.Cancel();
        running = null;
        layer.Children.Clear();
        Layer.Opacity = 0;
        State = PinTranslateState.None;
        Refresh();
    }

    internal void Cancel() => running?.Cancel();

    // ---------------- 切换与对照 ----------------

    internal void SetOriginal(bool on)
    {
        if (State != PinTranslateState.Shown || original == on) return;
        original = on;
        Apply();
        Refresh();
    }

    /// <summary>按住空格临时看原图，松开回到译文。</summary>
    internal void Peek(bool on)
    {
        if (State != PinTranslateState.Shown || peek == on) return;
        peek = on;
        Apply();
    }

    void Apply() => Layer.Opacity = ShowingTranslation ? 1 : 0;

    /// <summary>贴图悬停 / 选中时胶囊展开，否则收成署名小标签。</summary>
    internal void SetExpanded(bool on)
    {
        if (expanded == on) return;
        expanded = on;
        Refresh();
    }

    /// <summary>译文全文：按阅读顺序，每块一行；没译出来的块用原文。</summary>
    internal string TranslatedText => layout is null ? "" : string.Join('\n', layout.Blocks.Select(b => translated.GetValueOrDefault(b.Id, b.Text)));

    /// <summary>对照阅读：翻译窗口左边是识别出的原文，右边直接放这次的译文（不重新请求，编辑原文后才重新翻译）。</summary>
    internal void Compare()
    {
        if (layout is null) return;
        app.ShowTranslate(string.Join('\n', layout.Blocks.Select(b => b.Text)), TranslatedText, result?.Provider.Name);
    }

    /// <summary>复制、保存用：显示译文时把覆盖层按原图尺寸合成进去，否则原样返回。</summary>
    internal async Task<ScreenshotImage> ComposeAsync(ScreenshotImage source)
    {
        if (!ShowingTranslation) return source;
        try
        {
            var target = new RenderTargetBitmap();
            await target.RenderAsync(Layer, source.Width, source.Height);
            var buffer = await target.GetPixelsAsync();
            var over = buffer.ToArray();
            int ow = target.PixelWidth, oh = target.PixelHeight;
            if (ow <= 0 || oh <= 0) return source;
            var bytes = (byte[])source.Pixels.Clone();
            for (int y = 0; y < source.Height; y++)
            {
                int sy = Math.Min(oh - 1, y * oh / source.Height);
                for (int x = 0; x < source.Width; x++)
                {
                    int sx = Math.Min(ow - 1, x * ow / source.Width);
                    int o = (sy * ow + sx) * 4, d = (y * source.Width + x) * 4;
                    int a = over[o + 3];
                    if (a == 0) continue;
                    // 预乘 alpha 叠加：结果 = 上层 + 下层 × (1 - a)
                    for (int c = 0; c < 3; c++) bytes[d + c] = (byte)Math.Min(255, over[o + c] + bytes[d + c] * (255 - a) / 255);
                }
            }
            return source with { Pixels = bytes };
        }
        catch (Exception) { return source; }
    }

    // ---------------- 排版 ----------------

    void Paint(OcrLayout found, TranslationBatchResult done)
    {
        layer.Children.Clear();
        incomplete = 0;
        var problems = done.Items.Where(i => i.Problem != null).ToDictionary(i => i.Id, i => i.Problem!.Value);
        // 比中位行距高出 40% 的块当标题，用半粗
        var heights = found.Blocks.Select(b => b.LineHeight).Order().ToList();
        double median = heights.Count > 0 ? heights[heights.Count / 2] : 0;
        foreach (var block in found.Blocks)
        {
            if (block.Vertical) { Mark(block, Strings.Pin_TranslateVertical); continue; }
            if (!translated.TryGetValue(block.Id, out var text))
            {
                Mark(block, string.Format(Strings.Pin_TranslateBlockFailed, problems.TryGetValue(block.Id, out var p) ? TranslationText.Message(p) : Strings.Translate_Failed));
                continue;
            }
            Place(block, text, block.LineHeight >= median * 1.4);
        }
    }

    void Place(OcrBlock block, string text, bool heading)
    {
        double pad = Math.Max(2, Math.Round(block.LineHeight * 0.15));
        var r = Inflate(block.Bounds, pad);
        bool complex = block.Backdrop == OcrBackdrop.Complex;
        var bg = complex ? (Luma(block.Background) > 0.5 ? 0xF7F7F8u : 0x232428u) : block.Background;
        var fg = complex ? (Luma(block.Background) > 0.5 ? 0x141418u : 0xF2F2F5u) : Contrast(block.Foreground, bg) >= 3 ? block.Foreground : Luma(bg) > 0.5 ? 0x1B1B1Bu : 0xF5F5F5u;

        double scale = dpi, start = Math.Max(1, block.LineHeight / 1.35), min = Math.Min(start, Math.Max(start * MinRatio, MinReadable * scale));
        double inner = Math.Max(1, r.Width - (complex ? 2 * pad : 0));
        var tb = new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.WrapWholeWords, FontFamily = (FontFamily)Application.Current.Resources["PaneFontUi"],
            FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal, Foreground = new SolidColorBrush(Color(fg, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = false,
            TextAlignment = block.Align switch { OcrAlign.Center => TextAlignment.Center, OcrAlign.Right => TextAlignment.Right, _ => TextAlignment.Left },
            HorizontalAlignment = block.Align switch { OcrAlign.Center => HorizontalAlignment.Center, OcrAlign.Right => HorizontalAlignment.Right, _ => HorizontalAlignment.Left },
        };
        bool Fits(double size)
        {
            tb.FontSize = size;
            tb.LineHeight = size * LineSpacing;
            tb.Measure(new Size(inner, double.PositiveInfinity));
            return tb.DesiredSize.Height <= r.Height + 0.5 && tb.DesiredSize.Width <= inner + 0.5;
        }
        double size = start;
        if (!Fits(start))
        {
            // 二分：找能放下的最大字号
            double lo = min, hi = start;
            if (Fits(lo))
            {
                for (int i = 0; i < 8; i++) { double mid = (lo + hi) / 2; if (Fits(mid)) lo = mid; else hi = mid; }
                size = lo;
            }
            else
            {
                // 最小字号也放不下：截断，悬停看全文
                size = min;
                tb.TextTrimming = TextTrimming.CharacterEllipsis;
                tb.MaxLines = Math.Max(1, (int)Math.Floor(r.Height / (min * LineSpacing)));
                incomplete++;
                ToolTipService.SetToolTip(tb, string.Format(Strings.Pin_TranslateFullTip, text, block.Text));
            }
        }
        tb.FontSize = size;
        tb.LineHeight = size * LineSpacing;
        tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;

        // 渐变背景：按两端采样色线性填，色差比单色小
        Brush fill = block is { Backdrop: OcrBackdrop.Gradient, Gradient: { } g }
            ? new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = g.Vertical ? new Point(0, 1) : new Point(1, 0),
                GradientStops = { new GradientStop { Color = Color(g.Start, 0xFF), Offset = 0 }, new GradientStop { Color = Color(g.End, 0xFF), Offset = 1 } },
            }
            : new SolidColorBrush(Color(bg, 0xFF));
        var box = new Border
        {
            Width = r.Width, Height = r.Height, Child = tb, CornerRadius = new CornerRadius(complex ? Math.Max(4, pad * 1.5) : pad),
            Background = fill,
            Padding = new Thickness(complex ? pad : 0, 0, complex ? pad : 0, 0),
        };
        if (complex)
        {
            box.BorderBrush = new SolidColorBrush(Luma(bg) > 0.5 ? Windows.UI.Color.FromArgb(0x1F, 0, 0, 0) : Windows.UI.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            box.BorderThickness = new Thickness(Math.Max(1, scale));
        }
        if (ToolTipService.GetToolTip(tb) is null) ToolTipService.SetToolTip(box, string.Format(Strings.Pin_TranslateOriginalTip, block.Text));
        Canvas.SetLeft(box, r.X);
        Canvas.SetTop(box, r.Y);
        layer.Children.Add(box);
    }

    /// <summary>没覆盖的块：原图照常露出，外面描一圈主题色虚线，悬停说明原因。</summary>
    void Mark(OcrBlock block, string why)
    {
        incomplete++;
        double pad = Math.Max(2, Math.Round(block.LineHeight * 0.15));
        var r = Inflate(block.Bounds, pad);
        var accent = ((SolidColorBrush)Application.Current.Resources["PaneAccentBrush"]).Color;
        var mark = new Rectangle
        {
            Width = r.Width, Height = r.Height, RadiusX = pad, RadiusY = pad, StrokeThickness = 1.5 * dpi, StrokeDashArray = [3, 2],
            Stroke = new SolidColorBrush(accent), Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x01, 0, 0, 0)),
        };
        ToolTipService.SetToolTip(mark, why);
        Canvas.SetLeft(mark, r.X);
        Canvas.SetTop(mark, r.Y);
        layer.Children.Add(mark);
    }

    ScreenRect Inflate(ScreenRect b, double pad)
    {
        int p = (int)Math.Round(pad);
        int x = Math.Max(0, b.X - p), y = Math.Max(0, b.Y - p);
        return new(x, y, Math.Min(image.Width, b.X + b.Width + p) - x, Math.Min(image.Height, b.Y + b.Height + p) - y);
    }

    static Windows.UI.Color Color(uint rgb, byte a) => Windows.UI.Color.FromArgb(a, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    static double Luma(uint rgb)
    {
        static double C(uint v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * C(rgb >> 16 & 0xFF) + 0.7152 * C(rgb >> 8 & 0xFF) + 0.0722 * C(rgb & 0xFF);
    }

    static double Contrast(uint a, uint b)
    {
        double la = Luma(a), lb = Luma(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // ---------------- 胶囊 ----------------

    static readonly SolidColorBrush White = new(Microsoft.UI.Colors.White), Muted = new(Windows.UI.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
        Hover = new(Windows.UI.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), On = new(Windows.UI.Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)), None = new(Microsoft.UI.Colors.Transparent),
        Warn = new(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xC2, 0x5C));

    void Refresh()
    {
        bar.Children.Clear();
        capsule.Opacity = State == PinTranslateState.None ? 0 : 1;
        capsule.IsHitTestVisible = State != PinTranslateState.None;
        switch (State)
        {
            case PinTranslateState.Recognizing or PinTranslateState.Translating:
                bar.Children.Add(new ProgressRing { Width = 12, Height = 12, MinWidth = 12, MinHeight = 12, IsActive = true, Foreground = White, Margin = new Thickness(6, 0, 2, 0) });
                bar.Children.Add(Label(State == PinTranslateState.Recognizing ? Strings.Ocr_Recognizing : Strings.Translate_Translating, White, new Thickness(2, 0, 8, 0)));
                break;
            case PinTranslateState.Failed when failure is { } f:
                bar.Children.Add(Icon("warn", Warn, new Thickness(6, 0, 2, 0)));
                bar.Children.Add(Label(f.Text, White, new Thickness(2, 0, 4, 0)));
                if (f.Button is { } b && f.Act is { } act) bar.Children.Add(TextButton(b, act));
                bar.Children.Add(IconButton("close", Strings.Common_Close, Remove));
                break;
            case PinTranslateState.Shown when !expanded:
                // 收起：只留署名（服务商名称），不挡内容
                bar.Children.Add(Icon("translate", Muted, new Thickness(6, 0, 2, 0)));
                bar.Children.Add(Label(result?.Provider.Name ?? "", Muted, new Thickness(2, 0, 8, 0)));
                if (incomplete > 0) bar.Children.Add(Icon("warn", Warn, new Thickness(0, 0, 6, 0)));
                break;
            case PinTranslateState.Shown:
                bar.Children.Add(Toggle(Strings.Pin_TranslateShowTranslation, !original, () => SetOriginal(false), null));
                bar.Children.Add(Toggle(Strings.Pin_TranslateShowOriginal, original, () => SetOriginal(true), Strings.Pin_TranslatePeekTip));
                bar.Children.Add(Divider());
                if (incomplete > 0) bar.Children.Add(TextButton(string.Format(Strings.Pin_TranslateIncomplete, incomplete), Compare, "warn"));
                bar.Children.Add(IconButton("compare", Strings.Pin_TranslateCompare, Compare));
                bar.Children.Add(IconButton("copy", Strings.Pin_TranslateCopy, () => CopyRequested?.Invoke()));
                var by = Label(result?.Provider.Name ?? "", Muted, new Thickness(4, 0, 8, 0));
                ToolTipService.SetToolTip(by, string.Format(Strings.Pin_TranslateBy, result?.Provider.Name));
                bar.Children.Add(by);
                break;
        }
    }

    /// <summary>胶囊上的「复制译文」：由贴图转给 App（复制文字并提示）。</summary>
    internal event Action? CopyRequested;

    static TextBlock Label(string text, Brush brush, Thickness margin) => new()
    {
        Text = text, FontSize = 12, LineHeight = 16, Foreground = brush, Margin = margin, VerticalAlignment = VerticalAlignment.Center,
        FontFamily = (FontFamily)Application.Current.Resources["PaneFontUi"], TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260,
    };

    static PaneIcon Icon(string glyph, Brush brush, Thickness margin) => new() { Glyph = glyph, Width = 13, Height = 13, Foreground = brush, Margin = margin, VerticalAlignment = VerticalAlignment.Center };

    static Border Divider() => new() { Width = 1, Height = 14, Margin = new Thickness(4, 0, 4, 0), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center };

    static Border Pressable(UIElement child, Action act, Brush rest, Thickness padding)
    {
        var b = new Border { Child = child, Background = rest, CornerRadius = new CornerRadius(10), Padding = padding, MinHeight = 20, VerticalAlignment = VerticalAlignment.Center };
        b.PointerEntered += (_, _) => { if (rest == None) b.Background = Hover; };
        b.PointerExited += (_, _) => b.Background = rest;
        // 胶囊上的点击不能变成拖动贴图：按下就标成已处理
        b.PointerPressed += (_, e) => e.Handled = true;
        b.Tapped += (_, e) => { e.Handled = true; act(); };
        b.DoubleTapped += (_, e) => e.Handled = true;
        return b;
    }

    static Border Toggle(string text, bool on, Action act, string? tip)
    {
        var b = Pressable(Label(text, on ? White : Muted, new Thickness(0)), act, on ? On : None, new Thickness(8, 1, 8, 1));
        if (tip != null) ToolTipService.SetToolTip(b, tip);
        return b;
    }

    static Border TextButton(string text, Action act, string? glyph = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (glyph != null) row.Children.Add(Icon(glyph, Warn, new Thickness(0)));
        row.Children.Add(Label(text, glyph != null ? Warn : White, new Thickness(0)));
        return Pressable(row, act, None, new Thickness(8, 1, 8, 1));
    }

    static Border IconButton(string glyph, string tip, Action act)
    {
        var b = Pressable(Icon(glyph, White, new Thickness(0)), act, None, new Thickness(5, 3, 5, 3));
        ToolTipService.SetToolTip(b, tip);
        return b;
    }
}

/// <summary>翻译失败的文案（贴图胶囊、翻译窗口、设置页测试结果共用）。</summary>
internal static class TranslationText
{
    internal static string Message(TranslationProblem problem) => problem switch
    {
        TranslationProblem.NotConfigured => Strings.Translation_NotConfigured,
        TranslationProblem.Credential => Strings.Translation_Credential,
        TranslationProblem.Quota => Strings.Translation_Quota,
        TranslationProblem.RateLimited => Strings.Translation_RateLimited,
        TranslationProblem.Network => Strings.Translation_Network,
        TranslationProblem.Unsupported => Strings.Translation_Unsupported,
        TranslationProblem.TooLong => Strings.Translation_TooLong,
        TranslationProblem.Mismatch => Strings.Translation_Mismatch,
        TranslationProblem.AiDisabled => Strings.Translation_AiDisabled,
        _ => Strings.Translate_Failed,
    };

    /// <summary>带补充原因和错误码：「API Key 无效或已停用，请检查翻译设置（401）」。</summary>
    internal static string Message(TranslationException e)
    {
        var text = e.Problem == TranslationProblem.Other && e.Detail is { Length: > 0 } detail ? detail : Message(e.Problem);
        return e.Code is { Length: > 0 } code ? string.Format(Strings.Translation_WithCode, text, code) : text;
    }
}
