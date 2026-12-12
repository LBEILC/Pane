// 设置窗口：截图 →「文字识别」组（设计负责人，2026-12-07，PANE-46，issue 117，任务 190，docs/design.md「离线文字识别」）。
// 服务有离线能力（app.OcrModels 不为 null）才出这一组：
// - 识别引擎：离线增强 / 系统自带（装了模型才出；选了离线但模型不可用时说明暂用系统自带）；
// - 离线增强模型：按状态显示说明和按钮——下载 / 正在下载（取消）/ 正在校验（取消）/ 正在移动（取消）/ 就绪（删除，点两次）/
//   不完整（修复、删除）/ 找不到（重新下载）/ 下载失败（重试）；
// - 保存位置：更改（FolderPicker 选父文件夹，服务检查后：已有完整的包 → 确认「直接使用」；当前有可用的包 → 确认「移动」；否则直接换位置）、
//   打开文件夹、恢复默认。确认不弹对话框，在组里多出一行（同「数据」页的做法）；忙的时候不能换位置。
// 结果（移动到哪、释放了多少、失败原因）临时写在组说明里，6 秒后恢复。
using Microsoft.UI.Xaml;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Settings;

namespace Pane.Views;

public sealed partial class SettingsView
{
    IOcrModelManager? ocrWatched;
    OcrFolderCheck? ocrPending;      // 选了新位置、等用户确认（直接使用 / 移动）
    bool ocrDeleteArmed;             // 点了一次「删除」，等第二次确认
    string? ocrNote;                 // 组说明临时换成结果

    void RenderOcr()
    {
        if (app.OcrModels is not { } models) return;
        if (ocrWatched != models)
        {
            if (ocrWatched != null) ocrWatched.Changed -= OnOcrChanged;
            ocrWatched = models;
            models.Changed += OnOcrChanged;
        }
        var state = models.State;
        var pack = models.Packs.Count > 0 ? models.Packs[0] : null;
        var rows = new List<FrameworkElement>();

        // 识别引擎：装了模型才有得选
        if (state.Installed)
        {
            var engine = app.Store.Current.Screenshot.OcrOptions.Engine;
            var seg = Seg([("Offline", Strings.Settings_Ocr_EngineOffline), ("System", Strings.Settings_Ocr_EngineSystem)], engine.ToString(),
                v => { SaveOcr(x => x with { Engine = Enum.Parse<OcrEngineKind>(v) }); Later(0); });
            rows.Add(engine == OcrEngineKind.Offline && state.Status is OcrModelStatus.Damaged or OcrModelStatus.Missing
                ? Row(Strings.Settings_Ocr_Engine, Strings.Settings_Ocr_EngineDescription, Status(false, Strings.Settings_Ocr_EngineFallback), seg)
                : Row(Strings.Settings_Ocr_Engine, Strings.Settings_Ocr_EngineDescription, seg));
        }

        rows.Add(OcrModelRow(models, state, pack));
        rows.Add(OcrLocationRow(models, state));
        if (ocrPending is { } pending && !state.Busy) rows.Add(OcrConfirmRow(pending, state));

        Group(Strings.Settings_Ocr_Group, rows.ToArray(), ocrNote ?? string.Format(Strings.Settings_Ocr_Note, SizeText(pack?.EngineBytes ?? 0)));
    }

    FrameworkElement OcrModelRow(IOcrModelManager models, OcrModelState state, OcrPackInfo? pack)
    {
        var label = Strings.Settings_Ocr_Model;
        var about = pack is null ? null : string.Format(Strings.Settings_Ocr_ModelDescription, SizeText(pack.DownloadBytes), SizeText(pack.ModelBytes + pack.EngineBytes));
        var cancel = Button(Strings.Common_Cancel, null, models.Cancel);
        var download = (string text, string? glyph) => Button(text, glyph, () => _ = OcrRun(t => models.DownloadAsync(t)));
        switch (state.Status)
        {
            case OcrModelStatus.Downloading:
                return Row(label, string.Format(Strings.Settings_Ocr_Downloading, SizeText(state.Done), SizeText(state.Total)), Chip(Percent(state)), cancel);
            case OcrModelStatus.Verifying:
                return Row(label, Strings.Settings_Ocr_Verifying, cancel);
            case OcrModelStatus.Moving:
                return Row(label, string.Format(Strings.Settings_Ocr_Moving, SizeText(state.Done), SizeText(state.Total)), Chip(Percent(state)), cancel);
            case OcrModelStatus.Ready:
                return Row(label, string.Format(Strings.Settings_Ocr_Ready, ModelName(pack, state), SizeText(state.ModelBytes + state.EngineBytes)), OcrDeleteButton(models));
            case OcrModelStatus.Damaged:
                return Row(label, ModelName(pack, state), Status(false, Strings.Settings_Ocr_Damaged), download(Strings.Settings_Ocr_Repair, "fix"), OcrDeleteButton(models));
            case OcrModelStatus.Missing:
                return Row(label, ModelName(pack, state), Status(false, Strings.Settings_Ocr_Missing), download(Strings.Settings_Ocr_Redownload, "download"));
            case OcrModelStatus.Failed:
                return Row(label, about, Status(false, string.Format(Strings.Settings_Ocr_Failed, state.Error ?? Strings.Common_TryAgain)), download(Strings.Common_Retry, "refresh"));
            default:
                return Row(label, about, download(Strings.Settings_Ocr_Download, "download"));
        }
    }

    static string Percent(OcrModelState s) => s.Total > 0 ? $"{s.Done * 100 / s.Total}%" : "0%";

    // 「PP-OCRv6 small 2026.12.1」：模型名来自清单，版本是已装的那份（可能比清单旧）
    static string ModelName(OcrPackInfo? pack, OcrModelState s) => string.Join(' ', new[] { pack?.Model, s.Version ?? pack?.Version }.Where(x => x is { Length: > 0 }));

    // 删除：点两次（3 秒内），同「数据」页清理
    FrameworkElement OcrDeleteButton(IOcrModelManager models) => Button(ocrDeleteArmed ? Strings.Settings_Ocr_ConfirmDelete : Strings.Common_Delete, "trash", () =>
    {
        if (!ocrDeleteArmed) { ocrDeleteArmed = true; Render(); _ = DisarmOcrDelete(); return; }
        ocrDeleteArmed = false;
        _ = OcrRun(async t => { long freed = await models.DeleteAsync(t); ocrNote = string.Format(Strings.Settings_Ocr_Deleted, SizeText(freed)); });
    });

    async Task DisarmOcrDelete()
    {
        await Task.Delay(3000);
        if (!ocrDeleteArmed) return;
        ocrDeleteArmed = false;
        if (current.Id == "screenshot") Render();
    }

    FrameworkElement OcrLocationRow(IOcrModelManager models, OcrModelState state)
    {
        var where = state.IsDefaultDirectory ? string.Format(Strings.Settings_Data_DefaultLocation, state.Directory) : state.Directory;
        var controls = new List<FrameworkElement>();
        var change = Button(Strings.Common_Change, "folder", () => _ = PickOcrFolder(models));
        Enable(change, !state.Busy);
        controls.Add(change);
        if (!state.IsDefaultDirectory)
        {
            var reset = IconButton("undo", Strings.Common_ResetDefaults, () => _ = ChooseOcrFolder(models, null));
            Enable(reset, !state.Busy);
            controls.Add(reset);
        }
        var open = IconButton("folder-open", Strings.Settings_Memo_OpenFolder, () => OpenFolder(state.Directory));
        Enable(open, Directory.Exists(state.Directory));
        controls.Add(open);
        return Row(Strings.Settings_Ocr_Location, where, controls);
    }

    // 选了文件夹：服务先检查（不写文件），再按情况确认或直接换
    async Task PickOcrFolder(IOcrModelManager models)
    {
        var state = models.State;
        if (await FolderPicker.PickFolderAsync(SettingsWindow, Directory.Exists(state.Directory) ? state.Directory : null, null) is not { } picked) return;
        await ChooseOcrFolder(models, picked);
    }

    async Task ChooseOcrFolder(IOcrModelManager models, string? picked)
    {
        OcrFolderCheck check;
        try { check = await models.CheckFolderAsync(picked, CancellationToken.None); }
        catch (Exception e) { ShowOcrNote(App.FailureReason(e) ?? e.Message); return; }
        ocrPending = null;
        if (check.Verdict == OcrFolderVerdict.Unusable) { ShowOcrNote(check.Problem ?? Strings.Settings_Ocr_FolderNoAccess); return; }
        if (check.Verdict == OcrFolderVerdict.HasPack || models.State.Status == OcrModelStatus.Ready) { ocrPending = check; Render(); return; }
        await OcrMove(models, picked is null ? null : check.Directory, OcrMoveMode.Switch);
    }

    FrameworkElement OcrConfirmRow(OcrFolderCheck check, OcrModelState state)
    {
        var models = app.OcrModels!;
        string? target = string.Equals(check.Directory, models.DefaultDirectory, StringComparison.OrdinalIgnoreCase) ? null : check.Directory;
        var cancel = Button(Strings.Common_Cancel, null, () => { ocrPending = null; Render(); });
        return check.Verdict == OcrFolderVerdict.HasPack
            ? Row("", string.Format(Strings.Settings_Ocr_ReuseFound, check.Version ?? ""), Button(Strings.Settings_Ocr_Use, "check", () => _ = OcrMove(models, target, OcrMoveMode.Reuse)), cancel)
            : Row("", string.Format(Strings.Settings_Ocr_MoveConfirm, SizeText(state.ModelBytes), check.Directory), Button(Strings.Settings_Ocr_Move, "folder", () => _ = OcrMove(models, target, OcrMoveMode.Migrate)), cancel);
    }

    Task OcrMove(IOcrModelManager models, string? directory, OcrMoveMode mode)
    {
        ocrPending = null;
        return OcrRun(async t =>
        {
            await models.MoveAsync(directory, mode, t);
            var dir = models.State.Directory;
            ocrNote = mode switch
            {
                OcrMoveMode.Reuse => string.Format(Strings.Settings_Ocr_Reused, dir),
                OcrMoveMode.Migrate => string.Format(Strings.Settings_Ocr_Moved, dir),
                _ => string.Format(Strings.Settings_Ocr_Switched, dir),
            };
        });
    }

    /// <summary>跑一次下载 / 移动 / 删除。取消不提示；失败把原因写进组说明（下载失败另外在模型行里显示）。</summary>
    async Task OcrRun(Func<CancellationToken, Task> work)
    {
        ocrNote = null;
        Render();
        try { await work(CancellationToken.None); }
        catch (OperationCanceledException) { }
        catch (OcrModelException e) { if (app.OcrModels?.State.Status != OcrModelStatus.Failed) ocrNote = e.Message; }
        catch (Exception e) { ocrNote = App.FailureReason(e) ?? e.Message; }
        if (current.Id == "screenshot") Render();
        if (ocrNote != null) _ = ResetOcrNote();
    }

    void ShowOcrNote(string text) { ocrNote = text; Render(); _ = ResetOcrNote(); }

    async Task ResetOcrNote()
    {
        var note = ocrNote;
        await Task.Delay(6000);
        if (ocrNote != note) return;
        ocrNote = null;
        if (current.Id == "screenshot") Render();
    }

    // 状态、进度变了（界面线程，进度最多每 250 毫秒一次）：在截图页就重建
    void OnOcrChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "screenshot") Later(0); });

    void SaveOcr(Func<OcrSettings, OcrSettings> change) => SaveScreenshot(s => s with { Ocr = change(s.OcrOptions) });
}
