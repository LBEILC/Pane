using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Services;
namespace Pane;

// 当前目录（issue 126）：文件搜索把资源管理器或文件对话框正停在的文件夹里的结果排前面。
// 只在打开启动器、文件窗口那一刻读一次，不监听；没有路径的位置（此电脑、库）按没有算。
public sealed partial class App
{
    static readonly Task<string?> noFolder = Task.FromResult<string?>(null);
    Task<string?> launcherFolder = noFolder;

    [DllImport("Pane.Native.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    static extern int PaneExplorerFolder(nint window, [Out] char[] output, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, [Out] char[] name, int capacity);

    Task<string?> ExplorerFolder(nint window)
    {
        if (demo || window == 0) return noFolder;
        var name = new char[64];
        if (new string(name, 0, GetClassNameW(window, name, name.Length)) is not ("CabinetWClass" or "ExploreWClass")) return noFolder;
        return Sta.Run(() =>
        {
            var buffer = new char[32768];
            return PaneExplorerFolder(window, buffer, buffer.Length) == 0 ? null : new string(buffer, 0, Array.IndexOf(buffer, '\0'));
        });
    }

    Task<string?> DialogFolder(FileDialogInfo dialog) => demo ? noFolder : Task.Run(() => DialogSearchService.ReadFolder(dialog.Dialog));
}
