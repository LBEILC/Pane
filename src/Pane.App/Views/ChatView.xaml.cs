using Pane.Localization;
// AI 对话窗口逻辑（设计负责人）。照原型 prototype/launcher.html「二级：AI 对话窗口」：
// 用户消息右侧气泡，AI 回答左侧正文（Markdown 和公式，见 Controls/Markdown.cs），逐字流出；往上翻就不再自动滚到底；回答下方复制，最后一条可「重新回答」。
// 生成中发送键变成停止键；Esc 先停止、再清空输入（不关窗口）；Ctrl+N 新对话；Ctrl+W 关。只保留当前这次对话，关窗口即清空。
// 识别图片（162，issue 37）：同一个视图的图片模式（ImageMode，宿主另开一个窗口 SecondaryId.Image）。左栏图片；输入框上方一排动作小片，
// 点一下发一条消息（气泡写动作名，发给模型的是提示词）；第一条用户消息带上图片，之后照常多轮。打开时自动跑上次用的动作。
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views.Controls;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Pane.Views;

public sealed partial class ChatView : UserControl, ISecondaryView, IDisposable
{
    sealed class Message(AiChatRole role, string text)
    {
        public AiChatRole Role { get; } = role;
        public string Text { get; set; } = text;
        public bool Live, Stopped;
        public string? Error;
        public (string Button, string Section)? Guide;   // Pane 云 AI 的引导按钮（PANE-35）：点数不足、停用了 Pane 云、没登录
        public string? Prompt;   // 识别图片的动作：发给模型的提示词（气泡里显示的是动作名 Text）
        public FrameworkElement? Element;
    }

    readonly IAiService ai;
    readonly ISelectionActions output;
    readonly Pane.Settings.SettingsStore? store;   // 识别图片的自定义动作、上次用的动作
    readonly List<Message> messages = [];
    CancellationTokenSource? running;
    string? modelId;
    string? modelName;
    bool topmost;

    public ChatView(IAiService ai, ISelectionActions output, Pane.Settings.SettingsStore? store = null)
    {
        this.ai = ai;
        this.output = output;
        this.store = store;
        InitializeComponent();
        Controls.PaneCaret.Attach(Input);
        KeyHints.Fill(Hints, [(["Enter"], Strings.Ai_Chat_Send), (["Shift", "+", "Enter"], Strings.Ai_Chat_NewLine), (["Esc"], Strings.Ai_Chat_StopOrClear)], HintLabelProto, KbdProto);
        Hints.Children.Add(new TextBlock { Text = Strings.Ai_Chat_SessionOnly, VerticalAlignment = VerticalAlignment.Center, FontFamily = HintLabelProto.FontFamily, FontSize = HintLabelProto.FontSize, Foreground = HintLabelProto.Foreground });
        PreviewKeyDown += OnKeyDown;
        PointerPressed += (_, e) => { if (ModelMenu.Visibility == Visibility.Visible && !IsInside(e.OriginalSource, ModelMenu) && !IsInside(e.OriginalSource, ModelButton)) ModelMenu.Visibility = Visibility.Collapsed; };
        // 流式回答每 50 毫秒最多重排一次（整段按 Markdown 重排）
        refresh = DispatcherQueue.CreateTimer();
        refresh.Interval = TimeSpan.FromMilliseconds(50);
        refresh.IsRepeating = false;
        refreshTick = (_, _) => { if (pending is { } m) Refresh(m); };
        refresh.Tick += refreshTick;
        // 跟随底部：用户往上滚（滚轮、触摸板）就不再自动滚到底；滚回底部恢复
        wheel = (_, e) => { if (e.GetCurrentPoint(ChatScroller).Properties.MouseWheelDelta > 0) Unfollow(); };
        ChatScroller.AddHandler(PointerWheelChangedEvent, wheel, handledEventsToo: true);
        ChatScroller.DirectManipulationStarted += (_, _) => Unfollow();
        JumpText.Text = Strings.Ai_Card_JumpToLatest;
        Render();
        SetBusy(false);
    }

    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer refresh;
    readonly Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object> refreshTick;
    readonly PointerEventHandler wheel;
    Message? pending;

    /// <summary>
    /// 打开（或复用）窗口时宿主调用。history：从启动器 AI 卡片「继续对话」带过来的一问一答（替换当前对话）；
    /// question：直接发出的问题（启动器「问 AI」按 Tab）。
    /// </summary>
    public void Open(string? question, IReadOnlyList<AiChatMessage>? history)
    {
        UpdateModel();
        if (history is { Count: > 0 })
        {
            Stop();
            messages.Clear();
            foreach (var m in history) messages.Add(new Message(m.Role, m.Text));
            Render();
        }
        if (!string.IsNullOrWhiteSpace(question)) Ask(question);
    }

    /// <summary>超级面板「问 AI」：选中的文字放进输入框（不发出），光标放在后面等你写问题。</summary>
    public void SetDraft(string text)
    {
        UpdateModel();
        Input.Text = text.TrimEnd() + "\n\n";
        Input.SelectionStart = Input.Text.Length;
    }

    // ---------------- ISecondaryView ----------------

    public Size PreferredSize => ImageMode ? new(960, 620) : new(780, 620);
    public Size MinimumSize => ImageMode ? new(760, 460) : new(520, 420);
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public event EventHandler<bool>? TopmostChanged;
    public UIElement? DragRegion => Head;
    public void OnShowing(PanelShowContext context) { }
    public void OnShown() => Input.Focus(FocusState.Programmatic);
    public void OnHidden() => Stop();

    // 永久销毁时由宿主调用（GlassPanel.Dispose，055 起能力停用、二级窗口关闭都会销毁视图）。
    // 不能只靠 Unloaded：内容岛直接释放时它不一定来。退订常驻对象的事件、停计时器、取消任务、释放附着的合成视觉
    public void Dispose()
    {
        Stop();
        refresh.Stop();
        refresh.Tick -= refreshTick;   // 计时器不参与 XAML 引用跟踪，不退订会把整个视图留住
        ChatScroller.RemoveHandler(PointerWheelChangedEvent, wheel);
    }

    void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    void OnPin(object sender, RoutedEventArgs e)
    {
        topmost = !topmost;
        PinIcon.IsFilled = topmost;
        ToolTipService.SetToolTip(PinButton, topmost ? Strings.Common_AlwaysOnTopEnabled : Strings.Common_AlwaysOnTop);
        TopmostChanged?.Invoke(this, topmost);
    }

    // ---------------- 模型 ----------------

    void UpdateModel()
    {
        modelName ??= ai.CurrentModelName;
        ModelText.Text = ai.Status == AiStatus.NotConfigured ? Strings.Ai_NotConfiguredShort : modelName ?? Strings.Ai_Chat_Model;
    }

    async void OnModel(object sender, RoutedEventArgs e)
    {
        if (ModelMenu.Visibility == Visibility.Visible) { ModelMenu.Visibility = Visibility.Collapsed; return; }
        if (ai.Status == AiStatus.NotConfigured) return;
        ModelList.Children.Clear();
        ModelList.Children.Add(MenuNote(Strings.Ai_Chat_LoadingModels));
        // 菜单贴着模型按钮的左边（图片模式下按钮前面多了来源小字）
        ModelMenu.Margin = new Thickness(ModelButton.TransformToVisual((UIElement)ModelMenu.Parent).TransformPoint(new Point(0, 0)).X, -6, 0, 0);
        ModelMenu.Visibility = Visibility.Visible;
        IReadOnlyList<AiModel> models;
        try { models = await ai.ListModelsAsync(CancellationToken.None); }
        catch (Exception ex) { ModelList.Children.Clear(); ModelList.Children.Add(MenuNote(string.Format(Strings.Ai_Chat_LoadModelsError, App.FailureReason(ex) ?? Strings.Common_UnexpectedProblem))); return; }
        ModelList.Children.Clear();
        var current = modelId ?? ai.CurrentModelId;
        foreach (var m in models.Take(30))
        {
            bool on = m.Id == current || current is null && m.DisplayName == modelName;
            var row = new Grid { Height = PaneTokens.ControlMd, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = m.DisplayName, VerticalAlignment = VerticalAlignment.Center, FontFamily = BodyProto.FontFamily, FontSize = 13, Foreground = BodyProto.Foreground, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal });
            if (on) { var check = new PaneIcon { Glyph = "check", Width = 14, Height = 14, Foreground = BodyProto.Foreground, VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(check, 1); row.Children.Add(check); }
            row.PointerEntered += (_, _) => row.Background = HoverProto.Background;
            row.PointerExited += (_, _) => row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            row.Tapped += (_, _) => { modelId = m.Id; modelName = m.DisplayName; ModelText.Text = m.DisplayName; ModelMenu.Visibility = Visibility.Collapsed; Input.Focus(FocusState.Programmatic); };
            ModelList.Children.Add(row);
        }
    }

    TextBlock MenuNote(string text) => new() { Text = text, Margin = new Thickness(10, 6, 10, 6), FontFamily = HintLabelProto.FontFamily, FontSize = 12, Foreground = HintLabelProto.Foreground, TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };

    static bool IsInside(object source, DependencyObject container)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d)) if (d == container) return true;
        return false;
    }

    // ---------------- 发送与生成 ----------------

    bool Busy => running is not null;

    void OnInputChanged(object sender, TextChangedEventArgs e) => SetBusy(Busy);

    void OnSend(object sender, RoutedEventArgs e) { if (Busy) Stop(); else Ask(Input.Text); }

    void OnSuggestion(object sender, RoutedEventArgs e) => Ask((string)((Button)sender).Content);

    void OnNew(object sender, RoutedEventArgs e) => NewChat();

    void NewChat()
    {
        Stop();
        messages.Clear();
        Render();
        Input.Focus(FocusState.Programmatic);
    }

    void Ask(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || Busy) return;
        messages.Add(new Message(AiChatRole.User, text));
        Input.Text = "";
        follow = true;   // 发出新问题时回到底部重新跟随
        _ = Reply();
    }

    async Task Reply()
    {
        // 图片只随第一条用户消息发一次（162）；动作的气泡写动作名，发给模型的是它的提示词
        var history = new List<AiChatMessage>();
        bool imageSent = false;
        foreach (var m in messages.Where(m => m.Error is null))
        {
            IReadOnlyList<string>? images = null;
            if (m.Role == AiChatRole.User && !imageSent) { imageSent = true; if (imagePath is { } p) images = [p]; }
            history.Add(new AiChatMessage(m.Role, m.Prompt ?? m.Text, images));
        }
        var answer = new Message(AiChatRole.Assistant, "") { Live = true };
        messages.Add(answer);
        Render();
        var cts = running = new CancellationTokenSource();
        SetBusy(true);
        try
        {
            if (ai.Status == AiStatus.NotConfigured) throw new AiCredentialException(Strings.Ai_ConfigureInSettings);
            if (ai.Status == AiStatus.CloudUnavailable) throw new AiCloudException(ai.CloudProblem ?? AiCloudProblem.CloudOff);
            await foreach (var piece in ai.ChatAsync(history, modelId, cts.Token))
            {
                if (cts.IsCancellationRequested) break;
                answer.Text += piece;
                pending = answer;
                if (!refresh.IsRunning) refresh.Start();
            }
        }
        catch (OperationCanceledException) { }
        catch (AiCloudException e) { var g = AiCloudGuide.For(e); answer.Error = g.Text; answer.Guide = (g.Button, g.Section); }
        catch (Exception e) { answer.Error = App.FailureReason(e) ?? Strings.Common_TryAgain; }
        finally
        {
            refresh.Stop();
            pending = null;
            answer.Live = false;
            if (cts.IsCancellationRequested && answer.Error is null) answer.Stopped = true;
            if (running == cts) running = null;
            Render();
            SetBusy(Busy);
        }
    }

    void Stop()
    {
        running?.Cancel();
        running = null;
        SetBusy(false);
    }

    void Again()
    {
        if (Busy || messages.Count < 2 || messages[^1].Role != AiChatRole.Assistant) return;
        messages.RemoveAt(messages.Count - 1);
        _ = Reply();
    }

    void SetBusy(bool busy)
    {
        SendIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        StopIcon.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        // 停止键：深浅色反过来（正文色底 + 玻璃色方块），和原型 .send.stop 一样
        SendButton.Background = busy ? StopProto.Background : AccentBrush();
        StopIcon.Background = new SolidColorBrush(ActualTheme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 22, 22, 25) : Microsoft.UI.Colors.White);
        SendButton.IsEnabled = busy || Input.Text.Trim().Length > 0;
        ToolTipService.SetToolTip(SendButton, busy ? Strings.Ai_Chat_StopHint : Strings.Ai_Chat_SendHint);
    }

    Brush? accent;
    Brush AccentBrush() => accent ??= SendButton.Background;

    // ---------------- 渲染 ----------------

    void Render()
    {
        Messages.Children.Clear();
        EmptyState.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            m.Element = m.Role == AiChatRole.User ? UserBubble(m.Text) : AiBlock(m, i == messages.Count - 1);
            Messages.Children.Add(m.Element);
        }
        ScrollToEnd();
    }

    // 生成中只重建这一条
    void Refresh(Message m)
    {
        int i = Messages.Children.IndexOf(m.Element);
        if (i < 0) return;
        m.Element = AiBlock(m, true);
        Messages.Children[i] = m.Element;
        ScrollToEnd();
    }

    void ScrollToEnd()
    {
        UpdateJump();
        if (!follow) return;
        ChatScroller.UpdateLayout();
        ChatScroller.ChangeView(null, ChatScroller.ScrollableHeight, null, true);
    }

    // ---------------- 跟随底部 ----------------

    bool follow = true;

    void Unfollow()
    {
        if (ChatScroller.ScrollableHeight <= 0) return;
        follow = false;
        UpdateJump();
    }

    void OnChatScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!follow && !e.IsIntermediate && ChatScroller.VerticalOffset >= ChatScroller.ScrollableHeight - 2) follow = true;
        UpdateJump();
    }

    void OnJump(object sender, RoutedEventArgs e)
    {
        follow = true;
        UpdateJump();
        ChatScroller.ChangeView(null, ChatScroller.ScrollableHeight, null);
    }

    void UpdateJump() => JumpButton.Visibility = !follow && Busy ? Visibility.Visible : Visibility.Collapsed;

    double ChatWidth => (ActualWidth > 0 ? ActualWidth : PreferredSize.Width) - ImageColumn.Width.Value;

    FrameworkElement UserBubble(string text) => new Border
    {
        HorizontalAlignment = HorizontalAlignment.Right,
        MaxWidth = Math.Max(240, ChatWidth * 0.78 - 44),
        Padding = new Thickness(14, 9, 14, 9),
        CornerRadius = new CornerRadius(16, 16, 4, 16),
        Background = BubbleProto.Background,
        BorderBrush = BubbleProto.BorderBrush,
        BorderThickness = new Thickness(1),
        Child = Body(text, selectable: true),
    };

    FrameworkElement AiBlock(Message m, bool last)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = Math.Max(300, ChatWidth * 0.92 - 44) };
        if (m.Text.Length > 0 || m.Live) foreach (var block in MarkdownRender.Build(m.Text, Md, m.Live ? Caret() : null, out _)) panel.Children.Add(block);
        if (m.Stopped) panel.Children.Add(Note(Strings.Ai_Chat_Stopped, Text3Proto.Foreground));
        if (m.Error is { } error) panel.Children.Add(Note(error, ErrorProto.Foreground));
        if (m.Guide is { } guide)
        {
            var go = new Button { Style = (Style)Application.Current.Resources["PaneTextButton"], Height = PaneTokens.ControlSm, CornerRadius = new CornerRadius(14), Content = guide.Button, Margin = new Thickness(-4, -2, 0, 0) };
            go.Click += (_, _) => AiCloudGuide.Open(guide.Section);
            panel.Children.Add(go);
        }
        if (!m.Live)
        {
            var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(-4, -4, 0, 0) };
            if (m.Text.Length > 0) acts.Children.Add(MiniButton("paste", Strings.Common_Copy, () => _ = output.CopyAsync(m.Text, CancellationToken.None)));
            if (last) acts.Children.Add(MiniButton("refresh", Strings.Ai_Chat_Regenerate, Again));
            if (acts.Children.Count > 0) panel.Children.Add(acts);
        }
        return panel;
    }

    Button MiniButton(string glyph, string tip, Action click)
    {
        var b = new Button { Style = IconButtonProto.Style, Width = PaneTokens.ControlXs, Height = PaneTokens.ControlXs, Content = new PaneIcon { Glyph = glyph, Width = 14, Height = 14 } };
        ToolTipService.SetToolTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    TextBlock Note(string text, Brush brush) => new() { Text = text, FontFamily = BodyProto.FontFamily, FontSize = 13, Foreground = brush, TextWrapping = TextWrapping.Wrap };

    Border Caret() => new() { Width = 7, Height = 15, CornerRadius = new CornerRadius(2), Background = Text3Proto.Foreground, Margin = new Thickness(3, 0, 0, -2) };

    MarkdownStyle? style;
    MarkdownStyle Md => style ??= new MarkdownStyle
    {
        Font = BodyProto.FontFamily,
        Mono = MonoProto.FontFamily,
        MathFont = MathProto.FontFamily,
        Size = BodyProto.FontSize,
        LineHeight = 24,
        Text1 = BodyProto.Foreground,
        Text2 = MonoProto.Foreground,
        Text3 = Text3Proto.Foreground,
        Stroke = CodeProto.BorderBrush,
        CodeFill = CodeProto.Background,
        Accent = (SolidColorBrush)MathProto.Foreground,
    };

    TextBlock Body(string text, bool selectable) => new()
    {
        Text = text, FontFamily = BodyProto.FontFamily, FontSize = BodyProto.FontSize, Foreground = BodyProto.Foreground, LineHeight = 24,
        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = selectable,
    };

    // ---------------- 键盘 ----------------

    static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift);
        switch (e.Key)
        {
            case VirtualKey.Enter when !shift && !ctrl && ReferenceEquals(e.OriginalSource, Input): Ask(Input.Text); break;
            case VirtualKey.Enter when ReferenceEquals(e.OriginalSource, ActionName): if (SaveAction.IsEnabled) SaveEditor(); else ActionPrompt.Focus(FocusState.Programmatic); break;
            case VirtualKey.Escape:
                // 不关窗口：先关模型菜单和动作编辑行，再停止生成，再清空输入
                if (ModelMenu.Visibility == Visibility.Visible) ModelMenu.Visibility = Visibility.Collapsed;
                else if (ActionEditor.Visibility == Visibility.Visible) CloseEditor();
                else if (Busy) Stop();
                else Input.Text = "";
                Input.Focus(FocusState.Programmatic);
                break;
            case VirtualKey.N when ctrl: NewChat(); break;
            case VirtualKey.W when ctrl: CloseRequested?.Invoke(this, EventArgs.Empty); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---------------- 识别图片（162） ----------------

    /// <summary>图片模式：宿主建窗口时设（SecondaryId.Image），决定窗口大小；界面在 <see cref="OpenImage"/> 里切过去。</summary>
    public bool ImageMode { get; set; }   // 不能用 init：XAML 生成的类型信息要给公开属性写赋值
    string? imagePath;
    ImageAction? editing;

    sealed record ImageAction(string Id, string Name, string Prompt, bool Custom);

    // 内置两个（提示词是界面资源，跟界面语言）+ 用户加的
    List<ImageAction> ImageActionList() =>
    [
        new("ocr", Strings.Image_Ocr, Strings.Image_OcrPrompt, false),
        new("describe", Strings.Image_Describe, Strings.Image_DescribePrompt, false),
        .. (store?.Current.Ai.ImageActions ?? []).Select(a => new ImageAction(a.Id, a.Name, a.Prompt, true)),
    ];

    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };

    /// <summary>剪贴板条目里能拿去识别的图片：图片条目的完整图片，或复制的文件里第一张图片；没有为 null。</summary>
    public static string? ImagePathOf(ClipEntry e) => e.Kind switch
    {
        ClipKind.Image => e.ContentPath is { } p && System.IO.File.Exists(p) ? p : null,
        ClipKind.Files when e.Thumbnail is not null => e.Files?.FirstOrDefault(f => ImageExtensions.Contains(System.IO.Path.GetExtension(f)) && System.IO.File.Exists(f)),
        _ => null,
    };

    /// <summary>
    /// 打开（或复用）识别图片窗口：换成这张图、清空对话。question 不为空时把它当第一个问题，否则自动跑上次用的动作（第一次是「识别文字」）。
    /// width / height 是原图尺寸（剪贴板条目给的），没有就等图片读出来再写。
    /// </summary>
    public void OpenImage(string path, int? width, int? height, string source, string? question)
    {
        UpdateModel();
        Stop();
        messages.Clear();
        CloseEditor();
        imagePath = path;
        ImageColumn.Width = new GridLength(340);
        ImagePane.Visibility = Visibility.Visible;
        KindIcon.Glyph = "image";
        KindText.Text = Strings.Image_Title;
        SourceText.Text = source;
        SourceText.Visibility = Visibility.Visible;
        Input.PlaceholderText = Strings.Image_QuestionPlaceholder;
        EmptyText.Text = Strings.Image_Empty;
        Suggestions.Visibility = Visibility.Collapsed;
        ImageActions.Visibility = Visibility.Visible;
        PictureSize.Text = width is int w && height is int h ? $"{w} × {h}" : "";
        // 左栏最多 320 宽，按两倍解码就够，不按原图解码省内存
        var bitmap = new BitmapImage { DecodePixelWidth = 640 };
        if (width is null) bitmap.ImageOpened += (_, _) => PictureSize.Text = $"{bitmap.PixelWidth} × {bitmap.PixelHeight}";
        try { bitmap.UriSource = new Uri(path); } catch (UriFormatException) { }
        Picture.Source = bitmap;
        RenderImageActions();
        Render();
        if (!string.IsNullOrWhiteSpace(question)) Ask(question);
        else
        {
            var all = ImageActionList();
            RunImageAction(all.FirstOrDefault(a => a.Id == store?.Current.Ai.LastImageAction) ?? all[0]);
        }
    }

    void RunImageAction(ImageAction a)
    {
        if (Busy) return;
        CloseEditor();
        if (store is { } s && s.Current.Ai.LastImageAction != a.Id) s.Save(s.Current with { Ai = s.Current.Ai with { LastImageAction = a.Id } });
        messages.Add(new Message(AiChatRole.User, a.Name) { Prompt = a.Prompt });
        follow = true;
        _ = Reply();
    }

    void RenderImageActions()
    {
        ImageActions.Children.Clear();
        var all = ImageActionList();
        foreach (var a in all)
        {
            var chip = Chip(a.Name, null);
            ToolTipService.SetToolTip(chip, a.Custom ? a.Prompt + "\n" + Strings.Image_EditTip : a.Prompt);
            chip.Click += (_, _) => RunImageAction(a);
            if (a.Custom) chip.RightTapped += (_, e) => { OpenEditor(a); e.Handled = true; };   // 右键自定义的：展开编辑行（带删除）
            ImageActions.Children.Add(chip);
        }
        if (all.Count(a => a.Custom) < 12)
        {
            var add = Chip(Strings.Image_AddAction, "plus");
            add.Click += (_, _) => OpenEditor(null);
            ImageActions.Children.Add(add);
        }
    }

    Button Chip(string text, string? glyph)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (glyph is not null) content.Children.Add(new PaneIcon { Glyph = glyph, Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center, Foreground = ChipTextProto.Foreground });
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, FontFamily = ChipTextProto.FontFamily, FontSize = ChipTextProto.FontSize, Foreground = ChipTextProto.Foreground });
        return new Button { Style = ChipProto.Style, Height = PaneTokens.ControlSm, CornerRadius = new CornerRadius(14), Content = content };
    }

    void OpenEditor(ImageAction? a)
    {
        editing = a;
        ActionName.Text = a?.Name ?? "";
        ActionPrompt.Text = a?.Prompt ?? "";
        DeleteAction.Visibility = a is null ? Visibility.Collapsed : Visibility.Visible;
        ActionEditor.Visibility = Visibility.Visible;
        UpdateSaveAction();
        ActionName.Focus(FocusState.Programmatic);
    }

    void CloseEditor()
    {
        editing = null;
        ActionEditor.Visibility = Visibility.Collapsed;
    }

    void UpdateSaveAction() => SaveAction.IsEnabled = ActionName.Text.Trim().Length > 0 && ActionPrompt.Text.Trim().Length > 0;
    void OnActionTextChanged(object sender, TextChangedEventArgs e) => UpdateSaveAction();
    void OnCancelAction(object sender, RoutedEventArgs e) { CloseEditor(); Input.Focus(FocusState.Programmatic); }
    void OnSaveAction(object sender, RoutedEventArgs e) => SaveEditor();

    void SaveEditor()
    {
        string name = ActionName.Text.Trim(), prompt = ActionPrompt.Text.Trim();
        if (store is not { } s || name.Length == 0 || prompt.Length == 0) return;
        var list = (s.Current.Ai.ImageActions ?? []).ToList();
        if (editing is { } old) { int i = list.FindIndex(x => x.Id == old.Id); if (i >= 0) list[i] = list[i] with { Name = name, Prompt = prompt }; }
        else if (list.Count < 12) list.Add(new("img-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(), name, prompt));
        s.Save(s.Current with { Ai = s.Current.Ai with { ImageActions = [.. list] } });
        CloseEditor();
        RenderImageActions();
        Input.Focus(FocusState.Programmatic);
    }

    void OnDeleteAction(object sender, RoutedEventArgs e)
    {
        if (store is not { } s || editing is not { } old) return;
        s.Save(s.Current with { Ai = s.Current.Ai with { ImageActions = [.. (s.Current.Ai.ImageActions ?? []).Where(x => x.Id != old.Id)] } });
        CloseEditor();
        RenderImageActions();
        Input.Focus(FocusState.Programmatic);
    }
}
