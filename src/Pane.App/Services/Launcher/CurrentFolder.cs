namespace Pane.Services.Launcher;

internal static class CurrentFolder
{
    /// <summary>当前目录在后台读（issue 126）。读得慢就当没有，不拖住搜索。</summary>
    internal static async Task<string?> Within(Task<string?> folder, int milliseconds, CancellationToken token)
    {
        try { return folder.IsCompletedSuccessfully ? folder.Result : await folder.WaitAsync(TimeSpan.FromMilliseconds(milliseconds), token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }
}
