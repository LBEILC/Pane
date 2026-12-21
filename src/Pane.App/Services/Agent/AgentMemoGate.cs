using Pane.Contracts;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>等待备忘录服务就绪的结果。ModuleDisabled = 备忘录能力已停用；Notes = null 且非停用表示超时或加载失败。</summary>
internal readonly record struct AgentMemoAccess(INoteStore? Notes, bool ModuleDisabled);

/// <summary>
/// 密钥库从备忘录取值的来源（任务 200 5.4、6.7）：产品里由 <see cref="AgentMemoGate"/> 接入 <see cref="INoteStore"/>；
/// 测试可换成假实现。只在 Pane 进程内使用，不在界面契约里。
/// </summary>
internal interface ISecretMemoSource
{
    /// <summary>备忘录能力此刻是否启用。停用时 --from-memo 报 module_disabled。</summary>
    bool Enabled { get; }

    /// <summary>等待备忘录服务就绪，最多 timeout。就绪返回 true；能力停用或超时返回 false。</summary>
    Task<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken token);

    /// <summary>按 id 取出备忘录并现场按规则 2、3 识别敏感片段（6.7）。不存在或未就绪时返回 null。</summary>
    (Note Note, IReadOnlyList<SensitivePart> Parts)? Evaluate(string id);
}

/// <summary>
/// Agent 各备忘录命令（memo * 与 secret add --from-memo）共用的备忘录就绪等待门控（任务 200 3.4、第十四节）。
/// 参照 <see cref="AgentClipboardGate"/>：冷启动时事件驱动等待备忘录加载完成（上限 25 秒，短于入口 30 秒读超时）。
/// </summary>
internal sealed class AgentMemoGate : ISecretMemoSource
{
    /// <summary>Pane 内等备忘录就绪的统一上限（25 秒，短于入口 30 秒读超时）。</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(25);

    readonly object gate = new();
    readonly Func<bool> enabled;
    readonly Func<bool>? failed;
    readonly Func<bool> entropyDetection;
    INoteStore? notes;
    bool modulesInitialized;
    TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AgentMemoGate(Func<bool> enabled, Func<bool>? failed = null, Func<bool>? entropyDetection = null)
    {
        this.enabled = enabled;
        this.failed = failed;
        this.entropyDetection = entropyDetection ?? (() => true);
    }

    public bool Enabled => enabled();

    /// <summary>备忘录服务就绪或停用时调用；立即唤醒所有等待中的 Agent 命令。</summary>
    public void SetNotes(INoteStore? value)
    {
        TaskCompletionSource prev;
        lock (gate)
        {
            notes = value;
            prev = signal;
            signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        prev.TrySetResult();
    }

    /// <summary>全部能力模块初始化结束后调用；避免备忘录未启动或启动失败时命令干等。</summary>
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

    INoteStore? ReadyNotes()
    {
        lock (gate) return notes;
    }

    /// <summary>等待备忘录服务就绪（超时由调用方传入的 token 控制）。</summary>
    public async Task<AgentMemoAccess> WaitAsync(CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (notes is { } ready) return new(ready, false);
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

    /// <summary>在指定上限内等待备忘录就绪；超时返回未就绪（不抛异常），调用方取消则向上抛 OperationCanceledException。</summary>
    public async Task<AgentMemoAccess> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        if (timeout <= TimeSpan.Zero)
        {
            if (ReadyNotes() is { } ready) return new(ready, false);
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

    // ---------------- ISecretMemoSource ----------------

    async Task<bool> ISecretMemoSource.WaitReadyAsync(TimeSpan timeout, CancellationToken token) =>
        (await WaitAsync(timeout, token).ConfigureAwait(false)).Notes != null;

    (Note Note, IReadOnlyList<SensitivePart> Parts)? ISecretMemoSource.Evaluate(string id)
    {
        var store = ReadyNotes();
        if (store == null) return null;
        var note = store is Services.Memo.NoteStore real ? real.Find(id) : store.All.FirstOrDefault(n => n.Id == id);
        if (note == null) return null;
        var parts = AgentMemoCommands.EvaluateParts(note.Text, entropyDetection());
        return (note, parts);
    }
}
