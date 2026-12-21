// Agent 接口与密钥库（2026-12-17，任务 200）：界面和 Agent 服务之间的接口。归设计负责人定义，工程照着实现。
// 规则见任务说明 200；命令行、管道、命令处理是服务内部实现，不在这里。
// PANE-102 落了「宿主状态」和「敏感识别补扫」两节；PANE-108 补了「调用记录」一节；PANE-106 补了「密钥库」一节；
// 确认弹窗（PANE-109）由对应任务照任务说明 11.4 补进本文件。PANE-98 补了密钥库的读取问题、可读预检、类型推断和从剪贴板存入的结果。
namespace Pane.Contracts;

// ---------------- 密钥库 ----------------

/// <summary>密钥类型。存字符串（api_key / token / webhook / connection_string / other），以后只往后加；读到不认识的值按 Other 显示、原值保留。</summary>
public enum SecretType { ApiKey, Token, Webhook, ConnectionString, Other }

/// <summary>权限档位。存字符串（direct / confirm），可扩展；读到不认识的值按 Confirm 处理。阶段一只有 Direct 生效，界面不出选择。</summary>
public enum SecretPermission { Direct, Confirm }

/// <summary>创建来源：界面手动添加、界面从剪贴板「存入密钥库」、Agent 从剪贴板存入、Agent 从备忘录存入。</summary>
public enum SecretOrigin { Manual, Clipboard, AgentClipboard, AgentMemo }

/// <summary>
/// 一条密钥的元数据（不含值）。Hint 在存入时算好（任务 200 6.5）。AllowSync 字段保留、默认 false、不实现、界面不出。
/// CreatedBy：Agent 创建时的调用方程序名；SourceRef：来源剪贴板条目或备忘录的 id，只留底。
/// </summary>
public sealed record SecretInfo(string Id, string Name, SecretType Type, string Hint, SecretPermission Permission,
    SecretOrigin Origin, DateTimeOffset Created, DateTimeOffset Modified)
{
    public string? Service { get; init; }
    public string? Description { get; init; }
    public string? Endpoint { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool AllowSync { get; init; }
    public DateTimeOffset? LastUsed { get; init; }
    public string? CreatedBy { get; init; }
    public string? SourceRef { get; init; }
}

/// <summary>新建或编辑时界面填的字段。Name 规则：^[A-Za-z_][A-Za-z0-9_]{0,63}$，不分大小写唯一。</summary>
public sealed record SecretDraft(string Name, SecretType Type = SecretType.ApiKey, string? Service = null,
    string? Description = null, string? Endpoint = null, IReadOnlyList<string>? Tags = null,
    SecretPermission Permission = SecretPermission.Direct);

/// <summary>密钥类型的规则（任务 200 5.4），界面和服务共用。</summary>
public static class SecretTypes
{
    /// <summary>
    /// 按敏感片段的 kind 推类型（没给 --type、界面选片段时）：webhook → Webhook，connection_string → ConnectionString，
    /// 各家 token 格式（jwt、github、gitlab、slack、npm、huggingface、url_token）→ Token，private_key → Other，其余（含没有片段）→ ApiKey。
    /// </summary>
    public static SecretType FromKind(string? kind) => kind switch
    {
        "webhook" => SecretType.Webhook,
        "connection_string" => SecretType.ConnectionString,
        "jwt" or "github" or "gitlab" or "slack" or "npm" or "huggingface" or "url_token" => SecretType.Token,
        "private_key" => SecretType.Other,
        _ => SecretType.ApiKey,
    };
}

/// <summary>界面从剪贴板「存入密钥库」的结果。ClipRemoved：这条已从剪贴板历史删掉（按默认规则或用户的选择，删失败为 false）。</summary>
public sealed record SecretFromClip(SecretInfo Secret, bool ClipRemoved);

/// <summary>密钥库操作失败的原因，和命令行错误码一一对应（任务 200 4.6）。</summary>
public enum SecretProblem
{
    InvalidName,        // invalid_argument
    NameTaken,          // secret_exists
    ValueTooShort,      // value_too_short
    ValueTooLong,       // value_too_long
    InvalidEndpoint,    // invalid_argument
    NotFound,           // secret_not_found
    ClipNotFound,       // clip_not_found
    ClipNotText,        // clip_not_text
    PartRequired,       // part_required
    PartNotFound,       // part_not_found
    Unreadable,         // secret_unreadable
    Storage,            // storage_failed
    DescriptionTooLong, // invalid_argument（说明超过 200 字，PANE-98 补）
    ValueHasNul,        // invalid_argument（值含 NUL，PANE-98 补）
}

/// <summary>Message 是给用户看的一句（进资源）；Parts 在 PartRequired 时列出可选片段。</summary>
public sealed class SecretVaultException(SecretProblem problem, string message, IReadOnlyList<SensitivePart>? parts = null)
    : Exception(message)
{
    public SecretProblem Problem => problem;
    public IReadOnlyList<SensitivePart>? Parts => parts;
}

/// <summary>
/// 密钥库（任务 200 第七节）。界面（设置 →「Agent 接口」→ 密钥库，PANE-99）和命令处理共用。
/// 读的直接返回内存里的元数据；写盘在调用线程同步完成（量很小），失败抛 SecretVaultException。
/// 能力停用时不加载：All 为空，写操作抛 InvalidOperationException（界面那时也不出分区）。
/// </summary>
public interface ISecretVault
{
    /// <summary>全部密钥，按名字排序（不分大小写）。</summary>
    IReadOnlyList<SecretInfo> All { get; }

    /// <summary>
    /// vault.json 读不出时的原因（给用户看的一句，系统原话）；这时 All 为空、写操作抛 Storage，下次操作会重试读取。
    /// 正常（含空库、能力停用）为 null。界面据此区分「还没有密钥」和「密钥库读不出」。
    /// </summary>
    string? LoadProblem => null;

    /// <summary>增删改后触发。可能在后台线程触发，界面自己切回 UI 线程。</summary>
    event EventHandler? Changed;

    /// <summary>界面手动添加（Origin = Manual）。值去掉首尾空白后 8～16384 个字符。</summary>
    SecretInfo Add(SecretDraft draft, string value);

    /// <summary>
    /// 界面从剪贴板条目「存入密钥库」（Origin = Clipboard），规则同 secret add --from-clip（任务 200 5.4）：
    /// part 为 null 且有多个片段时抛 PartRequired（Parts 带片段，界面让用户选）；removeClip 为 null 时按默认规则决定删不删条目。
    /// 返回存好的密钥和条目是否真的从剪贴板历史删掉了。
    /// </summary>
    SecretFromClip AddFromClip(SecretDraft draft, string clipId, int? part, bool? removeClip);

    /// <summary>改元数据（含改名、改档位）。值不变。</summary>
    SecretInfo Update(string id, SecretDraft draft);

    /// <summary>换值（界面「更换」）。Hint 重新计算。</summary>
    void ReplaceValue(string id, string value);

    /// <summary>删除元数据和加密文件。不存在时什么也不做。</summary>
    void Delete(string id);

    /// <summary>
    /// 取明文，只给界面在用户自己点「显示」「复制」时用；不记调用记录、不更新 LastUsed。
    /// 解不开抛 Unreadable。
    /// </summary>
    string Reveal(string id);

    /// <summary>
    /// 值能否解开（预检，界面列表提前标出「无法读取」）：解开后立即丢弃，不返回明文、不记调用记录、不更新 LastUsed。
    /// 没有这条、没加载、读不出都返回 false。界面按 Id 缓存结果，Changed 后重查。
    /// </summary>
    bool CanReveal(string id) => true;

    /// <summary>发最小验证请求（阶段二，任务 200 5.4 的 secret test 表）。服务没实现时抛 NotSupportedException，界面「测试」显示占位。</summary>
    Task<SecretTestResult> TestAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
}

public enum SecretTestStatus { Valid, Rejected, Unknown, Unreachable, Unsupported }

/// <param name="Target">实际发出的请求，如「GET https://api.openai.com/v1/models」（不含 Key）。</param>
/// <param name="Message">Unreachable / Unknown 时给用户看的一句，其余为 null。</param>
public sealed record SecretTestResult(SecretTestStatus Status, int? HttpStatus, string? Target, TimeSpan Elapsed, string? Message);

// ---------------- 敏感识别补扫 ----------------

public enum SensitiveScanStatus { Idle, Running, Done, Failed }

/// <param name="Scanned">本轮已扫条数。</param><param name="Total">本轮要扫的总条数。</param><param name="Found">本轮新标为敏感的条数。</param>
/// <param name="Problem">Failed 时给用户看的一句。</param>
public sealed record SensitiveScanState(SensitiveScanStatus Status, int Scanned, int Total, int Found,
    DateTimeOffset? FinishedAt, string? Problem);

/// <summary>补扫进度（任务 200 6.6），设置分区显示（阶段二）。Changed 可能在后台线程触发，界面自己切回 UI 线程。</summary>
public interface ISensitiveScan
{
    SensitiveScanState State { get; }
    event EventHandler? Changed;
    /// <summary>重新扫全部历史（设置里改了「高熵长串识别」开关后调）。手动标记保留。会等上一轮停下，界面在后台线程调。</summary>
    void Restart();
}

// ---------------- 调用记录 ----------------

public enum AgentTargetKind { Clip, Note, Secret }

/// <param name="Label">记录当时的说明：剪贴板「类型 · 来源应用」（敏感的加 kind 和 hint）、备忘录标题前 40 个字、密钥名字。不含正文和值。</param>
public sealed record AgentCallTarget(AgentTargetKind Kind, string Id, string Label);

/// <param name="Result">ok，或错误码，或 aborted。</param>
/// <param name="Caller">调用方链，程序名，从近到远（任务 200 3.3）；取不到为 ["unknown"]，管理员身份的调用方打不开时为 ["elevated"]。</param>
/// <param name="CallerLabel">归类出的调用方名称（3.3），页面显示它。</param>
/// <param name="Program">secret run 的子程序文件名，其他为 null。</param>
/// <param name="Count">list / search 返回的条数，其他为 null。</param>
/// <param name="Query">search 的搜索词（前 100 个字）和筛选参数，其他为 null。</param>
public sealed record AgentCall(string Id, DateTimeOffset At, string Command, string Result, int DurationMs,
    IReadOnlyList<string> Caller, string CallerLabel, IReadOnlyList<AgentCallTarget> Targets, string? Program = null, int? Count = null, string? Query = null);

/// <summary>调用记录（任务 200 第八节）。90 天、最多 10000 条，只存本机。</summary>
public interface IAgentCallLog
{
    /// <summary>从新到旧取一页；before 为 null 从最新开始。</summary>
    IReadOnlyList<AgentCall> Page(int max, DateTimeOffset? before = null);
    int Count { get; }
    event EventHandler? Changed;
    void Clear();
}

// ---------------- 确认弹窗（阶段二，PANE-100 / 109） ----------------

/// <summary>
/// AllowOnce / AlwaysAllow / Deny 是用户点的按钮；Canceled = 关窗或 Esc；TimedOut = 到了 Deadline；
/// Aborted = 调用方中途结束（服务取消 token，界面关窗后返回它）。
/// </summary>
public enum AgentConfirmChoice { AllowOnce, AlwaysAllow, Deny, Canceled, TimedOut, Aborted }

/// <param name="Command">如 secret run。</param><param name="Program">secret run 的子程序文件名。</param>
/// <param name="Caller">调用方链（3.3）。</param><param name="CallerLabel">归类出的调用方名称，弹窗显示它（如「claude.exe」）。</param>
public sealed record AgentConfirmRequest(string Command, IReadOnlyList<SecretInfo> Secrets,
    IReadOnlyList<string> Caller, string CallerLabel, string? Program, DateTimeOffset Deadline);

/// <summary>
/// 确认弹窗（PANE-100 界面实现，服务调用）。同一时间只弹一个，服务负责排队。
/// token 被取消时界面关窗并返回 Aborted；到 Deadline 关窗并返回 TimedOut。
/// </summary>
public interface IAgentConfirm
{
    Task<AgentConfirmChoice> AskAsync(AgentConfirmRequest request, CancellationToken token);

    /// <summary>
    /// 排在正在显示的这一个后面、还在等的请求数（PANE-100 加）。服务在排队数变化时调，可能在后台线程；
    /// 界面在弹窗底部显示「另有 N 个请求等待确认」。不显示的实现可以不管。
    /// </summary>
    void QueueChanged(int waiting) { }
}

// ---------------- 宿主状态（设置分区用，阶段二） ----------------

/// <summary>设置分区显示命令行入口的状态、复制 skill。</summary>
public interface IAgentHost
{
    /// <summary>pane.exe 的完整路径（显示、复制用）。</summary>
    string EntryPath { get; }
    /// <summary>管道服务在听。false 时 Problem 给原因。</summary>
    bool Listening { get; }
    string? Problem { get; }
    /// <summary>skill 文件的全文（10.1）。</summary>
    string SkillText { get; }
    event EventHandler? Changed;
}
