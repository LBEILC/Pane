// 「数据」分区的假数据（设计负责人，082）。真实服务没接上时（演示模式，SettingsView.DataStorage 为空）设置页用它。
// 设计预览：PANE_DESIGN_DATA=unavailable 显示「用户选的位置不可用」，=moved 显示已改到别的盘。
// 备忘录位置（198）：PANE_DESIGN_MEMO_FOLDER=unavailable / moved 同上，=confirm 设置页直接显示「已有 .md 文件」的确认；选的文件夹名里带「笔记」时检查结果报 12 个 .md。
using Pane.Contracts;

namespace Pane.DesignData;

// 导入导出（083）：PANE_DESIGN_IMPORT=done / failed 显示上次导入的结果；=preview 设置页直接打开一份导入预览。
public sealed class DataStorageSample : IDataStorage, IDataTransfer, IMemoLocation
{
    public static readonly DataStorageSample Instance = new();

    const string Default = @"C:\Users\你\AppData\Roaming\Pane\clipboard"; // 不翻译：演示数据
    const string Other = @"D:\Pane 数据\Pane"; // 不翻译：演示数据

    LargeFilesLocation location = Environment.GetEnvironmentVariable("PANE_DESIGN_DATA") switch
    {
        "unavailable" => new(Default, true, Other, true),
        "moved" => new(Other, false, Other, false),
        _ => new(Default, true, null, false),
    };
    long cache = 186L << 20, logs = 3L << 20;

    public async Task<StorageReport> MeasureAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(400, cancellationToken);
        return new([
            new(StorageCategory.Settings, 46_080, 2, @"C:\Users\你\AppData\Roaming\Pane"), // 不翻译：演示数据
            new(StorageCategory.Usage, 21_504, 2, @"C:\Users\你\AppData\Roaming\Pane"), // 不翻译：演示数据
            new(StorageCategory.Clipboard, 1_342_177_280, 1_284, Default),
            new(StorageCategory.Memo, 48_640, 37, memo.Path),
            new(StorageCategory.Cache, cache, cache > 0 ? 932 : 0, @"C:\Users\你\AppData\Roaming\Pane"), // 不翻译：演示数据
            new(StorageCategory.Logs, logs, logs > 0 ? 6 : 0, @"C:\Users\你\AppData\Roaming\Pane\logs"), // 不翻译：演示数据
        ]);
    }

    public async Task<long> ClearAsync(StorageCategory category, CancellationToken cancellationToken)
    {
        await Task.Delay(300, cancellationToken);
        long freed;
        if (category == StorageCategory.Cache) { freed = cache; cache = 0; }
        else if (category == StorageCategory.Logs) { freed = logs; logs = 0; }
        else throw new ArgumentException(null, nameof(category));
        Changed?.Invoke(this, EventArgs.Empty);
        return freed;
    }

    public LargeFilesLocation LargeFiles => location;

    public async Task MoveLargeFilesAsync(string? folder, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        for (int i = 1; i <= 20; i++) { await Task.Delay(60, cancellationToken); progress?.Report(i / 20.0); }
        location = folder is null ? new(Default, true, null, false) : new(Path.Combine(folder, "Pane"), false, Path.Combine(folder, "Pane"), false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReuseConfiguredAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (location.Configured is not { } configured) return;
        await MoveLargeFilesAsync(Path.GetDirectoryName(configured), progress, cancellationToken);
    }

    public event EventHandler? Changed;

    // ---------------- 备忘录位置（198）----------------

    const string MemoDefault = @"C:\Users\你\AppData\Roaming\Pane\备忘录"; // 不翻译：演示数据
    const string MemoOther = @"D:\OneDrive\笔记\Pane"; // 不翻译：演示数据

    MemoLocation memo = Environment.GetEnvironmentVariable("PANE_DESIGN_MEMO_FOLDER") switch
    {
        "unavailable" => new(MemoDefault, true, MemoOther, true),
        "moved" => new(MemoOther, false, MemoOther, false),
        _ => new(MemoDefault, true, null, false),
    };

    public MemoLocation Memo => memo;

    public async Task<MemoFolderCheck> CheckMemoFolderAsync(string folder, CancellationToken cancellationToken)
    {
        await Task.Delay(150, cancellationToken);
        return new(null, folder.Contains("笔记", StringComparison.Ordinal) ? 12 : 0); // 不翻译：演示数据
    }

    public async Task MoveMemoAsync(string? folder, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        for (int i = 1; i <= 20; i++) { await Task.Delay(60, cancellationToken); progress?.Report(i / 20.0); }
        memo = folder is null || string.Equals(folder, MemoDefault, StringComparison.OrdinalIgnoreCase) ? new(MemoDefault, true, null, false) : new(folder, false, folder, false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReuseMemoAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (memo.Configured is not { } configured) return;
        await MoveMemoAsync(configured, progress, cancellationToken);
    }

    // ---------------- 导入导出（083）----------------

    const string Backup = @"C:\Users\你\AppData\Roaming\Pane\backups\before-import-20261108-080000.zip"; // 不翻译：演示数据

    DataImportOutcome? lastImport = Environment.GetEnvironmentVariable("PANE_DESIGN_IMPORT") switch
    {
        "done" => new(Backup, null),
        "failed" => new(Backup, "导入失败，数据已恢复原状：IOException (0x80070020)"), // 不翻译：演示数据
        _ => null,
    };

    public static readonly DataImportPreview Preview = new("0.1.443", new DateTimeOffset(2026, 11, 8, 8, 30, 0, TimeSpan.Zero), true, true, 1284, 96);

    public async Task<DataExportResult> ExportAsync(string path, DataExportOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        for (int i = 1; i <= 20; i++) { await Task.Delay(50, cancellationToken); progress?.Report(i / 20.0); }
        return new(path, options.Clipboard == ClipboardExport.WithImages ? 412L << 20 : 2L << 20);
    }

    public async Task<DataImportPreview> InspectAsync(string path, CancellationToken cancellationToken)
    {
        await Task.Delay(300, cancellationToken);
        return Preview;
    }

    public async Task StageImportAsync(string path, DataImportOptions options, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        for (int i = 1; i <= 20; i++) { await Task.Delay(50, cancellationToken); progress?.Report(i / 20.0); }
        lastImport = new(Backup, null);   // 演示模式不重启，直接显示结果
    }

    public DataImportOutcome? LastImport => lastImport;

    public void AcknowledgeImport() => lastImport = null;
}
