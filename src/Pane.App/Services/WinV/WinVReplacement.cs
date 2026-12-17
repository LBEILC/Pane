using Pane.Localization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pane.Contracts;

namespace Pane.Services.WinV;

// 工程内部边界；测试不得实例化 Windows 实现。
internal sealed record RegistryValue(bool Exists = false, string? Text = null, int? Number = null);
internal interface IWinVRegistry
{
    RegistryValue Read(bool history);
    void Write(bool history, RegistryValue value);
}
internal interface IWinVHotkey
{
    Task<bool> SetAsync(bool enabled);
}
internal interface IWinVExplorer
{
    string Identity { get; }
    Task<bool> IsRecoveredAsync(string before, CancellationToken token);
    Task RestartAsync(CancellationToken cancellationToken, string? previous = null);
}
internal sealed record WinVJournal
{
    public int Version { get; set; }
    public bool Enabled { get; set; }
    public bool Restoring { get; set; }
    public bool HotkeysTouched { get; set; }
    public bool HistoryTouched { get; set; }
    public bool MayHaveReleased { get; set; }
    // null 表示没有待核验的重启，空串表示当时没有可确认的目标，不能直接请求退出。
    public string? RestartFrom { get; set; }
    // 与本次接管重启绑定。RestartFrom 清空后，配置未变就只需重试注册。
    public RegistryValue? RestartHotkeys { get; set; }
    // 写回时没有可靠的桌面身份，只能用写完后的时间或后续观察到的身份核验。
    public long RestoredAtUtcTicks { get; set; }
    public string Explorer { get; set; } = "";
    public RegistryValue Hotkeys { get; set; } = new();
    public RegistryValue History { get; set; } = new();
}
[JsonSerializable(typeof(WinVJournal))]
internal partial class WinVJson : JsonSerializerContext { }

internal sealed class WinVReplacement : IWinVReplacement
{
    readonly IWinVRegistry registry;
    readonly IWinVExplorer explorer;
    readonly IWinVHotkey hotkey;
    readonly string file;
    readonly SemaphoreSlim gate = new(1);
    WinVJournal journal = new();
    bool loaded, historyDisabled;
    // 每次通知都换一个快照，即使状态相同，也能识别已过期的异步注册结果。
    sealed record Registration(WinVState State, bool Occupied = false, int Notifications = 0);
    volatile Registration registration = new(WinVState.Off);
    public WinVState State
    {
        // 宿主可能在重启期间重新注册。桌面未核验前保留重试入口，包括与重启交错的注册回调。
        get => journal.Enabled && journal.RestartFrom != null ? WinVState.Pending : registration.State;
        private set => registration = new(value);
    }
    public bool SystemHistoryDisabled => historyDisabled && !journal.Restoring;
    volatile string? failure;
    public string? Error => failure ?? (journal.RestartFrom != null ? Strings.Settings_WinV_RestartIncomplete :
        registration.Occupied ? Strings.Settings_WinV_Occupied : null);
    public event EventHandler? Changed;
    public void RegistrationChanged(bool registered)
    {
        var owner = journal;
        Registration current, next;
        do
        {
            current = registration;
            if (!owner.Enabled || owner.Restoring || !ReferenceEquals(owner, journal)) return;
            next = new(registered ? WinVState.On : WinVState.Pending,
                !registered && current.Occupied, current.Notifications + 1);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref registration, next, current), current));
        if (registered && !owner.MayHaveReleased)
        {
            owner.MayHaveReleased = true;
            _ = Task.Run(PersistAcquisitionAsync);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    async Task PersistAcquisitionAsync()
    {
        // 后台宿主重新注册成功也记录下来；不在热键线程等待文件 IO。
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (journal.Enabled && !journal.Restoring) Save(); }
        catch (Exception e) { failure = string.Format(Strings.Settings_WinV_StateSaveError, e.Message); }
        finally { gate.Release(); Changed?.Invoke(this, EventArgs.Empty); }
    }
    public WinVReplacement(string directory, IWinVRegistry registry, IWinVExplorer explorer, IWinVHotkey hotkey)
    { file = Path.Combine(directory, "winv-original.json"); this.registry = registry; this.explorer = explorer; this.hotkey = hotkey; }
    void Load()
    {
        if (loaded) return;
        if (File.Exists(file))
        {
            journal = JsonSerializer.Deserialize(File.ReadAllText(file), WinVJson.Default.WinVJournal) ?? throw new IOException(Strings.Settings_WinV_InvalidRecord);
            if (journal.Version != 1 || journal.Hotkeys == null || journal.History == null) throw new IOException(Strings.Settings_WinV_InvalidRecordVersion);
        }
        loaded = true;
    }
    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var stream = new FileStream(file + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, journal, WinVJson.Default.WinVJournal); stream.Flush(true); }
        File.Move(file + ".tmp", file, true);
    }
    async Task Run(Func<Task> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { failure = null; Load(); token.ThrowIfCancellationRequested(); await action(); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // TODO(design): 请复核系统操作失败的文案。
            failure = string.Format(Strings.Settings_WinV_SetupError, e.Message);
        }
        finally { gate.Release(); Changed?.Invoke(this, EventArgs.Empty); }
    }
    public Task InitializeAsync(CancellationToken token = default) => Run(async () =>
    {
        if (journal.Restoring)
        {
            State = WinVState.RestorePending;
            RestoreValues();
            if (await VerifyRestoreAsync(false, token)) CompleteRestore();
        }
        else if (journal.Enabled)
        {
            State = WinVState.Pending;
            ApplyHotkeys();
            if (journal.HistoryTouched && registry.Read(true) == journal.History)
            { Save(); registry.Write(true, new(true, Number: 0)); }
            historyDisabled = journal.HistoryTouched && registry.Read(true) == new RegistryValue(true, Number: 0);
            // 上次重启未完成时，空身份和原桌面都不能证明已恢复。普通登录仍按实际注册结果处理。
            if (journal.RestartFrom is { } before)
            {
                if (!await explorer.IsRecoveredAsync(before, token)) return;
                // 旧版记录没有配置快照。确实换过桌面才记作已核验，空身份仍允许之后明确重启。
                if (before.Length != 0) journal.RestartHotkeys ??= registry.Read(false);
                journal.RestartFrom = null;
                journal.MayHaveReleased = true; Save();
            }
            else if (explorer.Identity is { Length: > 0 } current && journal.Explorer != current)
            { journal.MayHaveReleased = true; Save(); }
            await Register();
        }
    }, token);
    async Task Register()
    {
        var before = registration;
        bool registered = await hotkey.SetAsync(true);
        // 无回调或只有本次请求的同值回调时才应用结果。宿主再次应用设置后以新通知为准。
        var current = registration;
        if (!ReferenceEquals(before, current) &&
            (current.Notifications != before.Notifications + 1 || (current.State == WinVState.On) != registered)) return;
        var result = new Registration(registered ? WinVState.On : WinVState.Pending, Occupied: !registered);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref registration, result, current), current)) return;
        if (registered) { journal.MayHaveReleased = true; Save(); }
    }
    public Task EnableAsync(bool restartExplorer, CancellationToken cancellationToken) => Run(async () =>
    {
        if (journal.Restoring) throw new IOException(Strings.Settings_WinV_RestoreFirst);
        if (State == WinVState.On) return;
        if (!journal.Enabled)
        {
            var original = registry.Read(false);
            if (original.Exists && original.Text == null) throw new IOException(Strings.Settings_WinV_InvalidHotkeys);
            journal = new() { Version = 1, Enabled = true, Hotkeys = original, Explorer = explorer.Identity,
                HotkeysTouched = !(original.Text ?? "").Contains('V', StringComparison.OrdinalIgnoreCase) };
            Save(); // 先落盘，再触碰系统；崩溃后可以重复恢复。
        }
        State = WinVState.Pending;
        ApplyHotkeys();
        if (restartExplorer)
        {
            journal.MayHaveReleased = true;
            var hotkeys = registry.Read(false);
            if (journal.RestartFrom != null || journal.RestartHotkeys != hotkeys)
            {
                journal.RestartFrom ??= explorer.Identity;
                journal.RestartHotkeys = journal.RestartFrom.Length == 0 ? null : hotkeys;
                Save();
                await explorer.RestartAsync(cancellationToken, journal.RestartFrom);
                journal.RestartFrom = null;
                Save();
            }
            await Register();
        }
    }, cancellationToken);
    void ApplyHotkeys()
    {
        // 只补完写前日志；重试不能覆盖替换期间用户新增的字符。
        if (journal.HotkeysTouched && registry.Read(false) == journal.Hotkeys)
        {
            journal.RestartHotkeys = null;
            Save();
            registry.Write(false, new(true, (journal.Hotkeys.Text ?? "") + "V"));
        }
    }
    void RestoreValues()
    {
        if (journal.HotkeysTouched)
        {
            var current = registry.Read(false);
            string applied = (journal.Hotkeys.Text ?? "") + "V";
            if (current.Text == applied)
            {
                // 崩溃后才补做恢复时，当前桌面仍可能读的是修改值，不能误报 Off。
                journal.Explorer = explorer.Identity; Save();
                registry.Write(false, journal.Hotkeys);
            }
            else if (current.Text is {} text)
            {
                // 保留替换期间新增的其他字符，只移除最后一个 Pane 添加的 V。
                int index = text.LastIndexOf('V');
                if (index >= 0)
                { journal.Explorer = explorer.Identity; Save(); registry.Write(false, current with { Text = text.Remove(index, 1) }); }
            }
            if (journal.Explorer.Length == 0) journal.RestoredAtUtcTicks = DateTime.UtcNow.Ticks;
            journal.HotkeysTouched = false; Save();
        }
        if (journal.HistoryTouched)
        { registry.Write(true, journal.History); historyDisabled = false; journal.HistoryTouched = false; Save(); }
    }
    async Task<bool> VerifyRestoreAsync(bool restart, CancellationToken token)
    {
        if (restart && journal.RestartFrom == null)
        {
            journal.RestartFrom = journal.Explorer;
            Save();
        }
        if (journal.RestartFrom is { Length: > 0 } before)
        {
            if (!restart) return await explorer.IsRecoveredAsync(before, token);
            await explorer.RestartAsync(token, before);
            return true;
        }
        string current = explorer.Identity;
        if (current.Length == 0) return false;
        if (journal.RestartFrom == null && journal.Explorer.Length != 0) return current != journal.Explorer;
        if (journal.RestoredAtUtcTicks > 0 && ExplorerIdentity.TryParse(current, out _, out long created) &&
            created > journal.RestoredAtUtcTicks)
        {
            // 只有待核验的立即重启需要等四秒，且观察结束时仍应是这个写回后启动的实例。
            return journal.RestartFrom == null ||
                await explorer.IsRecoveredAsync("", token) && explorer.Identity == current;
        }

        // 身份重新可读不代表桌面已重启。先记下基准，下次明确重试才可请求关闭这个已知目标。
        journal.Explorer = current;
        if (journal.RestartFrom != null) journal.RestartFrom = current;
        Save();
        return false;
    }
    void CompleteRestore()
    {
        var before = journal.RestartFrom;
        journal.RestartFrom = null;
        journal.Restoring = false;
        try { Save(); }
        catch
        {
            journal.RestartFrom = before;
            journal.Restoring = true;
            throw;
        }
        State = WinVState.Off;
    }
    public Task DisableAsync(bool restartExplorer, CancellationToken cancellationToken) => Run(async () =>
    {
        if (!journal.Enabled && !journal.Restoring) return;
        string current = explorer.Identity;
        bool needsRestart = journal.MayHaveReleased || journal.Explorer != current || journal.Restoring;
        if (!journal.Restoring)
        {
            journal.Explorer = current;
            journal.RestartHotkeys = null;
        }
        if (!journal.Restoring || !restartExplorer) journal.RestartFrom = null;
        journal.Enabled = false; journal.Restoring = true; Save();
        await hotkey.SetAsync(false);
        State = WinVState.RestorePending;
        RestoreValues();
        if (!needsRestart || restartExplorer && await VerifyRestoreAsync(true, cancellationToken)) CompleteRestore();
    }, cancellationToken);
    public Task SetSystemHistoryDisabledAsync(bool disabled, CancellationToken cancellationToken) => Run(() =>
    {
        if (!journal.Enabled || journal.Restoring) throw new IOException(Strings.Settings_WinV_EnableRequired);
        if (disabled && !journal.HistoryTouched)
        { journal.History = registry.Read(true); journal.HistoryTouched = true; Save(); }
        if (disabled) { Save(); registry.Write(true, new(true, Number: 0)); historyDisabled = true; }
        else if (journal.HistoryTouched)
        { registry.Write(true, journal.History); historyDisabled = false; journal.HistoryTouched = false; Save(); }
        return Task.CompletedTask;
    }, cancellationToken);
    public async Task RestoreForUninstallAsync()
    {
        await DisableAsync(false, default);
        if (Error != null) throw new IOException(Error);
    }
}
