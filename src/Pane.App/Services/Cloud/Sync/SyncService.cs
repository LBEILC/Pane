using System.Threading.Channels;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Cloud;

internal sealed partial class SyncService : ISyncService, IClipboardCloud, IAsyncDisposable
{
    readonly SettingsStore store;
    AccountService? cloudAccount;
    AccountService account => cloudAccount ?? throw new OperationCanceledException();
    string file = "";
    readonly SyncJournalFiles journals;
    ISyncBackend? backend;
    ISyncBackend Backend => backend ?? throw new OperationCanceledException();
    bool IsFree => backend is not (null or CloudSyncBackend);
    bool configuring;
    public IReadOnlyList<SyncBackendKind> Backends { get; } = [SyncBackendKind.Cloud, SyncBackendKind.Folder, SyncBackendKind.WebDav];
    readonly object gate = new();
    Channel<bool>? wake;
    Timer? settingsTimer, usageTimer;
    readonly System.Collections.Concurrent.ConcurrentQueue<(PaneSettings Before,PaneSettings After,long At)> edits = new();
    CancellationTokenSource? run;
    Task worker = Task.CompletedTask;
    bool disposed;
    string? activeToken;
    SyncOptions? activeOptions;
    SyncMergeChoice? choice;
    readonly Dictionary<string,long> editTimes = [];
    PaneSettings? observed;
    long usageDue;
    TaskCompletionSource? immediate;
    public SyncState State { get; private set; }
    public SyncPauseReason? PauseReason { get; private set; }
    public string? ErrorCode { get; private set; }
    public DateTimeOffset? LastSuccessAt { get; private set; }
    public SyncOptions Options => store.Current.SyncOptions;
    public IReadOnlyList<CloudDevice> OtherDevices { get; private set; } = [];
    public event EventHandler? Changed;

    internal SyncService(SettingsStore store, AccountService account, IEnumerable<ISyncCategory>? extensions = null, Memo.NoteStore? notes = null)
        : this(store, notes, extensions) => AttachAccount(account);

    internal SyncService(SettingsStore store, Memo.NoteStore? notes = null, IEnumerable<ISyncCategory>? extensions = null)
    {
        this.store = store;
        journals = new(store.DirectoryPath);
        // 旧云日志不可读时由云 worker 重试，免费位置和其余能力仍能启动。
        try { journals.Migrate(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { }
        secrets = new(journals.DirectoryPath);
        clipboard = Pane.Services.Clipboard.ClipboardCloudLink.For(store);
        this.notes = notes;
        if (notes != null) notes.Changed += NotesChanged;
        categories = (extensions ?? []).Concat(new[]{"clip","cliptags","control"}.Select(c=>new ClipboardCategory(this,c))).Append(new NotesCategory(this)).ToDictionary(c => c.Name);
        clipboard.Owner=()=>Options.Backend == SyncBackendKind.Cloud && activeToken != null ? cloudAccount?.SyncIdentity().Owner : null;
        clipboard.DeviceName=id=>OtherDevices.FirstOrDefault(d=>d.Id==id)?.Name;
        clipboard.Wake=()=>{if(Options.Clipboard)Wake();};
        clipboard.FilesEnabled = () => FilesEnabled;
        clipboard.FetchOriginal = FetchOriginalAsync;
        RestoreLibrary();
        store.Changed += SettingsChanged;
        store.UsageChanged += UsageChanged;
        SelectWorker();
    }
    internal void AttachAccount(AccountService? value)
    {
        lock (gate)
        {
            if (cloudAccount != null) cloudAccount.Changed -= AccountChanged;
            cloudAccount = value;
            if (value != null) value.Changed += AccountChanged;
            if (Options.Backend == SyncBackendKind.Cloud) Restart(true);
        }
    }
    internal Task Drained { get { lock (gate) return worker; } }
    void SelectWorker(bool force = false)
    {
        lock (gate)
        {
            if (disposed || configuring) return;
            if (Options.Backend == SyncBackendKind.Cloud) Restart(force);
            else RestartFree(force);
        }
    }
    void Wake() => wake?.Writer.TryWrite(true);
    void SettingsChanged(object? sender, EventArgs args)
    {
        SelectWorker();
        lock(gate) if (run != null && Options.Settings)
        {
            var current = store.Current;
            if (observed != null && !ReferenceEquals(observed,current))
            {
                edits.Enqueue((observed,current,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                settingsTimer!.Change(2000, Timeout.Infinite);
            }
            observed = current;
        }
    }
    void UsageChanged()
    {
        lock(gate) if (run != null && Options.Usage)
        {
            Interlocked.Exchange(ref usageDue,Environment.TickCount64 + 30000);
            usageTimer!.Change(30000, Timeout.Infinite);
        }
    }
    void AccountChanged(object? sender, EventArgs args)
    {
        ScheduleSubscriptionExpiry();
        SelectCloud(State == SyncState.Paused && PauseReason == SyncPauseReason.NoSubscription || FilesEnabled != (fileTransfer != null));
    }
    void SelectCloud(bool force)
    {
        lock (gate) if (!configuring && Options.Backend == SyncBackendKind.Cloud) Restart(force);
    }
    void Status(SyncState state, SyncPauseReason? pause = null, string? error = null)
    {
        State = state;
        PauseReason = pause;
        ErrorCode = error;
        Changed?.Invoke(this,EventArgs.Empty);
    }
    void Restart(bool force = false)
    {
        lock(gate)
        {
            if (disposed || configuring || Options.Backend != SyncBackendKind.Cloud) return;
            var options = Options;
            var identity = cloudAccount?.SyncIdentity() ?? default;
            string? token = options.Enabled && store.Current.Modules?.GetValueOrDefault("cloud") == true ? identity.Token : null;
            if (!force && activeToken == token && Equals(activeOptions,options) && (token != null || State != SyncState.Paused && cloudAccount?.State != AccountState.NeedsSignIn)) return;
            run?.Cancel();
            run = null;
            immediate?.TrySetCanceled();
            immediate = null;
            if (activeToken != token) choice = null;
            activeToken = token;
            activeOptions = options;
            observed = store.Current;
            edits.Clear();
            store.OtherCounts = new Dictionary<string,int>();
            store.OtherCommands = [];
            OtherDevices = token == null ? [] : account.LoginDevices.Where(d => !d.Current).ToArray();
            if (token == null)
            {
                bool expired = options.Enabled && cloudAccount?.State == AccountState.NeedsSignIn;
                Status(expired ? SyncState.Paused : SyncState.Off, expired ? SyncPauseReason.NeedsSignIn : null);
                return;
            }
            wake ??= Channel.CreateBounded<bool>(1);
            settingsTimer ??= new(_ => Wake()); usageTimer ??= new(_ => { Interlocked.Exchange(ref usageDue,0); Wake(); });
            var lifetime = run = new();
            var previous = worker;
            worker = Task.Run(async () =>
            {
                try
                {
                    await previous;
                    lifetime.Token.ThrowIfCancellationRequested();
                    editTimes.Clear();
                    backend = new CloudSyncBackend(account, token, (rev, pending) => fileTransfer?.Notify(rev, pending));
                    file = journals.PathFor(SyncBackendKind.Cloud, identity.Owner!);
                    await Run(token,identity.Key!,identity.Owner!,options,lifetime.Token);
                }
                catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
                finally { lock(gate) { if (ReferenceEquals(run,lifetime)) run = null; lifetime.Dispose(); } }
            });
        }
    }
    public Task ApplyAsync(SyncOptions options, CancellationToken ct) => Configure(async () =>
    {
        ct.ThrowIfCancellationRequested();
        await StopWorker();
        ApplyRemember(options);
        store.UpdateFromSync(s =>
        {
            // null 表示从未设置过名单，显式清空后保存的是空数组。
            var next = options;
            if (next.ExcludedApps == null)
            {
                var apps = s.SyncOptions.ExcludedApps;
                if (apps == null && !s.SyncOptions.Clipboard && next.Clipboard)
                    apps = ["rdpclip.exe", "SunloginClient.exe", "ToDesk.exe", "AnyDesk.exe", "TeamViewer.exe", "rustdesk.exe", "parsecd.exe", SettingsStore.RemoteAppExe];
                next = next with { ExcludedApps = apps };
            }
            return s with { SyncOptions = next, RemoteAppExclusionMigrated = s.RemoteAppExclusionMigrated || next.ExcludedApps != null };
        });
    },ct);
    public Task SyncNowAsync(CancellationToken ct)
    {
        lock(gate)
        {
            if (run == null || PauseReason == SyncPauseReason.NeedsMergeChoice) return Task.CompletedTask;
            immediate ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wake();
            return immediate.Task.WaitAsync(ct);
        }
    }
    public Task ResolveMergeAsync(SyncMergeChoice selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock(gate) if (PauseReason == SyncPauseReason.NeedsMergeChoice)
        {
            choice = selected;
            Restart(true);
        }
        return Task.CompletedTask;
    }
    readonly Dictionary<string,ISyncCategory> categories;
    string localDeviceId="";

    async Task Run(string token, string encodedKey, string owner, SyncOptions options, CancellationToken ct)
    {
        var device = localDeviceId = account.DeviceId;
        var key = CloudKeys.Decode(encodedKey);
        var keyId = CloudKeys.Check(key);
        var delay = 5;
        bool fetchDevices = true;
        SyncJournal? journal = null;
        TaskCompletionSource? pending = null;
        try
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    lock(gate)
                    {
                        while(wake!.Reader.TryRead(out _)) { }
                        if (pending == null) { pending = immediate; immediate = null; }
                    }
                    Status(SyncState.Syncing);
                    journal ??= journals.Cloud(owner, keyId);
                    // 同一账号以 Fresh 重设密码会清空云端并更换密钥，旧游标和派生 id 都不能再用。
                    if (journal.Account == owner && journal.KeyId != keyId) journal = new();
                    LastSuccessAt = journal.LastSuccess;
                    if (FilesEnabled)
                    {
                        fileTransfer ??= new(store, account, token, owner, key, ct, () => Changed?.Invoke(this, EventArgs.Empty),
                            p => Progress?.Invoke(this, p));
                        ScheduleSubscriptionExpiry();
                        await fileTransfer.Prepare(ct);
                    }
                    bool syncNotes = NotesEnabled(options);
                    if (syncNotes && (fetchDevices || pending != null)) fetchDevices = !await RefreshDevices(ct);
                    bool initial = journal.NotesEnabled != NotesEnabled(options) || !journal.Initialized || journal.Account != owner || journal.SettingsEnabled != options.Settings || journal.UsageEnabled != options.Usage || journal.ClipboardEnabled != ClipboardEnabled(options);
                    initial |= journal.ClipboardFilesEnabled != (ClipboardEnabled(options) && options.ClipScope == ClipSyncScope.TextAndImages);
                    if (initial)
                    {
                        if (!await Initial(journal, owner, key, device, options, ct)) return;
                    }
                    await Exchange(journal, key, device, options, initial || pending != null, ct);
                    if (!syncNotes && (fetchDevices || options.Clipboard && pending != null)) fetchDevices = !await RefreshDevices(ct);
                    journal.LastSuccess = LastSuccessAt = DateTimeOffset.UtcNow;
                    journal.Save(file);
                    journals.MarkOwner(owner);
                    delay = 5;
                    Status(SyncState.Idle);
                    pending?.TrySetResult(); pending = null;
                    lock(gate) if (immediate != null) continue;
                    await Wait(Checkpoint(journal), ct);
                }
                catch (AccountService.Failure e) when(e.Status == 410 && e.Code == "cursor_expired")
                { journal!.Initialized = false; journal.Save(file); }
                catch (AccountService.Failure e) when(e.Status == 401)
                {
                    await account.ExpireAsync(token,ct);
                    return;
                }
                catch (AccountService.Failure e) when(e.Status == 426 || e.Code == "subscription_required")
                {
                    Status(SyncState.Paused,e.Status == 426 ? SyncPauseReason.ClientOutdated : SyncPauseReason.NoSubscription);
                    return;
                }
                catch(Exception e) when(!ct.IsCancellationRequested)
                {
                    var f = e as AccountService.Failure;
                    Status(SyncState.Error,error:f?.Code ?? (e is IOException or HttpRequestException or OperationCanceledException ? "network" : "sync_data"));
                    journal = null;
                    await Task.Delay(TimeSpan.FromSeconds((int?)f?.Detail?["retry_after"] ?? delay),ct);
                    delay = Math.Min(300,delay*2);
                }
            }
        }
        finally
        {
            try
            {
                if (ct.IsCancellationRequested && cloudAccount?.SyncIdentity().Owner == owner) FlushLocal(owner,key,device,options);
            }
            finally
            {
                var transfer = fileTransfer;
                fileTransfer = null;
                if (transfer != null) await transfer.DisposeAsync();
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }
            pending?.TrySetResult();
            lock(gate) if (!ct.IsCancellationRequested) { immediate?.TrySetResult(); immediate = null; }
        }
    }
    async Task<bool> RefreshDevices(CancellationToken ct)
    {
        var devices = await account.GetDevicesAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (devices.Value != null) OtherDevices = devices.Value.Where(d => !d.Current).ToArray();
        clipboard.History?.StorageNotify();
        return devices.Ok;
    }
    async Task Wait(string? checkpoint, CancellationToken ct)
    {
        while(true)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var local = wake!.Reader.WaitToReadAsync(wait.Token).AsTask();
            var remote = Backend.WaitAsync(checkpoint,wait.Token);
            var first = await Task.WhenAny(local,remote);
            await wait.CancelAsync();
            try
            {
                var reply = await remote;
                if (reply || IsFree) return;
                // 设备改名不推进记录游标，空闲长轮询到期时更新名称。
                if(ClipboardEnabled(Options) || NotesEnabled(Options))
                {
                    var devices=await account.GetDevicesAsync(ct);
                    if(devices.Ok)
                    {
                        var other=devices.Value!.Where(d=>!d.Current).ToArray();
                        if(!OtherDevices.SequenceEqual(other)){OtherDevices=other;clipboard.History?.StorageNotify();Changed?.Invoke(this,EventArgs.Empty);}
                    }
                }
            }
            catch(OperationCanceledException) when(local.IsCompletedSuccessfully) { return; }
            if(first == local) return;
        }
    }
    public async ValueTask DisposeAsync()
    {
        lock(gate)
        {
            if (disposed) return;
            disposed = true;
            if (notes != null) notes.Changed -= NotesChanged;
            clipboard.Owner=null; clipboard.Wake=null; clipboard.DeviceName=null; clipboard.FilesEnabled=null; clipboard.FetchOriginal=null;
            immediate?.TrySetCanceled(); immediate = null;
            run?.Cancel();
            if (cloudAccount != null) cloudAccount.Changed -= AccountChanged;
            store.Changed -= SettingsChanged;
            store.UsageChanged -= UsageChanged;
            settingsTimer?.Dispose(); usageTimer?.Dispose(); subscriptionExpiry?.Dispose();
        }
        await worker.ConfigureAwait(false);
        ClearFreeKey();
        Task[] transfers;
        lock(gate)transfers=fetching.Values.ToArray();
        await Task.WhenAll(transfers).ConfigureAwait(false);
        store.OtherCounts = new Dictionary<string,int>();
        store.OtherCommands = [];
    }
}
