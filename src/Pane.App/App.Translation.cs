// 在线翻译与原位译文的接线（设计负责人，2026-12-09，PANE-47，issue 118，任务 196，docs/design.md「在线翻译与原位译文」）。
// - Translator / TranslationSetup：翻译能力启用时装配的统一服务与设置操作，随能力一起释放。
// - LayoutRecognizer：带坐标的本机识别。从截图服务取得；为 null 时原位译文不可用，截图和贴图的「翻译」照旧打开翻译窗口。
// - InPlaceTranslation：原位译文此刻能不能用（两项服务都在、设置 → 截图「截图翻译」选了原位译文）。
// 设计预览（只在演示模式）：PANE_DESIGN_TRANSLATE 设了就用 DesignData/TranslationSample.cs 的假服务；PANE_DESIGN_OPEN=pin-translate 贴一张画出来的英文对话框并开始原位翻译。
using Pane.Contracts;
using Pane.Hosting;
using Pane.Views.Screenshot;

namespace Pane;

public sealed partial class App
{
    bool DesignTranslate => demo && Environment.GetEnvironmentVariable("PANE_DESIGN_TRANSLATE") is { Length: > 0 };
    ITranslationService? translationService;
    ITranslationSetup? translationSetup;

    /// <summary>工程在启动时接上真实服务（阶段 B）。两项可以分别为 null。</summary>
    internal void SetTranslation(ITranslationService? service, ITranslationSetup? setup)
    {
        translationService = service;
        translationSetup = setup;
    }

    internal ITranslationService? Translator => DesignTranslate && translationService != null ? Pane.DesignData.TranslationSample.Shared : translationService;
    internal ITranslationSetup? TranslationSetup => DesignTranslate && translationSetup != null ? Pane.DesignData.TranslationSample.Shared : translationSetup;
    internal ILayoutRecognizer? LayoutRecognizer => Screenshot is null ? null : DesignTranslate ? Pane.DesignData.TranslationSample.Shared : Screenshot as ILayoutRecognizer;

    /// <summary>原位译文能不能用：翻译服务、带坐标识别都在，且设置 → 截图「截图翻译」选了原位译文（默认）。</summary>
    internal bool InPlaceTranslation => Translator != null && LayoutRecognizer != null && Store.Current.Screenshot.TranslateInPlace;

    // 设计预览：在主显示器中间贴一张画出来的「导出设置」英文对话框，直接开始原位翻译
    void DesignPinTranslate()
    {
        if (Screenshot is null) return;
        var monitor = GlassPanel.MonitorFromPoint(new GlassPanel.Point(), 1);
        var info = new GlassPanel.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<GlassPanel.MonitorInfo>() };
        GlassPanel.GetMonitorInfoW(monitor, ref info);
        double scale = GetDpiForSystem() / 96.0;
        var image = Pane.DesignData.TranslationSample.Draw(scale);
        int x = (info.Monitor.Left + info.Monitor.Right - image.Width) / 2, y = (info.Monitor.Top + info.Monitor.Bottom - image.Height) / 2;
        var pin = PinScreenshot(image, new ScreenRect(x, y, image.Width, image.Height));
        if (pin is null) return;
        if (InPlaceTranslation) pin.TranslateInPlace();
        else pin.Translate();
        // PANE_DESIGN_PIN_EXPANDED=1：胶囊展开（像鼠标悬停时）；PANE_DESIGN_PIN_ORIGINAL=1：切到原图
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_PIN_EXPANDED") == "1") pin.DesignHover();
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_SHOT") is { Length: > 0 } shot) _ = DesignPinShot(pin, shot, new ScreenRect(x, y, image.Width, image.Height));
    }

    // 设计核对：等识别和翻译做完，只截贴图那一块（不截桌面其他内容）存成 PNG
    async Task DesignPinShot(ScreenshotPinView pin, string path, ScreenRect at)
    {
        await Task.Delay(Environment.GetEnvironmentVariable("PANE_DESIGN_TRANSLATE") == "slow" ? 1500 : 2600);
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_PIN_ORIGINAL") == "1") pin.ToggleOriginal();
        await Task.Delay(400);
        if (Screenshot is not { } service) return;
        try
        {
            using var frame = await service.FreezeAsync(CancellationToken.None);
            var main = frame.Monitors.FirstOrDefault(m => m.Primary) ?? frame.Monitors[0];
            int ox = at.X - main.Bounds.X, oy = at.Y - main.Bounds.Y;
            var crop = new byte[at.Width * at.Height * 4];
            for (int row = 0; row < at.Height; row++)
                Array.Copy(main.Image.Pixels, ((oy + row) * main.Image.Width + ox) * 4, crop, row * at.Width * 4, at.Width * 4);
            var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "shot-" + Guid.NewGuid().ToString("N"));
            var saved = await service.SaveAsync(new ScreenshotImage(at.Width, at.Height, crop), folder, CancellationToken.None);
            File.Move(saved, path, true);
            Directory.Delete(folder, true);
            if (controlsEnabled) File.WriteAllText(output + ".screenshot-shot", "done");
        }
        catch (Exception e) { if (controlsEnabled) File.WriteAllText(output + ".error", e.ToString()); }
    }
}
