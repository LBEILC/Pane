// 应用库的假数据（设计负责人，2026-12-09，任务 196），照原型 prototype/app-library.html 的 APPS / PANE。
// 演示模式没有应用索引：这里给一份固定的应用表（带开始菜单文件夹），布局编辑复用服务的 AppLibraryLayoutEditor，规则和真实的一样。
// 不枚举真实应用、不写设置、不执行任何东西。
using Pane.Contracts;
using Pane.Services.Launcher;

namespace Pane.DesignData;

internal sealed class AppLibrarySample : IAppLibrary, ILauncherItemActions
{
    sealed record Entry(string Name, string Py, string Ab, string Glyph, string From, string To, string? Start = null);

    static readonly (string From, string To) Blue = ("#5aa9ff", "#2a6af2"), Green = ("#3ddc84", "#13a85a"), Red = ("#ff6b6b", "#d62d3a"),
        Orange = ("#ffb347", "#f07b1d"), Purple = ("#b993ff", "#7b4fe0"), Teal = ("#4fd1c5", "#1673c9"), Gray = ("#9aa3b5", "#5d6577"),
        Dark = ("#4a4f5c", "#1e2128"), Pink = ("#ff9ad5", "#e0569f"), Yellow = ("#ffd36b", "#f0a020"), Navy = ("#3ec1ff", "#0b3a66");

    static Entry E(string name, string py, string ab, string glyph, (string From, string To) c, string? start = null) => new(name, py, ab, glyph, c.From, c.To, start);

    static readonly Entry[] Apps =
    [
        E("微信", "weixin", "wx", "chat", Green), E("QQ", "", "", "chat", Blue), E("腾讯会议", "tengxunhuiyi", "txhy", "video", Blue), E("钉钉", "dingding", "dd", "chat", Teal),
        E("飞书", "feishu", "fs", "chat", Teal), E("网易云音乐", "wangyiyunyinyue", "wyyyy", "music", Red), E("QQ音乐", "", "", "music", Green), E("哔哩哔哩", "bilibili", "blbl", "video", Pink),
        E("Microsoft Edge", "", "edge", "globe", Teal), E("Google Chrome", "", "", "globe", Yellow), E("Firefox", "", "", "globe", Orange), E("Visual Studio Code", "", "vsc", "code", Blue),
        E("记事本", "jishiben", "jsb", "note", Blue), E("计算器", "jisuanqi", "jsq", "calc", Gray), E("画图", "huatu", "ht", "brush", Pink), E("截图工具", "jietugongju", "jtgj", "scissors", Purple),
        E("照片", "zhaopian", "zp", "image", Blue), E("设置", "shezhi", "sz", "gear", Gray), E("文件资源管理器", "wenjianziyuanguanliqi", "wjzyglq", "folder", Yellow), E("终端", "zhongduan", "zd", "terminal", Dark),
        E("Steam", "", "", "monitor", Navy), E("Everything", "", "", "search", Orange), E("7-Zip 文件管理器", "", "", "database", Dark), E("百度网盘", "baiduwangpan", "bdwp", "cloud", Blue),
        E("夸克网盘", "kuakewangpan", "kkwp", "cloud", Purple), E("迅雷", "xunlei", "xl", "download", Blue), E("有道翻译", "youdaofanyi", "ydfy", "translate", Red), E("Notion", "", "", "note", Dark),
        E("Obsidian", "", "", "doc", Purple), E("Figma", "", "", "palette", Pink), E("OBS Studio", "", "obs", "record", Dark), E("PotPlayer", "", "", "play", Yellow),
        E("Word", "", "", "doc", Blue), E("Excel", "", "", "doc", Green), E("PowerPoint", "", "ppt", "doc", Orange), E("Outlook", "", "", "mail", Blue), E("OneNote", "", "", "note", Purple),
        E("Photoshop", "", "ps", "image", Navy), E("Blender", "", "", "app", Orange), E("任务管理器", "renwuguanliqi", "rwglq", "pulse", Blue), E("注册表编辑器", "zhucebiaobianjiqi", "zcbbjq", "database", Gray),
        // 成套装进来的：开始菜单里有自己的文件夹，「按开始菜单整理」自动建成文件夹
        E("Python 3.12 (64-bit)", "", "py", "terminal", Navy, "Python 3.12"), E("IDLE (Python 3.12 64-bit)", "", "idle", "code", Navy, "Python 3.12"),
        E("Python 3.12 Module Docs (64-bit)", "", "", "doc", Navy, "Python 3.12"),
        E("Git Bash", "", "", "terminal", Orange, "Git"), E("Git GUI", "", "", "app", Orange, "Git"), E("Git CMD", "", "", "terminal", Orange, "Git"),
        E("Visual Studio 2022", "", "vs", "code", Purple, "Visual Studio 2022"), E("Developer Command Prompt for VS 2022", "", "", "terminal", Dark, "Visual Studio 2022"),
        E("Developer PowerShell for VS 2022", "", "", "terminal", Navy, "Visual Studio 2022"), E("Blend for Visual Studio 2022", "", "", "brush", Purple, "Visual Studio 2022"),
        E("数据库比较", "shujukubijiao", "sjkbj", "database", Gray, "Microsoft Office 工具"), E("电子表格比较", "dianzibiaogebijiao", "dzbgbj", "doc", Gray, "Microsoft Office 工具"),
        E("Office 语言首选项", "office yuyanshouxuanxiang", "", "translate", Gray, "Microsoft Office 工具"), E("Office 遥测日志", "office yaoceriz", "", "pulse", Gray, "Microsoft Office 工具"),
        E("WPS Office", "", "wps", "doc", Red, "WPS Office"), E("WPS 图片", "wps tupian", "", "image", Red, "WPS Office"), E("WPS 配置工具", "wps peizhigongju", "", "gear", Red, "WPS Office"),
        E("Node.js", "", "node", "terminal", Green, "Node.js"), E("Node.js command prompt", "", "", "terminal", Green, "Node.js"),
    ];

    // Pane 自己的能力（Id 同启动器的命令）
    static readonly (string Id, string Name, string Py, string Glyph)[] Commands =
    [
        ("command:clipboard", "剪贴板", "jiantieban", "clipboard"), ("command:memo", "备忘录", "beiwanglu", "note"), ("screenshot", "截图", "jietu", "scissors"),
        ("delay-screenshot", "延时截图", "yanshijietu", "timer"), ("record-screen", "录屏", "luping", "record"), ("recent-files", "最近文件", "zuijinwenjian", "history"),
        ("command:words", "分词", "fenci", "words"), ("command:translate", "翻译", "fanyi", "translate"), ("power:panel", "定时关机", "dingshiguanji", "timer"),
        ("rename", "批量重命名", "piliangchongmingming", "pencil"), ("command:settings", "Pane 设置", "pane shezhi", "gear"),
        ("system:lock", "锁屏", "suoping", "lock"), ("system:sleep", "睡眠", "shuimian", "moon"), ("system:restart", "重启", "chongqi", "restart"), ("system:shutdown", "关机", "guanji", "power"),
    ];

    readonly AppLibraryApp[] apps;
    readonly Dictionary<string, (string Py, string Ab)> names = [];
    AppLibraryLayoutEditor layout = new(null);
    AppLibrarySnapshot current;

    public AppLibrarySample()
    {
        var list = new List<AppLibraryApp>();
        for (int i = 0; i < Apps.Length; i++)
        {
            var a = Apps[i];
            var item = new LauncherItem("app:sample-" + i, LauncherItemKind.App, LauncherGroups.Applications, a.Name, null, new LauncherIcon(a.Glyph, null, a.From, a.To));
            list.Add(App(item, a.Py, a.Ab, a.Start));
        }
        foreach (var c in Commands)
            list.Add(App(new LauncherItem(c.Id, LauncherItemKind.Command, LauncherGroups.Commands, c.Name, "Pane", new LauncherIcon(c.Glyph)), c.Py, "", null));
        apps = [.. list.OrderBy(a => a.Letter == '#').ThenBy(a => a.SortKey, StringComparer.Ordinal)];
        Reset();
        current = layout.Snapshot(apps, true);
    }

    AppLibraryApp App(LauncherItem item, string py, string ab, string? start)
    {
        string key = (py.Length > 0 ? py : item.Title).ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        char letter = key.Length > 0 ? char.ToUpperInvariant(key[0]) : '#';
        names[item.Id] = (key, ab);
        return new(item, key, letter is >= 'A' and <= 'Z' ? letter : '#', start);
    }

    // 演示：注册表编辑器先隐藏着，「已隐藏 1 个应用」那一行有内容可看
    void Reset()
    {
        layout = new(null);
        layout.Reconcile(apps, true);
        layout.Hide(apps.First(a => a.Item.Title == "注册表编辑器").Item.Id, true);
    }

    public AppLibrarySnapshot Current => current;
    public event EventHandler? Changed;
    public void Refresh() { }

    void Publish()
    {
        current = layout.Snapshot(apps, true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // 名字、拼音、首字母都认（真实服务用启动器的 NameMatcher，这里粗略一点）
    public IReadOnlyList<AppLibraryApp> Search(string query)
    {
        var q = query.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        if (q.Length == 0) return [];
        return [.. apps.Where(a => !current.Hidden.Contains(a.Item.Id) && (a.Item.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
            || names[a.Item.Id].Py.StartsWith(q, StringComparison.Ordinal) || names[a.Item.Id].Ab.StartsWith(q, StringComparison.Ordinal)))];
    }

    public string CreateFolder(string name, IReadOnlyList<string> items, int index = -1) { var id = layout.Create(name, [.. items], index); Publish(); return id; }
    public void RenameFolder(string folderId, string name) { if (layout.Rename(folderId, name)) Publish(); }
    public void Dissolve(string folderId) { if (layout.Dissolve(folderId)) Publish(); }
    public void MoveToFolder(string appId, string folderId, int index = -1) { if (layout.MoveTo(appId, folderId, index)) Publish(); }
    public void MoveOut(string appId, int index = -1) { if (layout.MoveOut(appId, index)) Publish(); }
    public void Move(string id, int index) { if (layout.Move(id, index)) Publish(); }
    public void SetHidden(string appId, bool hidden) { if (layout.Hide(appId, hidden)) Publish(); }
    public void ResetLayout() { Reset(); Publish(); }

    // 操作列表：应用都有「以管理员身份运行、打开所在文件夹、复制路径、属性」，微信多一项卸载
    public Task<IReadOnlyList<LauncherItemAction>> GetActionsAsync(LauncherItem item, CancellationToken cancellationToken)
    {
        IReadOnlyList<LauncherItemAction> result = item.Kind != LauncherItemKind.App ? []
            : item.Title == "微信" ? [LauncherItemAction.RunAsAdmin, LauncherItemAction.OpenLocation, LauncherItemAction.CopyPath, LauncherItemAction.Properties, LauncherItemAction.Uninstall]
            : [LauncherItemAction.RunAsAdmin, LauncherItemAction.OpenLocation, LauncherItemAction.CopyPath, LauncherItemAction.Properties];
        return Task.FromResult(result);
    }

    public Task RunAsync(LauncherItem item, LauncherItemAction action, CancellationToken cancellationToken)
    {
        System.Diagnostics.Debug.WriteLine($"AppLibrary sample: {item.Id} {action}");
        return Task.CompletedTask;
    }
}
