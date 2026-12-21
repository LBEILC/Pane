using System.Globalization;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Agent;

// 「用前确认」档位（任务 200 4.4、5.4、7.7，PANE-109）：get / run / test / remove / add --replace 用到 confirm 档位的密钥时，
// 由 Pane 弹玻璃确认面板（PANE-100），命令行阻塞等待。run 一次请求里涉及的全部「用前确认」密钥合并成一个确认。
// 允许一次只放行这一次；总是允许把这次涉及的每一条改回「直接用」再放行（第十三节第 3 条，不做按调用程序的授权表）；
// 拒绝 / 关窗或 Esc / 超时分别回 confirm_denied / confirm_canceled / confirm_timeout（退出码 5）；调用方中止记 aborted。
internal static class SecretConfirm
{
    /// <summary>默认确认期限（秒，4.4）。</summary>
    public const int DefaultTimeout = 90;

    /// <summary>--timeout 的值（已由 CheckTimeout 校验过），没给为默认 90 秒。</summary>
    public static int Seconds(string? text) =>
        text != null && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ? seconds : DefaultTimeout;

    /// <summary>这些密钥里有没有要确认的（不认识的档位读成 Confirm，按更安全的一边）。</summary>
    public static bool Needed(IEnumerable<SecretInfo> secrets) => secrets.Any(s => s.Permission != SecretPermission.Direct);

    /// <summary>
    /// 确认 secrets 里「用前确认」的那些（去重，按出现顺序）。没有要确认的直接放行（返回 null）。
    /// 允许返回 null；否则返回要回给调用方的错误。调用方中止时抛 OperationCanceledException（管道服务记 aborted）。
    /// 期限从收到请求算起（排队时间、此前等剪贴板就绪的时间都计入）。
    /// </summary>
    public static async Task<AgentOutcome?> CheckAsync(AgentInvocation invocation, SecretVault vault, AgentConfirmQueue? queue,
        IEnumerable<SecretInfo> secrets, int timeoutSeconds, CancellationToken token)
    {
        var needs = secrets.Where(s => s.Permission != SecretPermission.Direct).DistinctBy(s => s.Id).ToList();
        if (needs.Count == 0) return null;
        // 没有确认界面（演示、没接确认的测试）：同阶段一，回 permission_unsupported。
        if (queue is not { Available: true }) return invocation.Fail("permission_unsupported");
        var connection = invocation.Connection;
        var deadline = (connection.ReceivedAt ?? queue.Now) + TimeSpan.FromSeconds(timeoutSeconds);
        var caller = connection.Caller ?? AgentCaller.Unknown;
        var request = new AgentConfirmRequest(invocation.Command.Name, needs, caller.Chain, caller.Label, connection.Program, deadline);
        // 等待通知只在开始等待时发一条（3.2）；入口写到标准错误，Agent 不解析。
        int left = Math.Max(1, (int)Math.Ceiling((deadline - queue.Now).TotalSeconds));
        try { await connection.SendWaitingAsync("confirm", string.Format(CultureInfo.CurrentCulture, Strings.Agent_Waiting_Confirm, left)).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidDataException) { }
        var choice = await queue.AskAsync(request, token).ConfigureAwait(false);
        switch (choice)
        {
            case AgentConfirmChoice.AllowOnce:
                return null;
            case AgentConfirmChoice.AlwaysAllow:
                foreach (var secret in needs) AllowDirect(vault, secret.Id);
                return null;
            case AgentConfirmChoice.Deny:
                return invocation.Fail("confirm_denied");
            case AgentConfirmChoice.Canceled:
                return invocation.Fail("confirm_canceled");
            case AgentConfirmChoice.TimedOut:
                return invocation.Fail("confirm_timeout");
            default:
                throw new OperationCanceledException(token);
        }
    }

    /// <summary>
    /// 「总是允许」：把这一条的档位改回直接用，其余字段不动（不认识的类型原值保留）。
    /// 改不成（期间被删、写盘失败、能力被停用）不影响这一次放行：用户已经点了允许，下次再用时仍会确认。
    /// </summary>
    static void AllowDirect(SecretVault vault, string id)
    {
        try
        {
            if (vault.All.FirstOrDefault(s => s.Id == id) is not { } info || info.Permission == SecretPermission.Direct) return;
            vault.Update(id, new SecretDraft(info.Name, info.Type, info.Service, info.Description, info.Endpoint, info.Tags, SecretPermission.Direct));
        }
        catch (Exception error) when (error is SecretVaultException or InvalidOperationException) { }
    }
}
