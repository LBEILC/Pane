using Pane.Contracts;

namespace Pane.Services.Clipboard;

internal sealed partial class ClipboardHistory
{
    Dictionary<string, ClipFileItem> cachedFiles = new(StringComparer.OrdinalIgnoreCase);

    void ReconcileCache(StoredClip[] saved, bool startup)
    {
        var root = ClipboardFileCache.Root(settings.DirectoryPath, StorageLocation.Resolve(settings));
        var current = entries.Concat(saved).Where(c => c.Replica?.Origin != null).SelectMany(c => c.Entry.FileItems ?? [])
            .Where(f => f.State == ClipFileState.Ready && ClipboardFileCache.Owned(root, f))
            .DistinctBy(f => f.LocalPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f.LocalPath!, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in cachedFiles)
            if (!current.ContainsKey(pair.Key)) ClipboardFileCache.Remove(root, pair.Value);
        cachedFiles = current;
        string partial = Path.Combine(root, "partial");
        if (!startup || !Directory.Exists(partial)) return;
        using var guard = ClipFilePaths.Lock(partial);
        foreach (string path in Directory.EnumerateFiles(partial, "*.part"))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length == 45 && name[22] == '-' && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                try { File.Delete(path); } catch (IOException) { }
        }
    }

    void RestoreFileStates()
    {
        string root = ClipboardFileCache.Root(settings.DirectoryPath, StorageLocation.Resolve(settings));
        for (int i = 0; i < entries.Count; i++)
        {
            var clip = entries[i];
            if (clip.Replica?.Origin == null || clip.Entry.FileItems is not {} items) continue;
            var files = items.Select(f => f.State switch
            {
                ClipFileState.Queued or ClipFileState.Transferring or ClipFileState.Verifying =>
                    f with { State = ClipFileState.Remote, Route = ClipFileRoute.None, VerifiedBytes = 0, Error = null, LocalPath = null },
                ClipFileState.Ready when !ClipboardFileCache.Owned(root, f) || !File.Exists(f.LocalPath) =>
                    f with { State = ClipFileState.Evicted, Route = ClipFileRoute.None, VerifiedBytes = 0, Error = null, LocalPath = null },
                _ => f
            }).ToArray();
            if (files.SequenceEqual(items)) continue;
            entries[i] = clip with { Entry = clip.Entry with { FileItems = files, Files = ReadyPaths(files) } };
            Schedule(false);
        }
    }

    internal static string[] ReadyPaths(IEnumerable<ClipFileItem> files) =>
        files.Where(f => f.State == ClipFileState.Ready && f.LocalPath != null).Select(f => f.LocalPath!).ToArray();

    internal bool AttachFiles(StoredClip original, ClipFileItem[] files, long[] times, string fingerprint)
    {
        lock (sync)
        {
            int i = entries.FindIndex(c => c.Entry.Id == original.Entry.Id);
            if (i < 0 || original.Replica?.Owner != ActiveOwner || stopping) return false;
            var current = entries[i];
            if (current.Replica?.Owner != original.Replica?.Owner || current.Replica?.Edit != original.Replica?.Edit ||
                current.Entry.Files?.SequenceEqual(original.Entry.Files!) != true) return false;
            entries[i] = current with { Entry = current.Entry with { FileItems = files }, FileWriteTimes = times, SyncHash = fingerprint };
            Schedule(false);
        }
        NotifyChanged();
        return true;
    }

    internal void InvalidateFile(string owner, string id, string version)
    {
        lock (sync)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var c = entries[i];
                if (c.Replica?.Owner != owner || c.FileWriteTimes == null || c.Entry.FileItems == null) continue;
                int ix = Array.FindIndex(c.Entry.FileItems.ToArray(), f => f.FileId == id && f.Version == version);
                if (ix < 0 || ix >= c.FileWriteTimes.Length) continue;
                var times = c.FileWriteTimes.ToArray();
                times[ix] = -1;
                entries[i] = c with { FileWriteTimes = times };
                Schedule(); return;
            }
        }
    }

    internal bool UpdateFile(string clipId, ClipFileItem item)
    {
        lock (sync)
        {
            int i = entries.FindIndex(c => c.Entry.Id == clipId && c.Replica?.Origin != null);
            if (i < 0 || entries[i].Entry.FileItems is not {} current || stopping) return false;
            int index = Array.FindIndex(current.ToArray(), x => x.FileId == item.FileId && x.Version == item.Version);
            if (index < 0) return false;
            var files = current.ToArray(); files[index] = item;
            var clip = entries[i];
            entries[i] = clip with { Entry = clip.Entry with { FileItems = files, Files = ReadyPaths(files) } };
            Schedule(false);
        }
        NotifyChanged();
        return true;
    }
}
