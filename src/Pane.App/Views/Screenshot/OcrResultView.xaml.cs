// 提取文字窗口逻辑（设计负责人，2026-12-07，PANE-46，issue 117，任务 190）。docs/design.md「离线文字识别」。
// 截图工具条、图片贴图菜单的「提取文字」打开：先显示「正在识别文字…」，识别完把全文放进可改的输入框。
// 不受 AI 开关影响（AI 停用、没账号、断网都能用）；「识别图片」「翻译」两个按钮只在 AI 开着时出，点了才走 AI。
// 底栏写实际用的引擎：离线增强模型带版本；改用系统自带时写原因（黄色），没下载离线模型时给「下载增强模型」入口。
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views.Screenshot;

public sealed partial class OcrResultView : UserControl, ISecondaryView, IDisposable
{
    readonly App app;
    readonly ISelectionActions output;
    CancellationTokenSource? running;
    ScreenshotImage? image;
    Func<ScreenshotImage, CancellationToken, Task<OcrRecognitionResult>>? recognize;
    bool topmost, copied;

    enum Act { None, Retry, Download, Settings }
    Act messageAction, engineAction;

    public OcrResultView(App app, ISelectionActions output)
    {
        this.app = app;
        this.output = output;
        InitializeComponent();
        PaneCaret.Attach(Result);
        KeyHints.Fill(Hints, [(["Ctrl", "+", "Enter"], Strings.Common_Copy)], HintLabelProto, KbdProto);
        PreviewKeyDown += OnKeyDown;
        UpdateButtons();
    }

    /// <summary>
    /// 打开（或复用）窗口时宿主调：换成新图片并识别。<paramref name="run"/> 由宿主给（按设置选引擎；演示模式用假数据），
    /// 再次打开时取消上一次。<paramref name="source"/> 是来源小字（来自截图）。
    /// </summary>
    public async void Open(ScreenshotImage picture, string source, Func<ScreenshotImage, CancellationToken, Task<OcrRecognitionResult>> run)
    {
        running?.Cancel();
        var cts = running = new CancellationTokenSource();
        image = picture;
        recognize = run;
        SourceText.Text = source;
        Result.Text = "";
        ShowMessage(Strings.Ocr_Recognizing, Act.None);
        SetEngine(null);
        try
        {
            var result = await run(picture, cts.Token);
            if (!cts.IsCancellationRequested && cts == running) Show(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!cts.IsCancellationRequested && cts == running) ShowMessage(App.FailureReason(e) ?? Strings.Ocr_Unavailable, Act.Retry); }
        finally { if (running == cts) running = null; cts.Dispose(); }
    }

    // ---------------- ISecondaryView ----------------

    public Size PreferredSize => new(620, 440);
    public Size MinimumSize => new(460, 320);
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? TopmostChanged;
    public UIElement? DragRegion => Head;
    public void OnShowing(PanelShowContext context) { }
    public void OnShown() { if (Result.Visibility == Visibility.Visible) Result.Focus(FocusState.Programmatic); }
    public void OnHidden() => running?.Cancel();

    // 永久销毁时宿主调（关窗口、截图能力停用）：取消识别、放掉图片
    public void Dispose() { running?.Cancel(); image = null; recognize = null; }

    void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    void OnPin(object sender, RoutedEventArgs e)
    {
        topmost = !topmost;
        PinIcon.IsFilled = topmost;
        ToolTipService.SetToolTip(PinButton, topmost ? Strings.Common_AlwaysOnTopEnabled : Strings.Common_AlwaysOnTop);
        TopmostChanged?.Invoke(this, topmost);
    }

    // ---------------- 结果 ----------------

    void Show(OcrRecognitionResult result)
    {
        SetEngine(result);
        switch (result.Outcome)
        {
            case OcrOutcome.Text:
                Message.Visibility = Visibility.Collapsed;
                Result.Visibility = Visibility.Visible;
                Result.Text = result.Text;
                Result.SelectionStart = 0;
                Result.Focus(FocusState.Programmatic);
                break;
            case OcrOutcome.NoText:
                ShowMessage(Strings.Screenshot_NoText, Act.None);
                break;
            default:
                // 两个引擎都不能用：模型服务在、还没装时引导下载；否则给原因和「重试」
                if (app.OcrModels is { } models && !models.State.Installed) ShowMessage(Strings.Ocr_UnavailableDownload, Act.Download);
                else ShowMessage(result.Detail ?? Strings.Ocr_Unavailable, Act.Retry);
                break;
        }
        UpdateButtons();
    }

    void ShowMessage(string text, Act action)
    {
        Result.Visibility = Visibility.Collapsed;
        Message.Visibility = Visibility.Visible;
        MessageText.Text = text;
        messageAction = action;
        MessageButton.Visibility = action == Act.None ? Visibility.Collapsed : Visibility.Visible;
        MessageButton.Content = action switch { Act.Download => Strings.Ocr_DownloadModel, Act.Settings => Strings.Common_GoToSettings, _ => Strings.Common_Retry };
        UpdateButtons();
    }

    /// <summary>底栏：实际用的引擎和回落原因。null = 识别中（先空着）。</summary>
    void SetEngine(OcrRecognitionResult? result)
    {
        engineAction = Act.None;
        EngineIcon.Visibility = Visibility.Collapsed;
        EngineText.Foreground = Text3Proto.Foreground;
        if (result is null) { EngineText.Text = Strings.Ocr_LocalOnly; EngineButton.Visibility = Visibility.Collapsed; return; }
        string engine = result.Engine == OcrEngineKind.Offline
            ? string.Format(Strings.Ocr_EngineOffline, result.EngineVersion ?? "")
            : Strings.Ocr_EngineSystem;
        string? warn = result.Fallback switch
        {
            OcrFallback.Damaged => Strings.Ocr_FallbackDamaged,
            OcrFallback.Missing => Strings.Ocr_FallbackMissing,
            OcrFallback.Busy => Strings.Ocr_FallbackBusy,
            OcrFallback.Failed => result.Detail is { Length: > 0 } why ? string.Format(Strings.Ocr_FallbackFailedReason, why) : Strings.Ocr_FallbackFailed,
            _ => null,
        };
        if (warn != null)
        {
            EngineIcon.Glyph = "warn";
            EngineIcon.Foreground = WarnProto.Foreground;
            EngineIcon.Visibility = Visibility.Visible;
            EngineText.Text = warn;
            engineAction = result.Fallback == OcrFallback.Busy ? Act.None : Act.Settings;
        }
        else
        {
            EngineText.Text = engine + " · " + Strings.Ocr_LocalOnly;
            // 还没下载离线模型（这个构建有离线能力时）：给一个下载入口，不当成问题
            if (result.Fallback == OcrFallback.NotInstalled && app.OcrModels != null) engineAction = Act.Download;
        }
        EngineButton.Visibility = engineAction == Act.None ? Visibility.Collapsed : Visibility.Visible;
        EngineButton.Content = engineAction == Act.Download ? Strings.Ocr_DownloadModel : Strings.Common_GoToSettings;
    }

    string Text => Result.Visibility == Visibility.Visible ? Result.Text : "";

    void UpdateButtons()
    {
        bool ai = app.ScreenshotAiOn, has = !string.IsNullOrWhiteSpace(Text);
        AiButton.Visibility = ai && image != null ? Visibility.Visible : Visibility.Collapsed;
        TranslateButton.Visibility = app.ScreenshotTranslateOn ? Visibility.Visible : Visibility.Collapsed;   // 归「翻译」能力（任务 196）
        TranslateButton.IsEnabled = has;
        CopyButton.IsEnabled = has;
        if (!copied) CountText.Text = has ? string.Format(Strings.Translate_CharacterCount, Text.Length) : "";
    }

    void OnResultChanged(object sender, TextChangedEventArgs e) { copied = false; UpdateButtons(); }

    // ---------------- 动作 ----------------

    async void Copy()
    {
        var text = Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            await output.CopyAsync(text, CancellationToken.None);
            if (Text != text) return;
            copied = true;
            CountText.Text = Strings.Screenshot_TextCopied;
        }
        catch (Exception e) { app.ReportFailure(Strings.Common_Copy, e); }
    }

    void OnCopy(object sender, RoutedEventArgs e) => Copy();

    // 翻译：把（可能改过的）文字交给翻译窗口，同截图「翻译」
    void OnTranslate(object sender, RoutedEventArgs e) { if (Text.Length > 0) app.ShowTranslate(Text); }

    // 识别图片：用户明确要 AI 看图（描述、提问），才把这张图交给视觉模型
    void OnAskAi(object sender, RoutedEventArgs e) { if (image is { } picture) _ = app.RecognizeScreenshot(picture); }

    void OnMessageAction(object sender, RoutedEventArgs e) => Do(messageAction);
    void OnEngineAction(object sender, RoutedEventArgs e) => Do(engineAction);

    void Do(Act action)
    {
        switch (action)
        {
            case Act.Retry when image is { } picture && recognize is { } run: Open(picture, SourceText.Text, run); break;
            case Act.Download or Act.Settings: app.OpenSettings("screenshot"); break;
        }
    }

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.Enter when ctrl: Copy(); break;
            case VirtualKey.Escape:
            case VirtualKey.W when ctrl: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }
}
