// 截图界面的接线（设计负责人，2026-11-27，docs/design.md「截图第一期」）：每块屏建截图层、贴图和贴图右键菜单、
// 截完的提示、识别图片、复制颜色。宿主（冻结、建窗、关窗）在 App.Screenshot.cs，归工程。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Views;
using Pane.Views.Screenshot;

namespace Pane;

public sealed partial class App
{
    ScreenshotSession? screenshotUi;
    PinMenuView? pinMenuView;
    GlassPanel? pinMenuPanel;

    /// <summary>这次运行里上次用的标注颜色、粗细、马赛克方式（不写进设置）。</summary>
    internal (int Color, int Level, bool MosaicBrush) LastScreenshotStyle = (0, 1, false);

    /// <summary>当前主题色（标注颜色里的「主题蓝」）。</summary>
    internal uint ScreenshotAccent
    {
        get
        {
            var c = Resources["PaneAccentBrush"] is SolidColorBrush b ? b.Color : Windows.UI.Color.FromArgb(255, 0x58, 0x74, 0xC9);
            return 0xFF000000u | (uint)c.R << 16 | (uint)c.G << 8 | c.B;
        }
    }

    UIElement CreateScreenshotOverlay(IScreenshotFrame frame, ScreenshotMonitor monitor)
    {
        if (screenshotUi?.Frame != frame)
        {
            screenshotUi = new ScreenshotSession(this, frame);
            // 录屏热键 / 托盘 / 启动器打开的（PANE-29）：直接进录屏模式
            if (TakeRecordIntent()) screenshotUi.EnterRecordMode();
            // 托盘 / 启动器 / 延时热键打开的（任务 194）：直接进延时模式
            else if (TakeDelayIntent()) screenshotUi.EnterDelayMode();
            // 提取文字热键打开的（PANE-119）：直接进取字模式
            else if (TakeExtractIntent()) screenshotUi.EnterTextMode();
        }
        var session = screenshotUi;
        var view = new ScreenshotOverlay(session, monitor, Glass.Dark);
        session.Overlays.Add(view);
        view.Unloaded += (_, _) =>
        {
            session.Overlays.Remove(view);
            if (session.Overlays.Count == 0 && screenshotUi == session) screenshotUi = null;
        };
        if (designScreenshot != null) view.Loaded += (_, _) => DesignScreenshotLoaded(session);
        // 延时截图刚到点（任务 194）：各块屏都建好后把原来的选区放回去
        if (delayRestore != null) view.Loaded += (_, _) => RestorePendingDelay(session);
        return view;
    }

    /// <summary>在当前这一轮输入事件处理完以后再做（关截图层会销毁正在派发事件的内容岛）。</summary>
    internal void ScreenshotLater(Action action) => queue.TryEnqueue(() => { if (!closing) action(); });

    internal void ScreenshotNotice(string text) => queue.TryEnqueue(() => { if (!closing) gestures?.Hint(new(GestureHintKind.Notice, [], CommandName: text)); });

    internal async void CopyScreenshotColor(string hex)
    {
        try
        {
            await secondaryActions!.CopyAsync(hex, CancellationToken.None);
            ScreenshotNotice(string.Format(Strings.Screenshot_ColorCopied, hex));
        }
        catch (Exception e) { ReportFailure(Strings.Common_Copy, e); }
    }

    /// <summary>
    /// 「贴图」热键（PANE-24，issue 103）：把系统剪贴板里现在的内容贴到屏幕，中心对着鼠标。宿主收到 <see cref="IScreenshotService.PinRequested"/> 时调（任务 173 接线）。
    /// 贴图进阶（PANE-28）起图片、动图、文字（文字卡片）、颜色（色卡）都能贴。
    /// </summary>
    internal void PinFromClipboard() => _ = ShowPin(s => s.ReadPinAsync(CancellationToken.None));

    /// <summary>剪贴板面板「贴到屏幕」（PANE-24）：同上，内容来自历史里的这一条。</summary>
    internal void PinClipEntry(ClipEntry entry) => _ = ShowPin(s => s.ReadPinAsync(entry, CancellationToken.None));

    /// <summary>截图层开着时按了「贴图」热键（<see cref="IScreenshotService.PinInCapture"/>，173 接线）：等于工具条「贴图」（F3），没有选区时不做事。</summary>
    internal void PinFromCapture() { if (screenshotUi is { Selection: not null } session) session.Pin(); }

    async Task ShowPin(Func<IScreenshotService, Task<PinContent?>> read)
    {
        if (Screenshot is not { } service || !AllowModule(ModuleIds.Screenshot)) return;
        try
        {
            var content = await read(service);
            Native.GetCursorPos(out var at);
            switch (content)
            {
                case { Kind: PinContentKind.Image, Image: { } image }:
                    OpenPin(content, new ScreenRect(at.X - image.Width / 2, at.Y - image.Height / 2, image.Width, image.Height));
                    break;
                case { Kind: PinContentKind.Text or PinContentKind.Color, Text: { Length: > 0 } }:
                {
                    // 文字卡片、色卡：先按估计大小建窗（物理像素），贴图按排好的版面改大小，左上角不动
                    double scale = GetDpiForSystem() / 96.0;
                    int w = (int)Math.Round((content.Kind == PinContentKind.Color ? 180 : 320) * scale), h = (int)Math.Round((content.Kind == PinContentKind.Color ? 120 : 160) * scale);
                    OpenPin(content, new ScreenRect(at.X - w / 2, at.Y - h / 2, w, h));
                    break;
                }
                default: ScreenshotNotice(Strings.Screenshot_PinNothing); break;
            }
        }
        catch (Exception e) { ReportFailure(Strings.Screenshot_Pin, e); }
    }

    void OpenPin(PinContent content, ScreenRect bounds) => OpenScreenshotPin(bounds, host => lastPin = new ScreenshotPinView(this, host, content));

    internal ScreenshotPinView? PinScreenshot(ScreenshotImage image, ScreenRect bounds)
    {
        ScreenshotPinView? view = null;
        try { OpenScreenshotPin(bounds with { Width = image.Width, Height = image.Height }, host => lastPin = view = new ScreenshotPinView(this, host, image)); }
        catch (Exception e) { ReportFailure(Strings.Screenshot_Pin, e); }
        return view;
    }

    /// <summary>识别图片：存成临时 PNG 后打开 162 的识别图片窗口，来源「来自截图」。</summary>
    internal async Task RecognizeScreenshot(ScreenshotImage image)
    {
        if (Screenshot is not { } service) return;
        if (!ScreenshotAiOn) { ExtractScreenshotText(image); return; }
        try
        {
            var path = await service.SaveTempAsync(image, CancellationToken.None);
            if (!ScreenshotAiOn) { ExtractScreenshotText(image); return; }
            Present(SecondaryId.Image, Strings.Image_Title, () => new ChatView(Ai, secondaryActions!, Store) { ImageMode = true },
                v => ((ChatView)v).OpenImage(path, image.Width, image.Height, Strings.Screenshot_FromScreenshot, null));
        }
        catch (Exception e) { ReportFailure(Strings.Image_Title, e); }
    }

    internal async void CopyPin(ScreenshotImage image)
    {
        if (Screenshot is not { } service) return;
        try { await service.CopyAsync(image, CancellationToken.None); }
        catch (Exception e) { ReportFailure(Strings.Common_Copy, e); }
    }

    internal async void SavePin(ScreenshotImage image)
    {
        if (Screenshot is not { } service) return;
        try { ScreenshotNotice(string.Format(Strings.Screenshot_Saved, await service.SaveAsync(image, null, CancellationToken.None))); }
        catch (Exception e) { ReportFailure(Strings.Common_Save, e); }
    }

    internal void ShowPinMenu(IPinTarget pin, int x, int y)
    {
        if (closing) return;
        if (pinMenuPanel == null)
        {
            pinMenuView = new PinMenuView();
            pinMenuPanel = new GlassPanel(Strings.Screenshot_Pin, pinMenuView, pinMenuView, Glass) { Placement = PanelPlacement.Tray };
            WatchFrames(pinMenuPanel);
            pinMenuPanel.Prepare();
            panels.Add("pin-menu", pinMenuPanel);
        }
        if (pinMenuView!.Target is { } old && old != pin) old.MenuOpen = false;
        pin.MenuOpen = true;
        pinMenuView.Apply(this, pin, ScreenshotAiOn);
        foreach (var other in panels.Values) if (other != pinMenuPanel && !KeepPinned(other)) other.Hide();
        current = pinMenuPanel;
        pinMenuPanel.Show(true, x, y, !demo);
    }
}
