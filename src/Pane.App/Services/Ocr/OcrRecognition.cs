using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Windows.Media.Ocr;

namespace Pane.Services.Ocr;

internal static class OcrRecognition
{
    internal static async Task<OcrLayout> Layout(OcrRequest request, OcrEngineKind preference, OcrModelManager manager,
        Func<OcrEngine?> createSystem, CancellationToken ct)
    {
        double? angle = null;
        var result = await Read(request, preference, manager, createSystem, ct, value => angle = value).ConfigureAwait(false);
        return await Task.Run(() => LayoutAnalysis.Build(request.Image, result, angle, ct), ct).ConfigureAwait(false);
    }

    internal static async Task<OcrRecognitionResult> Read(OcrRequest request,OcrEngineKind preference,OcrModelManager manager,
        Func<OcrEngine?> createSystem,CancellationToken ct, Action<double?>? angle = null)
    {
        ct.ThrowIfCancellationRequested();
        OcrFallback reason=OcrFallback.None;
        string? detail=null;
        if((request.Engine??preference)==OcrEngineKind.Offline) {
            var attempt=await Task.Run(()=>manager.TryRead(request.Image,ct),ct).ConfigureAwait(false);
            if(attempt.Result!=null)return attempt.Result;
            reason=attempt.Reason;
            detail=attempt.Detail??reason switch {
                OcrFallback.Missing=>Strings.Settings_Ocr_Missing,OcrFallback.Damaged=>Strings.Settings_Ocr_Damaged,
                OcrFallback.Busy=>Strings.Ocr_FallbackBusy,OcrFallback.NotInstalled=>Strings.Settings_Ocr_EngineFallback,_=>null};
        }
        ct.ThrowIfCancellationRequested();
        var result=await SystemScreenshotOcr.Read(request.Image,createSystem,ct,angle).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return result with {Fallback=reason,Detail=detail};
    }
}
