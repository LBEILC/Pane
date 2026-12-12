// 界面开发用的 Pane 云 AI 假服务（PANE-35）：钱包、模型目录、点数包、外部 API Key 都在内存里，不联网。
// 模型目录照设计说明「第一批上架模型目录」（公开的标准模型名和 Id，点数是当前算力消耗标准的参考值）。
// 设计预览 PANE_DESIGN_AI_CLOUD：
//   year（默认）：年卡会员，点卡 1,000 点 + 本月赠额 150 点，已解锁外部 API Key，有两把 Key；
//   grant：年卡会员只有本月赠额，没买过点数包（外部 API Key 未解锁）；
//   lifetime：永久会员，永久赠送 4,000 点，买点数包 9 折；
//   empty：点数全部用完。
// 充值走 CloudSample 的下单流程（plan_id 是这里的 ai_pack_*），扫码约 6 秒后视为已付款、点数到账。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class AiCloudSample : IAiCloud
{
    const long P = AiPoints.MicroPerPoint;
    static readonly string Mode = Environment.GetEnvironmentVariable("PANE_DESIGN_AI_CLOUD") ?? "year";
    /// <summary>CloudSample 下单、到账时找到这里（演示模式只有一个实例）。</summary>
    internal static AiCloudSample? Current { get; private set; }

    static readonly AiCapability Full = AiCapability.Text | AiCapability.Image | AiCapability.Thinking | AiCapability.Tools;
    static readonly IReadOnlyList<AiCloudModel> Catalog =
    [
        new("anthropic/claude-haiku-5-5", "Claude Haiku 5.5", "Anthropic", Full, AiSpeedTier.Fast, true, ["translate", "ocr", "search", "chat"], 49 * P, 245 * P),
        new("zhipu/glm-5.3-flash", "GLM 5.3 Flash", "Zhipu", Full, AiSpeedTier.Fast, true, ["translate", "ocr", "search"], 71 * P, 238 * P),
        new("deepseek/deepseek-flash", "DeepSeek Flash", "DeepSeek", Full, AiSpeedTier.Fast, true, ["translate", "search", "chat"], 165 * P, 661 * P),
        new("openai/gpt-6.2-sol", "GPT-6.2 Sol", "OpenAI", Full, AiSpeedTier.Balanced, false, ["chat"], 387 * P, 1935 * P),
        new("anthropic/claude-sonnet-5-5", "Claude Sonnet 5.5", "Anthropic", Full, AiSpeedTier.Balanced, false, ["chat"], 646 * P, 3230 * P),
        new("zhipu/glm-5.4", "GLM 5.4", "Zhipu", AiCapability.Text | AiCapability.Image | AiCapability.File | AiCapability.Tools, AiSpeedTier.Balanced, false, ["chat"], 665 * P, 2090 * P),
        new("anthropic/claude-opus-5-5", "Claude Opus 5.5", "Anthropic", Full, AiSpeedTier.Balanced, false, ["chat"], 1277 * P, 6384 * P),
        new("openai/gpt-6.2-astra", "GPT-6.2 Astra", "OpenAI", AiCapability.Text | AiCapability.Thinking | AiCapability.Tools, AiSpeedTier.Deep, false, ["chat"], 1548 * P, 7740 * P),
    ];

    static readonly (string Id, string Base, long Points, long Bonus)[] Packs = [("ai_pack_10", "10.00", 1000, 0), ("ai_pack_30", "30.00", 3150, 150), ("ai_pack_100", "100.00", 11000, 1000)];

    long purchased, bonus, grant;
    bool unlocked;
    readonly double? discount;
    readonly List<(AiApiKey Key, string Secret)> keys = [];
    long nextId = 3;

    public AiCloudSample()
    {
        Current = this;
        switch (Mode)
        {
            case "grant": grant = 150 * P; break;
            case "lifetime": bonus = 4000 * P; discount = 0.9; break;
            case "empty": unlocked = true; break;
            default: purchased = 1000 * P; grant = 150 * P; unlocked = true; break;
        }
        if (unlocked)
        {
            var now = DateTimeOffset.Now;
            keys.Add((new(1, "Cursor", "sk-pane-a1b2••••c3d4", 0, 2864 * P / 10, false, now.AddHours(-2), now.AddDays(-12)), "sk-pane-a1b2Hq7Vd0Lr5Xo9Tm3Wc8Yk2Pz6Ns4Ej1Gu0Bf7c3d4"));
            keys.Add((new(2, "沉浸式翻译", "sk-pane-9f0e••••77ab", 300 * P, 412 * P / 10, true, now.AddDays(-6), now.AddDays(-30)), "sk-pane-9f0eKd3Sx8Ra1Qm6Vy0Zt5Ln2Hc7Wb4Jg9Ip3Uo77ab"));
        }
    }

    public AiWallet? Wallet => new(purchased + bonus + grant, purchased, bonus, grant, 0,
        grant > 0 ? [new(12, Mode == "grant" || Mode == "year" ? AiGrantSource.YearSub : AiGrantSource.MonthSub, grant, 150 * P, true, MonthEnd())] : [],
        unlocked, discount);
    public IReadOnlyList<AiCloudModel>? Models => Catalog;
    public string GatewayBaseUrl => "https://ai.lubeiluchen.com/v1";
    public string UsageUrl => "https://pane.lubeiluchen.com/account/#ai";
    public event EventHandler? Changed;

    static DateTimeOffset MonthEnd()
    {
        var now = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8));
        return new DateTimeOffset(now.Year, now.Month, 1, 23, 59, 59, TimeSpan.FromHours(8)).AddMonths(1).AddDays(-1);
    }

    static Task Delay(CancellationToken ct) => Task.Delay(180, ct);

    public async Task<CloudResult> RefreshAsync(CancellationToken cancellationToken) { await Delay(cancellationToken); return CloudResult.Success; }

    public async Task<CloudResult<AiPointsPlans>> GetPlansAsync(CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        return new(new([.. Packs.Select(p => new AiPointsPlan(p.Id, p.Base, Price(p.Base), p.Points, p.Bonus, 730))], discount));
    }

    string Price(string basePrice) => discount is { } d ? (decimal.Parse(basePrice, System.Globalization.CultureInfo.InvariantCulture) * (decimal)d).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : basePrice;

    /// <summary>CloudSample 下单时问价：不是点数包返回 null。</summary>
    internal string? OrderPrice(string planId) => Packs.FirstOrDefault(p => p.Id == planId) is { Id: not null } p ? Price(p.Base) : null;

    /// <summary>CloudSample 查到「已付款」时调：点数到账、解锁外部 API Key。</summary>
    internal void Paid(string planId)
    {
        if (Packs.FirstOrDefault(p => p.Id == planId) is not { Id: not null } p) return;
        purchased += p.Points * P;
        unlocked = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<CloudResult<IReadOnlyList<AiApiKey>>> GetKeysAsync(CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        return new([.. keys.Select(k => k.Key)]);
    }

    public async Task<CloudResult<AiApiKeyCreated>> CreateKeyAsync(string name, long quotaMicro, CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        if (!unlocked) return new(null, "external_key_locked");
        if (keys.Count >= 20) return new(null, "key_limit");
        var body = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        var secret = "sk-pane-" + body;
        var key = new AiApiKey(nextId++, name, $"sk-pane-{body[..4]}••••{body[^4..]}", quotaMicro, 0, false, null, DateTimeOffset.Now);
        keys.Add((key, secret));
        return new(new(key, secret));
    }

    public async Task<CloudResult<string>> GetKeySecretAsync(long id, CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        return keys.FirstOrDefault(k => k.Key.Id == id) is { Key: not null } k ? new(k.Secret) : new(null, "not_found");
    }

    public async Task<CloudResult<AiApiKey>> UpdateKeyAsync(long id, AiApiKeyChange change, CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        int i = keys.FindIndex(k => k.Key.Id == id);
        if (i < 0) return new(null, "not_found");
        var k = keys[i].Key;
        k = k with { Name = change.Name ?? k.Name, QuotaMicro = change.QuotaMicro ?? k.QuotaMicro, Disabled = change.Disabled ?? k.Disabled };
        keys[i] = (k, keys[i].Secret);
        return new(k);
    }

    public async Task<CloudResult> DeleteKeyAsync(long id, CancellationToken cancellationToken)
    {
        await Delay(cancellationToken);
        return keys.RemoveAll(k => k.Key.Id == id) > 0 ? CloudResult.Success : new CloudResult("not_found");
    }
}
