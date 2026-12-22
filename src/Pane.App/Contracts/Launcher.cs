// 启动器：界面和搜索服务之间的接口。归设计负责人定义，工程照着实现真实服务。
// 界面开发期间用 DesignData/LauncherSampleSearch 的假数据。
namespace Pane.Contracts;

public enum LauncherItemKind { App, File, Folder, Command, Calculation, Web, Ai, Action, Note }   // Note：备忘录（123），界面自己打开窗口

/// <summary>标题里要高亮的一段（按 UTF-16 下标）。搜索命中时加粗加下划线。</summary>
public readonly record struct TextSpan(int Start, int Length);

/// <summary>
/// 图标。真实应用图标由服务给出处理好的位图路径（按 docs/design.md「应用图标的显示」做过遮罩）；
/// 没有位图时用 Lucide 图标名 <see cref="Glyph"/>；GradientFrom/To 只给界面假数据的彩色图块用。
/// </summary>
public sealed record LauncherIcon(string Glyph, string? ImagePath = null, string? GradientFrom = null, string? GradientTo = null);

/// <summary>
/// 一条结果。AI 类条目的 Id 写成 "ai:动作Id"（如 "ai:translate"），单轮提问是 "ai:ask"；界面据此打开 AI 结果卡片。
/// </summary>
public sealed record LauncherItem(
    string Id,
    LauncherItemKind Kind,
    string Group,                         // 稳定分组标识：使用 LauncherGroups；同组条目相邻给出
    string Title,
    string? Subtitle,
    LauncherIcon Icon,
    IReadOnlyList<TextSpan>? Highlights = null,
    string? Hotkey = null);               // 右侧显示的快捷键提示，例如 "Tab"、"Alt 1"

/// <param name="IsHome">输入为空时的「最近使用 / 已固定」，按图块显示。</param>
/// <param name="FileTotal">
/// 文件一共命中多少个（索引里的总数，不只是 Items 里给出的几个）。启动器只列前 3 个，
/// 超过 3 个时显示「在文件窗口里查看全部 N 个」。0 表示不知道，界面就按 Items 里的文件个数算。
/// 首页（IsHome）时是「最近文件」一共有多少个（PANE-30，任务 178）：多于首页列出的个数时界面加一行「在文件窗口中查看全部最近文件」。
/// </param>
/// <remarks>
/// 2026-10-29 新排法（docs/design.md「启动器排法与二级窗口」）：应用、命令排成格子（最多两行 14 个），
/// 常用文件 / 文件夹和文件排成列表，算式是卡片；AI 和网页搜索改由界面的「动作行」给出，服务不再返回 AI / 网页两组（返回了界面也忽略）。
/// </remarks>
/// <param name="Preferred">
/// 按使用频率排出来的首选项（PANE-22，issue 99，2026-12-01 设计定，任务 173）：同样的输入以前选得最多的那一项的 Id。
/// 它留在自己原来的组里、排在这一组最前面（原来单独一组「最佳结果」，2026-12-01 取消），界面没有算式时默认选中它。null = 没有。
/// </param>
public sealed record LauncherResult(IReadOnlyList<LauncherItem> Items, bool IsHome, int FileTotal = 0, string? Preferred = null);

public interface ILauncherSearch
{
    /// <summary>取消即放弃这次结果。空字符串返回首页图块。</summary>
    Task<LauncherResult> SearchAsync(string query, CancellationToken cancellationToken);

    /// <summary>
    /// 分批给结果（2026-10-30，026 补测：完整输入后约 140 ms 结果区才开始变化，慢于 uTools）。
    /// 界面每次按键都直接调用、不再防抖，新的一次会取消上一次。
    /// 本地来源（应用、命令、算式、常用文件）一齐好了就调用一次 <paramref name="partial"/>，不等文件搜索这类慢来源；
    /// 返回值仍是全部来源的完整结果（慢来源超时就不含它）。慢来源比本地来源先回来、或者没有慢来源时，可以不调用 partial。
    /// partial 可在任意线程调用，界面自己切回界面线程；取消之后不要再调用。默认实现不分批。
    /// </summary>
    Task<LauncherResult> SearchAsync(string query, Action<LauncherResult> partial, CancellationToken cancellationToken)
        => SearchAsync(query, cancellationToken);

    /// <summary>执行一项（打开应用 / 文件、运行命令、复制计算结果……）。AI 类条目由界面自己处理，不走这里。</summary>
    Task ExecuteAsync(LauncherItem item, CancellationToken cancellationToken);

    /// <summary>
    /// 以管理员身份执行（037，2026-11-01 设计加）：终端项和应用都支持，按 Ctrl+Shift+Enter 时调用，走系统 UAC，
    /// 用户在 UAC 里点「否」静默（错误码 1223）。其他项没有管理员方式，照常执行。
    /// </summary>
    Task ExecuteElevatedAsync(LauncherItem item, CancellationToken cancellationToken) => ExecuteAsync(item, cancellationToken);
}

/// <summary>
/// 按应用 id 打开（148，设计加，2026-11-26）：超级面板常用面板用。id 同 <c>LauncherItem.Id</c>（app:…，也就是 <see cref="AppIconInfo.Id"/>）。
/// 行为同启动器里 Enter 这个应用：记使用次数、在 <c>LauncherSettings.AdminApps</c> 里就提权（146），UAC 点「否」静默；
/// <c>LauncherSettings.SwitchToOpenWindow</c> 开着且应用在任务栏中已有窗口时还原并切换到该窗口（PANE-32，任务 180）。
/// 索引里找不到这个 id 时抛 <see cref="LauncherActionException"/>（消息给人看，如「找不到这个应用」）。
/// </summary>
public interface IAppLauncher
{
    Task LaunchAsync(string appId, CancellationToken cancellationToken);
}

/// <summary>
/// 终端命令（037）：输入以 > 开头时，SearchAsync 先给「在终端里运行」，后面跟最多 6 条补全（最近运行过的命令、PATH 里的程序名），
/// 补全项 Id 写成 "complete:&lt;完整命令&gt;"、Group 为 LauncherGroups.Completion；界面按 Tab 把它填进输入框，Enter 直接运行它（走 ExecuteAsync）。
/// 「在终端里运行」那一项 Group 为 LauncherGroups.Terminal、副标题是命令本身；输入只有 > 时给一条提示项，Id 写成 "terminal:hint"、Group 为 LauncherGroups.Terminal、
/// 标题「输入要在终端里运行的命令」，界面不执行它（2026-11-01 设计定）。系统设置和组件的 Group 为 LauncherGroups.Settings，界面排成列表。
/// </summary>
public interface ITerminalHistory
{
    /// <summary>清空记住的命令（设置 → 启动器 → 记住终端命令 旁的「清空」）。</summary>
    void Clear();
}

/// <summary>网页搜索建议（037）：只在用户用搜索关键字搜网页时调用（界面已防抖）；取不到、超时（1 秒）或站点不支持都返回空，不抛异常。</summary>
public interface IWebSuggestions
{
    /// <summary>最多 8 条，按站点给的顺序。不支持的站点（没有公开建议接口）直接返回空。</summary>
    Task<IReadOnlyList<string>> SuggestAsync(Pane.Settings.SearchEngine engine, string query, CancellationToken cancellationToken);
}

/// <summary>
/// 网页搜索历史（issue 39，2026-11-09 设计定）：用关键字搜网页时记下搜过的词，按站点分开（以 <c>UrlTemplate</c> 区分，改关键字不丢历史），只存本机。
/// 界面在关键字模式下混排：只输入了关键字时列最近的词；打字后历史里匹配的词在上（最多 3 条），站点的联想词在下。
/// 设置 → 启动器 →「记住网页搜索」关掉后不再记录，<see cref="Recent"/> 也返回空（已有记录保留，「清空」才删）。
/// 所有方法都在界面线程调用，不得阻塞（内存里查，写盘放后台）。
/// </summary>
public interface IWebSearchHistory
{
    /// <summary>
    /// 记一次搜索：去掉首尾空白；空白、以空白开头（照终端命令的规矩，前面加空格就不记）、超过 200 字的不记。
    /// 同一站点里不分大小写去重，重复的移到最前；每个站点最多 50 条，超出删最旧的。
    /// </summary>
    void Record(Pane.Settings.SearchEngine engine, string text);

    /// <summary>
    /// 最近的记录，新的在前。<paramref name="prefix"/> 为空时返回最近 <paramref name="max"/> 条；
    /// 否则返回包含它的（不分大小写），以它开头的排在前面，同类按时间新的在前；和 <paramref name="prefix"/> 完全相同的不返回。
    /// </summary>
    IReadOnlyList<string> Recent(Pane.Settings.SearchEngine engine, string prefix, int max);

    /// <summary>删掉一条（界面上按 Shift+Delete 或点行尾的 ×）。</summary>
    void Remove(Pane.Settings.SearchEngine engine, string text);

    /// <summary>清空全部站点的记录（设置里的「清空」）。</summary>
    void Clear();

    /// <summary>全部站点的记录总数，设置里显示用。</summary>
    int Count { get; }
}

/// <summary>引擎图标的种类：彩色原样显示；单色由界面按主题上色（有 <see cref="EngineIcon.Tint"/> 时用这个品牌色，深色主题下界面再提亮）。</summary>
public enum EngineIconKind { Color, Monochrome }

/// <summary>引擎图标：透明底 PNG（长边 128 px 以内，界面按实际笔画范围缩放）。</summary>
public sealed record EngineIcon(string Path, EngineIconKind Kind, string? Tint = null);

/// <summary>
/// 关键字搜网页时搜索框左边的「引擎徽章」用的图标（issue 43，2026-11-09 设计定，见 docs/design.md「网页搜索的引擎徽章」）。
/// 默认的五个站点按地址的域名对上内置图标（随程序发布，总是有）；用户自己加的站点运行时从网站取一次、缓存到本机。
/// 界面线程调用，不得阻塞。
/// </summary>
public interface IEngineIcons
{
    /// <summary>
    /// 有就立刻返回（内置的、已缓存的）；没有就返回 null，并在后台去取，取好了发 <see cref="Ready"/>。
    /// 取不到（网站没有图标、断网、格式不支持）返回 null，界面用首字兜底；失败结果也缓存一段时间，不反复联网。
    /// </summary>
    EngineIcon? TryGet(Pane.Settings.SearchEngine engine);

    /// <summary>某个站点的图标取好了，参数是它的 <c>UrlTemplate</c>。可能在后台线程触发。</summary>
    event EventHandler<string>? Ready;
}

/// <summary>
/// 启动器的附件（复制后 3 秒内呼出自动带入，或从剪贴板「交给启动器」）上的非 AI 动作。
/// 动作 Id：文件 open / reveal / copy-path；图片 save-image / copy-image；文字 web-search。
/// 附件就是剪贴板条目（<see cref="ClipEntry"/>）；带入附件不清空系统剪贴板。
/// </summary>
public interface ILauncherAttachmentActions
{
    Task RunAsync(string actionId, ClipEntry attachment, CancellationToken cancellationToken);
}

/// <summary>文件名索引的状态。设置页「启动器 → 文件搜索」显示它。Building：正在第一次列全盘，期间能搜到已经找到的部分。</summary>
public enum FileSearchState { Ready, Building, Unavailable }

public interface IFileSearchStatus
{
    FileSearchState State { get; }
    /// <summary>索引里有多少文件和文件夹；正在建时是已经找到的数量。</summary>
    int Items { get; }
    /// <summary>状态变化。可能在后台线程触发，界面自己切回 UI 线程。</summary>
    event EventHandler? Changed;
    /// <summary>读一次状态，并让索引马上跟进改动（打开启动器、设置页时调用）。</summary>
    Task RefreshAsync(CancellationToken cancellationToken);
    /// <summary>重新列一遍全盘（设置页按钮）；期间旧索引照常可搜。</summary>
    Task RebuildAsync(CancellationToken cancellationToken);
}

/// <summary>启动器分组的稳定标识；显示标题由界面资源提供。</summary>
public static class LauncherGroups
{
    public const string Applications = "applications";
    public const string Files = "files";
    public const string Commands = "commands";
    public const string Calculation = "calculation";
    public const string Ai = "ai";
    public const string Web = "web";
    public const string Settings = "settings";
    public const string Terminal = "terminal";
    public const string Recent = "recent";
    public const string Pinned = "pinned";
    public const string Completion = "completion";
    public const string Favorites = "favorites";
    public const string Images = "images";
    public const string Other = "other";
    public const string Actions = "actions";
    public const string Timer = "timer";   // 定时关机（058）：「30 分钟后关机」这类说法的结果，排在最前，列表样式
    // 直达（098，issue 52）：输入本身是网址或路径时的「打开网址 / 打开文件夹 / 打开文件」，排在最前（定时之后），列表样式
    public const string Direct = "direct";
    // 原来的「最佳结果」组（121，best）2026-12-01 删掉（PANE-22，issue 99，任务 173）：首选项留在原来的组里排第一，用 LauncherResult.Preferred 标出
    // 备忘录（123）：搜到的备忘录，最多 3 条，列表样式，Id 写成 "note:" + 备忘录 id
    public const string Notes = "notes";
    // 最近文件（PANE-30，issue 96，任务 178）：首页（空输入）在应用图块下方列出的最近打开过的文件和文件夹，列表样式。
    // 只在 LauncherSettings.HomeRecentFiles 开着时给；来源同 IFileSearch.RecentAsync（Windows 的最近使用记录），
    // 条目照文件结果的写法（Kind = File / Folder，Id = "file:" + 完整路径，副标题同文件结果），个数 = LauncherSettings.FileRows
    public const string RecentFiles = "recent-files";
}

/// <summary>
/// 搜索记忆（121，issue 69 / 86，2026-11-25 设计定）：记住「输入什么、选了哪个」，SearchAsync 据此把选过的排在各自组的最前面，
/// 选得最多的那一项写进 <see cref="LauncherResult.Preferred"/>（2026-12-01 起，PANE-22，任务 173；原来是单独的「最佳结果」组）。
/// 只存本机（不同步、不进数据导出）；<c>LauncherSettings.LearnSelections</c> 关掉时不记也不用。
/// 设置 → 启动器的「清空」调 <see cref="Clear"/>；条目「从最近使用中移除」「不在搜索中显示」时服务自己删掉这一项的记录。
/// </summary>
/// <summary>应用快捷键（122）的状态：注册成功、被别的程序或 Pane 自己的热键占用、应用找不到了、没生效（启动器能力停用或热键暂停）。</summary>
public enum AppHotkeyState { Active, Occupied, AppMissing, Off }

/// <summary>
/// 应用快捷键（122，issue 67 / 62，2026-11-25 设计定）：按 <c>LauncherSettings.AppHotkeys</c> 注册全局热键，按下就启动这个应用，已在运行就切到它的窗口。
/// 设置 → 快捷键 →「应用快捷键」组显示 <see cref="State"/>；状态变化时发 <see cref="Changed"/>（可能在后台线程触发）。
/// </summary>
public interface IAppHotkeys
{
    AppHotkeyState State(string appId);
    event EventHandler? Changed;
}

public interface ISearchMemory
{
    /// <summary>记了多少个不同的输入（设置里显示用）。</summary>
    int Count { get; }
    void Clear();
    /// <summary>
    /// 记一次文件 / 文件夹的选择（任务 125）：对话框搜索里选了一项、文件窗口里打开或为对话框选了一项时，界面调用。
    /// query 是当时输入框里的文字，path 是完整路径；记成和启动器文件结果同样的 Id（<c>file:</c> + 路径），启动器的「最佳结果」也认。
    /// 规范化、不记的情况同启动器（空输入、LearnSelections 关着）。之后同样的输入搜文件时，选过的排最前。
    /// </summary>
    void RecordFile(string query, string path);
}

/// <summary>
/// 启动器结果的附加操作（050，issue 10）。顺序就是菜单里的顺序。
/// RemoveFromApps（057，issue 19）：只给单独添加的便携程序和记住的程序，从 LauncherSettings.Portable 里去掉（不删文件），之后重建索引；
/// 文件夹扫描出来的、安装的软件都不给。
/// </summary>
public enum LauncherItemAction { NewWindow, RunAsAdmin, OpenLocation, CopyFile, CopyPath, Properties, Uninstall, RemoveFromApps, EditAliases, RemoveFromRecent, HideFromSearch }
// NewWindow（设计加，2026-12-02，PANE-32，issue 106，任务 180）：「打开新窗口」。只给应用（LauncherItemKind.App），
// 且只在 LauncherSettings.SwitchToOpenWindow 开着、这个应用在任务栏中已有窗口时给（关着时「打开」本来就是新开，不重复）；
// RunAsync 照原来的「打开」启动一个新的（不找已有窗口），同样记使用次数、记搜索记忆，在 AdminApps 里就提权。界面把它排在「打开」正下方。
// CopyFile（设计加，2026-12-02，PANE-31，issue 105，任务 179）：「复制文件 / 复制文件夹」。界面自己给文件、文件夹行加上（排在 CopyPath 前面）、
// 自己执行（ISelectionActions.CopyFilesAsync），服务的 GetActionsAsync 不用给，RunAsync 也不会收到。
// EditAliases 由界面打开编辑，不传给 RunAsync；仅对已索引应用提供。
// RemoveFromRecent（设计加，2026-11-09，用户要求）：「从最近使用中移除」。只对有使用记录的应用提供（首页「最近使用」里的、搜索里用过的都算）；
// RunAsync 删掉这个应用的使用记录（次数和最近使用时间），它就不再出现在「最近使用」里，搜索排序也不再因用过而靠前。
// HideFromSearch（设计加，2026-11-13，issue 49，任务 098）：「不在搜索中显示」。给应用、命令、系统设置项（LauncherGroups.Settings），
// 放在列表末尾；文件、文件夹、直达项、定时项不给。RunAsync 把 Id 加进 LauncherSettings.HiddenItems，之后搜索和首页「最近使用」都不再出现它；
// 已固定（Favorites）的照常显示在「已固定」里，不受影响。恢复走 ILauncherHiddenItems.Unhide（设置 → 启动器 →「已隐藏」）。
// 不动「已固定」，不动应用本身和索引；记录是 launcher-usage.json 里的那一条，删除后照常写盘。

/// <summary>应用的搜索别名（078）。appId 就是应用行的 LauncherItem.Id。</summary>
public interface IAppAliases
{
    /// <summary>某个应用的别名，没有就返回空列表。</summary>
    IReadOnlyList<string> Get(string appId);
    /// <summary>
    /// 设置别名，传空列表就是清除。去掉首尾空白、空项，不区分大小写去重并保留首次写法。
    /// 去重后超过 8 个、单个超过 32 个字符或含空白字符时抛 ArgumentException。
    /// 保存后下一次搜索立即生效。
    /// </summary>
    void Set(string appId, IReadOnlyList<string> aliases);
    /// <summary>按应用名排序；失去索引的应用使用保存时的名字，Missing=true。</summary>
    IReadOnlyList<AppAliasInfo> All();
    /// <summary>别名或索引重建后的名字、图标、存在状态变化；可能在后台线程触发。</summary>
    event EventHandler? Changed;
}
/// <param name="IconPath">和 IAppIconCatalog 给的图标相同；没有则为 null。</param>
public sealed record AppAliasInfo(string AppId, string Name, string? IconPath, IReadOnlyList<string> Aliases, bool Missing);

/// <summary>便携软件某一项的扫描状态（057）。</summary>
public enum PortableScanState { Scanning, Ready, Missing }

/// <param name="Programs">文件夹：扫到几个程序（去掉辅助程序和与已安装软件重复的之后）；程序：1。Scanning / Missing 时为 0。</param>
public sealed record PortableStatus(PortableScanState State, int Programs);

/// <summary>
/// 设置页「便携软件」每一行的副标题用（057）。键是 PortableEntry.Path（不分大小写）。
/// 索引重建完成、文件夹或程序被删时触发 Changed（可在后台线程，界面自己切回）；没扫过的路径返回 Scanning。
/// </summary>
public interface IPortableAppsStatus
{
    PortableStatus Get(string path);
    event EventHandler? Changed;
}

/// <summary>
/// 右键 / Ctrl+K 菜单的数据。LauncherSearch 和 DesignData/LauncherSampleSearch 都实现它。
/// </summary>
public interface ILauncherItemActions
{
    /// <summary>
    /// 这一项能用哪些附加操作，按枚举顺序给出，「打开」不在里面（界面自己放在第一项）。
    /// 可以稍慢（解析快捷方式、读卸载登记），在后台线程做，界面最多等 300 ms，超时就不弹菜单；取消即放弃。
    /// 不支持的项不要给，例如商店应用没有「以管理员身份运行」「打开所在位置」。
    /// </summary>
    Task<IReadOnlyList<LauncherItemAction>> GetActionsAsync(LauncherItem item, CancellationToken cancellationToken);

    /// <summary>
    /// 执行一项。失败抛 LauncherActionException（Message 是给用户看的一句话，进资源）；UAC 里点「否」静默返回（1223）。
    /// RunAsAdmin 和 ExecuteElevatedAsync 走同一个实现。
    /// </summary>
    Task RunAsync(LauncherItem item, LauncherItemAction action, CancellationToken cancellationToken);
}

public sealed class LauncherActionException(string message) : Exception(message);

/// <summary>
/// 已隐藏的搜索条目（098，issue 49）：设置 → 启动器 →「已隐藏」列表用。由 LauncherSearch 实现。
/// 界面线程调用，不得阻塞（只查内存里的索引快照）。
/// </summary>
public interface ILauncherHiddenItems
{
    /// <summary>
    /// 按隐藏的先后顺序（先隐藏的在前）给出每一项：Title、Icon 和搜索结果里一样；
    /// 索引里已经找不到的（软件卸载了）也要给，Title 用记下的名字，Icon 用对应类型的默认 Glyph，Subtitle 给 null。
    /// </summary>
    IReadOnlyList<LauncherItem> List();

    /// <summary>取消隐藏：从 HiddenItems 里去掉并写盘；不存在的 Id 什么也不做。</summary>
    void Unhide(string id);
}
