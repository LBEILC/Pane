// Pane 云 AI（PANE-35，2026-12-02 设计定义）：界面（设置「AI」分区的 Pane 云 AI、点数、充值、外部 API Key）和
// Pane 云 AI 服务之间的接口。工程照着实现（任务 183）。
// 规则：设计说明「Pane 云 AI 与算力点数」；服务端接口：设计说明「Pane 云 AI 与算力点数接口」（/api/v1/ai/*、兼容推理网关）。
// 这个服务只在「Pane 云」能力（ModuleIds.Cloud）启用、并且已登录时联网；停用「Pane 云」时不创建、不发任何请求。
// 外部 API Key（sk-pane-…）由服务端独立鉴权，本机停用「Pane 云」不影响它们在别的工具或「自定义接口」里使用。
// 界面原型：prototype/settings.html#ai。
namespace Pane.Contracts;

// ================= 点数 =================

/// <summary>
/// 点数换算（和服务端账本一致）：服务端一律用整数「微点」（1 点 = 10,000 微点，1 元 = 100 点）。
/// 界面只显示「点」，最多两位小数，去掉多余的 0；不显示金额换算。
/// </summary>
public static class AiPoints
{
    public const long MicroPerPoint = 10_000;

    /// <summary>微点换成点（显示用）。</summary>
    public static decimal ToPoints(long micro) => micro / (decimal)MicroPerPoint;

    /// <summary>「4,150」「0.38」「12.5」：千分位、最多两位小数（向下取，不让人觉得比实际多）。</summary>
    public static string Format(long micro)
    {
        var points = Math.Floor(ToPoints(micro) * 100) / 100;
        return points.ToString(points == Math.Floor(points) ? "#,0" : "#,0.##", System.Globalization.CultureInfo.InvariantCulture);
    }
}

// ================= 模型目录 =================

/// <summary>模型能力（服务从 modalities / supports_thinking / supports_tools 合成）。界面按位显示「识图」「文件」「思考」「工具」标签；Text 不单独显示。</summary>
[Flags]
public enum AiCapability { None = 0, Text = 1, Image = 2, File = 4, Thinking = 8, Tools = 16 }

/// <summary>
/// 速度定位（服务端 speed_tier）：Fast = 日常快响应（首字快，适合划词翻译、截图识别）；Balanced = 均衡主力；
/// Deep = 深度推理（首字慢，界面提示不适合划词翻译）。不认识的值当 Balanced。
/// </summary>
public enum AiSpeedTier { Fast, Balanced, Deep }

/// <summary>
/// Pane 云模型目录的一项（GET /api/v1/ai/models），按服务端给的顺序显示，第一项是推荐的默认模型。
/// 名称、Id 原样显示（公开的标准模型名和 Id）；点数是「当前算力消耗标准」，随服务端配置变化，界面不写死。
/// </summary>
/// <param name="Id">模型 Id，如 "anthropic/claude-haiku-5-5"；设置里存的、外部工具里填的都是它。</param>
/// <param name="DisplayName">显示名，如「Claude Haiku 5.5」。</param>
/// <param name="ProviderFamily">模型厂商，如「Anthropic」（界面暂不单独显示，排序和分组备用）。</param>
/// <param name="GrantEligible">会员每月赠额能不能用这个模型；false 的只能消耗点卡和永久赠送的点数。</param>
/// <param name="RecommendedFor">推荐的场景："translate" / "ocr" / "search" / "chat"。翻译模型的候选优先列含 "translate" 的。</param>
/// <param name="InputMicroPer1M">每百万输入 token 的参考消耗（微点）。</param>
/// <param name="OutputMicroPer1M">每百万输出 token 的参考消耗（微点）。</param>
public sealed record AiCloudModel(
    string Id,
    string DisplayName,
    string ProviderFamily,
    AiCapability Capabilities,
    AiSpeedTier Speed,
    bool GrantEligible,
    IReadOnlyList<string> RecommendedFor,
    long InputMicroPer1M,
    long OutputMicroPer1M);

// ================= 钱包 =================

/// <summary>赠额批次的来源：月卡每月、年卡每月、活动补偿。</summary>
public enum AiGrantSource { MonthSub, YearSub, Promo }

/// <param name="ClientOnly">只能在 Pane 里用（外部 API Key 不消耗它）。月卡、年卡的每月赠额都是 true。</param>
/// <param name="ExpiresAt">到期时间（每月赠额是当月最后一天 23:59:59 北京时间）。</param>
public sealed record AiGrant(long Id, AiGrantSource Source, long RemainingMicro, long TotalMicro, bool ClientOnly, DateTimeOffset ExpiresAt);

/// <summary>
/// 点数余额（GET /api/v1/ai/wallet）。界面显示「可用 X 点」，下面拆成「点卡 · 永久赠送 · 本月会员赠额」。
/// </summary>
/// <param name="TotalAvailableMicro">现在能用的合计（已扣掉正在进行的请求预占的部分）。</param>
/// <param name="PurchasedMicro">点卡买来的（购买后 2 年内有效）。</param>
/// <param name="LifetimeBonusMicro">永久会员首赠、补偿等长期有效的赠送点数。</param>
/// <param name="GrantAvailableMicro">会员每月赠额的剩余合计（各批次 RemainingMicro 之和）。</param>
/// <param name="ExternalKeyUnlocked">能不能创建外部 API Key（买过任意点数包才解锁）。</param>
/// <param name="LifetimeDiscountRate">永久会员买点数包的折扣（0.9 = 9 折）；没有折扣为 null。</param>
public sealed record AiWallet(
    long TotalAvailableMicro,
    long PurchasedMicro,
    long LifetimeBonusMicro,
    long GrantAvailableMicro,
    long ReservedMicro,
    IReadOnlyList<AiGrant> Grants,
    bool ExternalKeyUnlocked,
    double? LifetimeDiscountRate);

// ================= 点数包 =================

/// <summary>
/// 点数包（GET /api/v1/ai/plans）。下单、查单沿用账号的 <see cref="IAccountService.CreateOrderAsync"/> / <see cref="IAccountService.GetOrderAsync"/>（传这里的 Id），
/// 到账后服务自己刷新钱包（触发 <see cref="IAiCloud.Changed"/>）。界面不显示服务端给的包名，按点数写「1,000 点」。
/// </summary>
/// <param name="BasePrice">原价（元，字符串原样显示，如 "10.00"）。</param>
/// <param name="ActualPrice">实付（永久会员 9 折后的价格；没折扣时和原价相同）。</param>
/// <param name="Points">到账点数合计（含赠送）。</param>
/// <param name="BonusPoints">其中赠送的点数（界面写「含赠送 150 点」）；没有为 0。</param>
/// <param name="ValidDays">有效天数（730 = 2 年）。</param>
public sealed record AiPointsPlan(string Id, string BasePrice, string ActualPrice, long Points, long BonusPoints, int ValidDays);

/// <param name="DiscountRate">当前账号享受的折扣（0.9）；没有为 null。</param>
public sealed record AiPointsPlans(IReadOnlyList<AiPointsPlan> Plans, double? DiscountRate);

// ================= 外部 API Key =================

/// <summary>
/// 一把外部 API Key（GET /api/v1/ai/keys 的一项）。列表只带掩码，完整密钥用 <see cref="IAiCloud.GetKeySecretAsync"/> 按需取。
/// </summary>
/// <param name="Mask">掩码，如 "sk-pane-a1b2••••c3d4"。</param>
/// <param name="QuotaMicro">这把 Key 最多能消耗的微点；0 = 不单独限制（跟随账号可用点数）。</param>
/// <param name="UsedMicro">已经消耗的微点。</param>
public sealed record AiApiKey(long Id, string Name, string Mask, long QuotaMicro, long UsedMicro, bool Disabled, DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt);

/// <summary>改一把 Key：null 的字段不改。</summary>
public sealed record AiApiKeyChange(string? Name = null, long? QuotaMicro = null, bool? Disabled = null);

/// <summary>新建 Key 的结果：列表项 + 完整密钥（界面新建后直接显示完整密钥，之后仍可随时再取）。</summary>
public sealed record AiApiKeyCreated(AiApiKey Key, string Secret);

// ================= 服务 =================

/// <summary>
/// Pane 云 AI 的账号侧操作（钱包、模型目录、点数包、外部 API Key）。推理请求本身走 <see cref="IAiService"/>：
/// <see cref="Pane.Settings.AiSettings.UseCloud"/> 为 true 时，IAiService 用 Pane 云账号的登录状态发到 Pane 云推理网关。
/// <para>结果和账号接口一样用 <see cref="CloudResult"/>：Error 是服务端错误代码原样，再加客户端的 "network"。界面按代码取文案。
/// 这里会用到的代码：insufficient_points、external_key_locked、key_limit（已有 20 把）、not_found（Key 已删除）、rate_limited、unauthorized（要重新登录）。</para>
/// <para>只在「Pane 云」能力启用时存在（<c>App.AiCloud</c> 为 null 表示停用或还没接上）。没登录时各方法返回 Error "unauthorized"，<see cref="Wallet"/> 为 null。</para>
/// </summary>
public interface IAiCloud
{
    /// <summary>最近一次取到的钱包；没登录或还没取到为 null。</summary>
    AiWallet? Wallet { get; }
    /// <summary>最近一次取到的模型目录；还没取到为 null。设置页打开「AI」分区、服务启动后各取一次，之后由 <see cref="RefreshAsync"/> 刷新。</summary>
    IReadOnlyList<AiCloudModel>? Models { get; }
    /// <summary>外部工具里填的服务地址（OpenAI / Anthropic 兼容），以钱包接口返回的 gateway_base_url 为准；界面原样显示、可复制。</summary>
    string GatewayBaseUrl { get; }
    /// <summary>网页账号中心的 AI 用量页（「消耗明细」用浏览器打开）。</summary>
    string UsageUrl { get; }
    /// <summary>钱包、模型目录变了（含充值到账、请求结算后余额变化）。可能在后台线程触发。</summary>
    event EventHandler? Changed;

    /// <summary>重取钱包和模型目录（打开「AI」分区、付款到账、点击刷新时）。</summary>
    Task<CloudResult> RefreshAsync(CancellationToken cancellationToken);

    Task<CloudResult<AiPointsPlans>> GetPlansAsync(CancellationToken cancellationToken);

    Task<CloudResult<IReadOnlyList<AiApiKey>>> GetKeysAsync(CancellationToken cancellationToken);
    /// <summary>新建（名称 1～40 字，界面先查）。没解锁 Error "external_key_locked"，已有 20 把 "key_limit"。</summary>
    Task<CloudResult<AiApiKeyCreated>> CreateKeyAsync(string name, long quotaMicro, CancellationToken cancellationToken);
    /// <summary>取完整密钥（GET /ai/keys/{id}/secret）：随时可重复取，界面点「显示」「复制」时调；服务不在本机长期缓存明文。</summary>
    Task<CloudResult<string>> GetKeySecretAsync(long id, CancellationToken cancellationToken);
    Task<CloudResult<AiApiKey>> UpdateKeyAsync(long id, AiApiKeyChange change, CancellationToken cancellationToken);
    /// <summary>永久删除，立即失效。界面先二次确认。</summary>
    Task<CloudResult> DeleteKeyAsync(long id, CancellationToken cancellationToken);
}
