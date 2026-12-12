// 贴图进阶的界面接线（设计负责人，2026-12-02，PANE-28，docs/design.md「贴图进阶」，原型 prototype/screenshot.html）：
// 所有贴图（普通贴图 ScreenshotPinView、实时窗口贴图 ILivePin）登记在这里，集中做隐藏 / 显示全部、分组显隐、关闭全部、
// 恢复关闭的贴图（最近关掉的一批，只在内存里留 10 分钟）、取消全部穿透；另有延时截图倒计时、翻译、复制文字、保存动图。
// 热键、托盘菜单都调这里；宿主（App.Screenshot.cs，工程）只负责把服务的事件接到 On… 这几个方法上（任务 174 / 175）。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Clipboard;
using Pane.Views.Screenshot;

namespace Pane;

public sealed partial class App
{
    readonly List<IPinTarget> pinTargets = [];
    readonly HashSet<int> hiddenPinGroups = [];
    bool pinsHidden;
    /// <summary>最近关掉的一批贴图（单张关闭或「关闭全部」），10 分钟后清掉。</summary>
    List<PinMemo>? closedPins;
    List<PinMemo>? closingBatch;
    DispatcherTimer? closedPinsTimer;
    static readonly TimeSpan ClosedPinsKeep = TimeSpan.FromMinutes(10);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForSystem();

    /// <summary>AI 能力开着（识别图片入口）。</summary>
    internal bool ScreenshotAiOn => Modules is not { } m || m.IsActive(ModuleIds.Ai);
    /// <summary>「翻译」能力开着（截图工具条、贴图右键、提取文字结果里的「翻译」；2026-12-09 起与 AI 分开，任务 196）。</summary>
    internal bool ScreenshotTranslateOn => Modules is not { } m || m.IsActive(ModuleIds.Translation);

    internal int PinCount => pinTargets.Count;
    internal bool PinsHidden => pinsHidden && pinTargets.Count > 0;
    internal bool CanRestorePins => closedPins is { Count: > 0 };
    internal bool AnyPinPassThrough => pinTargets.Any(p => p.PassThrough);
    /// <summary>托盘里列的分组：现有贴图用到的标签色（1～6，从小到大）和这一组是不是显示着。</summary>
    internal IReadOnlyList<(int Group, bool Shown)> PinGroups =>
        pinTargets.Select(p => p.Group).OfType<int>().Distinct().Order().Select(g => (g, !hiddenPinGroups.Contains(g))).ToList();
    /// <summary>托盘「隐藏 / 显示全部贴图」等能不能用（宿主实现 IPinWindowHost 以前为 false）。</summary>
    internal bool CanManagePins => pinTargets.Any(p => p.CanManage);

    // ---------------- 登记 ----------------

    internal void RegisterPin(IPinTarget pin)
    {
        pinTargets.Add(pin);
        // 隐藏着全部贴图时又贴了一张：全部显示出来（不然新贴的这张也看不见）
        if (pinsHidden) SetPinsHidden(false);
        else ApplyPinHidden(pin);
    }

    internal void PinGone(IPinTarget pin) => pinTargets.Remove(pin);

    /// <summary>分组、穿透变了：按分组显隐重新判断这一张。</summary>
    internal void PinsChanged(IPinTarget pin) => ApplyPinHidden(pin);

    void ApplyPinHidden(IPinTarget pin) => pin.SetHidden(pinsHidden || pin.Group is { } g && hiddenPinGroups.Contains(g));

    /// <summary>贴图要关了（普通贴图，实时贴图不进恢复）：记进「恢复关闭的贴图」。「关闭全部」时攒成一批。</summary>
    internal void PinClosing(IPinTarget pin, PinMemo memo)
    {
        if (closingBatch != null) { closingBatch.Add(memo); return; }
        KeepClosed([memo]);
    }

    void KeepClosed(List<PinMemo> batch)
    {
        if (batch.Count == 0) return;
        closedPins = batch;
        closedPinsTimer ??= NewClosedPinsTimer();
        closedPinsTimer.Stop();
        closedPinsTimer.Start();
    }

    DispatcherTimer NewClosedPinsTimer()
    {
        var timer = new DispatcherTimer { Interval = ClosedPinsKeep };
        timer.Tick += (_, _) => { timer.Stop(); closedPins = null; };
        return timer;
    }

    // ---------------- 集中管理（右键菜单、托盘、热键） ----------------

    internal void SetPinsHidden(bool hidden)
    {
        if (pinTargets.Count == 0) { if (hidden) ScreenshotNotice(Strings.Screenshot_NoPins); pinsHidden = false; return; }
        pinsHidden = hidden;
        if (!hidden) hiddenPinGroups.Clear();
        foreach (var pin in pinTargets.ToArray()) ApplyPinHidden(pin);
        if (hidden) ScreenshotNotice(Strings.Screenshot_PinsHiddenNotice);
    }

    /// <summary>「隐藏 / 显示全部贴图」热键和托盘项。</summary>
    internal void TogglePins() => SetPinsHidden(!pinsHidden);

    /// <summary>托盘分组色点：显示 / 隐藏这一组。</summary>
    internal void TogglePinGroup(int group)
    {
        if (!hiddenPinGroups.Remove(group)) hiddenPinGroups.Add(group);
        foreach (var pin in pinTargets.ToArray()) ApplyPinHidden(pin);
    }

    internal void CloseAllPins()
    {
        if (pinTargets.Count == 0) return;
        var batch = new List<PinMemo>();
        closingBatch = batch;
        try { foreach (var pin in pinTargets.ToArray()) pin.Close(); }
        finally { closingBatch = null; }
        pinsHidden = false;
        hiddenPinGroups.Clear();
        KeepClosed(batch);
        if (batch.Count > 0) ScreenshotNotice(string.Format(Strings.Screenshot_PinsClosed, batch.Count));
    }

    /// <summary>
    /// 截图能力停用（宿主 StopAsync 关掉普通贴图之后调，任务 175）：关掉实时贴图，丢掉可恢复的贴图、上次截图和隐藏状态，
    /// 不提示。内存里不留任何截图像素。
    /// </summary>
    internal void ForgetScreenshotState()
    {
        ForgetCaptureState();   // 长截图、录制（PANE-29）
        foreach (var pin in pinTargets.ToArray()) pin.Close();
        pinTargets.Clear();
        pinsHidden = false;
        hiddenPinGroups.Clear();
        closedPins = null;
        closedPinsTimer?.Stop();
        lastCapture = null;
        lastCaptureTimer?.Stop();
        RemoveSecondary(SecondaryId.Ocr);   // 提取文字窗口跟着截图能力走（PANE-46）
    }

    /// <summary>「恢复关闭的贴图」热键和托盘项：最近关掉的那一批按原来的位置、大小、透明度、分组贴回去。</summary>
    internal void RestorePins()
    {
        if (closedPins is not { Count: > 0 } batch) { ScreenshotNotice(Strings.Screenshot_NothingToRestore); return; }
        closedPins = null;
        closedPinsTimer?.Stop();
        foreach (var memo in batch)
        {
            try { OpenScreenshotPin(memo.Bounds, host => new ScreenshotPinView(this, host, memo.Content, memo)); }
            catch (Exception e) { ReportFailure(Strings.Screenshot_RestorePins, e); return; }
        }
    }

    /// <summary>「取消贴图穿透」热键和托盘「取消全部穿透」。</summary>
    internal void ReleasePassThrough()
    {
        var through = pinTargets.Where(p => p.PassThrough).ToArray();
        if (through.Length == 0) return;
        foreach (var pin in through) pin.SetPassThrough(false);
        ScreenshotNotice(Strings.Screenshot_PassThroughOff);
    }

    // 宿主把服务事件接到这里（任务 175）
    internal void OnPinsToggleRequested(object? sender, EventArgs args) => TogglePins();
    internal void OnPinRestoreRequested(object? sender, EventArgs args) => RestorePins();
    internal void OnPinPassThroughOffRequested(object? sender, EventArgs args) => ReleasePassThrough();

    // ---------------- 贴图内容的动作 ----------------

    internal async void CopyPinText(string text, string notice)
    {
        try
        {
            await secondaryActions!.CopyAsync(text, CancellationToken.None);
            ScreenshotNotice(notice);
        }
        catch (Exception e) { ReportFailure(Strings.Common_Copy, e); }
    }

    internal async void SavePinAnimation(byte[] gif)
    {
        if (Screenshot is not { } service) return;
        try { ScreenshotNotice(string.Format(Strings.Screenshot_Saved, await service.SaveAnimationAsync(gif, null, CancellationToken.None))); }
        catch (Exception e) { ReportFailure(Strings.Common_Save, e); }
    }

    /// <summary>
    /// 翻译（issue 104）：本机识别文字后打开翻译窗口；不自动发送图片。
    /// 任务 190 起识别走 <see cref="RecognizeText"/>：按设置优先用离线增强模型，没就绪或失败时这一次用系统 OCR（翻译窗口不另提示）。
    /// </summary>
    internal async Task TranslateScreenshot(ScreenshotImage image, ScreenRect? bounds = null)
    {
        if (Screenshot is null || !AllowModule(ModuleIds.Translation)) return;
        // 原位译文（PANE-47，任务 196）：截图工具条带着选区来，原位贴出来再在贴图上翻译
        if (bounds is { } at && InPlaceTranslation)
        {
            PinScreenshot(image, at)?.TranslateInPlace();
            return;
        }
        try
        {
            if (translationService is not Services.Translation.TranslationService service) return;
            using var run = service.Begin(cancellation.Token);
            var result = await RecognizeText(image, run.Token);
            run.Token.ThrowIfCancellationRequested();
            switch (result.Outcome)
            {
                case OcrOutcome.Unavailable:
                    ScreenshotNotice(OcrModels is { State.Installed: false } ? Strings.Ocr_UnavailableDownload : Strings.Screenshot_TextUnavailable);
                    return;
                case OcrOutcome.NoText: ScreenshotNotice(Strings.Screenshot_NoText); return;
            }
            ShowTranslate(result.Text);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { ReportFailure(Strings.Common_Translate, e); }
    }

    // ---------------- 实时窗口贴图 ----------------

    /// <summary>截图工具条「实时贴图」：把吸附的那个窗口原位实时贴出来。</summary>
    internal void PinLive(nint window, ScreenRect source)
    {
        if (Screenshot is not { } service) return;
        try
        {
            if (service.OpenLivePin(window, source, source) is not { } live) { ScreenshotNotice(Strings.Screenshot_LiveUnavailable); return; }
            var target = new LivePinTarget(this, live);
            live.Closed += (_, _) => PinGone(target);
            live.MenuRequested += (_, p) => ShowPinMenu(target, p.X, p.Y);
            RegisterPin(target);
        }
        catch (Exception e) { ReportFailure(Strings.Screenshot_LivePin, e); }
    }

    /// <summary>实时贴图在菜单和集中管理里的样子：没有复制、保存、提取文字、识别、翻译、旋转。</summary>
    sealed class LivePinTarget(App app, ILivePin live) : IPinTarget
    {
        int? group;
        public PinKind Kind => PinKind.Live;
        public double Opacity100 => live.Opacity;
        public int? Group => group;
        public bool PassThrough => live.ClickThrough;
        public bool Folded => live.Folded;
        public bool CanManage => true;
        public bool MenuOpen { set => live.MenuOpen = value; }
        public void SetOpacity(double value) => live.Opacity = value;
        public void SetGroup(int? value)
        {
            group = value is >= 1 and <= 6 ? value : null;
            live.GroupColor = TagColors.Dot(group) is SolidColorBrush b ? (uint)b.Color.R << 16 | (uint)b.Color.G << 8 | b.Color.B : null;
            app.PinsChanged(this);
        }
        public void SetPassThrough(bool on) => live.ClickThrough = on;
        public void SetFolded(bool on) => live.Folded = on;
        public void SetHidden(bool hidden) => live.Visible = !hidden;
        public void Copy() { }
        public void Save() { }
        public void Recognize() { }
        public void Translate() { }
        public void ExtractText() { }
        public void Turn(PinTurn turn) { }
        public void ResetSize() => live.ResetSize();
        public void Close() => live.Close();
    }

    // ---------------- 上次截图（PANE-26） ----------------

    ScreenshotMemo? lastCapture;
    DispatcherTimer? lastCaptureTimer;

    /// <summary>上次截图：截完后 10 分钟内、截图能力还开着时有效（只在内存里，不写盘）。</summary>
    internal ScreenshotMemo? LastCapture => Screenshot != null ? lastCapture : null;

    /// <summary>这次运行里上次截图的选区大小（尺寸菜单「上次选区」，不过期）。</summary>
    internal (int W, int H)? LastSelectionSize { get; private set; }

    internal void RememberCapture(ScreenshotMemo memo)
    {
        lastCapture = memo;
        LastSelectionSize = (memo.Selection.Width, memo.Selection.Height);
        if (lastCaptureTimer == null)
        {
            lastCaptureTimer = new DispatcherTimer { Interval = ClosedPinsKeep };
            lastCaptureTimer.Tick += (_, _) => { lastCaptureTimer.Stop(); lastCapture = null; };
        }
        lastCaptureTimer.Stop();
        lastCaptureTimer.Start();
    }

    /// <summary>二维码「打开」：只打开 http / https 链接。</summary>
    internal void OpenQrLink(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            ScreenshotNotice(string.Format(Strings.Screenshot_QrOpened, uri.Host));
        }
        catch (Exception e) { ReportFailure(Strings.Common_Open, e); }
    }

    // ---------------- 延时截图倒计时 ----------------

    /// <summary>
    /// 倒计时提示（宿主接 <see cref="IScreenshotService.Countdown"/>，任务 174）：用手势提示条显示「N 秒后截图，按 Esc 取消」，
    /// 一直留着到下一秒；0 = 立即收起（宿主随后 DwmFlush 再冻结，提示不进画面）；-1 = 已取消。
    /// </summary>
    internal void OnScreenshotCountdown(object? sender, ScreenshotCountdown countdown)
    {
        if (closing) return;
        // 选区后延时截图（任务 194）：倒计时条放在选区旁边，不用屏幕中间的提示
        if (DelayCountdown(countdown)) return;
        if (gestures == null) return;
        if (countdown.Remaining > 0)
        {
            gestures.Hint(new(GestureHintKind.Notice, [], CommandName: string.Format(Strings.Screenshot_Countdown, countdown.Remaining)));
            gestures.HoldHint();
            return;
        }
        gestures.Dismiss();
        if (countdown.Remaining < 0) ScreenshotNotice(Strings.Screenshot_DelayCancelled);
    }
}
