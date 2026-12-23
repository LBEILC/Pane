// 一次截图（设计负责人，2026-11-27，docs/design.md「截图第一期」）：每块显示器一张截图层（ScreenshotOverlay），共用这一个会话。
// 选区只在一块屏上（第一期不跨屏）：哪块屏先框选就由它接管键盘和工具条，其余屏整屏压暗；
// 没画标注时可以在选区外或另一块屏重新框选，画了标注以后不再因为误点丢掉。
// 截图二期（2026-12-02，PANE-26 / 27，docs/design.md「截图二期」）：翻译、实时贴图、美化（只作用于复制和保存）、
// 上次截图（还没框选时 Ctrl+Z 恢复，只能改标注）、颜色格式（还没框选时 Tab 切换）、二维码结果。
// 长截图与录屏（2026-12-02，PANE-29）：录屏模式、开始长截图 / 录制，见 ScreenshotSession.Capture.cs。
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Windows.System;

namespace Pane.Views.Screenshot;

sealed partial class ScreenshotSession
{
    internal readonly App App;
    public readonly IScreenshotFrame Frame;
    public readonly List<ScreenshotOverlay> Overlays = [];

    public ScreenshotOverlay? Owner { get; private set; }
    public ScreenRect? Selection { get; private set; }
    public List<ScreenMark> Marks { get; private set; } = [];
    public ScreenMark? Picked;
    public MarkTool Tool;
    public int Color;
    public int Level = 1;
    public bool MosaicBrush;
    int nextNumber = 1;
    readonly List<(List<ScreenMark> Marks, int Next)> undo = [], redo = [];
    bool finishing;

    /// <summary>恢复的上次截图：选区不能移动、改大小，只改标注。</summary>
    public bool Restored { get; private set; }
    /// <summary>选区是单击吸附得到、之后没动过时，所在的顶层窗口（「实时贴图」用），否则为 0。</summary>
    public nint SnapWindow { get; private set; }
    /// <summary>美化条开着（和参数条二选一）。</summary>
    public bool Beautifying { get; private set; }
    /// <summary>选区里认出的二维码（Bounds 已换成虚拟桌面物理像素），只对 <see cref="QrFor"/> 这个选区有效。</summary>
    public IReadOnlyList<ScreenshotQrCode> Qr { get; private set; } = [];
    public ScreenRect? QrFor { get; private set; }

    /// <summary>选区、标注、工具变了：各块屏重画。</summary>
    public event Action? Changed;
    /// <summary>马赛克的位置或格子变了：选区所在那块屏重算马赛克层。</summary>
    public event Action? MosaicChanged;

    public ScreenshotSession(App app, IScreenshotFrame frame)
    {
        App = app;
        Frame = frame;
        // 每次截图都从「没选工具」开始；颜色、粗细、马赛克方式记着这次运行里上次用的
        (Color, Level, MosaicBrush) = app.LastScreenshotStyle;
    }

    public bool HasMarks => Marks.Count > 0;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public bool Finishing => finishing;

    public void Notify() => Changed?.Invoke();
    public void NotifyMosaic() => MosaicChanged?.Invoke();

    // ---------------- 选区 ----------------

    public void SetSelection(ScreenshotOverlay owner, ScreenRect rect, nint window = 0)
    {
        if (Owner != owner)
        {
            var old = Owner;
            Owner = owner;
            old?.Refresh();
        }
        if (Selection != rect) { Qr = []; QrFor = null; }
        Selection = rect;
        SnapWindow = window;
    }

    public void SetQr(ScreenRect forSelection, IReadOnlyList<ScreenshotQrCode> codes)
    {
        if (Selection != forSelection) return;
        Qr = codes;
        QrFor = forSelection;
        Notify();
    }

    // ---------------- 美化、颜色格式（都记进设置） ----------------

    public ScreenshotBeautify Look => App.Store.Current.Screenshot.Look;

    public void SetLook(ScreenshotBeautify look)
    {
        SaveSettings(s => s with { Beautify = look });
        Notify();
    }

    public void ToggleBeautify()
    {
        Beautifying = !Beautifying;
        if (Beautifying) { Tool = MarkTool.None; Picked = null; }
        Notify();
    }

    public ColorFormat Format => App.Store.Current.Screenshot.ColorFormat;

    /// <summary>Tab：HEX → RGB → HSL → Oklab →（填了模板时）自定义 → HEX。</summary>
    public void NextFormat()
    {
        var s = App.Store.Current.Screenshot;
        bool custom = !string.IsNullOrWhiteSpace(s.ColorTemplate);
        var next = s.ColorFormat switch
        {
            ColorFormat.Hex => ColorFormat.Rgb,
            ColorFormat.Rgb => ColorFormat.Hsl,
            ColorFormat.Hsl => ColorFormat.Oklab,
            ColorFormat.Oklab when custom => ColorFormat.Custom,
            _ => ColorFormat.Hex,
        };
        SaveSettings(x => x with { ColorFormat = next });
        App.ScreenshotNotice(string.Format(Strings.Screenshot_FormatChanged, FormatName(next)));
        Notify();
    }

    public static string FormatName(ColorFormat f) => f switch
    {
        ColorFormat.Rgb => "RGB", ColorFormat.Hsl => "HSL", ColorFormat.Oklab => "Oklab", ColorFormat.Custom => Strings.Screenshot_FormatCustom, _ => "HEX",
    };

    /// <summary>按当前格式写色值（工程实现 FormatColor 前只有 HEX）。</summary>
    public string FormatColor(Windows.UI.Color c)
    {
        var s = App.Store.Current.Screenshot;
        return App.Screenshot?.FormatColor(c.R, c.G, c.B, s.ColorFormat, s.ColorTemplate) ?? $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    void SaveSettings(Func<ScreenshotSettings, ScreenshotSettings> change) =>
        App.Store.Save(App.Store.Current with { Screenshot = change(App.Store.Current.Screenshot) });

    // ---------------- 区域尺寸 ----------------

    /// <summary>
    /// 尺寸菜单：按物理像素改选区大小，左上角不动；放不下先往左上挪，再放不下就缩到整块屏并提示。
    /// </summary>
    public void Resize(int w, int h)
    {
        if (Owner is not { } owner || Selection is not { } sel || Restored || w < 4 || h < 4) return;
        var b = owner.Bounds;
        int cw = Math.Min(w, b.Width), ch = Math.Min(h, b.Height);
        int x = Math.Clamp(sel.X, b.X, b.Right - cw), y = Math.Clamp(sel.Y, b.Y, b.Bottom - ch);
        SetSelection(owner, new ScreenRect(x, y, cw, ch));
        Notify();
        if (cw < w || ch < h) App.ScreenshotNotice(string.Format(Strings.Screenshot_SizeShrunk, cw, ch));
    }

    public void SavePreset()
    {
        if (Selection is not { } sel) return;
        var list = App.Store.Current.Screenshot.SizePresets.Where(p => p != new ScreenshotPreset(sel.Width, sel.Height)).Append(new ScreenshotPreset(sel.Width, sel.Height)).TakeLast(ScreenshotSettings.MaxPresets).ToArray();
        SaveSettings(s => s with { Presets = list });
        App.ScreenshotNotice(Strings.Screenshot_PresetSaved);
    }

    public void RemovePreset(ScreenshotPreset preset)
    {
        var list = App.Store.Current.Screenshot.SizePresets.Where(p => p != preset).ToArray();
        SaveSettings(s => s with { Presets = list.Length == 0 ? null : list });
    }

    // ---------------- 上次截图 ----------------

    /// <summary>还没框选时 Ctrl+Z：把上次截图的原图写回冻结画面那一块，恢复选区和标注。显示器变了不恢复。</summary>
    public bool RestoreLast()
    {
        if (Selection != null || App.LastCapture is not { } memo) return false;
        var owner = Overlays.FirstOrDefault(o => o.Bounds == memo.Monitor);
        if (owner == null) { App.ScreenshotNotice(Strings.Screenshot_RestoreMonitorChanged); return true; }
        owner.PatchFrame(memo.Selection, memo.Pixels);
        SetSelection(owner, memo.Selection);
        Marks = Copy(memo.Marks);
        nextNumber = memo.NextNumber;
        undo.Clear();
        redo.Clear();
        Picked = null;
        Tool = MarkTool.None;
        Restored = true;
        Notify();
        NotifyMosaic();
        App.ScreenshotNotice(Strings.Screenshot_Restored);
        return true;
    }

    /// <summary>截完（复制 / 保存 / 贴图 / 识别 / 翻译）：记下选区、原图（没打码的）、标注，只在内存里。</summary>
    void Remember(ScreenshotOverlay owner, ScreenRect rect)
    {
        if (owner.CropFrame(rect) is { } pixels)
            App.RememberCapture(new ScreenshotMemo(owner.Bounds, rect, pixels, Copy(Marks), nextNumber));
    }

    /// <summary>退回还没框选的状态（右键、换一块屏重新框选前）。只在没有标注时用。</summary>
    public void ClearSelection()
    {
        Selection = null;
        Owner = null;
        SnapWindow = 0;
        Restored = false;
        Qr = [];
        QrFor = null;
        Tool = MarkTool.None;
        Picked = null;
        Notify();
    }

    // ---------------- 撤销 / 重做 ----------------

    static List<ScreenMark> Copy(List<ScreenMark> list) => list.Select(m => m.Clone()).ToList();

    /// <summary>改标注之前记一笔。</summary>
    public void Snapshot()
    {
        undo.Add((Copy(Marks), nextNumber));
        if (undo.Count > 200) undo.RemoveAt(0);
        redo.Clear();
    }

    /// <summary>刚记的一笔没用上（画得太小、文字是空的）：丢掉。</summary>
    public void DropSnapshot() { if (undo.Count > 0) undo.RemoveAt(undo.Count - 1); }

    public void Undo()
    {
        if (undo.Count == 0) return;
        redo.Add((Copy(Marks), nextNumber));
        Restore(undo[^1]);
        undo.RemoveAt(undo.Count - 1);
    }

    public void Redo()
    {
        if (redo.Count == 0) return;
        undo.Add((Copy(Marks), nextNumber));
        Restore(redo[^1]);
        redo.RemoveAt(redo.Count - 1);
    }

    void Restore((List<ScreenMark> Marks, int Next) state)
    {
        Marks = Copy(state.Marks);
        nextNumber = state.Next;
        Picked = null;
        Notify();
        NotifyMosaic();
    }

    public int TakeNumber() => nextNumber++;

    public void Delete(ScreenMark mark)
    {
        Snapshot();
        Marks.Remove(mark);
        if (Picked == mark) Picked = null;
        Notify();
        if (mark.IsMosaic) NotifyMosaic();
    }

    /// <summary>改颜色 / 粗细：有选中的标注就改它（记一笔可撤销），同时记成之后新画的默认值。</summary>
    public void SetStyle(int? color, int? level, bool? brush = null)
    {
        if (color is { } c) Color = c;
        if (level is { } l) Level = l;
        if (brush is { } b) MosaicBrush = b;
        if (Picked is { } p && (color is { } && p.Color != color || level is { } && p.Level != level))
        {
            Snapshot();
            if (color is { } pc) p.Color = pc;
            if (level is { } pl) p.Level = pl;
            if (p.IsMosaic) NotifyMosaic();
        }
        Remember();
        Notify();
    }

    public void SetTool(MarkTool tool)
    {
        Tool = Tool == tool ? MarkTool.None : tool;
        if (Tool != MarkTool.None) Beautifying = false;
        Picked = null;
        Remember();
        Notify();
    }

    void Remember() => App.LastScreenshotStyle = (Color, Level, MosaicBrush);

    /// <summary>界面里显示的颜色：第 4 个「主题蓝」换成当前主题色。</summary>
    public Windows.UI.Color ColorOf(int index)
    {
        uint v = index == MarkStyle.Accent ? App.ScreenshotAccent : MarkStyle.Colors[Math.Clamp(index, 0, MarkStyle.Colors.Length - 1)];
        return Windows.UI.Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    // ---------------- 键盘（有焦点的那块屏转过来） ----------------

    public bool Key(ScreenshotOverlay from, VirtualKey key, bool ctrl, bool shift)
    {
        if (finishing) return true;
        if (RecordMode) return RecordKey(from, key, shift);
        if (DelayMode) return DelayKey(from, key, shift);
        if (TextMode) return TextKey(from, key, shift);
        var owner = Owner ?? from;
        switch (key)
        {
            case VirtualKey.Escape:
                if (owner.EditingText) { owner.CommitText(); return true; }
                if (Picked != null) { Picked = null; Notify(); return true; }
                if (Tool != MarkTool.None) { Tool = MarkTool.None; Notify(); return true; }
                if (Beautifying) { Beautifying = false; Notify(); return true; }
                Close();
                return true;
            case VirtualKey.Enter:
                if (Selection == null && !from.SelectSnap()) return true;
                Copy();
                return true;
            // 还没点选、只是吸附高亮时：Ctrl+C / Shift+C 直接按高亮的窗口复制图片 / 文字
            case VirtualKey.C when (ctrl || shift) && Selection == null:
                if (from.SelectSnap()) { if (ctrl) Copy(); else CopyText(); }
                return true;
            case VirtualKey.C when ctrl && Selection != null: Copy(); return true;
            case VirtualKey.C when shift && !ctrl && Selection != null: CopyText(); return true;
            case VirtualKey.S when ctrl && Selection != null: Save(); return true;
            case VirtualKey.F3 when Selection != null: Pin(); return true;
            case VirtualKey.Z when ctrl && Selection == null: RestoreLast(); return true;
            case VirtualKey.Z when ctrl: Undo(); return true;
            case VirtualKey.Tab when Selection == null: NextFormat(); return true;
            case VirtualKey.Y when ctrl: Redo(); return true;
            case VirtualKey.Delete or VirtualKey.Back when Picked != null: Delete(Picked); return true;
            case VirtualKey.C when !ctrl && Selection == null: from.CopyColor(); return true;
            case VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down:
                if (Restored && Picked == null) return true;   // 恢复的上次截图不挪选区
                from.Nudge(key, shift);
                return true;
            case VirtualKey.Control when Selection == null: from.RefreshSnap(); return true;
        }
        if (Selection != null && !ctrl)
        {
            var tool = key switch
            {
                VirtualKey.R => MarkTool.Rect, VirtualKey.E => MarkTool.Ellipse, VirtualKey.A => MarkTool.Arrow, VirtualKey.P => MarkTool.Pen,
                VirtualKey.H => MarkTool.Highlighter, VirtualKey.T => MarkTool.Text, VirtualKey.N => MarkTool.Number, VirtualKey.M => MarkTool.Mosaic,
                _ => MarkTool.None,
            };
            if (tool != MarkTool.None) { SetTool(tool); return true; }
        }
        return false;
    }

    // ---------------- 截完 ----------------

    public void Close()
    {
        if (finishing) return;
        finishing = true;
        App.ScreenshotLater(App.CloseScreenshot);
    }

    // 复制、保存套美化（美化只作用于这两个）；贴图、识别图片、翻译用原图
    public void Copy() => Finish(async (image, scale) =>
    {
        try { await App.Screenshot!.CopyAsync(await Beautify(image, scale), CancellationToken.None); }
        catch (Exception e) { App.ReportFailure(Strings.Common_Copy, e); }
    });

    public void Save() => Finish(async (image, scale) =>
    {
        try
        {
            var path = await App.Screenshot!.SaveAsync(await Beautify(image, scale), null, CancellationToken.None);
            App.ScreenshotNotice(string.Format(Strings.Screenshot_Saved, path));
        }
        catch (Exception e) { App.ReportFailure(Strings.Common_Save, e); }
    });

    Task<ScreenshotImage> Beautify(ScreenshotImage image, double scale)
    {
        var look = Look;
        return look.Any && App.Screenshot is { } s ? s.BeautifyAsync(image, look, scale, CancellationToken.None) : Task.FromResult(image);
    }

    public void Pin()
    {
        var bounds = Selection;
        Finish((image, _) =>
        {
            if (bounds is { } b) App.PinScreenshot(image, b);
            return Task.CompletedTask;
        });
    }

    public void Recognize() => Finish((image, _) => App.RecognizeScreenshot(image));

    /// <summary>提取文字（PANE-46，issue 117）：本机识别选区里的文字，打开提取文字窗口；不看 AI 开关，不发图片。</summary>
    public void ExtractText() => Finish((image, _) => { App.ExtractScreenshotText(image); return Task.CompletedTask; });

    /// <summary>Shift+C：本机识别选区里的文字并直接复制，不开提取文字窗口。</summary>
    public void CopyText() => Finish((image, _) => App.CopyScreenshotText(image));

    /// <summary>
    /// 翻译（issue 104）：本机识别文字后打开翻译窗口，不发图片。PANE-47 起原位译文可用时，选区原位贴出来、直接在贴图上显示译文（同「贴图」的位置）。
    /// </summary>
    public void Translate()
    {
        var bounds = Selection;
        Finish((image, _) => App.TranslateScreenshot(image, bounds));
    }

    /// <summary>实时贴图：吸附的窗口原位实时贴出来（不合成、不记上次截图）。</summary>
    public void PinLive()
    {
        if (finishing || Selection is not { } rect || SnapWindow == 0 || HasMarks) return;
        var window = SnapWindow;
        finishing = true;
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            App.PinLive(window, rect);
        });
    }

    /// <summary>二维码小片「打开」「复制」：退出截图再做。只打开 http / https。</summary>
    public void UseQr(string text, bool open)
    {
        if (finishing) return;
        finishing = true;
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            if (open) App.OpenQrLink(text);
            else App.CopyPinText(text, Strings.Screenshot_QrCopied);
        });
    }

    /// <summary>合成（截图层还开着时做，标注要从界面画出来），然后关掉截图层，再复制 / 保存 / 贴图。</summary>
    async void Finish(Func<ScreenshotImage, double, Task> then)
    {
        if (finishing || Owner is not { } owner || Selection is not { } rect || App.Screenshot == null) return;
        finishing = true;
        ScreenshotImage image;
        try
        {
            if (owner.EditingText) owner.CommitText();
            Picked = null;
            Notify();
            image = await owner.ComposeAsync(rect, Marks);
            Remember(owner, rect);
        }
        catch (Exception e)
        {
            finishing = false;
            App.ReportFailure(Strings.Screenshot_Title, e);
            return;
        }
        App.ScreenshotLater(() =>
        {
            App.CloseScreenshot();
            _ = then(image, owner.DpiScale);
        });
    }
}

/// <summary>上次截图（只在内存里，10 分钟）：在哪块屏、选区、选区里的原图（BGRA，没打码）、标注、下一个序号。</summary>
sealed record ScreenshotMemo(ScreenRect Monitor, ScreenRect Selection, byte[] Pixels, List<ScreenMark> Marks, int NextNumber);
