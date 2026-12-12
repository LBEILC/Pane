using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal static class AiCloudJson
{
    internal static string Required(JsonNode row, string field) => (string?)row[field] ?? throw new JsonException();
    static long Micro(JsonNode row, string field) => (long?)row[field] ?? 0;
    static double? Discount(JsonNode row, string field) => (double?)row[field] is > 0 and < 1 ? (double?)row[field] : null;
    static DateTimeOffset Time(JsonNode row, string field) => DateTimeOffset.FromUnixTimeSeconds((long?)row[field] ?? throw new JsonException());
    static IEnumerable<JsonNode> Items(JsonNode row, string field) => (row[field]?.AsArray() ?? []).Select(n => n ?? throw new JsonException());

    internal static AiWallet Wallet(JsonObject row) => new(
        Micro(row, "total_available_micro"), Micro(row, "purchased_micro"), Micro(row, "lifetime_bonus_micro"),
        Micro(row, "grant_available_micro"), Micro(row, "reserved_micro"), Items(row, "grants").Select(g => new AiGrant(
            (long)g["id"]!, (string?)g["source"] switch { "month_sub" => AiGrantSource.MonthSub, "year_sub" => AiGrantSource.YearSub, _ => AiGrantSource.Promo },
            Micro(g, "remaining_micro"), Micro(g, "total_micro"), (bool?)g["client_only"] ?? false, Time(g, "expires_at"))).ToArray(),
        (bool?)row["external_key_unlocked"] ?? false, Discount(row, "lifetime_discount_rate"));

    internal static IReadOnlyList<AiCloudModel> Models(JsonObject data) => Items(data, "models").Select(row =>
    {
        var capabilities = AiCapability.None;
        foreach (var modality in Items(row, "modalities"))
            capabilities |= (string?)modality switch { "text" => AiCapability.Text, "image" => AiCapability.Image, "file" => AiCapability.File, _ => AiCapability.None };
        if ((bool?)row["supports_thinking"] == true) capabilities |= AiCapability.Thinking;
        if ((bool?)row["supports_tools"] == true) capabilities |= AiCapability.Tools;
        string id = Required(row, "id");
        return new AiCloudModel(id, (string?)row["display_name"] ?? id, (string?)row["provider_family"] ?? "", capabilities,
            (string?)row["speed_tier"] switch { "fast" => AiSpeedTier.Fast, "deep" => AiSpeedTier.Deep, _ => AiSpeedTier.Balanced },
            (bool?)row["grant_eligible"] ?? false, Items(row, "recommended_for").Select(s => (string)s!).ToArray(),
            Micro(row, "input_micro_per_1m"), Micro(row, "output_micro_per_1m"));
    }).ToArray();

    internal static AiPointsPlans Plans(JsonObject data) => new(Items(data, "plans").Select(row => new AiPointsPlan(
        Required(row, "id"), Required(row, "base_price"), Required(row, "actual_price"),
        row["total_micro"] is {} total ? (long)total / AiPoints.MicroPerPoint : Micro(row, "points") + Micro(row, "bonus_points"),
        Micro(row, "bonus_points"), (int?)row["valid_days"] ?? 0)).ToArray(), Discount(data, "discount_rate"));

    internal static AiApiKey Key(JsonNode row) => new((long)row["id"]!, Required(row, "name"), Required(row, "key_mask"),
        Micro(row, "quota_micro"), Micro(row, "used_micro"), (bool?)row["disabled"] ?? false,
        row["last_used_at"] == null ? null : Time(row, "last_used_at"), Time(row, "created_at"));
    internal static IReadOnlyList<AiApiKey> Keys(JsonObject data) => Items(data, "keys").Select(Key).ToArray();
}
