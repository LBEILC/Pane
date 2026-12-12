using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed partial class AccountService
{
    internal sealed class Relay(AccountService account, string token)
    {
        static void Check(ClipFileItem file)
        {
            if (file.Length is < 0 or > ClipFileLimits.RelayMaxBytes) throw new Failure("lan_only");
            ClipFileCrypto.DecodeId(file.FileId); ClipFileCrypto.DecodeId(file.Version);
        }

        Task<JsonObject> Json(HttpMethod method, string path, CancellationToken ct, JsonObject? body = null) =>
            account.Send(method, "relay/" + path, ct, body, false, token);

        static string Segment(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 200 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                throw new InvalidDataException();
            return id;
        }

        internal Task<JsonObject> Requests(CancellationToken ct) => Json(HttpMethod.Get, "requests", ct);
        internal Task Decline(string id, string ver, string reason, CancellationToken ct) => Json(HttpMethod.Post, "requests/decline", ct,
            new() { ["file_id"] = id, ["version"] = ver, ["reason"] = reason });
        internal Task Delete(string id, CancellationToken ct) => Json(HttpMethod.Delete, "objects/" + Segment(id), ct);

        internal async Task<string> Object(ClipFileItem file, string clip, string origin, CancellationToken ct)
        {
            Check(file);
            try
            {
                var r = await Json(HttpMethod.Get, $"objects?file_id={file.FileId}&version={file.Version}", ct);
                return (string?)r["state"] switch
                {
                    "ready" => Segment((string)r["object"]!),
                    "uploading" => throw new Failure("relay_pending"),
                    "declined" => throw new Failure((string?)r["reason"] switch
                    { "relay_disabled" => "relay_disabled", "too_large" => "too_large", "source_changed" => "source_changed", _ => "network" }),
                    _ => throw new Failure("network")
                };
            }
            catch (Failure e) when (e.Status == 404)
            {
                await Json(HttpMethod.Post, "requests", ct, new() { ["file_id"] = file.FileId, ["version"] = file.Version,
                    ["clip"] = clip, ["dev"] = origin });
                throw new Failure("relay_pending");
            }
            catch (Failure e) when (e.Status == 410) { throw new Failure("relay_expired"); }
        }

        internal async Task<string> Upload(ClipFileItem f, string clip, long stamp, byte[] key, CancellationToken ct,
            Action<int>? reserve = null, Action? sourceChanged = null)
        {
            Check(f);
            using var crypto = new ClipFileCrypto(key, f);
            JsonObject session;
            try
            {
                session = await Json(HttpMethod.Post, "uploads", ct, new() { ["file_id"] = f.FileId, ["version"] = f.Version,
                    ["clip"] = clip, ["length"] = f.Length, ["chunks"] = crypto.Count, ["cipher_length"] = f.Length + 17L * crypto.Count });
            }
            catch (Failure e) when (e.Code == "exists" && e.Detail?["object"] != null) { return Segment((string)e.Detail["object"]!); }
            string path = "uploads/" + Segment((string)session["upload"]!);
            var have = session["have"]!.AsArray().Select(n => (int)n!).ToHashSet();
            try
            {
                await ClipFileStore.Send(f, stamp, key, 0, async (index, packet, cancel) =>
                {
                    if (have.Contains(index)) return;
                    reserve?.Invoke(packet.Length);
                    using var req = account.Request(HttpMethod.Put, $"relay/{path}/chunks/{index}", false, token);
                    req.Headers.Add("X-Pane-Chunk-Sha256", CloudKeys.Encode(SHA256.HashData(packet.Span)));
                    req.Content = new ReadOnlyMemoryContent(packet);
                    req.Content.Headers.ContentType = new("application/octet-stream");
                    using var reply = await account.http.SendAsync(req, cancel);
                    if (!reply.IsSuccessStatusCode) throw await Error(reply, cancel);
                }, ct, sourceChanged);
                return Segment((string)(await Json(HttpMethod.Post, path + "/complete", ct))["object"]!);
            }
            catch
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await Json(HttpMethod.Delete, path, timeout.Token); } catch (Exception e) when (e is Failure or HttpRequestException or OperationCanceledException) { }
                throw;
            }
        }

        internal async Task<string> Fetch(ClipFileStore store, ClipFileItem file, string obj, byte[] key,
            Action<long> progress, Action verifying, CancellationToken ct)
        {
            Check(file);
            string objectPath = "objects/" + Segment(obj);
            string claim = Segment((string)(await Json(HttpMethod.Post, objectPath + "/claim", ct))["claim"]!);
            bool ok = false;
            try
            {
                string result = await store.Receive(file, key, async (i, buffer, cancel) =>
                {
                    using var request = account.Request(HttpMethod.Get, $"relay/{objectPath}/chunks/{i}", false, token);
                    request.Headers.Add("X-Pane-Claim", claim);
                    using var response = await account.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
                    if (!response.IsSuccessStatusCode) throw await Error(response, cancel);
                    if (response.Content.Headers.ContentLength is long size && size != buffer.Length) throw new InvalidDataException("verify_failed");
                    using var stream = await response.Content.ReadAsStreamAsync(cancel);
                    await stream.ReadExactlyAsync(buffer, cancel);
                    if (await stream.ReadAsync(new byte[1], cancel) != 0) throw new InvalidDataException("verify_failed");
                }, _ => Task.CompletedTask, progress, verifying, ct);
                ok = true;
                return result;
            }
            finally
            {
                using var finish = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
                try { await Json(HttpMethod.Post, "claims/" + claim + "/finish", finish.Token, new() { ["ok"] = ok }); }
                catch (Exception e) when (e is Failure or HttpRequestException or OperationCanceledException) { }
            }
        }
    }
}
