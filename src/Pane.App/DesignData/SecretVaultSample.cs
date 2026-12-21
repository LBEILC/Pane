// 界面开发用的密钥库假数据（设计负责人，PANE-99）。只在内存里，值全是假 key，不读写磁盘、不碰真实剪贴板。
// 演示模式没有真实的密钥库服务（App.SecretVault 为 null），设置「Agent 接口」分区和剪贴板「存入密钥库」改用这一份。
// 截图核对：PANE_DESIGN_AGENT 打开演示里的「Agent 接口」能力（App.Modules.cs），取值决定起始状态：
//   list（默认）四条密钥；empty 空的；storage 写操作一律报存储失败；load-failed vault.json 读不出（LoadProblem）；
//   其余状态由设置页按同一个变量就地打开（SettingsView.Agent.cs）。
// 「测试」（PANE-98，阶段二 TestAsync）：OPENAI_API_KEY 有效、DEEPSEEK_API_KEY 被拒、SLACK_WEBHOOK 不支持测试，延迟 0.8 秒模拟网络。
using Pane.Contracts;
using Pane.Localization;

namespace Pane.DesignData;

public sealed class SecretVaultSample : ISecretVault
{
    static SecretVaultSample? shared;
    /// <summary>同一个演示进程里设置页和剪贴板共用一份。</summary>
    public static SecretVaultSample Shared => shared ??= new();

    readonly List<SecretInfo> items = [];
    readonly Dictionary<string, string> values = [];
    readonly HashSet<string> unreadable = [];
    readonly bool failWrites, failLoad;
    int next;

    SecretVaultSample()
    {
        var mode = Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT");
        failWrites = mode == "storage";
        failLoad = mode == "load-failed";
        if (mode is "empty" or "load-failed") return;
        var now = DateTimeOffset.Now;
        // 不翻译：演示数据。值是随手编的假 key，格式像真的，任何服务都不认
        Seed(new SecretInfo("sec_demo_openai", "OPENAI_API_KEY", SecretType.ApiKey, "sk-p…ab12", SecretPermission.Direct, SecretOrigin.AgentClipboard, now.AddDays(-12), now.AddDays(-2))
        { Service = "OpenAI", Description = "个人账号", Endpoint = "https://api.openai.com/v1", Tags = ["ai"], LastUsed = now.AddMinutes(-40), CreatedBy = "claude.exe" },
            "sk-proj-DEMO0000fakeKEYforPaneUIonly0000ab12");
        Seed(new SecretInfo("sec_demo_deepseek", "DEEPSEEK_API_KEY", SecretType.ApiKey, "sk-9…f3c1", SecretPermission.Direct, SecretOrigin.Clipboard, now.AddDays(-5), now.AddDays(-5))
        { Service = "DeepSeek", Endpoint = "https://api.deepseek.com/v1", Tags = ["ai"] },
            "sk-9demo0000notarealkey0000f3c1");
        // 便携版换了电脑：值解不开（点「显示」「复制」时报 Unreadable）
        Seed(new SecretInfo("sec_demo_github", "GITHUB_TOKEN", SecretType.Token, "ghp_…Q7xk", SecretPermission.Direct, SecretOrigin.Manual, now.AddDays(-40), now.AddDays(-40))
        { Service = "GitHub", Description = "只读，CI 用", LastUsed = now.AddDays(-20) }, null);
        Seed(new SecretInfo("sec_demo_slack", "SLACK_WEBHOOK", SecretType.Webhook, "https://hooks.slack.com/…3kXz", SecretPermission.Direct, SecretOrigin.Manual, now.AddDays(-3), now.AddDays(-3))
        { Service = "Slack", Tags = ["通知"] },
            "https://hooks.slack.com/services/T000DEMO/B000DEMO/fakefakefake3kXz");
    }

    void Seed(SecretInfo info, string? value)
    {
        items.Add(info);
        if (value != null) values[info.Id] = value; else unreadable.Add(info.Id);
    }

    public string? LoadProblem => failLoad ? "另一个程序正在使用此文件，进程无法访问。" : null; // 不翻译：演示用的系统错误原文

    public IReadOnlyList<SecretInfo> All => items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public event EventHandler? Changed;

    public SecretInfo Add(SecretDraft draft, string value)
    {
        value = value.Trim();
        Check(draft, null);
        CheckValue(value);
        var now = DateTimeOffset.Now;
        var info = Info(draft, $"sec_demo_{++next}", Hint(value), SecretOrigin.Manual, now) with { };
        items.Add(info);
        values[info.Id] = value;
        Changed?.Invoke(this, EventArgs.Empty);
        return info;
    }

    public SecretFromClip AddFromClip(SecretDraft draft, string clipId, int? part, bool? removeClip)
    {
        Check(draft, null);
        var history = ClipboardSample.Current;
        var clip = history?.Find(clipId) ?? throw new SecretVaultException(SecretProblem.ClipNotFound, string.Format(Strings.Agent_ClipNotFound_Message, clipId));
        if (clip.Kind is not (ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color))
            throw new SecretVaultException(SecretProblem.ClipNotText, Strings.Agent_ClipNotText_Message);
        var parts = clip.Sensitivity is { Sensitive: true } s ? s.Parts : [];
        string value;
        if (part != null || parts.Count == 1)
        {
            int index = part ?? 1;
            if (index < 1 || index > parts.Count) throw new SecretVaultException(SecretProblem.PartNotFound, string.Format(Strings.Agent_PartNotFound_Message, index), parts);
            var p = parts[index - 1];
            value = (clip.Text ?? "").Substring(p.Start, p.Length);
        }
        else if (parts.Count > 1) throw new SecretVaultException(SecretProblem.PartRequired, string.Format(Strings.Agent_PartRequired_Message, parts.Count), parts);
        else value = (clip.Text ?? "").Trim();
        CheckValue(value);
        var info = Info(draft, $"sec_demo_{++next}", Hint(value), SecretOrigin.Clipboard, DateTimeOffset.Now) with { SourceRef = clipId };
        items.Add(info);
        values[info.Id] = value;
        bool remove = removeClip ?? parts.Count <= 1;
        if (remove) history!.Delete(clipId);
        Changed?.Invoke(this, EventArgs.Empty);
        return new(info, remove);
    }

    public SecretInfo Update(string id, SecretDraft draft)
    {
        int i = items.FindIndex(x => x.Id == id);
        if (i < 0) throw new SecretVaultException(SecretProblem.NotFound, string.Format(Strings.Agent_SecretNotFound_Message, draft.Name));
        Check(draft, id);
        var old = items[i];
        items[i] = old with
        {
            Name = draft.Name.Trim(), Type = draft.Type, Permission = draft.Permission, Modified = DateTimeOffset.Now,
            Service = Clean(draft.Service), Description = Clean(draft.Description), Endpoint = Clean(draft.Endpoint), Tags = draft.Tags ?? [],
        };
        Changed?.Invoke(this, EventArgs.Empty);
        return items[i];
    }

    public void ReplaceValue(string id, string value)
    {
        value = value.Trim();
        CheckValue(value);
        int i = items.FindIndex(x => x.Id == id);
        if (i < 0) throw new SecretVaultException(SecretProblem.NotFound, string.Format(Strings.Agent_SecretNotFound_Message, id));
        if (failWrites) throw Storage();
        items[i] = items[i] with { Hint = Hint(value), Modified = DateTimeOffset.Now };
        values[id] = value;
        unreadable.Remove(id);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(string id)
    {
        if (failWrites) throw Storage();
        if (items.RemoveAll(x => x.Id == id) == 0) return;
        values.Remove(id);
        unreadable.Remove(id);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string Reveal(string id)
    {
        if (items.All(x => x.Id != id)) throw new SecretVaultException(SecretProblem.NotFound, string.Format(Strings.Agent_SecretNotFound_Message, id));
        return values.TryGetValue(id, out var v) ? v : throw new SecretVaultException(SecretProblem.Unreadable, Strings.Agent_SecretUnreadable_Message);
    }

    public bool CanReveal(string id) => values.ContainsKey(id);

    // 演示的「测试」：按名字给出各状态，不发请求
    public async Task<SecretTestResult> TestAsync(string id, CancellationToken cancellationToken)
    {
        var s = items.Find(x => x.Id == id) ?? throw new SecretVaultException(SecretProblem.NotFound, string.Format(Strings.Agent_SecretNotFound_Message, id));
        await Task.Delay(800, cancellationToken);
        var elapsed = TimeSpan.FromMilliseconds(412);
        return s.Name switch
        {
            "OPENAI_API_KEY" => new(SecretTestStatus.Valid, 200, "GET https://api.openai.com/v1/models", elapsed, null),
            "DEEPSEEK_API_KEY" => new(SecretTestStatus.Rejected, 401, "GET https://api.deepseek.com/v1/models", elapsed, null),
            "SLACK_WEBHOOK" => new(SecretTestStatus.Unsupported, null, null, TimeSpan.Zero, null),
            _ => new(SecretTestStatus.Unreachable, null, "GET https://api.github.com/user", TimeSpan.FromSeconds(15), "连接超时"), // 不翻译：演示数据
        };
    }

    // 校验同真实服务（任务 200 5.4）：名字、重名、服务地址；写操作失败演示放在校验之后
    void Check(SecretDraft draft, string? id)
    {
        var name = draft.Name.Trim();
        if (!ValidName(name)) throw new SecretVaultException(SecretProblem.InvalidName, string.Format(Strings.Agent_InvalidArgument_Message, "NAME", Strings.Agent_Reason_Name));
        if (items.Any(x => x.Id != id && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new SecretVaultException(SecretProblem.NameTaken, string.Format(Strings.Agent_SecretExists_Message, name));
        if (Clean(draft.Endpoint) is { } e && !(Uri.TryCreate(e, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            throw new SecretVaultException(SecretProblem.InvalidEndpoint, string.Format(Strings.Agent_InvalidArgument_Message, "--endpoint", Strings.Agent_Reason_Endpoint));
        if (failWrites) throw Storage();
    }

    static SecretVaultException Storage() => new(SecretProblem.Storage, string.Format(Strings.Agent_StorageFailed_Message, "拒绝访问。")); // 不翻译：演示用的系统错误原文

    static void CheckValue(string value)
    {
        if (value.Length < 8) throw new SecretVaultException(SecretProblem.ValueTooShort, Strings.Agent_ValueTooShort_Message);
        if (value.Length > 16384) throw new SecretVaultException(SecretProblem.ValueTooLong, Strings.Agent_ValueTooLong_Message);
    }

    static SecretInfo Info(SecretDraft d, string id, string hint, SecretOrigin origin, DateTimeOffset now) =>
        new(id, d.Name.Trim(), d.Type, hint, d.Permission, origin, now, now)
        { Service = Clean(d.Service), Description = Clean(d.Description), Endpoint = Clean(d.Endpoint), Tags = d.Tags ?? [] };

    static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // 演示用的简化 hint（真实规则见任务 200 6.5）
    static string Hint(string v) => v.Length >= 20 ? $"{v[..4]}…{v[^4..]}" : v.Length > 8 ? $"{v[..2]}…{v[^2..]}" : "••••";

    static bool ValidName(string name) =>
        name.Length is > 0 and <= 64 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
