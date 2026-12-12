// 选区后延时截图的宿主（设计负责人，2026-12-09，2.0 实测反馈，任务 194，docs/design.md「截图二期 → 延时截图」，原型 prototype/screenshot.html）。
// 「先框选、再倒计时」：
// - 入口：截图工具条「延时截图」（ScreenshotSession.Delay.cs）；托盘、启动器、延时热键（服务的 DelayRequested，任务 194 由工程接线）都走 RequestDelay，以延时模式打开截图层；
// - 延时条「开始倒计时」→ StartDelayedCapture：截图层已关，服务按选区倒计时（选区框由服务画）；这里放倒计时条（DelayBarView，不激活、不进画面）；
// - 到点（Countdown 0）：记下选区，服务随后发 Requested 重新冻结，新截图层建好后把选区放回去（CreateScreenshotOverlay → RestorePendingDelay）；
// - 服务还不支持（DelayAreaSupported = false）时用整屏倒计时代替，倒计时条、到点恢复选区照常，只是没有选区框。
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Views.Screenshot;

namespace Pane;

public sealed partial class App
{
    DateTime delayIntent;
    ScreenRect? delayArea;              // 正在按这个选区倒计时
    (ScreenRect Area, DateTime At)? delayRestore;   // 刚到点：下一次截图层带着它打开
    GlassPanel? delayBarPanel;
    DelayBarView? delayBarView;

    /// <summary>
    /// 托盘「延时截图」、启动器「延时截图」、延时热键（<see cref="IScreenshotService.DelayRequested"/>）：倒计时中 = 取消；长截图、录制中不做事；
    /// 截图层开着 = 切到延时模式（有标注时不做事）；否则以延时模式打开截图层（3 秒内冻结完成的那一次）。
    /// </summary>
    internal void RequestDelay(ScreenshotSource source)
    {
        if (closing || Screenshot is not { } service) return;
        if (delayArea != null) { service.CancelDelayed(); return; }
        if (longShot != null || recording != null) return;
        if (screenshotUi is { } ui) { if (!ui.Finishing) ui.EnterDelayMode(); return; }
        delayIntent = DateTime.UtcNow;
        service.Request(source);
    }

    /// <summary>服务的 <see cref="IScreenshotService.DelayRequested"/>（任务 194 在 ScreenshotModule 启停时订阅、退订）。</summary>
    internal void OnDelayRequested(object? sender, EventArgs args) => RequestDelay(ScreenshotSource.Hotkey);

    /// <summary>截图层刚建好时问一次：是不是延时入口打开的。</summary>
    internal bool TakeDelayIntent()
    {
        bool on = DateTime.UtcNow - delayIntent < TimeSpan.FromSeconds(3);
        delayIntent = default;
        return on;
    }

    /// <summary>延时条「开始倒计时」：截图层已经关掉，按这个选区倒计时。</summary>
    internal void StartDelayedCapture(ScreenRect area)
    {
        if (closing || Screenshot is not { } service || longShot != null || recording != null) return;
        delayArea = area;
        delayRestore = null;
        // 来源记成热键：发起的面板早在打开截图层时就藏起来了，到点不必再藏
        if (service.DelayAreaSupported) service.RequestDelayed(ScreenshotSource.Hotkey, area);
        else service.RequestDelayed(ScreenshotSource.Hotkey);   // 工程实现前：整屏倒计时代替（没有选区框）
        // 服务没开始（正忙等）：不留着
        if (delayBarPanel is not { Shown: true }) delayArea = null;
    }

    /// <summary>倒计时变化（<see cref="OnScreenshotCountdown"/> 转过来）：按选区倒计时时放倒计时条，返回 true；整屏倒计时返回 false。</summary>
    bool DelayCountdown(ScreenshotCountdown countdown)
    {
        if (delayArea is not { } area) return false;
        if (countdown.Remaining > 0)
        {
            ShowDelayBar(area, countdown.Remaining);
            return true;
        }
        // 到 0 立即收起（宿主随后 DwmFlush 再冻结；倒计时条本来也排除了捕获）；-1 = 已取消
        delayArea = null;
        delayBarPanel?.HideImmediately();
        if (countdown.Remaining == 0) delayRestore = (area, DateTime.UtcNow);
        else ScreenshotNotice(Strings.Screenshot_DelayCancelled);
        return true;
    }

    void ShowDelayBar(ScreenRect area, int remaining)
    {
        if (delayBarPanel == null)
        {
            var view = delayBarView = new DelayBarView();
            view.CancelClicked += (_, _) => Screenshot?.CancelDelayed();
            view.SizeRequested += (_, size) => { if (delayBarPanel is { Shown: true } p && delayArea is { } a) PlaceFloating(p, size, a, beside: false); };
            delayBarPanel = FloatingPanel(Strings.Tray_DelayScreenshot, view);
        }
        delayBarView!.Apply(remaining);
        if (!delayBarPanel.Shown) PlaceFloating(delayBarPanel, delayBarView.PreferredSize, area, beside: false);
    }

    /// <summary>新截图层建好时：刚到点的延时截图（3 秒内）把原来的选区放回去。</summary>
    void RestorePendingDelay(ScreenshotSession session)
    {
        if (delayRestore is not { } pending) return;
        if (session.Overlays.Count < session.Frame.Monitors.Count || session.Overlays.Any(o => !o.IsLoaded)) return;
        delayRestore = null;
        if (DateTime.UtcNow - pending.At < TimeSpan.FromSeconds(3)) session.RestoreDelayArea(pending.Area);
    }

    // ---------------- 收尾 ----------------

    bool DelayPanelActive => delayBarPanel?.Active ?? false;
    bool DelayPanelSettled => delayBarPanel?.Settled ?? true;
    void TickDelayPanel() => delayBarPanel?.Tick();

    void DisposeDelayPanel(Action<Action> clean)
    {
        if (delayBarPanel is { } p) { clean(p.Dispose); delayBarPanel = null; delayBarView = null; }
    }

    /// <summary>能力停用、退出：服务 Dispose 时取消倒计时；这里只收起倒计时条、丢掉记着的选区。</summary>
    void ForgetDelayState()
    {
        delayArea = null;
        delayRestore = null;
        if (delayBarPanel is { Shown: true } panel) panel.HideImmediately();
    }
}
