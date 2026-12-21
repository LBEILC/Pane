using System.Globalization;
using System.Text.Json.Nodes;

namespace Pane.Services.Cloud;

// 检查点由后端解释；只有本地类别处理结束后才随日志一起提交。
internal interface ISyncBackend
{
    Task<JsonObject> ReadInitialAsync(string? checkpoint, CancellationToken ct);
    Task<JsonObject> ExchangeAsync(JsonArray changes, string? checkpoint, CancellationToken ct);
    Task<bool> WaitAsync(string? checkpoint, CancellationToken ct);
    Task<byte[]> ReadBlobAsync(string id, string kind, CancellationToken ct);
    Task WriteBlobAsync(string id, string kind, byte[] bytes, CancellationToken ct);
}

internal sealed class CloudSyncBackend(AccountService account, string token, Action<long, int>? fileChanges = null) : ISyncBackend
{
    static long Cursor(string? checkpoint) => checkpoint == null ? 0 : long.Parse(checkpoint, CultureInfo.InvariantCulture);
    async Task<JsonObject> Page(JsonObject request, CancellationToken ct)
    {
        var page = await account.SyncRequest("sync", request, token, ct);
        page["checkpoint"] = CursorText(page);
        return page;
    }
    static string CursorText(JsonObject page) => ((long)page["seq"]!).ToString(CultureInfo.InvariantCulture);
    public Task<JsonObject> ReadInitialAsync(string? checkpoint, CancellationToken ct) =>
        Page(new() { ["initial"] = true, ["cursor"] = Cursor(checkpoint), ["changes"] = new JsonArray() }, ct);
    public Task<JsonObject> ExchangeAsync(JsonArray changes, string? checkpoint, CancellationToken ct) =>
        // 声明能处理逐条的 blob_missing：引用的块已被服务端清理时只拒那一条，不整批回 400。
        Page(new() { ["cursor"] = Cursor(checkpoint), ["changes"] = changes, ["reject_missing_blobs"] = true }, ct);
    public async Task<bool> WaitAsync(string? checkpoint, CancellationToken ct)
    {
        long cursor = Cursor(checkpoint);
        var reply = await account.SyncRequest("sync/wait?cursor=" + cursor.ToString(CultureInfo.InvariantCulture), null, token, ct);
        fileChanges?.Invoke((long?)reply["lan_rev"] ?? 0, (int?)reply["relay_requests"] ?? 0);
        return (long)reply["seq"]! > cursor;
    }
    public Task<byte[]> ReadBlobAsync(string id, string kind, CancellationToken ct) => account.Blob(id, kind, null, token, ct);
    public Task WriteBlobAsync(string id, string kind, byte[] bytes, CancellationToken ct) => account.Blob(id, kind, bytes, token, ct);
}
