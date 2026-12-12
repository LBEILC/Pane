using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed partial class SyncService : IClipboardFileTransfer
{
    volatile ClipFileTransfer? fileTransfer;
    Timer? subscriptionExpiry;

    void ScheduleSubscriptionExpiry()
    {
        lock (gate)
        {
            if (disposed) return;
            var subscription = cloudAccount?.Profile?.Subscription;
            if (!FilesEnabled || subscription?.ExpiresAt is not {} expires || subscription.Lifetime)
            {
                subscriptionExpiry?.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }
            // 不依赖下一次云请求才能发现离线期间的订阅到期。远期定时器每天重算一次。
            subscriptionExpiry ??= new(_ => AccountChanged(this, EventArgs.Empty));
            var delay = Math.Clamp((expires - DateTimeOffset.UtcNow).TotalMilliseconds, 1, 86400000);
            subscriptionExpiry.Change(TimeSpan.FromMilliseconds(Math.Ceiling(delay)), Timeout.InfiniteTimeSpan);
        }
    }
    internal bool FilesEnabled => Options is { Enabled: true, Backend: SyncBackendKind.Cloud, Clipboard: true, ClipScope: ClipSyncScope.TextAndImages }
        && cloudAccount?.Profile?.Subscription is {} s && s.Status is SubscriptionStatus.Active or SubscriptionStatus.Trial &&
        (s.Lifetime || s.ExpiresAt > DateTimeOffset.UtcNow);

    ClipFileTransferStatus IClipboardFileTransfer.Status => fileTransfer?.Status ??
        new(ClipLanState.Off, 0, null, 0, store.Current.Clipboard.FileCacheMegabytes * 1048576L);
    public event EventHandler<ClipFileProgress>? Progress;
    public (ClipFileRoute Route, string? Error) Probe(string clipId, string fileId) =>
        fileTransfer?.Probe(clipId, fileId) ?? (ClipFileRoute.None, "files_disabled");
    public Task<CloudResult> FetchAsync(string clipId, IReadOnlyList<string>? fileIds, CancellationToken cancellationToken) =>
        fileTransfer?.Fetch(clipId, fileIds, false, cancellationToken) ?? Task.FromResult<CloudResult>(new("files_disabled"));
    public void Cancel(string clipId, string? fileId = null) => fileTransfer?.Cancel(clipId, fileId);
    public Task ClearCacheAsync(CancellationToken cancellationToken) => fileTransfer?.Clear(cancellationToken) ?? Task.CompletedTask;
}
