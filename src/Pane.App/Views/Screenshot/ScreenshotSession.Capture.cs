// 长截图与录屏（设计负责人，2026-12-02，PANE-29，docs/design.md「长截图与录屏」）：截图层上的这一半。
// - 截图工具条「长截图」：关掉截图层，用选区（和吸附的窗口）开始长截图，之后的面板、拼接都在 App.ScreenshotCapture.cs；
// - 录屏模式：截图工具条「录屏」或录屏热键 / 托盘 / 启动器进入。选区照常框（拖动、单击吸附窗口或整块屏、方向键微调），
//   不能画标注、不美化、不扫二维码；工具条换成录屏条（格式、声音、键鼠回显、开始录制）。Enter / 双击 = 开始录制，Esc = 退出。
using Pane.Contracts;
using Pane.Settings;
using Windows.System;

namespace Pane.Views.Screenshot;

sealed partial class ScreenshotSession
{
    /// <summary>录屏模式：框的是录制区域。</summary>
    public bool RecordMode { get; private set; }

    /// <summary>录屏设置（格式、键鼠回显、声音等，改了立即记进设置）。</summary>
    public RecordSettings Recording => App.Store.Current.Screenshot.Recording;

    /// <summary>工具条「长截图」可用：服务支持、有选区、没有标注、不是恢复的上次截图。</summary>
    public bool CanLongShot => App.CanLongShot && Selection != null && !HasMarks && !Restored;

    /// <summary>工具条「录屏」可用：服务能录、有选区、没有标注、不是恢复的上次截图。</summary>
    public bool CanRecordHere => App.CanRecord && Selection != null && !HasMarks && !Restored;

    /// <summary>进入录屏模式（选区不变）。有标注、恢复的上次截图时不进。</summary>
    public void EnterRecordMode()
    {
        if (RecordMode || HasMarks || Restored || !App.CanRecord) return;
        RecordMode = true;
        DelayMode = TextMode = false;
        Tool = MarkTool.None;
        Picked = null;
        Beautifying = false;
        Qr = [];
        QrFor = null;
        // 系统没有 MP4 编码时只能录 GIF
        if (Recording.Format == RecordFormat.Mp4 && !App.RecordSupport.HasFlag(RecordSupport.Mp4)) SetRecording(r => r with { Format = RecordFormat.Gif });
        Notify();
    }

    public void SetRecording(Func<RecordSettings, RecordSettings> change)
    {
        SaveSettings(s => s with { Record = change(s.Recording) });
        Notify();
    }

    /// <summary>录 GIF 且选区长边超过画质上限时，实际输出的尺寸（等比缩小）；否则 null。</summary>
    public (int Width, int Height)? GifOutput(ScreenRect r)
    {
        if (!RecordMode || Recording.Format != RecordFormat.Gif) return null;
        int edge = RecordSettings.GifSpec(Recording.Gif).Edge, longEdge = Math.Max(r.Width, r.Height);
        if (longEdge <= edge) return null;
        double k = (double)edge / longEdge;
        return ((int)Math.Round(r.Width * k), (int)Math.Round(r.Height * k));
    }

    /// <summary>录屏条「开始录制」/ Enter / 双击：关掉截图层，在原位开始倒计时和录制。</summary>
    public void StartRecord()
    {
        if (finishing || Selection is not { } rect || !RecordMode) return;
        var window = SnapWindow;
        finishing = true;
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            App.StartRecording(rect, window);
        });
    }

    /// <summary>工具条「长截图」：关掉截图层（桌面恢复成活的），用选区开始长截图。</summary>
    public void LongShot()
    {
        if (finishing || Selection is not { } rect || !CanLongShot) return;
        var window = SnapWindow;
        finishing = true;
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            App.StartLongShot(rect, window);
        });
    }

    /// <summary>录屏模式的键盘：只有退出、开始录制、方向键微调、Ctrl 只吸顶层窗口；标注、复制、保存等快捷键都不响应。</summary>
    bool RecordKey(ScreenshotOverlay from, VirtualKey key, bool shift)
    {
        switch (key)
        {
            case VirtualKey.Escape: Close(); return true;
            case VirtualKey.Enter:
                if (Selection == null && !from.SelectSnap()) return true;
                StartRecord();
                return true;
            case VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down: from.Nudge(key, shift); return true;
            case VirtualKey.Control when Selection == null: from.RefreshSnap(); return true;
        }
        return true;
    }
}
