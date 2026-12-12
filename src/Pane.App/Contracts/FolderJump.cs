// 文件对话框里跳到文件夹（参考 Listary 的 Ctrl+G，2026-10-31 用户采纳）。归设计负责人定义；由工程实现（038）。
// 交互（docs/design.md「文件对话框跳转」）：
// - 「打开 / 另存为」对话框在前台时按 Ctrl+G：直接跳到最近激活过的资源管理器窗口所在的文件夹；没有开着的资源管理器就弹出下面的菜单。
//   199 起 Arke 里打开的文件夹和资源管理器同等看待：Ctrl+G 跳最近用过的那个（资源管理器或 Arke），「多个窗口时弹菜单」也把两者一起数。
// - Ctrl+Shift+G：在对话框旁边弹出菜单，列出开着的资源管理器文件夹和最近用过的文件夹，选一个跳过去。
// - 只在文件对话框前台时接管这两个组合键，其他程序里的 Ctrl+G 不受影响。
// - 设置 → 文件对话框（046）：可整个关掉、改两个组合键、打开对话框时自动跳、菜单里不列最近文件夹。
namespace Pane.Contracts;

/// <summary>
/// 文件夹从哪儿来。菜单、超级面板文件对话框场景、对话框搜索条的空输入列表都按来源分组，组标题各一条文案。
/// </summary>
public enum FolderJumpSource
{
    /// <summary>开着的资源管理器窗口（含标签页）。组标题「已打开的资源管理器窗口」。</summary>
    Explorer,
    /// <summary>Windows 最近使用记录里的文件夹（去重，最多 8 个）。组标题「最近使用」。</summary>
    Recent,
    /// <summary>
    /// 第三方文件管理器 Arke 里打开的文件夹（199，GitHub issue 116 追评；接口见 https://github.com/Koimsurai/Arke/blob/main/docs/integration.md）。
    /// 组标题「已打开的 Arke 窗口」。只在 Arke 正在运行并按时应答时出现；没有 Arke 时列表和以前完全一样。
    /// 服务只读 Arke 的 state（WM_COPYDATA，不起进程、不调用 Arke 的 open），跳转的仍是文件对话框本身。
    /// 取哪些：所有窗口里 location.kind = folder 的窗格；其他 kind（remote、search、home、recycle_bin、other 及以后新增的）当作没有文件夹。
    /// 组内顺序：窗口按 Z 序（state 里 windows 的顺序，第一个是最近用的）；同一窗口里活动标签在前，其余标签按原顺序；
    /// 同一标签里活动窗格在前。最多 8 个。
    /// 不设开关：Arke 没运行时只多一次找窗口（微秒级），运行时查询有耗时上限，见 199。
    /// </summary>
    Arke,
}

/// <param name="Path">完整路径。</param>
/// <param name="Name">显示名（文件夹名；盘符根目录显示「本地磁盘 (D:)」这类系统名称）。</param>
public sealed record FolderJumpEntry(string Path, string Name, FolderJumpSource Source);

/// <param name="Dialog">文件对话框的顶层窗口。</param>
/// <param name="X">菜单锚点（物理像素，屏幕坐标）：对话框文件名输入框的左下角。</param>
/// <param name="Y">同上。</param>
public sealed record FolderJumpRequest(nint Dialog, int X, int Y);

public interface IFolderJump
{
    /// <summary>用户在文件对话框里按了 Ctrl+Shift+G，或按了 Ctrl+G 但没有可直接跳的资源管理器窗口。可能在后台线程触发。</summary>
    event EventHandler<FolderJumpRequest>? MenuRequested;

    /// <summary>
    /// 菜单要列的内容，同一来源的项连在一起：
    /// 1. 两组「开着的」——资源管理器（最近激活的排第一）和 Arke（顺序见 <see cref="FolderJumpSource.Arke"/>）。
    ///    哪组的最前一个窗口在 Z 序上更靠前（更近用过），哪组排在前面；所以第一项永远是最近用过的那个文件夹，Ctrl+G 和自动跳转都跳它。
    ///    判断不了先后时资源管理器在前。没有 Arke 时只有资源管理器一组，和以前一样。
    /// 2. 最近用过的文件夹（去重，最多 8 个），始终在最后。
    /// 去重（路径不分大小写，去掉末尾的「\」比较，盘符根目录「D:\」保留）：同一路径只留第一次出现的那一项——
    /// 资源管理器和 Arke 开着同一个文件夹时留在排在前面的那组；Arke 多个窗格是同一路径时留最前的；已在开着的组里的不再列进最近使用。
    /// </summary>
    IReadOnlyList<FolderJumpEntry> Entries();

    /// <summary>让对话框跳到这个文件夹；对话框文件名框里原来的文字保留。对话框已经关了就什么都不做。</summary>
    Task JumpAsync(nint dialog, string path, CancellationToken cancellationToken);

    /// <summary>
    /// 设置（046）：总开关、两个组合键（<see cref="Pane.Settings.FolderJumpSettings.Jump"/> / <see cref="Pane.Settings.FolderJumpSettings.Menu"/>）、
    /// 对话框打开时自动跳转、菜单里列不列最近文件夹。宿主启动时和设置变化时调用；立即生效（对话框正在前台时按新组合重新注册）。
    /// </summary>
    void Apply(Pane.Settings.FolderJumpSettings settings) { }

    /// <summary>
    /// 最近一次在对话框里注册快捷键失败的说明，如「Ctrl+G 被其他程序占用」；之后注册成功或改了组合就清掉，没问题为 null。
    /// 设置页显示；变化时触发 <see cref="ProblemChanged"/>（可能在后台线程）。
    /// </summary>
    string? HotkeyProblem => null;
    event EventHandler? ProblemChanged { add { } remove { } }
}
