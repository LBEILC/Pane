// 截图界面的设计预览（设计负责人，2026-11-27，只在演示模式）：PANE_DESIGN_OPEN=screenshot 用假屏幕打开截图层，
// PANE_DESIGN_SCREENSHOT 选状态：idle（未框选、吸附 + 放大镜）/ select（框好）/ marks（标注 + 箭头工具）/ picked（选中一个标注）/
// text（正在输入文字）/ mosaic（涂抹马赛克）/ edge（选区贴着屏幕底边，工具条翻到上面）/ pin（贴图）/ pin-menu（贴图右键菜单）。
// 二期（2026-12-02）：beauty（美化条 + 预览）/ qr（二维码小片）/ size-menu（尺寸菜单）/ format（放大镜按 Oklab 显示）/ pins（文字卡片、色卡贴图）。
// 长截图与录屏（2026-12-02，PANE-29；设计预览时假装服务都支持，见 DesignData/CaptureSample.cs）：record（录屏模式）/ record-gif（录 GIF，标牌写输出尺寸）/
// longshot（长截图面板，PANE_DESIGN_LONGSHOT 选状态）/ recording（录制条，PANE_DESIGN_RECORDING 选倒计时、录制中、已暂停）/ record-done（结果卡片）。
// 延时截图（2026-12-09，任务 194）：delay（延时模式，延时条）/ delay-count（开始倒计时：截图层关掉、出倒计时条，到点带着选区重新打开截图层）。
// PANE_DESIGN_SCREEN = 假屏幕 PNG（原型 screenshot.html?s=screen，脚本 scripts/capture-screenshot.ps1 生成）；
// PANE_DESIGN_SHOT = 输出文件：状态摆好后截一张主显示器（截图层盖满整屏，贴图状态下面是演示背景），写完回 .screenshot-shot。
using Pane.Contracts;
using Pane.DesignData;
using Pane.Views.Screenshot;
using Windows.Foundation;

namespace Pane;

public sealed partial class App
{
    string? designScreenshot;
    bool designScreenshotApplied;
    ScreenshotSample? designFrame;
    ScreenshotPinView? lastPin;
    Func<CancellationToken, Task<IScreenshotFrame>>? DesignFreeze;

    void DesignScreenshot()
    {
        if (Screenshot == null) return;
        // 截图脚本按主题各截一遍：写进演示用的隔离设置（同 capture.ps1 的 theme 命令）
        if (Enum.TryParse<Settings.ThemeMode>(Environment.GetEnvironmentVariable("PANE_THEME"), true, out var theme))
            Store.Save(Store.Current with { General = Store.Current.General with { Theme = theme } });
        designScreenshot = Environment.GetEnvironmentVariable("PANE_DESIGN_SCREENSHOT") ?? "idle";
        // 工具条照「服务都支持」的样子出「长截图」「录屏」（PANE_DESIGN_CAPTURE=0 看工程实现前的样子）
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_CAPTURE") is null) Environment.SetEnvironmentVariable("PANE_DESIGN_CAPTURE", "1");
        var png = Environment.GetEnvironmentVariable("PANE_DESIGN_SCREEN");
        DesignFreeze = async token => designFrame = (ScreenshotSample)await ScreenshotSample.CreateAsync(png, token);
        Screenshot.Request(ScreenshotSource.Hotkey);
    }

    void DesignScreenshotLoaded(ScreenshotSession session)
    {
        if (designScreenshotApplied || designFrame == null || session.Overlays.Count < session.Frame.Monitors.Count || session.Overlays.Any(o => !o.IsLoaded)) return;
        designScreenshotApplied = true;
        queue.TryEnqueue(() => _ = DesignApply(session));
    }

    async Task DesignApply(ScreenshotSession session)
    {
        var frame = designFrame!;
        var main = session.Overlays.FirstOrDefault(o => o.Monitor.Primary) ?? session.Overlays[0];
        var b = main.Monitor.Bounds;
        double f = frame.Factor;
        int X(double v) => b.X + (int)Math.Round(v * f);
        int Y(double v) => b.Y + (int)Math.Round(v * f);
        Point P(double x, double y) => new(X(x), Y(y));
        ScreenMark Mark(MarkTool kind, double x1, double y1, double x2, double y2, int color, int level = 1) =>
            new() { Kind = kind, X1 = X(x1), Y1 = Y(y1), X2 = X(x2), Y2 = Y(y2), Color = color, Level = level, Scale = main.Monitor.Scale };
        await Task.Delay(120);

        var state = designScreenshot;
        // 下面的坐标是原型假屏幕（2560 × 1440）上的像素：群公告卡片 400～1560 × 380～1090
        var card = new ScreenRect(X(400), Y(380), X(1560) - X(400), Y(1090) - Y(380));
        if (state == "format")
        {
            Store.Save(Store.Current with { Screenshot = Store.Current.Screenshot with { ColorFormat = Settings.ColorFormat.Oklab } });
            main.DesignPointer(X(760), Y(640));
        }
        else if (state == "pins")
        {
            // 文字卡片、色卡（剪贴板读取归工程，这里直接给内容）
            OpenPin(new PinContent(PinContentKind.Text, Text: "周四评审：\n1. 启动器走查\n2. 图片识别方案\n3. 下周排期\n记得带上打印好的预算表。"), new ScreenRect(X(700), Y(420), X(1340) - X(700), Y(700) - Y(420)));   // 不翻译：演示数据
            OpenPin(new PinContent(PinContentKind.Color, Text: "#5874C9"), new ScreenRect(X(1500), Y(420), X(1860) - X(1500), Y(660) - Y(420)));
            session.Close();
        }
        else if (state == "idle") { main.DesignPointer(X(760), Y(640)); }
        else if (state == "extract") { session.EnterTextMode(); main.DesignPointer(X(760), Y(640)); }
        else if (state == "edge")
        {
            session.SetSelection(main, new ScreenRect(X(1700), Y(1180), X(2440) - X(1700), b.Bottom - Y(1180)));
            session.Notify();
        }
        else
        {
            session.SetSelection(main, card);
            if (state is "marks" or "picked" or "text" or "pin" or "pin-menu")
            {
                var number = 1;
                session.Marks.AddRange([
                    Mark(MarkTool.Mosaic, 458, 496, 728, 536, 0),
                    Mark(MarkTool.Rect, 452, 566, 946, 622, 0),
                    new() { Kind = MarkTool.Highlighter, Points = [P(470, 926), P(1050, 926)], Color = 1, Level = 1, Scale = main.Monitor.Scale },
                    Mark(MarkTool.Arrow, 1180, 520, 962, 588, 0),
                    .. new[] { 750, 801, 852 }.Select(y => { var m = Mark(MarkTool.Number, 468, y, 468, y, MarkStyle.Accent); m.Number = number++; return m; }),
                ]);
                if (state != "text")
                {
                    var text = Mark(MarkTool.Text, 1150, 448, 1150, 448, 0);
                    text.Text = "改到周四";   // 不翻译：演示数据
                    session.Marks.Add(text);
                }
                for (int i = 1; i < number; i++) session.TakeNumber();
                session.Tool = state == "picked" ? MarkTool.None : state == "text" ? MarkTool.Text : MarkTool.Arrow;
                if (state == "picked") session.Picked = session.Marks[1];
            }
            if (state == "mosaic")
            {
                session.MosaicBrush = true;
                session.Tool = MarkTool.Mosaic;
                session.Marks.Add(new() { Kind = MarkTool.Mosaic, Brush = true, Level = 1, Scale = main.Monitor.Scale, Points = [P(470, 590), P(700, 594), P(930, 590)] });
                session.Marks.Add(new() { Kind = MarkTool.Mosaic, Brush = true, Level = 1, Scale = main.Monitor.Scale, Points = [P(470, 642), P(1000, 646)] });
            }
            if (state is "record" or "record-gif" or "recording" or "record-done")
            {
                if (state == "record-gif")
                {
                    Store.Save(Store.Current with { Screenshot = Store.Current.Screenshot with { Record = Store.Current.Screenshot.Recording with { Format = Settings.RecordFormat.Gif } } });
                    session.SetSelection(main, b);
                }
                if (main.CropFrame(card) is { } pixels) designPoster = new ScreenshotImage(card.Width, card.Height, pixels);
                session.EnterRecordMode();
            }
            if (state is "delay" or "delay-count") session.EnterDelayMode();
            if (state == "beauty")
            {
                Store.Save(Store.Current with { Screenshot = Store.Current.Screenshot with { Beautify = new(true, true, 1, true, "Pane · 设计组") } });   // 不翻译：演示数据
                session.ToggleBeautify();
            }
            main.RenderMosaic();
            session.Notify();
            if (state == "size-menu") main.DesignSizeMenu();
            if (state == "longshot") session.LongShot();
            if (state == "delay-count") session.StartDelay();
            if (state is "recording" or "record-done")
            {
                session.StartRecord();
                if (state == "record-done") { await Task.Delay(400); StopRecording(); await Task.Delay(900); }
            }
            if (state == "qr")
            {
                await Task.Delay(500);   // 等后台扫描（工程实现前返回空）结束，再放演示结果
                session.SetQr(card, [new("https://example.com/pane/invite?code=8F2K", new ScreenRect(X(1250), Y(760), X(1450) - X(1250), Y(960) - Y(760)))]);
            }
            if (state == "text")
            {
                var text = Mark(MarkTool.Text, 1150, 448, 1150, 448, 0);
                text.Text = "改到周四";   // 不翻译：演示数据
                main.DesignEditText(text);
            }
            if (state is "pin" or "pin-menu")
            {
                session.Pin();
                for (int i = 0; i < 40 && lastPin == null; i++) await Task.Delay(50);
                if (state == "pin-menu" && lastPin != null) { await Task.Delay(300); ShowPinMenu(lastPin, X(1200), Y(700)); }
            }
        }
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_SHOT") is { Length: > 0 } shot) await DesignShot(shot);
    }

    /// <summary>截一张主显示器（真实画面，此时整屏被截图层或演示背景盖着），存成 PNG。</summary>
    async Task DesignShot(string path)
    {
        await Task.Delay(900);
        if (Screenshot is not { } service) return;
        try
        {
            using var frame = await service.FreezeAsync(CancellationToken.None);
            var main = frame.Monitors.FirstOrDefault(m => m.Primary) ?? frame.Monitors[0];
            var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "shot-" + Guid.NewGuid().ToString("N"));
            var saved = await service.SaveAsync(main.Image, folder, CancellationToken.None);
            File.Move(saved, path, true);
            Directory.Delete(folder, true);
            if (controlsEnabled) File.WriteAllText(output + ".screenshot-shot", "done");
        }
        catch (Exception e) { if (controlsEnabled) File.WriteAllText(output + ".error", e.ToString()); }
    }
}
