using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;

namespace Pane.Services.Cloud;

internal sealed class ClipFileTransfer : IAsyncDisposable
{
    readonly SettingsStore settings;
    readonly ClipboardCloudLink clipboard;
    readonly string owner;
    readonly byte[] key;
    readonly AccountService.Relay relay;
    readonly ClipFileStore cache;
    readonly LanCredentials credentials;
    readonly LanDiscovery lan;
    readonly CancellationTokenSource lifetime;
    readonly Action changed;
    readonly Action<ClipFileProgress> progress;
    readonly ConcurrentDictionary<string, SemaphoreSlim> lanes = new();
    readonly Dictionary<(string Clip, string File), (CancellationTokenSource Stop, Task<CloudResult> Task)> transfers = [];
    readonly object gate = new();
    readonly List<Task> background = [];
    readonly Task monitor;
    readonly SemaphoreSlim uploads = new(1);
    readonly string budgetPath;
    readonly JsonArray budget;
    readonly string indexPath;
    JsonObject staged;
    CancellationTokenSource? debounce;
    long revision;
    int requests;
    volatile bool usable;
    X509Certificate2? certificate;
    internal ClipFileTransfer(SettingsStore settings, AccountService account, string token, string owner, byte[] key,
        CancellationToken ct, Action changed, Action<ClipFileProgress> progress, LanDiscovery? discovery = null)
    {
        this.settings = settings; this.owner = owner; this.key = key; this.changed = changed; this.progress = progress;
        lan = discovery ?? new();
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        clipboard = ClipboardCloudLink.For(settings); cache = new(settings); relay = new(account, token);
        credentials = new(account, account.LanSecrets, account.LanSessionLock, token, owner, account.DeviceId);
        indexPath = Path.Combine(settings.DirectoryPath, "cloud", "file-relay-" + SyncCrypto.Id(key, "clip", owner) + ".json");
        staged = File.Exists(indexPath) ? JsonNode.Parse(File.ReadAllText(indexPath))!.AsObject() : new();
        budgetPath = Path.Combine(settings.DirectoryPath, "cloud", "file-budget.json");
        budget = File.Exists(budgetPath) ? JsonNode.Parse(File.ReadAllText(budgetPath))!.AsArray() : new();
        clipboard.Copied += Copied;
        lan.Changed = changed;
        monitor = Task.Run(Monitor);
    }
    StoredClip[] Clips => clipboard.History?.CloudSnapshot(owner, "clip").Clips ?? [];
    internal ClipFileTransferStatus Status => new(lifetime.IsCancellationRequested ? ClipLanState.Off : usable ? lan.State : ClipLanState.NoCredential,
        usable ? lan.Peers : 0, credentials.Expires, Clips.Where(c => c.Replica!.Origin != null).SelectMany(c => c.Entry.FileItems ?? [])
            .Where(f => f.State == ClipFileState.Ready).Sum(f => f.Length), settings.Current.Clipboard.FileCacheMegabytes * 1048576L);

    async Task Monitor()
    {
        var ct = lifetime.Token;
        CancellationTokenSource? network = null;
        Task listening = Task.CompletedTask;
        long cleaned = 0;
        try
        {
            do
            {
                usable = credentials.Valid;
                if (usable && network == null)
                {
                    network = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    certificate = credentials.Certificate();
                    listening = lan.Run(credentials, certificate, key, Source, network.Token, Invalidate);
                    changed();
                }
                long previousRevision = credentials.Revision;
                try { await credentials.Refresh(Interlocked.Read(ref revision), ct); }
                catch (Exception e) when (!ct.IsCancellationRequested && e is not OutOfMemoryException) { }
                usable = credentials.Valid;
                if ((!usable || previousRevision != credentials.Revision || listening.IsCompleted ||
                    certificate?.NotAfter.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(2)) && network != null)
                {
                    network.Cancel();
                    try { await listening; } catch (Exception e) when (e is not OutOfMemoryException) { }
                    network.Dispose(); network = null;
                    certificate?.Dispose(); certificate = null;
                    if (!usable || previousRevision != credentials.Revision) CancelAll();
                    changed();
                }
                if (usable && Interlocked.Exchange(ref requests, 0) > 0) Queue(ProcessRequests);
                if (Environment.TickCount64 - cleaned > 86400000 || cleaned == 0)
                {
                    try { Clean(false, 0); cleaned = Environment.TickCount64; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                await Task.Delay(1000, ct);
            } while (!ct.IsCancellationRequested);
        }
        finally
        {
            usable = false; network?.Cancel();
            try { await listening; } catch (Exception e) when (e is not OutOfMemoryException) { }
            network?.Dispose(); changed();
        }
    }

    internal void Notify(long rev, int pending)
    {
        if (rev > Interlocked.Read(ref revision)) Interlocked.Exchange(ref revision, rev);
        if (pending > 0) Interlocked.Exchange(ref requests, pending);
    }

    internal async Task Prepare(CancellationToken ct)
    {
        if (clipboard.History is not {} history) return;
        foreach (var c in Clips.Where(c => c.Entry.Kind == ClipKind.Files && c.Replica!.Origin == null &&
            c.FileWriteTimes == null && c.Entry.Files is { Count: > 0 }))
        {
            if (settings.Current.SyncOptions.ExcludedApps?.Contains(c.Replica!.Program ?? "", StringComparer.OrdinalIgnoreCase) == true) continue;
            try
            {
                long generation = Interlocked.Read(ref clipboard.CopyGeneration);
                var (files, times) = await ClipFileStore.Snapshot(c.Entry.Files!, ct);
                if (history.AttachFiles(c, files, times, ClipFileManifest.Fingerprint(files)) && settings.Current.SyncOptions.FileRelay &&
                    generation == Interlocked.Read(ref clipboard.CopyGeneration) &&
                    !history.Snapshot().Any(e => e.CopiedAt > c.Entry.CopiedAt))
                {
                    CancellationTokenSource next;
                    lock (gate) { debounce?.Cancel(); next = debounce = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); }
                    Queue(async _ =>
                    {
                        try
                        {
                            await Task.Delay(3000, next.Token);
                            while (!usable) await Task.Delay(1000, next.Token);
                            foreach (var f in files.Where(f => f.Relayable))
                                await Stage(c.Replica!.Id, f.FileId, f.Version, next.Token);
                        }
                        finally { lock (gate) { if (debounce == next) debounce = null; } next.Dispose(); }
                    });
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }
        if (usable)
        {
            var live = Clips.Where(c => c.FileWriteTimes != null && c.Entry.FileItems != null)
                .SelectMany(c => c.Entry.FileItems!.Where((_, i) => i < c.FileWriteTimes!.Length && c.FileWriteTimes[i] >= 0))
                .Select(f => f.FileId + "." + f.Version).ToHashSet();
            if (!await uploads.WaitAsync(0, ct)) return;
            try
            {
                foreach (var (id, value) in staged.ToArray())
                    if (!live.Contains(id))
                    {
                        try { await relay.Delete((string)value!, ct); }
                        catch (AccountService.Failure e) when (e.Status is 404 or 410) { }
                        catch (Exception e) when (e is AccountService.Failure or HttpRequestException or IOException) { continue; }
                        staged.Remove(id); SaveIndex();
                    }
            }
            finally { uploads.Release(); }
        }
    }

    void Copied()
    {
        lock (gate) debounce?.Cancel();
    }
    void Queue(Func<CancellationToken, Task> work)
    {
        lock (gate)
        {
            if (lifetime.IsCancellationRequested) return;
            background.RemoveAll(t => t.IsCompleted);
            background.Add(Task.Run(async () =>
            {
                try { await work(lifetime.Token); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            }));
        }
    }

    (ClipFileItem Item, long Stamp)? Source(string id, string ver)
    {
        if (!usable || lifetime.IsCancellationRequested) return null;
        foreach (var c in Clips.Where(c => c.Replica!.Origin == null && c.FileWriteTimes != null))
        {
            var files = c.Entry.FileItems!;
            for (int i = 0; i < files.Count; i++)
                if (files[i].FileId == id && files[i].Version == ver && i < c.FileWriteTimes!.Length && c.FileWriteTimes[i] >= 0)
                    return (files[i], c.FileWriteTimes[i]);
        }
        return null;
    }
    void Invalidate(string id, string ver) => clipboard.History?.InvalidateFile(owner, id, ver);

    void Reserve(int bytes)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        while (budget.Count > 0 && (long)budget[0]!["at"]! <= now - 3600) budget.RemoveAt(0);
        if (budget.Sum(e => (long)e!["bytes"]!) + bytes > (200L << 20))
            throw new AccountService.Failure("local_rate_limit");
        if (budget.Count > 0 && (long)budget[^1]!["at"]! == now)
            budget[^1]!["bytes"] = (long)budget[^1]!["bytes"]! + bytes;
        else budget.Add((JsonNode)new JsonObject { ["at"] = now, ["bytes"] = (long)bytes });
        File.WriteAllText(budgetPath + ".tmp", budget.ToJsonString());
        File.Move(budgetPath + ".tmp", budgetPath, true);
    }
    void SaveIndex()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        File.WriteAllText(indexPath + ".tmp", staged.ToJsonString());
        File.Move(indexPath + ".tmp", indexPath, true);
    }
    async Task Stage(string clip, string id, string ver, CancellationToken ct)
    {
        if (!settings.Current.SyncOptions.FileRelay) throw new AccountService.Failure("relay_disabled");
        if (!usable || !credentials.Valid) throw new AccountService.Failure("files_disabled");
        if (clipboard.History?.CloudLookup(owner, clip)?.Entry.FileItems?.Any(f => f.FileId == id && f.Version == ver) != true)
            throw new AccountService.Failure("source_changed");
        var (f, stamp) = Source(id, ver) ?? throw new AccountService.Failure("source_changed");
        if (!f.Relayable) throw new AccountService.Failure("too_large");
        await uploads.WaitAsync(ct);
        try
        {
            while (usable && !ct.IsCancellationRequested)
            {
                try
                {
                    string obj = await relay.Upload(f, clip, stamp, key, ct, Reserve, () => Invalidate(id, ver));
                    staged[id + "." + ver] = obj; SaveIndex(); return;
                }
                catch (AccountService.Failure e) when (e.Code == "local_rate_limit") { return; }
                catch (AccountService.Failure e) when (e.Code == "relay_busy" || e.Status == 429)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp((int?)e.Detail?["retry_after"] ?? 30, 1, 3600)), ct);
                }
            }
        }
        finally { uploads.Release(); }
    }
    async Task ProcessRequests(CancellationToken ct)
    {
        foreach (var request in (await relay.Requests(ct))["requests"]!.AsArray())
        {
            string id = (string)request!["file_id"]!, ver = (string)request["version"]!;
            try { await Stage((string)request["clip"]!, id, ver, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException || e is AccountService.Failure { Code: "source_changed" or "relay_disabled" or "too_large" })
            { await relay.Decline(id, ver, e is AccountService.Failure f ? f.Code : "source_changed", ct); }
        }
    }

    internal (ClipFileRoute Route, string? Error) Probe(string clipId, string fileId)
    {
        var clip = clipboard.History?.Lookup(clipId);
        if (clip?.Replica?.Owner != owner || clip?.Entry.FileItems?.FirstOrDefault(f => f.FileId == fileId) is not {} file)
            return (ClipFileRoute.None, "not_supported");
        if (file.Length > ClipFileLimits.LanMaxBytes) return (ClipFileRoute.None, "too_large");
        if (file.ChunkBytes != ClipFileLimits.ChunkBytes) return (ClipFileRoute.None, "not_supported");
        if (!usable || !credentials.Valid || lifetime.IsCancellationRequested) return (ClipFileRoute.None, "files_disabled");
        if (clip.Replica.Origin is {} origin && lan.Peer(origin) != null) return (ClipFileRoute.Lan, null);
        if (!file.Relayable) return (ClipFileRoute.None, "lan_only");
        return settings.Current.SyncOptions.FileRelay ? (ClipFileRoute.Relay, null) : (ClipFileRoute.None, "relay_disabled");
    }

    internal async Task<CloudResult> Fetch(string id, IReadOnlyList<string>? wanted, bool lanOnly, CancellationToken ct)
    {
        var clip = clipboard.History?.Lookup(id);
        if (clip?.Replica?.Owner != owner || clip?.Replica?.Origin == null || clip.Entry.FileItems is not {} items) return new("not_supported");
        var work = items.Where(f => f.State != ClipFileState.Ready && (wanted == null || wanted.Contains(f.FileId)))
            .Select(f => Start(clip, f, lanOnly, ct)).ToArray();
        var results = await Task.WhenAll(work);
        return new(results.FirstOrDefault(r => !r.Ok)?.Error);
    }
    Task<CloudResult> Start(StoredClip clip, ClipFileItem file, bool lanOnly, CancellationToken ct)
    {
        var id = (clip.Entry.Id, file.FileId);
        lock (gate)
        {
            if (transfers.TryGetValue(id, out var running)) return running.Task.WaitAsync(ct);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            var task = Task.Run(() => Download(clip, file, lanOnly, stop.Token));
            transfers[id] = (stop, task);
            _ = task.ContinueWith(_ => { lock (gate) { transfers.Remove(id); stop.Dispose(); } }, TaskScheduler.Default);
            return task;
        }
    }

    async Task<CloudResult> Download(StoredClip c, ClipFileItem f, bool lanOnly, CancellationToken ct)
    {
        string clip = c.Entry.Id, origin = c.Replica!.Origin!;
        var history = clipboard.History!;
        var route = ClipFileRoute.None;
        void Set(ClipFileState state, string? error = null)
        {
            f = f with { State = state, Route = route, Error = error };
            if (!history.UpdateFile(clip, f)) throw new OperationCanceledException();
        }
        try
        {
            Set(ClipFileState.Queued);
            var lane = lanes.GetOrAdd(origin, _ => new(2));
            await lane.WaitAsync(ct);
            try
            {
                var decision = Probe(clip, f.FileId); route = decision.Route;
                if (decision.Error != null) throw new AccountService.Failure(decision.Error);
                if (lanOnly && route != ClipFileRoute.Lan) throw new AccountService.Failure("source_offline");
                Clean(false, f.Length);
                cache.CheckSpace(f);
                var watch = Stopwatch.StartNew();
                long last = -250;
                var samples = new Queue<(long Time, long Bytes)>();
                samples.Enqueue((0, 0));
                void Progress(long count)
                {
                    long elapsed = watch.ElapsedMilliseconds;
                    if (elapsed - last < 250) return;
                    while (samples.Count > 1 && samples.Peek().Time < elapsed - 2000) samples.Dequeue();
                    var baseline = samples.Peek();
                    long speed = last < 0 ? 0 : 1000 * (count - baseline.Bytes) / Math.Max(1, elapsed - baseline.Time);
                    progress(new(clip, f.FileId, route, count, f.Length, speed));
                    samples.Enqueue((elapsed, count)); last = elapsed;
                }
                Set(ClipFileState.Transferring);
                string? path = null;
                if (route == ClipFileRoute.Lan)
                {
                    var endpoint = lan.Peer(origin) ?? throw new AccountService.Failure("blocked");
                    async Task<string> LanFetch() => await LanClient.Connect(endpoint.Remote, endpoint.Local, credentials, certificate!,
                        async (dev, link) =>
                        {
                            if (dev != origin) throw new AuthenticationException();
                            await link.WriteJson(new() { ["op"] = "GET", ["file_id"] = f.FileId, ["ver"] = f.Version, ["from_chunk"] = 0 }, ct);
                            var reply = await link.ReadJson(ct);
                            if (reply["error"] != null) throw new AccountService.Failure((string)reply["error"]!);
                            using var crypto = new ClipFileCrypto(key, f);
                            if ((long?)reply["len"] != f.Length || (int?)reply["n"] != crypto.Count) throw new InvalidDataException("verify_failed");
                            return await cache.Receive(f, key, (_, buffer, cancel) => link.ReadChunk(buffer, cancel), async cancel =>
                            {
                                if ((bool?)(await link.ReadJson(cancel))["done"] != true) throw new InvalidDataException("verify_failed");
                            }, Progress, () => Set(ClipFileState.Verifying), ct);
                        }, ct);
                    try
                    {
                        try { path = await LanFetch(); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { path = await LanFetch(); }
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested && e is SocketException or OperationCanceledException)
                    {
                        if (lanOnly || !f.Relayable || !settings.Current.SyncOptions.FileRelay) throw new AccountService.Failure(
                            lanOnly ? "blocked" : !f.Relayable ? "lan_only" : "relay_disabled");
                        route = ClipFileRoute.Relay;
                    }
                }
                if (path == null)
                {
                    var pending = Stopwatch.StartNew();
                    string obj;
                    while (true)
                    {
                        try { obj = await relay.Object(f, c.Replica.Id, origin, ct); break; }
                        catch (AccountService.Failure e) when (e.Code == "relay_pending")
                        {
                            if (pending.Elapsed >= TimeSpan.FromMinutes(10)) throw new AccountService.Failure("source_offline");
                            Set(ClipFileState.Queued, "relay_pending");
                            await Task.Delay(30000, ct);
                        }
                    }
                    Set(ClipFileState.Transferring);
                    path = await relay.Fetch(cache, f, obj, key, Progress, () => Set(ClipFileState.Verifying), ct);
                }
                f = f with { LocalPath = path, VerifiedBytes = f.Length };
                try
                {
                    lock (settings.StorageSync)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!ClipboardFileCache.Owned(cache.Root, f)) throw new IOException("cache_moved");
                        Set(ClipFileState.Ready);
                    }
                }
                catch
                {
                    string wroteRoot = Path.GetDirectoryName(Path.GetDirectoryName(path)!)!;
                    ClipboardFileCache.Remove(wroteRoot, f); throw;
                }
                Clean(false, 0); changed();
                return new();
            }
            finally { lane.Release(); }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string reason = ct.IsCancellationRequested ? "canceled" : e switch
            {
                AccountService.Failure { Status: 410 } => "relay_expired",
                AccountService.Failure a when a.Code is "denied" or "too_large" or "not_supported" or "files_disabled" or
                    "relay_disabled" or "relay_pending" or "relay_expired" or "source_changed" or "source_offline" or
                    "quota_exceeded" or "subscription_required" or "blocked" or "lan_only" => a.Code,
                AuthenticationException => "denied", InvalidDataException => "verify_failed",
                IOException io when io.Message == "disk_full" => "disk_full", SocketException => "blocked", _ => "network"
            };
            history.UpdateFile(clip, f with { State = reason == "canceled" ? ClipFileState.Canceled : ClipFileState.Failed,
                Error = reason, LocalPath = null, VerifiedBytes = 0 });
            return new(reason);
        }
    }

    internal void AutoReceive(StoredClip c)
    {
        if (!settings.Current.SyncOptions.LanAutoWrite || c.Entry.FileItems?.All(f => f.Relayable) != true || lan.Peer(c.Replica!.Origin!) == null) return;
        Queue(async ct =>
        {
            if ((await Fetch(c.Entry.Id, null, true, ct)).Ok && clipboard.History is {} h && h.Lookup(c.Entry.Id) is {} received &&
                received.Entry.FileItems!.All(f => f.State == ClipFileState.Ready && f.Route == ClipFileRoute.Lan))
                await h.WriteReceived(received, ct);
        });
    }
    internal void Cancel(string id, string? file)
    {
        lock (gate)
            foreach (var (pair, job) in transfers)
                if (pair.Clip == id && (file == null || file == pair.File)) job.Stop.Cancel();
    }
    void CancelAll() { lock (gate) foreach (var job in transfers.Values) job.Stop.Cancel(); }

    void Clean(bool all, long reserve)
    {
        var history = clipboard.History;
        var clips = Clips.Where(c => c.Replica!.Origin != null).ToArray();
        var files = clips.SelectMany(c => (c.Entry.FileItems ?? []).Where(f => f.LocalPath != null && f.State == ClipFileState.Ready)
            .Select(f => (Clip: c, File: f, Used: File.GetLastAccessTimeUtc(f.LocalPath!)))).OrderBy(t => t.Used).ToArray();
        long total = files.Sum(x => x.File.Length), limit = settings.Current.Clipboard.FileCacheMegabytes * 1048576L;
        foreach (var x in files.Where(x => !x.Clip.Entry.Pinned && x.Clip.Entry.Tags.Count == 0))
        {
            if (!all && total + reserve <= limit && x.Used >= DateTime.UtcNow.AddDays(-settings.Current.Clipboard.FileCacheDays)) continue;
            lock (gate) if (transfers.ContainsKey((x.Clip.Entry.Id, x.File.FileId))) continue;
            try { cache.Delete(x.File); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            total -= x.File.Length;
            history?.UpdateFile(x.Clip.Entry.Id, x.File with { State = ClipFileState.Evicted, LocalPath = null, VerifiedBytes = 0, Route = ClipFileRoute.None });
        }
    }
    internal async Task Clear(CancellationToken ct)
    {
        List<Task> jobs = [];
        List<(string Clip, string File)> canceled = [];
        lock (gate)
        {
            foreach (var (id, job) in transfers)
            { job.Stop.Cancel(); jobs.Add(job.Task); canceled.Add(id); }
        }
        await Task.WhenAll(jobs).WaitAsync(ct);
        foreach (var (clip, id) in canceled)
        {
            var h = clipboard.History;
            var current = h?.Lookup(clip)?.Entry;
            if (current is { Pinned:false, Tags.Count:0 } && current.FileItems?.FirstOrDefault(f => f.FileId == id) is { State:ClipFileState.Canceled } f)
                h!.UpdateFile(clip, f with { State=ClipFileState.Evicted, Error=null, Route=ClipFileRoute.None });
        }
        Clean(true, 0); changed();
    }
    public async ValueTask DisposeAsync()
    {
        clipboard.Copied -= Copied;
        lifetime.Cancel(); CancelAll();
        try { await monitor; }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or UnauthorizedAccessException) { }
        Task[] tasks;
        lock (gate) tasks = [..background, ..transfers.Values.Select(t => t.Task)];
        await Task.WhenAll(tasks);
        certificate?.Dispose(); credentials.Dispose(); lifetime.Dispose();
    }
}
