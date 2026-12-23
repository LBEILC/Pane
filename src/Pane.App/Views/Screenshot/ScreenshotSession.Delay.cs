// 选区后延时截图（设计负责人，2026-12-09，2.0 实测反馈，任务 194，docs/design.md「截图二期 → 延时截图」，原型 prototype/screenshot.html）：截图层上的这一半。
// 「先框选、再倒计时」，做法照录屏模式：
// - 截图工具条「延时截图」切到延时模式（选区不变）；托盘、启动器、延时热键以延时模式打开截图层（App.ScreenshotDelay.cs）；
// - 延时模式：选区照常框（拖动、单击吸附窗口或整块屏、手柄、方向键、尺寸菜单），不能画标注、不美化、不扫二维码、不取色；
//   工具条换成延时条：3 / 5 / 10 秒分段（记进设置）| 退出 | 开始倒计时（主按钮，Enter）；双击选区 = 开始倒计时；
// - 开始倒计时：关掉截图层，宿主倒计时，到点带着这个选区重新打开截图层（普通截图模式）。
using Pane.Contracts;
using Pane.Settings;
using Windows.System;

namespace Pane.Views.Screenshot;

sealed partial class ScreenshotSession
{
    /// <summary>延时模式：框的是倒计时结束后要截的区域。</summary>
    public bool DelayMode { get; private set; }

    /// <summary>录屏模式或延时模式：框的是之后从活的画面截 / 录的区域，不画标注、不美化、不扫二维码、不取色。</summary>
    public bool LiveMode => RecordMode || DelayMode;

    /// <summary>延时等多少秒（设置「倒计时」，3 / 5 / 10）。</summary>
    public int DelaySeconds => App.Store.Current.Screenshot.EffectiveDelay;

    /// <summary>进入延时模式（选区不变）。有标注、恢复的上次截图时不进——到点重新冻结的是新画面，标注带不过去。</summary>
    public void EnterDelayMode()
    {
        if (DelayMode || HasMarks || Restored) return;
        DelayMode = true;
        RecordMode = TextMode = false;
        Tool = MarkTool.None;
        Picked = null;
        Beautifying = false;
        Qr = [];
        QrFor = null;
        Notify();
    }

    /// <summary>延时条的秒数分段：改了马上记进设置（设置页「倒计时」是同一项）。</summary>
    public void SetDelaySeconds(int seconds)
    {
        if (Array.IndexOf(ScreenshotSettings.DelayChoices, seconds) < 0 || seconds == DelaySeconds) return;
        SaveSettings(s => s with { DelaySeconds = seconds });
        Notify();
    }

    /// <summary>延时条「开始倒计时」/ Enter / 双击：关掉截图层（桌面恢复成活的），宿主按这个选区倒计时。</summary>
    public void StartDelay()
    {
        if (finishing || Selection is not { } rect || !DelayMode) return;
        finishing = true;
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            App.StartDelayedCapture(rect);
        });
    }

    /// <summary>延时模式的键盘：只有退出、开始倒计时、方向键微调、Ctrl 只吸顶层窗口；标注、复制、保存、取色等快捷键都不响应。</summary>
    bool DelayKey(ScreenshotOverlay from, VirtualKey key, bool shift)
    {
        switch (key)
        {
            case VirtualKey.Escape: Close(); return true;
            case VirtualKey.Enter:
                if (Selection == null && !from.SelectSnap()) return true;
                StartDelay();
                return true;
            case VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down: from.Nudge(key, shift); return true;
            case VirtualKey.Control when Selection == null: from.RefreshSnap(); return true;
        }
        return true;
    }

    /// <summary>延时截图到点重新打开截图层时：把原来的选区放回去（普通截图模式，可以照常拖动、改大小、重新框）。那块屏不在了就不放。</summary>
    public bool RestoreDelayArea(ScreenRect area)
    {
        if (Selection != null) return false;
        var owner = Overlays.FirstOrDefault(o => o.Bounds.X <= area.X && o.Bounds.Y <= area.Y && area.Right <= o.Bounds.Right && area.Bottom <= o.Bounds.Bottom);
        if (owner == null) return false;
        SetSelection(owner, area);
        Notify();
        return true;
    }
}
