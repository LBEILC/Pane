using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using Pane.Services.Clipboard;
using Pane.Services.Modules;
namespace Pane;

// Agent 接口（任务 200，PANE-102）：pane.exe 的专用管道与能力开关。
public sealed partial class App
{
    AgentService? agent;
    AgentCallLog? callLog;
    AgentImageCache? agentImageCache;
    AgentClipboardGate? agentClipboard;
    AgentMemoGate? agentMemo;
    readonly Services.Memo.NoteEditingTracker noteEditing = new();
    bool agentModulesInitialized;
    // 敏感识别补扫跟随 Agent 能力（任务 200 第九节、6.6）；演示模式为 null。
    Services.Clipboard.SensitiveScanLifecycle? sensitiveScan;
    /// <summary>补扫进度（设置分区显示，阶段二）。Agent 能力停用后保留最后的状态；剪贴板能力没在跑时为 null。</summary>
    internal ISensitiveScan? SensitiveScan => sensitiveScan?.Scan;
    /// <summary>设置分区（阶段二）显示命令行入口状态、复制 skill。演示模式为 null。</summary>
    public IAgentHost? AgentHost => agent;
    /// <summary>Agent 调用记录（设置分区调用记录页用，阶段二 PANE-98）。演示模式为 null。</summary>
    public IAgentCallLog? AgentCallLog => callLog;
    internal AgentService? Agent => agent;
    // 密钥库（任务 200 第七节，PANE-106）：能力启用时加载、停用时卸下内存；演示模式为 null。
    SecretVault? secretVault;
    /// <summary>密钥库（设置 →「Agent 接口」→ 密钥库，PANE-99 界面用）。Agent 能力停用时 All 为空、写操作抛 InvalidOperationException；演示模式为 null。</summary>
    public ISecretVault? SecretVault => secretVault;

    // 设置加载完成后立即开始监听，早于各能力初始化：guide、--version、capabilities 冷拉起时不必等全部能力就绪。
    // 能力停用时也监听（只回答三条命令），否则入口会误判「Pane 没运行」并反复拉起。
    void StartAgent()
    {
        if (demo) return;
        bool enabled = Store.Current.Modules?.GetValueOrDefault(ModuleIds.Agent, false) ?? false;
        string version = Services.Setup.SetupFiles.VersionOf(Environment.ProcessPath!) ?? "0.1.0";
        agentImageCache = new AgentImageCache();
        _ = Task.Run(() => agentImageCache.CleanupExpired());
        agentClipboard = new AgentClipboardGate(
            () => IsAgentModuleConfiguredOrActive(ModuleIds.Clipboard),
            () => Modules?.StateOf(ModuleIds.Clipboard) is { Enabled: true, Status: ModuleStatus.Failed });
        agentMemo = new AgentMemoGate(
            () => IsAgentModuleConfiguredOrActive(ModuleIds.Memo),
            () => Modules?.StateOf(ModuleIds.Memo) is { Enabled: true, Status: ModuleStatus.Failed },
            () => Store.Current.Agent.EntropyDetection);
        agent = new AgentService(version, IsAgentModuleActive, () => UiTraditional, enabled);
        callLog = new AgentCallLog(Store.DirectoryPath);
        agent.CallCompleted += callLog.Record;
        if (enabled) callLog.Start();
        // 剪贴板读取、备忘录读写与密钥库共用各自的 25 秒就绪等待门控（任务 200 第十四节）。
        new AgentClipCommands(agentClipboard.WaitAsync, agentImageCache).Register(agent);
        new AgentMemoCommands(agentMemo.WaitAsync, IsAgentNotesSyncOn, () => Store.Current.Agent.EntropyDetection).Register(agent);
        // 密钥库在 <数据目录>\agent\（不进导出、不进同步）。能力已启用时先加载：管道早于各能力初始化就回答 secret 命令。
        secretVault = new SecretVault(Path.Combine(Store.DirectoryPath, "agent"), agentClipboard);
        // 「用前确认」（PANE-109）：服务排队，一次只弹一个玻璃确认面板（PANE-100，App.AgentConfirm.cs）。
        // secret test 复用 AI 设置「测试连接」的网络层：按此刻 AI 设置里的代理建处理器（不跟随重定向、不带 Cookie）。
        agentConfirm = new AgentConfirmHost(this);
        var confirm = new AgentConfirmQueue(() => agentConfirm);
        var tester = new SecretTester(() => Services.Ai.AiService.CreateHandler(Store.Current.Ai));
        SecretCommands.Register(agent, secretVault, agentClipboard, confirm: confirm, tester: tester, memos: agentMemo);
        SecretUseCommands.Register(agent, secretVault, agentClipboard, confirm: confirm);   // secret get / run / --as（PANE-107）
        if (enabled) secretVault.Load();
        agent.Listen(AgentWire.PipeName(AgentWire.InstanceKey(IsProduction, Environment.GetEnvironmentVariable("PANE_INSTANCE"), Environment.UserName)));
        sensitiveScan = new(history => new(history, Store));
    }

    // 冷启动完成模块初始化前，按设置判断模块是否启用，让 clip_* / secret add --from-clip 进入 25 秒等待就绪流程而不是误报 module_disabled。
    bool IsAgentModuleActive(string id)
    {
        if (Modules != null && Volatile.Read(ref agentModulesInitialized))
            return Modules.IsActive(id);
        return IsConfiguredModuleEnabled(id);
    }

    // 用于判断模块配置上是否启用（区分「用户停用 -> module_disabled」和「启用但加载失败 -> history_unavailable」）。
    bool IsAgentModuleConfiguredOrActive(string id)
    {
        if (Modules != null && Volatile.Read(ref agentModulesInitialized))
            return Modules.StateOf(id).Enabled;
        return IsConfiguredModuleEnabled(id);
    }

    bool IsConfiguredModuleEnabled(string id)
    {
        if (Store.Current.Modules is { } map)
            return map.GetValueOrDefault(id, id != ModuleIds.Agent);
        return id == ModuleIds.Clipboard ? Store.Current.Clipboard.Enabled : id != ModuleIds.Agent;
    }

    void SetAgentClipboard(ClipboardHistory? history) => agentClipboard?.SetHistory(history);
    void SetAgentNotes(INoteStore? notes) => agentMemo?.SetNotes(notes);
    bool IsAgentNotesSyncOn() => Sync is { } s && s.Options.Enabled && s.Options.Notes && s.State != SyncState.Off;

    void NotifyAgentModulesInitialized()
    {
        Volatile.Write(ref agentModulesInitialized, true);
        agentClipboard?.NotifyModulesInitialized();
        agentMemo?.NotifyModulesInitialized();
    }

    /// <summary>
    /// 按此刻的 Agent 能力和剪贴板历史决定补扫跑不跑。Agent 能力启停、剪贴板能力就绪后调用；
    /// 剪贴板能力停用时在释放历史之前以 clipboardStopping 调用，先停下补扫。
    /// </summary>
    void SyncSensitiveScan(bool clipboardStopping = false) =>
        sensitiveScan?.Sync(agent?.Enabled == true, clipboardStopping ? null : clipboardService);

    static bool UiTraditional => Strings.Culture.Name is "zh-Hant" or "zh-TW" or "zh-HK" or "zh-MO" || Strings.Culture.Name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase);

    void StopAgent()
    {
        // Pane 退出：先停补扫（已扫批次落盘，下次续扫）、停图片定时清理，再关管道。都早于释放剪贴板历史。
        SetAgentClipboard(null);
        SetAgentNotes(null);
        NotifyAgentModulesInitialized();
        var scan = sensitiveScan;
        sensitiveScan = null;
        scan?.Dispose();
        var cache = agentImageCache;
        agentImageCache = null;
        cache?.Dispose();
        var current = agent;
        agent = null;
        var log = callLog;
        callLog = null;
        if (current != null && log != null) current.CallCompleted -= log.Record;
        log?.Dispose();
        if (current != null) _ = current.DisposeAsync().AsTask();
    }

    /// <summary>
    /// 能力「Agent 接口」（任务 200 第九节）：默认停用，用户在「能力」页自己打开（2026-12-17 放出）。
    /// 启用 / 停用即时生效：管道一直在，只切换是否回答业务命令。
    /// 启用时加载密钥库、开始调用记录、每小时图片过期清理与敏感识别补扫（剪贴板能力在跑时）；
    /// 停用时先停止回答业务命令，再卸下密钥库的内存、停下调用记录与补扫并清空 %TEMP%\Pane-agent\（磁盘上的密钥库与调用记录保留）。
    /// </summary>
    sealed class AgentModule(App app) : ICapabilityModule
    {
        public ModuleInfo Info { get; } = new(ModuleIds.Agent, ModuleCategory.Ai, "terminal", false,
            [new(ModuleIds.Clipboard, DependencyKind.Optional), new(ModuleIds.Memo, DependencyKind.Optional)], Hidden: !AgentRelease.Released);
        public Task StartAsync(CancellationToken token) { app.secretVault?.Load(); app.callLog?.Start(); app.agent?.SetEnabled(true); app.agentImageCache?.StartPeriodicCleanup(); app.SyncSensitiveScan(); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken token) { app.agent?.SetEnabled(false); app.secretVault?.Unload(); app.callLog?.Stop(); app.SyncSensitiveScan(); app.agentImageCache?.StopAndClear(); return Task.CompletedTask; }
    }
}
