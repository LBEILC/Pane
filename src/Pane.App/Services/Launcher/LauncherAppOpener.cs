using Pane.Contracts;

namespace Pane.Services.Launcher;

internal sealed class LauncherAppOpener(ILauncherSearch search, Action hide, Action<string, Exception> reportFailure)
{
    public async Task OpenAsync(LauncherItem item, LauncherItemAction? action = null)
    {
        // 在本次输入回调内启动收起动画。后台只使用选中项，不再访问窗口或搜索框。
        hide();
        try
        {
            await Task.Run(() => action is {} requested
                ? ((ILauncherItemActions)search).RunAsync(item, requested, CancellationToken.None)
                : search.ExecuteAsync(item, CancellationToken.None));
        }
        catch (Exception e) { reportFailure(item.Title, e); }
    }
}
