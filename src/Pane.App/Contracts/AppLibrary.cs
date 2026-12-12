// 应用库（2026-12-09，issue 108，任务 196）：界面和应用库服务之间的接口。归设计负责人定义，工程照着实现。
// 交互见 docs/design.md「应用库」，原型 prototype/app-library.html。打开应用、操作列表复用启动器的
// ILauncherSearch.ExecuteAsync / ExecuteElevatedAsync 和 ILauncherItemActions（条目就是启动器里的同一个 LauncherItem）。
namespace Pane.Contracts;

/// <summary>
/// 应用库里的一个应用。Item 和启动器搜索结果里的应用条目一样（Id 是 app:…，Icon 带 ImagePath）；
/// Pane 自己的能力也用这个类型，Item.Kind 是 Command、Id 和启动器里的命令一致（command:memo、screenshot……）。
/// SortKey：排序用，中文是拼音全拼小写，英文原样小写。Letter：分段字母 'A'～'Z'，数字和符号是 '#'。
/// StartMenuFolder：开始菜单里所在的子文件夹名（「Microsoft Office」），直接在「程序」下面的是 null，商店应用按 AppsFolder 的分组给，没有就 null。
/// </summary>
public sealed record AppLibraryApp(LauncherItem Item, string SortKey, char Letter, string? StartMenuFolder);

/// <summary>
/// 文件夹。Id 是 "folder:" 加 8 位随机字符，Pane 能力的文件夹固定是 <see cref="AppLibraryIds.PaneFolder"/>。
/// Items：里面的应用 Id，按文件夹内的顺序。Auto：按开始菜单自动建的、用户还没动过（改名、拖进拖出都算动过）。
/// </summary>
public sealed record AppLibraryFolder(string Id, string Name, IReadOnlyList<string> Items, bool Auto);

/// <summary>
/// 应用库当前的样子。Apps：全部应用（含 Pane 能力、含已隐藏的），按 SortKey 排好。Folders：全部文件夹。
/// Order：自定义排列时顶层的顺序（不在任何文件夹里的应用 Id + 文件夹 Id）；按字母排列由界面按 SortKey 自己排，不看 Order。
/// Hidden：在应用库中隐藏的应用 Id。Ready：索引第一次建好之前是 false，界面显示加载态。
/// </summary>
public sealed record AppLibrarySnapshot(
    IReadOnlyList<AppLibraryApp> Apps,
    IReadOnlyList<AppLibraryFolder> Folders,
    IReadOnlyList<string> Order,
    IReadOnlySet<string> Hidden,
    bool Ready);

public static class AppLibraryIds
{
    public const string PaneFolder = "folder:pane";
}

/// <summary>
/// 应用库服务。界面线程调用，所有方法都不得阻塞（只动内存里的快照，写盘在后台防抖）。
/// 布局（文件夹、顺序、隐藏）存在 AppLibrarySettings.Layout，跟着设置同步；另一台电脑上没有的应用 Id 原样保留、不显示。
/// 编辑方法传入不存在的 Id 时什么也不做；改完立即更新 Current 并触发 Changed。
/// </summary>
public interface IAppLibrary
{
    AppLibrarySnapshot Current { get; }

    /// <summary>索引更新、布局改变后触发，任意线程；界面自己切回界面线程并保留滚动位置。</summary>
    event EventHandler? Changed;

    /// <summary>面板打开时调用：索引还没有就开始建，有就在后台增量刷新（新装 / 卸载的应用），立刻返回。</summary>
    void Refresh();

    /// <summary>按名字、拼音、首字母、启动器搜索别名查，规则同启动器（NameMatcher）；含文件夹里的、不含已隐藏的。只查内存。</summary>
    IReadOnlyList<AppLibraryApp> Search(string query);

    /// <summary>用 items（至少 2 个，可以来自别的文件夹）新建文件夹，放在顶层 index 处（-1 = 第一个应用原来的位置），返回新 Id。</summary>
    string CreateFolder(string name, IReadOnlyList<string> items, int index = -1);
    void RenameFolder(string folderId, string name);
    /// <summary>解散：应用按原顺序放回文件夹原来的位置。Pane 文件夹不能解散。</summary>
    void Dissolve(string folderId);
    /// <summary>放进文件夹（从顶层或别的文件夹），index = -1 放最后。原文件夹只剩一个应用时自动解散（Pane 文件夹除外）。</summary>
    void MoveToFolder(string appId, string folderId, int index = -1);
    /// <summary>移出文件夹，放到顶层 index 处（-1 = 文件夹后面）。同上，只剩一个时自动解散。</summary>
    void MoveOut(string appId, int index = -1);
    /// <summary>改顺序：id 在顶层就改顶层 Order，在文件夹里就改文件夹内的顺序。</summary>
    void Move(string id, int index);
    void SetHidden(string appId, bool hidden);
    /// <summary>清掉自定义顺序、文件夹和隐藏，按开始菜单重新自动整理。</summary>
    void ResetLayout();
}
