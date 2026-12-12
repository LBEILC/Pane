// 剪贴板文件与局域网直传（187，2026-12-07 设计冻结）：剪贴板界面、设置页和文件传输服务之间的接口。工程照着实现。
// 规则：docs/specs/187-剪贴板文件与局域网直传.md（已拍板结论 + 阶段 B 工程细则）；服务端接口：docs/cloud-api.md「局域网设备凭据」「流量包」、
// docs/cloud-sync-api.md「剪贴板文件」。条目和单个文件的描述在 Contracts/Clipboard.cs（ClipEntry.FileItems、ClipFileItem、ClipFileLimits），
// 开关在 Contracts/Cloud.cs 的 SyncOptions（ClipScope、FileRelay、LanAutoWrite），本机缓存上限在 Settings/Models.cs 的 ClipboardSettings。
// 这个文件只被产品项目编译；测试项目不需要引用它（Clipboard.cs、Cloud.cs 不引用这里的类型）。
// 界面开发期间用 DesignData/FileTransferSample 的假实现（PANE_DEMO=1）。
namespace Pane.Contracts;

/// <summary>
/// 局域网直传现在的情况（设置页「图片与文件传输」下面那一行用）。
/// Off：没开（剪贴板同步或图片与文件传输关着、没登录、没订阅），不发布、不浏览、不监听。
/// Starting：正在申请设备凭据或启动发现。
/// Ready：已发布，正在浏览；<see cref="ClipFileTransferStatus.LanPeers"/> 是已经通过双向认证、能直传的同账号设备数（0 也是 Ready）。
/// Blocked：发现了同账号设备，但 TCP / TLS 连不上（多半是防火墙拦截入站、或路由器开了 AP 隔离）。只说明，不自动改防火墙。
/// NoNetwork：没有可用的私网 IPv4 地址（只连了公网 / 移动热点做了隔离 / 断网）。
/// NoCredential：设备凭据过期且连不上 Pane 云续签（离线超过 7 天），或这台设备已被移除。中转同样不可用。
/// </summary>
public enum ClipLanState { Off, Starting, Ready, Blocked, NoNetwork, NoCredential }

/// <summary>设置页显示用的总体状态。变化时触发 <see cref="IClipboardFileTransfer.Changed"/>。</summary>
/// <param name="LanPeers">已认证、能直传的同账号设备数（不含本机）。</param>
/// <param name="CredentialExpiresAt">本机局域网设备凭据到期时间；没有为 null。</param>
/// <param name="CacheUsedBytes">接收缓存目录现在占用的字节（不含正在接收的残片）。</param>
/// <param name="CacheLimitBytes">缓存上限（ClipboardSettings.FileCacheMegabytes 换算）。</param>
public sealed record ClipFileTransferStatus(ClipLanState Lan, int LanPeers, DateTimeOffset? CredentialExpiresAt, long CacheUsedBytes, long CacheLimitBytes);

/// <summary>
/// 传输进度（高频，至多每 250 毫秒一次 / 每个文件）。界面只更新那一行的进度条和字数，不整表重建；
/// 状态变化（开始、完成、失败、取消）另外经 IClipboardHistory.Changed 通知，条目的 FileItems 跟着变。
/// </summary>
/// <param name="BytesPerSecond">最近 2 秒的平均速度；刚开始不知道时为 0。</param>
public sealed record ClipFileProgress(string ClipId, string FileId, ClipFileRoute Route, long VerifiedBytes, long Length, long BytesPerSecond);

/// <summary>
/// 剪贴板文件传输（187）。只在「Pane 云」能力启用、已登录、有有效订阅或试用、剪贴板同步开、图片与文件传输开时工作；其余时候
/// <see cref="Status"/> 为 Off，方法返回 files_disabled。实现由工程放在同步服务旁边（可以由 SyncService 一起实现，界面按
/// <c>App.Sync as IClipboardFileTransfer</c> 取，同 IClipboardCloud）。
/// <para>
/// 发送端（本机复制了文件）：剪贴板服务记下一组普通文件（不含文件夹、≤ 100 个、合计 ≤ 4 GB、不在「不同步的程序」里）后，
/// 服务为每个文件读一份稳定快照（打开时记长度和修改时间，读完再比一次，变了就放弃这版）、算 SHA-256、建不可变版本，发布 v2 的 clip 记录；
/// ≤ 20 MB 的文件在 FileRelay 开着时随后上传 Pane 云暂存（见阶段 B 细则「主动暂存」）。界面不参与，本机条目照旧显示。
/// </para>
/// <para>
/// 接收端：记录到了只表示「看到了条目」，不下载内容。粘贴、打开、点「立即获取」时才领取：先试局域网，连不上且文件 ≤ 20 MB、
/// FileRelay 开、云端有暂存时走中转；都不行时返回原因代码。收完逐块认证、整文件核对 SHA-256，原子移入本机缓存后才是 Ready。
/// </para>
/// <para>
/// 错误代码（ClipFileItem.Error、CloudResult.Error），界面按代码取文案：
///   lan_only（> 20 MB，局域网里没有在线的源设备：「仅局域网同设备在线时可直传，超过 20 MB 不走云中转」）、
///   source_offline（源设备不在线、云端也没有暂存：等它上线）、relay_disabled（≤ 20 MB 但本机关了中转、局域网连不上）、
///   relay_expired（云端暂存已过期或已被清理，源设备也不在线）、relay_pending（源设备正在上传暂存，稍后自动可取）、
///   quota_exceeded（本月流量和流量包都不够这个文件）、subscription_required、too_large（超过 4 GB，不能传）、
///   source_changed（源文件已改动、移走或删除，这一版取不到了）、disk_full（本机磁盘空间不够：要留 文件大小 + 256 MB）、
///   verify_failed（校验失败：块认证或整文件摘要对不上，残片已删，可重试）、denied（对方不是同账号、凭据过期或被撤销）、
///   blocked（发现了源设备但连不上，可能被防火墙拦截）、canceled、network、files_disabled（没开图片与文件传输）、not_supported。
///   可重试：source_offline、relay_pending、network、blocked、verify_failed、canceled（RetryAt 给建议时间或 null）；其余要等条件变化。
/// </para>
/// </summary>
public interface IClipboardFileTransfer
{
    ClipFileTransferStatus Status { get; }
    /// <summary>Status 变了（局域网设备数、凭据、缓存占用）。可能在后台线程触发，界面自己切回界面线程。</summary>
    event EventHandler? Changed;
    /// <summary>进度。可能在后台线程触发。</summary>
    event EventHandler<ClipFileProgress>? Progress;

    /// <summary>
    /// 现在去取这一项会走哪条路（不发请求，只看已发现的设备、已知的暂存状态和开关）：Lan / Relay，或 None + 原因代码。
    /// 界面在条目上显示「局域网」/「经 Pane 云」小片和不能获取的原因用。不知道的条目返回 (None, "not_supported")。
    /// </summary>
    (ClipFileRoute Route, string? Error) Probe(string clipId, string fileId);

    /// <summary>
    /// 领取一组里的文件：<paramref name="fileIds"/> 为 null 时取这一组里所有不是 Ready 的；已 Ready 的跳过。同一对设备最多 2 路并发，其余排队（Queued）。
    /// 每项独立成功或失败（逐项写 ClipFileItem.State / Error），全部结束时返回：全部 Ready 为成功；否则 Error 是第一项失败的代码。
    /// 取消令牌取消时停止实际的读写和网络传输、删掉残片，各项变 Canceled（已 Ready 的不动）。重复调用同一项不会重复下载（合并到在途任务）。
    /// </summary>
    Task<CloudResult> FetchAsync(string clipId, IReadOnlyList<string>? fileIds, CancellationToken cancellationToken);

    /// <summary>取消在途的领取：<paramref name="fileId"/> 为 null 时取消这一组里所有在途和排队的。不删已完成的。</summary>
    void Cancel(string clipId, string? fileId = null);

    /// <summary>清空接收缓存：删除所有未固定、没有标签的条目已收到的文件（条目还在，文件变 Evicted，可以重新获取）。在途的先取消。</summary>
    Task ClearCacheAsync(CancellationToken cancellationToken);
}
