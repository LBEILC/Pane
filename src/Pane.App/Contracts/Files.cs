// 文件窗口（二级窗口）：界面和文件搜索服务之间的接口。归设计负责人定义，工程照着实现（Everything 1.4 IPC）。
// 依据 docs/design.md「启动器排法与二级窗口」→「文件窗口」。界面开发期间用 DesignData/FileSearchSample。
namespace Pane.Contracts;

/// <summary>文件窗口左侧的分类。按扩展名归类，清单见 docs/specs/021；文件夹单独一类；归不进去的只出现在「全部」。</summary>
public enum FileCategory { All, Folder, Document, Spreadsheet, Presentation, Pdf, Text, Image, Video, Audio, Archive, Program }

/// <summary>
/// 排序：相关度或修改时间（新的在前）。
/// 相关度（2026-11-25 起由 Pane 自己排，任务 125，docs/design.md「文件搜索的相关度」）：名字完全相同 > 名字开头命中 > 词首命中 > 名字中间命中；
/// 同一档里路径浅的、名字短的、最近改过的靠前；AppData、Temp、点开头的目录、node_modules 这类杂项路径降权（不排除）；搜索记忆里这个输入选过的排最前。
/// 当前目录及子目录里的、常打开和最近打开过的靠前（issue 126）。
/// 列文件夹（Folder 不为 null）时「相关度」照旧按名字排。
/// </summary>
public enum FileSort { Relevance, Modified }

/// <summary>
/// Extensions（任务 125）：不为 null 时文件只给这些扩展名（小写、不带点），文件夹照常；从对话框搜索「查看全部」进来、为对话框选时用对话框的文件类型。
/// FoldersOnly（任务 125）：只给文件夹（「选择文件夹」对话框）。两项都影响 Total 和 Counts。
/// Near（issue 126）：当前目录的完整路径，按相关度排时它和子目录里的靠前；只影响顺序，不影响 Total 和 Counts。同一次搜索的各批要传同一个值。
/// </summary>
public sealed record FileQuery(string Text, FileCategory Category, FileSort Sort, IReadOnlyList<string>? Extensions = null, bool FoldersOnly = false, string? Near = null);

/// <summary>
/// 一条结果。Name 是文件名（含扩展名），Path 是完整路径。
/// Size：文件夹为 null；Modified 取不到为 null。Highlights 是 Name 里命中的位置（按 UTF-16 下标）；
/// 按相关度排时标的是定档的那一处（比如词首命中时不一定是第一处）。
/// </summary>
public sealed record FileHit(string Path, string Name, FileCategory Category, long? Size, DateTimeOffset? Modified,
    IReadOnlyList<TextSpan>? Highlights = null)
{
    /// <summary>最近一次打开的时间（PANE-30，任务 178）：只有 <see cref="IFileSearch.RecentAsync"/> 给的结果有，界面时间列显示它；搜索结果为 null。</summary>
    public DateTimeOffset? Opened { get; init; }
}

/// <summary>
/// 一页结果。Total：当前分类下的总数（不只是这一页）。
/// Counts：同一个关键词下每个分类的数量（含 All）；取不到或还没算完时为 null，界面就不显示数字。
/// Folder（2026-11-25，任务 120，issue 60）：关键词是一个存在的完整文件夹路径时，这一页是「列这个文件夹」：
/// Folder 是规范化后的完整路径；offset = 0 那一页的 Items[0] 是这个文件夹本身，后面是它直接包含的文件和文件夹。
/// Total、Counts 都只算这个文件夹里的（Total 另加文件夹本身那 1 条）。普通搜索为 null。
/// </summary>
public sealed record FilePage(IReadOnlyList<FileHit> Items, int Total, IReadOnlyDictionary<FileCategory, int>? Counts, string? Folder = null);

/// <summary>
/// 右侧预览要的、FileHit 里没有的信息。都可以为 null（取不到就不显示那一项）。
/// TextHead：文本类文件的前 40 行（自动识别 UTF-8 / UTF-16 / GBK，超过 4000 字截断；二进制文件为 null）。
/// ImageWidth/Height：图片的像素尺寸（只读文件头）。FolderItems：文件夹里直接包含的项数。
/// 图片缩略图界面自己按路径解码，不经过这里。
/// </summary>
public sealed record FilePreview(string? TextHead = null, int? ImageWidth = null, int? ImageHeight = null, int? FolderItems = null);

public interface IFileSearch
{
    /// <summary>
    /// 关键词、分类、排序变化时 offset = 0 调用（界面已防抖）；滚到接近底部时用下一个 offset 再要一批（每批 50）。
    /// 取消即放弃这次结果。空关键词返回空页。Everything 没运行抛 <see cref="FileSearchUnavailableException"/>。
    /// </summary>
    Task<FilePage> SearchAsync(FileQuery query, int offset, int count, CancellationToken cancellationToken);

    /// <summary>选中项变化时调用（界面已防抖）；读文件要有超时，不能卡住（单个文件最多约 200ms）。</summary>
    Task<FilePreview> PreviewAsync(FileHit hit, CancellationToken cancellationToken);

    /// <summary>用默认程序打开（文件夹用资源管理器打开）。</summary>
    Task OpenAsync(string path, CancellationToken cancellationToken);

    /// <summary>打开所在文件夹并选中它。</summary>
    Task RevealAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// 最近打开过的文件和文件夹（PANE-30，issue 96，2026-12-02 设计定，任务 178）：文件窗口未输入时列出，启动器首页「最近文件」和它同一个来源。
    /// 来源是 Windows 的最近使用记录（当前用户 Recent 文件夹里的快捷方式，同资源管理器「最近使用的文件」），不需要 Everything。
    /// 按最近打开的时间从新到旧（<see cref="FileHit.Opened"/>），同一路径只出一次；目标已不存在的跳过；网络路径、可移动磁盘上的不探测是否存在，照常列出。
    /// <paramref name="category"/> 不是 All 时只给这一类；<see cref="FilePage.Total"/> 是这一类一共几个（最多 <paramref name="max"/>），
    /// <see cref="FilePage.Counts"/> 给每一类的个数（同搜索）。Windows 关闭了「显示最近打开的项目」时返回空页。
    /// 要快：解析结果按快捷方式的修改时间缓存，整次调用最多约 300 ms，超时返回已读到的部分；取消即放弃。默认实现返回空页（工程实现前的过渡）。
    /// </summary>
    Task<FilePage> RecentAsync(FileCategory category, int max, CancellationToken cancellationToken)
        => Task.FromResult(new FilePage([], 0, null));
}

/// <summary>Everything 没运行或版本不支持；Message 是给用户看的一句话。</summary>
public sealed class FileSearchUnavailableException(string message) : Exception(message);
