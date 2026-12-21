using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

// PANE-102：敏感识别补扫跟随 Agent 能力的生命周期（任务 200 第九节、6.6）。
// 启用 → 补扫开始；停用 → 停下；再启用 → 从没扫过的接着扫；剪贴板能力停用时不扫。
static partial class Program
{
    static async Task SensitiveLifecycle102Tests()
    {
        string root = TestResults.NewDirectory("102-scan-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults() with { Clipboard = Defaults().Clipboard with { Limit = 5000 } });
        using var history = new ClipboardHistory(settings, new FakeSource(), new FakeWriter(), new FakeImages());
        await history.Ready;
        history.SeedEntriesForTest(GenerateSyntheticHistory(3000, seed: 102));
        int total = history.CountPendingScan();
        Check(total == 3000, $"种子条目都待扫：{total}");

        var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int created = 0;
        using var lifecycle = new SensitiveScanLifecycle(h =>
        {
            created++;
            var s = new ClipboardSensitiveScanner(h, settings, batchSize: 50, persistIntervalMs: 500, batchYieldMs: 2);
            s.Changed += (_, _) => { if (s.State is { Status: SensitiveScanStatus.Running, Scanned: >= 300 }) progress.TrySetResult(); };
            return s;
        });

        // Agent 能力停用、或剪贴板能力没在跑：不补扫，复制时也不识别。
        lifecycle.Sync(false, history);
        Check(lifecycle.Scanner == null && !history.SensitiveEnabled && history.CountPendingScan() == total, "Agent 停用时不补扫");
        lifecycle.Sync(true, null);
        Check(lifecycle.Scanner == null && created == 0, "剪贴板能力停用时不补扫");

        // 启用 → 补扫开始，复制时识别打开。
        lifecycle.Sync(true, history);
        var scanner = lifecycle.Scanner!;
        Check(scanner.IsEnabled && history.SensitiveEnabled, "启用后补扫开始、复制时识别打开");
        await progress.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // 停用 → 停下，已扫的保留。
        lifecycle.Sync(false, history);
        Check(!scanner.IsEnabled && !history.SensitiveEnabled && scanner.State.Status != SensitiveScanStatus.Running, "停用后补扫停下");
        int remaining = history.CountPendingScan();
        Check(remaining > 0 && remaining < total, $"停在中途：剩余 {remaining}/{total}");
        await Task.Delay(300);
        Check(history.CountPendingScan() == remaining, "停下后不再扫");

        // 再启用 → 沿用同一个补扫，只扫剩下的。
        int resumeTotal = -1;
        scanner.Changed += (_, _) => { if (resumeTotal < 0 && scanner.State.Status == SensitiveScanStatus.Running) resumeTotal = scanner.State.Total; };
        lifecycle.Sync(true, history);
        Check(ReferenceEquals(lifecycle.Scanner, scanner) && created == 1, "同一份历史沿用同一个补扫");
        await scanner.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Check(scanner.State.Status == SensitiveScanStatus.Done && resumeTotal == remaining && history.CountPendingScan() == 0,
            $"再启用从没扫过的接着扫：本轮 {resumeTotal}，应为 {remaining}");
        Check(lifecycle.Scan?.State is { Status: SensitiveScanStatus.Done } state && state.Total == remaining, "界面接口 ISensitiveScan 的状态与补扫一致");

        // 剪贴板能力停用（历史即将释放）→ 补扫停下并释放；之后剪贴板重启换新历史时新建补扫。
        lifecycle.Sync(true, null);
        Check(lifecycle.Scanner == null && lifecycle.Scan == null && !history.SensitiveEnabled, "剪贴板停用时补扫停下并释放");
        Console.WriteLine($"SCAN102 total={total} stoppedAt={total - remaining} resumed={resumeTotal}");
    }
}
