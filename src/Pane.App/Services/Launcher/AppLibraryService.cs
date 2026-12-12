using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Launcher;

internal sealed class AppLibraryService : IAppLibrary, IDisposable
{
    readonly object gate = new();
    readonly object writer = new();
    readonly SettingsStore store;
    readonly IAppIndex index;
    readonly Func<LauncherSnapshot,IEnumerable<(LauncherItem Item,SearchName Name)>> commands;
    readonly Func<bool> darkTheme;
    readonly Timer timer;
    AppLibraryLayoutEditor layout;
    AppLibraryLayout? baseline, pending, writing;
    bool opened, disposed;
    AppLibraryApp[] apps = [];
    Dictionary<string, SearchName[]> names = [];
    AppLibrarySnapshot current = new([], [], [], new HashSet<string>(), false);
    public AppLibrarySnapshot Current => Volatile.Read(ref current);
    public event EventHandler? Changed;

    internal AppLibraryService(SettingsStore store, IAppIndex index,
        Func<LauncherSnapshot,IEnumerable<(LauncherItem Item,SearchName Name)>> commands, Func<bool> darkTheme)
    {
        this.store = store;
        this.index = index;
        this.commands = commands;
        this.darkTheme = darkTheme;
        baseline = store.Current.AppLibrary.Layout;
        layout = new(baseline);
        timer = new(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        index.Changed += IndexChanged;
        store.Changed += SettingsChanged;
        Reload();
    }

    public void Refresh()
    {
        bool previouslyOpened;
        lock (gate) { previouslyOpened = opened; opened = true; }
        index.Refresh(onOpen: previouslyOpened);
        Reload();
    }

    void IndexChanged(object? sender, EventArgs args) => Reload();
    void SettingsChanged(object? sender, EventArgs args) => Reload();
    internal void Reload()
    {
        lock (gate)
        {
            if (disposed) return;
            var settings = store.Current.AppLibrary;
            if (writing != null && ReferenceEquals(settings.Layout,writing)) baseline = writing;
            if (!ReferenceEquals(settings.Layout, baseline))
            {
                baseline = settings.Layout;
                layout = new(baseline);
                pending = null;
            }
            var snapshot = index.Current;
            List<AppLibraryApp> list = [];
            Dictionary<string, SearchName[]> lookup = [];
            bool dark = darkTheme();
            void Add(LauncherItem item, SearchName name, SearchName[] other, string? folder)
            {
                string key = name.SortKey();
                char letter = key.Length > 0 ? char.ToUpperInvariant(key[0]) : '#';
                list.Add(new(item, key, letter is >= 'A' and <= 'Z' ? letter : '#', folder));
                lookup[item.Id] = [name, .. other];
            }
            foreach (var app in snapshot.Apps)
            {
                var item = ApplicationSource.Item(app, LauncherGroups.Applications);
                var icon = dark ? app.DarkIcon : app.LightIcon;
                Add(icon == null ? item : item with { Icon = new("app", icon) }, app.Name, app.SecondaryNames, app.StartMenuFolder);
            }
            foreach (var (item,name) in commands(snapshot)) Add(item,name,[],null);
            apps = list.OrderBy(a => a.Letter == '#').ThenBy(a => a.SortKey, StringComparer.Ordinal)
                .ThenBy(a => a.Item.Id, StringComparer.Ordinal).ToArray();
            names = lookup;
            bool changed = index.Ready && layout.Reconcile(apps, settings.AutoFolders);
            Publish(index.Ready && (opened || baseline!=null) && (changed || baseline==null && pending==null));
        }
        Changed?.Invoke(this,EventArgs.Empty);
    }

    void Publish(bool save)
    {
        Volatile.Write(ref current, layout.Snapshot(apps, index.Ready));
        if (!save) return;
        pending = layout.Save();
        timer.Change(500, Timeout.Infinite);
    }

    // 比较布局引用，后台同步先到时不把旧布局写回。通知沿用宿主的界面线程分派。
    void Flush()
    {
        lock (writer)
        {
            AppLibraryLayout? next, expected;
            lock (gate)
            {
                next = pending;
                if (next == null) return;
                writing = next;
                expected = baseline;
            }
            try
            {
                if (!store.TrySaveLibraryLayout(expected, next)) { Reload(); return; }
                lock (gate)
                {
                    if (ReferenceEquals(store.Current.AppLibrary.Layout,next)) baseline = next;
                    if (ReferenceEquals(next,pending)) pending = null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine(ex);
                lock (gate) if (!disposed) timer.Change(500, Timeout.Infinite);
            }
            finally { lock (gate) writing = null; }
        }
    }

    public IReadOnlyList<AppLibraryApp> Search(string query)
    {
        string q = query.Trim();
        lock (gate)
        {
            var aliases = store.Current.Launcher.AppAliases.ToLookup(a => a.AppId);
            return apps.Where(a => !current.Hidden.Contains(a.Item.Id) && (q.Length == 0 ||
                names[a.Item.Id].Any(n => n.Match(q) != null) ||
                aliases[a.Item.Id].Any(e => e.Aliases.Any(s => s.StartsWith(q,StringComparison.OrdinalIgnoreCase))))).ToArray();
        }
    }

    bool Known(string id) => names.ContainsKey(id);
    bool VisibleFolder(string id) => current.Folders.Any(f => f.Id == id);
    void Edit(Func<bool> action)
    {
        lock(gate)
        {
            if(disposed || !current.Ready || !action()) return;
            Publish(true);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    public string CreateFolder(string name, IReadOnlyList<string> items, int index = -1)
    {
        string created = "";
        Edit(() => items.All(Known) && (created = layout.Create(name, items.Distinct().ToArray(), index)).Length > 0);
        return created;
    }
    public void RenameFolder(string id,string name) => Edit(() => VisibleFolder(id) && layout.Rename(id,name));
    public void Dissolve(string id) => Edit(() => VisibleFolder(id) && layout.Dissolve(id));
    public void MoveToFolder(string app,string folder,int index=-1) => Edit(() => Known(app) && VisibleFolder(folder) && layout.MoveTo(app,folder,index));
    public void MoveOut(string app,int index=-1) => Edit(() => Known(app) && layout.MoveOut(app,index));
    public void Move(string id,int index) => Edit(() => (Known(id) || VisibleFolder(id)) && layout.Move(id,index));
    public void SetHidden(string app,bool hidden) => Edit(() => Known(app) && layout.Hide(app,hidden));
    public void ResetLayout() => Edit(() => {
        layout = new(null);
        layout.Reconcile(apps, store.Current.AppLibrary.AutoFolders);
        return true;
    });

    public void Dispose()
    {
        lock(gate) disposed = true;
        index.Changed -= IndexChanged;
        store.Changed -= SettingsChanged;
        Flush();
        timer.Dispose();
    }
}
