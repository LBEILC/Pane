using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Services.Launcher;
using Pane.Views;

namespace Pane;

public sealed partial class App
{
    bool launcherUsesIndex, libraryUsesIndex;
    LauncherFileSearch? sharedFiles;
    NativeFileIndex? fileIndex;
    NativeFileIndex FileIndex => fileIndex ??= new(System.IO.Path.Combine(Store.DirectoryPath, "file-index"));
    AppLibraryService? library;
    public IAppLibrary? AppLibrary => library;

    void EnsureSearch()
    {
        sharedFiles ??= new(FileIndex, () => launcherSearch?.SearchMemory);
        if (demo || launcherSearch != null) return;
        launcherSearch = new(Store, new ProcessLauncherIndex(Store.DirectoryPath), sharedFiles,
            new WindowsLauncherExecutor(c => queue.TryEnqueue(() => Command(c))), openTargets: OpenTargets,
            screenshotEnabled: () => Screenshot != null);
        launcherSearch.ModuleActive = id => Modules.IsActive(id);
        launcherSearch.NoteProvider = () => Notes;
        launcherSearch.RecentFileProvider = () => Files;
        launcherSearch.PowerTimerProvider = () => PowerTimer;
        launcherSearch.HotkeyIndexChanged += AppIndexChanged;
    }

    void ReleaseSearch()
    {
        if (libraryUsesIndex || launcherUsesIndex) return;
        if (launcherSearch != null) launcherSearch.HotkeyIndexChanged -= AppIndexChanged;
        launcherSearch?.Dispose();
        launcherSearch = null;
        sharedFiles = null;
    }

    string? armedCommand;
    long armedUntil;
    async Task OpenLibraryItem(LauncherItem item)
    {
        if (launcherSearch is not {} search) return;
        if (item.Kind == LauncherItemKind.Command && search.FindCommand(item.Id) == null) return;
        if (Pane.Views.Launcher.LauncherPower.IsPower(item) &&
            (armedCommand != item.Id || Environment.TickCount64 > armedUntil))
        {
            armedCommand = item.Id;
            armedUntil = Environment.TickCount64 + 3000;
            shell?.NotifyOnce(string.Format(Strings.Launcher_ConfirmAction,(object?)item.Title));
            return;
        }
        armedCommand = null;
        if (panels.TryGetValue(ModuleIds.AppLibrary,out var panel)) panel.Hide();
        try
        {
            switch (item.Id)
            {
                case "screenshot": Screenshot?.Request(ScreenshotSource.Launcher); break;
                case "delay-screenshot": RequestDelay(ScreenshotSource.Launcher); break;
                case "record-screen": RequestRecord(ScreenshotSource.Launcher); break;
                case "power:panel": ShowTimer(); break;
                case "rename": ShowRename([],Native.GetForegroundWindow()); break;
                case "recent-files": ShowFiles("",null); break;
                default: await search.ExecuteAsync(item,cancellation.Token); break;
            }
        }
        catch (Exception e) { ReportFailure(item.Title,e); }
    }

    sealed class AppLibraryModule(App app) : Capability(app,ModuleIds.AppLibrary,ModuleCategory.Search,"app",ModuleIds.Launcher)
    {
        public override Task StartAsync(CancellationToken token)
        {
            App.libraryUsesIndex = true;
            App.EnsureSearch();
            if (App.launcherSearch != null) App.library = new(App.Store,App.launcherSearch.AppIndex,App.launcherSearch.LibraryCommands,() => App.Glass.Dark);
            // 演示模式没有应用索引：用假数据（DesignData/AppLibrarySample），打开、操作都不执行
            IAppLibrary? source = App.library;
            ILauncherItemActions? actions = App.launcherSearch;
            if (App.demo) { var sample = new Pane.DesignData.AppLibrarySample(); source = sample; actions = sample; }
            var view = new AppLibraryView(source,new AppLibraryHost(App.OpenLibraryItem,actions,App.SetAppHotkey));
            App.AddModulePanel(ModuleIds.AppLibrary,Strings.Module_AppLibrary_Name,view,view,PanelPlacement.Center);
            return Task.CompletedTask;
        }

        public override Task StopAsync(CancellationToken token)
        {
            App.RemoveModulePanel(ModuleIds.AppLibrary);
            App.library?.Dispose();
            App.library = null;
            App.libraryUsesIndex = false;
            App.ReleaseSearch();
            return Task.CompletedTask;
        }
    }
}
