using Pane.Settings;

namespace Pane.Services.Launcher;

internal interface IAppIndex
{
    LauncherSnapshot Current { get; }
    bool Ready { get; }
    event EventHandler? Changed;
    void Refresh(bool invalidate = false, bool onOpen = false);
}

// 两个面板读取同一份快照。设置在构建中改变时只排一次后续构建。
internal sealed class SharedAppIndex : IAppIndex, IDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stop = new();
    readonly SettingsStore store;
    internal readonly ILauncherIndex Backend;
    LauncherSnapshot snapshot = LauncherSnapshot.Empty;
    public LauncherSnapshot Current => Volatile.Read(ref snapshot);
    volatile bool ready;
    public bool Ready => ready;
    public event EventHandler? Changed;

    // 先按最新设置剔除扫描途中删除的便携入口，再一次性发布。
    internal void Publish(LauncherSnapshot result)
    {
        Volatile.Write(ref snapshot, FilterPortable(result));
        ready = true;
    }
    internal void PrunePortable() => Volatile.Write(ref snapshot, FilterPortable(Current));
    LauncherSnapshot FilterPortable(LauncherSnapshot data)
    {
        var entries = store.Current.Launcher.Portable;
        return data with { Apps = data.Apps.Where(a => a.PortablePath == null ||
            entries.Any(e => e.Kind == a.PortableKind && string.Equals(PortableCatalog.Normalize(e.Path) ?? e.Path,
                PortableCatalog.Normalize(a.PortablePath) ?? a.PortablePath,StringComparison.OrdinalIgnoreCase))).ToArray() };
    }
    internal void NotifyChanged() => Changed?.Invoke(this,EventArgs.Empty);
    Task worker = Task.CompletedTask;
    bool dirty = true, running, disposed;
    DateTimeOffset lastBuild;
    internal event Action<PersistedIndex>? Published;
    internal event Action? Started, Finished;
    internal event Action<string>? Failed;
    internal Task Indexing { get { lock(gate) return worker; } }
    internal bool Rebuilding { get { lock(gate) return dirty || running; } }

    internal SharedAppIndex(ILauncherIndex backend, SettingsStore settings)
    {
        Backend = backend;
        store = settings;
        if (backend is ProcessLauncherIndex process)
        {
            process.PortableProvider = () => store.Current.Launcher.Portable.ToArray();
            process.IconSettingsProvider = () => store.Current.Icons;
            process.OriginalsReady += Originals;
        }
    }

    void Originals(PersistedIndex value)
    {
        if (Current.Apps.Length == 0) Published?.Invoke(value);
    }

    public void Refresh(bool invalidate = false, bool onOpen = false)
    {
        lock (gate)
        {
            if (disposed) return;
            dirty |= invalidate;
            if (running || !onOpen && !dirty && DateTimeOffset.UtcNow - lastBuild < TimeSpan.FromMinutes(2)) return;
            dirty = false;
            running = true;
            worker = Task.Run(Build);
        }
    }

    async Task Build()
    {
        while (true)
        {
            try
            {
                Started?.Invoke();
                var value = await Backend.BuildAsync(store.Current.Launcher.Favorites, stop.Token).ConfigureAwait(false);
                Published?.Invoke(value);
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { Failed?.Invoke("Timeout"); }
            catch (Exception error) { Failed?.Invoke(error.GetType().Name); }
            lock (gate)
            {
                lastBuild = DateTimeOffset.UtcNow;
                if (disposed) return;
                if (!dirty) { running = false; break; }
                dirty = false;
            }
        }
        if (!disposed) Finished?.Invoke();
    }

    public void Dispose()
    {
        lock (gate) disposed = true;
        if (Backend is ProcessLauncherIndex process) process.OriginalsReady -= Originals;
        stop.Cancel();
        Indexing.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
