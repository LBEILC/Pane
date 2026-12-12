using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using NSec.Cryptography;
using Pane.Services.Ai;

namespace Pane.Services.Cloud;

internal sealed class LanCredentials : IDisposable
{
    readonly SecretStore secrets;
    readonly AccountService account;
    readonly string owner, device, token;
    readonly ECDsa key;
    readonly object sessionLock;
    JsonObject state;
    long refreshed, lastAttempt, attemptedRevision;
    internal long Revision => (long?)Volatile.Read(ref state)["seq"] ?? 0;
    internal DateTimeOffset? Expires
    {
        get
        {
            try { return DateTimeOffset.FromUnixTimeSeconds((long)Volatile.Read(ref state)["own"]!["expires_at"]!); }
            catch (Exception e) when (e is NullReferenceException or ArgumentException or InvalidOperationException) { return null; }
        }
    }

    internal LanCredentials(AccountService account, SecretStore secrets, object sessionLock, string token, string owner, string device)
    {
        this.account = account; this.secrets = secrets; this.sessionLock = sessionLock;
        this.token = token; this.owner = owner; this.device = device;
        lock (sessionLock)
        {
            if (account.SyncToken != token) throw new OperationCanceledException();
            key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var saved = secrets.Read("lan-key.bin") is {} raw ? JsonNode.Parse(raw)!.AsObject() : null;
            if ((string?)saved?["owner"] == owner)
            {
                var bytes = CloudKeys.Decode((string)saved!["private"]!);
                try { key.ImportPkcs8PrivateKey(bytes, out _); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            else
            {
                byte[] bytes = key.ExportPkcs8PrivateKey();
                try { secrets.Write("lan-key.bin", new JsonObject { ["owner"] = owner, ["private"] = CloudKeys.Encode(bytes) }.ToJsonString()); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            var cache = secrets.Read("lan-cache.bin") is {} json ? JsonNode.Parse(json)!.AsObject() : null;
            state = (string?)cache?["owner"] == owner ? cache! : new JsonObject { ["owner"] = owner };
        }
    }

    internal async Task Refresh(long announced, CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (now - refreshed < 600 && announced <= Revision) return;
        if (now - lastAttempt < 30 && announced <= attemptedRevision) return;
        lastAttempt = now; attemptedRevision = announced;
        var next = state.DeepClone().AsObject();
        var keys = await account.SyncRequest("lan/keys", null, token, ct);
        // 请求整表，避免离线超过八天后沿用已失效的撤销项。
        var rev = await account.SyncRequest("lan/revocations?since=0", null, token, ct);
        next["keys"] = keys["keys"]!.DeepClone(); next["revoked"] = rev["revoked"]!.DeepClone();
        next["seq"] = (long)rev["seq"]!;
        Save(next, ct);
        if ((long?)next["own"]?["expires_at"] is not long exp || exp - now < 3 * 86400)
        {
            var renewed = next.DeepClone().AsObject();
            renewed["own"] = await account.SyncRequest("lan/credential", new() { ["spki"] = CloudKeys.Encode(key.ExportSubjectPublicKeyInfo()) }, token, ct);
            Save(renewed, ct);
        }
        refreshed = now;
    }

    void Save(JsonObject next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (sessionLock)
        {
            if (account.SyncToken != token) throw new OperationCanceledException();
            Volatile.Write(ref state, next);
            secrets.Write("lan-cache.bin", next.ToJsonString());
            // 当前账号独占缓存，登出与更新共用同一把锁。
        }
    }

    internal X509Certificate2 Certificate()
    {
        var now = DateTimeOffset.UtcNow;
        var request = new CertificateRequest("CN=Pane", key, HashAlgorithmName.SHA256);
        using var temporary = request.CreateSelfSigned(now.AddMinutes(-1), now.AddDays(1));
        var pfx = temporary.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal JsonObject Envelope()
    {
        var own = state["own"] ?? throw new AuthenticationException();
        return new() { ["credential"] = (string)own["credential"]!, ["kid"] = (string)own["kid"]!, ["sig"] = (string)own["sig"]! };
    }

    static (string Account, string Device) Verify(JsonNode envelope, JsonObject trust, ReadOnlySpan<byte> spki, long now)
    {
        var kid = (string)envelope["kid"]!;
        var signer = trust["keys"]!.AsArray().SingleOrDefault(k => (string?)k!["kid"] == kid && (string?)k["alg"] == "Ed25519" &&
            (long)k["not_before"]! <= now && (long)k["not_after"]! > now) ?? throw new AuthenticationException();
        byte[] payload = CloudKeys.Decode((string)envelope["credential"]!);
        var algorithm = SignatureAlgorithm.Ed25519;
        var pub = NSec.Cryptography.PublicKey.Import(algorithm, CloudKeys.Decode((string)signer["pub"]!), KeyBlobFormat.RawPublicKey);
        if (!algorithm.Verify(pub, payload, CloudKeys.Decode((string)envelope["sig"]!))) throw new AuthenticationException();
        var b = JsonNode.Parse(payload)!.AsObject();
        string dev = (string)b["dev"]!, acct = (string)b["acct"]!;
        ClipFileCrypto.DecodeId(acct); ClipFileCrypto.DecodeId((string)b["serial"]!);
        long issued = (long)b["iat"]!, exp = (long)b["exp"]!;
        if ((int)b["v"]! != 1 || (string?)b["kid"] != kid || issued > now || exp <= now || exp - issued > 7 * 86400 ||
            string.IsNullOrEmpty(dev) || (string?)b["spki"] != CloudKeys.Encode(SHA256.HashData(spki)) ||
            trust["revoked"]!.AsArray().Any(r => (string?)r!["dev"] == dev))
            throw new AuthenticationException();
        return (acct, dev);
    }

    internal bool Valid
    {
        get
        {
            try
            {
                var trust = Volatile.Read(ref state);
                return trust["own"] is {} own && Verify(own, trust, key.ExportSubjectPublicKeyInfo(), DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Device == device;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        }
    }

    internal string Authenticate(JsonObject envelope, X509Certificate2 certificate)
    {
        var trust = Volatile.Read(ref state);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var peerKey = certificate.GetECDsaPublicKey() ?? throw new AuthenticationException();
        if (peerKey.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value) throw new AuthenticationException();
        var peer = Verify(envelope, trust, peerKey.ExportSubjectPublicKeyInfo(), now);
        var self = Verify(trust["own"]!, trust, key.ExportSubjectPublicKeyInfo(), now);
        if (self.Device != device || self.Account != peer.Account || self.Device == peer.Device) throw new AuthenticationException();
        return peer.Device;
    }

    public void Dispose() => key.Dispose();
}
