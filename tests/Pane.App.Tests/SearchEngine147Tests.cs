using System.Text.Json;
using Pane.Settings;

// issue 147：编辑搜索站点。位置不动；关键字改了时默认站点、动作行里的引用跟着改，别的站点不受影响
internal static class SearchEngine147Tests
{
    internal static int Run(PaneSettings settings)
    {
        int count = 0;
        void Check(bool ok, string name) { count++; if (!ok) throw new Exception("147: " + name); }
        var l = settings.Launcher with { DefaultEngine = "bing" };
        string[] keys = [.. l.SearchEngines.Select(e => e.Keyword)];
        Check(keys is ["bing", "g", "bd", "gh", "b"] && l.ActionRow.Contains("web:bing"), "默认站点");

        var renamed = l.ReplaceEngine("bing", new("必应国际", "by", "https://www.bing.com/search?q={query}&ensearch=1"));
        Check(renamed.SearchEngines.Select(e => e.Keyword).SequenceEqual(["by", "g", "bd", "gh", "b"]) && renamed.SearchEngines[0].Name == "必应国际", "原位替换");
        Check(renamed.DefaultEngine == "by", "默认站点跟着改关键字");
        Check(renamed.ActionRow.SequenceEqual(l.ActionRow.Select(id => id == "web:bing" ? "web:by" : id)), "动作行跟着改关键字，顺序不变");
        Check(l.DefaultEngine == "bing" && l.SearchEngines[0].Keyword == "bing", "原来的设置不变");

        var other = l.ReplaceEngine("gh", new("GitHub 仓库", "gh", "https://github.com/search?type=repositories&q={query}"));
        Check(other.DefaultEngine == "bing" && other.ActionRow.SequenceEqual(l.ActionRow) && other.SearchEngines[3].Name == "GitHub 仓库", "只改名称和地址时引用不动");
        var letter = l.ReplaceEngine("bing", new("必应", "Bing", "https://www.bing.com/search?q={query}"));
        Check(letter.DefaultEngine == "Bing" && letter.ActionRow.Contains("web:Bing"), "只改大小写");
        Check(l.ReplaceEngine("没有", new("x", "x", "https://x/{query}")).SearchEngines.SequenceEqual(l.SearchEngines), "没有这个站点时不变");

        // 存得进、读得回
        var saved = settings with { Launcher = renamed };
        SettingsStore.Validate(saved);
        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(saved, SettingsJson.Default.PaneSettings), SettingsJson.Default.PaneSettings)!;
        Check(read.Launcher.SearchEngines.SequenceEqual(renamed.SearchEngines) && read.Launcher.DefaultEngine == "by", "保存后读回一致");
        return count;
    }
}
