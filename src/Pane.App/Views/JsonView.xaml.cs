// JSON 工具窗口（设计负责人，2026-12-23，issue 135）。照原型 prototype/json-page.js（docs/design.md「JSON 工具」）。
// 边改边算：停下 200 ms 后更新结果，长文字放到后台算。出错时结果栏写原因、行列和原文片段，输入栏标出那个词。
// 文字处理在 Services/Json/JsonText.cs，全程本机，不联网、不落盘；复制结果后窗口不关。
using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Services.Json;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views;

public sealed partial class JsonView : UserControl, ISecondaryView, IDisposable
{
    const int BackgroundLength = 20_000;   // 超过这么多字符放到后台算
    // 输入框排版很慢：单行太长时自动换行要好几秒，几万行的结果全部排出来也是。前者关掉换行（横向滚动），后者只显示前面一段，复制和替换用完整内容
    const int LongLine = 20_000, ShownLength = 200_000;
    static readonly string[] Modes = ["format", "compact", "escape", "unescape", "tounicode", "fromunicode"];

    readonly ISelectionActions output;
    readonly PaneSegmented modeSeg, indentSeg;
    readonly PaneToggle restoreToggle;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer typing, copied;
    CancellationTokenSource? work;
    ScrollViewer? scroller;
    JsonMode mode;
    string indent;
    bool restore, truncated;
    string text = "";                  // 正在显示的结果对应的输入（换行统一成 \n，位置和输入框一一对应）
    string seen = "", shown = "";      // 最近一次拿去处理的输入；结果栏里现在的文字
    string? result, nested;
    JsonError? error;

    static App Host => (App)Application.Current;

    public JsonView(ISelectionActions output)
    {
        this.output = output;
        InitializeComponent();
        var saved = Host.Store.Current.Json;
        indent = saved.Indent is "4" or "tab" ? saved.Indent : "2";
        restore = saved.RestoreUnicode;
        modeSeg = new PaneSegmented(Modes.Zip([Strings.Json_Format, Strings.Json_Compact, Strings.Json_Escape, Strings.Json_Unescape, Strings.Json_ToUnicode, Strings.Json_FromUnicode]),
            Modes[0], SmallStrongProto, SmallProto, FillProto.Background, FillProto.BorderBrush, equal: false);
        modeSeg.Changed += (_, v) => { mode = (JsonMode)Array.IndexOf(Modes, v); ShowOptions(); Run(); Input.Focus(FocusState.Programmatic); };
        ModeHost.Child = modeSeg;
        indentSeg = new PaneSegmented([("2", Strings.Json_Indent2), ("4", Strings.Json_Indent4), ("tab", Strings.Json_IndentTab)], indent,
            XsStrongProto, SmallProto, FillProto.Background, FillProto.BorderBrush, equal: false);
        indentSeg.Changed += (_, v) => { indent = v; Remember(); Run(); };
        IndentHost.Child = indentSeg;
        restoreToggle = new PaneToggle(Strings.Json_Restore, restore, XsStrongProto, SmallProto, FillProto.BorderBrush, HoverProto.Background, SelectedProto.Background, AccentProto.Background);
        restoreToggle.Changed += (_, on) => { restore = on; Remember(); Run(); };
        RestoreHost.Child = restoreToggle;
        PaneCaret.Attach(Input);
        // 粘贴前先关掉换行，粘完再按最长的一行决定：不然贴一长行会先按换行排一遍，卡住窗口
        Input.Paste += (_, _) => { Input.TextWrapping = TextWrapping.NoWrap; DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => FitWrap(Input, Input.Text)); };
        KeyHints.Fill(Foot, [(["Ctrl", "+", "1~6"], Strings.Json_SwitchMode), (["Esc"], Strings.Common_Close)], HintLabelProto, KbdProto);
        typing = DispatcherQueue.CreateTimer(); typing.Interval = TimeSpan.FromMilliseconds(200); typing.IsRepeating = false; typing.Tick += (_, _) => Run();
        copied = DispatcherQueue.CreateTimer(); copied.Interval = TimeSpan.FromMilliseconds(1500); copied.IsRepeating = false; copied.Tick += (_, _) => ShowStatus();
        Input.Loaded += (_, _) => { if (scroller is null && (scroller = Find(Input)) is { } s) s.ViewChanged += (_, _) => DrawMarks(); };
        PreviewKeyDown += OnKeyDown;
        ShowOptions();
        Clear();
    }

    /// <summary>
    /// 换成 <paramref name="content"/>；null = 不带内容，窗口里已有的文字留着。每次都从「格式化」开始，
    /// 不是 JSON、只带 \uXXXX 的文字直接用「Unicode 转中文」。
    /// </summary>
    public void Open(string? content, string? source)
    {
        if (content is null) return;
        SourceText.Text = content.Length > 0 ? source ?? "" : "";
        FitWrap(Input, content);
        Input.Text = content;
        Input.Select(0, 0);
        scroller?.ChangeView(null, 0, null, true);
        SetMode(JsonText.PlainUnicode(content) ? JsonMode.FromUnicode : JsonMode.Format);
        Run();
    }

    void SetMode(JsonMode value) => modeSeg.Pick(Modes[(int)value]);

    void ShowOptions()
    {
        IndentHost.Visibility = mode == JsonMode.Format ? Visibility.Visible : Visibility.Collapsed;
        RestoreHost.Visibility = mode is JsonMode.Format or JsonMode.Compact ? Visibility.Visible : Visibility.Collapsed;
    }

    void Remember()
    {
        try { Host.Store.Save(Host.Store.Current with { Json = new JsonToolSettings(indent, restore) }); } catch { /* 记不住上次的选择不影响这次 */ }
    }

    // ---------------- 处理 ----------------

    void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        var now = Read();
        if (now == seen) return;   // 代码换的文字已经处理过了（这个事件晚一拍才来）
        FitWrap(Input, now);
        Marks.Children.Clear(); error = null;   // 位置已经对不上了
        typing.Stop(); typing.Start();
    }

    // 输入框内部用 \r 换行；换成 \n，长度不变，位置仍对得上
    string Read() => Input.Text.Replace('\r', '\n');

    static void FitWrap(TextBox box, string value)
    {
        int longest = 0, line = 0;
        foreach (char c in value) if (c is '\n' or '\r') line = 0; else if (++line > longest) longest = line;
        var wrap = longest > LongLine ? TextWrapping.NoWrap : TextWrapping.Wrap;
        if (box.TextWrapping != wrap) box.TextWrapping = wrap;
    }

    async void Run() { try { await Process(); } catch (OperationCanceledException) { } catch (Exception e) { Host.ReportFailure(Strings.Module_Json_Name, e); } }

    async Task Process()
    {
        typing.Stop(); copied.Stop();
        work?.Cancel();
        var cts = work = new CancellationTokenSource();
        var source = seen = Read();
        if (string.IsNullOrWhiteSpace(source)) { text = source; Clear(); return; }
        var (m, r, i) = (mode, restore, indent switch { "4" => "    ", "tab" => "\t", _ => "  " });
        JsonOutcome Work() => JsonText.Run(source, m, i, r, cts.Token);
        var outcome = source.Length <= BackgroundLength ? Work() : await Task.Run(Work, cts.Token);
        if (cts != work) return;
        text = source;
        Show(outcome);
    }

    void Clear()
    {
        result = nested = null; error = null; counts = (0, 0);
        SetOutput("");
        Marks.Children.Clear();
        Output.Visibility = Visibility.Collapsed;
        Note.Visibility = Visibility.Visible;
        NoteTitle.Visibility = Excerpt.Visibility = NoteButton.Visibility = Visibility.Collapsed;
        NoteText.Text = Strings.Json_EmptyResult;
        CountText.Text = "";
        ShowStatus(); UpdateButtons();
    }

    (int Done, int Kept) counts;

    void Show(JsonOutcome o)
    {
        result = o.Text; nested = o.Nested; error = o.Error; counts = (o.Count, o.Kept);
        SetOutput(result ?? "");
        Output.Visibility = result != null ? Visibility.Visible : Visibility.Collapsed;
        Note.Visibility = result == null ? Visibility.Visible : Visibility.Collapsed;
        if (result == null)
        {
            NoteTitle.Visibility = NoteButton.Visibility = Visibility.Visible;
            Excerpt.Visibility = error != null ? Visibility.Visible : Visibility.Collapsed;
            if (error is { } e)
            {
                NoteTitle.Text = Reason(e);
                NoteText.Text = string.Format(Strings.Json_Position, e.Line, e.Column);
                NoteButton.Content = Strings.Json_GoTo;
                ShowExcerpt(e);
            }
            else
            {
                NoteTitle.Text = Strings.Json_Nested;
                NoteText.Text = Strings.Json_NestedDescription;
                NoteButton.Content = mode == JsonMode.Format ? Strings.Json_UnescapeAndFormat : Strings.Json_UnescapeAndCompact;
            }
        }
        CountText.Text = result is { } r ? string.Format(Strings.Json_Count, Characters(text), Characters(r), (r.AsSpan().Count('\n') + 1).ToString("N0", CultureInfo.InvariantCulture))
            : string.Format(Strings.Json_CountInput, Characters(text));
        ShowStatus(); UpdateButtons(); DrawMarks();
    }

    void SetOutput(string value)
    {
        truncated = value.Length > ShownLength;
        if (truncated) value = value[..(char.IsHighSurrogate(value[ShownLength - 1]) ? ShownLength - 1 : ShownLength)];
        if (shown == value) return;
        shown = value;
        FitWrap(Output, value);
        Output.Text = value;
    }

    // 一个 emoji 算一个字符
    static string Characters(string s)
    {
        int n = s.Length;
        for (int i = 1; i < s.Length; i++) if (char.IsLowSurrogate(s[i]) && char.IsHighSurrogate(s[i - 1])) n--;
        return n.ToString("N0", CultureInfo.InvariantCulture);
    }

    void ShowStatus()
    {
        bool json = mode is JsonMode.Format or JsonMode.Compact;
        var (status, bad) = error != null ? (Strings.Json_Invalid, true)
            : result == null ? ("", false)
            : truncated ? (string.Format(Strings.Json_Truncated, ShownLength.ToString("N0", CultureInfo.InvariantCulture)), false)
            : json ? (Strings.Json_Valid, false)
            : counts.Kept > 0 ? (string.Format(Strings.Json_ConvertedKept, counts.Done, counts.Kept), false)
            : counts.Done > 0 ? (string.Format(Strings.Json_Converted, counts.Done), false)
            : (Strings.Json_NothingToConvert, false);
        SetStatus(status, bad ? "warn" : json && result != null ? "check" : null, bad);
    }

    void SetStatus(string value, string? glyph, bool bad = false)
    {
        StatusText.Text = value;
        StatusIcon.Visibility = glyph != null ? Visibility.Visible : Visibility.Collapsed;
        if (glyph != null) StatusIcon.Glyph = glyph;
        StatusIcon.Foreground = bad ? DangerProto.Background : SmallProto.Foreground;
    }

    void UpdateButtons()
    {
        CopyButton.IsEnabled = result is { Length: > 0 };
        UseButton.IsEnabled = result is { Length: > 0 } && result != text && !truncated;   // 几万行放进输入框要几十秒
        ClearButton.IsEnabled = text.Length > 0;
        UseButton.Opacity = UseButton.IsEnabled ? 1 : 0.4;
        ClearButton.Opacity = ClearButton.IsEnabled ? 1 : 0.4;
    }

    // ---------------- 出错处 ----------------

    static string Reason(JsonError e) => string.Format(e.Code switch
    {
        JsonErrorCode.UnclosedString => Strings.Json_Error_UnclosedString,
        JsonErrorCode.ControlChar => Strings.Json_Error_ControlChar,
        JsonErrorCode.BadEscape => Strings.Json_Error_BadEscape,
        JsonErrorCode.Incomplete => Strings.Json_Error_Incomplete,
        JsonErrorCode.MissingComma => Strings.Json_Error_MissingComma,
        JsonErrorCode.MissingColon => Strings.Json_Error_MissingColon,
        JsonErrorCode.TrailingComma => Strings.Json_Error_TrailingComma,
        JsonErrorCode.ExtraComma => Strings.Json_Error_ExtraComma,
        JsonErrorCode.Extra => Strings.Json_Error_Extra,
        JsonErrorCode.Comment => Strings.Json_Error_Comment,
        JsonErrorCode.FullWidth => Strings.Json_Error_FullWidth,
        JsonErrorCode.Unexpected => Strings.Json_Error_Unexpected,
        JsonErrorCode.Mismatch => Strings.Json_Error_Mismatch,
        JsonErrorCode.SingleQuote => Strings.Json_Error_SingleQuote,
        JsonErrorCode.KeyQuote => Strings.Json_Error_KeyQuote,
        JsonErrorCode.BadNumber => Strings.Json_Error_BadNumber,
        JsonErrorCode.BadWord => Strings.Json_Error_BadWord,
        _ => Strings.Json_Error_MissingValue,
    }, e.Argument);

    // 出错处前后各取一小段，连续空白压成一个空格
    void ShowExcerpt(JsonError e)
    {
        int end = Math.Min(text.Length, e.Position + e.Length), from = Math.Max(0, e.Position - 28), to = Math.Min(text.Length, end + 28);
        if (from > 0 && char.IsLowSurrogate(text[from])) from++;
        if (to < text.Length && char.IsLowSurrogate(text[to])) to--;
        var hit = text[e.Position..end];
        ExcerptBefore.Text = (from > 0 ? "…" : "") + Flat(text[from..e.Position]);
        ExcerptHit.Text = string.IsNullOrWhiteSpace(hit) ? "␣" : Flat(hit);
        ExcerptAfter.Text = Flat(text[end..Math.Max(end, to)]) + (to < text.Length ? "…" : "");
    }

    static string Flat(string s)
    {
        var to = new System.Text.StringBuilder(s.Length);
        foreach (char c in s) if (!char.IsWhiteSpace(c)) to.Append(c); else if (to.Length == 0 || to[^1] != ' ') to.Append(' ');
        return to.ToString();
    }

    // 标出出错的词：一行一块淡红底加下划线（折行的词分成几块）
    void DrawMarks()
    {
        Marks.Children.Clear();
        if (error is not { } e || Input.ActualHeight <= 0 || Input.Text.Length < e.Position + e.Length) return;
        var origin = Input.TransformToVisual(Marks).TransformPoint(new Point(0, 0));
        Rect? line = null;
        for (int i = e.Position; i < e.Position + e.Length; i++)
        {
            Rect a = Input.GetRectFromCharacterIndex(i, false), b = Input.GetRectFromCharacterIndex(i, true);
            double width = Math.Abs(b.Top - a.Top) < 1 && b.Left > a.Left ? b.Left - a.Left : 7;
            var r = new Rect(a.Left, a.Top, width, a.Height);
            if (line is { } l && Math.Abs(l.Top - r.Top) < 1) line = new Rect(l.Left, l.Top, Math.Max(l.Width, r.Right - l.Left), l.Height);
            else { Add(line); line = r; }
        }
        Add(line);

        void Add(Rect? rect)
        {
            // 滚到外面的不画，横向只画看得见的一段
            if (rect is not { } r || r.Height <= 0 || r.Bottom > Input.ActualHeight + 1 || r.Top < -1) return;
            double left = Math.Max(0, r.Left), right = Math.Min(Input.ActualWidth, r.Right);
            if (right <= left) return;
            r = new Rect(left, r.Top, right - left, r.Height);
            var danger = ((SolidColorBrush)DangerProto.Background).Color;
            var mark = new Border
            {
                Width = r.Width, Height = r.Height, CornerRadius = new CornerRadius(3, 3, 0, 0), BorderThickness = new Thickness(0, 0, 0, 2), BorderBrush = DangerProto.Background,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x38, danger.R, danger.G, danger.B)),
            };
            // 字符位置从输入框的内边距里面算起
            Canvas.SetLeft(mark, origin.X + Input.Padding.Left + r.Left); Canvas.SetTop(mark, origin.Y + Input.Padding.Top + r.Top);
            Marks.Children.Add(mark);
        }
    }

    void OnInputSized(object sender, SizeChangedEventArgs e) => DispatcherQueue.TryEnqueue(DrawMarks);

    // 选中出错的词并滚到中间
    void GoToError()
    {
        if (error is not { } e) return;
        Input.Focus(FocusState.Programmatic);
        Input.Select(e.Position, e.Length);
        if (scroller is not { } s) return;
        var r = Input.GetRectFromCharacterIndex(e.Position, false);
        s.ChangeView(Input.TextWrapping == TextWrapping.NoWrap ? Math.Max(0, s.HorizontalOffset + r.Left - s.ViewportWidth / 2) : null, Math.Max(0, s.VerticalOffset + r.Top - s.ViewportHeight / 2), null, true);
    }

    static ScrollViewer? Find(DependencyObject root)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer s) return s;
            if (Find(child) is { } found) return found;
        }
        return null;
    }

    // ---------------- 动作 ----------------

    // 当作一次编辑替换全文，Ctrl+Z 能撤销
    void Replace(string value)
    {
        Input.Focus(FocusState.Programmatic);
        FitWrap(Input, value);
        if (value.Length > ShownLength) Input.Text = value;   // 按编辑替换这么长的文字太慢，这时不能撤销
        else { Input.SelectAll(); Input.SelectedText = value; }
        Input.Select(0, 0);
        scroller?.ChangeView(null, 0, null, true);
        Run();
    }

    async void Copy()
    {
        try
        {
            if (typing.IsRunning) await Process();   // 刚改完还没更新就按了复制
            if (result is not { Length: > 0 } value) return;
            // Windows 的文字换行是 CRLF；只换换行，别的字符不动
            await output.CopyAsync(value.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n"), CancellationToken.None);
            if (result != value) return;
            SetStatus(Strings.Json_Copied, "check");
            copied.Stop(); copied.Start();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Host.ReportFailure(Strings.Common_Copy, e); }
    }

    void OnCopy(object sender, RoutedEventArgs e) => Copy();
    void OnClear(object sender, RoutedEventArgs e) => Replace("");
    void OnUseResult(object sender, RoutedEventArgs e) { if (result is { Length: > 0 } value) Replace(value); }
    void OnNoteAction(object sender, RoutedEventArgs e) { if (error != null) GoToError(); else if (nested is { } value) Replace(value); }
    void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control), plain = !Down(VirtualKey.Shift) && !Down(VirtualKey.Menu);
        switch (e.Key)
        {
            case VirtualKey.Enter when ctrl: Copy(); break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number6 when ctrl && plain: SetMode((JsonMode)(e.Key - VirtualKey.Number1)); break;
            case VirtualKey.Escape:
            case VirtualKey.W when ctrl: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------------- ISecondaryView ----------------

    public Size PreferredSize => new(860, 560);
    public Size MinimumSize => new(780, 400);
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? TopmostChanged { add { } remove { } }
    public UIElement? DragRegion => Head;
    public void OnShowing(PanelShowContext context) { }
    public void OnShown() => Input.Focus(FocusState.Programmatic);
    public void OnHidden() => Dispose();
    public void Dispose() { typing.Stop(); copied.Stop(); work?.Cancel(); }
}
