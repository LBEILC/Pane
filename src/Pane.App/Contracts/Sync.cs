// 网盘文件夹与 WebDAV 同步（2026-12-07 设计定义，186 阶段 A）：界面（设置「数据」→「同步」组的同步方式、位置、主口令）和同步服务之间的接口。
// ISyncService 本身仍在 Contracts/Cloud.cs，这里是它为三选一后端新增的类型；新增的服务方法写成接口默认实现，
// 只支持 Pane 云的旧实现不用改就能编译、行为不变（Backends 只有 Cloud 时界面不出「同步方式」）。
// 规则：docs/specs/186-网盘与WebDAV同步.md（范围、「阶段 B 工程细则」）；界面原型：prototype/settings.html#data。
namespace Pane.Contracts;

/// <summary>
/// 同步后端，三选一（SyncOptions.Backend）。Cloud：Pane 云（要账号和会员，能同步剪贴板）；
/// Folder：网盘客户端的本地文件夹（OneDrive、坚果云、阿里云盘等，由网盘客户端在电脑之间传文件）；
/// WebDav：HTTPS WebDAV 服务（坚果云、Nextcloud、Alist 等）。后两种免费、不要 Pane 账号，只同步设置、使用记录、备忘录。
/// </summary>
public enum SyncBackendKind { Cloud, Folder, WebDav }

/// <summary>
/// 一个免费同步位置（界面填的表单，或者 SyncOptions 里存着的那个）。
/// Folder 用 FolderPath：用户选的文件夹，同步库放在它下面的「PaneSync」子文件夹（选中的本身就是 PaneSync 时直接用）。
/// WebDav 用 DavUrl（必须 https://，指向用户给 Pane 的那个目录）+ DavUser；密码 / 应用密码单独传，服务存进 SecretStore，绝不进 settings.json。
/// AllowWeakEtag：用户已确认「此服务不支持可靠的条件写入」的风险，允许降级写入（写提交前先 GET 比对序号 + manifest 校验）。
/// </summary>
public sealed record SyncTarget(SyncBackendKind Kind, string? FolderPath = null, string? DavUrl = null, string? DavUser = null, bool AllowWeakEtag = false);

/// <summary>
/// 位置里的一个同步库（只有不加密的公开信息：封套外层能读到的）。
/// Id：库的随机 UUID。CreatedAt：建库时间。Devices：已经写过提交的电脑数（含本机时也算）。
/// CreatedBy：建库那台电脑的名字（封套里明文存的设备名；读不到为 null）。
/// </summary>
public sealed record SyncLibraryInfo(string Id, DateTimeOffset CreatedAt, int Devices, string? CreatedBy);

/// <summary>
/// 检测一个位置（ProbeAsync）的结果。
/// Libraries：位置里已有的同步库，空 = 还没有（可以新建）；一个 = 接入它；两个以上 = 多半是两台电脑同时新建的，让用户选一个。
/// ConditionalWrite：能可靠地条件写入（网盘文件夹总是 true；WebDAV 要服务返回强 ETag 并真的拒绝错误的 If-Match / 重复的 If-None-Match: *）。
///   false 时界面先提示并发冲突的风险，用户确认后用 AllowWeakEtag = true 再建库 / 接入。
/// </summary>
public sealed record SyncProbe(IReadOnlyList<SyncLibraryInfo> Libraries, bool ConditionalWrite);

/// <summary>
/// 首次接入已有同步库时怎么处理本机数据（拍板的三选一：拉取合并 / 覆盖远端 / 仅取消；「仅取消」不调服务，界面直接收起，两边都不动）。
/// Merge（拉取合并）：先拉库里全部记录，和本机逐项合并（同 Pane 云的合并规则：设置按修改时间、使用记录按设备计数、
///   同一条备忘录两边都改过时两份都留），合并结果再写回库。
/// Overwrite（覆盖远端）：只对开着的类别，用本机数据替换库里的同类数据（库里有、本机没有的写墓碑），其他电脑下次同步随之改变。
///   必须先用主口令解开库（忘记主口令时做不到：不允许在解不开的库上覆盖）。
/// </summary>
public enum SyncJoinChoice { Merge, Overwrite }

/// <summary>
/// 当前接入的免费同步库（Backend 不是 Cloud 且已建库 / 已接入时有值）。
/// Location：给人看的位置（文件夹完整路径，或 WebDAV 地址 + 用户名，由服务拼好的原样显示）。
/// KeyRemembered：本机用 DPAPI 记着解锁后的密钥，启动后自动解锁。
/// WeakEtag：接入时确认过「不支持可靠的条件写入」，界面一直留一行风险提示。
/// </summary>
public sealed record SyncLibrary(SyncLibraryInfo Info, SyncTarget Target, string Location, bool KeyRemembered, bool WeakEtag);
