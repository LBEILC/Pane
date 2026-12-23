// 设置窗口：截图（设计负责人，2026-11-27，docs/design.md「截图第一期」）。
// 热键（默认 Ctrl+F1，只能是组合键，能改不能清空——不需要就在「能力」页停用截图）、贴图热键（PANE-24，默认不设）、其他入口的说明、「保存」存到哪个文件夹。
// 2026-12-02（PANE-26 / 27 / 28，docs/design.md「截图二期」「贴图进阶」）：延时截图热键和倒计时、自动识别二维码、颜色格式和自定义模板、
// 水印文字和铺满、贴图管理三个热键（默认都不设）。
// 2026-12-02（PANE-29，docs/design.md「长截图与录屏」）：「长截图与录屏」分组（服务支持才出；声音两行等任务 181 验收、服务报告能录才出），「保存」组加录屏文件夹。
// 2026-12-07（PANE-46，docs/design.md「离线文字识别」）：「识别与取色」后面加「文字识别」组（引擎、离线增强模型、保存位置），在 SettingsView.ScreenshotOcr.cs。
using Pane.Contracts;
using Pane.Localization;
using Pane.Hosting;
using Pane.Settings;
using Microsoft.UI.Xaml;

namespace Pane.Views;

public sealed partial class SettingsView
{
    void RenderScreenshot()
    {
        var shot = app.Store.Current.Screenshot;
        Group(Strings.Settings_Clipboard_Activation, ScreenshotHotkeyRow(), DelayHotkeyRow(),
            Row(Strings.Settings_Screenshot_Delay, Strings.Settings_Screenshot_DelayDescription,
                Seg(ScreenshotSettings.DelayChoices.Select(n => (n.ToString(System.Globalization.CultureInfo.InvariantCulture), string.Format(Strings.Settings_Screenshot_Seconds, n))).ToArray(),
                    shot.EffectiveDelay.ToString(System.Globalization.CultureInfo.InvariantCulture), v => SaveScreenshot(x => x with { DelaySeconds = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) }))),
            ExtractHotkeyRow(),
            Row(Strings.Settings_Screenshot_Entries, Strings.Settings_Screenshot_EntriesDescription));

        // 识别与取色：二维码、颜色格式（放大镜、C 复制、色卡贴图共用）
        var formats = new (string, string)[] { ("Hex", "HEX"), ("Rgb", "RGB"), ("Hsl", "HSL"), ("Oklab", "Oklab"), ("Custom", Strings.Screenshot_FormatCustom) };
        var rows = new List<FrameworkElement>
        {
            Row(Strings.Settings_Screenshot_DetectQr, Strings.Settings_Screenshot_DetectQrDescription, Switch(shot.DetectQr, v => SaveScreenshot(x => x with { DetectQr = v }))),
            Row(Strings.Settings_Screenshot_ColorFormat, Strings.Settings_Screenshot_ColorFormatDescription,
                Seg(formats, shot.ColorFormat.ToString(), v => { SaveScreenshot(x => x with { ColorFormat = Enum.Parse<ColorFormat>(v) }); Later(0); }, swap: "shot-color")),
        };
        // 选「自定义」多出来的模板一行：切换容器 shot-color 交接（PANE-62，原来一帧出现 / 消失）
        var template = new List<FrameworkElement>();
        if (shot.ColorFormat == ColorFormat.Custom)
        {
            var text = shot.ColorTemplate ?? "";
            var problem = text.Length > 0 ? app.Screenshot?.CheckColorTemplate(text) : null;
            var field = ScreenshotField("rgb({r} {g} {b})", 240, text, ScreenshotSettings.MaxTemplateLength, v => SaveScreenshot(x => x with { ColorTemplate = v.Length == 0 ? null : v }));
            template.Add(problem != null
                ? Row(Strings.Settings_Screenshot_Template, Strings.Settings_Screenshot_TemplateDescription, Status(false, problem), field)
                : Row(Strings.Settings_Screenshot_Template, Strings.Settings_Screenshot_TemplateDescription, field));
        }
        rows.Add(Swap("shot-color", template));
        // 原位译文（PANE-47，任务 196）：翻译服务和带坐标识别都在、「翻译」能力启用（截图「翻译」按钮才在）时出
        if (app.Translator != null && app.LayoutRecognizer != null && app.ScreenshotTranslateOn)
            rows.Add(Row(Strings.Settings_Screenshot_Translate, shot.TranslateInPlace ? Strings.Settings_Screenshot_TranslateInPlaceDescription : Strings.Settings_Screenshot_TranslateWindowDescription,
                Seg([("inplace", Strings.Settings_Screenshot_TranslateInPlace), ("window", Strings.Settings_Screenshot_TranslateWindow)], shot.TranslateInPlace ? "inplace" : "window",
                    v => { SaveScreenshot(x => x with { TranslateInPlace = v == "inplace" }); Later(); })));
        Group(Strings.Settings_Screenshot_Recognize, rows.ToArray());

        // 文字识别（PANE-46，任务 190）：服务有离线能力才出，见 SettingsView.ScreenshotOcr.cs
        RenderOcr();

        // 美化：工具条「美化」里开关，这里只填水印文字和铺满方式
        var look = shot.Look;
        Group(Strings.Settings_Screenshot_Beautify,
            Row(Strings.Settings_Screenshot_WatermarkText, Strings.Settings_Screenshot_WatermarkTextDescription,
                ScreenshotField(Strings.Settings_Screenshot_WatermarkPlaceholder, 220, look.WatermarkText ?? "", ScreenshotBeautify.MaxWatermarkLength,
                    v => SaveScreenshot(x => x with { Beautify = x.Look with { WatermarkText = v.Length == 0 ? null : v } }))),
            Row(Strings.Settings_Screenshot_WatermarkTiled, Strings.Settings_Screenshot_WatermarkTiledDescription,
                Switch(look.WatermarkTiled, v => SaveScreenshot(x => x with { Beautify = x.Look with { WatermarkTiled = v } }))));

        // 贴图：贴图热键 + 集中管理的三个热键（默认都不设）；选区内中键贴图（195，默认开）
        Group(Strings.Screenshot_Pin, PinHotkeyRow(),
            Row(Strings.Settings_Screenshot_MiddlePin, Strings.Settings_Screenshot_MiddlePinDescription,
                Switch(shot.SelectionMiddlePin, v => SaveScreenshot(x => x with { SelectionMiddlePin = v }))),
            PinsToggleHotkeyRow(), PinRestoreHotkeyRow(), PinPassThroughHotkeyRow());

        RenderCapture(shot);

        var custom = app.Store.Current.Screenshot.SaveFolder;
        var folder = custom ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Pane 截图");   // 不翻译：文件夹名和服务的默认文件夹一致（ScreenshotService）
        var change = Button(Strings.Common_Change, "folder", async () =>
        {
            if (await FolderPicker.PickFolderAsync(SettingsWindow, Directory.Exists(folder) ? folder : null, null) is not { } picked) return;
            SaveScreenshot(s => s with { SaveFolder = picked });
            Render();
        });
        var open = IconButton("folder-open", Strings.Settings_Memo_OpenFolder, () => { try { Directory.CreateDirectory(folder); } catch { } OpenUrl(folder); });
        var controls = new List<FrameworkElement> { change, open };
        if (custom != null) controls.Insert(1, IconButton("undo", Strings.Common_ResetDefaults, () => { SaveScreenshot(s => s with { SaveFolder = null }); Render(); }));
        var saveRows = new List<FrameworkElement> { Row(Strings.Settings_Screenshot_Folder, custom ?? Strings.Settings_Screenshot_DefaultFolder, controls) };
        if (app.CanRecord) saveRows.Add(RecordFolderRow());
        Group(Strings.Settings_Screenshot_Save, saveRows.ToArray(), Strings.Settings_Screenshot_FolderDescription);
    }

    // ---------------- 长截图与录屏（PANE-29） ----------------

    void RenderCapture(ScreenshotSettings shot)
    {
        var rows = new List<FrameworkElement>();
        if (app.CanRecord)
        {
            var r = shot.Recording;
            var support = app.RecordSupport;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            rows.Add(RecordHotkeyRow());
            rows.Add(Row(Strings.Settings_Screenshot_RecordFormat, support.HasFlag(RecordSupport.Mp4) ? Strings.Settings_Screenshot_RecordFormatDescription : Strings.Screenshot_RecordNoMp4,
                Seg(support.HasFlag(RecordSupport.Mp4) ? [("Mp4", "MP4"), ("Gif", "GIF")] : [("Gif", "GIF")], support.HasFlag(RecordSupport.Mp4) ? r.Format.ToString() : "Gif",
                    v => { SaveRecord(x => x with { Format = Enum.Parse<RecordFormat>(v) }); Later(0); })));
            if (support.HasFlag(RecordSupport.Mp4))
                rows.Add(Row(Strings.Settings_Screenshot_Fps, Strings.Settings_Screenshot_FpsDescription,
                    Seg(RecordSettings.FpsChoices.Select(n => (n.ToString(inv), string.Format(Strings.Settings_Screenshot_FpsValue, n))).ToArray(), r.EffectiveFps.ToString(inv),
                        v => SaveRecord(x => x with { Fps = int.Parse(v, inv) }))));
            rows.Add(Row(Strings.Settings_Screenshot_GifQuality, Strings.Settings_Screenshot_GifQualityDescription,
                Seg([("Clear", Strings.Settings_Screenshot_GifClear), ("Standard", Strings.Settings_Screenshot_GifStandard), ("Small", Strings.Settings_Screenshot_GifSmall)], r.Gif.ToString(),
                    v => SaveRecord(x => x with { Gif = Enum.Parse<GifQuality>(v) }))));
            rows.Add(Row(Strings.Settings_Screenshot_RecordCountdown, Strings.Settings_Screenshot_RecordCountdownDescription,
                Seg(RecordSettings.CountdownChoices.Select(n => (n.ToString(inv), n == 0 ? Strings.Settings_Screenshot_NoCountdown : string.Format(Strings.Settings_Screenshot_Seconds, n))).ToArray(),
                    r.EffectiveCountdown.ToString(inv), v => SaveRecord(x => x with { Countdown = int.Parse(v, inv) }))));
            rows.Add(Row(Strings.Settings_Screenshot_RecordCursor, Strings.Settings_Screenshot_RecordCursorDescription, Switch(r.Cursor, v => SaveRecord(x => x with { Cursor = v }))));
            rows.Add(Row(Strings.Settings_Screenshot_ShowInput, Strings.Settings_Screenshot_ShowInputDescription, Switch(r.ShowInput, v => SaveRecord(x => x with { ShowInput = v }))));
            // 声音（任务 181）：服务报告能录才出，只对 MP4 生效
            if (support.HasFlag(RecordSupport.SystemAudio))
                rows.Add(Row(Strings.Settings_Screenshot_SystemAudio, Strings.Settings_Screenshot_AudioDescription, Switch(r.SystemAudio, v => SaveRecord(x => x with { SystemAudio = v }))));
            if (support.HasFlag(RecordSupport.Microphone))
                rows.Add(Row(Strings.Settings_Screenshot_Microphone, Strings.Settings_Screenshot_AudioDescription, Switch(r.Microphone, v => SaveRecord(x => x with { Microphone = v }))));
        }
        if (app.CanLongShot)
            rows.Add(Row(Strings.Settings_Screenshot_LongShotTrim, Strings.Settings_Screenshot_LongShotTrimDescription, Switch(shot.LongShotTrim, v => SaveScreenshot(x => x with { LongShotTrim = v }))));
        if (rows.Count > 0) Group(Strings.Settings_Screenshot_Capture, rows.ToArray());
    }

    // 录制中再次按录屏键停止并保存。
    FrameworkElement RecordHotkeyRow(string? title = null) => GlobalRow("record", title ?? Strings.Settings_Screenshot_RecordHotkey,
        Strings.Settings_Screenshot_RecordHotkeyDescription, Strings.Settings_Screenshot_RecordHotkeyUnset);

    // 录屏保存到：默认「视频\Pane 录屏」，同截图文件夹那一行
    FrameworkElement RecordFolderRow()
    {
        var custom = app.Store.Current.Screenshot.Recording.Folder;
        var folder = custom ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Pane 录屏");   // 不翻译：文件夹名和服务的默认文件夹一致（任务 177）
        var change = Button(Strings.Common_Change, "folder", async () =>
        {
            if (await FolderPicker.PickFolderAsync(SettingsWindow, Directory.Exists(folder) ? folder : null, null) is not { } picked) return;
            SaveRecord(r => r with { Folder = picked });
            Render();
        });
        var open = IconButton("folder-open", Strings.Settings_Memo_OpenFolder, () => { try { Directory.CreateDirectory(folder); } catch { } OpenUrl(folder); });
        var controls = new List<FrameworkElement> { change, open };
        if (custom != null) controls.Insert(1, IconButton("undo", Strings.Common_ResetDefaults, () => { SaveRecord(r => r with { Folder = null }); Render(); }));
        return Row(Strings.Settings_Screenshot_RecordFolder, custom ?? Strings.Settings_Screenshot_DefaultRecordFolder, controls);
    }

    void SaveRecord(Func<RecordSettings, RecordSettings> change) => SaveScreenshot(s => s with { Record = change(s.Recording) });

    // 截图分区与快捷键总览使用同一行，默认 Ctrl+F1。
    FrameworkElement ScreenshotHotkeyRow(string? title = null) => GlobalRow("screenshot", title ?? Strings.Settings_Hotkey,
        Strings.Settings_Screenshot_HotkeyDescription);

    // 截图时按贴图键等同工具条「贴图」。
    FrameworkElement PinHotkeyRow(string? title = null) => GlobalRow("pin", title ?? Strings.Settings_Screenshot_PinHotkey,
        Strings.Settings_Screenshot_PinHotkeyDescription, Strings.Settings_Screenshot_PinHotkeyUnset);

    // 倒计时中再次按延时截图键可取消。
    FrameworkElement DelayHotkeyRow(string? title = null) => GlobalRow("delay-screenshot", title ?? Strings.Settings_Screenshot_DelayHotkey,
        Strings.Settings_Screenshot_DelayHotkeyDescription, Strings.Settings_Screenshot_DelayHotkeyUnset);

    // 截图时按提取文字键等同工具条「提取文字」。
    FrameworkElement ExtractHotkeyRow(string? title = null) => GlobalRow("extract-text", title ?? Strings.Settings_Screenshot_ExtractHotkey,
        Strings.Settings_Screenshot_ExtractHotkeyDescription, Strings.Settings_Screenshot_ExtractHotkeyUnset);

    // 贴图管理快捷键均为可选项。
    FrameworkElement PinsToggleHotkeyRow(string? title = null) => GlobalRow("pins-toggle", title ?? Strings.Settings_Screenshot_PinsToggleHotkey,
        Strings.Settings_Screenshot_PinsToggleDescription, Strings.Settings_Screenshot_PinsUnset);

    FrameworkElement PinRestoreHotkeyRow(string? title = null) => GlobalRow("pin-restore", title ?? Strings.Screenshot_RestorePins,
        Strings.Settings_Screenshot_PinRestoreDescription, Strings.Settings_Screenshot_PinsUnset);

    FrameworkElement PinPassThroughHotkeyRow(string? title = null) => GlobalRow("pin-pass-through", title ?? Strings.Settings_Screenshot_PinPassThroughHotkey,
        Strings.Settings_Screenshot_PinPassThroughDescription, Strings.Settings_Screenshot_PinsUnset);

    /// <summary>截图设置的输入框：离开或回车时保存（去掉首尾空格），限长。</summary>
    Microsoft.UI.Xaml.Controls.Border ScreenshotField(string placeholder, double width, string value, int max, Action<string> save)
    {
        var box = Field(placeholder, width);
        box.Text = value;
        box.MaxLength = max;
        void Commit() { var v = box.Text.Trim(); if (v == value) return; value = v; save(v); Later(0); }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
        return Wrap(box);
    }

    void SaveScreenshot(Func<ScreenshotSettings, ScreenshotSettings> change) =>
        app.Store.Save(app.Store.Current with { Screenshot = change(app.Store.Current.Screenshot) });
}
