using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Pane.Settings;
using Pane.Services.Cloud;

internal static partial class Program
{
    static async Task RestoreLauncher153()
    {
        var root = Directory.CreateTempSubdirectory("Pane-153-");
        try
        {
            var store = new SettingsStore(root.FullName, Defaults());
            store.Load();
            var f1 = new Hotkey(KeyModifiers.None,112);
            var original = store.Current;
            var local = HotkeyPolicy.SetOverride(original,"screenshot",f1);
            var mouse=new Hotkey(KeyModifiers.None,6);
            local=HotkeyPolicy.SetOverride(local,"record",mouse);
            store.Save(local);
            store.Load();
            Check(HotkeyPolicy.Effective(store.Current,"screenshot")==f1 && store.Current.Screenshot.Hotkey==original.Screenshot.Hotkey,"本机覆盖往返且原字段保留");
            var extract=HotkeyPolicy.SetOverride(original,"extract-text",f1);
            Check(HotkeyPolicy.Effective(original,"extract-text")==null && HotkeyPolicy.Screenshot(extract).ExtractHotkey==f1 && extract.Screenshot.ExtractHotkey==null &&
                HotkeyPolicy.Screenshot(HotkeyPolicy.SetBase(original,"extract-text",new(KeyModifiers.Ctrl|KeyModifiers.Alt,0x4F))).ExtractHotkey?.VirtualKey==0x4F,"提取文字热键默认不设，本机覆盖与同步值都交给截图服务");
            var raw = JsonSerializer.SerializeToNode(local,SettingsJson.Default.PaneSettings)!.AsObject();
            var map = raw["LocalHotkeys"]!.AsObject();
            map["words"]=new JsonObject { ["Modifiers"]="unknown", ["VirtualKey"]=113 };
            map["memo"]=7;
            map["clipboard"]=new JsonObject { ["VirtualKey"]=123 };
            map["pin"]=null;
            map["delay-screenshot"]=new JsonObject { ["Modifiers"]="None",["VirtualKey"]=1 };
            map["pins-toggle"]=new JsonObject { ["Modifiers"]="None",["VirtualKey"]=2 };
            map["pin-restore"]=new JsonObject { ["Modifiers"]="Ctrl",["VirtualKey"]=4 };
            var clean=raw.Deserialize(SettingsJson.Default.PaneSettings)!.LocalHotkeys;
            Check(clean.Count==2 && clean["record"]==mouse,"只忽略坏条目");
            LocalSettingsFields.Apply(raw,null);
            Check(!raw.ContainsKey("LocalHotkeys") && raw.Deserialize(SettingsJson.Default.PaneSettings)!.LocalHotkeys.Count==0,"导出和旧版缺字段");
            var localNode=JsonSerializer.SerializeToNode(local,SettingsJson.Default.PaneSettings)!.AsObject();
            LocalSettingsFields.Apply(raw,localNode);
            Check(raw.Deserialize(SettingsJson.Default.PaneSettings)!.LocalHotkeys["screenshot"]==f1,"导入保留本机绑定");
            var leaves=SyncData.Leaves(local);
            Check(!leaves.Any(p=>p.Key.StartsWith("LocalHotkeys")),"不上传覆盖表");
            Check(SyncData.Apply(local,new JsonObject { ["LocalHotkeys"]=new JsonObject() }).LocalHotkeys["screenshot"]==f1,"忽略远程覆盖表");
            store.UpdateFromSync(s=>SyncData.Apply(s,new JsonObject { ["LocalHotkeys.screenshot.VirtualKey"]=113 }));
            Check(store.Current.LocalHotkeys["screenshot"]==f1,"应用同步时保留本机子项");
            var bad=SyncData.Apply(original,new JsonObject { ["Screenshot.Hotkey"]=JsonSerializer.SerializeToNode(f1,SettingsJson.Default.Hotkey) });
            Check(HotkeyPolicy.Effective(bad,"screenshot")==ScreenshotSettings.DefaultHotkey,"原同步字段拒绝裸键");
            var another=HotkeyPolicy.SetOverride(local,"memo",new(KeyModifiers.None,113));
            var reverted=HotkeyPolicy.Rollback(another,"screenshot",original,local);
            Check(HotkeyPolicy.Effective(reverted,"screenshot")==ScreenshotSettings.DefaultHotkey && reverted.LocalHotkeys.ContainsKey("memo"),"竞争回滚保留其他动作");
            var syncedBase=HotkeyPolicy.SetBase(local,"screenshot",new(KeyModifiers.Ctrl,114));
            var revertedAfterSync=HotkeyPolicy.Rollback(syncedBase,"screenshot",original,local);
            Check(!revertedAfterSync.LocalHotkeys.ContainsKey("screenshot") && revertedAfterSync.Screenshot.Hotkey==syncedBase.Screenshot.Hotkey,"回滚失败的覆盖时保留并发同步的原组合键");
            store.Save(original);
            var localStart = store.Current with { Launcher = store.Current.Launcher with { StartKey = true, StartOnly = true, StartTarget = StartTarget.AppLibrary } };
            var outgoing = SyncData.Leaves(localStart);
            var incoming = SyncData.Apply(localStart, new JsonObject { ["Launcher.StartKey"] = false, ["Launcher.StartOnly"] = false, ["Launcher.StartTarget"] = "Launcher" });
            Check(!outgoing.ContainsKey("Launcher.StartKey") && !outgoing.ContainsKey("Launcher.StartOnly") &&
                incoming.Launcher.StartKey && incoming.Launcher.StartOnly, "开始菜单替换和配套热键开关只在本机生效");
            Check(!outgoing.ContainsKey("Launcher.StartTarget") && incoming.Launcher.StartTarget == StartTarget.AppLibrary,
                "开始键目标不上传也不被远端覆盖");
            var shared = original with {
                AppLibrary = new(Hotkey.Unset, AppLibraryArrange.Custom, false) { Layout = new([], ["app:other"], [], ["Tools"]) },
                General = original.General with { TrayItems = ["memo","app-library"] }
            };
            var copy = SyncData.Apply(original, SyncData.Leaves(shared));
            Check(copy.AppLibrary.Hotkey == Hotkey.Unset && !copy.AppLibrary.AutoFolders && copy.AppLibrary.Arrange == AppLibraryArrange.Custom &&
                copy.AppLibrary.Layout?.Order.SequenceEqual(["app:other"]) == true && copy.General.TrayItems!.SequenceEqual(["memo","app-library"]),
                "布局、明确不设热键和托盘顺序一起同步");
            static bool AllOn(LauncherSettings l) =>
                l.RememberWebSearches && l.RememberOpenedPrograms && l.SearchSystemSettings && l.LearnSelections;
            Check(AllOn(store.Current.Launcher) && store.Current.LauncherSwitchesRestored, "全新安装");
            var path = Path.Combine(root.FullName, "settings.json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            json.Remove(nameof(PaneSettings.LauncherSwitchesRestored));
            json.Remove(nameof(PaneSettings.LauncherSwitchesRestoredAt));
            foreach (string key in new[] { "RememberWebSearches", "RememberOpenedPrograms", "SearchSystemSettings", "LearnSelections" })
                json["Launcher"]![key] = false;
            File.WriteAllText(path, json.ToJsonString());
            store.Load();
            var disk = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJson.Default.PaneSettings)!;
            Check(AllOn(store.Current.Launcher) && AllOn(disk.Launcher) && disk.LauncherSwitchesRestored &&
                disk.LauncherSwitchesRestoredAt > 0, "四个显式关闭的开关已恢复并写回");
            await using var account = new AccountService(root.FullName, "1", new Fake());
            await using var sync = new SyncService(store, account);
            await sync.DictionaryFields173(Check);
            Check(await sync.RestoredSwitchWins153(), "首次同步采用恢复时间，后续较新的关闭仍生效");
            store.Save(disk with { Launcher = disk.Launcher with { LearnSelections = false } });
            store.Load();
            Check(!store.Current.Launcher.LearnSelections && store.Current.LauncherSwitchesRestoredAt == disk.LauncherSwitchesRestoredAt,
                "恢复后再次关闭并重读");
        }
        finally { TestTemp.Delete(root.FullName, "Pane-153-"); }
    }
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "仅在未裁剪的测试入口反射设置模型。")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "仅在未裁剪的测试入口构造值类型零值。")]
    static void MissingSettingDefaults153()
    {
        var visited = new HashSet<Type>();
        var failures = new List<string>();
        int fields = 0;
        void Visit(Type type)
        {
            if (!visited.Add(type)) return;
            if (type.IsArray) { Visit(type.GetElementType()!); return; }
            if (type.IsGenericType)
                foreach (var argument in type.GetGenericArguments()) Visit(argument);
            var raw = SettingsRecordJson.Default.GetTypeInfo(type);
            var info = SettingsJson.Default.GetTypeInfo(type) ?? raw;
            var shape = raw ?? info;
            if (shape?.Kind != JsonTypeInfoKind.Object || info == null) return;

            // 必填构造参数没有声明默认值，使用其类型零值；可选参数使用声明值。
            var ctor = type.GetConstructors().Single();
            var parameters = ctor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue :
                p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            var defaults = JsonSerializer.SerializeToNode(ctor.Invoke(parameters), info)!.AsObject();
            foreach (var prop in shape.Properties)
            {
                if (prop.Get == null || !defaults.ContainsKey(prop.Name)) continue;
                Visit(prop.PropertyType);
                if (prop.Set == null) continue;
                var sample = defaults.DeepClone().AsObject();
                sample.Remove(prop.Name);
                var result = JsonSerializer.SerializeToNode(sample.Deserialize(info), info)!;
                fields++;
                if (!JsonNode.DeepEquals(defaults[prop.Name], result[prop.Name]))
                    failures.Add($"{type.Name}.{prop.Name}");
            }
        }
        Visit(typeof(PaneSettings));
        Console.WriteLine($"逐字段缺省检查 {fields} 项");
        Check(failures.Count == 0, string.Join(", ", failures));
    }
}

namespace Pane.Services.Cloud
{
    internal sealed partial class SyncService
    {
        // 走真实的采集、解密和按字段合并路径，远端只提供合成记录。
        internal async Task DictionaryFields173(Action<bool,string> check)
        {
            byte[] key = new byte[32];
            var options = new Pane.Contracts.SyncOptions(Usage:false, Notes:false);
            var journal = new SyncJournal();
            Capture(journal,key,"local",options);
            check(!journal.Records.ContainsKey(SyncCrypto.Id(key,"settings","Clipboard.Keys.edit")) &&
                !journal.Records.ContainsKey(SyncCrypto.Id(key,"settings","Launcher.Sections.notes")),"首次同步不上传未覆盖的字典项");
            store.Update(s => s with {
                Launcher=s.Launcher with { Sections=new() { ["files"]=LauncherSectionMode.Hidden } },
                Clipboard=s.Clipboard with { Keys=new() { ["pin"]=null } }
            });
            Capture(journal,key,"local",options);
            var patch = new JsonObject();
            long seq=0;
            async Task Remote(string path, JsonNode? val)
            {
                string id=SyncCrypto.Id(key,"settings",path);
                var body=new JsonObject { ["v"]=1, ["k"]=path, ["val"]=val?.DeepClone(), ["at"]=long.MaxValue-10+seq };
                var wire=new JsonObject { ["id"]=id, ["c"]="settings", ["seq"]=++seq, ["dev"]="remote",
                    ["data"]=SyncCrypto.Encrypt(key,"settings",id,body.ToJsonString()) };
                await Receive(journal,wire,key,"local",options,patch,default);
            }
            var hotkey = new Hotkey(KeyModifiers.Shift,0x71);
            await Remote("Launcher.Sections.notes","Collapsed");
            await Remote("Clipboard.Keys.edit",JsonSerializer.SerializeToNode(hotkey,SettingsJson.Default.Hotkey));
            Apply(journal,patch,options,"");
            check(store.Current.Launcher.Sections is {Count:2} sections && sections["notes"]==LauncherSectionMode.Collapsed &&
                sections["files"]==LauncherSectionMode.Hidden,"不同设备的板块改动并存");
            check(store.Current.Clipboard.Keys is {Count:2} keys && keys["pin"]==null && keys["edit"]==hotkey,
                "按动作合并，清除与完整组合键并存");
            store.Update(s=>s with { Clipboard=s.Clipboard with { Keys=new() { ["edit"]=hotkey } } });
            Capture(journal,key,"local",options);
            check(JsonNode.DeepEquals(journal.Records[SyncCrypto.Id(key,"settings","Clipboard.Keys.pin")].Body?["val"],
                JsonSerializer.SerializeToNode(ClipKeyActions.Default("pin"),SettingsJson.Default.Hotkey)),
                "恢复默认会覆盖其他设备曾收到的清除记录");
            patch.Clear();
            await Remote("Launcher.Sections.files","Shown");
            await Remote("Clipboard.Keys.edit",JsonSerializer.SerializeToNode(ClipKeyActions.Default("edit"),SettingsJson.Default.Hotkey));
            Apply(journal,patch,options,"");
            check(!store.Current.Launcher.Sections.ContainsKey("files") && !store.Current.Clipboard.Keys.ContainsKey("edit") &&
                store.Current.Clipboard.Keys.Count==0,"恢复默认删除本机字典的覆盖项");
        }

        internal async Task<bool> RestoredSwitchWins153()
        {
            const string path = "Launcher.LearnSelections";
            byte[] key = new byte[32];
            var options = new Pane.Contracts.SyncOptions(Usage: false, Notes: false);
            var journal = new SyncJournal();
            Capture(journal, key, "local", options);
            long at = store.Current.LauncherSwitchesRestoredAt;
            string id = SyncCrypto.Id(key, "settings", path);
            var record = journal.Records[id];
            if ((long?)record.Body?["at"] != at || !record.Dirty ||
                journal.Settings.ContainsKey(nameof(PaneSettings.LauncherSwitchesRestored)) ||
                journal.Settings.ContainsKey(nameof(PaneSettings.LauncherSwitchesRestoredAt))) return false;
            var patch = new JsonObject();
            async Task ReceiveFalse(long time, long seq)
            {
                var body = new JsonObject { ["v"]=1, ["k"]=path, ["val"]=false, ["at"]=time };
                var wire = new JsonObject { ["id"]=id, ["c"]="settings", ["seq"]=seq, ["dev"]="remote",
                    ["data"]=SyncCrypto.Encrypt(key, "settings", id, body.ToJsonString()) };
                await Receive(journal, wire, key, "local", options, patch, default, initial:seq == 1);
            }
            await ReceiveFalse(at - 1, 1);
            if (patch.Count != 0 || !record.Dirty || (bool?)record.Body?["val"] != true) return false;
            await ReceiveFalse(at + 1, 2);
            return (bool?)patch[path] == false;
        }
    }
}