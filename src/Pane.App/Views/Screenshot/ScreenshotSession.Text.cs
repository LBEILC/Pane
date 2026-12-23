// 取字模式（设计负责人，2026-12-23，PANE-119，issue 133，docs/design.md「离线文字识别 → 提取文字热键」，原型 prototype/screenshot.html）：
// 提取文字热键打开的截图层。拖动框选、单击吸附的窗口或控件，松开就识别并打开提取文字窗口，不出工具条；
// 不能画标注、不扫二维码、不取色。Shift+C 识别所指的那块并直接复制，Esc、右键退出。
using Windows.System;

namespace Pane.Views.Screenshot;

sealed partial class ScreenshotSession
{
    /// <summary>取字模式：框好松开就提取文字。</summary>
    public bool TextMode { get; private set; }

    /// <summary>提取文字热键：已经有选区就直接提取（同工具条「提取文字」，标注照常带上），没有就进取字模式。</summary>
    public void EnterTextMode()
    {
        if (finishing) return;
        if (Selection != null) { ExtractText(); return; }
        if (TextMode) return;
        TextMode = true;
        RecordMode = DelayMode = false;
        Tool = MarkTool.None;
        Picked = null;
        Beautifying = false;
        Notify();
    }

    /// <summary>取字模式的键盘：Enter 提取、Shift+C 直接复制文字（没框时按吸附到的那块算）、Ctrl 只吸顶层窗口、Esc 退出；其余快捷键不响应。</summary>
    bool TextKey(ScreenshotOverlay from, VirtualKey key, bool shift)
    {
        switch (key)
        {
            case VirtualKey.Escape: Close(); break;
            case VirtualKey.Enter: if (Selection != null || from.SelectSnap()) ExtractText(); break;
            case VirtualKey.C when shift: if (Selection != null || from.SelectSnap()) CopyText(); break;
            case VirtualKey.Control when Selection == null: from.RefreshSnap(); break;
        }
        return true;
    }
}

public sealed partial class ScreenshotOverlay
{
    /// <summary>取字模式的底部提示：拖动 框选要识别的区域 · 单击 识别所指的窗口或控件 · Shift+C 直接复制 · Esc 退出。</summary>
    static void BuildTextHint(Action<string, string> mouse, Action<string, string> key)
    {
        mouse(Localization.Strings.Screenshot_Drag, Localization.Strings.Screenshot_HintTextSelect);
        mouse(Localization.Strings.Screenshot_Click, Localization.Strings.Screenshot_HintTextWindow);
        key("Shift+C", Localization.Strings.Screenshot_HintCopy);
        key("Esc", Localization.Strings.Screenshot_HintExit);
    }
}
