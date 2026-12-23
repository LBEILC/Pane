// 提取文字与离线文字识别的接线（设计负责人，2026-12-07，PANE-46，issue 117，任务 190，docs/design.md「离线文字识别」）。
// - 截图工具条、图片贴图菜单「提取文字」→ ExtractScreenshotText：只要截图能力在就能用，不看 AI 开关、不联网、不发图片；
// - 「翻译」（App.ScreenshotPins.cs）和「提取文字」共用 RecognizeText：按设置优先离线增强模型，没就绪或失败时这一次用系统 OCR；
// - 显式选择「AI 识图」才进图片对话；若 AI 已停用，宿主改开提取文字窗口。
// - 提取文字热键（PANE-119，issue 133）→ RequestExtract：以取字模式打开截图层，框好松开就提取（Views/Screenshot/ScreenshotSession.Text.cs）。
// 设计预览（只在演示模式）：PANE_DESIGN_OCR 设了就用假的模型服务和识别结果（DesignData/OcrSample.cs）；
// PANE_DESIGN_OPEN=ocr 直接打开提取文字窗口（用一张画出来的假图，不截屏）。
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Screenshot;

namespace Pane;

public sealed partial class App
{
    bool DesignOcr => demo && Environment.GetEnvironmentVariable("PANE_DESIGN_OCR") is { Length: > 0 };

    /// <summary>离线模型包的管理。服务给（阶段 B 前为 null，设置页不出「文字识别」组）；演示模式 PANE_DESIGN_OCR 设了时用假服务。</summary>
    internal IOcrModelManager? OcrModels => Screenshot is null ? null : DesignOcr ? Pane.DesignData.OcrSample.Shared : Screenshot.OcrModels;

    /// <summary>识别文字：引擎按设置（显式传给服务，阶段 B 前的默认实现也能据此判断回落原因）。截图能力不在时为「不可用」。</summary>
    internal Task<OcrRecognitionResult> RecognizeText(ScreenshotImage image, CancellationToken cancellationToken)
    {
        var engine = Store.Current.Screenshot.OcrOptions.Engine;
        if (DesignOcr) return Pane.DesignData.OcrSample.Shared.RecognizeAsync(engine, cancellationToken);
        if (Screenshot is not { } service) return Task.FromResult(OcrRecognitionResult.FromSystem(null));
        return service.RecognizeAsync(new OcrRequest(image, engine), cancellationToken);
    }

    DateTime extractIntent;

    /// <summary>
    /// 提取文字热键：延时截图倒计时中先取消倒计时；长截图、录制中不做事；截图层开着 = 提取选区的文字（没有选区时切到取字模式）；
    /// 否则以取字模式打开截图层（3 秒内冻结完成的那一次）。
    /// </summary>
    internal void RequestExtract(ScreenshotSource source)
    {
        if (closing || Screenshot is not { } service || longShot != null || recording != null) return;
        if (screenshotUi is { } ui) { ui.EnterTextMode(); return; }
        if (delayArea != null) service.CancelDelayed();
        extractIntent = DateTime.UtcNow;
        service.Request(source);
    }

    /// <summary>服务的 <see cref="IScreenshotService.ExtractRequested"/>（ScreenshotModule 启停时订阅、退订）。</summary>
    internal void OnExtractRequested(object? sender, EventArgs args) => RequestExtract(ScreenshotSource.Hotkey);

    /// <summary>截图层刚建好时问一次：是不是提取文字热键打开的。</summary>
    internal bool TakeExtractIntent()
    {
        bool on = DateTime.UtcNow - extractIntent < TimeSpan.FromSeconds(3);
        extractIntent = default;
        return on;
    }

    /// <summary>提取文字：打开（或复用）提取文字窗口，先显示「正在识别文字…」再填结果。</summary>
    internal void ExtractScreenshotText(ScreenshotImage image)
    {
        if (closing || Screenshot is null) return;
        Present(SecondaryId.Ocr, Strings.Screenshot_ExtractText, () => new OcrResultView(this, secondaryActions!),
            v => ((OcrResultView)v).Open(image, Strings.Screenshot_FromScreenshot, RecognizeText));
    }

    /// <summary>识别并直接复制（截图层 Shift+C）。识别不可用或失败时打开提取文字窗口，那里写原因、给重试和下载入口。</summary>
    internal async Task CopyScreenshotText(ScreenshotImage image)
    {
        try
        {
            var recognizing = RecognizeText(image, CancellationToken.None);
            // 离线模型识别整屏要一两秒，提示框一条只显示 1.2 秒：等得久时每秒续一次，识别得快就不出
            for (int wait = 300; await Task.WhenAny(recognizing, Task.Delay(wait)) != recognizing; wait = 1000)
            {
                if (closing) return;
                ScreenshotNotice(Strings.Ocr_Recognizing);
            }
            var result = await recognizing;
            if (closing) return;
            if (result.Outcome == OcrOutcome.NoText) ScreenshotNotice(Strings.Screenshot_NoText);
            else if (result.Outcome != OcrOutcome.Text) ExtractScreenshotText(image);
            else
            {
                await secondaryActions!.CopyAsync(result.Text, CancellationToken.None);
                ScreenshotNotice(Strings.Screenshot_TextCopied);
            }
        }
        catch (Exception e) { ReportFailure(Strings.Screenshot_ExtractText, e); }
    }

    // 设计预览：一张 640 × 240 的浅灰假图（不截屏），打开提取文字窗口
    void DesignOcrResult()
    {
        const int w = 640, h = 240;
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = 0xF4; pixels[i + 1] = 0xF2; pixels[i + 2] = 0xF0; pixels[i + 3] = 0xFF; }
        ExtractScreenshotText(new ScreenshotImage(w, h, pixels));
    }
}
