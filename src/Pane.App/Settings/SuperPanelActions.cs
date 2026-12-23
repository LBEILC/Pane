// 超级面板功能自定义（设计负责人定义，184，PANE-41，2026-12-03 用户拍板）：动作 Id 写法、自定义动作、按程序规则。
// 设计说明见 docs/specs/184-超级面板功能自定义.md 与 docs/design.md「超级面板功能自定义」。
// 种类、场景、规则模式都存字符串、不用枚举：以后加新种类时，老版本读到认不出的值只会跳过这一条，不会让整个设置文件读不出来（同步过来的也一样）。
namespace Pane.Settings;

/// <summary>
/// 超级面板动作的 Id 写法（三个场景、程序规则共用）：
/// <list type="bullet">
/// <item>"ai:&lt;Id&gt;"：「设置 → AI」的预设动作（<c>Ai.Actions</c>，共用一个池子）；只能放在选中文字场景。</item>
/// <item>"custom:&lt;Id&gt;"：<see cref="SuperPanelSettings.CustomActions"/> 里的自定义动作；放在哪个场景由它的 <see cref="SuperCustomAction.Scenes"/> 限定。</item>
/// <item>其余是内置动作（下面的常量），各自能放的场景见 <see cref="ScenesOf"/>。</item>
/// </list>
/// 认不出的 Id（动作被删了、新版本才有的内置动作）一律跳过，不报错。
/// </summary>
public static class SuperActionIds
{
    public const string AiPrefix="ai:", CustomPrefix="custom:";
    // 选中文字
    public const string Search="search", Copy="copy", TranslateWindow="translate_window", Ask="ask", Words="words", Json="json";
    // 选中文件
    public const string Rename="rename", CopyFiles="copy_files", CopyPath="copy_path", CopyName="copy_name";
    // 常用面板（memo 也能放在选中文字：用选中的文字新建一条备忘录；常用面板里叫「新建备忘录」）
    // MemoOpen：「打开备忘录」，只打开窗口、不新建（198，2026-12-10）
    public const string Clipboard="clipboard", Screenshot="screenshot", Memo="memo", MemoOpen="memo_open", Files="files", Launcher="launcher";

    public static readonly string[] TextBuiltins=[Search,Copy,TranslateWindow,Ask,Words,Json,Memo];
    public static readonly string[] FileBuiltins=[Rename,CopyFiles,CopyPath,CopyName];
    public static readonly string[] HomeBuiltins=[Clipboard,Screenshot,MemoOpen,Memo,Files,Launcher];

    /// <summary>内置动作能放的场景；不是内置动作返回 None。</summary>
    public static SuperScene ScenesOf(string id)=>
        (TextBuiltins.Contains(id)?SuperScene.Text:SuperScene.None)|(FileBuiltins.Contains(id)?SuperScene.File:SuperScene.None)|(HomeBuiltins.Contains(id)?SuperScene.Home:SuperScene.None);

    /// <summary>内置动作要哪个能力开着（停用的能力，它的动作在面板里不出现、设置里变灰）；没有要求返回 null。AI 动作要 AI 能力开着且 AI 总开关开着。</summary>
    public static string? ModuleOf(string id)=>id switch
    {
        TranslateWindow => Pane.Contracts.ModuleIds.Translation,   // 2026-12-09 起归「翻译」能力（任务 196）
        Ask => Pane.Contracts.ModuleIds.Ai,
        Words => Pane.Contracts.ModuleIds.Words,
        Json => Pane.Contracts.ModuleIds.Json,
        Memo or MemoOpen => Pane.Contracts.ModuleIds.Memo,
        Rename => Pane.Contracts.ModuleIds.Rename,
        Clipboard => Pane.Contracts.ModuleIds.Clipboard,
        Screenshot => Pane.Contracts.ModuleIds.Screenshot,
        Files or Launcher => Pane.Contracts.ModuleIds.Launcher,
        AiPrefix+"translate" => Pane.Contracts.ModuleIds.Translation,
        _ when id.StartsWith(AiPrefix,StringComparison.Ordinal) => Pane.Contracts.ModuleIds.Ai,
        _ => null,
    };
}

/// <summary>超级面板的三个场景（位标志，只在内存里用；存盘用 <see cref="SuperCustomAction.SceneNames"/> 的字符串）。</summary>
[Flags] public enum SuperScene { None=0, Text=1, File=2, Home=4 }

/// <summary>
/// 自定义动作（184，设计加）。Id：8 位小写十六进制，生成后不变；引用时写 "custom:" + Id。
/// <para><see cref="Kind"/>：<see cref="SendKeys"/> = 发快捷键（<see cref="Keys"/> 依次按下，1～4 个组合键）；<see cref="Open"/> = 打开 <see cref="Target"/>（程序、文件、文件夹或网址），
/// 程序可带 <see cref="Arguments"/>。认不出的种类整条跳过。</para>
/// <para>模板变量（工程阶段 B 实现，规则见任务 184「OpenTarget 模板」）：{text} 选中的文字，{url_text} 网址编码后的选中文字，{path} 选中的第一个文件（或选中文字本身是存在的路径），
/// {paths} 选中的全部文件（只能单独作为一个参数）。变量只能用在 http / https 网址和 <see cref="Arguments"/> 里；程序、文件、文件夹的路径本身不能带变量（不让选中的文字决定打开哪个程序）。</para>
/// </summary>
/// <param name="Name">面板和设置里显示的名字，1～12 字。</param>
/// <param name="Glyph">图标名（<c>PaneIcon</c> 图形表里的，如 "keyboard"、"globe"、"folder"、"terminal"）；认不出时界面按种类给默认图标。</param>
public sealed record SuperCustomAction(string Id, string Name, string Glyph, string Kind)
{
    public const string SendKeys="keys", Open="open";
    public const int MaxName=12, MaxKeys=4, MaxTarget=2048;

    public const int MaxIconBytes = 4 * 1024 * 1024, MaxIconSide = 4096;
    public static IReadOnlyList<string> IconExtensions { get; } = [".png", ".jpg", ".jpeg", ".bmp", ".ico"];

    string? iconPath;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? IconPath { get => iconPath; init => iconPath = NormalizeIconPath(value); }

    // 只保留本机盘符路径；同步过来的合法路径可以暂时不存在。
    public static string? NormalizeIconPath(string? value)
    {
        var path = value?.Trim();
        if (path is not { Length: >= 3 and <= MaxTarget } || !char.IsAsciiLetter(path[0]) || path[1] != ':'
            || path[2] is not ('\\' or '/') || path.Contains('\0')
            || !IconExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    Hotkey[] keys=[];
    /// <summary>发快捷键：依次按下的组合键（同鼠标手势的「快捷键」，允许单键）。</summary>
    public Hotkey[] Keys { get=>keys; init=>keys=value??[]; }
    /// <summary>打开：程序 / 文件 / 文件夹的完整路径，或 http / https 网址（网址里可带模板变量）。</summary>
    public string? Target { get; init; }
    /// <summary>打开程序时的参数（可带模板变量）；目标不是程序时不用。</summary>
    public string? Arguments { get; init; }

    string[]? scenes;
    /// <summary>能放的场景："text" / "file" / "home"，可多选；null 或空 = 按种类和模板推断（<see cref="Scenes"/>）。认不出的值跳过。</summary>
    public string[]? SceneNames { get=>scenes; init=>scenes=value; }

    /// <summary>能放的场景（推断规则：用了 {path} / {paths} → 选中文件；用了 {text} / {url_text} → 选中文字；发快捷键 → 选中文字 + 常用面板；其余打开 → 常用面板）。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public SuperScene Scenes
    {
        get
        {
            var s=SuperScene.None;
            foreach(var n in scenes??[])s|=n switch{"text"=>SuperScene.Text,"file"=>SuperScene.File,"home"=>SuperScene.Home,_=>SuperScene.None};
            if(s!=SuperScene.None)return s;
            if(Kind==SendKeys)return SuperScene.Text|SuperScene.Home;
            var t=(Target??"")+" "+(Arguments??"");
            if(t.Contains("{path}",StringComparison.Ordinal)||t.Contains("{paths}",StringComparison.Ordinal))return SuperScene.File;
            if(t.Contains("{text}",StringComparison.Ordinal)||t.Contains("{url_text}",StringComparison.Ordinal))return SuperScene.Text;
            return SuperScene.Home;
        }
    }
    public static string[] NamesOf(SuperScene s)=>[.. new[]{(SuperScene.Text,"text"),(SuperScene.File,"file"),(SuperScene.Home,"home")}.Where(p=>s.HasFlag(p.Item1)).Select(p=>p.Item2)];

    /// <summary>这一条能不能用：种类认得、名字不空、发快捷键至少一个组合键、打开有目标。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsValid =>
        !string.IsNullOrWhiteSpace(Id)&&!string.IsNullOrWhiteSpace(Name)&&(Kind==SendKeys?keys.Length is >0 and <=MaxKeys:Kind==Open&&!string.IsNullOrWhiteSpace(Target));
}

/// <summary>
/// 按前台程序的规则（184，设计加）。<see cref="Program"/> 是完整路径（选择框选的），匹配见 <see cref="SuperPanelSettings.RuleFor"/>。
/// <see cref="Mode"/>：<see cref="Disable"/> = 在这个程序里不触发超级面板（同老的「在以下程序中不触发」）；
/// <see cref="Prepend"/> = 照常触发，并把 <see cref="Actions"/>（至多 4 个，动作 Id）排在当前场景列表的最前面，放不进这个场景的跳过、超出上限挤掉通用列表的末尾。
/// 认不出的模式当「追加」处理里的无效条目跳过（不会误停用）。
/// </summary>
public sealed record SuperProgramRule(string Program, string Mode)
{
    public const string Disable="disable", Prepend="prepend";
    string[] actions=[];
    public string[] Actions { get=>actions; init=>actions=value??[]; }
}
