using Pane.Settings;

namespace Pane.Views.Launcher;

// 启动器结果板块的折叠判定（PANE-23 定折叠，PANE-45 / issue 115 加「临时自动展开」，docs/design.md「启动器结果板块」）。
// 纯逻辑，不碰界面，单元测试直接链接这个文件。
internal static class LauncherFold
{
    // 会被临时展开的板块：主结果后面那几组。应用、系统设置是主结果本身，用户折叠了就照折叠（不然折叠应用等于没用）
    public static bool AutoExpandable(string key) => key is LauncherSectionKeys.Actions or LauncherSectionKeys.Files or LauncherSectionKeys.Notes;

    // 上面有没有「主结果」：直达、定时、算式、应用、系统设置里，有一组真的画出了结果行（显示状态且有项）。
    // 折叠、隐藏、0 项的都不算；动作行不算（任何输入都有，它不说明搜到了东西）
    public static bool HasPrimaryResults(IEnumerable<(LauncherSectionMode Mode, int Count)> primaries) =>
        primaries.Any(p => p.Mode == LauncherSectionMode.Shown && p.Count > 0);

    // 板块这次怎么画：
    // 1. 隐藏永远隐藏（服务也不查，自动展开不管它）；
    // 2. 这次打开期间点过组名的照点的（userFolded：true = 折叠，null = 没点过）——用户亲手折叠的不被自动展开盖掉；
    // 3. 设置为折叠、上面没有主结果、又是可自动展开的板块：这次临时按展开画。不写回设置，下次呼出或换个有主结果的词就恢复折叠。
    public static LauncherSectionMode Effective(string key, LauncherSectionMode setting, bool? userFolded, bool noPrimaryResults)
    {
        if (setting == LauncherSectionMode.Hidden) return setting;
        if (userFolded is { } folded) return folded ? LauncherSectionMode.Collapsed : LauncherSectionMode.Shown;
        if (setting == LauncherSectionMode.Collapsed && noPrimaryResults && AutoExpandable(key)) return LauncherSectionMode.Shown;
        return setting;
    }
}
