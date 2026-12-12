// 剪贴板文件传输的演示服务（设计负责人，2026-12-07，187 阶段 A）。不联网、不读写真实文件，只改 ClipboardSample 里的条目状态。
// 真实服务由 app.Sync 实现 IClipboardFileTransfer；演示模式下 app.Sync 不实现时，剪贴板和设置页退回用 Shared（CloudSample 不转发，免得 Pane.Cloud.Tests 要多引用剪贴板契约）。
// 预览环境变量（只在 PANE_DEMO=1 时有效）：
//   PANE_DESIGN_LAN = ready（默认，局域网有 1 台）/ none（局域网没有别的电脑）/ starting / blocked / nonetwork / nocredential
//   条目要配合 PANE_DESIGN_SYNC（非 off）才出现，见 ClipboardSample.cs。
// 演示规则：点「立即获取」后每项约 3 秒收完；error 是 lan_only / relay_expired / too_large / source_changed 的项不会开始。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class FileTransferSample : IClipboardFileTransfer
{
    const long MB = 1024 * 1024;
    static readonly string lan = Environment.GetEnvironmentVariable("PANE_DESIGN_LAN") ?? "ready";
    public static FileTransferSample Shared { get; } = new();

    long cacheUsed = 412 * MB;
    readonly Dictionary<(string, string), CancellationTokenSource> running = [];

    FileTransferSample() { }

    public ClipFileTransferStatus Status => new(lan switch
    {
        "starting" => ClipLanState.Starting, "blocked" => ClipLanState.Blocked, "nonetwork" => ClipLanState.NoNetwork,
        "nocredential" => ClipLanState.NoCredential, _ => ClipLanState.Ready,
    }, lan == "ready" ? 1 : 0, DateTimeOffset.Now.AddDays(6), cacheUsed, 2048 * MB);

    public event EventHandler? Changed;
    public event EventHandler<ClipFileProgress>? Progress;

    static bool Startable(ClipFileItem f) =>
        f.State is not (ClipFileState.Ready or ClipFileState.Queued or ClipFileState.Transferring or ClipFileState.Verifying) &&
        f.Error is not ("lan_only" or "relay_expired" or "too_large" or "source_changed");

    public (ClipFileRoute Route, string? Error) Probe(string clipId, string fileId) =>
        ClipboardSample.Current?.Find(clipId)?.FileItems?.FirstOrDefault(f => f.FileId == fileId) is { } item
            ? (item.Route, item.Error) : (ClipFileRoute.None, "not_supported");

    public async Task<CloudResult> FetchAsync(string clipId, IReadOnlyList<string>? fileIds, CancellationToken cancellationToken)
    {
        var history = ClipboardSample.Current;
        if (history?.Find(clipId)?.FileItems is not { } items) return new("not_supported");
        var todo = items.Where(f => (fileIds == null || fileIds.Contains(f.FileId)) && Startable(f)).ToList();
        foreach (var f in todo) history.UpdateFile(clipId, f.FileId, x => x with { State = ClipFileState.Queued, Error = null, VerifiedBytes = 0 });
        string? firstError = items.FirstOrDefault(f => !Startable(f) && f.State != ClipFileState.Ready && f.Error != null)?.Error;
        foreach (var f in todo)
        {
            var key = (clipId, f.FileId);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            running[key] = cts;
            try
            {
                var route = f.Route == ClipFileRoute.None ? ClipFileRoute.Lan : f.Route;
                history.UpdateFile(clipId, f.FileId, x => x with { State = ClipFileState.Transferring, Route = route });
                for (int step = 1; step <= 12; step++)
                {
                    await Task.Delay(250, cts.Token);
                    long done = f.Length * step / 12;
                    history.UpdateFile(clipId, f.FileId, x => x with { VerifiedBytes = done }, notify: false);
                    Progress?.Invoke(this, new(clipId, f.FileId, route, done, f.Length, f.Length / 3));
                }
                history.UpdateFile(clipId, f.FileId, x => x with { State = ClipFileState.Verifying });
                await Task.Delay(400, cts.Token);
                history.UpdateFile(clipId, f.FileId, x => x with
                {
                    State = ClipFileState.Ready, VerifiedBytes = x.Length,
                    LocalPath = $@"C:\Users\你\AppData\Local\Pane\Received\{x.Name}",
                });
                cacheUsed += f.Length;
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                foreach (var rest in todo) history.UpdateFile(clipId, rest.FileId, x => x.State == ClipFileState.Ready ? x : x with { State = ClipFileState.Canceled, VerifiedBytes = 0, Error = "canceled" });
                return new("canceled");
            }
            finally { running.Remove(key); }
        }
        return firstError is null ? CloudResult.Success : new(firstError);
    }

    public void Cancel(string clipId, string? fileId = null)
    {
        foreach (var (key, cts) in running.ToList())
            if (key.Item1 == clipId && (fileId == null || key.Item2 == fileId)) cts.Cancel();
        // 还在排队、没轮到的
        if (ClipboardSample.Current?.Find(clipId)?.FileItems is { } items)
            foreach (var f in items.Where(f => f.State == ClipFileState.Queued && (fileId == null || f.FileId == fileId)))
                ClipboardSample.Current.UpdateFile(clipId, f.FileId, x => x with { State = ClipFileState.Canceled, Error = "canceled" });
    }

    public Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        cacheUsed = 0;
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}
