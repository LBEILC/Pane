using System.Diagnostics;
using Pane.Contracts;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>
/// Agent 各命令（clip list/search/read 与 secret add --from-clip 等）共用的剪贴板就绪等待门控（任务 200 3.4、第十四节）。
/// Pane 启动时管道早于各能力初始化开始监听：剪贴板能力配置为启用时，命令按需事件驱动等待剪贴板历史加载完成
/// （默认上限 25 秒，短于入口的 30 秒读超时），超时或加载失败报 history_unavailable，停用报 module_disabled。
/// </summary>
internal sealed class AgentClipboardGate : ISecretClipSource
{
    /// <summary>Pane 内等剪贴板历史就绪的统一上限（任务 200 3.4、第十四节：25 秒，短于入口 30 秒读超时）。</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(25);

    readonly object gate = new();
    readonly Func<bool> enabled;
    readonly Func<bool>? failed;
    ClipboardHistory? history;
    bool modulesInitialized;
    TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AgentClipboardGate(Func<bool> enabled, Func<bool>? failed = null)
    {
        this.enabled = enabled;
        this.failed = failed;
    }

    public bool Enabled => enabled();

    /// <summary>剪贴板历史就绪或停用时调用；立即唤醒所有等待中的 Agent 命令。</summary>
    public void SetHistory(ClipboardHistory? value)
    {
        TaskCompletionSource prev;
        lock (gate)
        {
            history = value;
            prev = signal;
            signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult();
    }

    /// <summary>全部能力模块初始化结束后调用；避免剪贴板未启动或启动失败时命令继续干等。</summary>
    public void NotifyModulesInitialized()
    {
        TaskCompletionSource prev;
        lock (gate)
        {
            modulesInitialized = true;
            prev = signal;
            signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult();
    }

    ClipboardHistory? ReadyHistory()
    {
        ClipboardHistory? current;
        lock (gate) current = history;
        return current is { Ready.IsCompletedSuccessfully: true } ? current : null;
    }

    /// <summary>等待剪贴板历史就绪（无超时限制，由调用方传入已关联超时的 token）。</summary>
    public async Task<AgentClipboardAccess> WaitAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (history is { Ready.IsCompletedSuccessfully: true } ready) return new(ready, false);
                if (!enabled()) return new(null, true);
                if (modulesInitialized)
                {
                    if (failed?.Invoke() == true) return new(null, false);
                    return new(null, !enabled());
                }
                wait = signal.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>在指定上限内等待剪贴板历史就绪；超时返回未就绪（不抛异常），调用方取消则向上抛 OperationCanceledException。</summary>
    public async Task<AgentClipboardAccess> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        if (timeout <= TimeSpan.Zero)
        {
            if (ReadyHistory() is { } ready) return new(ready, false);
            return new(null, !enabled());
        }
        using var limit = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        try { return await WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(null, !enabled());
        }
    }

    // ---------------- ISecretClipSource ----------------

    async Task<bool> ISecretClipSource.WaitReadyAsync(TimeSpan timeout, CancellationToken token) =>
        (await WaitAsync(timeout, token).ConfigureAwait(false)).Clipboard != null;

    ClipEntry? ISecretClipSource.Evaluate(string id) => ReadyHistory()?.EnsureSensitivity(id);

    void ISecretClipSource.Remove(string id) => ReadyHistory()?.Delete(id);

    /// <summary>供仅有轮询委托的测试适配器复用同一套 25 秒上限与停用/超时语义。</summary>
    internal static async Task<bool> PollReadyAsync(Func<ClipboardHistory?> history, Func<bool> enabled, TimeSpan timeout, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (!enabled()) return false;
            if (history() is { Ready.IsCompletedSuccessfully: true }) return true;
            if (watch.Elapsed >= timeout) return false;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }
}
