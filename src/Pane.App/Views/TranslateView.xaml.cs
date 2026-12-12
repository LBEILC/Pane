using Pane.Localization;
// 翻译窗口逻辑（设计负责人）。照原型 prototype/launcher.html「二级：翻译窗口」：
// 边打边翻（停手 0.6 秒），Ctrl+Enter 立即翻；原文是中文翻成英文，其余翻成「翻译成」（默认跟设置，设置是自动时为中文）；
// 点「翻译成」临时换目标语言（清空后回到自动）；⇄ 把译文放到左边接着翻。翻译用设置里单独指定的快模型。
// Esc 只清空原文（不关窗口）；Ctrl+W 关。
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views;

public sealed partial class TranslateView : UserControl, ISecondaryView, IDisposable
{
    static readonly (string Code, string Name)[] Langs = Languages.All;
    static string Idle => Strings.Translate_ResultPlaceholder;

    readonly IAiService ai;
    readonly ITranslationService? translator;
    bool attributed;
    readonly ISelectionActions output;
    readonly DispatcherQueueTimerHolder debounce;
    CancellationTokenSource? running;
    string last = "", target = "zh";
    string? manualTarget;
    bool topmost;

    /// <summary>「前往设置」：参数是设置分区（"translate" = 翻译服务的问题，"ai" = AI 服务本身的问题；任务 196）。</summary>
    public event Action<string>? OpenSettings;
    string settingsSection = "ai";

    public TranslateView(IAiService ai, ISelectionActions output)
    {
        this.ai = ai;
        this.output = output;
        InitializeComponent();
        Controls.PaneCaret.Attach(Source);
        debounce = new DispatcherQueueTimerHolder(DispatcherQueue, TimeSpan.FromMilliseconds(600), () => _ = Translate(force: false));
        KeyHints.Fill(Hints, [(["Ctrl", "+", "Enter"], Strings.Translate_TranslateNow), (["Esc"], Strings.Common_Clear)], HintLabelProto, KbdProto);
        PreviewKeyDown += OnKeyDown;
        translator = ((App)Application.Current).Translator;
        if (translator != null) translator.Changed += OnStatusChanged;
        else ai.StatusChanged += OnStatusChanged;
        ShowIdle();
        UpdateModel();
    }

    void OnStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (!attributed) UpdateModel(); });

    /// <summary>选了在线翻译时使用厂商署名与在线错误提示。</summary>
    static ITranslationService? Online => ((App)Application.Current).Translator is { Current.Source: Pane.Settings.TranslationSource.Online } t ? t : null;

    /// <summary>
    /// 对照阅读（PANE-47，贴图原位译文）：原文和已有的译文一起放进来，不重新请求；编辑原文后才按当前服务重新翻译。
    /// <paramref name="provider"/>：那次实际的服务名，写在底部署名处。
    /// </summary>
    public void Open(string text, string translated, string? provider)
    {
        running?.Cancel();
        running = null;
        manualTarget = null;
        last = text;
        Source.Text = text;
        Source.SelectionStart = text.Length;
        debounce.Stop();
        target = AutoTarget(last);
        FromText.Text = string.Format(Strings.Translate_DetectedLanguage, (object?)(Detect(last)));
        ToText.Text = NameOf(target);
        ActionButton.Visibility = Visibility.Collapsed;
        Out.Text = translated;
        Out.Foreground = TextProto.Foreground;
        StateText.Text = "";
        attributed = provider is { Length: > 0 };
        if (provider is { Length: > 0 }) ModelText.Text = string.Format(Strings.Translate_ProviderHint, provider);
        else UpdateModel();
    }

    /// <summary>打开（或复用）窗口时宿主调用：带上要翻译的文字，立即翻。</summary>
    public void Open(string? text)
    {
        UpdateModel();
        if (text is null) return;
        manualTarget = null;
        Source.Text = text;
        Source.SelectionStart = text.Length;
        _ = Translate(force: true);
    }

    // ---------------- ISecondaryView ----------------

    public Size PreferredSize => new(760, 460);
    public Size MinimumSize => new(560, 340);
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? TopmostChanged;
    public UIElement? DragRegion => Head;
    public void OnShowing(PanelShowContext context) { }
    public void OnShown() => Source.Focus(FocusState.Programmatic);
    public void OnHidden() => running?.Cancel();

    // 永久销毁时由宿主调用（GlassPanel.Dispose，055 起能力停用、二级窗口关闭都会销毁视图）。
    // 不能只靠 Unloaded：内容岛直接释放时它不一定来。退订常驻对象的事件、停计时器、取消任务、释放附着的合成视觉
    public void Dispose() { if (translator != null) translator.Changed -= OnStatusChanged; running?.Cancel(); debounce.Dispose(); ai.StatusChanged -= OnStatusChanged; }

    void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    void OnPin(object sender, RoutedEventArgs e)
    {
        topmost = !topmost;
        PinIcon.IsFilled = topmost;
        ToolTipService.SetToolTip(PinButton, topmost ? Strings.Common_AlwaysOnTopEnabled : Strings.Common_AlwaysOnTop);
        TopmostChanged?.Invoke(this, topmost);
    }

    // 选了 AI 翻译而「AI」能力停用（翻译是独立能力，任务 196）
    static bool AiOff => !Pane.Views.ModuleGate.On(ModuleIds.Ai) || !((App)Application.Current).Store.Current.Ai.Enabled;

    void UpdateModel() => ModelText.Text = Online is { } online
        ? string.Format(Strings.Translate_ProviderHint, online.Current.Name)
        : AiOff ? string.Format(Strings.Module_NotEnabled, "AI")
        : ai.Status == AiStatus.NotConfigured || ai.TranslationModelName is null
        ? Strings.Translate_NotConfigured
        : string.Format(Strings.Translate_ModelHint, (object?)(ai.TranslationModelName));

    // ---------------- 翻译 ----------------

    void OnSourceChanged(object sender, TextChangedEventArgs e)
    {
        CountText.Text = string.Format(Strings.Translate_CharacterCount, (object?)(Source.Text.Length));
        if (Source.Text.Trim().Length == 0) { manualTarget = null; debounce.Stop(); _ = Translate(force: false); }
        else debounce.Restart();
    }

    static string Detect(string s) => Languages.Detect(s);
    static string NameOf(string code) => Languages.NameOf(code);
    string AutoTarget(string text) => Languages.AutoTarget(text, ((App)Application.Current).Store.Current.Ai.TranslateTarget);

    async Task Translate(bool force)
    {
        debounce.Stop();
        var text = Source.Text;
        if (!force && text == last) return;
        last = text;
        attributed = false;
        running?.Cancel();
        if (string.IsNullOrWhiteSpace(text)) { FromText.Text = Strings.Translate_AutoDetect; ToText.Text = NameOf(AutoTarget("")); ShowIdle(); return; }

        target = manualTarget ?? AutoTarget(text);
        FromText.Text = string.Format(Strings.Translate_DetectedLanguage, (object?)(Detect(text)));
        ToText.Text = NameOf(target);
        ActionButton.Visibility = Visibility.Collapsed;
        UpdateModel();
        settingsSection = "translate";
        if (Online is { } online) { await TranslateOnline(online, text); return; }
        if (AiOff) { ShowMessage(Strings.Translation_AiDisabled, MessageAction.Settings); return; }   // 去「翻译」分区启用 AI 或改用在线翻译
        settingsSection = "ai";
        if (ai.Status == AiStatus.NotConfigured)
        {
            ShowMessage(Strings.Translate_ConfigureHint, MessageAction.Settings);
            return;
        }
        if (AiCloudGuide.ForStatus(ai) is { } guide) { ShowGuide(guide); return; }   // 选了 Pane 云 AI 但停用了 Pane 云 / 没登录（PANE-35）

        var cts = running = new CancellationTokenSource();
        Out.Text = "";
        Out.Foreground = TextProto.Foreground;
        StateText.Text = Strings.Translate_Translating;
        try
        {
            if (translator == null) return;
            await foreach (var piece in translator.TranslateTextAsync(text, target, cts.Token))
            {
                if (cts.IsCancellationRequested) return;
                Out.Text += piece;
            }
            if (cts == running) { StateText.Text = ""; attributed = true; }
        }
        catch (OperationCanceledException) { if (cts == running) { StateText.Text = ""; last = ""; } }
        catch (AiCloudException e) { if (cts == running) ShowGuide(AiCloudGuide.For(e)); }
        catch (AiSignInRequiredException e) { if (cts == running) ShowMessage(e.Message, MessageAction.Settings); }
        catch (AiCredentialException e) { if (cts == running) ShowMessage(e.Message, MessageAction.Settings); }
        catch (Exception e) { if (cts == running) ShowMessage(App.FailureReason(e) ?? Strings.Translate_Failed, MessageAction.Retry); }
    }

    // 在线翻译（PANE-47）：一次返回整段（不伪造逐字）；失败按类别给前往设置或重试
    async Task TranslateOnline(ITranslationService online, string text)
    {
        if (online.Status == TranslationStatus.NotConfigured) { ShowMessage(Strings.Translation_NotConfigured, MessageAction.Settings); return; }
        var cts = running = new CancellationTokenSource();
        Out.Text = "";
        Out.Foreground = TextProto.Foreground;
        StateText.Text = Strings.Translate_Translating;
        try
        {
            await foreach (var piece in online.TranslateTextAsync(text, target, cts.Token))
            {
                if (cts.IsCancellationRequested) return;
                Out.Text += piece;
            }
            if (cts == running) { StateText.Text = ""; attributed = true; }
        }
        catch (OperationCanceledException) { if (cts == running) { StateText.Text = ""; last = ""; } }
        catch (TranslationException e) when (cts == running)
        {
            ShowMessage(Pane.Views.Screenshot.TranslationText.Message(e),
                e.Problem is TranslationProblem.NotConfigured or TranslationProblem.Credential ? MessageAction.Settings : MessageAction.Retry);
        }
        catch (Exception e) { if (cts == running) ShowMessage(App.FailureReason(e) ?? Strings.Translate_Failed, MessageAction.Retry); }
    }

    void ShowIdle()
    {
        Out.Text = Idle;
        Out.Foreground = IdleProto.Foreground;
        StateText.Text = "";
        ActionButton.Visibility = Visibility.Collapsed;
    }

    enum MessageAction { Settings, Retry, Guide }
    MessageAction messageAction;
    string guideSection = "ai";

    // Pane 云 AI 的引导（PANE-35）：说明 + 直达按钮（前往充值 / 前往设置 / 前往登录；充值暂不开放时点数不足也是前往设置，见 AiCloudGuide.RechargeEnabled）
    void ShowGuide((string Text, string Button, string Section) guide)
    {
        ShowMessage(guide.Text, MessageAction.Guide);
        guideSection = guide.Section;
        ActionButton.Content = guide.Button;
    }

    void ShowMessage(string message, MessageAction action)
    {
        Out.Text = message;
        Out.Foreground = IdleProto.Foreground;
        StateText.Text = "";
        messageAction = action;
        ActionButton.Content = action == MessageAction.Settings ? Strings.Common_GoToSettings : Strings.Common_Retry;
        ActionButton.Visibility = Visibility.Visible;
    }

    bool HasResult => Out.Foreground == TextProto.Foreground && Out.Text.Length > 0;

    void OnAction(object sender, RoutedEventArgs e)
    {
        if (messageAction == MessageAction.Guide && guideSection != "ai") AiCloudGuide.Open(guideSection);
        else if (messageAction == MessageAction.Guide) OpenSettings?.Invoke("ai");
        else if (messageAction == MessageAction.Settings) OpenSettings?.Invoke(settingsSection);
        else _ = Translate(force: true);
    }

    void OnClear(object sender, RoutedEventArgs e) { Source.Text = ""; Source.Focus(FocusState.Programmatic); }

    void OnCopy(object sender, RoutedEventArgs e)
    {
        if (!HasResult) { StateText.Text = Strings.Translate_NoResult; return; }
        _ = output.CopyAsync(Out.Text, CancellationToken.None);
        StateText.Text = Strings.Translate_Copied;
    }

    // 换目标语言：按列表轮换，跳过和原文相同的语言；只对这段文字生效，清空后回到自动
    void OnTarget(object sender, RoutedEventArgs e)
    {
        int i = Array.FindIndex(Langs, l => l.Code == target);
        var from = Detect(Source.Text);
        for (int k = 1; k <= Langs.Length; k++)
        {
            var next = Langs[(i + k) % Langs.Length];
            if (next.Name != from) { manualTarget = next.Code; break; }
        }
        _ = Translate(force: true);
        Source.Focus(FocusState.Programmatic);
    }

    // 对调：译文放到左边，目标换成原来的语言（原文是中文就回到中文）
    void OnSwap(object sender, RoutedEventArgs e)
    {
        if (!HasResult) return;
        var from = Detect(Source.Text);
        manualTarget = Langs.FirstOrDefault(l => l.Name == from).Code;
        var text = Out.Text;
        Source.Text = text;
        Source.SelectionStart = text.Length;
        _ = Translate(force: true);
        Source.Focus(FocusState.Programmatic);
    }

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.Enter when ctrl: _ = Translate(force: true); break;
            case VirtualKey.Escape: if (Source.Text.Length > 0) Source.Text = ""; Source.Focus(FocusState.Programmatic); break;   // 不关窗口
            case VirtualKey.W when ctrl: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }
}
