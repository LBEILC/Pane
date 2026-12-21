using Pane.Contracts;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>
/// 密钥库从剪贴板历史取条目的适配器（任务 200 5.4）：直接用 ClipboardHistory，取条目时走当场识别兜底（EnsureSensitivity，6.6）。
/// 产品运行态由 App 直接共用 AgentClipboardGate（事件驱动等待）；本适配器留给测试按委托接入 ClipboardHistory，
/// 仍复用 AgentClipboardGate.PollReadyAsync 的统一就绪等待逻辑。
/// </summary>
internal sealed class ClipboardSecretSource(Func<ClipboardHistory?> history, Func<bool> enabled) : ISecretClipSource
{
    public bool Enabled => enabled();

    ClipboardHistory? Ready() => history() is { Ready.IsCompletedSuccessfully: true } current ? current : null;

    public Task<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken token) =>
        AgentClipboardGate.PollReadyAsync(history, enabled, timeout, token);

    public ClipEntry? Evaluate(string id) => Ready()?.EnsureSensitivity(id);

    public void Remove(string id) => Ready()?.Delete(id);
}
