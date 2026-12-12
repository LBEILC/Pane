using Pane.Contracts;
using Pane.Services.Modules;
using Pane.Settings;
using Pane.Services.Updates;

namespace Pane.Services.Cloud;

internal sealed class CloudModule(Func<IAccountService> create, SettingsStore store, Action<AiCloudService?>? attachAi = null, SyncService? resident = null) : ICapabilityModule
{
    // 2026-11-24 开卖：放出到「能力」页，默认启用（启用本身不联网，登录后才请求，docs/cloud.md「总体」）
    public ModuleInfo Info { get; } = new(ModuleIds.Cloud, ModuleCategory.Sync, "cloud", true,
        [new(ModuleIds.Clipboard, DependencyKind.Optional), new(ModuleIds.Launcher, DependencyKind.Optional)]);
    readonly object gate = new();
    ISyncService? sync;
    Memo.NoteStore? notes;
    internal void SetNotes(Memo.NoteStore? value)
    {
        lock (gate)
        {
            notes = value;
            (resident ?? sync as SyncService)?.SetNotes(value);
        }
    }
    public IAccountService? Account { get; private set; }
    internal AiCloudService? AiCloud { get; private set; }
    public ISyncService? Sync
    {
        get
        {
            lock(gate) return resident ?? (sync ??= Account is AccountService account ? new SyncService(store,account,notes:notes) : Account as ISyncService);
        }
    }
    void SettingsChanged(object? sender,EventArgs args)
    {
        if (store.Current.SyncOptions.Enabled) _ = Sync;
    }
    public Task StartAsync(CancellationToken token)
    {
        lock(gate) Account = create();
        if (Account is AccountService account)
        {
            resident?.AttachAccount(account);
            UpdateService.ActiveCloudAccount = account;
            account.Changed += AccountChanged;
            AccountChanged(account, EventArgs.Empty);
        }
        store.Changed += SettingsChanged;
        SettingsChanged(this,EventArgs.Empty);
        return Task.CompletedTask;
    }
    void AccountChanged(object? sender, EventArgs args)
    {
        if (sender is not AccountService account) return;
        lock (gate)
        {
            if (account != Account) return;
            // 设置页按服务实例清除已显示的密钥。换会话时旧引用不能再访问新账号。
            if (AiCloud == null || AiCloud.CurrentSession?.Bearer != account.SyncToken)
            {
                var previous = AiCloud;
                AiCloud = new(account);
                attachAi?.Invoke(AiCloud);
                previous?.Dispose();
            }
        }
        UpdateService.ApplyMemberDefault(store, account);
    }
    public async Task StopAsync(CancellationToken token)
    {
        store.Changed -= SettingsChanged;
        IAccountService? service;
        ISyncService? previous;
        lock(gate)
        {
            service = Account; Account = null;
            var ai = AiCloud;
            AiCloud = null;
            attachAi?.Invoke(null);
            ai?.Dispose();
            previous = sync; sync = null;
        }
        if (service is AccountService account)
        {
            account.Changed -= AccountChanged;
            Interlocked.CompareExchange(ref UpdateService.ActiveCloudAccount, null, account);
        }
        if (resident != null)
        {
            resident.AttachAccount(null);
            if (resident.Options.Backend == SyncBackendKind.Cloud) await resident.Drained;
        }
        if (previous is SyncService engine) await engine.DisposeAsync();
        if (service is IAsyncDisposable disposable) await disposable.DisposeAsync();
    }
}
