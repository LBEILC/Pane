using Pane.Contracts;

namespace Pane.DesignData;

// Agent 确认面板的演示样本（设计负责人，PANE-100）：PANE_DESIGN_OPEN=agent-confirm + PANE_DESIGN_CONFIRM=样本名（见 App.AgentConfirm.cs）。
// 同原型 prototype/agent-confirm.html 的样本；hint 全是虚构的假 key 掩码。
internal static class AgentConfirmSample
{
    static SecretInfo Secret(string name, string? service, string hint, SecretType type = SecretType.ApiKey) =>
        new("sec_demo" + name, name, type, hint, SecretPermission.Confirm, SecretOrigin.AgentClipboard, DateTimeOffset.Now.AddDays(-3), DateTimeOffset.Now.AddDays(-3)) { Service = service };

    static readonly SecretInfo OpenAi = Secret("OPENAI_API_KEY", "OpenAI", "sk-p…ab12");
    static readonly SecretInfo GitHub = Secret("GITHUB_TOKEN", "GitHub", "ghp_…9xQz", SecretType.Token);
    static readonly SecretInfo DeepSeek = Secret("DEEPSEEK_API_KEY", "DeepSeek", "sk-3…77fe");
    static readonly SecretInfo Database = Secret("DATABASE_URL", null, "postgres://db.example.com/…", SecretType.ConnectionString);

    static readonly string[] Claude = ["bash.exe", "node.exe", "claude.exe"];

    public static AgentConfirmRequest Request(string mode)
    {
        var deadline = DateTimeOffset.Now.AddSeconds(mode == "late" ? 3 : 90);
        return mode switch
        {
            "run" => new("secret run", [OpenAi, GitHub, DeepSeek], Claude, "claude.exe", "python.exe", deadline),
            "many" => new("secret run", [OpenAi, GitHub, DeepSeek, Database, Secret("ANTHROPIC_API_KEY", "Anthropic", "sk-a…Q0rx"), Secret("SLACK_WEBHOOK", "Slack", "https://hooks.slack.com/…", SecretType.Webhook)],
                Claude, "claude.exe", "node.exe", deadline),
            "remove" => new("secret remove", [GitHub], ["pwsh.exe", "codex.exe"], "codex.exe", null, deadline),
            "replace" => new("secret add", [OpenAi], Claude, "claude.exe", null, deadline),
            "test" => new("secret test", [DeepSeek], ["cmd.exe", "node.exe"], "@openai/codex", null, deadline),
            "long" => new("secret run", [Secret("A_VERY_LONG_SECRET_NAME_FOR_THE_INTERNAL_BILLING_SERVICE_PRODUCTION", "内部结算服务（生产环境）", "sk-l…long")],
                ["python.exe", "some-really-long-agent-launcher-name.exe"], "some-really-long-agent-launcher-name.exe", "a-very-long-child-program-name-that-keeps-going.exe", deadline),
            _ => new("secret get", [OpenAi], Claude, "claude.exe", null, deadline),
        };
    }
}
