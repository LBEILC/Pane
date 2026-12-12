using Pane.Settings;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services;
using System.Text.Json;
using System.Text.Json.Nodes;

// 184（PANE-41）超级面板功能自定义：只守老配置无损过渡和数据安全（不丢老的停用程序、老的动作顺序、新字段缺省安全）
internal static class SuperPanel184Tests
{
    internal static int Run(PaneSettings defaults)
    {
        int count=0;
        void Check(bool ok,string name){count++;if(!ok)throw new Exception("184: "+name);}

        // 1. 老设置文件（只有 Actions / DisabledPrograms / Apps）读出来：新字段为安全默认，老动作原样、老停用程序变成「禁用」规则
        var legacy=JsonNode.Parse(JsonSerializer.Serialize(defaults,SettingsJson.Default.PaneSettings))!.AsObject();
        legacy["SuperPanel"]=new JsonObject{["Enabled"]=true,["TriggerButton"]="X1",["HoldMilliseconds"]=400,["PauseInFullscreen"]=true,["ClipboardFallback"]=true,
            ["DisabledPrograms"]=new JsonArray(@"C:\Games\a.exe",@"D:\Tools\b.exe"),["Actions"]=new JsonArray("copy","ai:summary","search"),["Apps"]=new JsonArray("app:x")};
        var old=JsonSerializer.Deserialize(legacy.ToJsonString(),SettingsJson.Default.PaneSettings)!.SuperPanel;
        Check(old.FileActions is null&&old.HomeTools is null&&old.ProgramRules is null&&old.CustomActions.Length==0,"老配置新字段缺省");
        Check(old.TextActionIds(["translate","summary"]).SequenceEqual(["copy","ai:summary","search"]),"老动作顺序不变");
        Check(old.FileActionIds.SequenceEqual(SuperPanelSettings.DefaultFileActions)&&old.HomeToolIds.SequenceEqual(SuperPanelSettings.DefaultHomeTools),"文件动作、小工具默认");
        Check(old.Rules.Count==2&&old.Rules.All(r=>r.Mode==SuperProgramRule.Disable),"老停用程序变成禁用规则");
        Check(old.RuleFor(@"C:\Games\a.exe")?.Mode==SuperProgramRule.Disable&&old.RuleFor(@"C:\Games\other.exe") is not null&&old.RuleFor(@"C:\Other\a.exe") is null,"规则匹配（同文件夹）");

        // 2. 没设过动作时默认仍是前 6 个（AI 预设 + 搜索 + 复制）
        Check(new SuperPanelSettings().TextActionIds(["translate","summary","polish","explain"]).SequenceEqual(["ai:translate","ai:summary","ai:polish","ai:explain","search","copy"]),"默认 6 个");

        // 3. 改规则：「停用」镜像到 DisabledPrograms（引擎只读它、降级到老版本也照常），「追加」不进 DisabledPrograms，至多 4 个
        var edited=old.WithRules([new(@"C:\Games\a.exe",SuperProgramRule.Disable),new(@"D:\Tools\b.exe",SuperProgramRule.Prepend){Actions=["copy","search","custom:1","custom:2","custom:3"]}]);
        Check(edited.DisabledPrograms.SequenceEqual([@"C:\Games\a.exe"])&&edited.Rules.Count==2&&edited.RuleFor(@"D:\Tools\b.exe")!.Actions.Length==SuperPanelSettings.MaxRuleActions,"规则写回与镜像");
        // 老版本只改了 DisabledPrograms（加了一个、删了一个）：以 DisabledPrograms 为准，不误停用、不漏停用
        var downgraded=edited with{DisabledPrograms=[@"D:\Tools\b.exe",@"E:\new.exe"]};
        Check(downgraded.RuleFor(@"C:\Games\a.exe") is null&&downgraded.RuleFor(@"D:\Tools\b.exe")?.Mode==SuperProgramRule.Disable&&downgraded.RuleFor(@"E:\new.exe")?.Mode==SuperProgramRule.Disable,"以 DisabledPrograms 为准");

        // 4. 新字段存回读出；认不出的种类、场景、模式不让整个设置读不出来
        var custom=new SuperCustomAction("0a1b2c3d","终端","terminal",SuperCustomAction.Open){Target=@"C:\Windows\System32\cmd.exe",Arguments="/k cd /d {path}",SceneNames=["file","nope"]};
        var saved=defaults with{SuperPanel=edited with{CustomActions=[custom,new("ffffffff","未来","x","future-kind")],FileActions=["rename","custom:0a1b2c3d"],HomeTools=["clipboard"]}};
        var back=JsonSerializer.Deserialize(JsonSerializer.Serialize(saved,SettingsJson.Default.PaneSettings),SettingsJson.Default.PaneSettings)!.SuperPanel;
        Check(back.Custom("custom:0a1b2c3d") is { IsValid: true, Scenes: SuperScene.File }&&back.Custom("custom:ffffffff") is { IsValid: false }&&back.FileActionIds.SequenceEqual(["rename","custom:0a1b2c3d"]),"新字段存回读出");
        var future=JsonNode.Parse(JsonSerializer.Serialize(saved,SettingsJson.Default.PaneSettings))!.AsObject();
        future["SuperPanel"]!["ProgramRules"]!.AsArray().Add(new JsonObject{["Program"]=@"F:\x.exe",["Mode"]="replace",["Actions"]=new JsonArray("copy")});
        future["SuperPanel"]!["SomethingNew"]=1;
        var tolerant=JsonSerializer.Deserialize(future.ToJsonString(),SettingsJson.Default.PaneSettings)!.SuperPanel;
        Check(tolerant.RuleFor(@"F:\x.exe") is null&&tolerant.Rules.Count==2,"认不出的模式跳过、未知字段不报错");

        // 5. 模板推断场景：{path} → 选中文件；{text} → 选中文字；发快捷键 → 选中文字 + 常用面板
        Check(new SuperCustomAction("1","a","",SuperCustomAction.Open){Target="https://x.com/?q={url_text}"}.Scenes==SuperScene.Text
            &&new SuperCustomAction("2","b","",SuperCustomAction.SendKeys){Keys=[new(KeyModifiers.Ctrl,0x50)]}.Scenes==(SuperScene.Text|SuperScene.Home),"场景推断");

        var matching = new SuperPanelSettings().WithRules([
            new(@"D:\Tools\helper.exe", SuperProgramRule.Prepend), new(@"D:\Tools\Editor.exe", SuperProgramRule.Disable),
            new("Viewer.exe", SuperProgramRule.Prepend)]);
        Check(matching.RuleFor(@"d:\TOOLS\editor.EXE")?.Mode == SuperProgramRule.Disable, "完整路径优先于先写的同文件夹规则");
        Check(matching.RuleFor(@"C:\Other\VIEWER.EXE")?.Program == "Viewer.exe", "纯文件名忽略大小写");
        Check(matching.RuleFor(@"D:\Tools\another.exe")?.Program == @"D:\Tools\helper.exe", "同文件夹按规则顺序");
        Check(matching.RuleFor(@"D:\Tools2\helper.exe") is null && matching.RuleFor(null) is null, "相似文件夹和空前台不匹配");

        var directory = Directory.CreateTempSubdirectory("pane-184-");
        try
        {
            string first = Path.Combine(directory.FullName, "first file.txt");
            string second = Path.Combine(directory.FullName, "second file.txt");
            File.WriteAllText(first, "");
            File.WriteAllText(second, "");
            string text = "a \"quoted\" {paths} & 雪";
            var context = new SuperActionContext(text, [first, second], 0);
            string exe = Path.Combine(directory.FullName, "local app.exe");
            File.WriteAllText(exe, "");
            var program = custom with { Target = exe, Arguments = "\"prefix {text}\" \"\" --first={path} \"{paths}\" {url_text}" };
            var start = SuperOpenTarget.Prepare(program, context);
            Check(start.UseShellExecute && start.Verb == "open" && start.FileName == exe && start.WorkingDirectory == directory.FullName && start.Arguments == "" &&
                start.ArgumentList.SequenceEqual(["prefix " + text, "", "--first=" + first, first, second, Uri.EscapeDataString(text)]),
                "先拆模板再替换，引号、空参数、空格和文字里的变量保持原样");
            var pathFromText = SuperOpenTarget.Prepare(program with { Arguments = "{path} {paths}" }, new(second, [], 0));
            Check(pathFromText.ArgumentList.SequenceEqual([second, second]), "选中的文字是存在的路径");
            var url = SuperOpenTarget.Prepare(custom with { Target = "https://example.org/?q={url_text}#{text}", Arguments = null }, context);
            Check(url.UseShellExecute && url.WorkingDirectory == "" && url.FileName == "https://example.org/?q=" + Uri.EscapeDataString(text) + "#" + text, "网址编码与原文替换");
            Check(SuperOpenTarget.Prepare(custom with { Target = directory.FullName, Arguments = null }, context).FileName == directory.FullName, "打开固定文件夹");

            void Reject(string target, string? arguments, SuperActionContext input, string message)
            {
                try { SuperOpenTarget.Prepare(custom with { Target = target, Arguments = arguments }, input); }
                catch (Exception e) when (e.Message == message) { Check(true, "拒绝无效模板"); return; }
                throw new Exception("184: 应在执行前拒绝 " + target);
            }
            Reject(first, "--files={paths}", context, Strings.SuperPanel_OpenTargetInvalid);
            Reject(first, "{path}", new("没有选中路径", [], 0), Strings.SuperPanel_SelectionRequired);
            Reject("file:///D:/example.txt", null, context, Strings.SuperPanel_OpenTargetInvalid);
            Reject("ftp://example.org/{text}", null, context, Strings.SuperPanel_OpenTargetInvalid);
            Reject("https://{text}", null, new("", [], 0), Strings.SuperPanel_SelectionRequired);
            Reject("https://example.org/{paths}", null, context, Strings.SuperPanel_OpenTargetInvalid);
            Reject(Path.Combine(directory.FullName, "{text}.exe"), null, context, Strings.SuperPanel_OpenTargetInvalid);
            Reject(Path.Combine(directory.FullName, "missing.exe"), null, context, Strings.SuperPanel_OpenTargetMissing);

            var empty = new SuperActionContext(null, [], 0);
            foreach (var variable in new[] { "{text}", "{url_text}", "{path}", "{paths}" })
                Reject(exe, variable, empty, Strings.SuperPanel_SelectionRequired);
            Reject(exe, "{text}", new("a\0b", [], 0), Strings.SuperPanel_OpenTargetInvalid);
            Reject(exe + "\0", null, empty, Strings.SuperPanel_OpenTargetInvalid);
            Reject(exe, "--flag\0", empty, Strings.SuperPanel_OpenTargetInvalid);
            Reject(exe, "{paths}", new(null, ["a\0b"], 0), Strings.SuperPanel_OpenTargetInvalid);

            string ps1 = Path.Combine(directory.FullName, "local script.PS1");
            File.WriteAllText(ps1, "");
            var ps = SuperOpenTarget.Prepare(custom with { Target = ps1, Arguments = "\"one two\" --flag" }, empty);
            Check(ps.FileName == Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")
                && !ps.UseShellExecute && ps.Arguments == "" && ps.WorkingDirectory == directory.FullName
                && ps.ArgumentList.SequenceEqual(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ps1, "one two", "--flag"]),
                "无选区的脚本交给系统 PowerShell，固定脚本和参数按项传入");
            var selected = SuperOpenTarget.Prepare(custom with { Target = ps1, Arguments = "{text}" }, context);
            Check(selected.ArgumentList[^1] == text, "选中的引号和元字符保留在同一个脚本参数");

            foreach (string ext in new[] { ".bat", ".CMD" })
            {
                var batch = Path.Combine(directory.FullName, "local & script" + ext);
                File.WriteAllText(batch, "");
                var cmd = SuperOpenTarget.Prepare(custom with { Target = batch, Arguments = "\"one two\" \"\"" }, empty);
                Check(cmd.FileName == Path.Combine(Environment.SystemDirectory, "cmd.exe") && !cmd.UseShellExecute
                    && cmd.Arguments == "" && cmd.WorkingDirectory == directory.FullName
                    && cmd.ArgumentList.Take(3).SequenceEqual(["/d", "/v:off", "/c"])
                    && cmd.ArgumentList.Skip(3).Select(key => cmd.Environment[key.Trim('%')]).SequenceEqual(["\"" + batch + "\"", "\"one two\"", "\"\""]),
                    "无选区的批处理使用固定变量引用，保留空格与空参数");
                string literal = "a & b | %PATH% !x!";
                cmd = SuperOpenTarget.Prepare(custom with { Target = batch, Arguments = "{text}" }, new(literal, [], 0));
                Check(!cmd.ArgumentList.Contains(literal) && cmd.Environment[cmd.ArgumentList[^1].Trim('%')] == "\"" + literal + "\"",
                    "批处理选区作为带引号的数据传入");
                Reject(batch, "{text}", context, Strings.SuperPanel_BatchQuotes);
                Reject(batch, "{text}", new("a\nb", [], 0), Strings.SuperPanel_BatchQuotes);
                Reject(batch, "{text}", new(new string('x', 8192), [], 0), Strings.SuperPanel_BatchTooLong);
            }

            var icon = Path.Combine(directory.FullName, "local.ICO");
            var withIcon = saved with { SuperPanel = saved.SuperPanel with { CustomActions = [custom with { IconPath = icon }] } };
            var iconJson = JsonSerializer.SerializeToNode(withIcon, SettingsJson.Default.PaneSettings)!;
            Check(iconJson.Deserialize(SettingsJson.Default.PaneSettings)!.SuperPanel.CustomActions[0].IconPath == icon,
                "外部图标路径往返保留，即使本机没有该文件");
            iconJson["SuperPanel"]!["CustomActions"]![0]!.AsObject().Remove("IconPath");
            var legacyAction = iconJson.Deserialize(SettingsJson.Default.PaneSettings)!.SuperPanel.CustomActions[0];
            Check(legacyAction.IconPath == null && legacyAction.Glyph == custom.Glyph && legacyAction.IsValid, "老动作缺少外部图标时保留内置图标和动作");
            Check((custom with { IconPath = "relative.png" }).IconPath == null && (custom with { IconPath = exe }).IconPath == null
                && (custom with { IconPath = @"\\server\share\icon.ico" }).IconPath == null, "图标只接受本地位图路径");

            var dirty = JsonSerializer.SerializeToNode(saved, SettingsJson.Default.PaneSettings)!.AsObject();
            var panel = dirty["SuperPanel"]!.AsObject();
            string[] ids = Enumerable.Range(1, 15).Select(i => "custom:" + i).ToArray();
            foreach (var name in new[] { "Actions", "FileActions", "HomeTools" })
                panel[name] = new JsonArray(new JsonNode?[] { null, 17, ids[0] }.Concat(ids.Select(id => (JsonNode?)id)).ToArray());
            var pool = new JsonArray(null, 12);
            for (int i = 0; i < 33; i++)
                pool.Add((JsonNode)new JsonObject { ["Id"] = Math.Max(1, i).ToString(), ["Name"] = "item" + i, ["Kind"] = "open", ["Target"] = first });
            panel["CustomActions"] = pool;
            panel["ProgramRules"] = 42;
            File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), dirty.ToJsonString());
            var store = new SettingsStore(directory.FullName, defaults);
            store.Load();
            var normalized = store.Current.SuperPanel;
            Check(normalized.Actions!.SequenceEqual(ids.Take(12)) && normalized.FileActions!.SequenceEqual(ids.Take(8))
                && normalized.HomeTools!.SequenceEqual(ids.Take(8)), "三个场景过滤异常项、去重、保序截断");
            Check(normalized.CustomActions.Length == 30 && normalized.CustomActions[0].Name == "item0"
                && normalized.CustomActions[^1].Id == "30", "自定义池丢弃异常项，重复 Id 留首条");
            Check(normalized.ProgramRules is null && normalized.DisabledPrograms.SequenceEqual(edited.DisabledPrograms),
                "规则字段类型错误仍保留老停用列表");
        }
        finally { TestTemp.Delete(directory.FullName, "pane-184-"); }
        return count;
    }
}
