namespace Pane.Settings;

public enum AppLibraryArrange { Alphabet, Custom }
public enum StartTarget { Launcher, AppLibrary }

public sealed record AppLibrarySettings(Hotkey? Hotkey = null, AppLibraryArrange Arrange = AppLibraryArrange.Alphabet, bool AutoFolders = true)
{
    public static Hotkey DefaultHotkey { get; } = new(KeyModifiers.Ctrl | KeyModifiers.Alt, 32);
    public AppLibraryLayout? Layout { get; init; }
}

public sealed record AppLibraryFolderSettings(string Id, string Name, string[] Items, bool Auto);
public sealed record AppLibraryLayout(AppLibraryFolderSettings[] Folders, string[] Order, string[] Hidden, string[] Dissolved)
{
    internal bool Valid()
    {
        if (Folders == null || Order == null || Hidden == null || Dissolved == null) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in Folders)
            if (folder == null || string.IsNullOrWhiteSpace(folder.Id) || !folder.Id.StartsWith("folder:",StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(folder.Name) || folder.Items == null || !ids.Add(folder.Id)) return false;
        var folderIds = ids.ToHashSet();
        foreach (var folder in Folders)
            foreach (var id in folder.Items)
                if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) return false;
        return Order.All(id => !string.IsNullOrWhiteSpace(id) && (folderIds.Remove(id) || ids.Add(id))) &&
            folderIds.Count == 0 && !Hidden.Any(string.IsNullOrWhiteSpace) && !Dissolved.Any(string.IsNullOrWhiteSpace);
    }
}

public static class PaneFeatureIds
{
    public const string Launcher = "launcher", AppLibrary = "app-library", Clipboard = "clipboard",
        Memo = "memo", Screenshot = "screenshot", DelayScreenshot = "delay-screenshot", Record = "record",
        Timer = "timer", Rename = "rename", Pause = "pause";
    public static IReadOnlyList<string> Default { get; } = Array.AsReadOnly(new[] { Launcher, AppLibrary, Clipboard, Memo,
        Screenshot, DelayScreenshot, Record, Timer, Rename, Pause });
    internal static string[]? Normalize(string[]? items) => items?.Where(Default.Contains).Distinct().ToArray();
}
