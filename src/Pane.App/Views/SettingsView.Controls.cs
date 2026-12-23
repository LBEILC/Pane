// 设置窗口：控件（开关、按钮、输入框等小部件）（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
using Pane.Localization;
using System.Reflection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Hosting;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Foundation;
using G = Pane.Gestures;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // ================= 控件 =================

    static TextBlock Text(string text, TextBlock proto) => new()
    {
        Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        FontFamily = proto.FontFamily, FontSize = proto.FontSize, Foreground = proto.Foreground,
    };

    SolidColorBrush Accent()
    {
        uint argb = Convert.ToUInt32(app.Glass.Current.AccentColor[1..], 16);
        return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
    }

    PaneSwitch Switch(bool value, Action<bool> changed)
    {
        var s = new PaneSwitch(value, FillProto.Background, FillProto.BorderBrush, Accent());
        s.Toggled += (_, v) => changed(v);
        return s;
    }

    // swap：这个分段一换，下面那几行由另一组顶替（PANE-62，SettingsView.Layout.cs「内容切换」）。点下去马上交接重建，
    // 不等滑块滑完；重建时这个分段整个搬进新页面，滑块接着滑，不被重建截断
    PaneSegmented Seg((string, string)[] options, string value, Action<string> changed, string? swap = null)
    {
        var s = (swap is null ? null : TakeSwapSeg(swap, value))
            ?? new PaneSegmented(options, value, SmallStrongProto, SmallProto, FillProto.Background, FillProto.BorderBrush) { MinWidth = options.Length > 2 ? 220 : 180 };
        s.Changed += (_, v) =>
        {
            if (swap is null) { changed(v); return; }
            BeginSwap(swap, s);
            changed(v);
            if (swapName != null) Later(0);   // 回调里已经直接重建过（交接已开始）就不再排一次
        };
        if (swap is not null) designSegs[swap] = s;
        return s;
    }

    HotkeyBox Hotkey(Settings.Hotkey value, Settings.Hotkey other, Action<Settings.Hotkey> changed, bool doubleTap = false)
    {
        var box = new HotkeyBox(value, SmallProto, KbdProto, FillProto.Background, FillProto.BorderBrush, Accent())
        {
            AllowDoubleTap = doubleTap,
            Validate = h => h == other ? Strings.Settings_Hotkey_Duplicate
                : h.Modifiers == KeyModifiers.Win && h.VirtualKey == 'V' ? (app.WinV is null ? Strings.Settings_Hotkey_WinVOccupied : Strings.Settings_Hotkey_WinVReplacement)
                : null,
        };
        box.Changed += (_, h) => { changed(h); Later(400); };   // 宿主在后台线程重新注册，稍后刷新占用提示
        TrackRecording(box);
        return box;
    }

    readonly Dictionary<string, string> editProblems = new();
    string? startGlobalRecording;

    string ActionName(string id) => id switch {
            "gesture-pause"=>Strings.Settings_Gestures_PauseHotkey,"gestures"=>Strings.Settings_Gestures_Buttons,"super-panel"=>Strings.Settings_Super_Trigger,
            "launcher"=>Strings.Common_Launcher,"clipboard"=>Strings.Common_Clipboard,"words"=>Strings.Module_Words_Name,
            "memo"=>Strings.Memo_NewTitle,"memo-open"=>Strings.Memo_OpenTitle,"screenshot"=>Strings.Screenshot_Title,"pin"=>Strings.Screenshot_Pin,
            "delay-screenshot"=>Strings.Tray_DelayScreenshot,"record"=>Strings.Screenshot_Record,"extract-text"=>Strings.Screenshot_ExtractText,
            "pins-toggle"=>Strings.Settings_Screenshot_PinsToggleHotkey,"pin-restore"=>Strings.Screenshot_RestorePins,
            "pin-pass-through"=>Strings.Settings_Screenshot_PinPassThroughHotkey,
            _=>app.Store.Current.Launcher.AppHotkeys.FirstOrDefault(a=>a.AppId==id)?.Name??id };
    string OwnerMessage(string id)
    {
        string name=ActionName(id);
        var page=id switch {"gesture-pause" or "gestures"=>Strings.Module_Gestures_Name,"super-panel"=>Strings.Common_SuperPanel,_=>Strings.Settings_Hotkeys};
        var module=id switch {"gesture-pause"=>"gestures","gestures" or "super-panel"=>id,_=>HotkeyPolicy.ModuleFor(id)};
        return string.Format(ModuleGate.On(module)?Strings.Settings_Hotkey_Owner:Strings.Settings_Hotkey_OwnerOff,name,page);
    }
    string? OwnerMessages(IEnumerable<string> ids)
    {
        var reasons=ids.Select(OwnerMessage).ToArray();
        return reasons.Length==0?null:string.Join("\n",reasons);
    }
    string? TriggerProblem(int button) => OwnerMessages(HotkeyPolicy.MouseOwners(app.Store.Current,button));
    string? BindingProblem(string id,Settings.Hotkey key)
    {
        var s=app.Store.Current;
        if (!key.DoubleTap && key.Modifiers!=KeyModifiers.None && app.GestureConfig.Settings.PauseHotkey is {} pause &&
            (int)pause.Modifiers==(int)key.Modifiers && pause.VirtualKey==key.VirtualKey)return OwnerMessage("gesture-pause");
        return OwnerMessages(HotkeyPolicy.IsMouse(key)
            ? HotkeyPolicy.MouseConflicts(s,(int)app.GestureConfig.Settings.EnabledButtons,id,key)
            : HotkeyPolicy.Owners(s,id,key));
    }

    string? GlobalProblem(string id)
    {
        if (HotkeyPolicy.Effective(app.Store.Current,id) is {} key && HotkeyPolicy.IsLocal(key)) {
            if(BindingProblem(id,key) is {} conflictReason)return conflictReason;
            if(HotkeyPolicy.IsMouse(key))return app.GestureState switch {
                Pane.Gestures.GestureServiceState.WGesturesRunning=>Strings.Settings_Hotkey_MouseUnavailable,
                Pane.Gestures.GestureServiceState.HookFailed=>Strings.Settings_Gestures_HookFailed,_=>null };
        }
        if (app.HotkeyConflicts.FirstOrDefault(c => c.Target == id) is { } conflict) return ConflictText(conflict);
        if (id.StartsWith("app:", StringComparison.Ordinal) && app.AppHotkeys?.State(id) == AppHotkeyState.Occupied)
            return Strings.Settings_Hotkeys_AppOccupied;
        ScreenshotHotkey? shot = id switch {
            "screenshot" => ScreenshotHotkey.Capture, "pin" => ScreenshotHotkey.Pin, "delay-screenshot" => ScreenshotHotkey.Delay,
            "pins-toggle" => ScreenshotHotkey.PinsToggle, "pin-restore" => ScreenshotHotkey.PinRestore,
            "pin-pass-through" => ScreenshotHotkey.PinPassThroughOff, "record" => ScreenshotHotkey.Record,
            "extract-text" => ScreenshotHotkey.ExtractText, _ => null
        };
        return shot is { } which ? app.Screenshot?.ProblemOf(which) : null;
    }

    Task pendingEdit = Task.CompletedTask;
    void ChangeGlobalHotkey(string id, Settings.Hotkey? key, bool restore = false) =>
        pendingEdit = ChangeGlobalHotkeyAsync(pendingEdit, id, key, restore);

    async Task ChangeGlobalHotkeyAsync(Task previousEdit, string id, Settings.Hotkey? key, bool restore)
    {
        await previousEdit;
        var currentSettings = app.Store.Current;
        var candidate = restore ? HotkeyPolicy.BaseKey(currentSettings, id) : key;
        if (candidate != null && BindingProblem(id,candidate) is {} reason) {
            editProblems[id] = reason;
            Later(0);
            return;
        }
        editProblems.Remove(id);
        try {
            var rejected = await app.Store.ChangeHotkeyAsync(id, key, restore, async () => {
                await app.WaitForHotkeyRegistration();
                return HotkeyPolicy.IsMouse(key) && !restore ? BindingProblem(id,key!)==null : GlobalProblem(id)==null;
            });
            if (rejected != null)
                editProblems[id] = string.Format(Strings.Settings_Hotkey_Taken, HotkeyBox.Text(rejected));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { editProblems[id] = error.Message; }
        Later(0);
    }

    HotkeyBox GlobalBox(string id, Settings.Hotkey? value)
    {
        var box = new HotkeyBox(value ?? new(KeyModifiers.None, 0), SmallProto, KbdProto, FillProto.Background, FillProto.BorderBrush, Accent()) {
            Use = HotkeyUse.GlobalRestricted, AllowDoubleTap = HotkeyPolicy.DoubleTapAction(id),
            Validate = key => {
                if (BindingProblem(id,key) is {} occupied) return occupied;
                return key.Modifiers == KeyModifiers.Win && key.VirtualKey == 'V'
                    ? app.WinV == null ? Strings.Settings_Hotkey_WinVOccupied : Strings.Settings_Hotkey_WinVReplacement : null;
            }
        };
        TrackRecording(box);
        box.Changed += (_, key) => ChangeGlobalHotkey(id, key);
        return box;
    }

    FrameworkElement RestoreHotkey(string id) => IconButton("undo", Strings.Settings_Hotkey_Restore,
        () => ChangeGlobalHotkey(id, null, restore: true));

    // 热键可清除（2026-12-09，任务 196）：内置动作的热键都能清除（存「明确不设」）；有出厂默认值的，和默认不同（包括清除了）时
    // 多一个「恢复默认（Alt+空格）」。本机单键覆盖（193）时先给覆盖的「恢复原快捷键」，不同时出现
    Settings.Hotkey? DefaultHotkeyOf(string id) => id switch
    {
        "launcher" => app.Store.Defaults.Launcher.Hotkey,
        "clipboard" => app.Store.Defaults.Clipboard.Hotkey,
        "screenshot" => ScreenshotSettings.DefaultHotkey,
        "app-library" => AppLibrarySettings.DefaultHotkey,
        "folder-jump" => FolderJumpSettings.DefaultJump,
        "folder-menu" => FolderJumpSettings.DefaultMenu,
        _ => null,
    };

    // 清除后说清还能从哪里打开
    string? UnsetText(string id) => id switch
    {
        "launcher" => app.Store.Current.Launcher.StartKey && (app.Store.Current.Launcher.StartTarget == StartTarget.Launcher || !ModuleGate.On(ModuleIds.AppLibrary)) ? Strings.Settings_Hotkey_LauncherUnsetStart : Strings.Settings_Hotkey_LauncherUnset,
        "clipboard" => Strings.Settings_Hotkey_ClipboardUnset,
        "screenshot" => Strings.Settings_Hotkey_ScreenshotUnset,
        "app-library" => Strings.Settings_Hotkey_AppLibraryUnset,
        "folder-jump" or "folder-menu" => Strings.Settings_Gestures_HotkeyUnset,
        _ => null,
    };

    static string KeyText(Settings.Hotkey key) => HotkeyBox.Text(key).Replace("Space", Strings.Common_SpaceKey);

    FrameworkElement RestoreDefaultButton(string id, Settings.Hotkey def) => IconButton("undo", string.Format(Strings.Settings_Hotkey_RestoreDefault, KeyText(def)), () => {
        editProblems.Remove(id);
        try { app.Store.RestoreDefaultHotkey(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { editProblems[id] = error.Message; }
        Later(0);
    });

    FrameworkElement ClearButton(string id) => IconButton("close", Strings.Common_ClearValue, () => {
        editProblems.Remove(id);
        try { app.Store.ClearHotkey(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { editProblems[id] = error.Message; }
        Later(0);
    });

    FrameworkElement GlobalRow(string id, string label, string? description, string? unset = null)
    {
        var s = app.Store.Current;
        var value = HotkeyPolicy.Effective(s, id);
        var problem = GlobalProblem(id);
        var note = editProblems.GetValueOrDefault(id);
        if (problem != null) note = note == null ? problem : note + " · " + problem;
        bool builtIn = HotkeyPolicy.Actions.Contains(id);
        var def = DefaultHotkeyOf(id);
        var restoreDefault = def != null && !s.LocalHotkeys.ContainsKey(id) && value != def ? RestoreDefaultButton(id, def) : null;
        if (value == null && startGlobalRecording != id)
        {
            var set = Button(Strings.Common_Settings, "plus", () => { startGlobalRecording = id; Render(); });
            return restoreDefault == null ? Row(label, note ?? UnsetText(id) ?? unset, set) : Row(label, note ?? UnsetText(id) ?? unset, set, restoreDefault);
        }
        var box = GlobalBox(id, value);
        if (startGlobalRecording == id) {
            box.Loaded += (_, _) => { if (startGlobalRecording == id) { startGlobalRecording = null; box.Record(); } };
            box.RecordingChanged += (_, on) => { if (!on) Later(0); };
        }
        var controls = new List<FrameworkElement> { box };
        if (s.LocalHotkeys.ContainsKey(id)) controls.Add(RestoreHotkey(id));
        if (value != null && builtIn) controls.Add(ClearButton(id));
        else if (unset != null && value != null) controls.Add(IconButton("close", Strings.Common_ClearValue, () => ChangeGlobalHotkey(id, null)));
        if (restoreDefault != null) controls.Add(restoreDefault);
        if (note != null) description = note;
        if (HotkeyPolicy.IsLocal(value)) description = description == null ? HotkeyBox.Risk(value) :
            description + "\n" + HotkeyBox.Risk(value);
        return Row(label, description, controls);
    }

    // 正在录入的热键框（issue 102）：录入时宿主暂停全局热键，应用快捷键的状态跟着全变「未生效」、触发整页重建，
    // 正在录入的框被换成新的、按下的组合键无处可去——用户看到的就是「改不了，被锁定成自动配的键」。
    // 录入期间推迟重建（Render 里拦），录完再补一次。
    HotkeyBox? recordingBox;
    internal bool RecordingFunctionKey => recordingBox?.Use == HotkeyUse.GlobalRestricted;
    [System.Runtime.InteropServices.DllImport("user32")] static extern int GetMessageTime();
    int recordedReleaseTime;
    ushort releasedSide;
    // 捕获在提交前释放。系统处理同一条松开消息时仍可能生成前进或后退命令。
    internal ushort RecordingMouseKey => recordingBox?.CapturedMouseKey is ushort held && held!=0 ? held :
        recordedReleaseTime==GetMessageTime()?releasedSide:(ushort)0;
    bool renderAfterRecording;

    void TrackRecording(HotkeyBox box)
    {
        box.MouseReleasedForRecording += key=>{releasedSide=key;recordedReleaseTime=GetMessageTime();};
        box.RecordingChanged += (_, on) => {
            if (on) recordingBox = box;
            else if (recordingBox == box) {
                recordingBox = null;
                app.SetHotkeysSuspended(false);
                if (renderAfterRecording) { renderAfterRecording = false; Later(0); }
            }
        };
        box.WaitForSuspension = async () => {
            // 等上一项确认注册或回滚之后再暂停，避免快速切到下一行时丢失竞争结果。
            await pendingEdit;
            if (recordingBox != box) return;
            app.SetHotkeysSuspended(true);
            await app.WaitForHotkeyRegistration();
        };
    }

    // 注册失败 = 被占用
    static string ConflictText(HotkeyConflict c) => string.Format(Strings.Settings_Hotkey_Occupied, (object?)(HotkeyBox.Text(c.Hotkey).Replace("Space", Strings.Common_SpaceKey)));

    // 开发和试用时 PANE_DEV_HOTKEYS 会改掉实际注册的键，照实说明
    static string? DevHotkey(string name)
    {
        var text = Environment.GetEnvironmentVariable("PANE_DEV_HOTKEYS");
        if (string.IsNullOrWhiteSpace(text)) return null;
        var pair = text.Split(';').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == name);
        return pair == null ? null : string.Format(Strings.Settings_Hotkey_DevelopmentOverride, (object?)(pair[1]));
    }

    Border Swatch(string color, string name, bool selected)
    {
        uint argb = Convert.ToUInt32(color[1..], 16);
        var c = Windows.UI.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        // 原型：选中时外面隔 2px 再套一圈 2px 同色环
        var ring = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(2), BorderBrush = selected ? new SolidColorBrush(c) : null, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        ring.Child = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = new SolidColorBrush(c), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 255, 255, 255)), BorderThickness = new Thickness(1) };
        ToolTipService.SetToolTip(ring, name);
        ring.Tapped += (_, _) => SaveGeneral(x => x with { AccentColor = color });
        return ring;
    }

    Border Chip(string text) => new()
    {
        Height = 20, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
        Background = SelectedProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        Child = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = SmallProto.Foreground },
    };

    // 强调色小标签（原型 <pane-tag kind="accent">）：档位上的「限时至12月25日」。尺寸同 Chip；
    // 字是强调色混 20% 正文色（深色下提亮、浅色下压暗），底是强调色 14%
    Border AccentChip(string text)
    {
        var accent = Accent().Color;
        var body = (LabelProto.Foreground as SolidColorBrush)?.Color ?? accent;
        byte Mix(byte a, byte b) => (byte)Math.Round(a * 0.8 + b * 0.2);
        return new()
        {
            Height = 20, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x24, accent.R, accent.G, accent.B)),
            Child = new TextBlock
            {
                Text = text, VerticalAlignment = VerticalAlignment.Center, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, Mix(accent.R, body.R), Mix(accent.G, body.G), Mix(accent.B, body.B))),
            },
        };
    }

    FrameworkElement Status(bool ok, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new PaneIcon { Glyph = ok ? "check" : "warn", Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(ok ? Windows.UI.Color.FromArgb(255, 0x30, 0xa4, 0x6c) : Windows.UI.Color.FromArgb(255, 0xf5, 0xa5, 0x24)) });
        row.Children.Add(Text(text, SmallProto));
        return row;
    }

    Button Button(string text, string? glyph, Action click)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (glyph != null) content.Children.Add(new PaneIcon { Glyph = glyph, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Foreground = LabelProto.Foreground });
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Style = ButtonProto.Style, Height = PaneTokens.ControlSm, Content = content };
        b.Click += (_, _) => click();
        return b;
    }

    Button IconButton(string glyph, string tip, Action click)
    {
        var b = new Button { Style = IconButtonProto.Style, Content = new PaneIcon { Glyph = glyph, Width = 15, Height = 15, Foreground = IconProto.Foreground } };
        ToolTipService.SetToolTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    // 不靠 IsEnabledChanged：元素还没进树时它不一定触发
    static void Enable(Control c, bool on) { c.IsEnabled = on; c.Opacity = on ? 1 : 0.4; }
}
