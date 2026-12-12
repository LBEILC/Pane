using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Pane.Contracts;
using Pane.Services.Ai;

namespace Pane.Services.Cloud;

internal sealed partial class SyncService
{
    readonly SemaphoreSlim configuration = new(1);
    readonly SecretStore secrets;
    byte[]? unlocked;
    string? unlockedLibrary;
    internal Func<ISyncBackend,ISyncBackend>? DecorateBackend { get; init; }
    internal Func<HttpMessageHandler>? DavHandler { get; init; }
    public SyncLibrary? Library { get; private set; }
    public IReadOnlyList<SyncLibraryInfo> OtherLibraries { get; private set; } = [];
    static SyncTarget Target(SyncOptions o) => new(o.Backend, o.FolderPath, o.DavUrl, o.DavUser, o.DavAllowWeakEtag);
    static string Location(SyncTarget t) => t.Kind == SyncBackendKind.Folder ? t.FolderPath! : t.DavUrl + " " + t.DavUser;
    static string KeyFile(string id) => LibraryEnvelope.ValidId(id) ? "key-" + id + ".dpapi" : throw new LibraryError("library_mismatch");
    static string PasswordFile(SyncTarget t) => "dav-" + Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(t.DavUrl?.TrimEnd('/') + "\0" + t.DavUser))) + ".dpapi";
    void ClearFreeKey()
    {
        if (unlocked != null) CryptographicOperations.ZeroMemory(unlocked);
        unlocked = null; unlockedLibrary = null;
    }
    void RestoreLibrary()
    {
        var o = Options;
        if (o.Backend == SyncBackendKind.Cloud || !LibraryEnvelope.ValidId(o.LibraryId)) { Library = null; OtherLibraries = []; ClearFreeKey(); return; }
        string id = o.LibraryId!;
        var target = Target(o);
        if (unlockedLibrary != id && o.RememberKey && secrets.Read(KeyFile(id)) is {} encoded)
        {
            try { unlocked = CloudKeys.Decode(encoded); unlockedLibrary = id; }
            catch (FormatException) { ClearFreeKey(); }
        }
        var info = Library?.Info.Id == id ? Library.Info : new(id,DateTimeOffset.UnixEpoch,0,null);
        Library = new(info, target, Location(target), o.RememberKey && unlockedLibrary == id, o.DavAllowWeakEtag);
    }
    void ApplyRemember(SyncOptions o)
    {
        if (!LibraryEnvelope.ValidId(o.LibraryId) || o.Backend == SyncBackendKind.Cloud) return;
        string name = KeyFile(o.LibraryId!);
        if (!o.RememberKey && File.Exists(Path.Combine(journals.DirectoryPath,name))) secrets.Write(name,null);
        if (o.RememberKey && unlockedLibrary == o.LibraryId && unlocked != null) secrets.Write(name,CloudKeys.Encode(unlocked));
    }
    ILibraryStorage Open(SyncTarget target, string? password = null) => target.Kind switch
    {
        SyncBackendKind.Folder => new FolderStorage(target.FolderPath, store.DirectoryPath),
        SyncBackendKind.WebDav => new DavStorage(target.DavUrl,target.DavUser,password ?? secrets.Read(PasswordFile(target)),target.AllowWeakEtag,DavHandler?.Invoke()),
        _ => throw new LibraryError("not_supported")
    };
    async Task StopWorker()
    {
        Task previous;
        Task[] transfers;
        lock(gate)
        {
            configuring = true; run?.Cancel(); immediate?.TrySetCanceled(); immediate = null;
            previous = worker; transfers = fetching.Values.ToArray();
        }
        await previous.ConfigureAwait(false);
        await Task.WhenAll(transfers).ConfigureAwait(false);
        backend = null;
        activeToken = null; activeOptions = null;
    }
    async Task Configure(Func<Task> work, CancellationToken ct)
    {
        await configuration.WaitAsync(ct).ConfigureAwait(false);
        try { await Task.Run(work, ct).ConfigureAwait(false); }
        finally
        {
            try
            {
                lock (gate)
                {
                    if (configuring)
                    {
                        configuring = false;
                        RestoreLibrary();
                        SelectWorker(true);
                    }
                }
            }
            finally { configuration.Release(); }
        }
    }
    async Task<CloudResult> Operation(Func<Task> action, CancellationToken ct)
    {
        try { await Configure(action, ct); return new(); }
        catch (Exception e) when (!ct.IsCancellationRequested) { return new(LibraryError.From(e)); }
    }
    public async Task<CloudResult<SyncProbe>> ProbeAsync(SyncTarget target, string? davPassword, CancellationToken ct)
    {
        try
        {
            return await Task.Run(async () =>
            {
                using var storage = Open(target,davPassword);
                bool reliable = await storage.Probe(ct);
                return new CloudResult<SyncProbe>(new(await LibraryEnvelope.Discover(storage,ct), reliable));
            },ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { return new(null,LibraryError.From(e)); }
    }
    async Task CheckWrites(ILibraryStorage storage, SyncTarget target, CancellationToken ct)
    {
        if (!await storage.Probe(ct) && !target.AllowWeakEtag) throw new LibraryError("weak_etag");
    }
    async Task<CloudResult> Connect(Func<Task> action, CancellationToken ct)
    {
        var result = await Operation(action,ct);
        if (!result.Ok) return result;
        await SyncNowAsync(ct);
        return ErrorCode == null ? new() : new(ErrorCode);
    }
    public Task<CloudResult> CreateLibraryAsync(SyncTarget target, string? davPassword, string passphrase, bool rememberKey, CancellationToken ct) =>
        Connect(async () =>
        {
            using var storage = Open(target,davPassword);
            await CheckWrites(storage,target,ct);
            if ((await LibraryEnvelope.Discover(storage,ct)).Count != 0) throw new LibraryError("library_exists");
            string id = Guid.NewGuid().ToString("D");
            byte[] key = RandomNumberGenerator.GetBytes(32);
            try
            {
                var envelope = LibraryEnvelope.Wrap(id,key,passphrase,null);
                string dir = LibraryEnvelope.PathFor(id);
                foreach (string suffix in new[]{ "", "/blobs", "/commits", "/devices" }) await storage.MakeDirectory(dir + suffix,ct);
                await envelope.Write(storage,ct);
                await Activate(target,davPassword,id,key,rememberKey,false,ct);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        },ct);
    public Task<CloudResult> JoinLibraryAsync(SyncTarget target, string? davPassword, string libraryId, SyncJoinChoice choice,
        string passphrase, bool rememberKey, CancellationToken ct) => Connect(async () =>
    {
        using var storage = Open(target,davPassword);
        var key = LibraryEnvelope.Unlock(await LibraryEnvelope.Read(storage,libraryId,ct),passphrase);
        try
        {
            await CheckWrites(storage,target,ct);
            // 先验证已有提交的库身份和认证，失败时仍留在原位置。
            var reader = new FileSyncBackend(storage,libraryId,"",key,new SyncJournal(),"");
            string? checkpoint = null;
            JsonObject page;
            do
            {
                page = await reader.ReadInitialAsync(checkpoint,ct);
                checkpoint = (string?)page["checkpoint"];
            } while ((bool?)page["more"] == true);
            await Activate(target,davPassword,libraryId,key,rememberKey,choice == SyncJoinChoice.Overwrite,ct);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    },ct);
    async Task Activate(SyncTarget target, string? password, string id, byte[] key, bool remember, bool overwrite, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await StopWorker();
        var options = Options with { Backend=target.Kind, LibraryId=id, Enabled=true, RememberKey=remember, DavAllowWeakEtag=target.AllowWeakEtag };
        options = target.Kind == SyncBackendKind.Folder ? options with { FolderPath=target.FolderPath } :
            options with { DavUrl=target.DavUrl, DavUser=target.DavUser };
        if (target.Kind == SyncBackendKind.WebDav && password != null) secrets.Write(PasswordFile(target),password);
        var path = journals.PathFor(target.Kind,id);
        if (overwrite)
        {
            var journal = journals.Load(path, LibraryEnvelope.KeyId(key));
            journal.Initialized = false; journal.Overwrite = true; journal.Settings.Clear(); journal.Usage = null;
            journal.Save(path);
        }
        ClearFreeKey(); unlocked = key.ToArray(); unlockedLibrary = id;
        ApplyRemember(options);
        store.UpdateFromSync(s => s with { SyncOptions=options });
    }
    public Task<CloudResult> UnlockAsync(string passphrase, bool rememberKey, CancellationToken ct) => Operation(async () =>
    {
        var o = Options; string id = o.LibraryId ?? throw new LibraryError("library_mismatch");
        using var storage = Open(Target(o));
        var key = LibraryEnvelope.Unlock(await LibraryEnvelope.Read(storage,id,ct),passphrase);
        try { await Activate(Target(o),null,id,key,rememberKey,false,ct); }
        finally { CryptographicOperations.ZeroMemory(key); }
    },ct);
    public Task<CloudResult> ChangePassphraseAsync(string currentPassphrase, string newPassphrase, CancellationToken ct) => Operation(async () =>
    {
        var o = Options; string id = o.LibraryId ?? throw new LibraryError("library_mismatch");
        if (unlocked == null || unlockedLibrary != id) throw new LibraryError("bad_passphrase");
        using var storage = Open(Target(o));
        var rows = await LibraryEnvelope.Read(storage,id,ct);
        var verified = LibraryEnvelope.Unlock(rows,currentPassphrase);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(verified,unlocked)) throw new LibraryError("library_mismatch");
            var next = LibraryEnvelope.Wrap(id,verified,newPassphrase,rows[0]);
            await next.Write(storage,ct);
            var published = await LibraryEnvelope.Read(storage,id,ct);
            if (published[0].Name != next.Name) throw new LibraryError("bad_passphrase");
            var check = LibraryEnvelope.Unlock(published,newPassphrase);
            try { if (!CryptographicOperations.FixedTimeEquals(check,verified)) throw new LibraryError("library_damaged"); }
            finally { CryptographicOperations.ZeroMemory(check); }
        }
        finally { CryptographicOperations.ZeroMemory(verified); }
    },ct);
    public Task<CloudResult> UpdateLocationAsync(SyncTarget target, string? davPassword, CancellationToken ct) => Operation(async () =>
    {
        var o = Options; string id = o.LibraryId ?? throw new LibraryError("library_mismatch");
        string? password = davPassword ?? (target.Kind == SyncBackendKind.WebDav ? secrets.Read(PasswordFile(target)) : null);
        using var storage = Open(target,password);
        if ((await LibraryEnvelope.Read(storage,id,ct)).Count == 0) throw new LibraryError("library_mismatch");
        await CheckWrites(storage,target,ct);
        await StopWorker();
        if (password != null && target.Kind == SyncBackendKind.WebDav) secrets.Write(PasswordFile(target),password);
        store.UpdateFromSync(s => s with { SyncOptions=o with { Backend=target.Kind, FolderPath=target.FolderPath ?? o.FolderPath,
            DavUrl=target.DavUrl ?? o.DavUrl, DavUser=target.DavUser ?? o.DavUser, DavAllowWeakEtag=target.AllowWeakEtag } });
        if (o.Backend == SyncBackendKind.WebDav && PasswordFile(Target(o)) != PasswordFile(target)) secrets.Write(PasswordFile(Target(o)),null);
    },ct);
    public Task<CloudResult> ForgetLibraryAsync(CancellationToken ct) => Operation(async () =>
    {
        var o = Options; string id = o.LibraryId ?? throw new LibraryError("library_mismatch");
        if (!LibraryEnvelope.ValidId(id) || o.Backend == SyncBackendKind.Cloud) throw new LibraryError("library_mismatch");
        await StopWorker();
        store.UpdateFromSync(s => s with { SyncOptions=o with { Enabled=false, LibraryId=null } });
        ClearFreeKey(); Library = null; OtherLibraries = [];
        secrets.Write(KeyFile(id),null);
        if (o.Backend == SyncBackendKind.WebDav) secrets.Write(PasswordFile(Target(o)),null);
        foreach (var kind in new[]{ SyncBackendKind.Folder, SyncBackendKind.WebDav })
        {
            var path = journals.PathFor(kind,id);
            foreach (var old in Directory.EnumerateFiles(journals.DirectoryPath,Path.GetFileName(path) + ".*")) File.Delete(old);
            File.Delete(path);
        }
    },ct);
    void RestartFree(bool force)
    {
        var o = Options;
        if (!force && Equals(activeOptions,o)) return;
        run?.Cancel(); run = null;
        immediate?.TrySetCanceled(); immediate = null;
        activeToken = null; activeOptions = o; observed = store.Current;
        OtherDevices = []; edits.Clear(); store.OtherCounts = new Dictionary<string,int>(); store.OtherCommands = [];
        if (!o.Enabled || Library == null) { Status(SyncState.Off); return; }
        if (unlockedLibrary != o.LibraryId || unlocked == null) { Status(SyncState.Paused,SyncPauseReason.NeedsUnlock); return; }
        var key = unlocked.ToArray();
        var previous = worker;
        wake ??= Channel.CreateBounded<bool>(1);
        settingsTimer ??= new(_ => Wake()); usageTimer ??= new(_ => { Interlocked.Exchange(ref usageDue,0); Wake(); });
        var lifetime = run = new();
        worker = Task.Run(async () =>
        {
            try
            {
                await previous;
                lifetime.Token.ThrowIfCancellationRequested();
                editTimes.Clear();
                await RunFree(o,key,lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                lock (gate) { if (ReferenceEquals(run,lifetime)) run=null; lifetime.Dispose(); }
            }
        });
    }
    async Task RunFree(SyncOptions o, byte[] key, CancellationToken ct)
    {
        var target = Target(o); string id = o.LibraryId!;
        string machine = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName)))[..16];
        string deviceFile = Path.Combine(journals.DirectoryPath,"device-" + machine);
        if (!File.Exists(deviceFile)) SyncJournalFiles.Atomic(deviceFile,Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("D")));
        string device = localDeviceId = File.ReadAllText(deviceFile);
        if (!LibraryEnvelope.ValidId(device)) throw new LibraryError("library_damaged");
        file = journals.PathFor(o.Backend,id);
        int failures = 0;
        ILibraryStorage? session = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                TaskCompletionSource? now;
                lock (gate) { while (wake!.Reader.TryRead(out _)) { } now=immediate; immediate=null; }
                try
                {
                    var storage = session ??= Open(target);
                    if (storage is DavStorage dav) await dav.CheckRoot(ct);
                    var libraryList = await LibraryEnvelope.Discover(storage,ct);
                    var info = libraryList.FirstOrDefault(l => l.Id == id) ?? throw new LibraryError("library_missing");
                    Library = new(info,target,Location(target),o.RememberKey,o.DavAllowWeakEtag);
                    OtherLibraries = libraryList.Where(l => l.Id != id).ToArray();
                    var j = journals.Load(file,LibraryEnvelope.KeyId(key));
                    var files = new FileSyncBackend(storage,id,device,key,j,file);
                    backend = DecorateBackend?.Invoke(files) ?? files;
                    LastSuccessAt = j.LastSuccess;
                    Status(SyncState.Syncing);
                    var envelopes = await LibraryEnvelope.Read(storage,id,ct);
                    if (envelopes.Count == 0) throw new LibraryError("library_missing");
                    await LibraryEnvelope.RetireOld(storage,id,envelopes,ct);
                    bool initial = !j.Initialized || j.SettingsEnabled != o.Settings || j.NotesEnabled != NotesEnabled(o) || j.UsageEnabled != o.Usage;
                    if (j.Pending != null) await Exchange(j,key,device,o,true,ct);
                    if (initial) await Initial(j,id,key,device,o,ct);
                    await Exchange(j,key,device,o,initial || now != null,ct);
                    j.LastSuccess = LastSuccessAt = DateTimeOffset.UtcNow;
                    j.Save(file);
                    failures = 0;
                    Status(SyncState.Idle);
                    now?.TrySetResult(); now=null;
                    await Wait(Checkpoint(j),ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    var code = LibraryError.From(e);
                    SyncPauseReason? pause = code switch {
                        "dav_auth"=>SyncPauseReason.CredentialsRejected, "folder_missing" or "dav_not_found"=>SyncPauseReason.LocationUnavailable,
                        "network" when failures > 0 => SyncPauseReason.LocationUnavailable, "library_missing"=>SyncPauseReason.LibraryMissing, _=>null };
                    if (code is "missing_parent" or "missing_blob") Status(SyncState.Idle);
                    else Status(pause.HasValue ? SyncState.Paused : SyncState.Error,pause,code);
                    now?.TrySetResult(); now=null;
                    failures++;
                    if (code == "storage_full")
                    {
                        // 容量不足时继续保存待发，只有显式重试或更换位置才再写。
                        while (true)
                        {
                            lock (gate) if (immediate != null) break;
                            await wake!.Reader.ReadAsync(ct);
                        }
                        continue;
                    }
                    using var delay = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    delay.CancelAfter(TimeSpan.FromSeconds(Math.Min(failures,5)*60));
                    try { await wake!.Reader.WaitToReadAsync(delay.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                finally { now?.TrySetCanceled(); }
            }
        }
        finally
        {
            session?.Dispose();
            if (ct.IsCancellationRequested) FlushLocal(id,key,device,o);
        }
    }
}
