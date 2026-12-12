// 离线文字识别的演示服务（设计负责人，2026-12-07，PANE-46，任务 190）。不联网、不读写文件、不识别真实图片，只改内存里的状态。
// 预览环境变量（只在 PANE_DEMO=1 时有效，见 App.ScreenshotText.cs）：
//   PANE_DESIGN_OCR = none（没下载）/ downloading / verifying / moving / ready / damaged / missing / failed
//   PANE_DESIGN_OCR_RESULT = auto（默认：按引擎设置和模型状态）/ system（用户选了系统自带）/ notext / unavailable / failed（离线识别超时，回落系统）
//   PANE_DESIGN_OCR_FOLDER = usable（默认）/ haspack / unusable：设置页「更改」选了文件夹后的检查结果
// 演示规则：「下载」约 4 秒下完再校验 0.6 秒；「移动」约 2 秒；取消回到开始前的状态；删除回到没下载。
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;

namespace Pane.DesignData;

public sealed class OcrSample : IOcrModelManager
{
    const long Download = 5_391_251 + 27_103_534, Model = 31_749_509, Engine = 14_208_104;   // 任务 188 实测：引擎 + 三模型合包
    const string Version = "2026.12.1";
    const string DefaultDir = @"C:\Users\你\AppData\Local\Pane\ocr-models";   // 不翻译：示意路径
    static readonly string preset = Environment.GetEnvironmentVariable("PANE_DESIGN_OCR") ?? "none";
    public static OcrSample Shared { get; } = new();

    OcrModelState state;
    CancellationTokenSource? running;

    OcrSample()
    {
        string dir = DefaultDir;
        state = preset switch
        {
            "ready" => Installed(dir, true),
            "downloading" => new(OcrModelStatus.Downloading, dir, true, Done: Download * 38 / 100, Total: Download),
            "verifying" => new(OcrModelStatus.Verifying, dir, true),
            "moving" => Installed(dir, true) with { Status = OcrModelStatus.Moving, Done = Model * 55 / 100, Total = Model },
            "damaged" => Installed(dir, true) with { Status = OcrModelStatus.Damaged },
            "missing" => Installed(@"E:\Pane OCR", false) with { Status = OcrModelStatus.Missing },   // 不翻译：示意路径
            "failed" => new(OcrModelStatus.Failed, dir, true, Error: Strings.Settings_Ocr_ErrorNetwork),
            _ => new(OcrModelStatus.NotInstalled, dir, true),
        };
    }

    static OcrModelState Installed(string dir, bool isDefault) => new(OcrModelStatus.Ready, dir, isDefault, Version, Model, Engine);

    public OcrModelState State => state;
    public IReadOnlyList<OcrPackInfo> Packs { get; } = [new("cjk", OcrPackKind.Base, Version, "PP-OCRv6 small", ["zh-Hans", "zh-Hant", "en", "ja"], Download, Model, Engine)];
    public string DefaultDirectory => DefaultDir;
    public event EventHandler? Changed;

    void Set(OcrModelState next) { state = next; Changed?.Invoke(this, EventArgs.Empty); }

    public async Task DownloadAsync(CancellationToken cancellationToken)
    {
        if (state.Status == OcrModelStatus.Ready || state.Busy) return;
        var before = state with { Error = null };
        using var cts = running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            for (int step = 0; step <= 16; step++)
            {
                Set(before with { Status = OcrModelStatus.Downloading, Done = Download * step / 16, Total = Download });
                await Task.Delay(250, cts.Token);
            }
            Set(before with { Status = OcrModelStatus.Verifying, Done = 0, Total = 0 });
            await Task.Delay(600, cts.Token);
            Set(Installed(before.Directory, before.IsDefaultDirectory));
        }
        catch (OperationCanceledException) { Set(before); throw; }
        finally { running = null; }
    }

    public void Cancel()
    {
        if (running != null) running.Cancel();
        else if (state.Status == OcrModelStatus.Moving) Set(Installed(state.Directory, state.IsDefaultDirectory));
        else if (state.Busy) Set(new(OcrModelStatus.NotInstalled, state.Directory, state.IsDefaultDirectory));
    }

    public Task<OcrFolderCheck> CheckFolderAsync(string? folder, CancellationToken cancellationToken)
    {
        var dir = folder is null ? DefaultDirectory : Path.Combine(folder, "Pane OCR");
        return Task.FromResult(Environment.GetEnvironmentVariable("PANE_DESIGN_OCR_FOLDER") switch
        {
            "haspack" => new OcrFolderCheck(dir, OcrFolderVerdict.HasPack, 120L << 30, Version),
            "unusable" => new OcrFolderCheck(dir, OcrFolderVerdict.Unusable, 0, Problem: Strings.Settings_Ocr_FolderNetwork),
            _ => new OcrFolderCheck(dir, OcrFolderVerdict.Usable, 120L << 30),
        });
    }

    public async Task MoveAsync(string? directory, OcrMoveMode mode, CancellationToken cancellationToken)
    {
        var target = directory ?? DefaultDir;
        bool isDefault = directory is null || string.Equals(directory, DefaultDir, StringComparison.OrdinalIgnoreCase);
        var before = state with { Error = null };
        if (mode == OcrMoveMode.Switch) { Set(new(OcrModelStatus.NotInstalled, target, isDefault)); return; }
        if (mode == OcrMoveMode.Reuse) { Set(Installed(target, isDefault)); return; }
        using var cts = running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            for (int step = 0; step <= 8; step++)
            {
                Set(before with { Status = OcrModelStatus.Moving, Done = Model * step / 8, Total = Model });
                await Task.Delay(250, cts.Token);
            }
            Set(Installed(target, isDefault));
        }
        catch (OperationCanceledException) { Set(before); throw; }
        finally { running = null; }
    }

    public Task<long> DeleteAsync(CancellationToken cancellationToken)
    {
        long freed = state.ModelBytes + state.EngineBytes;
        Set(new(OcrModelStatus.NotInstalled, state.Directory, state.IsDefaultDirectory));
        return Task.FromResult(freed);
    }

    /// <summary>假的识别结果：等 0.6 秒（看得到「正在识别文字…」），按引擎设置、模型状态和 PANE_DESIGN_OCR_RESULT 给结果。</summary>
    public async Task<OcrRecognitionResult> RecognizeAsync(OcrEngineKind engine, CancellationToken cancellationToken)
    {
        await Task.Delay(600, cancellationToken);
        var result = Environment.GetEnvironmentVariable("PANE_DESIGN_OCR_RESULT") ?? "auto";
        if (result == "unavailable") return OcrRecognitionResult.FromSystem(null, state.Installed ? OcrFallback.Damaged : OcrFallback.NotInstalled);
        bool offline = engine == OcrEngineKind.Offline && state.Status == OcrModelStatus.Ready && result is not ("system" or "failed");
        var fallback = result == "failed" ? OcrFallback.Failed
            : engine == OcrEngineKind.System || offline ? OcrFallback.None
            : state.Status switch
            {
                OcrModelStatus.Damaged => OcrFallback.Damaged,
                OcrModelStatus.Missing => OcrFallback.Missing,
                OcrModelStatus.Downloading or OcrModelStatus.Verifying or OcrModelStatus.Moving => OcrFallback.Busy,
                _ => OcrFallback.NotInstalled,
            };
        if (result == "notext")
            return new(OcrOutcome.NoText, "", offline ? OcrEngineKind.Offline : OcrEngineKind.System, [], offline ? "PP-OCRv6 small " + Version : null, fallback);
        // 不翻译：演示数据（中英日混排、代码）
        const string text = "会议纪要 2026-12-07\n订单 AB-1024 已完成，请于明天下午三点前确认。\nThe build passed on all 3 runners.\n明日の会議は 15:00 からです。\ntotal += items[i];";
        var lines = text.Split('\n').Select((line, i) => new OcrTextLine(line, new ScreenRect(24, 24 + i * 36, 560, 28), offline ? 0.97 : null)).ToList();
        return new(OcrOutcome.Text, text, offline ? OcrEngineKind.Offline : OcrEngineKind.System, lines,
            offline ? "PP-OCRv6 small " + Version : null, fallback, result == "failed" ? Strings.Ocr_EngineTimeout : null);
    }
}
