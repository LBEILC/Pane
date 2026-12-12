using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed partial class AccountService
{
    static DateTimeOffset Time(JsonNode node) => DateTimeOffset.FromUnixTimeSeconds((long)node);
    static DateTimeOffset? MaybeTime(JsonNode? node) => node == null ? null : Time(node);
    // 可选字段（如套餐的限时价）：没有或类型不对都当没有，不让整个响应解析失败
    static string? OptionalText(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
    static DateTimeOffset? OptionalTime(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var seconds) && seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
    static T EnumValue<T>(JsonNode node) where T : struct, Enum => Enum.Parse<T>((string)node!, true);
    static CloudSubscription Subscription(JsonNode s) => new(EnumValue<SubscriptionStatus>(s["status"]!),
        s["tier"] is {} tier ? EnumValue<SubscriptionTier>(tier) : null, MaybeTime(s["expires_at"]), (bool)s["lifetime"]!,
        s["quota"] is {} q ? new((long)q["limit_bytes"]!, (long)q["used_bytes"]!, Time(q["resets_at"]!)) : null,
        s["storage"] is {} store ? new((long)store["limit_bytes"]!, (long)store["used_bytes"]!) : null,
        (bool)s["trial_available"]!, MaybeTime(s["retain_until"]))
    {
        Traffic = s["traffic"] is {} traffic ? new((long)traffic["remaining_bytes"]!, (long)traffic["reserved_bytes"]!,
            MaybeTime(traffic["next_expiry"]), (long)traffic["next_expiry_bytes"]!,
            traffic["batches"]!.AsArray().Select(b => new CloudTrafficBatch((string)b!["id"]!, (long)b["bytes"]!,
                (long)b["remaining_bytes"]!, Time(b["granted_at"]!), MaybeTime(b["expires_at"]), (string)b["source"]!)).ToArray()) : null
    };
    static CloudProfile ReadProfile(JsonNode me, string? avatar) =>
        new((string)me["id"]!, (string)me["email"]!, (string)me["nickname"]!, avatar,
            me["badges"]?.AsArray().Select(b => new CloudBadge((string)b!["id"]!, (int?)b["number"], Time(b["granted_at"]!), (bool?)b["public"] ?? false, (bool?)b["hidden"] ?? false)).ToArray() ?? [],
            Time(me["created_at"]!), Subscription(me["subscription"]!), (int)me["devices"]!["count"]!, (int)me["devices"]!["limit"]!,
            MaybeTime(me["recovery"]?["created_at"]));
    string AvatarFile(JsonNode me) => Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((string)me["id"]!))) + ".jpg");
    string? CachedPath(JsonNode me) => me["avatar"] != null && File.Exists(AvatarFile(me)) ? AvatarFile(me) : null;
    async Task UpdateAvatar(JsonNode me, CancellationToken ct, bool login)
    {
        if (me["avatar"] == null) return;
        string path = AvatarFile(me), meta = path + ".etag";
        bool cached = File.Exists(path) && File.Exists(meta);
        if (cached && !login && DateTime.UtcNow - File.GetLastWriteTimeUtc(meta) < TimeSpan.FromDays(1)) return;
        using var req = Request(HttpMethod.Get, "me/avatar", true);
        if (cached) req.Headers.TryAddWithoutValidation("If-None-Match", await File.ReadAllTextAsync(meta, ct));
        using var response = await http.SendAsync(req, ct);
        if (cached && response.StatusCode == HttpStatusCode.NotModified) { File.SetLastWriteTimeUtc(meta, DateTime.UtcNow); return; }
        if (!response.IsSuccessStatusCode) throw await Error(response, ct);
        Directory.CreateDirectory(cache);
        await File.WriteAllBytesAsync(path + ".tmp", await response.Content.ReadAsByteArrayAsync(ct), ct);
        File.Delete(meta);
        File.Move(path + ".tmp", path, true);
        await File.WriteAllTextAsync(meta, response.Headers.ETag?.ToString() ?? (string)me["avatar"]!["etag"]!, ct);
        Profile = ReadProfile(me, path);
        Changed?.Invoke(this, EventArgs.Empty);
    }
    async Task Refresh(CancellationToken ct)
    {
        var me = await Send(HttpMethod.Get, "me", ct);
        var next = session.DeepClone().AsObject();
        next["me"] = me;
        next["email"] = (string)me["email"]!;
        Save(next);
        await UpdateAvatar(me, ct, false);
    }
    public Task<CloudResult> RefreshAsync(CancellationToken ct) => Action(ct, Refresh);
    public Task<CloudResult> SetFounderPublicAsync(bool isPublic, CancellationToken ct) => Action(ct, async t =>
    {
        var me = await Send(HttpMethod.Patch, "me", t, new() { ["founder_public"] = isPublic });
        var next = session.DeepClone().AsObject();
        next["me"] = me;
        Save(next);
    });
    public Task<CloudResult<CloudMemberGroup>> GetMemberGroupAsync(CancellationToken ct) => Run<CloudMemberGroup>(ct, async t =>
    {
        var group = await Send(HttpMethod.Get, "member/group", t);
        return new((string)group["number"]!, (string?)group["url"], (string)group["code"]!);
    });
    internal IReadOnlyList<CloudDevice> LoginDevices => session["devices"] is JsonArray devices ? ReadDevices(devices) : [];

    internal static IReadOnlyList<CloudDevice> ReadDevices(JsonNode devices) => devices.AsArray().Select(d =>
        new CloudDevice((string)d!["id"]!, (string)d["name"]!, (bool)d["current"]!, Time(d["first_seen_at"]!), Time(d["last_seen_at"]!))
        {
            Kind = d["kind"]?.ToString() switch { "ios" => DeviceKind.Ios, "web" => DeviceKind.Web, _ => DeviceKind.Windows }
        }).ToArray();
    static string DevicePath(string id) => "devices/" + Uri.EscapeDataString(id);
    public Task<CloudResult<IReadOnlyList<CloudDevice>>> GetDevicesAsync(CancellationToken ct) =>
        Run<IReadOnlyList<CloudDevice>>(ct, async t => ReadDevices((await Send(HttpMethod.Get, "devices", t))["devices"]!));
    public Task<CloudResult> RenameDeviceAsync(string deviceId, string name, CancellationToken ct) =>
        Action(ct, t => Send(HttpMethod.Patch, DevicePath(deviceId), t, new() { ["name"] = name }));
    public Task<CloudResult> RemoveDeviceAsync(string deviceId, CancellationToken ct) => Action(ct, async t =>
    {
        await Send(HttpMethod.Delete, DevicePath(deviceId), t);
        if (deviceId == DeviceId) Forget();
        else await Refresh(t);
    });
    public Task<CloudResult<CloudPlans>> GetPlansAsync(CancellationToken ct) => Run<CloudPlans>(ct, async t =>
    {
        var r = await Send(HttpMethod.Get, "plans", t);
        return new(r["plans"]!.AsArray().Select(p => new CloudPlan((string)p!["id"]!, EnumValue<SubscriptionTier>(p["tier"]!),
            (string)p["price"]!, (int)p["days"]!, (long)p["quota_bytes"]!) { ListPrice = OptionalText(p["list_price"]), SaleEndsAt = OptionalTime(p["sale_ends_at"]) }).ToArray(), (int)r["trial"]!["days"]!,
            (long)r["trial"]!["quota_bytes"]!, (int)r["founder"]!["total"]!, (int)r["founder"]!["remaining"]!);
    });
    public Task<CloudResult<CloudTrafficPlans>> GetTrafficPlansAsync(CancellationToken ct) => Run<CloudTrafficPlans>(ct, async t =>
    {
        var r = await Send(HttpMethod.Get, "traffic/plans", t, auth: false, bearer: SyncToken);
        return new(r["plans"]!.AsArray().Select(p => new CloudTrafficPlan((string)p!["id"]!, (string)p["price"]!,
            (long)p["bytes"]!, (int)p["days"]!)).ToArray(), (bool)r["purchasable"]!);
    });

    public Task<CloudResult<CloudTrafficLedger>> GetTrafficLedgerAsync(string? cursor, CancellationToken ct) => Run<CloudTrafficLedger>(ct, async t =>
    {
        var path = cursor == null ? "traffic/ledger" : "traffic/ledger?cursor=" + Uri.EscapeDataString(cursor);
        var r = await Send(HttpMethod.Get, path, t);
        var entries = new List<CloudTrafficEntry>();
        foreach (var e in r["entries"]!.AsArray())
            if (Enum.TryParse<CloudTrafficKind>((string?)e!["kind"], true, out var kind) && Enum.IsDefined(kind))
                entries.Add(new(Time(e["at"]!), kind, (long)e["monthly_bytes"]!, (long)e["pack_bytes"]!, (string?)e["device"]));
        return new(entries, (string?)r["next"]);
    });

    public Task<CloudResult<CloudOrder>> CreateOrderAsync(string planId, CancellationToken ct) => Run<CloudOrder>(ct, async t =>
    {
        var r = await Send(HttpMethod.Post, "orders", t, new() { ["plan_id"] = planId });
        return new((string)r["order_no"]!, planId, CloudOrderStatus.Pending, (string)r["amount"]!, DateTimeOffset.UtcNow,
            null, (string?)r["pay_url"], MaybeTime(r["expires_at"]));
    });
    public Task<CloudResult<CloudOrder>> GetOrderAsync(string orderNo, CancellationToken ct) => Run<CloudOrder>(ct, async t =>
    {
        var r = await Send(HttpMethod.Get, "orders/" + Uri.EscapeDataString(orderNo), t);
        var status = EnumValue<CloudOrderStatus>(r["status"]!);
        if (status == CloudOrderStatus.Paid && !paid.Contains(orderNo)) { await Refresh(t); paid.Add(orderNo); }
        return new((string)r["order_no"]!, (string)r["plan_id"]!, status, (string)r["amount"]!, Time(r["created_at"]!),
            MaybeTime(r["paid_at"]), null, null);
    });
    async Task Subscribe(string path, JsonObject body, CancellationToken ct)
    {
        var subscription = await Send(HttpMethod.Post, path, ct, body);
        var next = session.DeepClone().AsObject();
        next["me"]!["subscription"] = subscription;
        Save(next);
    }
    public Task<CloudResult> RedeemAsync(string code, CancellationToken ct) =>
        Action(ct, t => Subscribe("redeem", new() { ["code"] = code }, t));
    public Task<CloudResult> ClaimTrialAsync(CancellationToken ct) => Action(ct, t =>
    {
        if (State != AccountState.SignedIn) throw new Failure("unauthorized");
        var hashes = hardware();
        return Subscribe("trial", new() { ["hw"] = new JsonArray(hashes.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) }, t);
    });
}
