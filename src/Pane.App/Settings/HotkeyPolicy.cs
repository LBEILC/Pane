using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pane.Settings;

internal enum HotkeyUse { GlobalKeyboard, GlobalRestricted, DoubleTap, LocalPanelKey, SendKeysAction }

internal static class HotkeyPolicy
{
    // "memo" = 新建备忘录（老字段 Memo.Hotkey），"memo-open" = 打开备忘录（Memo.OpenHotkey，任务 198）
    internal static readonly string[] Actions = ["launcher", "app-library", "clipboard", "words", "memo", "memo-open", "screenshot",
        "delay-screenshot", "pin", "pins-toggle", "pin-restore", "pin-pass-through", "record", "extract-text"];

    internal static bool IsAppAction(string? id) => id?.StartsWith("app:", StringComparison.Ordinal) == true &&
        !string.IsNullOrWhiteSpace(id[4..]);
    internal static bool IsCommandId(string? id) => id?.StartsWith("command:",StringComparison.Ordinal)==true || id?.StartsWith("system:",StringComparison.Ordinal)==true ||
        id is "screenshot" or "delay-screenshot" or "record-screen" or "recent-files" or "rename" or "power:panel";
    internal static bool IsBindingId(string? id) => IsAppAction(id) || IsCommandId(id);
    internal static bool IsAction(string id) => Actions.Contains(id) || IsBindingId(id);
    internal static bool DoubleTapAction(string id) => id is "launcher" or "app-library" or "clipboard" or "words" or "memo" or "memo-open";
    internal static bool IsFunction(Hotkey? k) => k is { DoubleTap: false, Modifiers: KeyModifiers.None,
        VirtualKey: >= 0x70 and <= 0x7A or >= 0x7C and <= 0x87 };

    internal static bool IsMouse(Hotkey? key) => MouseButton(key) != 0;
    internal static int MouseButton(Hotkey? key) => key is { DoubleTap: false, Modifiers: KeyModifiers.None }
        ? key.VirtualKey switch { 4 => 2, 5 => 4, 6 => 8, _ => 0 } : 0;
    internal static bool IsLocal(Hotkey? key) => IsFunction(key) || IsMouse(key);
    internal static bool IsMouseCandidate(string id, Hotkey? key) => IsAction(id) && IsMouse(key);

    internal static IEnumerable<string> ConfiguredActions(PaneSettings s) =>
        Actions.Concat(s.Launcher.AppHotkeys.Select(a => a.AppId).Where(IsBindingId)).Distinct();

    internal static IEnumerable<string> Owners(PaneSettings s, string? except, Hotkey key) =>
        ConfiguredActions(s).Where(other => other != except && Effective(s, other) == key);

    internal static IEnumerable<string> MouseOwners(PaneSettings s, int button) =>
        ConfiguredActions(s).Where(id => MouseButton(Effective(s,id)) == button && button != 0);

    internal static IEnumerable<string> MouseConflicts(PaneSettings s, int gestures, string id, Hotkey key)
    {
        int button = MouseButton(key);
        if (button == 0) yield break;
        if ((gestures & button) != 0) yield return "gestures";
        if ((int)s.SuperPanel.TriggerButton == button) yield return "super-panel";
        foreach (var owner in Owners(s,id,key)) yield return owner;
    }

    internal static bool DuplicateLocalKey(PaneSettings settings,Hotkey key) => IsLocal(key) &&
        ConfiguredActions(settings).Where(id=>settings.LocalHotkeys.GetValueOrDefault(id)==key).Skip(1).Any();

    internal static Dictionary<int,string> MouseBindings(PaneSettings s,int gestures,Func<string,bool> available)
    {
        Dictionary<int,string> bindings=[];
        foreach(var id in ConfiguredActions(s)){
            if(s.LocalHotkeys.GetValueOrDefault(id) is not {} key)continue;
            int button=MouseButton(key);
            if(button!=0 && !MouseConflicts(s,gestures,id,key).Any() && available(id))
                bindings[button]=id;
        }
        return bindings;
    }

    internal static string ModuleFor(string id) => IsAppAction(id) || IsCommandId(id) && !Actions.Contains(id) ? "launcher" :
        id is "launcher" or "app-library" or "clipboard" or "memo" or "words" ? id : id == "memo-open" ? "memo" : "screenshot";

    internal static bool Allows(Hotkey? key, HotkeyUse use)
    {
        if (key is null || (key.Modifiers & ~(KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Shift | KeyModifiers.Win)) != 0)
            return false;
        if (use == HotkeyUse.DoubleTap) return key.IsValidDoubleTap;
        if (key.DoubleTap || key.VirtualKey is 0 or >= 255) return false;
        if (use is HotkeyUse.LocalPanelKey or HotkeyUse.SendKeysAction) return true;
        if (IsMouse(key)) return use == HotkeyUse.GlobalRestricted;
        // 主键须为键盘按键。过滤鼠标、未分配的 VK、修饰键本身和合成输入标记。
        if (key.VirtualKey is 1 or 2 or >= 4 and <= 7 or 0x0A or 0x0B or 0x0E or 0x0F or >= 0x10 and <= 0x12
            or >= 0x3A and <= 0x40 or 0x5B or 0x5C or 0x5E or >= 0x88 and <= 0x8F
            or >= 0x97 and <= 0x9F or >= 0xA0 and <= 0xA5 or 0xB8 or 0xB9
            or 0xE0 or 0xE7 or 0xE8) return false;
        return key.Modifiers != KeyModifiers.None || use == HotkeyUse.GlobalRestricted && IsFunction(key);
    }

    // Win32 的 Alt/Ctrl 位与模型相反。即使没有修饰键，也保留 MOD_NOREPEAT。
    internal const uint NoRepeat = 0x4000;
    internal static uint RegistrationModifiers(KeyModifiers modifiers) =>
        NoRepeat | ((uint)modifiers & 12) | (((uint)modifiers & 1) << 1) | (((uint)modifiers & 2) >> 1);

    internal static Hotkey? BaseKey(PaneSettings s, string id) => id switch {
        "launcher" => s.Launcher.Hotkey, "clipboard" => s.Clipboard.Hotkey,
        "app-library" => s.AppLibrary.Hotkey ?? AppLibrarySettings.DefaultHotkey,
        "folder-jump" => s.FolderJump.Jump, "folder-menu" => s.FolderJump.Menu,
        "words" => s.Words.Hotkey, "memo" => s.Memo.Hotkey, "memo-open" => s.Memo.OpenHotkey, "screenshot" => s.Screenshot.EffectiveHotkey,
        "delay-screenshot" => s.Screenshot.DelayHotkey, "pin" => s.Screenshot.PinHotkey,
        "pins-toggle" => s.Screenshot.PinsToggleHotkey, "pin-restore" => s.Screenshot.PinRestoreHotkey,
        "pin-pass-through" => s.Screenshot.PinPassThroughHotkey, "record" => s.Screenshot.RecordHotkey,
        "extract-text" => s.Screenshot.ExtractHotkey,
        _ => s.Launcher.AppHotkeys.FirstOrDefault(a => a?.AppId == id)?.Hotkey
    };

    internal static bool IsEditingDuplicate(PaneSettings s, string id, Hotkey candidate) =>
        Owners(s,id,candidate).Any();

    internal static Hotkey? Effective(PaneSettings s, string id)
    {
        if (s.LocalHotkeys.TryGetValue(id, out var local) && IsAction(id) && IsLocal(local)) return local;
        var original = BaseKey(s, id);
        return original?.IsUnset != true && AllowsBase(id, original) ? original : null;
    }

    internal static bool AllowsBase(string id, Hotkey? key) => key?.IsUnset == true || Allows(key, HotkeyUse.GlobalKeyboard) ||
        DoubleTapAction(id) && Allows(key, HotkeyUse.DoubleTap);

    internal static bool ValidStoredBindings(PaneSettings s)
    {
        foreach (var id in Actions) {
            var k = BaseKey(s, id);
            if (k != null && !AllowsBase(id, k)) return false;
        }
        return s.Launcher.AppHotkeys.All(a => a != null && IsBindingId(a.AppId) && Allows(a.Hotkey, HotkeyUse.GlobalKeyboard)) &&
            s.LocalHotkeys.All(p => IsAction(p.Key) && IsLocal(p.Value));
    }

    internal static PaneSettings SetOverride(PaneSettings s, string id, Hotkey? key)
    {
        if (!IsAction(id) || key != null && !IsLocal(key)) throw new ArgumentException(nameof(key));
        var map = new LocalHotkeyOverrides(s.LocalHotkeys);
        if (key == null) map.Remove(id);
        else map[id] = key;
        return s with { LocalHotkeys = map };
    }

    internal static PaneSettings SetBase(PaneSettings s, string id, Hotkey? key)
    {
        var shot = s.Screenshot;
        return id switch {
            "launcher" => s with { Launcher = s.Launcher with { Hotkey = key! } },
            "clipboard" => s with { Clipboard = s.Clipboard with { Hotkey = key! } },
            "app-library" => s with { AppLibrary = s.AppLibrary with { Hotkey = key == AppLibrarySettings.DefaultHotkey ? null : key } },
            "folder-jump" => s with { FolderJump = s.FolderJump with { JumpHotkey = key == FolderJumpSettings.DefaultJump ? null : key } },
            "folder-menu" => s with { FolderJump = s.FolderJump with { MenuHotkey = key == FolderJumpSettings.DefaultMenu ? null : key } },
            "memo" => s with { Memo = s.Memo with { Hotkey = key } },
            "memo-open" => s with { Memo = s.Memo with { OpenHotkey = key } },
            "words" => s with { Words = s.Words with { Hotkey = key } },
            "screenshot" => s with { Screenshot = shot with { Hotkey = key == ScreenshotSettings.DefaultHotkey ? null : key } },
            "delay-screenshot" => s with { Screenshot = shot with { DelayHotkey = key } },
            "pin" => s with { Screenshot = shot with { PinHotkey = key } },
            "pins-toggle" => s with { Screenshot = shot with { PinsToggleHotkey = key } },
            "pin-restore" => s with { Screenshot = shot with { PinRestoreHotkey = key } },
            "pin-pass-through" => s with { Screenshot = shot with { PinPassThroughHotkey = key } },
            "record" => s with { Screenshot = shot with { RecordHotkey = key } },
            "extract-text" => s with { Screenshot = shot with { ExtractHotkey = key } },
            _ => s with { Launcher = s.Launcher with { AppHotkeys = s.Launcher.AppHotkeys.Select(a =>
                a.AppId == id ? a with { Hotkey = key! } : a).ToArray() } }
        };
    }

    internal static PaneSettings Rollback(PaneSettings current, string id, PaneSettings previous, PaneSettings expected)
    {
        if (current.LocalHotkeys.GetValueOrDefault(id) != expected.LocalHotkeys.GetValueOrDefault(id)) return current;
        var oldBase = BaseKey(previous, id);
        var desiredBase = BaseKey(expected, id);
        var currentBase = BaseKey(current, id);
        if (IsBindingId(id) && !Actions.Contains(id) && currentBase == null) return current;
        if (oldBase != desiredBase && currentBase != desiredBase) return current;
        var result = SetOverride(current, id, previous.LocalHotkeys.GetValueOrDefault(id));
        return oldBase == desiredBase ? result : SetBase(result, id, oldBase);
    }

    internal static ScreenshotSettings Screenshot(PaneSettings s) => s.Screenshot with {
        Hotkey = Effective(s, "screenshot") ?? Hotkey.Unset, PinHotkey = Effective(s, "pin"), DelayHotkey = Effective(s, "delay-screenshot"),
        PinsToggleHotkey = Effective(s, "pins-toggle"), PinRestoreHotkey = Effective(s, "pin-restore"),
        PinPassThroughHotkey = Effective(s, "pin-pass-through"), RecordHotkey = Effective(s, "record"),
        ExtractHotkey = Effective(s, "extract-text")
    };
}

// 源生成序列化逐项读取。某个值的类型或修饰键损坏，不影响同表其他动作和 153 迁移标记。
internal sealed class LocalHotkeysConverter : JsonConverter<LocalHotkeyOverrides>
{
    public override LocalHotkeyOverrides Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var result = new LocalHotkeyOverrides();
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
        foreach (var entry in doc.RootElement.EnumerateObject()) {
            if (!HotkeyPolicy.IsAction(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object ||
                !entry.Value.TryGetProperty(nameof(Hotkey.Modifiers), out _)) continue;
            try {
                var key = entry.Value.Deserialize(SettingsJson.Default.Hotkey);
                if (HotkeyPolicy.IsLocal(key)) result[entry.Name] = key!;
            } catch (JsonException) { }
        }
        return result;
    }

    public override void Write(Utf8JsonWriter writer, LocalHotkeyOverrides map, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (id, key) in map) {
            writer.WritePropertyName(id);
            JsonSerializer.Serialize(writer, key, SettingsJson.Default.Hotkey);
        }
        writer.WriteEndObject();
    }
}
