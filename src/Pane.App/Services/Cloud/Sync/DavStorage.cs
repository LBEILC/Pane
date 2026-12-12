using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Pane.Services.Cloud;

internal sealed class DavStorage : ILibraryStorage
{
    readonly Uri root;
    readonly HttpClient client;
    readonly bool weak;
    readonly AuthenticationHeaderValue? authorization;
    static readonly XNamespace Dav = "DAV:";
    readonly Dictionary<string, (string Tag, byte[] Bytes)> cache = [];
    internal DavStorage(string? url, string? user, string? password, bool weak, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps ||
            address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0)
            throw new LibraryError("dav_https");
        root = new Uri(address.AbsoluteUri.TrimEnd('/') + "/");
        this.weak = weak;
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: handler == null);
        if (user != null) authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
    }
    async Task<HttpResponseMessage> Send(string method, string path, CancellationToken ct, byte[]? bytes = null,
        string? noneMatch = null, string? match = null, int? depth = null)
    {
        Uri uri = new(root, string.Join("/", path.Split('/').Select(Uri.EscapeDataString)));
        for (int hop = 0; hop < 5; hop++)
        {
            if (!root.IsBaseOf(uri)) throw new LibraryError("dav_redirect");
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            request.Headers.Authorization = authorization;
            if (bytes != null) request.Content = new ByteArrayContent(bytes);
            if (depth.HasValue)
            {
                request.Headers.Add("Depth", depth.Value.ToString());
                request.Content = new StringContent("<propfind xmlns='DAV:'><prop><resourcetype/><getetag/></prop></propfind>", Encoding.UTF8, "application/xml");
            }
            if (noneMatch != null) request.Headers.TryAddWithoutValidation("If-None-Match", noneMatch);
            if (match != null) request.Headers.TryAddWithoutValidation("If-Match", match);
            HttpResponseMessage reply;
            try { reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError) { throw new LibraryError("dav_certificate"); }
            int status = (int)reply.StatusCode;
            if (status is >= 300 and < 400 && status != 304)
            {
                using (reply)
                {
                    if (reply.Headers.Location == null) throw new LibraryError("dav_redirect");
                    uri = new Uri(uri, reply.Headers.Location);
                }
                continue;
            }
            return reply;
        }
        throw new LibraryError("dav_redirect");
    }
    static LibraryError Error(int status) => new(status switch
    {
        401 or 403 => "dav_auth", 404 or 409 => "dav_not_found", 405 or 501 => "dav_unsupported",
        423 => "dav_locked", 507 => "storage_full", _ => "network"
    });
    static int Status(string? line) => int.TryParse(line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), out var code)
        ? code : throw new LibraryError("dav_unsupported");
    static async Task<XDocument> MultiStatus(HttpResponseMessage response, CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = XmlReader.Create(stream,new XmlReaderSettings { Async=true, DtdProcessing=DtdProcessing.Prohibit,
            XmlResolver=null, MaxCharactersInDocument=16*1024*1024 });
        var doc = await XDocument.LoadAsync(reader,LoadOptions.None,ct);
        if (doc.Root?.Name != Dav + "multistatus") throw new LibraryError("dav_unsupported");
        return doc;
    }
    static bool Written(HttpResponseMessage response) => (int)response.StatusCode is 200 or 201 or 204;
    async Task<List<(Uri Uri, bool Directory)>> Properties(string path, int depth, CancellationToken ct)
    {
        using var response = await Send("PROPFIND", path.TrimEnd('/') + (path.Length == 0 ? "" : "/"), ct, depth: depth);
        if (response.StatusCode == HttpStatusCode.NotFound && path != "") return [];
        if ((int)response.StatusCode != 207) throw Error((int)response.StatusCode);
        var doc = await MultiStatus(response,ct);
        var result = new List<(Uri, bool)>();
        foreach (var row in doc.Root!.Elements(Dav + "response"))
        {
            string href = (string?)row.Element(Dav + "href") ?? throw new LibraryError("dav_unsupported");
            Uri uri = new(new Uri(root, path.TrimEnd('/') + (path.Length == 0 ? "" : "/")), href);
            if (!root.IsBaseOf(uri) && uri.AbsoluteUri.TrimEnd('/') != root.AbsoluteUri.TrimEnd('/')) throw new LibraryError("dav_redirect");
            if (row.Element(Dav + "status") is {} status && Status(status.Value) is var s && s / 100 != 2)
            {
                if (s == 404) continue;
                throw Error(s);
            }
            foreach (var prop in row.Elements(Dav + "propstat"))
            {
                int code = Status((string?)prop.Element(Dav + "status"));
                if (code == 404) continue;
                if (code / 100 != 2) throw Error(code);
                var type = prop.Element(Dav + "prop")?.Element(Dav + "resourcetype");
                if (type != null) result.Add((uri, type.Element(Dav + "collection") != null));
            }
        }
        return result;
    }
    internal async Task CheckRoot(CancellationToken ct)
    {
        if (!(await Properties("",0,ct)).Any(r => r.Directory && r.Uri.AbsolutePath.TrimEnd('/') == root.AbsolutePath.TrimEnd('/'))) throw new LibraryError("dav_not_found");
    }
    public async Task<string[]> List(string path, CancellationToken ct)
    {
        var rows = await Properties(path, 1, ct);
        string parent = new Uri(root, path).AbsolutePath.TrimEnd('/') + "/";
        return rows.Where(r => r.Uri.AbsolutePath.StartsWith(parent, StringComparison.Ordinal))
            .Select(r => Uri.UnescapeDataString(r.Uri.AbsolutePath[parent.Length..].TrimEnd('/')))
            .Where(n => n.Length > 0 && !n.Contains('/') && !n.Contains('\\') && n is not ("." or "..")).Distinct().ToArray();
    }
    public async Task MakeDirectory(string path, CancellationToken ct)
    {
        using var reply = await Send("MKCOL", path, ct);
        if (reply.StatusCode == HttpStatusCode.Created) return;
        if (reply.StatusCode == HttpStatusCode.MethodNotAllowed &&
            (await Properties(path, 0, ct)).Any(r => r.Directory && r.Uri.AbsolutePath.TrimEnd('/') == new Uri(root,path).AbsolutePath)) return;
        throw Error((int)reply.StatusCode);
    }
    public async Task<byte[]?> Get(string path, CancellationToken ct)
    {
        cache.TryGetValue(path, out var saved);
        using var reply = await Send("GET", path, ct, noneMatch: weak ? null : saved.Tag);
        if (reply.StatusCode == HttpStatusCode.NotModified && saved.Bytes != null) return saved.Bytes;
        if (reply.StatusCode == HttpStatusCode.NotFound) { cache.Remove(path); return null; }
        if (reply.StatusCode != HttpStatusCode.OK) throw Error((int)reply.StatusCode);
        await reply.Content.LoadIntoBufferAsync(path.Contains("/commits/",StringComparison.Ordinal) ? Array.MaxLength : 32*1024*1024, ct);
        byte[] bytes = await reply.Content.ReadAsByteArrayAsync(ct);
        if (!weak && reply.Headers.ETag is { IsWeak: false } tag && bytes.Length <= 65536)
        {
            if (cache.Count >= 32) cache.Clear();
            cache[path] = (tag.ToString(), bytes);
        }
        return bytes;
    }
    public async Task Put(string path, byte[] bytes, CancellationToken ct)
    {
        if (weak && await Get(path, ct) is {} existing)
        {
            if (!existing.AsSpan().SequenceEqual(bytes)) throw new LibraryError("library_damaged");
            return;
        }
        using var reply = await Send("PUT", path, ct, bytes, noneMatch: "*");
        if (reply.StatusCode != HttpStatusCode.PreconditionFailed && !Written(reply)) throw Error((int)reply.StatusCode);
        if (weak || reply.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            cache.Remove(path);
            if (await Get(path, ct) is not {} read || !bytes.AsSpan().SequenceEqual(read)) throw new LibraryError("library_damaged");
        }
    }
    public async Task WriteDevice(string path, byte[] bytes, CancellationToken ct)
    {
        cache.Remove(path);
        using var current = await Send("GET", path, ct);
        if (current.StatusCode == HttpStatusCode.NotFound) { await Put(path, bytes, ct); return; }
        if (current.StatusCode != HttpStatusCode.OK) throw Error((int)current.StatusCode);
        var tag = current.Headers.ETag is { IsWeak:false } strong ? strong.ToString() : null;
        if (!weak && tag == null) throw new LibraryError("weak_etag");
        // 每个设备只改自己的展示信息；弱服务在写后读回逐字节核对。
        using var update = await Send("PUT",path,ct,bytes,match:tag);
        if (update.StatusCode == HttpStatusCode.PreconditionFailed) { await Get(path,ct); return; }
        if (!Written(update)) throw Error((int)update.StatusCode);
        if (weak && (await Get(path,ct) is not {} read || !bytes.AsSpan().SequenceEqual(read))) throw new LibraryError("network");
    }
    public async Task Delete(string path, CancellationToken ct)
    {
        using var reply = await Send("DELETE", path, ct);
        if ((int)reply.StatusCode == 207)
        {
            var doc = await MultiStatus(reply,ct);
            foreach (var row in doc.Root!.Elements(Dav + "response"))
            {
                var statuses = row.Descendants(Dav + "status").Select(e => Status(e.Value)).ToArray();
                if (statuses.Length == 0) throw new LibraryError("dav_unsupported");
                foreach (int status in statuses) if (status / 100 != 2 && status != 404) throw Error(status);
            }
        }
        else if (!reply.IsSuccessStatusCode && reply.StatusCode != HttpStatusCode.NotFound) throw Error((int)reply.StatusCode);
        cache.Remove(path);
    }
    public async Task<bool> Probe(CancellationToken ct)
    {
        await CheckRoot(ct);
        await MakeDirectory("PaneSync", ct);
        string probe = "PaneSync/.probe-" + Guid.NewGuid().ToString("N");
        using var first = await Send("PUT", probe, ct, [1], noneMatch: "*");
        if (!Written(first)) throw Error((int)first.StatusCode);
        try
        {
            using var dup = await Send("PUT", probe, ct, [2], noneMatch: "*");
            using var stale = await Send("PUT", probe, ct, [3], match: "\"invalid-probe-tag\"");
            using var read = await Send("GET", probe, ct);
            foreach (var reply in new[]{ dup, stale, read })
                if (!reply.IsSuccessStatusCode && (int)reply.StatusCode is not (400 or 405 or 412 or 501)) throw Error((int)reply.StatusCode);
            return dup.StatusCode == HttpStatusCode.PreconditionFailed && stale.StatusCode == HttpStatusCode.PreconditionFailed &&
                read.Headers.ETag is { IsWeak: false } && (await read.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(new byte[]{1});
        }
        finally { await Delete(probe, CancellationToken.None); }
    }
    int idleSeconds = 60;
    public Task Wait(bool active, CancellationToken ct)
    {
        int seconds = active ? 60 : idleSeconds;
        idleSeconds = Math.Min(300, seconds * 2);
        return Task.Delay(TimeSpan.FromSeconds(seconds), ct);
    }
    public void Dispose() => client.Dispose();
}
