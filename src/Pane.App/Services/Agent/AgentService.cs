using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Agent;

// Pane 进程里的 Agent 服务（任务 200 3.1）：命令表、参数校验、分发。管道在设置加载后就开始监听（早于各能力初始化），
// 能力停用时也在：只回答 guide、--version、capabilities，其余回 capability_disabled。
internal sealed class AgentService : IAgentRequestHandler, IAgentHost, IAsyncDisposable
{
    readonly string paneVersion;
    readonly Func<string, bool> moduleActive;
    readonly Func<bool> traditional;
    readonly string programDirectory;
    readonly TimeProvider clock;
    readonly Dictionary<string, AgentHandler> handlers = new(StringComparer.Ordinal);
    readonly HashSet<string> features = new(StringComparer.Ordinal);
    readonly object gate = new();
    AgentPipeServer? server;
    volatile bool enabled;

    /// <param name="paneVersion">Pane 的版本（--version 的 pane）。</param>
    /// <param name="moduleActive">某个能力模块此刻是否在运行（剪贴板、备忘录停用时相关命令报 module_disabled）。</param>
    /// <param name="traditional">界面语言是不是繁体（guide 跟随界面语言）。</param>
    /// <param name="enabled">启动时 Agent 接口能力的启用状态（设置里 Modules.agent），能力初始化之前就按它回答。</param>
    public AgentService(string paneVersion, Func<string, bool> moduleActive, Func<bool> traditional, bool enabled, string? programDirectory = null, TimeProvider? clock = null)
    {
        this.paneVersion = paneVersion; this.moduleActive = moduleActive; this.traditional = traditional; this.enabled = enabled;
        this.programDirectory = programDirectory ?? AppContext.BaseDirectory;
        this.clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => enabled;
    public event EventHandler? Changed;

    /// <summary>能力启用 / 停用（AgentModule 调），即时生效。</summary>
    public void SetEnabled(bool value)
    {
        if (enabled == value) return;
        enabled = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 后续任务接上命令处理和能力项（PANE-104：clip_* 与 clipboard_read；PANE-106 / 107：secret_* 与 secrets……）。
    /// 能力项登记了才在 capabilities 里可用；命令登记了处理才进 commands 列表，否则返回 not_available。
    /// </summary>
    public void Register(string tool, AgentHandler handler) { lock (gate) handlers[tool] = handler; }
    public void Provide(AgentFeature feature) { lock (gate) features.Add(feature.Id); }

    /// <summary>开始监听 Pane-agent-&lt;实例键&gt;。</summary>
    public void Listen(string pipeName)
    {
        server = new AgentPipeServer(pipeName, this) { Clock = clock };
        server.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        server.Start();
    }

    /// <summary>能力项此刻不可用的原因：capability_disabled、not_available（这个版本还没做）、module_disabled；可用为 null。</summary>
    internal string? Unavailable(AgentFeature feature)
    {
        if (!enabled) return "capability_disabled";
        lock (gate) if (!features.Contains(feature.Id)) return "not_available";
        if (feature.Module != null && !moduleActive(feature.Module)) return "module_disabled";
        return null;
    }

    internal bool Available(AgentCommand command)
    {
        if (command.Basic) return true;
        lock (gate) if (!handlers.ContainsKey(command.Tool)) return false;
        return command.Feature != null && Unavailable(command.Feature) == null;
    }

    // ---------------- IAgentRequestHandler ----------------

    public bool WantsCaller => enabled;

    /// <summary>
    /// 一次请求结束：result 为 ok、错误码或 aborted（调用方中途结束）。调用记录（PANE-108）在这里接；能力停用时的请求不记。
    /// 在管道线程上触发。
    /// </summary>
    public event Action<AgentConnection, string, TimeSpan>? CallCompleted;
    // 收到请求时能力已启用才取了调用方（WantsCaller）；没取的或切换中落成 capability_disabled 的是停用时的请求，不记。
    void IAgentRequestHandler.Completed(AgentConnection connection, string result, TimeSpan duration)
    {
        if (connection.Caller != null && result != "capability_disabled") CallCompleted?.Invoke(connection, result, duration);
    }

    public async Task<AgentOutcome> HandleAsync(AgentConnection connection, CancellationToken token)
    {
        var request = connection.Request;
        bool pretty = AgentOutput.WantsPretty(request.Argv);
        var (command, args, unknown) = AgentCommands.Resolve(request.Argv);
        // 先登记命令名与 secret run 子程序名，保证后续等待中途被取消（aborted）时调用记录字段也齐全。
        // 未知命令不落盘原始 argv[0]，防止误把密钥当成命令名传进来时泄露进调用记录。
        connection.Command = command?.Name ?? (unknown == null ? "" : "unknown");
        if (command?.Tool == "secret_run" && request.Child is { Program.Length: > 0 } child)
            connection.Program = Path.GetFileName(child.Program);
        if (command == null)
            return unknown == null
                ? AgentCommands.Fail(request, "missing_command", pretty, false)
                : AgentCommands.Fail(request, "unknown_command", pretty, false, [new("command", unknown)], unknown);
        var invocation = new AgentInvocation(connection, command, args, pretty, request.Argv.Contains("--json"));
        switch (command.Tool)
        {
            case "guide": return AgentBasics.Guide(invocation, AgentBasics.GuideText(traditional(), AgentCommands.All.Where(Available)));
            case "version": return AgentBasics.Version(invocation, paneVersion);
            case "capabilities": return AgentBasics.Capabilities(invocation, enabled, Unavailable, AgentCommands.All.Where(Available).Select(c => c.Tool));
        }
        if (!enabled) return invocation.Fail("capability_disabled");
        AgentHandler? handler;
        lock (gate) handlers.TryGetValue(command.Tool, out handler);
        if (handler == null || command.Feature == null) return invocation.Fail("not_available");
        string? reason = Unavailable(command.Feature);
        if (reason == "module_disabled")
        {
            string module = command.Feature.Module == ModuleIds.Memo ? Strings.Memo_Title : Strings.Common_Clipboard;
            return invocation.Fail("module_disabled", [new("module", command.Feature.Module)], module);
        }
        if (reason != null) return invocation.Fail(reason);
        return await handler(invocation, token).ConfigureAwait(false);
    }

    // ---------------- IAgentHost（设置分区，阶段二） ----------------

    /// <summary>安装版是 &lt;安装目录&gt;\bin\pane.exe；便携版和开发目录是程序目录下的 bin\pane.exe。</summary>
    public string EntryPath
    {
        get
        {
            string installed = Path.GetFullPath(Path.Combine(programDirectory, "..", "bin", "pane.exe"));
            return File.Exists(installed) && Path.GetFileName(Path.TrimEndingDirectorySeparator(programDirectory)).Equals("app", StringComparison.OrdinalIgnoreCase)
                ? installed : Path.Combine(programDirectory, "bin", "pane.exe");
        }
    }
    public bool Listening => server?.Listening == true;
    public string? Problem => server?.Problem;
    public string SkillText
    {
        get
        {
            try { return File.ReadAllText(Path.Combine(Path.GetDirectoryName(EntryPath)!, "skill", "SKILL.md")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (server != null) await server.DisposeAsync().ConfigureAwait(false);
    }
}
