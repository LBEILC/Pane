// 设置窗口：剪贴板 →「面板快捷键」（设计负责人，2026-12-01，PANE-24「剪贴板二期」，docs/design.md「剪贴板二期」，原型 prototype/settings.html#clipboard）。
// 面板里能改的操作一行一个：录键框 + 清除；清掉的写成 null（「未设置」+「设置」按钮，点了直接进入录入）。
// ↑ ↓、Enter、Esc、Alt+1～9、打字搜索固定不改，组说明里写明。冲突：和固定键、和别的操作、和搜索框的编辑键、会挡住打字的单键都不行。
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;
using Microsoft.UI.Xaml;

namespace Pane.Views;

public sealed partial class SettingsView
{
    string? clipKeyRecording;   // 正在给哪一项录新键（原来是「未设置」）

    static string ClipKeyName(string action) => action switch
    {
        ClipKeyActions.PlainPaste => Strings.Settings_ClipKey_PlainPaste,
        ClipKeyActions.Copy => Strings.Settings_ClipKey_Copy,
        ClipKeyActions.More => Strings.Launcher_MoreActions,
        ClipKeyActions.Pin => Strings.Settings_ClipKey_Pin,
        ClipKeyActions.PinPanel => Strings.Clipboard_PinPanel,
        ClipKeyActions.Tags => Strings.Clipboard_Tags,
        ClipKeyActions.Edit => Strings.Common_Edit,
        // 内容像 JSON 的条目上同一个键打开 JSON 工具（issue 135）
        ClipKeyActions.Words => ModuleGate.On(Contracts.ModuleIds.Words) ? Strings.Words_Open : Strings.Module_Json_Name,
        ClipKeyActions.Send => Strings.Clipboard_SendToLauncher,
        ClipKeyActions.Delete => Strings.Common_Delete,
        ClipKeyActions.NextFilter => Strings.Clipboard_NextFilter,
        ClipKeyActions.PrevFilter => Strings.Clipboard_PrevFilter,
        ClipKeyActions.PinToScreen => Strings.Clipboard_PinToScreen,
        _ => action,
    };

    void RenderClipboardKeys(ClipboardSettings c)
    {
        var rows = new List<FrameworkElement>();
        foreach (var action in ClipKeyActions.All)
        {
            // 依赖的能力停用时不列：交给启动器、分词、贴到屏幕
            if (action == ClipKeyActions.Send && !ModuleGate.On(Contracts.ModuleIds.Launcher)
                || action == ClipKeyActions.Words && !ModuleGate.On(Contracts.ModuleIds.Words) && !ModuleGate.On(Contracts.ModuleIds.Json)
                || action == ClipKeyActions.PinToScreen && !ModuleGate.On(Contracts.ModuleIds.Screenshot)) continue;
            var name = ClipKeyName(action);
            var key = c.KeyFor(action);
            bool changed = c.Keys.ContainsKey(action);
            var reset = IconButton("undo", Strings.Common_ResetDefaults, () => { SaveClipboard(x => x with { Keys = Without(x.Keys, action) }); Render(); });
            if (key is null && clipKeyRecording != action)
            {
                var set = Button(Strings.Common_Settings, "plus", () => { clipKeyRecording = action; Render(); });
                rows.Add(changed ? Row(name, Strings.Settings_Gestures_HotkeyUnset, set, reset) : Row(name, Strings.Settings_Gestures_HotkeyUnset, set));
                continue;
            }
            var box = new HotkeyBox(key ?? new Settings.Hotkey(KeyModifiers.None, 0), SmallProto, KbdProto, FillProto.Background, FillProto.BorderBrush, Accent())
            {
                Use = HotkeyUse.LocalPanelKey,
                Validate = h => ClipKeyProblem(app.Store.Current.Clipboard, action, h),
            };
            TrackRecording(box);   // 录入时暂停全局热键、推迟整页重建（issue 102）
            box.Changed += (_, h) => { clipKeyRecording = null; SaveClipboard(x => x with { Keys = With(x.Keys, action, h) }); Later(); };
            box.RecordingChanged += (_, on) => { if (!on && clipKeyRecording == action) { clipKeyRecording = null; Later(); } };
            if (clipKeyRecording == action) box.Loaded += (_, _) => box.Record();
            var clear = IconButton("close", Strings.Common_ClearValue, () => { SaveClipboard(x => x with { Keys = With(x.Keys, action, null) }); Render(); });
            var tools = new List<FrameworkElement> { box, clear };
            if (changed) tools.Add(reset);
            rows.Add(Row(name, null, tools));
        }
        if (c.Keys.Count > 0)
            rows.Add(Row(Strings.Settings_ClipKey_ResetAll, null, Button(Strings.Common_ResetDefaults, "refresh", () => { SaveClipboard(x => x with { Keys = [] }); Render(); })));
        Group(Strings.Settings_ClipKey_Group, rows.ToArray(), Strings.Settings_ClipKey_GroupNote);
    }

    static Dictionary<string, Settings.Hotkey?> With(Dictionary<string, Settings.Hotkey?> keys, string action, Settings.Hotkey? value)
    {
        var map = new Dictionary<string, Settings.Hotkey?>(keys);
        if (value == ClipKeyActions.Default(action)) map.Remove(action); else map[action] = value;   // 改回默认就不记
        return map;
    }

    static Dictionary<string, Settings.Hotkey?> Without(Dictionary<string, Settings.Hotkey?> keys, string action)
    {
        var map = new Dictionary<string, Settings.Hotkey?>(keys);
        map.Remove(action);
        return map;
    }

    // 面板快捷键的冲突（PANE-24）：返回 null = 能用
    static string? ClipKeyProblem(ClipboardSettings c, string action, Settings.Hotkey h)
    {
        const ushort Tab = 0x09, Enter = 0x0D, Esc = 0x1B, Up = 0x26, Down = 0x28, Insert = 0x2D, Delete = 0x2E, F1 = 0x70, F24 = 0x87;
        var m = h.Modifiers;
        bool ctrl = m.HasFlag(KeyModifiers.Ctrl), alt = m.HasFlag(KeyModifiers.Alt), win = m.HasFlag(KeyModifiers.Win);
        var vk = h.VirtualKey;
        if (win) return Strings.Settings_ClipKey_NoWin;
        // 固定的键：↑ ↓ Enter Esc（不带 Ctrl / Alt）、Alt+1～9
        if (!ctrl && !alt && vk is Up or Down or Esc || m == KeyModifiers.None && vk == Enter) return string.Format(Strings.Settings_ClipKey_Fixed, (object?)HotkeyBox.Text(h));
        if (alt && !ctrl && vk is >= 0x31 and <= 0x39) return Strings.Settings_ClipKey_QuickPaste;
        // 搜索框的编辑键。Ctrl+C 留给「复制」（PANE-55，默认就是它；搜索框里有选中文字时仍复制文字），别的操作不能用
        if (m == KeyModifiers.Ctrl && vk is (ushort)'A' or (ushort)'C' or (ushort)'V' or (ushort)'X' or (ushort)'Z' or (ushort)'Y'
            && !(vk == (ushort)'C' && action == ClipKeyActions.Copy))
            return string.Format(Strings.Settings_ClipKey_EditKey, (object?)HotkeyBox.Text(h));
        // 不带 Ctrl / Alt 的只能是 Tab、Delete、Insert、F 键（可带 Shift），或 Shift+Enter；其余会挡住打字搜索
        if (!ctrl && !alt && !(vk is Tab or Delete or Insert or >= F1 and <= F24 || vk == Enter && m == KeyModifiers.Shift))
            return Strings.Settings_ClipKey_NeedsModifier;
        foreach (var other in ClipKeyActions.All)
            if (other != action && c.KeyFor(other) == h) return string.Format(Strings.Settings_ClipKey_Duplicate, (object?)ClipKeyName(other));
        return null;
    }
}
