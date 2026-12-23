// 剪贴板历史：界面和剪贴板服务之间的接口。归设计负责人定义，工程照着实现真实服务。
// 规则依据 docs/requirements.md「剪贴板」和 docs/design.md「技术决策」（图片、文件列表保存完整内容，能再次粘贴）。
// 界面开发期间用 DesignData/ClipboardSample 的假数据。
namespace Pane.Contracts;

/// <summary>条目类型。Code / Link / Color 是文本的细分，由服务按内容判断；界面按类型选图标和排版。</summary>
public enum ClipKind { Text, Code, Link, Color, Image, Files }

/// <summary>
/// 一张图：真实数据给本机位图路径（缩略图由服务生成好，不在界面里解码原图）；
/// 界面假数据没有位图时用渐变色块代替。
/// </summary>
public sealed record ClipPicture(string? Path, string? GradientFrom = null, string? GradientTo = null);

public sealed record ClipEntry(
    string Id,
    ClipKind Kind,
    string? Text,                         // 文本类的正文；Image 时是说明（如「截图」）；Files 时为 null
    IReadOnlyList<string>? Files,         // Files：完整路径，界面只显示文件名
    ClipPicture? Thumbnail,               // Image：缩略图；Files：复制的文件里有图片时，第一张图片的缩略图（045），ImageWidth / ImageHeight 同时给原图尺寸
    int? ImageWidth,
    int? ImageHeight,
    string Source,                        // 来源程序的显示名（如「微信」）
    LauncherIcon? SourceIcon,             // 来源程序的小图标；没有就不显示
    DateTimeOffset CopiedAt,
    bool Pinned,
    string? ContentPath = null)            // Image：完整图片（PNG）的本机路径，粘贴、另存为、复制图片用；界面显示只用 Thumbnail
{
    /// <summary>标签名（2026-11-23，106）：顺序 = 打上的先后。有标签的条目长期保存：不受条数上限、不被「清空历史」清掉，和固定一样。</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
    /// <summary>带格式（106）：复制时同时存下了 HTML 或 RTF。Enter 粘贴时一并写回，Shift+Enter 只写文字。</summary>
    public bool Rich { get; init; }
    /// <summary>
    /// 别的设备同步来的条目（Pane 云，Contracts/Cloud.cs）：那台设备的名字，说明行写「微信 · 💻 书房台式机 · 3 分钟前」。
    /// 本机复制的为 null。设备改名后跟着变（由同步服务按设备 id 查当前名字）。
    /// </summary>
    public string? SourceDevice { get; init; }
    /// <summary>别的设备来的图片：原图在不在本机（docs/cloud.md「剪贴板同步」→ 图片）。本机复制的永远是 Local。</summary>
    public ClipOriginal Original { get; init; } = ClipOriginal.Local;
    /// <summary>
    /// 别的设备来的文件条目（187，docs/specs/187-剪贴板文件与局域网直传.md）：组里每个文件的描述和传输状态，顺序同复制时。
    /// 本机复制的文件条目为 null（照旧只用 <see cref="Files"/>）。
    /// 别的设备来的条目里，<see cref="Files"/> 只放已经收到并校验过的文件的本机路径（<see cref="ClipFileItem.LocalPath"/>，顺序同这里），
    /// 所以粘贴、「粘贴路径」、打开都只作用在已完成的几项上；一项都没完成时 Files 为空数组。
    /// </summary>
    public IReadOnlyList<ClipFileItem>? FileItems { get; init; }
    /// <summary>
    /// 敏感识别结果（任务 200）。null = 还没识别过（能力从没启用，或补扫还没到这条）。
    /// 界面阶段二按它显示敏感条目的样式；Agent 命令按它决定只给元数据。
    /// </summary>
    public ClipSensitivity? Sensitivity { get; init; }
    /// <summary>复制时前台窗口的标题（任务 200）。前台窗口不属于剪贴板所有者进程、或旧条目时为 null。只在本机，不进同步记录。</summary>
    public string? WindowTitle { get; init; }
}

/// <summary>复制时带的来源标记（任务 200）。不论 Agent 接口是否启用都记下，存在本机索引里，不进同步记录。</summary>
[Flags]
public enum ClipSourceMarkers
{
    None = 0,
    ExcludeFromMonitor = 1,   // ExcludeClipboardContentFromMonitorProcessing
    NoHistory = 2,            // CanIncludeInClipboardHistory = 0
    NoCloud = 4,              // CanUploadToCloudClipboard = 0
}

public enum SensitiveReason { SourceMarker, KnownPrefix, HighEntropy, Manual }

/// <summary>
/// 条目里的一个敏感片段（任务 200 第六节）。Index 从 1 开始；Start / Length 按 UTF-16 下标，只在 Pane 内部用（取值、遮罩显示），不输出给 Agent。
/// Kind 是可扩展的字符串（见任务 200 的 kind 表）；Label 是所在行的变量名，没有为 null。
/// </summary>
public sealed record SensitivePart(int Index, string Kind, string Hint, string? Label, int Start, int Length);

/// <summary>
/// 一条剪贴板条目的敏感识别结果。Sensitive 为最终结论；Manual：true = 用户手动标为敏感，false = 用户手动取消（之后不再自动标回），null = 没手动改过。
/// Kind / Hint 是整条的（取第一个片段，没有片段时按 marked / manual 和整段正文算）。Version 是识别规则版本，低于当前版本的会被补扫。
/// </summary>
public sealed record ClipSensitivity(bool Sensitive, string Kind, string Hint,
    IReadOnlyList<SensitiveReason> Reasons, IReadOnlyList<SensitivePart> Parts, bool? Manual, int Version);

/// <summary>
/// 文件传输的固定口径（187 已拍板，2026-12-07）。界面文案里 20 MiB 写成「20 MB」、4 GiB 写成「4 GB」。
/// </summary>
public static class ClipFileLimits
{
    /// <summary>单个文件经 Pane 云中转的上限（含等号）：20 MiB = 20,971,520 字节，按单文件明文长度判断。</summary>
    public const long RelayMaxBytes = 20L * 1024 * 1024;
    /// <summary>局域网直传的上限：单个文件、以及一次复制的整组文件合计都不超过 4 GiB（含等号）。超过的组不发布到其他设备。</summary>
    public const long LanMaxBytes = 4L * 1024 * 1024 * 1024;
    /// <summary>分块大小：1 MiB（局域网和中转同一种块）。最后一块可以更短；0 字节的文件也有 1 块（空块），防止截断。</summary>
    public const int ChunkBytes = 1024 * 1024;
    /// <summary>一组最多 100 个文件；超过、或含文件夹的组只留在本机，不发布。</summary>
    public const int MaxFilesPerGroup = 100;
    /// <summary>同一对设备之间最多同时 2 路传输。</summary>
    public const int LanParallelPerPeer = 2;
    /// <summary>中转暂存保留 7 天（从上传完成算起），到期删除。</summary>
    public static readonly TimeSpan RelayRetention = TimeSpan.FromDays(7);
    /// <summary>服务签发的局域网设备凭据有效期 7 天；连不上 Pane 云时本机缓存的凭据最多用到它到期。</summary>
    public static readonly TimeSpan CredentialLifetime = TimeSpan.FromDays(7);
}

/// <summary>
/// 别的设备来的一个文件现在怎样（187）。按数字存进本机索引：只往后加，不插队。
/// Remote：还没领取（文件在源设备上，或在 Pane 云暂存里），粘贴、打开或点「立即获取」时才开始。
/// Queued：已请求，等空位（同一对设备最多 2 路）或等发现源设备。
/// Transferring：正在接收，进度在 <see cref="ClipFileItem.VerifiedBytes"/>。
/// Verifying：全部块已到，正在核对整文件 SHA-256、移入本机缓存。
/// Ready：已校验、在本机缓存里，<see cref="ClipFileItem.LocalPath"/> 可用，能粘贴。
/// Failed：这次没成功，原因在 <see cref="ClipFileItem.Error"/>（可重试的带 <see cref="ClipFileItem.RetryAt"/>）。
/// Canceled：用户取消了；残片已清，条目还在，可以重新获取。
/// Evicted：收到过，但本机缓存满了按最久未用清掉、或超过保留天数清掉了；还能重新获取（源设备在线或暂存未过期时）。
/// </summary>
public enum ClipFileState { Remote, Queued, Transferring, Verifying, Ready, Failed, Canceled, Evicted }

/// <summary>
/// 文件从哪条路来（187）。None：还没开始或无路可走；Lan：同一局域网直传，不花 Pane 云流量；
/// Relay：经 Pane 云暂存中转（只限 ≤ 20 MB 的文件），下载计入流量。
/// </summary>
public enum ClipFileRoute { None, Lan, Relay }

/// <summary>
/// 别的设备来的文件条目里的一个文件（187）。前 5 个是同步记录里的描述（不可变：同一 FileId + Version 的内容永远一样），
/// 其余是本机的传输状态（由文件传输服务维护，不上传）。
/// </summary>
/// <param name="FileId">文件 id：22 个字符（16 字节随机数 base64url），同一条剪贴板记录内唯一。</param>
/// <param name="Version">不可变版本：22 个字符随机。源文件内容变了，源设备重新建版本（新条目）。</param>
/// <param name="Name">显示名（含扩展名，不含任何目录）。接收端落盘前还要再清洗一次（见 187 阶段 B 细则），不信任来端。</param>
/// <param name="Length">明文字节数。</param>
/// <param name="Sha256">整个文件的 SHA-256，64 位大写十六进制。</param>
public sealed record ClipFileItem(string FileId, string Version, string Name, long Length, string Sha256)
{
    /// <summary>分块大小（字节）。这一版固定 <see cref="ClipFileLimits.ChunkBytes"/>；读到别的值的旧/新版本按记录给的值算。</summary>
    public int ChunkBytes { get; init; } = ClipFileLimits.ChunkBytes;
    public ClipFileState State { get; init; } = ClipFileState.Remote;
    /// <summary>正在用或上次成功用的路；Remote / Queued 时是预判的路（<see cref="ClipFileRoute.None"/> = 现在没路可走，原因在 Error）。</summary>
    public ClipFileRoute Route { get; init; }
    /// <summary>已经通过块认证（AES-GCM 标签核对过）的字节数。Ready 时等于 Length。</summary>
    public long VerifiedBytes { get; init; }
    /// <summary>Ready 时本机缓存里的完整路径；其他状态为 null。只在本机，不进同步记录。</summary>
    public string? LocalPath { get; init; }
    /// <summary>
    /// 不能获取或这次失败的原因代码（Remote 时也可能有：表示现在点获取会遇到什么）。代码表见 Contracts/FileTransfer.cs 的 IClipboardFileTransfer。
    /// 没问题时为 null。界面按代码取文案。
    /// </summary>
    public string? Error { get; init; }
    /// <summary>可重试的错误（源设备离线、网络、对方忙）建议的下次重试时间；不可重试或马上能试为 null。</summary>
    public DateTimeOffset? RetryAt { get; init; }
    /// <summary>这个文件能不能经 Pane 云中转（≤ 20 MB，含等号）。</summary>
    public bool Relayable => Length <= ClipFileLimits.RelayMaxBytes;
}

/// <summary>
/// Local：原图在本机（ContentPath 可用）。Remote：只有缩略图，粘贴、打开、另存时才下载。
/// Downloading：正在下载（界面写「正在下载原图 1.2 MB」，大小在 IClipboardCloud.OriginalSize）。
/// Expired：云端原图已过期（不保留的 7 天后），只剩缩略图，不能粘贴原图。
/// NotSynced：原图没有同步到云端（超过 10 MB，或复制时云端空间已满），只剩缩略图；只能在复制它的那台电脑上粘贴原图。
/// QuotaExceeded：本月流量用完，下月1日后才能下载。
/// </summary>
public enum ClipOriginal { Local, Remote, Downloading, Expired, QuotaExceeded, NotSynced }   // 按数字存进本机索引：只往后加，不插队（2026-11-24 NotSynced 放最后）

/// <summary>标签定义（106）。Color：1～6 对应令牌 PaneTag1～6，null 不带色点。名字不分大小写唯一，顺序就是筛选条上的顺序（新建的排最后）。</summary>
public sealed record ClipTag(string Name, int? Color);

/// <summary>操作列表里的「粘贴为…」（106）。都写成文字（ImageFile 除外），写法同 PasteAsync（自身标记、切回原窗口、等松开修饰键再 Ctrl+V）。</summary>
public enum ClipPasteAs
{
    /// <summary>Files：完整路径，多个按行（CRLF）分开。远端文件组（187）只写已收好的项的本机路径。</summary>
    Paths,
    /// <summary>Files：文件名（含扩展名），多个按行分开。远端文件组（187）按 FileItems 的名字写全部项，不用先收好。</summary>
    FileNames,
    /// <summary>Image：把完整图片存成临时目录里的 PNG 文件（文件名照 Strings.Clipboard_ImageFileName），按文件（CF_HDROP）粘贴。</summary>
    ImageFile,
    /// <summary>Color：「#RRGGBB」大写。</summary>
    Hex,
    /// <summary>Color：「rgb(88, 116, 201)」。</summary>
    Rgb,
}

/// <summary>
/// 拖出一条时交给目标的内容（PANE-115，issue 143）。文字类给 Text，带格式的再给保存下来的 CF_HTML / RTF 原始字节；
/// 图片、文件给 Paths（本机完整路径），按文件交出去（网页上传区域、聊天窗口、资源管理器都收文件）。
/// </summary>
public sealed record ClipDragContent(string? Text, byte[]? Html, byte[]? Rtf, IReadOnlyList<string> Paths);

public interface IClipboardHistory
{
    /// <summary>当前全部条目。排序：已固定在前，其余按复制时间从新到旧。</summary>
    IReadOnlyList<ClipEntry> Snapshot();

    /// <summary>历史变化（新复制、删除、固定、粘贴后挪到最前）。可能在后台线程触发，界面自己切回 UI 线程。</summary>
    event EventHandler? Changed;

    /// <summary>
    /// 粘贴：把条目写回剪贴板（带「Pane 自己写的」标记，不再进历史），恢复 <paramref name="targetWindow"/> 为前台，
    /// 等用户松开修饰键后发送 Ctrl+V。<paramref name="plainText"/> 为 true 时只写纯文本。
    /// 界面先收起面板再调用。失败抛带类型的异常（目标窗口已关闭、权限受限、超时）。
    /// 别的设备来的文件条目（187）：只写 <see cref="ClipEntry.Files"/> 里已完成的几项（CF_HDROP 指向本机缓存）；
    /// 一项都没完成时界面不调这个，改调 IClipboardFileTransfer.FetchAsync（Contracts/FileTransfer.cs），面板留着显示进度。
    /// </summary>
    Task PasteAsync(string id, bool plainText, nint targetWindow, CancellationToken cancellationToken);

    void SetPinned(string id, bool pinned);
    void Delete(string id);
    /// <summary>清空未固定、也没有标签的条目（设置页「清空历史」）。已固定的、有标签的保留。</summary>
    void ClearUnpinned();

    // ---------------- 2026-11-23（106）：操作列表、标签、编辑，规则见 docs/design.md「剪贴板操作列表、富文本、标签、编辑、高度」 ----------------

    /// <summary>按指定方式粘贴（见 <see cref="ClipPasteAs"/>）。条目类型不适用时抛 NotSupportedException。成功后同 PasteAsync 处理「粘贴后移到最前」。</summary>
    Task PasteAsAsync(string id, ClipPasteAs kind, nint targetWindow, CancellationToken cancellationToken) => throw new NotSupportedException();

    // ---------------- 2026-12-10（PANE-55，issue 127）：只复制，不粘贴。规则见 docs/design.md「剪贴板只复制（Ctrl+C）」 ----------------

    /// <summary>
    /// 只复制：把条目写回系统剪贴板，**不切换窗口、不发送 Ctrl+V**，用户自己到目标位置粘贴。面板里 Ctrl+C、操作列表「复制」调用。
    /// - 写回格式同 <see cref="PasteAsync"/>（plainText = false）：文字类写文字，<see cref="ClipEntry.Rich"/> 的连同保存的 HTML / RTF 一起写；
    ///   图片写完整图片（<see cref="ClipEntry.ContentPath"/>，不是缩略图）；文件写 CF_HDROP。
    ///   别的设备来的文件条目（187）只写 <see cref="ClipEntry.Files"/> 里已完成的几项；一项都没完成时界面不调这个（改为获取，同粘贴）。
    ///   别的设备来的图片原图不在本机时，同粘贴：先下载原图再写；下不了时抛带原因的异常。
    /// - 写的时候带「Pane 自己写的」标记，剪贴板监听不再把它记成一条新历史（不出现重复记录）。
    /// - 成功后按「粘贴后移到最前」（<c>ClipboardSettings.MoveToTopAfterPaste</c>）同粘贴处理：开着就更新这一条的复制时间（挪到所在区最前）并触发 Changed；关着不动顺序。
    /// - 界面先收起面板再调用（钉住时不收起）。失败抛带类型的异常（剪贴板被别的程序占用时 TimeoutException 等）；服务还没实现时抛 NotSupportedException，界面提示「当前版本暂不支持该动作」。
    /// </summary>
    Task CopyAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();

    // ---------------- 2026-12-23（PANE-115，issue 143）：拖出。规则见 docs/design.md「从剪贴板拖出」 ----------------

    /// <summary>
    /// 取出拖给别的程序的内容，不碰系统剪贴板、不改顺序。口径同 <see cref="CopyAsync"/>，两处不同：
    /// 图片复制成临时目录里的图片文件（名字同「粘贴为 PNG 文件」）；复制的文件有一部分已不存在时只给还在的，一个都不在时抛 FileNotFoundException。
    /// 别的设备来的图片原图不在本机时先下载，下不了时抛带原因的异常。可以在界面线程调用，读盘在后台。
    /// </summary>
    Task<ClipDragContent> DragContentAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>拖出后已被目标接收：按「粘贴后移到最前」处理顺序，同粘贴。</summary>
    void MarkDropped(string id) { }

    /// <summary>
    /// 编辑文字类条目（Text / Code / Link / Color）：换成新文字，按内容重新判断类型，去掉保存的格式（Rich 变 false）；
    /// 复制时间、固定、标签不变。新文字为空时什么也不做。其他类型抛 NotSupportedException。
    /// </summary>
    void UpdateText(string id, string text) { }

    /// <summary>全部标签定义。</summary>
    IReadOnlyList<ClipTag> Tags() => [];

    /// <summary>
    /// 整体替换这一条的标签。名字两端去空白、去重（不分大小写，以定义里的写法为准）；还没有定义的名字自动新建（Color = null，排最后）。
    /// 去掉最后一个标签后变回普通条目：面板开着时不立刻淘汰，下次有新复制或面板收起后再按上限处理。
    /// </summary>
    void SetTags(string id, IReadOnlyList<string> tags) { }

    /// <summary>改名、改色点（设置 → 剪贴板 →「标签」）。新名字和别的标签重名时抛 ArgumentException（Message 给用户看）；条目上的名字跟着改。</summary>
    void UpdateTag(string name, string newName, int? color) { }

    /// <summary>删除标签：只从所有条目上去掉这个名字，内容不删（之后按普通条目处理）。</summary>
    void DeleteTag(string name) { }

    /// <summary>
    /// 新建一个标签定义（设置 → 剪贴板 →「标签」的「新建标签」，2026-12-10；同 <see cref="INoteStore.CreateTag"/>）：排在最后，还没有条目用它。
    /// 名字两端去空白；为空或色点不在 null / 1～6 时抛 ArgumentException（Message 给用户看，同 UpdateTag）；
    /// 已有同名（不分大小写）时抛 ArgumentException（Settings_Clipboard_TagRenameFailed「已有同名标签」）。成功后存盘、触发 Changed。
    /// 服务没实现时抛 NotSupportedException（设置页显示「当前版本暂不支持该动作」）。
    /// </summary>
    ClipTag CreateTag(string name, int? color) => throw new NotSupportedException();

    /// <summary>
    /// 历史存不进硬盘时的原因（045）：一句给用户看的中文，如「保存失败：文件被占用（已重试 12 次）」；正常时为 null。
    /// 设置页剪贴板分区显示它；变化时触发 <see cref="Changed"/>。
    /// </summary>
    string? StorageProblem => null;

    /// <summary>
    /// 手动标记 / 取消敏感（任务 200；入口在阶段二 PANE-98）。true = 标为敏感，false = 取消（不再自动标回），null = 恢复自动识别。
    /// 改完存盘、触发 Changed。条目不存在时什么也不做。
    /// </summary>
    void SetSensitive(string id, bool? sensitive) { }
}
