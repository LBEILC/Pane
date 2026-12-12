// 超级面板：选中文字的读取和对它的动作（设计负责人定义，工程实现）。
// 读取规则见 docs/design.md「超级面板取选中内容」：先 UI Automation，读不到再借用剪贴板（拍快照、模拟复制、恢复）。
namespace Pane.Contracts;

/// <summary>
/// Empty：读到了，但选区是空的；Unsupported：这个程序既不给直接读、模拟复制也没拿到文字；
/// ClipboardUnavailable（019 新增）：直接读不到，本该借用剪贴板，但剪贴板被占用或原内容暂存不下来，为了不弄丢它没有借用。
/// </summary>
public enum SelectionFailure { None, Empty, Unsupported, Elevated, Timeout, ClipboardUnavailable }

/// <param name="Text">读到的文字；失败时为 null。</param>
/// <param name="SourceWindow">选区所在的顶层窗口（粘贴替换时切回它）。</param>
public sealed record SelectionResult(string? Text, nint SourceWindow, SelectionFailure Failure)
{
    /// <summary>
    /// 选中的是文件（040，设计加）：前台是资源管理器或桌面、且选中了文件或文件夹时给完整路径（按资源管理器里的显示顺序），
    /// 这时 Text 为 null、Failure 为 None，超级面板换成文件动作。其他情况为 null。
    /// </summary>
    public IReadOnlyList<string>? Files { get; init; }

    /// <summary>
    /// 前台是文件对话框（148，设计加，2026-11-26，docs/design.md「超级面板按场景变」）：「打开」「另存为」「选择文件夹」这类标准对话框
    /// （认法同 038 / 107）在前台、且「文件对话框」能力开着时给它的状态，**这时不读选区**：Text、Files 为 null，Failure 为 None。
    /// 超级面板据此列文件夹（<see cref="IFolderJump.Entries"/>），选了用 <see cref="IFolderJump.JumpAsync"/> 跳。其他情况为 null。
    /// 选中文件（Files）优先于它：桌面 / 资源管理器不是对话框，二者不会同时有值。
    /// </summary>
    public FileDialogInfo? Dialog { get; init; }

    /// <summary>
    /// 触发时前台程序的完整路径（184，设计加，2026-12-03，docs/specs/184）：超级面板据此找按程序规则（<see cref="Settings.SuperPanelSettings.RuleFor"/>），
    /// 在最前面追加该程序的专属动作。各场景（选中文字、选中文件、文件对话框、读不到）都给；取不到（权限更高、进程已退出）时为 null，这时不套程序规则。
    /// 工程阶段 B 前读取器不填，为 null，面板照通用列表显示。
    /// </summary>
    public string? Program { get; init; }
}

/// <summary>读资源管理器 / 桌面里选中的文件（040，设计加），不借用剪贴板，不需要那个窗口在前台。</summary>
public interface IFileSelection
{
    /// <summary><paramref name="window"/> 是资源管理器窗口或桌面时，返回它当前选中的文件和文件夹（显示顺序）；不是、或没选中时返回空。</summary>
    Task<IReadOnlyList<string>> ReadAsync(nint window, CancellationToken cancellationToken);
}

public interface ISelectionReader
{
    /// <summary>
    /// 读当前前台窗口的选中文字。必须在超级面板显示、抢走焦点之前调用：
    /// 宿主收到「长按侧键」后先读，再把结果交给 SuperView.SetSelection，然后显示面板。
    /// </summary>
    Task<SelectionResult> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>超级面板里非 AI 的动作。</summary>
public interface ISelectionActions
{
    /// <summary>用默认搜索站点（设置 → 启动器 → 网页搜索）打开。</summary>
    Task SearchWebAsync(string text, CancellationToken cancellationToken);

    /// <summary>写入剪贴板（作为一次普通复制，会进 Pane 的剪贴板历史）。</summary>
    Task CopyAsync(string text, CancellationToken cancellationToken);

    /// <summary>切回 <paramref name="window"/>，用 <paramref name="text"/> 替换原来的选中文字（粘贴）。</summary>
    Task ReplaceSelectionAsync(string text, nint window, CancellationToken cancellationToken);

    /// <summary>
    /// 把文件或文件夹写入剪贴板（PANE-31，issue 105，2026-12-02 设计定，任务 179）：同在资源管理器中按 Ctrl+C，之后可以粘贴到聊天窗口、资源管理器的目标文件夹。
    /// 写 CF_HDROP 和「首选放置效果 = 复制」（粘贴到资源管理器是复制，不是移动），不写文字；按主动复制处理（080：带 Pane.SourceClipboard，进 Pane 的剪贴板历史、来源显示 Pane）。
    /// 路径按给出的顺序，至少一个；有路径已不存在时什么也不写、抛 <see cref="FileNotFoundException"/>（Message 用 Strings.Files_CopyMissing）；
    /// 剪贴板被占用照 080 退避重试，仍失败抛异常（Message 用 Strings.Clipboard_WriteFailed）。默认实现抛 NotSupportedException（工程实现前的过渡）。
    /// </summary>
    Task CopyFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>
    /// 自定义动作「发快捷键」（184，设计加，2026-12-03）：面板已收起后调用。先把 <paramref name="window"/> 切回前台（不激活打开时它本来就在前台），
    /// 再依次按下 <paramref name="keys"/>（1～4 个组合键，允许单键；按法同鼠标手势的「快捷键」命令，同一套发键实现），每个组合键之间间隔同手势。
    /// <paramref name="window"/> 为 0 或已不存在时发给当前前台窗口。目标窗口权限比 Pane 高、发不进去时抛异常（Message 用 Strings.SuperPanel_KeysElevated）。
    /// 默认实现抛 NotSupportedException（工程实现前的过渡，界面报「暂不支持」）。
    /// </summary>
    Task SendKeysAsync(IReadOnlyList<Settings.Hotkey> keys, nint window, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>
    /// 自定义动作「打开」（184，设计加）：按任务 184「OpenTarget 模板」替换 <paramref name="action"/> 的 Target / Arguments 里的变量后打开，面板已收起后调用。
    /// <paramref name="context"/> 给变量的取值。变量只在 http / https 网址和参数里替换；程序、文件、文件夹路径本身带变量、替换后不是 http / https 网址、目标不存在时
    /// 什么也不做并抛异常（Message 用 Strings.SuperPanel_OpenTargetInvalid / Strings.SuperPanel_OpenTargetMissing）。参数按数组传给系统，不拼命令行字符串，不提权。
    /// 默认实现抛 NotSupportedException（工程实现前的过渡）。
    /// </summary>
    Task OpenCustomAsync(Settings.SuperCustomAction action, SuperActionContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>
/// 自定义动作执行时的变量取值（184，设计加）。<paramref name="Text"/>：选中的文字（选中文字场景），其余场景为 null；
/// <paramref name="Paths"/>：选中的文件（选中文件场景，按资源管理器显示顺序），或选中文字本身是存在的路径时为这一个路径；其余为空。
/// <paramref name="Window"/>：选区所在窗口（发快捷键、需要切回时用），没有时为 0。
/// </summary>
public sealed record SuperActionContext(string? Text, IReadOnlyList<string> Paths, nint Window);
