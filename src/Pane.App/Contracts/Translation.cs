// 翻译服务与原位译文：界面和后台服务之间的接口（设计负责人定义，工程实现）。
// PANE-47，issue 118，任务 196，docs/design.md「在线翻译与原位译文」，调研 docs/research/189-截图在线翻译服务调研.md。
// - 翻译服务二选一：「AI」（沿用 IAiService 的翻译模型）或「在线翻译」（Azure 翻译 / 有道智云 / DeepL / LibreTranslate，用户自己的账号）；
// - 截图、贴图的翻译只发送本机识别出的文字（按块），不发送像素和坐标；
// - 原位译文：OcrLayout 给出带坐标的文字块和背景判断，界面在贴图上按块排版覆盖，排不下或不可靠的块留原样并给对照窗口。
// - 「翻译」是独立能力（ModuleIds.Translation，2026-12-09 用户定从「AI」拆出）：停用「AI」不影响在线翻译；翻译服务选「AI」而 AI 能力停用时报 AiDisabled，由界面引导启用。
// 阶段 A 只有演示服务（DesignData/TranslationSample.cs），App.Translation 为 null 时一切照旧走 AI。
using Pane.Settings;

namespace Pane.Contracts;

// ---------------- 文本翻译 ----------------

/// <summary>要翻译的一块文字。<paramref name="Id"/>：调用方给的稳定编号（原位译文里是 <see cref="OcrBlock.Id"/>），结果按它对应，不靠顺序。</summary>
public sealed record TranslationItem(int Id, string Text);

/// <summary>
/// 一次逐块翻译。<paramref name="Target"/>：Pane 的语言代码 zh / en / ja（界面已按「翻译成」设置和自动规则解析好，不会是 auto）。
/// <paramref name="Source"/>：原文语言提示，null = 让服务检测。<paramref name="Context"/>：调用场景，只用于日志分类和 AI 的提示词，不发给在线服务。
/// </summary>
public sealed record TranslationRequest(IReadOnlyList<TranslationItem> Items, string Target, string? Source = null, TranslationContext Context = TranslationContext.Screenshot);

public enum TranslationContext { Screenshot, Pin, Text }

/// <summary>
/// 一块的结果。<paramref name="Text"/>：译文，失败时为 null；<paramref name="Problem"/>：这一块失败的原因（整批都失败时改抛 <see cref="TranslationException"/>）。
/// 服务保证每个输入 Id 恰好一条结果；AI 返回的块数对不上时整批抛 <see cref="TranslationProblem.Mismatch"/>，不按换行硬切。
/// </summary>
public sealed record TranslatedItem(int Id, string? Text, TranslationProblem? Problem = null);

/// <summary>
/// 逐块翻译的结果。<paramref name="Provider"/>：实际处理这次请求的服务（界面写在署名里，切换设置后旧结果仍显示旧服务）。
/// <paramref name="DetectedSource"/>：服务检测到的原文语言（Pane 代码，认不出为 null）。
/// </summary>
public sealed record TranslationBatchResult(IReadOnlyList<TranslatedItem> Items, TranslationProvider Provider, string? DetectedSource = null);

/// <summary>
/// 实际用的翻译服务。<paramref name="Source"/> / <paramref name="Vendor"/>：设置里的选择（Source = Ai 时 Vendor 无意义）；
/// <paramref name="Name"/>：给用户看的名字（「Microsoft Translator」「有道智云」「DeepL」「LibreTranslate」；AI 时为翻译模型名）。
/// 名字由服务给是因为它属于厂商的署名要求（不翻译），界面只负责放在规定位置。
/// </summary>
public sealed record TranslationProvider(TranslationSource Source, TranslationVendor Vendor, string Name);

/// <summary>
/// 翻译失败的类别（界面据此取文案和按钮）。NotConfigured：选了在线翻译但没填齐；Credential：Key 无效或已停用；Quota：额度或余额用完；
/// RateLimited：请求太快（429）；Network：连不上、超时；Unsupported：服务不支持这个语言方向；TooLong：超过单次长度上限（服务先自动分批，仍超限才报）；
/// Mismatch：AI 逐块翻译的块数或编号对不上（原位译文据此改开对照窗口）；Other：其他（<see cref="TranslationException.Detail"/> 给原因）；
/// AiDisabled：翻译服务选了「AI」，但「AI」能力已停用（2026-12-09 加，任务 196；界面给「前往设置」，到「翻译」分区启用 AI 或改用在线翻译）。
/// 新值只往末尾加，界面按名字取文案。
/// </summary>
public enum TranslationProblem { NotConfigured, Credential, Quota, RateLimited, Network, Unsupported, TooLong, Mismatch, Other, AiDisabled }

/// <summary>
/// 在线翻译失败。Message 只写日志；界面按 <see cref="Problem"/> 取文案，<see cref="Detail"/> 是可选的、给用户看的补充原因（中文，可为 null），
/// <see cref="Code"/> 是厂商的错误码或 HTTP 状态（放在括号里给人排查，可为 null）。选了「AI」时服务直接抛原来的 <see cref="AiException"/>。
/// </summary>
public sealed class TranslationException(TranslationProblem problem, string? detail = null, string? code = null, Exception? inner = null)
    : Exception(problem + (code is null ? "" : $" ({code})"), inner)
{
    public TranslationProblem Problem { get; } = problem;
    public string? Detail { get; } = detail;
    public string? Code { get; } = code;
}

/// <summary>
/// 翻译服务此刻能不能用。NotConfigured：选了在线翻译但没填齐；AiUnavailable：选了「AI」但 AI 没配置或用不了（原因看 <see cref="IAiService.Status"/>）；
/// AiDisabled：选了「AI」但「AI」能力已停用（任务 196）。在线翻译不看 AI 能力和 AI 服务的状态。
/// </summary>
public enum TranslationStatus { Ready, NotConfigured, AiUnavailable, AiDisabled }

/// <summary>
/// 统一的翻译服务（工程实现；阶段 B 接线后翻译窗口、启动器和超级面板的卡片、自动翻译、截图与贴图都只走它）。
/// 选「AI」时内部代理 <see cref="IAiService.RunAsync"/>（保留提示词模板、翻译模型、流式和 Pane 云引导）；选「在线翻译」时走对应适配器。
/// 服务随「翻译」能力启停（任务 196）：在线翻译不经过 IAiService、不要求「AI」能力启用；选「AI」而「AI」能力停用时 Status = AiDisabled，调用抛 <see cref="TranslationProblem.AiDisabled"/>。
/// </summary>
public interface ITranslationService
{
    /// <summary>当前设置下的服务（切换设置后变化，触发 <see cref="Changed"/>）。</summary>
    TranslationProvider Current { get; }
    TranslationStatus Status { get; }
    /// <summary>设置、Key、AI 状态变化。可能在后台线程触发。</summary>
    event EventHandler? Changed;

    /// <summary>
    /// 连续文本（翻译窗口、结果卡片）：AI 流式返回片段；在线服务一次返回整段（只产出一个片段，不伪造逐字）。
    /// 在线服务按段落拆块、保留空行和缩进后拼回。取消即中止；失败抛 <see cref="TranslationException"/> 或 <see cref="AiException"/>。
    /// </summary>
    IAsyncEnumerable<string> TranslateTextAsync(string text, string target, CancellationToken cancellationToken);

    /// <summary>
    /// 逐块翻译（原位译文）。在线服务按厂商的条数、字符上限自动分批，局部失败写进对应块的 Problem；整批失败抛异常。
    /// AI：一次请求，要求按编号逐行返回，校验编号和条数，对不上抛 Mismatch。429 重试时不重复发送已成功的块。
    /// </summary>
    Task<TranslationBatchResult> TranslateBlocksAsync(TranslationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// 设置页「翻译」组用的配置操作。普通设置（翻译服务、服务商、区域、应用 ID、服务地址）走 SettingsStore 的 <see cref="TranslationSettings"/>；
/// 这里只放密钥和联网测试。密钥按服务商分开、用 DPAPI 加密存本机，不复用 AI 的 Key，任何时候都不返回明文，不进备份、同步、日志和诊断。
/// </summary>
public interface ITranslationSetup
{
    /// <summary>该服务商已保存密钥的掩码（如「3f9a…c21e」）；没保存为 null。Azure / DeepL / LibreTranslate 是 API Key，有道是应用密钥。</summary>
    string? SecretMask(TranslationVendor vendor);

    /// <summary>保存（加密）该服务商的密钥；空字符串表示删除。</summary>
    void SaveSecret(TranslationVendor vendor, string secret);

    /// <summary>
    /// 用该服务商当前的设置翻译一句固定的英文短句（「Hello」→ 中文），确认地址、区域、密钥都能用。不发送用户数据；可能计入一次额度（界面已说明）。
    /// 成功返回译文（界面显示「连接正常」并附上译文）；失败抛 <see cref="TranslationException"/>。
    /// </summary>
    Task<string> TestAsync(TranslationVendor vendor, CancellationToken cancellationToken);

    /// <summary>密钥变化。可能在后台线程触发。</summary>
    event EventHandler? Changed;
}

// ---------------- 带坐标的文字识别（原位译文用） ----------------

/// <summary>
/// 文字块所在背景的判断（服务从块的外缘一圈采样）。Solid：基本是一种颜色（按钮、对话框、网页正文），可直接用 <see cref="OcrBlock.Background"/> 填平再写字；
/// Gradient：平缓渐变，按 <see cref="OcrBlock.Gradient"/> 两端色线性填充；Complex：照片、纹理、网格、文字压线，填色会抹掉图案，界面改用卡片样式覆盖。
/// </summary>
public enum OcrBackdrop { Solid, Gradient, Complex }

/// <summary>
/// 一个文字块（一行标签，或按行距、对齐、列关系合成的一段正文）。
/// <paramref name="Id"/>：本次结果内从 0 起的编号；<paramref name="Text"/>：块的原文（段内换行按语言合并：中日韩直接相连，拉丁文字补空格）；
/// <paramref name="Bounds"/>：相对请求图片的物理像素外接矩形；<paramref name="Lines"/>：块内各行（同 <see cref="OcrTextLine"/>，坐标同上）；
/// <paramref name="LineHeight"/>：行高的中位数（物理像素，界面按它定起始字号）；<paramref name="Vertical"/>：竖排；
/// <paramref name="Background"/> / <paramref name="Foreground"/>：采样到的背景色、文字色（0xRRGGBB）；<paramref name="Backdrop"/>：背景的类别；
/// <paramref name="Align"/>：块内各行的对齐方式（界面排译文时照着对齐）；
/// <paramref name="Gradient"/>：Backdrop = Gradient 时两端的采样色（界面用线性渐变填，色差比单色小），其余为 null。
/// </summary>
public sealed record OcrBlock(int Id, string Text, ScreenRect Bounds, IReadOnlyList<OcrTextLine> Lines, double LineHeight,
    uint Background, uint Foreground, OcrBackdrop Backdrop, OcrAlign Align = OcrAlign.Left, bool Vertical = false, OcrGradient? Gradient = null);

/// <summary>渐变背景两端的颜色（0xRRGGBB）。<paramref name="Vertical"/> = false：从块的左边到右边；true：从上到下。</summary>
public sealed record OcrGradient(uint Start, uint End, bool Vertical = false);

public enum OcrAlign { Left, Center, Right }

/// <summary>
/// 带坐标的识别结果。<paramref name="Result"/>：同 <see cref="IScreenshotService.RecognizeAsync"/> 的结果（全文、引擎、回落原因，旧的对照窗口直接用它）；
/// <paramref name="Blocks"/>：按阅读顺序的文字块（Outcome 不是 Text 时为空）；<paramref name="Angle"/>：整张图的倾斜角（度，顺时针，认不出为 null）。
/// 坐标一律换算回请求图片的物理像素（含识别时的放大倍率、尺寸上限的取整），界面不再缩放。
/// </summary>
public sealed record OcrLayout(OcrRecognitionResult Result, IReadOnlyList<OcrBlock> Blocks, double? Angle = null);

/// <summary>
/// 带坐标的识别（工程在 <see cref="IScreenshotService"/> 上实现，阶段 A 的演示服务给一组固定的块）。
/// 引擎选择和回落同 <see cref="IScreenshotService.RecognizeAsync"/>；分块（行 → 段，不跨栏）、背景采样和文字色估计都在服务里做。
/// 只在本机运行，不联网、不写盘。取消抛 <see cref="OperationCanceledException"/>。
/// </summary>
public interface ILayoutRecognizer
{
    Task<OcrLayout> RecognizeLayoutAsync(OcrRequest request, CancellationToken cancellationToken);
}
