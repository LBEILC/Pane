using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Services.Launcher;
using Pane.Views;

namespace Pane;

public sealed partial class App
{
    bool launcherUsesIndex, libraryUsesIndex;
    EverythingSearch? sharedFiles;
    // 打开过的文件（issue 126）：启动器、文件窗口、对话框搜索排序共用一份
    RecentFiles? recentFiles;
    FileHabits? fileHabits;
    AppLibraryService? library;
    public IAppLibrary? AppLibrary => library;

    void EnsureSearch()
    {
        sharedFiles ??= new(memory: () => launcherSearch?.SearchMemory, habits: () => fileHabits, near: () => launcherFolder);
        if (demo || launcherSearch != null) return;
        launcherSearch = new(Store, new ProcessLauncherIndex(Store.DirectoryPath), sharedFiles,
            new WindowsLauncherExecutor(c => queue.TryEnqueue(() => Command(c))), openTargets: OpenTargets,
            screenshotEnabled: () => Screenshot != null);
        recentFiles = new();
        fileHabits = new(() => launcherSearch?.SearchMemory, recentFiles, () => Store.Current.Launcher.LearnSelections);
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
        fileHabits = null;
        recentFiles = null;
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

    /// <summary>应用库底栏的快捷入口（issue 136）：先收起面板再执行。电源三项的「再点一次」在界面上做完了，这里直接执行。</summary>
    async Task OpenLibraryQuick(AppLibraryQuick quick)
    {
        if (panels.TryGetValue(ModuleIds.AppLibrary,out var panel)) panel.Hide();
        if (quick == AppLibraryQuick.Account) { OpenSettings("account"); return; }
        if (quick == AppLibraryQuick.Settings) { OpenSettings(null); return; }
        if (demo) return;
        try
        {
            if (quick == AppLibraryQuick.Explorer)
            {
                var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                System.Diagnostics.Process.Start(start)?.Dispose();
                return;
            }
            var id = quick switch { AppLibraryQuick.Shutdown => "shutdown", AppLibraryQuick.Restart => "restart", _ => "sleep" };
            await new WindowsLauncherExecutor(_ => { }).CommandAsync(id,cancellation.Token);
        }
        catch (Exception e) { ReportFailure(AppLibraryView.QuickName(quick),e); }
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
            var view = new AppLibraryView(source,new AppLibraryHost(App.OpenLibraryItem,actions,App.SetAppHotkey,App.OpenLibraryQuick));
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
