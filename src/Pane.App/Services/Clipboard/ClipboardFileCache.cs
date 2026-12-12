using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Clipboard;

internal static class ClipboardFileCache
{
    internal static string Root(string data, LargeFilesLocation location) =>
        Path.Combine(location.IsDefault ? data : location.Path, "Received");

    internal static bool Owned(string root, ClipFileItem item) => item.LocalPath != null && ValidId(item.FileId) &&
        string.Equals(Path.Combine(root, item.FileId), Path.GetDirectoryName(item.LocalPath), StringComparison.OrdinalIgnoreCase);

    static bool ValidId(string id) => id.Length == 22 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static void Remove(string root, ClipFileItem item)
    {
        if (!Owned(root, item) || !Directory.Exists(Path.GetDirectoryName(item.LocalPath!))) return;
        using var guard = ClipFilePaths.Lock(Path.GetDirectoryName(item.LocalPath!)!);
        File.Delete(item.LocalPath!);
    }

    internal static StorageMoveFile[] Moves(StoredClip[] clips, string oldRoot, string newRoot)
    {
        if (string.Equals(oldRoot, newRoot, StringComparison.OrdinalIgnoreCase)) return [];
        return clips.Where(c => c.Replica?.Origin != null).SelectMany(c => c.Entry.FileItems ?? [])
            .Where(f => f.State == ClipFileState.Ready && Owned(oldRoot, f) && File.Exists(f.LocalPath))
            .Select(f => new StorageMoveFile(f.LocalPath!, Path.Combine(newRoot, f.FileId, Path.GetFileName(f.LocalPath!))))
            .DistinctBy(m => m.Source, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static ClipEntry Remap(ClipEntry e, Func<string?, string?> path)
    {
        var result = e with { ContentPath = path(e.ContentPath), Thumbnail = e.Thumbnail is {} t ? t with { Path = path(t.Path) } : null };
        if (e.FileItems is not {} items) return result;
        return result with { Files = e.Files?.Select(p => path(p)!).ToArray(),
            FileItems = items.Select(f => f with { LocalPath = path(f.LocalPath) }).ToArray() };
    }
}
