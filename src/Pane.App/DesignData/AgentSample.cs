// 界面开发用的 Agent 接口假数据（设计负责人，PANE-98）：命令行入口状态、敏感识别补扫进度、调用记录。只在内存里，不碰管道、不读写磁盘。
// 演示模式没有真实服务（App.AgentHost / AgentCallLog / SensitiveScan 为 null），设置「Agent 接口」分区改用这几份。
// 截图核对：PANE_DESIGN_AGENT 的取值同时决定这里的起始状态（其余状态见 SecretVaultSample、SettingsView.Agent.cs）：
//   cli-problem 命令服务没在听；scan-running 正在补扫；scan-failed 补扫中断；scan-idle 还没开始；calls-empty 没有调用记录。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class AgentHostSample : IAgentHost
{
    static AgentHostSample? shared;
    public static AgentHostSample Shared => shared ??= new();

    readonly bool problem = Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") == "cli-problem";

    public string EntryPath => @"C:\Users\你\AppData\Local\Programs\Pane\bin\pane.exe"; // 不翻译：演示数据（示意路径）
    public bool Listening => !problem;
    public string? Problem => problem ? "所有的管道范例都在使用中。" : null; // 不翻译：演示用的系统错误原文
    // 任务 200 10.1 的 skill 正文（演示，真实的从 <安装目录>\bin\skill\SKILL.md 读）
    public string SkillText => "---\nname: pane\ndescription: 读取用户 Windows 电脑上的剪贴板历史（含截图）和备忘录，使用用户存放在 Pane 密钥库里的 API Key。需要用户刚复制的内容、截图或备忘录，或者要调用需要 API Key 的服务时使用。\n---\n\n先运行 `pane guide`，按它的说明使用 `pane` 命令。\n"; // 不翻译：skill 正文
    public event EventHandler? Changed { add { } remove { } }
}

public sealed class SensitiveScanSample : ISensitiveScan
{
    static SensitiveScanSample? shared;
    public static SensitiveScanSample Shared => shared ??= new();

    SensitiveScanState state;
    CancellationTokenSource? run;

    SensitiveScanSample()
    {
        var now = DateTimeOffset.Now;
        state = Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") switch
        {
            "scan-running" => new(SensitiveScanStatus.Running, 1840, 5000, 3, null, null),
            "scan-failed" => new(SensitiveScanStatus.Failed, 2400, 5000, 4, null, string.Format(Localization.Strings.Settings_Agent_ScanFailedReason, "IOException")),
            "scan-idle" => new(SensitiveScanStatus.Idle, 0, 0, 0, null, null),
            _ => new(SensitiveScanStatus.Done, 5000, 5000, 12, now.AddMinutes(-42), null),
        };
    }

    public SensitiveScanState State => state;
    public event EventHandler? Changed;

    // 演示重扫：约 3 秒从 0 扫到 5000，界面跟着刷新进度
    public void Restart()
    {
        run?.Cancel();
        var token = (run = new CancellationTokenSource()).Token;
        _ = Task.Run(async () =>
        {
            for (int scanned = 0; scanned <= 5000 && !token.IsCancellationRequested; scanned += 250)
            {
                state = new(SensitiveScanStatus.Running, scanned, 5000, scanned / 500, null, null);
                Changed?.Invoke(this, EventArgs.Empty);
                await Task.Delay(150, CancellationToken.None);
            }
            if (token.IsCancellationRequested) return;
            state = new(SensitiveScanStatus.Done, 5000, 5000, 10, DateTimeOffset.Now, null);
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }
}

public sealed class AgentCallLogSample : IAgentCallLog
{
    static AgentCallLogSample? shared;
    public static AgentCallLogSample Shared => shared ??= new();

    readonly List<AgentCall> calls = [];

    AgentCallLogSample()
    {
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") == "calls-empty") return;
        var now = DateTimeOffset.Now;
        int n = 0;
        AgentCall Call(double minutesAgo, string command, string result, string label, IReadOnlyList<AgentCallTarget> targets, string? program = null, int? count = null, string? query = null) =>
            new($"call{++n:D4}", now.AddMinutes(-minutesAgo), command, result, 40 + n * 7 % 300, ["bash.exe", "node.exe", label], label, targets, program, count, query);
        // 不翻译：演示数据。目标的说明照任务 200 第八节（剪贴板「类型 · 来源应用」，敏感的加 kind 和 hint；备忘录标题；密钥名字），不含正文和值
        calls.AddRange(
        [
            Call(2, "secret run", "ok", "claude.exe", [new(AgentTargetKind.Secret, "sec_demo_openai", "OPENAI_API_KEY")], program: "python.exe"),
            Call(3, "clip read", "ok", "claude.exe", [new(AgentTargetKind.Clip, "9a0e3c", "文字 · Microsoft Edge (openai sk-p…gh78)")]),
            Call(3.5, "clip list", "ok", "claude.exe", [], count: 20),
            Call(9, "clip search", "ok", "@openai/codex", [], count: 3, query: "会议纪要"),
            Call(12, "secret add", "ok", "@openai/codex", [new(AgentTargetKind.Clip, "77c2a1", "代码 · Visual Studio Code (openai sk-p…cd34)"), new(AgentTargetKind.Secret, "sec_demo_deepseek", "DEEPSEEK_API_KEY")]),
            Call(26, "secret get", "secret_not_found", "cursor.exe", []),
            Call(40, "clip read", "ok", "cursor.exe", [new(AgentTargetKind.Clip, "3f1c8a", "图片 · 截图工具")]),
            Call(58, "secret run", "aborted", "pwsh.exe", [new(AgentTargetKind.Secret, "sec_demo_openai", "OPENAI_API_KEY")], program: "node.exe"),
            Call(95, "guide", "ok", "claude.exe", []),
            Call(130, "clip list", "ok", "claude.exe", [], count: 5),
        ]);
        for (int i = 0; i < 36; i++)
            calls.Add(Call(200 + i * 90, i % 3 == 0 ? "clip search" : "clip list", "ok", i % 2 == 0 ? "claude.exe" : "@openai/codex", [], count: 10 + i % 7, query: i % 3 == 0 ? "周报" : null));
    }

    public IReadOnlyList<AgentCall> Page(int max, DateTimeOffset? before = null) =>
        calls.Where(c => before == null || c.At < before).OrderByDescending(c => c.At).Take(max).ToArray();
    public int Count => calls.Count;
    public event EventHandler? Changed;
    public void Clear() { calls.Clear(); Changed?.Invoke(this, EventArgs.Empty); }
}
