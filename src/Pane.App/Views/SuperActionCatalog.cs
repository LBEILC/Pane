// 超级面板动作目录（设计负责人，184，PANE-41）：把动作 Id（见 Settings/SuperPanelActions.cs 的 SuperActionIds）换成名字、图标、能放的场景。
// 设置页（SettingsView.Super.cs）和面板（SuperView）共用，原型对照 prototype/ui/super.js 的 SP_BUILTINS 与 settings.js 的 spCatalog。
using Pane.Localization;
using Pane.Settings;
using Ids = Pane.Settings.SuperActionIds;

namespace Pane.Views;

/// <summary>一个动作的显示信息。Kind："ai" / "builtin" / "keys" / "open"。Custom 只在自定义动作时有值，Ai 只在 AI 动作时有值。</summary>
public sealed record SuperActionInfo(string Id, string Name, string Glyph, string Kind, SuperScene Scenes, string? Module)
{
    public SuperCustomAction? Custom { get; init; }
    public AiActionSettings? Ai { get; init; }
    public string? IconPath => Custom?.IconPath;
    public bool IsAi => Kind == "ai";
}

internal static class SuperActionCatalog
{
    /// <summary>内置动作的名字；同一个 Id 在不同场景可能叫法不同（memo：选中文字时「备忘录」= 用选中的文字新建，常用面板「新建备忘录」；memo_open：常用面板「打开备忘录」，198）。</summary>
    public static string BuiltinName(string id, SuperScene scene) => id switch
    {
        Ids.Search => Strings.Common_Search,
        Ids.Copy => Strings.Common_Copy,
        Ids.TranslateWindow => Strings.SuperPanel_TranslateWindow,
        Ids.Ask => Strings.Launcher_AskAi,
        Ids.Words => Strings.Words_Open,
        Ids.Json => Strings.Json_ShortName,
        Ids.Memo => scene == SuperScene.Text ? Strings.Memo_Title : Strings.SuperPanel_NewMemo,
        Ids.MemoOpen => Strings.Memo_OpenTitle,
        Ids.Rename => Strings.Common_Rename,
        Ids.CopyFiles => Strings.Common_CopyFile,
        Ids.CopyPath => Strings.Common_CopyPath,
        Ids.CopyName => Strings.SuperPanel_CopyName,
        Ids.Clipboard => Strings.Common_Clipboard,
        Ids.Screenshot => Strings.Screenshot_Title,
        Ids.Files => Strings.SuperPanel_FileSearch,
        Ids.Launcher => Strings.Common_Launcher,
        _ => id,
    };

    /// <summary>设置页列表里内置动作的说明（一句话说清点了会怎样）。</summary>
    public static string BuiltinDescription(string id, SuperScene scene) => id switch
    {
        Ids.Search => Strings.Settings_Super_BuiltinSearch,
        Ids.Copy => Strings.Settings_Super_BuiltinCopy,
        Ids.TranslateWindow => Strings.Settings_Super_BuiltinTranslateWindow,
        Ids.Ask => Strings.Settings_Super_BuiltinAsk,
        Ids.Words => Strings.Settings_Super_BuiltinWords,
        Ids.Json => Strings.Settings_Super_BuiltinJson,
        Ids.Memo => scene == SuperScene.Text ? Strings.Settings_Super_BuiltinMemoText : Strings.Settings_Super_BuiltinMemo,
        Ids.MemoOpen => Strings.Settings_Super_BuiltinMemoOpen,
        Ids.Rename => Strings.Settings_Super_BuiltinRename,
        Ids.CopyFiles => Strings.Settings_Super_BuiltinCopyFiles,
        Ids.CopyPath => Strings.Settings_Super_BuiltinCopyPath,
        Ids.CopyName => Strings.Settings_Super_BuiltinCopyName,
        _ => Strings.Settings_Super_BuiltinTool,
    };

    public static string BuiltinGlyph(string id) => id switch
    {
        Ids.Search => "globe",
        Ids.Copy => "clipboard",
        Ids.TranslateWindow => "external",
        Ids.Ask => "ai",
        Ids.Words => "words",
        Ids.Json => "braces",
        Ids.Memo => "note-new",
        Ids.MemoOpen => "note",
        Ids.Rename => "pencil",
        Ids.CopyFiles => "copy",
        Ids.CopyPath => "link",
        Ids.CopyName => "file-name",
        Ids.Clipboard => "clipboard",
        Ids.Screenshot => "scissors",
        Ids.Files => "folder",
        Ids.Launcher => "search",
        _ => "app",
    };

    /// <summary>自定义动作的默认图标：发快捷键 keyboard；打开网址 globe；文件夹 folder；其余 external。</summary>
    public static string CustomGlyph(SuperCustomAction a) =>
        !string.IsNullOrWhiteSpace(a.Glyph) && Controls.LucideIcons.Data.ContainsKey(a.Glyph) ? a.Glyph
        : a.Kind == SuperCustomAction.SendKeys ? "keyboard"
        : (a.Target ?? "").StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "globe"
        : !Path.HasExtension(a.Target ?? "") ? "folder" : "external";

    /// <summary>自定义动作在设置页列表里的副标题：发快捷键写组合键，打开写目标。</summary>
    public static string CustomDetail(SuperCustomAction a) => a.Kind == SuperCustomAction.SendKeys
        ? string.Format(Strings.Settings_Super_CustomKeysDetail, string.Join(" → ", a.Keys.Select(HotkeyText)))
        : string.Format(Strings.Settings_Super_CustomOpenDetail, a.Target ?? "");

    /// <summary>组合键写成文字（设置页副标题用，界面上的按键提示仍用键帽）：Ctrl+Shift+P。</summary>
    public static string HotkeyText(Hotkey k) => Controls.HotkeyBox.Text(k);

    /// <summary>
    /// 把 Id 换成显示信息；认不出、或放不进 <paramref name="scene"/> 的返回 null（scene 为 None 时不按场景筛）。
    /// AI 动作只能放在选中文字场景。
    /// </summary>
    public static SuperActionInfo? Resolve(string id, PaneSettings s, SuperScene scene)
    {
        if (string.IsNullOrEmpty(id)) return null;
        bool Fits(SuperScene allowed) => scene == SuperScene.None || (allowed & scene) != 0;
        if (id.StartsWith(Ids.AiPrefix, StringComparison.Ordinal))
        {
            var act = s.Ai.Actions.FirstOrDefault(a => a.Id == id[Ids.AiPrefix.Length..]);
            return act is null || !Fits(SuperScene.Text) ? null
                : new SuperActionInfo(id, act.Label, act.Glyph, "ai", SuperScene.Text, Ids.ModuleOf(id)) { Ai = act };   // 翻译归「翻译」能力（任务 196）
        }
        if (s.SuperPanel.Custom(id) is { } c)
            return !c.IsValid || !Fits(c.Scenes) ? null
                : new SuperActionInfo(id, c.Name, CustomGlyph(c), c.Kind, c.Scenes, null) { Custom = c };
        var builtin = Ids.ScenesOf(id);
        if (builtin == SuperScene.None || !Fits(builtin)) return null;
        return new SuperActionInfo(id, BuiltinName(id, scene == SuperScene.None ? (builtin.HasFlag(SuperScene.Text) ? SuperScene.Text : builtin) : scene), BuiltinGlyph(id), "builtin", builtin, Ids.ModuleOf(id));
    }

    /// <summary>
    /// 某个场景实际显示的动作（面板用）：程序规则追加的在前，再接通用列表；去重、去掉放不进这个场景的、能力停用的，截到上限。
    /// <paramref name="available"/> 判断能力是否开着（AI 动作另看 AI 总开关），由调用方给。
    /// </summary>
    public static List<SuperActionInfo> Effective(PaneSettings s, SuperScene scene, string? program, Func<string?, bool> available)
    {
        var p = s.SuperPanel;
        IEnumerable<string> general = scene switch
        {
            SuperScene.Text => p.TextActionIds(s.Ai.Actions.Select(a => a.Id)),
            SuperScene.File => p.FileActionIds,
            _ => p.HomeToolIds,
        };
        int max = scene switch { SuperScene.Text => SuperPanelSettings.MaxActions, SuperScene.File => SuperPanelSettings.MaxFileActions, _ => SuperPanelSettings.MaxHomeTools };
        var rule = p.RuleFor(program);
        IEnumerable<string> front = rule?.Mode == SuperProgramRule.Prepend ? rule.Actions : [];
        var list = new List<SuperActionInfo>();
        foreach (var id in front.Concat(general))
        {
            if (list.Count == max) break;
            if (list.Any(a => a.Id == id)) continue;
            if (Resolve(id, s, scene) is not { } info || !available(info.Module)) continue;
            list.Add(info);
        }
        return list;
    }

    /// <summary>某个场景能选的全部动作（设置页的「添加」用）：AI 预设动作（只选中文字）、内置、能放进这个场景的自定义动作。</summary>
    public static List<SuperActionInfo> Candidates(PaneSettings s, SuperScene scene)
    {
        IEnumerable<string> ids = scene switch
        {
            SuperScene.Text => s.Ai.Actions.Select(a => Ids.AiPrefix + a.Id).Concat(Ids.TextBuiltins),
            SuperScene.File => Ids.FileBuiltins,
            _ => Ids.HomeBuiltins,
        };
        ids = ids.Concat(s.SuperPanel.CustomActions.Where(c => c is not null).Select(c => Ids.CustomPrefix + c.Id));
        return [.. ids.Distinct().Select(id => Resolve(id, s, scene)).OfType<SuperActionInfo>()];
    }

    /// <summary>新自定义动作的 Id：8 位小写十六进制。</summary>
    public static string NewCustomId() => Guid.NewGuid().ToString("N")[..8];
}
