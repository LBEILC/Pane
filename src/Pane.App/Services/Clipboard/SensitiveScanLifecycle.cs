using Pane.Contracts;

namespace Pane.Services.Clipboard;

/// <summary>
/// 敏感识别补扫跟随 Agent 能力的生命周期（任务 200 第九节、6.6）：
/// Agent 能力启用且剪贴板能力在跑时补扫（同时打开复制时识别）；Agent 停用、剪贴板停用或 Pane 退出时停下。
/// 停下后再启用从没扫过的条目续扫（靠每条的识别版本号）。剪贴板历史换了实例（剪贴板能力重启）就换一个补扫。
/// </summary>
internal sealed class SensitiveScanLifecycle(Func<ClipboardHistory, ClipboardSensitiveScanner> create) : IDisposable
{
    readonly object gate = new();
    ClipboardSensitiveScanner? scanner;
    ClipboardHistory? history;

    /// <summary>当前补扫（设置分区显示进度用，阶段二）；剪贴板能力没在跑时为 null。</summary>
    public ISensitiveScan? Scan { get { lock (gate) return scanner; } }
    internal ClipboardSensitiveScanner? Scanner { get { lock (gate) return scanner; } }
    public event EventHandler? Changed;

    /// <param name="agentEnabled">Agent 能力此刻是否启用。</param>
    /// <param name="current">剪贴板历史；剪贴板能力停用或正在停用时传 null。</param>
    public void Sync(bool agentEnabled, ClipboardHistory? current)
    {
        bool changed = false;
        lock (gate)
        {
            if (scanner != null && !ReferenceEquals(history, current))
            {
                scanner.Dispose();
                scanner = null; history = null; changed = true;
            }
            if (!agentEnabled || current == null) scanner?.Stop();
            else
            {
                if (scanner == null) { scanner = create(current); history = current; changed = true; }
                if (!scanner.IsEnabled) scanner.Start();
            }
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Sync(false, null);
}
