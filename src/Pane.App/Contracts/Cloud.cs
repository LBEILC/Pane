// Pane 云（2026-11-24 设计定义）：界面（设置「账号」分区、「数据」→「同步」组、启动器胶囊头像、剪贴板来源设备）和
// 账号服务、同步服务之间的接口。工程照着实现。
// 规则：docs/cloud.md；服务端接口：docs/cloud-api.md（账号、订阅、设备）、docs/cloud-sync-api.md（同步）。
// 这些服务只在「Pane 云」能力（ModuleIds.Cloud）启用时创建；停用时不发任何请求（docs/cloud.md「总体」）。
// 界面原型：prototype/settings.html#account。
namespace Pane.Contracts;

// ================= 账号 =================

/// <summary>
/// SignedOut：没登录（本机没有凭据）。
/// SignedIn：已登录，Profile 有值。
/// NeedsSignIn：本机有过登录，但会话失效了（在别处改了密码或邮箱、这台设备被移除、忘记密码重设过）。
///   界面提示「登录已失效，请重新登录」，邮箱预填。本机的数据密钥还在时，重新登录后同步接着进行。
/// </summary>
public enum AccountState { SignedOut, SignedIn, NeedsSignIn }

public enum SubscriptionStatus { None, Trial, Active, Expired }
public enum SubscriptionTier { Trial, Month, Year, Lifetime }

/// <summary>每月流量（同步下载和从 Pane 云下载更新共用）。ResetsAt：下个月1日北京时间零点。</summary>
public sealed record CloudQuota(long LimitBytes, long UsedBytes, DateTimeOffset ResetsAt);

/// <summary>云端原图存储（各档 1 GB）。</summary>
public sealed record CloudStorage(long LimitBytes, long UsedBytes);

/// <param name="Tier">现在落在的那一段的档位；None、Expired 时为 null。</param>
/// <param name="ExpiresAt">所有时段的最后结束时间；永久为 null。</param>
/// <param name="Quota">没有有效订阅时为 null。</param>
/// <param name="TrialAvailable">账号还能不能领试用（电脑和 IP 领的时候才查）。</param>
/// <param name="RetainUntil">已到期时云端数据保留到哪天（到期后 90 天）。</param>
public sealed record CloudSubscription(
    SubscriptionStatus Status,
    SubscriptionTier? Tier,
    DateTimeOffset? ExpiresAt,
    bool Lifetime,
    CloudQuota? Quota,
    CloudStorage? Storage,
    bool TrialAvailable,
    DateTimeOffset? RetainUntil)
{
    /// <summary>通用高速中转流量包余额（187）。没买过、或服务端还不支持时为 null（界面只在有值时显示那一行）。</summary>
    public CloudTrafficBalance? Traffic { get; init; }
}

/// <summary>铭牌。目前只有 Id = "founder"（创始会员），Number 1～100。</summary>
public sealed record CloudBadge(string Id, int? Number, DateTimeOffset GrantedAt, bool Public = false, bool Hidden = false);

/// <summary>会员 QQ 群（docs/cloud-api.md「GET /member/group」）。Url 可能为 null。Code 是本人的入群码「XXXX-XXXX」。</summary>
public sealed record CloudMemberGroup(string Number, string? Url, string Code);

/// <param name="AvatarPath">本机缓存的头像文件（256 × 256 JPEG）；没上传头像时为 null，界面画「昵称首字 + 主题色底」。</param>
/// <param name="RecoveryCreatedAt">设了恢复码时的生成时间；没设为 null。</param>
public sealed record CloudProfile(
    string Id,
    string Email,
    string Nickname,
    string? AvatarPath,
    IReadOnlyList<CloudBadge> Badges,
    DateTimeOffset CreatedAt,
    CloudSubscription Subscription,
    int DeviceCount,
    int DeviceLimit,
    DateTimeOffset? RecoveryCreatedAt);

/// <summary>设备类型，服务端按登录时的客户端标识定。不认识的值当 Windows。</summary>
public enum DeviceKind { Windows, Ios, Web }

/// <param name="Current">就是这台电脑。</param>
public sealed record CloudDevice(string Id, string Name, bool Current, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt)
{
    public DeviceKind Kind { get; init; } = DeviceKind.Windows;
}

public sealed record CloudPlan(string Id, SubscriptionTier Tier, string Price, int Days, long QuotaBytes)
{
    /// <summary>限时价的原价（GET /plans 的 list_price，如 "69.90"）；不打折时为 null。2026-12-11，见 docs/cloud-api.md「限时价」。</summary>
    public string? ListPrice { get; init; }
    /// <summary>限时结束时间（sale_ends_at）；不打折时为 null。</summary>
    public DateTimeOffset? SaleEndsAt { get; init; }
    /// <summary>此刻是否在限时价里：两项都有且还没到点；缺一项或已到点就当没打折。</summary>
    public bool OnSale(DateTimeOffset now) => ListPrice != null && SaleEndsAt is { } end && end > now;
}

/// <param name="FounderRemaining">创始会员还剩几个名额。</param>
public sealed record CloudPlans(IReadOnlyList<CloudPlan> Plans, int TrialDays, long TrialQuotaBytes, int FounderTotal, int FounderRemaining);

public enum CloudOrderStatus { Pending, Paid, Underpaid, Expired, Refunded }

/// <param name="PayUrl">爱发电付款页（界面画成二维码，手机扫码付）；只有刚下单时有。</param>
public sealed record CloudOrder(string OrderNo, string PlanId, CloudOrderStatus Status, string Amount, DateTimeOffset CreatedAt, DateTimeOffset? PaidAt, string? PayUrl, DateTimeOffset? ExpiresAt);

// ================= 通用高速中转流量包（2026-12-07，187；接口 docs/cloud-api.md「流量包」） =================

/// <summary>
/// 一档流量包（GET /traffic/plans 的一项）。下单、查单沿用 <see cref="IAccountService.CreateOrderAsync"/> / <see cref="IAccountService.GetOrderAsync"/>（传这里的 Id），
/// 到账后服务自己 RefreshAsync（<see cref="CloudSubscription.Traffic"/> 跟着变）。界面按 Bytes 写「10 GB」，不显示服务端给的名字。
/// </summary>
/// <param name="Id">如 "traffic_10g"。</param>
/// <param name="Price">实付价格（元，字符串原样显示，如 "39.90"）。</param>
/// <param name="Bytes">到账字节数（10 GB = 10 × 2^30）。</param>
/// <param name="ValidDays">有效天数（366 = 1 年）；0 = 不过期（服务存续期间）。</param>
public sealed record CloudTrafficPlan(string Id, string Price, long Bytes, int ValidDays);

/// <param name="Purchasable">当前账号能不能买：要有有效订阅或试用（服务端同样再查一遍）。</param>
public sealed record CloudTrafficPlans(IReadOnlyList<CloudTrafficPlan> Plans, bool Purchasable);

/// <summary>一笔到账的流量包（批次）。扣的时候先扣每月额度，再按 ExpiresAt 从早到晚扣（不过期的排最后，同一天按到账时间）。</summary>
/// <param name="ExpiresAt">到期时间；不过期为 null。</param>
/// <param name="Source">"order"（付款）/ "redeem"（兑换码）/ "grant"（补偿、赠送）。</param>
public sealed record CloudTrafficBatch(string Id, long Bytes, long RemainingBytes, DateTimeOffset GrantedAt, DateTimeOffset? ExpiresAt, string Source);

/// <summary>
/// 流量包余额（GET /me 的 subscription.traffic）。每月额度还在 <see cref="CloudSubscription.Quota"/>。
/// 只有「跨网剪贴板文件 / 原图中转」和「从 Pane 云下载更新」在每月额度用完后才扣流量包；文字记录、缩略图同步永远不扣。
/// </summary>
/// <param name="RemainingBytes">所有未过期批次的剩余合计（不含预占）。</param>
/// <param name="ReservedBytes">正在下载的中转 / 更新预占的字节（结算后多退少补）。</param>
/// <param name="NextExpiry">最早一笔有剩余的批次的到期时间；都不过期或没有为 null。</param>
/// <param name="NextExpiryBytes">那一笔的剩余字节。</param>
public sealed record CloudTrafficBalance(long RemainingBytes, long ReservedBytes, DateTimeOffset? NextExpiry, long NextExpiryBytes, IReadOnlyList<CloudTrafficBatch> Batches);

/// <summary>流量明细里一笔记账的用途。</summary>
public enum CloudTrafficKind { Relay, Original, Update, Purchase, Expire, Refund, Grant }

/// <summary>
/// 一条流量明细（GET /traffic/ledger）。下载类（Relay / Original / Update）按结算后的实际字节记；
/// MonthlyBytes 是这笔从每月额度扣的部分，PackBytes 是从流量包扣的部分（Purchase / Grant 为正数，Expire / Refund 为负数）。
/// </summary>
public sealed record CloudTrafficEntry(DateTimeOffset At, CloudTrafficKind Kind, long MonthlyBytes, long PackBytes, string? DeviceName);

/// <param name="Next">下一页的游标；没有更多为 null。</param>
public sealed record CloudTrafficLedger(IReadOnlyList<CloudTrafficEntry> Entries, string? Next);

/// <summary>
/// 账号接口的结果。Error 是服务端的错误代码原样（docs/cloud-api.md、cloud-sync-api.md 的表），再加客户端自己的：
/// "network"（连不上）、"bad_recovery"（恢复码格式不对或解不开）。界面按代码取文案（Strings.resx），服务端不给文案。
/// </summary>
public record CloudResult(string? Error = null, int? RetryAfter = null, int? AttemptsLeft = null)
{
    public bool Ok => Error is null;
    public static readonly CloudResult Success = new();
}
public sealed record CloudResult<T>(T? Value, string? Error = null, int? RetryAfter = null, int? AttemptsLeft = null) : CloudResult(Error, RetryAfter, AttemptsLeft);

public enum CodePurpose { Register, Reset }

/// <summary>注册时同意的协议、隐私政策版本（就是它们的生效日期），出境同意必须单独勾选。</summary>
public sealed record CloudConsents(string Terms, string Privacy, bool CrossBorder);

/// <summary>
/// 登录或注册时设备已满（5 台）：列出已有设备，用户选一台移除后用 RemoveDeviceAndSignInAsync 接着登录。
/// 服务端给的临时凭据（pending_token）服务自己保存，界面不碰。
/// </summary>
public sealed record DeviceLimitHit(IReadOnlyList<CloudDevice> Devices);

/// <summary>
/// 忘记密码时怎么保住云端数据（docs/cloud.md「账号」→ 忘记密码）：
/// LocalKey：用本机存着的数据密钥（这台 Pane 登录过、没退出），云端数据保留；
/// RecoveryCode：用恢复码解开数据密钥，云端数据保留；
/// Fresh：都没有，生成新的数据密钥，云端同步数据清空（界面先二次确认）。
/// </summary>
public enum ResetMode { LocalKey, RecoveryCode, Fresh }

public interface IAccountService
{
    AccountState State { get; }
    /// <summary>已登录时最近一次取到的账号信息；没登录为 null。</summary>
    CloudProfile? Profile { get; }
    /// <summary>NeedsSignIn 时预填的邮箱。</summary>
    string? LastEmail { get; }
    /// <summary>本机存着数据密钥：忘记密码时可以用 ResetMode.LocalKey。退出登录会清掉。</summary>
    bool HasLocalKey { get; }
    /// <summary>网页账号中心（换头像、改邮箱、购买记录）。界面用浏览器打开。</summary>
    string AccountCenterUrl { get; }
    /// <summary>上面任何一项变了。可能在后台线程触发，界面自己切回界面线程。</summary>
    event EventHandler? Changed;

    Task<CloudResult> SendCodeAsync(string email, CodePurpose purpose, CancellationToken cancellationToken);
    /// <summary>注册并登录。密码规则（8～64 个字符、不能和邮箱相同）界面先查。</summary>
    Task<CloudResult<DeviceLimitHit>> RegisterAsync(string email, string code, string password, string? nickname, CloudConsents consents, CancellationToken cancellationToken);
    /// <summary>成功时 Value 为 null；设备已满时 Error 为 "device_limit"、Value 是设备列表。</summary>
    Task<CloudResult<DeviceLimitHit>> SignInAsync(string email, string password, CancellationToken cancellationToken);
    Task<CloudResult> RemoveDeviceAndSignInAsync(string deviceId, CancellationToken cancellationToken);
    /// <summary>清掉本机的会话凭据和数据密钥，同步停止。本机的设置、剪贴板不动。</summary>
    Task<CloudResult> SignOutAsync(CancellationToken cancellationToken);

    /// <summary>创始会员是否在官网创始会员页公开昵称（PATCH /me founder_public）。不是创始会员时 Error 为 "not_founder"。成功后 Profile 跟着变。</summary>
    Task<CloudResult> SetFounderPublicAsync(bool isPublic, CancellationToken cancellationToken);
    /// <summary>会员 QQ 群。没配群号 "not_configured"（界面整块不显示）；不是正式会员 "subscription_required"。</summary>
    Task<CloudResult<CloudMemberGroup>> GetMemberGroupAsync(CancellationToken cancellationToken);
    /// <summary>重取账号信息（打开「账号」分区、付款到账、领试用后）。</summary>
    Task<CloudResult> RefreshAsync(CancellationToken cancellationToken);

    /// <summary>忘记密码：先 SendCodeAsync(Reset)，再调这个。recoveryCode 只在 RecoveryCode 时用（用户输入的原样，服务自己规范化）。成功后已登录。</summary>
    Task<CloudResult<DeviceLimitHit>> ResetPasswordAsync(string email, string code, string newPassword, ResetMode mode, string? recoveryCode, CancellationToken cancellationToken);
    /// <summary>知道当前密码时改密码；其他设备要重新登录，云端数据不动。</summary>
    Task<CloudResult> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken);

    /// <summary>生成恢复码（覆盖旧的）。Value 是给用户看的 8 组 4 位，只显示这一次，服务不保存。要求本机有数据密钥。</summary>
    Task<CloudResult<string>> CreateRecoveryCodeAsync(CancellationToken cancellationToken);
    Task<CloudResult> DeleteRecoveryCodeAsync(CancellationToken cancellationToken);

    Task<CloudResult<IReadOnlyList<CloudDevice>>> GetDevicesAsync(CancellationToken cancellationToken);
    Task<CloudResult> RenameDeviceAsync(string deviceId, string name, CancellationToken cancellationToken);
    /// <summary>移除别的设备（那台退出登录）。移除本机等于退出登录，界面不提供。</summary>
    Task<CloudResult> RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken);

    Task<CloudResult<CloudPlans>> GetPlansAsync(CancellationToken cancellationToken);
    /// <summary>下单，拿到爱发电付款链接（界面画成二维码）。之后用 GetOrderAsync 每 3 秒查一次，最多 10 分钟；到账后服务自己 RefreshAsync。</summary>
    Task<CloudResult<CloudOrder>> CreateOrderAsync(string planId, CancellationToken cancellationToken);
    Task<CloudResult<CloudOrder>> GetOrderAsync(string orderNo, CancellationToken cancellationToken);
    Task<CloudResult> RedeemAsync(string code, CancellationToken cancellationToken);
    /// <summary>领 7 天试用：服务自己算两个硬件哈希（docs/cloud-api.md「POST /trial」）。</summary>
    Task<CloudResult> ClaimTrialAsync(CancellationToken cancellationToken);

    /// <summary>注销：账号、云端数据、头像立即删除，然后和 SignOutAsync 一样清本机凭据。界面先二次确认。</summary>
    Task<CloudResult> DeleteAccountAsync(string password, CancellationToken cancellationToken);

    // ---------- 通用高速中转流量包（187，docs/cloud-api.md「流量包」）----------
    // 有默认实现：阶段 B 之前的 AccountService 不用改，界面拿到 not_supported 时整组不显示。
    // 下单、查单用上面的 CreateOrderAsync / GetOrderAsync（planId 传 CloudTrafficPlan.Id）；到账后服务自己 RefreshAsync。
    // 错误代码：subscription_required（没有有效订阅或试用，不能买）、not_found（档位下架）、unauthorized、network。

    /// <summary>流量包档位（GET /traffic/plans）。</summary>
    Task<CloudResult<CloudTrafficPlans>> GetTrafficPlansAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new CloudResult<CloudTrafficPlans>(null, "not_supported"));

    /// <summary>流量明细（GET /traffic/ledger），按时间倒序一页最多 50 条；cursor 传上一页的 Next。</summary>
    Task<CloudResult<CloudTrafficLedger>> GetTrafficLedgerAsync(string? cursor, CancellationToken cancellationToken) =>
        Task.FromResult(new CloudResult<CloudTrafficLedger>(null, "not_supported"));
}

// ================= 同步 =================

/// <summary>
/// Off：没开同步（或没登录）。Idle：开着，最近一次成功，正在等新变化。Syncing：正在上传或下载。
/// Paused：开着但暂时不能同步，原因在 PauseReason。Error：上次失败了，正在按退避间隔重试，原因在 ErrorCode。
/// 同步永远不阻塞界面，本机照常可用（docs/cloud.md「断网与故障」）。
/// </summary>
public enum SyncState { Off, Idle, Syncing, Paused, Error }

/// <summary>
/// NoSubscription：没有有效订阅（到期了：界面写云端数据保留到哪天，给续费入口）。
/// NeedsSignIn：会话失效。ClientOutdated：服务端要求更新 Pane。
/// NeedsMergeChoice：换了账号、本机和云端都有数据，等用户选怎么合并（ResolveMergeAsync）。
/// 以下只出现在免费后端（网盘文件夹 / WebDAV，186，Contracts/Sync.cs）：
/// NeedsUnlock：已接入的库本机没有可用的密钥（没记住主口令、记住的失效了、别的电脑改了主口令且本机只记着旧封套），等 UnlockAsync。
/// LocationUnavailable：文件夹不存在 / 没挂载 / 网盘客户端没运行，或 WebDAV 地址 404。不重建、不清空，定期重查，恢复后自动继续。
/// LibraryMissing：位置还在，但里面找不到已接入的库（网盘还没下载完、被人删了）。绝不自动新建，等用户「重新检查」或更改位置。
/// CredentialsRejected：WebDAV 用户名或密码被拒（401 / 403）。不影响 Pane 账号；等用户重新输入（UpdateLocationAsync）。
/// </summary>
public enum SyncPauseReason { NoSubscription, NeedsSignIn, ClientOutdated, NeedsMergeChoice, NeedsUnlock, LocationUnavailable, LibraryMissing, CredentialsRejected }

/// <summary>换账号登录、本机和云端都有数据时的选择（docs/cloud.md「设备」），说法同导入的「合并 / 覆盖」。</summary>
public enum SyncMergeChoice { Merge, UseCloud, UseLocal }

/// <summary>
/// 剪贴板同步范围。打开剪贴板同步时默认 TextAndImages。
/// 2026-12-07（187）起 TextAndImages 就是界面上的「图片与文件传输」开关打开：图片原图和文件共用这一个开关（默认跟着剪贴板同步打开，可以单独关）；
/// Text = 只同步文字，图片、文件都不上传、不接收、不做局域网发现。枚举名不改（旧设置文件原样读）。
/// </summary>
public enum ClipSyncScope { Text, TextAndImages }

/// <summary>别的设备来的条目怎么显示：Mixed 混在同一条时间线（默认）；FilterOnly 只在设备筛选里显示。</summary>
public enum ClipDeviceView { Mixed, FilterOnly }

/// <summary>
/// 同步设置（存在 settings.json，本身不同步）。界面（「数据」→「同步」组）改完调 ISyncService.ApplyAsync。
/// Enabled：同步总开关，默认关。Settings / Usage：同步设置、使用记录，打开总开关时默认都开。
/// Notes（2026-11-25，任务 124）：同步备忘录，打开总开关时默认开；两台电脑都改过同一条时两份都留（docs/cloud-sync-api.md「notes」）。
/// Clipboard：剪贴板同步，单独开关，默认关；打开时界面说清会上传哪些内容（加密后上传）。
/// ExcludedApps：这些程序的内容照常在本机记录，只是不上传（程序 exe 名）。
/// WriteToSystemClipboard：「其他设备复制时，同时放进本机剪贴板」，默认关；打开后这条不再被本机记录、上传。
/// 三选一后端（2026-12-07，186，Contracts/Sync.cs）：
/// Backend：用哪个后端，默认 Cloud；旧设置文件没有这些字段时按原来的 Pane 云读（Enabled、各类别开关照旧）。
///   Enabled 和 Settings / Usage / Notes 三个类别开关三种后端共用；Clipboard 及剪贴板的几项只对 Cloud 有效，免费后端忽略。
/// FolderPath：网盘文件夹（Backend = Folder 用）。DavUrl、DavUser：WebDAV 地址和用户名（Backend = WebDav 用）。
///   切到别的后端时这几项留着，切回来不用重填。WebDAV 密码、主口令、解开的密钥都不在这里（SecretStore / DPAPI）。
/// LibraryId：已接入的同步库 UUID（位置里可能有两个库）；null = 这个位置还没建库或接入。
/// DavAllowWeakEtag：用户已确认这台 WebDAV 服务没有可靠的条件写入、仍然使用。
/// RememberKey：在本机记住主口令（DPAPI 存解锁后的密钥），默认开；关掉时服务立即删掉本机存的密钥，下次启动要重新输入。
/// 剪贴板文件（2026-12-07，187，Contracts/FileTransfer.cs；只在 Backend = Cloud、Clipboard 开、ClipScope = TextAndImages 时生效）：
/// FileRelay：局域网连不上时，≤ 20 MB 的文件允许经 Pane 云暂存中转，默认开；开着就不再每次确认。关掉后只走局域网，复制的文件也不上传暂存。
/// LanAutoWrite：「局域网收到的小文件同时放进本机剪贴板」，默认关。开着时，同一局域网的设备复制了 ≤ 20 MB 的一组文件，
///   本机自动领取（只走局域网，不走中转），校验完成后写进本机系统剪贴板（CF_HDROP，带 Pane 自己写入的标记，不再进历史、不回传）。
///   大文件、经中转的文件永远不自动写进系统剪贴板。
/// 整个 SyncOptions 只存本机（LocalSettingsFields 已整项排除，不同步、不导出）。旧设置文件缺这两项时按参数默认值读（FileRelay 开、LanAutoWrite 关）。
/// </summary>
public sealed record SyncOptions(
    bool Enabled = false,
    bool Settings = true,
    bool Usage = true,
    bool Clipboard = false,
    ClipSyncScope ClipScope = ClipSyncScope.TextAndImages,
    IReadOnlyList<string>? ExcludedApps = null,
    bool WriteToSystemClipboard = false,
    ClipDeviceView DeviceView = ClipDeviceView.Mixed,
    bool Notes = true,
    SyncBackendKind Backend = SyncBackendKind.Cloud,
    string? FolderPath = null,
    string? DavUrl = null,
    string? DavUser = null,
    string? LibraryId = null,
    bool DavAllowWeakEtag = false,
    bool RememberKey = true,
    bool FileRelay = true,
    bool LanAutoWrite = false);

public interface ISyncService
{
    SyncState State { get; }
    SyncPauseReason? PauseReason { get; }
    /// <summary>Error 时的错误代码（同 CloudResult.Error），界面按代码取文案。</summary>
    string? ErrorCode { get; }
    DateTimeOffset? LastSuccessAt { get; }
    SyncOptions Options { get; }
    /// <summary>
    /// 同一账号的其他设备（剪贴板筛选条的设备组、说明行的设备名用）。不含本机。
    /// 两台以上设备（含本机）时，剪贴板筛选条才出现设备组。
    /// </summary>
    IReadOnlyList<CloudDevice> OtherDevices { get; }
    event EventHandler? Changed;

    /// <summary>保存同步设置并按新设置开始 / 停止。关掉剪贴板同步不删云端已有的条目。</summary>
    Task ApplyAsync(SyncOptions options, CancellationToken cancellationToken);
    /// <summary>「立即同步」：不等长轮询，马上同步一次。免费后端暂停在 LocationUnavailable / LibraryMissing 时等于「重新检查」。</summary>
    Task SyncNowAsync(CancellationToken cancellationToken);
    Task ResolveMergeAsync(SyncMergeChoice choice, CancellationToken cancellationToken);

    // ---------- 三选一后端（186，类型见 Contracts/Sync.cs）----------
    // 下面都有默认实现：只支持 Pane 云的实现（一期 SyncService、阶段 A 的 CloudSample）不用改。
    // 切换后端、停用：照旧用 ApplyAsync（改 Backend / Enabled）；服务先取消旧后端的等待和 I/O、卸掉旧实例，再按新设置开始。
    //   切到 Cloud 只改 Backend；切到 Folder / WebDav 必须先经 CreateLibraryAsync / JoinLibraryAsync（它们负责写 Backend 和位置）。
    // 错误代码（CloudResult.Error、ErrorCode）除了一期的，再加客户端自己的，界面按代码取文案：
    //   folder_missing（文件夹不存在或无法访问）、folder_denied（不能写入）、folder_invalid（不能用：Pane 的数据目录、系统目录、整个磁盘根目录）、
    //   dav_https（地址不是 https://）、dav_auth（401 / 403）、dav_not_found（404）、dav_unsupported（不支持 PROPFIND / MKCOL / 条件请求等）、
    //   dav_certificate（证书无效）、dav_redirect（要求跳到别的源，不跟随）、dav_locked（423，保留待发、稍后重试）、
    //   storage_full（507 或磁盘满，暂停写入）、bad_passphrase（主口令不对）、library_damaged（封套 / 提交校验失败或版本不支持，停止写入）、
    //   library_exists（建库时位置里已经有库了，请重新检测）、library_mismatch（UpdateLocationAsync 的新位置不是同一个库）、
    //   weak_etag（没确认风险就要在不可靠的服务上写）、not_supported（这个实现不支持该后端）、network。

    static readonly IReadOnlyList<SyncBackendKind> CloudOnly = [SyncBackendKind.Cloud];

    /// <summary>这个实现支持的后端。只有 Cloud 时界面不显示「同步方式」，和一期完全一样。</summary>
    IReadOnlyList<SyncBackendKind> Backends => CloudOnly;
    /// <summary>当前接入的免费同步库；Backend 是 Cloud、或还没建库 / 接入时为 null。</summary>
    SyncLibrary? Library => null;
    /// <summary>当前位置里除了已接入的库之外的其他库（两台电脑同时新建造成的）。界面提示一行，可以改接入那一个；两个库互不影响。</summary>
    IReadOnlyList<SyncLibraryInfo> OtherLibraries => [];

    /// <summary>
    /// 检测一个位置，不保存任何东西、不改状态：能不能访问和写入（写一个本客户端专用的临时对象再删掉）、
    /// WebDAV 的条件写是否可靠（用临时对象试错误的 If-Match 和重复的 If-None-Match: *，都必须被拒）、里面有哪些同步库。
    /// davPassword 只在 WebDav 时用；null 表示用 SecretStore 里已存的（重新检测当前位置时）。
    /// </summary>
    Task<CloudResult<SyncProbe>> ProbeAsync(SyncTarget target, string? davPassword, CancellationToken cancellationToken) =>
        Task.FromResult(new CloudResult<SyncProbe>(null, "not_supported"));

    /// <summary>
    /// 在空位置新建同步库并开始同步：生成库 UUID、随机数据密钥和盐，用主口令包好写封套；成功后把 Backend、位置、LibraryId 写进设置、
    /// Enabled = true、WebDAV 密码存 SecretStore，rememberKey 时用 DPAPI 记住密钥，然后把本机开着的类别全部写进库。
    /// 位置里已经有库时返回 library_exists（界面重新检测，改走接入）。主口令长度界面先查（8～128 个字符）。
    /// </summary>
    Task<CloudResult> CreateLibraryAsync(SyncTarget target, string? davPassword, string passphrase, bool rememberKey, CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));

    /// <summary>
    /// 接入位置里已有的库（libraryId 来自 ProbeAsync）：先用主口令解开封套（不对返回 bad_passphrase，什么都不写），
    /// 再按 choice 处理本机数据（拉取合并 / 覆盖远端），成功后同 CreateLibraryAsync 写设置、记住密钥、开始同步。
    /// 「仅取消」不调这个方法。
    /// </summary>
    Task<CloudResult> JoinLibraryAsync(SyncTarget target, string? davPassword, string libraryId, SyncJoinChoice choice, string passphrase, bool rememberKey, CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));

    /// <summary>暂停在 NeedsUnlock 时输入主口令解锁。rememberKey 同时更新 SyncOptions.RememberKey。主口令不对返回 bad_passphrase。</summary>
    Task<CloudResult> UnlockAsync(string passphrase, bool rememberKey, CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));

    /// <summary>
    /// 修改主口令：只重新包装数据密钥、换封套（数据不重新加密）。当前主口令不对返回 bad_passphrase。
    /// 其他记住了密钥的电脑照常同步；没记住的下次要输入新主口令。要求已解锁。
    /// </summary>
    Task<CloudResult> ChangePassphraseAsync(string currentPassphrase, string newPassphrase, CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));

    /// <summary>
    /// 更改当前库的位置或 WebDAV 密码（网盘文件夹换了盘符、WebDAV 改了应用密码）：新位置里必须是同一个库（UUID 相同），
    /// 否则返回 library_mismatch（界面改走接入流程）。成功后更新设置、恢复同步。
    /// </summary>
    Task<CloudResult> UpdateLocationAsync(SyncTarget target, string? davPassword, CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));

    /// <summary>
    /// 移除同步位置：停止同步，删除本机记住的密钥、WebDAV 密码和这个库的本机同步日志，设置里清掉 LibraryId 并 Enabled = false
    /// （FolderPath / DavUrl / DavUser 保留，方便再接入）。库里的数据和本机数据都不动。
    /// </summary>
    Task<CloudResult> ForgetLibraryAsync(CancellationToken cancellationToken) =>
        Task.FromResult<CloudResult>(new("not_supported"));
}

/// <summary>
/// 剪贴板和同步之间（剪贴板界面用）：别的设备来的图片原图按需下载。
/// 条目上的 ClipEntry.SourceDevice / Original 由剪贴板历史服务填，数据从同步服务来。
/// </summary>
public interface IClipboardCloud
{
    /// <summary>
    /// 界面把一条别的设备来的图片条目显示出来时调用（面板里滚动到它）：缩略图还没下载就排队下载，下完后条目的 Thumbnail 有值、触发 IClipboardHistory.Changed。
    /// 已在本机、或不是别的设备来的图片时什么也不做。可以频繁调用，服务自己去重、限并发。
    /// </summary>
    void EnsureThumbnail(string clipId);

    /// <summary>原图大小（字节），界面写「正在下载原图 1.2 MB」；不知道时为 null。</summary>
    long? OriginalSize(string clipId);
    /// <summary>
    /// 下载原图到本机，完成后条目变成 Local、ContentPath 可用。粘贴、打开、另存时调；已在本机直接返回成功。
    /// 失败的 Error："blob_expired"（条目变 Expired）、"quota_exceeded"（变 QuotaExceeded）、"network"。
    /// </summary>
    Task<CloudResult> FetchOriginalAsync(string clipId, CancellationToken cancellationToken);
}
