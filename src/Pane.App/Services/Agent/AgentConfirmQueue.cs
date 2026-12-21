using Pane.Contracts;

namespace Pane.Services.Agent;

/// <summary>
/// 确认排队（任务 200 4.4、7.7，PANE-109）：同一时间只弹一个确认，后到的排队，排队时间计入各自的期限。
/// 调用方中途结束（token 取消）时：排队中的直接退出；正在显示的由界面关窗返回 Aborted。两种都抛 OperationCanceledException，
/// 由管道服务记成 aborted。界面没有按期限返回时兜底：期限过后再等 Grace，取消界面的等待并按超时处理。
/// </summary>
internal sealed class AgentConfirmQueue(Func<IAgentConfirm?> confirm, TimeProvider? clock = null)
{
    readonly SemaphoreSlim turn = new(1, 1);
    readonly TimeProvider clock = clock ?? TimeProvider.System;
    int queued;   // 正在等轮到自己的请求数（不含正在显示的那个）

    /// <summary>界面没按期限关窗时的兜底宽限。</summary>
    internal TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>此刻有没有确认界面（演示模式、测试没接时为 false，命令回 permission_unsupported）。</summary>
    public bool Available => confirm() != null;

    public DateTimeOffset Now => clock.GetLocalNow();

    /// <summary>
    /// 问用户。返回 AllowOnce / AlwaysAllow / Deny / Canceled / TimedOut；调用方中止时抛 OperationCanceledException。
    /// </summary>
    public async Task<AgentConfirmChoice> AskAsync(AgentConfirmRequest request, CancellationToken token)
    {
        var ui = confirm() ?? throw new InvalidOperationException("没有确认界面"); // 不翻译：调用错误
        TimeSpan Left() => request.Deadline - clock.GetLocalNow();
        if (Left() <= TimeSpan.Zero) return AgentConfirmChoice.TimedOut;
        Report(ui, Interlocked.Increment(ref queued));
        bool entered;
        try { entered = await turn.WaitAsync(Positive(Left()), token).ConfigureAwait(false); }
        finally { Report(ui, Interlocked.Decrement(ref queued)); }
        // 排队到期限还没轮到：不弹窗，直接按超时处理。
        if (!entered) return AgentConfirmChoice.TimedOut;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Left() <= TimeSpan.Zero) return AgentConfirmChoice.TimedOut;
            Report(ui, Volatile.Read(ref queued));
            using var asking = CancellationTokenSource.CreateLinkedTokenSource(token);
            var answer = ui.AskAsync(request, asking.Token);
            var backstop = Task.Delay(Positive(Left() + Grace), clock, token);
            if (await Task.WhenAny(answer, backstop).ConfigureAwait(false) != answer)
            {
                token.ThrowIfCancellationRequested();
                // 界面没按期限返回：让它关窗，按超时处理。
                asking.Cancel();
                try { await answer.ConfigureAwait(false); } catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
                return AgentConfirmChoice.TimedOut;
            }
            var choice = await answer.ConfigureAwait(false);
            if (choice == AgentConfirmChoice.Aborted || token.IsCancellationRequested) throw new OperationCanceledException(token);
            return choice;
        }
        finally { turn.Release(); }
    }

    static TimeSpan Positive(TimeSpan span) => span <= TimeSpan.Zero ? TimeSpan.Zero : span;

    static void Report(IAgentConfirm ui, int count)
    {
        try { ui.QueueChanged(Math.Max(0, count)); }
        catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
    }
}
