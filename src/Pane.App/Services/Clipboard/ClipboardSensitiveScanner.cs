using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;

namespace Pane.Services.Clipboard;

/// <summary>
/// 剪贴板敏感识别后台补扫与当场识别服务（任务 200 6.6 节）。
/// - 后台低优先级线程运行，每批 200 条，批间让出，不持有历史锁做识别；
/// - 可中断、可续扫（依赖每条的 ClipSensitivity.Version，不另写进度文件）；
/// - 跟随 Agent 能力生命周期（SensitiveScanLifecycle），进度直接用契约类型 SensitiveScanState（PANE-98 统一）。
/// </summary>
internal sealed class ClipboardSensitiveScanner : IDisposable, ISensitiveScan
{
    readonly ClipboardHistory history;
    readonly SettingsStore settings;
    readonly int batchSize;
    readonly int persistIntervalMs;
    readonly int batchYieldMs;
    readonly object gate = new();

    SensitiveScanState state = new(SensitiveScanStatus.Idle, 0, 0, 0, null, null);
    CancellationTokenSource? runCts;
    Thread? worker;
    TaskCompletionSource? idleTcs;
    bool enabled;
    bool disposed;

    public ClipboardSensitiveScanner(
        ClipboardHistory history,
        SettingsStore settings,
        int batchSize = 200,
        int persistIntervalMs = 10_000,
        int batchYieldMs = 1)
    {
        this.history = history;
        this.settings = settings;
        this.batchSize = Math.Max(1, batchSize);
        this.persistIntervalMs = Math.Max(200, persistIntervalMs);
        this.batchYieldMs = Math.Max(0, batchYieldMs);
    }

    /// <summary>补扫进度（契约 SensitiveScanState，任务 200 11.4；设置分区直接显示）。</summary>
    public SensitiveScanState State { get { lock (gate) return state; } }

    public bool IsEnabled { get { lock (gate) return enabled; } }
    public event EventHandler? Changed;

    /// <summary>
    /// 启用敏感识别并启动后台补扫（能力从停用变为启用、或识别版本升级时调用）。
    /// 中途停用后再次调用会从未扫过的条目自动续扫。
    /// </summary>
    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            enabled = true;
        }
        history.SetSensitiveEnabled(true);
        LaunchScan();
    }

    /// <summary>
    /// 停用敏感识别并安全中断补扫（能力停用或 Pane 退出时调用）；已扫批次会立刻触发落盘以便下次续扫。
    /// </summary>
    public void Stop()
    {
        Thread? toJoin;
        lock (gate)
        {
            enabled = false;
            runCts?.Cancel();
            toJoin = worker;
        }
        history.SetSensitiveEnabled(false);

        if (toJoin != null && toJoin != Thread.CurrentThread)
            toJoin.Join();

        bool notify = false;
        lock (gate)
        {
            if (state.Status == SensitiveScanStatus.Running)
            {
                state = state with { Status = SensitiveScanStatus.Idle };
                notify = true;
            }
        }
        if (notify) RaiseChanged();
    }

    /// <summary>
    /// 重新扫描全部历史（设置里切换「高熵长串识别」后调用）。保留每条的手动标记，重扫过程中不清除旧敏感结论。
    /// </summary>
    public void Restart()
    {
        Thread? toJoin;
        bool wasEnabled;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            wasEnabled = enabled;
            runCts?.Cancel();
            toJoin = worker;
        }
        if (toJoin != null && toJoin != Thread.CurrentThread)
            toJoin.Join();

        history.ResetSensitivityVersionsForRescan();
        if (wasEnabled)
        {
            history.SetSensitiveEnabled(true);
            LaunchScan();
        }
    }

    /// <summary>当场识别兜底（6.6）：单条条目尚无当前版本识别结果时立即计算并返回最新 ClipEntry。</summary>
    public ClipEntry? EnsureEvaluated(string id) => history.EnsureSensitivity(id);

    /// <summary>批量当场识别兜底，供 clip list / search 一次核对当前页。</summary>
    public IReadOnlyDictionary<string, ClipEntry> EnsureEvaluatedBatch(IReadOnlyList<string> ids) =>
        history.EnsureSensitivityBatch(ids);

    /// <summary>等待当前后台补扫轮次结束（供测试与诊断使用）。</summary>
    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        Task? pending;
        lock (gate) pending = idleTcs?.Task;
        return pending == null ? Task.CompletedTask : pending.WaitAsync(cancellationToken);
    }

    void LaunchScan()
    {
        CancellationTokenSource cts;
        TaskCompletionSource tcs;
        Thread thread;
        lock (gate)
        {
            if (disposed || !enabled) return;
            if (worker is { IsAlive: true }) return;

            cts = new CancellationTokenSource();
            runCts = cts;
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            idleTcs = tcs;
            thread = new Thread(() => RunLoop(cts, tcs))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "Pane sensitive scan"
            };
            worker = thread;
        }
        thread.Start();
    }

    void RunLoop(CancellationTokenSource cts, TaskCompletionSource tcs)
    {
        var token = cts.Token;
        int scanned = 0;
        int found = 0;
        int unpersisted = 0;
        try
        {
            // 等待历史从硬盘加载完成；等待期间可随时响应取消。
            history.Ready.Wait(token);

            int total = history.CountPendingScan();
            if (total == 0)
            {
                UpdateState(new SensitiveScanState(SensitiveScanStatus.Done, 0, 0, 0, DateTimeOffset.UtcNow, null));
                return;
            }

            UpdateState(new SensitiveScanState(SensitiveScanStatus.Running, 0, total, 0, null, null));

            var workBuffer = new List<SensitiveWorkItem>(batchSize);
            var evalBuffer = new List<(SensitiveWorkItem Item, ClipSensitivity Result)>(batchSize);
            int cursor = 0;
            long lastPersistTick = Environment.TickCount64;

            while (!token.IsCancellationRequested)
            {
                int taken = history.TakeScanBatch(workBuffer, batchSize, ref cursor);
                if (taken == 0) break;

                bool entropy = settings.Current.Agent.EntropyDetection;
                evalBuffer.Clear();
                for (int i = 0; i < workBuffer.Count; i++)
                {
                    if (token.IsCancellationRequested) break;
                    var item = workBuffer[i];
                    var result = SensitiveDetector.Evaluate(item.Kind, item.Text, item.Markers, item.Manual, entropy);
                    evalBuffer.Add((item, result));
                }

                // 立即释放对工作文本的引用，保持峰值工作集低位。
                workBuffer.Clear();

                if (evalBuffer.Count > 0)
                {
                    unpersisted += evalBuffer.Count;
                    long nowTick = Environment.TickCount64;
                    bool shouldPersist = nowTick - lastPersistTick >= persistIntervalMs || token.IsCancellationRequested;
                    var (applied, newlySensitive) = history.ApplyScanBatch(evalBuffer, scheduleSave: shouldPersist);
                    evalBuffer.Clear();

                    if (shouldPersist)
                    {
                        unpersisted = 0;
                        lastPersistTick = nowTick;
                    }
                    scanned += applied;
                    found += newlySensitive;
                    int effectiveTotal = Math.Max(total, scanned);
                    UpdateState(new SensitiveScanState(SensitiveScanStatus.Running, scanned, effectiveTotal, found, null, null));
                }
                else
                {
                    evalBuffer.Clear();
                }

                if (token.IsCancellationRequested) break;
                if (batchYieldMs > 0) token.WaitHandle.WaitOne(batchYieldMs);
                else Thread.Yield();
            }

            if (unpersisted > 0) history.FlushSensitivePersist();

            if (token.IsCancellationRequested)
            {
                UpdateState(new SensitiveScanState(SensitiveScanStatus.Idle, scanned, Math.Max(total, scanned), found, null, null));
            }
            else
            {
                UpdateState(new SensitiveScanState(SensitiveScanStatus.Done, scanned, Math.Max(total, scanned), found, DateTimeOffset.UtcNow, null));
            }
        }
        catch (OperationCanceledException)
        {
            if (unpersisted > 0) history.FlushSensitivePersist();
            UpdateState(State with { Status = SensitiveScanStatus.Idle });
        }
        catch (Exception ex)
        {
            if (unpersisted > 0) history.FlushSensitivePersist();
            UpdateState(new SensitiveScanState(SensitiveScanStatus.Failed, scanned, Math.Max(State.Total, scanned), found, null, string.Format(Strings.Settings_Agent_ScanFailedReason, ex.GetType().Name)));
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(runCts, cts))
                {
                    runCts = null;
                    worker = null;
                    idleTcs = null;
                }
            }
            cts.Dispose();
            tcs.TrySetResult();
        }
    }

    void UpdateState(SensitiveScanState next)
    {
        lock (gate) state = next;
        RaiseChanged();
    }

    void RaiseChanged()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
            try { ((EventHandler)handler)(this, EventArgs.Empty); } catch (Exception) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        Stop();
    }
}
