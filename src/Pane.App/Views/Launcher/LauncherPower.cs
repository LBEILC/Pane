using Pane.Contracts;
using Pane.Localization;

namespace Pane.Views.Launcher;

// 电源一组（PANE-50，issue 108，2026-12-09 设计定，docs/design.md「电源一组」）：
// 搜到任何一条电源命令（锁屏、睡眠、重启、关机、注销、休眠），或者输入「电源」「power」时，
// 不再把命中的那一两条混在应用格子里，而是单独一组「电源」，一行格子把全部电源动作按固定顺序列出来，
// 最后一格是「定时关机…」（定时关机能力开着时）。没搜到的那几条由界面补上，执行照常走服务（Id 都是 command:xxx）。
// 这一组的立即动作（锁屏、睡眠、重启、关机、注销、休眠）一律按两次才执行（2026-12-09 用户定），见 LauncherView.NeedsConfirm。
internal static class LauncherPower
{
    public const string Hibernate = "command:hibernate";
    public const string Panel = "power:panel";

    // 固定顺序：先锁屏、睡眠这两个醒来 / 解锁就回来的，再重启、关机，注销放后面；休眠只在搜到时出现（多数电脑没开休眠，界面不知道开没开）
    static readonly (string Id, string Glyph)[] Order =
        [("command:lock", "lock"), ("command:sleep", "moon"), ("command:restart", "restart"), ("command:shutdown", "power"), ("command:logoff", "logout")];

    // 只输入这几个词也出电源组（整词，不按前缀：「po」「pow」还要留给 PowerShell、PowerPoint）
    static readonly string[] Words = ["电源", "電源", "power", "dianyuan"]; // 不翻译：搜索词

    /// <summary>立即执行的电源命令（不含「定时关机…」）；启动器里这些都要按两次。</summary>
    public static bool IsPower(LauncherItem item) =>
        item.Kind == LauncherItemKind.Command && (item.Id == Hibernate || Array.Exists(Order, o => o.Id == item.Id));

    static string Title(string id) => id switch
    {
        "command:lock" => Strings.Launcher_CommandLock,
        "command:sleep" => Strings.Launcher_CommandSleep,
        "command:restart" => Strings.Launcher_CommandRestart,
        "command:shutdown" => Strings.Launcher_CommandShutdown,
        _ => Strings.Launcher_CommandLogoff,
    };

    /// <summary>这次要画的电源格子；空表示这次不出电源组（命中的电源命令照旧留在应用格子里）。</summary>
    /// <param name="timer">定时关机能力开着：末尾加「定时关机…」。</param>
    public static List<LauncherItem> Row(IReadOnlyList<LauncherItem> items, string query, bool timer)
    {
        var hits = items.Where(IsPower).ToList();
        bool word = Words.Contains(query.ToLowerInvariant());
        // 只打了一个英文字母（「s」）时搜到的电源命令不拉出整组，免得一个字母就冒出一整行
        if (!word && (hits.Count == 0 || query.Length < 2 && query.All(char.IsAscii))) return [];
        var row = Order.Select(o => hits.FirstOrDefault(h => h.Id == o.Id)
            ?? new LauncherItem(o.Id, LauncherItemKind.Command, LauncherGroups.Commands, Title(o.Id), Strings.Launcher_CommandSubtitle, new(o.Glyph))).ToList();
        if (hits.FirstOrDefault(h => h.Id == Hibernate) is { } hibernate) row.Add(hibernate);
        if (timer)
            row.Add(items.FirstOrDefault(i => i.Id == Panel)
                ?? new LauncherItem(Panel, LauncherItemKind.Command, LauncherGroups.Timer, Strings.PowerTimer_PanelTitle, Strings.PowerTimer_PanelSubtitle, new("timer")));
        return row;
    }
}
