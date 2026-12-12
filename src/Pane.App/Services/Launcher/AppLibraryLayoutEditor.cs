using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Launcher;

// 保存完整布局。展示快照才过滤本机缺失的 Id，文件夹编辑也不能删掉其他设备的成员。
internal sealed class AppLibraryLayoutEditor(AppLibraryLayout? saved)
{
    const string PaneFolder = AppLibraryIds.PaneFolder;
    readonly List<AppLibraryFolderSettings> folders = [.. saved?.Folders ?? []];
    readonly List<string> order = [.. saved?.Order ?? []];
    readonly HashSet<string> hidden = new(saved?.Hidden ?? [], StringComparer.Ordinal);
    readonly HashSet<string> dissolved = new(saved?.Dissolved ?? [], StringComparer.OrdinalIgnoreCase);

    HashSet<string> installedIds = [];

    // 视图传入的是本机快照下标。换机后缺少的应用仍占据持久布局的位置。
    int Slot(List<string> ids,int visibleIndex)
    {
        if (visibleIndex < 0) return ids.Count;
        for (int i=0; i<ids.Count; i++)
        {
            var id=ids[i];
            if (installedIds.Contains(id) || id==PaneFolder || Folder(id)?.Items.Any(installedIds.Contains)==true)
                if (visibleIndex-- == 0) return i;
        }
        return ids.Count;
    }

    internal AppLibraryLayout Save() => new([.. folders], [.. order], [.. hidden], [.. dissolved]);
    AppLibraryFolderSettings? Folder(string id) => folders.Find(f => f.Id == id);
    AppLibraryFolderSettings? Parent(string id) => folders.Find(f => f.Items.Contains(id));
    static string NewId() => "folder:" + Guid.NewGuid().ToString("N")[..8];

    internal bool Reconcile(IReadOnlyList<AppLibraryApp> apps, bool autoFolders)
    {
        installedIds = apps.Select(a=>a.Item.Id).ToHashSet();
        bool changed = false;
        var assigned = order.Concat(folders.SelectMany(f => f.Items)).ToHashSet();
        var pane = Folder(PaneFolder);
        var commands = apps.Where(a => a.Item.Kind == LauncherItemKind.Command && !assigned.Contains(a.Item.Id)).Select(a => a.Item.Id).ToArray();
        if (pane == null)
        {
            pane = new(PaneFolder, "Pane", commands, false);
            folders.Add(pane);
            order.Insert(0, PaneFolder);
            changed = true;
        }
        else if (commands.Length > 0)
        {
            folders[folders.IndexOf(pane)] = pane with { Items = [.. pane.Items, .. commands] };
            changed = true;
        }
        var installed = apps.Where(a => a.Item.Kind == LauncherItemKind.App).ToArray();
        if (autoFolders)
        {
            foreach (var group in installed.Where(a => a.StartMenuFolder != null).GroupBy(a => a.StartMenuFolder!, StringComparer.OrdinalIgnoreCase))
            {
                if (dissolved.Contains(group.Key)) continue;
                var folder = folders.Find(f => f.Name.Equals(group.Key, StringComparison.OrdinalIgnoreCase));
                if (folder != null && !folder.Auto) continue;
                // 单独安装的首个成员原先在顶层，安装第二个时才具备自动建夹条件。
                var members = group.Where(a => folder == null ? Parent(a.Item.Id) == null : !assigned.Contains(a.Item.Id)).Select(a => a.Item.Id).ToArray();
                if (folder == null && members.Length >= 2 && members.Any(id => !assigned.Contains(id)))
                {
                    var id = NewId();
                    int at = order.FindIndex(members.Contains);
                    order.RemoveAll(members.Contains);
                    order.Insert(at < 0 ? order.Count : at, id);
                    folders.Add(new(id, group.Key, members, true));
                }
                else if (folder != null && members.Length > 0)
                    folders[folders.IndexOf(folder)] = folder with { Items = [.. folder.Items, .. members] };
                else continue;
                assigned.UnionWith(members);
                changed = true;
            }
        }
        foreach (var app in installed)
            if (assigned.Add(app.Item.Id)) { order.Add(app.Item.Id); changed = true; }
        return changed;
    }

    internal AppLibrarySnapshot Snapshot(AppLibraryApp[] apps, bool ready)
    {
        var present = apps.Select(a => a.Item.Id).ToHashSet();
        var visibleFolders = folders.Select(f => new AppLibraryFolder(f.Id, f.Name, f.Items.Where(present.Contains).ToArray(), f.Auto))
            .Where(f => f.Items.Count > 0 || f.Id == PaneFolder).ToArray();
        var visible = present.Concat(visibleFolders.Select(f => f.Id)).ToHashSet();
        return new(apps, visibleFolders, order.Where(visible.Contains).ToArray(), hidden.Where(present.Contains).ToHashSet(), ready);
    }

    void Touch(AppLibraryFolderSettings f, string[] items)
    {
        if (f.Auto) dissolved.Add(f.Name);
        folders[folders.IndexOf(f)] = f with { Auto = false, Items = items };
    }

    internal bool Dissolve(string id)
    {
        if (id == PaneFolder || Folder(id) is not {} f) return false;
        int at = order.IndexOf(id);
        if (at < 0) return false;
        folders.Remove(f);
        order.RemoveAt(at);
        order.InsertRange(at, f.Items);
        if (f.Auto) dissolved.Add(f.Name);
        return true;
    }

    void Remove(string app)
    {
        if (Parent(app) is not {} parent) { order.Remove(app); return; }
        string[] rest = parent.Items.Where(id => id != app).ToArray();
        Touch(parent, rest);
        if (rest.Length <= 1) Dissolve(parent.Id);
    }

    internal string Create(string name, string[] items, int index)
    {
        if (items.Length < 2 || string.IsNullOrWhiteSpace(name)) return "";
        var anchor = Parent(items[0])?.Id ?? items[0];
        int at = order.IndexOf(anchor);
        foreach (var app in items) Remove(app);
        string id = NewId();
        folders.Add(new(id, name.Trim(), items, false));
        order.Insert(index < 0 ? Math.Clamp(at,0,order.Count) : Slot(order,index), id);
        return id;
    }

    internal bool Rename(string id, string name)
    {
        if (Folder(id) is not {} f || string.IsNullOrWhiteSpace(name) || f.Name == name.Trim()) return false;
        if (f.Auto) dissolved.Add(f.Name);
        folders[folders.IndexOf(f)] = f with { Name = name.Trim(), Auto = false };
        return true;
    }

    internal bool MoveTo(string app, string id, int index)
    {
        if (Folder(id) is not {} destination) return false;
        if (destination.Items.Contains(app)) return Move(app, index < 0 ? destination.Items.Length - 1 : index);
        Remove(app);
        var items = destination.Items.ToList();
        items.Insert(Slot(items,index), app);
        Touch(destination, [.. items]);
        return true;
    }

    internal bool MoveOut(string app, int index)
    {
        if (Parent(app) is not {} parent) return false;
        int at = order.IndexOf(parent.Id) + 1;
        Remove(app);
        order.Insert(index < 0 ? Math.Clamp(at,0,order.Count) : Slot(order,index), app);
        return true;
    }

    internal bool Move(string id, int index)
    {
        var parent = Parent(id);
        var items = parent?.Items.ToList() ?? order;
        int from = items.IndexOf(id);
        if (from < 0) return false;
        items.RemoveAt(from);
        int to = Slot(items, Math.Max(0,index));
        items.Insert(to, id);
        if (from == to) return false;
        if (parent != null) Touch(parent, [.. items]);
        return true;
    }
    internal bool Hide(string id, bool value) => value ? hidden.Add(id) : hidden.Remove(id);
}
