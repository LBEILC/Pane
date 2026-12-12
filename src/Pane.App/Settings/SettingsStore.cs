using Pane.Localization;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Pane.Settings;
[JsonSerializable(typeof(PaneSettings))]
[JsonSerializable(typeof(GlassCommand))]
[JsonSerializable(typeof(RenameSettings))]
[JsonSourceGenerationOptions(WriteIndented=true, UseStringEnumConverter=true,
    Converters=[typeof(LocalHotkeysConverter),typeof(LauncherDefaultsConverter),typeof(AiDefaultsConverter),typeof(IconDefaultsConverter),typeof(RenameRuleDefaultsConverter),typeof(SuperPanelConverter)])]
internal partial class SettingsJson : JsonSerializerContext { }
public sealed class SettingsStore
{
    internal const string RemoteAppExe = "GameViewer.exe";
    public static string ProductionDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pane");
    public static string DevelopmentDirectory {
        get {
            var configured=Environment.GetEnvironmentVariable("PANE_DATA_DIR");if(!string.IsNullOrWhiteSpace(configured))return Path.GetFullPath(configured);
            for(var directory=new DirectoryInfo(AppContext.BaseDirectory);directory!=null;directory=directory.Parent)
                if(File.Exists(Path.Combine(directory.FullName,"Pane.App.csproj")))return Path.Combine(directory.FullName,"bin","data");
            return Path.Combine(AppContext.BaseDirectory,"data");
        }
    }
    public string DirectoryPath { get; }
    public PaneSettings Current { get; private set; }
    // 顺序固定为存储锁 → 设置写锁；历史保存和搬移共用此锁。
    internal object StorageSync { get; }=new();
    internal PaneSettings Defaults { get; }
    internal event Action? UsageChanged;
    internal void NotifyUsageChanged() => UsageChanged?.Invoke();
    internal volatile IReadOnlyDictionary<string,int> OtherCounts = new Dictionary<string,int>();
    internal volatile string[] OtherCommands = [];
    internal event Action? LocalUsageReplaced;
    internal void NotifyUsageReplaced() => LocalUsageReplaced?.Invoke();
    public event EventHandler? Changed;
    public event EventHandler<string>? CorruptFile;
    public SettingsStore(string directory, PaneSettings defaults) { DirectoryPath=directory; this.Defaults=defaults; Current=defaults; }
    public void Load()
    {
        StorageRecovery.RecoverAll(DirectoryPath);
        Directory.CreateDirectory(DirectoryPath);
        var path=Path.Combine(DirectoryPath,"settings.json");
        if(!File.Exists(path)) { Save(Current with{Storage=SeparateMemo(Current.Storage),LauncherSwitchesRestored=true,Update=Current.Update with{SeenVersion=CurrentVersion()}}); return; }
        try {
            using var document=JsonDocument.Parse(File.ReadAllText(path));
            var value=document.RootElement.Deserialize(SettingsJson.Default.PaneSettings)??throw new JsonException();
            if(!document.RootElement.TryGetProperty("Update",out var update)||!update.TryGetProperty("SeenVersion",out _))
                value=value with{Update=value.Update with{SeenVersion="0"}};
            if (value.Launcher?.Hotkey==null || value.Clipboard?.Hotkey==null)
                throw new ArgumentException(Strings.Settings_InvalidVersion);
            bool migrate=value.Ai.ApiEndpoint==null || value.SuperPanel.Apps is null or { Length: > SuperPanelSettings.MaxApps };
            if (!value.Storage.MemoSeparate)
            {
                value = value with { Storage = SeparateMemo(value.Storage) };
                migrate = true;
            }
            if (!value.LauncherSwitchesRestored)
            {
                value = value with {
                    Launcher = value.Launcher with { RememberOpenedPrograms = true, RememberWebSearches = true,
                        SearchSystemSettings = true, LearnSelections = true },
                    LauncherSwitchesRestored = true,
                    LauncherSwitchesRestoredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                migrate = true;
            }
            if (!value.RemoteAppExclusionMigrated && value.SyncOptions.ExcludedApps is {} apps)
            {
                if (!apps.Contains(RemoteAppExe, StringComparer.OrdinalIgnoreCase))
                    value = value with { SyncOptions = value.SyncOptions with { ExcludedApps = [.. apps, RemoteAppExe] } };
                value = value with { RemoteAppExclusionMigrated = true };
                migrate = true;
            }
            // 旧版文件或手改原字段中的裸键不能成为本机授权，只恢复该动作。
            foreach (var id in HotkeyPolicy.Actions) {
                var k=HotkeyPolicy.BaseKey(value,id);
                if (k!=null && !HotkeyPolicy.AllowsBase(id,k))
                    value=HotkeyPolicy.SetBase(value,id,HotkeyPolicy.BaseKey(Defaults,id));
            }
            value=value with { Launcher=value.Launcher with { AppHotkeys=value.Launcher.AppHotkeys.Where(a=>
                a!=null && HotkeyPolicy.IsBindingId(a.AppId) && HotkeyPolicy.Allows(a.Hotkey,HotkeyUse.GlobalKeyboard)).ToArray() } };
            value=Normalize(value);Validate(value);Current=value;
            if(migrate)SaveCore(value);
        }
        catch(Exception e) when(e is JsonException or ArgumentException or NotSupportedException) {
            var backup=path+".bad-"+Guid.NewGuid().ToString("N"); File.Move(path,backup); Current=Defaults; CorruptFile?.Invoke(this,backup);
        }
        Changed?.Invoke(this,EventArgs.Empty);
    }
    internal Action<Action>? DispatchSyncNotification { get; set; }
    internal event Action? SyncedModulesChanged;
    // 后台同步写盘后，宿主和视图仍在原来的线程收到变更通知。
    internal void UpdateFromSync(Func<PaneSettings,PaneSettings> change)
    {
        bool modulesChanged;
        lock(writeLock)
        {
            var value = change(Current);
            if (ReferenceEquals(value,Current)) return;
            bool? localTranslation = Current.Modules?.TryGetValue("translation", out var enabled) == true ? enabled : null;
            value = MigrateIncomingTranslation(value, localTranslation);
            modulesChanged = value.Modules?.Any(p => Current.Modules?.GetValueOrDefault(p.Key) != p.Value) == true;
            // 来自其他设备的路径（包括未知的子路径）都不能覆盖本机占键。
            SaveCore(value with { LocalHotkeys = Current.LocalHotkeys });
        }
        void Notify()
        {
            Changed?.Invoke(this,EventArgs.Empty);
            if (modulesChanged) SyncedModulesChanged?.Invoke();
        }
        if (DispatchSyncNotification is {} dispatch) dispatch(Notify); else Notify();
    }
    // 旧设备没有独立翻译开关。本机已做过选择时保留，否则取对方升级前的 AI 状态。
    internal static PaneSettings MigrateIncomingTranslation(PaneSettings incoming, bool? local)
    {
        var modules = incoming.Modules;
        if (modules?.ContainsKey("translation") == true || modules == null && local == null) return incoming;
        var values = modules == null ? new Dictionary<string, bool>
        {
            ["ai"] = !incoming.Ai.Disabled, ["clipboard"] = incoming.Clipboard.Enabled,
            ["super-panel"] = incoming.SuperPanel.Enabled, ["folder-jump"] = incoming.FolderJump.Enabled
        } : new(modules);
        values["translation"] = local ?? values.GetValueOrDefault("ai", true);
        return incoming with { Modules = values };
    }

    readonly object writeLock=new();
    internal static string CurrentVersion()=>typeof(SettingsStore).Assembly.GetName().Version is {} v?$"{v.Major}.{v.Minor}.{Math.Max(0,v.Build)}":"0.1.0";
    public void Save(PaneSettings value)
    {
        lock(writeLock)SaveCore(value);
        Changed?.Invoke(this,EventArgs.Empty);
    }
    internal void Update(Func<PaneSettings,PaneSettings> change)
    {
        lock(writeLock){var value=change(Current);if(ReferenceEquals(value,Current))return;SaveCore(value);}
        Changed?.Invoke(this,EventArgs.Empty);
    }
    // 只在用户编辑全局键时建立回滚点。重启时遇到占用继续显示诊断，不覆盖用户选择。
    internal async Task<Hotkey?> ChangeHotkeyAsync(string id, Hotkey? key, bool restore, Func<Task<bool>> registered)
    {
        var before = Current;
        var desired = before;
        Update(s => {
            before = s;
            desired = restore || HotkeyPolicy.IsLocal(key)
                ? HotkeyPolicy.SetOverride(s, id, restore ? null : key)
                : HotkeyPolicy.SetBase(HotkeyPolicy.SetOverride(s, id, null), id, key);
            return desired;
        });
        if (HotkeyPolicy.Effective(desired, id) is not { } candidate) return null;
        try {
            if (await registered()) return null;
        } catch {
            Update(s => HotkeyPolicy.Rollback(s, id, before, desired));
            throw;
        }
        Update(s => HotkeyPolicy.Rollback(s, id, before, desired));
        return candidate;
    }

    internal void ClearHotkey(string id) => WriteGlobalHotkey(id, Hotkey.Unset);
    internal void RestoreDefaultHotkey(string id) => WriteGlobalHotkey(id, id switch {
        "launcher" => Defaults.Launcher.Hotkey, "clipboard" => Defaults.Clipboard.Hotkey, _ => null
    });

    void WriteGlobalHotkey(string id, Hotkey? value)
    {
        if (!HotkeyPolicy.Actions.Contains(id) && id is not ("folder-jump" or "folder-menu"))
            throw new ArgumentOutOfRangeException(nameof(id));
        Update(s => HotkeyPolicy.SetBase(HotkeyPolicy.IsAction(id) ? HotkeyPolicy.SetOverride(s, id, null) : s, id, value));
    }

    internal bool TrySaveLibraryLayout(AppLibraryLayout? expected, AppLibraryLayout layout)
    {
        lock (writeLock)
        {
            if (!ReferenceEquals(Current.AppLibrary.Layout, expected)) return false;
            SaveCore(Current with { AppLibrary = Current.AppLibrary with { Layout = layout } });
        }
        void Notify() => Changed?.Invoke(this,EventArgs.Empty);
        if (DispatchSyncNotification is {} dispatch) dispatch(Notify); else Notify();
        return true;
    }

    internal static StorageSettings SeparateMemo(StorageSettings storage) => storage.MemoSeparate ? storage : storage with {
        MemoDirectory = storage.LargeFilesDirectory is {} large ? Path.Combine(large,"备忘录") : null,
        MemoSeparate = true
    };

    internal void CommitStorage(Func<StorageSettings,StorageSettings> change,Action<Action> transaction)
    {
        lock(writeLock){
            var previous=Current;
            try{transaction(()=>SaveCore(Current with{Storage=change(Current.Storage)}));}
            catch{Current=previous;throw;}
        }
    }
    internal void NotifyStorageChanged()
    {
        // 通知不属于磁盘事务，且必须在释放存储锁后调用，避免停止监听时互等。
        foreach(EventHandler handler in Changed?.GetInvocationList()??[])
            try{handler(this,EventArgs.Empty);}catch(Exception){ }
    }
    void SaveCore(PaneSettings value)
    {
        value=Normalize(value); Validate(value); Directory.CreateDirectory(DirectoryPath);
        var path=Path.Combine(DirectoryPath,"settings.json"); var temp=path+".tmp";
        using(var stream=new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)) {
            JsonSerializer.Serialize(stream,value,SettingsJson.Default.PaneSettings); stream.Flush(true);
        }
        File.Move(temp,path,true); Current=value;
    }
    static AiImageAction[]? NormalizeImageActions(AiImageAction[]? actions)
    {
        if (actions == null) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<AiImageAction>();
        static string Limit(string text, int count)
        {
            var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
            while (count-- > 0 && elements.MoveNext()) { }
            return elements.MoveNext() ? text[..elements.ElementIndex] : text;
        }
        foreach (var action in actions)
        {
            if (action?.Id is not { Length: 12 } id || !id.StartsWith("img-", StringComparison.Ordinal) ||
                id.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") >= 0 ||
                string.IsNullOrWhiteSpace(action.Name) || string.IsNullOrWhiteSpace(action.Prompt)) continue;
            var prompt = Limit(action.Prompt, 2000);
            if (string.IsNullOrWhiteSpace(prompt) || !ids.Add(id)) continue;
            result.Add(action with { Name = Limit(action.Name.Trim(), 12), Prompt = prompt });
            if (result.Count == 12) break;
        }
        return result.ToArray();
    }
    static string[]? NormalizeActionIds(string[]? ids, int limit) =>
        ids?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Take(limit).ToArray();

    static PaneSettings Normalize(PaneSettings value) => value with {
        General=value.General with { TrayItems=PaneFeatureIds.Normalize(value.General.TrayItems) },
        Ai=value.Ai.Migrate() with {ImageActions=NormalizeImageActions(value.Ai.ImageActions),Disabled=value.Modules is null?value.Ai.Disabled:!value.Modules.GetValueOrDefault("ai",true)},
        Launcher=value.Launcher with {Portable=value.Launcher.Portable.DistinctBy(e=>e.Path,StringComparer.OrdinalIgnoreCase).ToArray()},
        Clipboard=value.Clipboard with {Enabled=value.Modules?.GetValueOrDefault("clipboard",true)??value.Clipboard.Enabled,PanelWidth=ClipboardSettings.NormalizePanelWidth(value.Clipboard.PanelWidth)},
        SuperPanel=value.SuperPanel with {
            Actions=NormalizeActionIds(value.SuperPanel.Actions, SuperPanelSettings.MaxActions),
            FileActions=NormalizeActionIds(value.SuperPanel.FileActions, SuperPanelSettings.MaxFileActions),
            HomeTools=NormalizeActionIds(value.SuperPanel.HomeTools, SuperPanelSettings.MaxHomeTools),
            CustomActions=value.SuperPanel.CustomActions.Where(a => a is not null && !string.IsNullOrWhiteSpace(a.Id))
                .DistinctBy(a => a.Id, StringComparer.Ordinal)
                .Where(a => a.Kind != SuperCustomAction.SendKeys || a.Keys.All(k => HotkeyPolicy.Allows(k, HotkeyUse.SendKeysAction)))
                .Take(SuperPanelSettings.MaxCustomActions).ToArray(),
            ProgramRules=value.SuperPanel.ProgramRules?.Where(r => r is not null).Select(r => r with {
                Actions=NormalizeActionIds(r.Actions, SuperPanelSettings.MaxRuleActions)!
            }).ToArray(),
            Apps=value.SuperPanel.Apps switch {
                null => value.Launcher.PinnedApps.Where(id=>id?.StartsWith("app:",StringComparison.Ordinal)==true).Take(SuperPanelSettings.AppsPerPage).ToArray(),
                { Length: > SuperPanelSettings.MaxApps } apps => apps[..SuperPanelSettings.MaxApps],
                var apps => apps
            },
            Enabled=value.Modules?.GetValueOrDefault("super-panel",true)??value.SuperPanel.Enabled},
        FolderJump=NormalizeFolderJump(value.FolderJump) with {Enabled=value.Modules?.GetValueOrDefault("folder-jump",true)??value.FolderJump.Enabled} };
    internal static FolderJumpSettings NormalizeFolderJump(FolderJumpSettings value)
    {
        static bool ValidKey(Hotkey? key) => key is null or { IsUnset: true } || HotkeyPolicy.Allows(key, HotkeyUse.GlobalKeyboard);
        return value with { JumpHotkey=ValidKey(value.JumpHotkey)?value.JumpHotkey:null, MenuHotkey=ValidKey(value.MenuHotkey)?value.MenuHotkey:null };
    }
    internal static void Validate(PaneSettings s)
    {
        if(s.Rename.Presets.Length>30||!ValidRules(s.Rename.LastRules)||s.Rename.Presets.Any(p=>p==null||string.IsNullOrWhiteSpace(p.Name)||!ValidRules(p.Rules)))throw new ArgumentException(Strings.Settings_Rename_Invalid);
        if(s.Ai==null)throw new ArgumentException(Strings.Settings_Ai_Invalid);
        s.Ai.Validate();
        if(s.Version!=1||s.General==null||s.Launcher?.Hotkey==null||s.Clipboard?.Hotkey==null) throw new ArgumentException(Strings.Settings_InvalidVersion);
        if (!Enum.IsDefined(s.AppLibrary.Arrange) || !Enum.IsDefined(s.Launcher.StartTarget) || s.AppLibrary.Layout?.Valid()==false)
            throw new ArgumentException(Strings.Settings_InvalidVersion);
        if (!HotkeyPolicy.ValidStoredBindings(s)) throw new ArgumentException(Strings.Settings_Hotkey_Invalid);
        if(s.SuperPanel is null || !Enum.IsDefined(s.SuperPanel.TriggerButton) || s.SuperPanel.HoldMilliseconds<=0 || s.SuperPanel.DisabledPrograms is null) throw new ArgumentException(Strings.Settings_Super_Invalid);
        if(s.Icons.Overrides.Any(p=>string.IsNullOrWhiteSpace(p.Key)||!Enum.IsDefined(p.Value))||s.Icons.CustomIcons.Any(p=>string.IsNullOrWhiteSpace(p.Key)||string.IsNullOrWhiteSpace(p.Value)))throw new ArgumentException(Strings.Settings_Icons_Invalid); var g=s.General;
        var c=s.Clipboard;
        if((!c.RecordText&&!c.RecordImages&&!c.RecordFiles)||c.Limit is not (200 or 500 or 1000 or 5000)||c.ExcludedPrograms.Any(p=>string.IsNullOrWhiteSpace(p)||p.IndexOfAny(['/', '\\', '\r', '\n'])>=0))throw new ArgumentException(Strings.Settings_Clipboard_Invalid);
        var l=s.Launcher;
        if(!Enum.IsDefined(l.Width)||l.AppRows is <1 or >4||l.FileRows is not (3 or 5 or 8 or 10))throw new ArgumentException(Strings.Settings_Launcher_Invalid);
        if(s.Update.NewsShown<0)throw new ArgumentException(Strings.Settings_InvalidNumber);
        if(l.ActionRow==null||l.ActionRow.Any(string.IsNullOrWhiteSpace)||!Enum.IsDefined(l.KeepInput)||l.AutoAttachSeconds is not (0 or 1 or 3 or 5)||l.FileResultCount is not (5 or 8 or 12)||l.Favorites==null||l.SearchEngines==null||l.PinnedApps==null||l.SearchEngines.Length==0)throw new ArgumentException(Strings.Settings_Launcher_Invalid);
        if(l.Favorites.Any(f=>f==null||string.IsNullOrWhiteSpace(f.Path))||l.PinnedApps.Any(string.IsNullOrWhiteSpace))throw new ArgumentException(Strings.Settings_LauncherEntry_Invalid);
        if(l.SearchEngines.Any(e=>e==null||string.IsNullOrWhiteSpace(e.Name)||string.IsNullOrWhiteSpace(e.Keyword)||e.Keyword.Any(char.IsWhiteSpace)||e.UrlTemplate==null||!e.UrlTemplate.Contains("{query}",StringComparison.Ordinal)||!Uri.TryCreate(e.UrlTemplate.Replace("{query}","test"),UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https"))||l.SearchEngines.Select(e=>e.Keyword).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=l.SearchEngines.Length||!l.SearchEngines.Any(e=>string.Equals(e.Keyword,l.DefaultEngine,StringComparison.OrdinalIgnoreCase)))throw new ArgumentException(Strings.Settings_SearchEngine_Invalid);
        if(s.Launcher.Position is {} p && (string.IsNullOrWhiteSpace(p.MonitorId)||!double.IsFinite(p.X)||!double.IsFinite(p.Y))) throw new ArgumentException(Strings.Settings_LauncherPosition_Invalid);
        if(!Enum.IsDefined(g.Theme)||!double.IsFinite(g.PanelRadius)||g.PanelRadius<0||g.PanelRadius>100||!double.IsFinite(g.MotionSpeed)||g.MotionSpeed<=0||g.MotionSpeed>20) throw new ArgumentException(Strings.Settings_InvalidNumber);
        if(g.AccentColor==null||g.AccentColor.Length!=9||g.AccentColor[0]!='#'||!uint.TryParse(g.AccentColor.AsSpan(1),System.Globalization.NumberStyles.HexNumber,null,out _)) throw new ArgumentException(Strings.Settings_InvalidAccent);
        foreach(var v in new[]{g.GlassLight,g.GlassDark}) if(v==null||!Valid(v.TintOpacity,1)||!Valid(v.LuminosityOpacity,1)||!Valid(v.Saturation,2)||!Valid(v.Highlight,1)||!Valid(v.Shadow,1)||!Valid(v.ExtraBlur,250)) throw new ArgumentException(Strings.Settings_InvalidGlass);
    }
    static bool ValidRules(Pane.Contracts.RenameRule[]? rules)=>rules!=null&&rules.Length<=20&&rules.All(r=>r!=null&&Enum.IsDefined(r.Kind)&&Enum.IsDefined(r.Position)&&Enum.IsDefined(r.Case)&&Enum.IsDefined(r.DateSource)&&r.Find!=null&&r.Text!=null&&r.Separator!=null&&r.DateFormat!=null);
    static bool Valid(double v,double max)=>double.IsFinite(v)&&v>=0&&v<=max;
}
