// 设置窗口：鼠标手势（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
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
    // ================= 鼠标手势 =================

    static readonly string[] ArrowGlyphs = ["U", "9", "R", "3", "D", "1", "L", "7"]; // 顺序同 GestureDirection
    G.ImportPreview? importPreview;
    string? importStatus;
    bool importOk;
    string? gestureError;

    void RenderGesture()
    {
        G.GestureConfig config;
        try { config = app.GestureConfig; }
        catch (Exception)
        {
            Group(null, Row(Strings.Settings_Gestures_LoadFailed, Strings.Settings_Gestures_LoadFailedDescription, Status(false, Strings.Settings_Gestures_InvalidConfiguration)));
            RenderImport();
            return;
        }
        var st = config.Settings;

        var state = app.GestureState switch
        {
            G.GestureServiceState.WGesturesRunning => Strings.Settings_Gestures_Conflict,
            G.GestureServiceState.HookFailed => Strings.Settings_Gestures_HookFailed,
            G.GestureServiceState.Paused => Strings.Settings_Gestures_Paused,
            _ => null,
        };

        int buttons = System.Numerics.BitOperations.PopCount((uint)st.EnabledButtons);
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (b, name) in new[] { (G.GestureButton.Right, Strings.Settings_Gestures_RightButton), (G.GestureButton.Middle, Strings.Settings_Gestures_MiddleButton), (G.GestureButton.X1, Strings.Settings_Gestures_BackButton), (G.GestureButton.X2, Strings.Settings_Gestures_ForwardButton) })
        {
            bool has = st.EnabledButtons.HasFlag(b);
            chips.Children.Add(ToggleChip(name, null, has, buttons == 1, v => SaveGestureSettings(x => x with { EnabledButtons = v ? x.EnabledButtons | b : x.EnabledButtons & ~b }, render: true)));
        }

        var trail = Switch(st.ShowTrail, v => SaveGestureSettings(x => x with { ShowTrail = v }, render: true, delay: true));
        var fade = Switch(st.FadeTrail, v => SaveGestureSettings(x => x with { FadeTrail = v }));
        var hint = Switch(st.ShowCommandName, v => SaveGestureSettings(x => x with { ShowCommandName = v }));
        var fullscreen = Switch(st.PauseInFullscreen, v => SaveGestureSettings(x => x with { PauseInFullscreen = v }));
        Enable(fade, st.ShowTrail);

        var rows = new List<FrameworkElement>();
        if (state != null) rows.Add(Row(Strings.Settings_Gestures_Status, null, Status(false, state)));
        rows.Add(Row(Strings.Settings_Gestures_Buttons, Strings.Settings_Gestures_ButtonsDescription, chips));
        rows.Add(Row(Strings.Settings_Gestures_ShowTrail, null, trail));
        rows.Add(Row(Strings.Settings_Gestures_TrailFade, Strings.Settings_Gestures_TrailFadeDescription, fade));
        rows.Add(Row(Strings.Settings_Gestures_ShowHint, Strings.Settings_Gestures_ShowHintDescription, hint));
        rows.Add(Row(Strings.Settings_Gestures_PauseFullscreen, Strings.Settings_Gestures_PauseFullscreenDescription, fullscreen));
        rows.Add(PauseHotkeyRow(st.PauseHotkey));
        if (gestureError != null) rows.Add(Row(Strings.Common_NotSaved, null, Status(false, gestureError)));
        Group(Strings.Settings_Gestures_Basic, rows.ToArray());

        // 编辑中的那一行换成编辑器；新加的编辑器顶替最后的「添加手势」。收起时编辑器收回成被顶替的那一行（Reveal 的 swap）。
        // 编辑已有手势时「添加手势」照常留着（2026-12-10，同超级面板的快捷动作）：原来藏起来，取消后它在一帧里冒出来
        // 保存（2026-12-10）：编辑器同样先收回成那一行（改过的按存好的现建），新加的手势再在「添加手势」上面长出来（Appear）
        FrameworkElement GlobalRow(G.GestureBinding g, int i) => ListRow(Arrows(g), Text(g.Name, LabelProto), GestureSub(g), false,
            IconButton("chev-r", Strings.Common_Edit, () => EditGesture(i)),
            IconButton("close", Strings.Settings_Gestures_Delete, () => { draft = null; SaveGestures(x => x with { Global = x.Global.Where((_, j) => j != i).ToArray() }); }));
        FrameworkElement AddGlobal() => AddRow(Button(Strings.Settings_Gestures_Add, "plus", () => EditGesture(-1)));
        FrameworkElement Saved(G.GestureBinding g, int i) => GlobalRow(app.GestureConfig.Global is { } now && i < now.Count ? now[i] : g, i);
        var list = config.Global.Select((g, i) => draft is { App: < 0 } d && d.Index == i ? Reveal("gesture", [GestureEditor(d, config)], () => Saved(g, i))
            : Appear(GestureId(-1, i), GlobalRow(g, i))).ToList();
        list.Add(draft is { App: < 0, Index: < 0 } fresh ? Reveal("gesture", [GestureEditor(fresh, config)], AddGlobal) : AddGlobal());
        // 演示预览 PANE_DESIGN_REVEAL=gesture（加 :save 第二下改成填好演示手势保存）
        DesignEditor("gesture", () => draft is { App: < 0, Index: < 0 }, () => EditGesture(-1), "gesture", () => draft = null, () =>
        {
            if (draft is not { } d) return;
            d.Directions = [G.GestureDirection.Left, G.GestureDirection.Up, G.GestureDirection.Right, G.GestureDirection.Down, G.GestureDirection.Left];
            d.Command = new G.TaskSwitchCommand();
            d.Name = "演示";   // 不翻译：演示数据
            SaveDraft(d);
        });
        Group(string.Format(Strings.Settings_Gestures_Count, (object?)(config.Global.Count)), list.ToArray(),
            Strings.Settings_Gestures_PatternDescription);

        RenderGestureApps(config);
        RenderImport();
    }

    // 按程序设置（2026-10-30，用户提：每个软件单独配置）：每个程序选启用 / 禁用；启用的可以展开，
    // 就地增删改这个程序专用的手势（编辑器同全局）。和全局一样的手势允许，这个程序里用专用的，列表里注明覆盖了哪个
    int openApp = -1;
    void RenderGestureApps(G.GestureConfig config)
    {
        if (openApp >= config.Apps.Count || openApp >= 0 && config.Apps[openApp].Mode == G.AppRuleMode.Disabled) openApp = -1;
        var rows = new List<FrameworkElement>();
        for (int i = 0; i < config.Apps.Count; i++)
        {
            var a = config.Apps[i];
            int at = i;
            var name = Path.GetFileNameWithoutExtension(a.ExePath) + (a.WindowClass is { } wc ? $"（{wc}）" : "");
            var sub = a.Mode == G.AppRuleMode.Disabled ? Strings.Settings_Gestures_ProgramDisabled
                : a.Bindings.Count > 0 ? string.Format(Strings.Settings_Gestures_ProgramCount, (object?)(a.Bindings.Count)) : Strings.Settings_Gestures_ProgramInherit;
            var mode = Seg([("on", Strings.Common_Enable), ("off", Strings.Common_Disable)], a.Mode == G.AppRuleMode.Disabled ? "off" : "on", v =>
            {
                G.GestureConfig Set(G.GestureConfig x) => x with { Apps = x.Apps.Select((r, j) => j == at ? r with { Mode = v == "off" ? G.AppRuleMode.Disabled : G.AppRuleMode.InheritAndOverride } : r).ToArray() };
                // 展开着改成「停用」：先存、手势明细先收起再重建（PANE-62 排查，原来明细一帧消失）
                if (v == "off" && openApp == at) { SaveGestures(Set, render: false); Collapse("app", () => { openApp = -1; if (draft is { App: >= 0 }) draft = null; Render(); }); }
                else SaveGestures(Set, render: true, delay: true);
            });
            mode.MinWidth = 140;
            bool open = openApp == i;
            var tail = new List<FrameworkElement> { mode };
            if (a.Mode != G.AppRuleMode.Disabled)
            {
                bool opening = open && revealKey == "app";
                var chevron = new PaneIcon { Glyph = "chev-d", Width = 15, Height = 15, Foreground = IconProto.Foreground, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform { Angle = open && !opening ? 180 : 0 } };
                if (opening) chevron.Loaded += (_, _) => SpinChevron(chevron, 180);
                var expand = new Button { Style = IconButtonProto.Style, Content = chevron };
                ToolTipService.SetToolTip(expand, open ? Strings.Common_Collapse : Strings.Settings_Gestures_ProgramBindings);
                void ToggleApp()
                {
                    if (open) { SpinChevron(chevron, 0); Collapse("app", () => { openApp = -1; if (draft is { App: >= 0 }) draft = null; Render(); }); }
                    else { openApp = at; if (draft is { App: >= 0 }) draft = null; revealKey = "app"; Render(); }
                }
                expand.Click += (_, _) => ToggleApp();
                if (!designToggles.ContainsKey("app") || open) designToggles["app"] = ToggleApp;   // 演示：第一个启用的程序，展开后换成它自己的收起
                tail.Add(expand);
            }
            tail.Add(IconButton("close", Strings.Common_Remove, () =>
            {
                openApp = -1;
                if (draft is { App: >= 0 }) draft = null;
                SaveGestures(x => x with { Apps = x.Apps.Where((_, j) => j != at).ToArray() });
            }));
            rows.Add(ListRow("app", name, sub, false, tail.ToArray()));
            if (open) rows.Add(Reveal("app", AppBindingRows(config, at)));
        }
        rows.Add(AddRow(Button(Strings.Settings_Gestures_AddProgram, "plus", async () =>
        {
            if (await PickProgram() is not { } exe) return;
            SaveGestures(x => x.Apps.Any(r => string.Equals(r.ExePath, exe, StringComparison.OrdinalIgnoreCase) && r.WindowClass == null) ? x
                : x with { Apps = [.. x.Apps, new G.AppRule(exe, null, G.AppRuleMode.Disabled, [])] });
        })));
        Group(Strings.Settings_Gestures_Programs, rows.ToArray(), Strings.Settings_Gestures_ProgramsDescription);
    }

    // 展开的程序：它的专用手势（缩进一格，和程序行区分），编辑中的那一行换成编辑器，末尾「添加专用手势」
    List<FrameworkElement> AppBindingRows(G.GestureConfig config, int appIndex)
    {
        var rule = config.Apps[appIndex];
        var rows = new List<FrameworkElement>();
        for (int k = 0; k < rule.Bindings.Count; k++)
        {
            var b = rule.Bindings[k];
            int at = k;
            FrameworkElement Binding() => BindingRow(app.GestureConfig.Apps is { } now && appIndex < now.Count && at < now[appIndex].Bindings.Count ? now[appIndex].Bindings[at] : b);
            FrameworkElement BindingRow(G.GestureBinding b)
            {
                var covered = config.Global.FirstOrDefault(g => G.GestureMatcher.Same(g.Pattern, b.Pattern));
                var sub = covered != null ? string.Format(Strings.Settings_Gestures_OverrideDescription, GestureSub(b), covered.Name) : GestureSub(b);
                var row = ListRow(Arrows(b), Text(b.Name, LabelProto), sub, false,
                    IconButton("chev-r", Strings.Common_Edit, () => EditGesture(at, appIndex)),
                    IconButton("close", Strings.Settings_Gestures_DeleteProgramBinding, () =>
                    {
                        draft = null;
                        SaveGestures(x => x with { Apps = x.Apps.Select((r, j) => j == appIndex ? r with { Bindings = r.Bindings.Where((_, n) => n != at).ToArray() } : r).ToArray() });
                    }));
                row.Margin = new Thickness(28, 0, 0, 0);
                return row;
            }
            rows.Add(draft is { } d && d.App == appIndex && d.Index == k ? Reveal("gesture", [GestureEditor(d, config)], Binding) : Appear(GestureId(appIndex, k), BindingRow(b)));
        }
        // 同全局：编辑已有的专用手势时「添加专用手势」照常留着，新加的编辑器顶替它
        FrameworkElement Add()
        {
            var add = AddRow(Button(Strings.Settings_Gestures_AddProgramBinding, "plus", () => EditGesture(-1, appIndex)));
            add.Margin = new Thickness(28, 0, 0, 0);
            return add;
        }
        rows.Add(draft is { Index: < 0 } fresh && fresh.App == appIndex ? Reveal("gesture", [GestureEditor(fresh, config)], Add) : Add());
        return rows;
    }

    // 暂停热键可以不设；设了之后能改、能清除
    FrameworkElement PauseHotkeyRow(G.KeyChord? chord)
    {
        var label = Strings.Settings_Gestures_PauseHotkey;
        if (chord is not { } k)
            return Row(label, Strings.Settings_Gestures_HotkeyUnset, Button(Strings.Common_Settings, "plus", () => SaveGestureSettings(x => x with { PauseHotkey = new G.KeyChord(G.KeyModifiers.Ctrl | G.KeyModifiers.Alt, 'G') }, render: true)));
        var box = Hotkey(new Settings.Hotkey((KeyModifiers)(int)k.Modifiers, k.VirtualKey), app.Store.Current.Launcher.Hotkey,
            h => SaveGestureSettings(x => x with { PauseHotkey = new G.KeyChord((G.KeyModifiers)(int)h.Modifiers, h.VirtualKey) }));
        var validate=box.Validate;
        box.Validate=h=>OwnerMessages(HotkeyPolicy.Owners(app.Store.Current,null,h))??validate?.Invoke(h);
        return Row(label, null, box, IconButton("close", Strings.Common_ClearValue, () => SaveGestureSettings(x => x with { PauseHotkey = null }, render: true)));
    }

    // 方向箭头列：定宽，各行的名字对齐（最多 4 段，WGestures 导入的老手势可能更长，超出就挤）
    FrameworkElement Arrows(G.GestureBinding g)
    {
        var arrows = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Width = 92 };
        foreach (var d in g.Pattern.Directions)
            arrows.Children.Add(new PaneIcon { Glyph = ArrowGlyphs[(int)d], Width = 16, Height = 16, StrokeWidth = 2.2, Foreground = LabelProto.Foreground });
        if (g.Pattern.Directions.Count == 0) arrows.Children.Add(Text(Strings.Settings_Gestures_NoDirection, DescProto));
        return arrows;
    }

    static string GestureSub(G.GestureBinding g)
    {
        var parts = PatternParts(g.Pattern);
        parts.Add(CommandText(g.Command));
        return string.Join(" · ", parts);
    }

    // 触发键（右键不写）和修饰动作的文字；手势行副标题和导入预览共用
    static List<string> PatternParts(G.GesturePattern pattern)
    {
        var parts = new List<string>();
        if (pattern.Button != G.GestureButton.Right)
            parts.Add(pattern.Button switch { G.GestureButton.Middle => Strings.Settings_Gestures_MiddleButton, G.GestureButton.X1 => Strings.Settings_Gestures_BackButton, G.GestureButton.X2 => Strings.Settings_Gestures_ForwardButton, _ => pattern.Button.ToString() });
        if (pattern.Modifier != G.GestureModifier.None)
            parts.Add(pattern.Modifier switch
            {
                G.GestureModifier.WheelUp => Strings.Settings_Gestures_WheelUp, G.GestureModifier.WheelDown => Strings.Settings_Gestures_WheelDown,
                G.GestureModifier.LeftClick => Strings.Settings_Gestures_LeftClick, G.GestureModifier.MiddleClick => Strings.Settings_Gestures_MiddleClick,
                G.GestureModifier.X1Click => Strings.Settings_Gestures_BackClick, G.GestureModifier.X2Click => Strings.Settings_Gestures_ForwardClick, _ => "",
            });
        return parts;
    }

    // 导入预览里的一条手势：方向写成箭头字符（列表是纯文字），后面接触发键和修饰动作
    static readonly string[] ArrowText = ["↑", "↗", "→", "↘", "↓", "↙", "←", "↖"]; // 顺序同 GestureDirection
    static string PatternText(G.GesturePattern p)
    {
        var parts = PatternParts(p);
        parts.Insert(0, p.Directions.Count > 0 ? string.Concat(p.Directions.Select(d => ArrowText[(int)d])) : Strings.Settings_Gestures_NoDirection);
        return string.Join(" · ", parts);
    }

    // 导入预览的明细（161）：最多列 12 条，其余说「还有 N 项」
    static string ImportList(IEnumerable<string> lines)
    {
        var all = lines.ToList();
        return string.Join("\n", all.Take(12)) + (all.Count > 12 ? "\n" + string.Format(Strings.Settings_Gestures_ImportMore, (object?)(all.Count - 12)) : "");
    }

    static string CommandText(G.GestureCommand c) => c switch
    {
        G.HotkeyCommand h => string.Format(Strings.Settings_Gestures_HotkeyDescription, string.Join(" ", h.Chords.Select(k => HotkeyBox.Text(new Settings.Hotkey((KeyModifiers)(int)k.Modifiers, k.VirtualKey))))),
        G.SendTextCommand => Strings.Settings_Gestures_SendText,
        G.WebSearchCommand => Strings.Settings_Gestures_WebSearch,
        G.RunCommand => Strings.Settings_Gestures_Run,
        G.WindowCommand w => string.Format(Strings.Settings_Gestures_WindowAction, w.Action switch
        {
            G.WindowAction.MaximizeRestore => Strings.Settings_Gestures_Maximize, G.WindowAction.Minimize => Strings.Settings_Gestures_Minimize, G.WindowAction.Close => Strings.Settings_Gestures_Close,
            G.WindowAction.ToggleTopmost => Strings.Settings_Gestures_Topmost, G.WindowAction.SnapLeft => Strings.Settings_Gestures_SnapLeft, _ => Strings.Settings_Gestures_SnapRight,
        }),
        G.VolumeCommand v => v.Action switch
        {
            G.VolumeAction.Up => Strings.Settings_Gestures_VolumeUp, G.VolumeAction.Down => Strings.Settings_Gestures_VolumeDown, G.VolumeAction.ToggleMute => Strings.Settings_Gestures_Mute, _ => Strings.Settings_Gestures_WheelVolume,
        },
        G.TaskSwitchCommand => Strings.Settings_Gestures_SwitchWindow,
        G.OpenCommand o => string.Format(Strings.Settings_Gestures_OpenTarget, Path.GetFileName(o.Target) is { Length: > 0 } f ? f : o.Target),
        G.PauseGesturesCommand => Strings.Settings_Gestures_Pause,
        G.ScreenshotCommand => Strings.Screenshot_Title,
        _ => Strings.Settings_Gestures_NoOp,
    };

    IReadOnlyList<string> importSearched = [];
    // 从 WGestures 导入：先预览（只读它的配置文件），确认后整套替换
    bool designImportShown;
    void RenderImport()
    {
        // 设计预览（只在演示模式）：PANE_DESIGN_WG_IMPORT=配置文件路径，打开时直接显示这份配置的导入预览（看 161 的明细排版）
        if (!designImportShown && Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_WG_IMPORT") is { Length: > 0 } wgFile)
        {
            designImportShown = true;
            try { importPreview = app.PreviewWGestures(wgFile); } catch (Exception e) { importStatus = e.Message; importOk = false; }
        }
        // 导入预览（2026-12-10）：预览和明细顶替「从 WGestures 导入」那一行展开（Reveal 的 swap），「取消」「导入」后收回成它（导入后那一行写结果）；
        // 原来直接重建，明细几行一下子出现 / 消失
        FrameworkElement Idle()
        {
            void Load(string? path)
            {
                try
                {
                    importPreview = app.PreviewWGestures(path);
                    if (importPreview == null) { importStatus = Strings.Settings_Gestures_ImportNotFound; importOk = false; importSearched = app.WGesturesSearched; }
                    else { importStatus = null; importSearched = []; revealKey = "wg-import"; }
                }
                catch (Exception e) { importStatus = string.Format(Strings.Settings_Gestures_ImportReadError, e.Message); importOk = false; importSearched = []; }
                Render();
            }
            var find = Button(Strings.Settings_Gestures_FindConfig, "search", () => Load(null));
            // 找不到时手动选（043）：WGestures 数据目录里的 gestures.wg2 / gestures.wg，或在 WGestures 里「导出」的 .wgb；161 起加 WGestures 2 导出的 .wg28bw
            var pick = Button(Strings.Settings_Gestures_ChooseConfig, "folder", async () =>
            {
                try
                {
                    if (await FolderPicker.PickFileAsync(SettingsWindow, [(Strings.Settings_Gestures_ConfigFilter, "*.wg2;*.wg;*.wgb;*.wg28bw")]) is { } file) Load(file);   // 原生选择框（146）
                }
                catch (Exception e) { importStatus = string.Format(Strings.Settings_Gestures_PickConfigError, App.FailureReason(e) ?? e.Message); importOk = false; Render(); }
            });
            FrameworkElement idle = importStatus != null
                ? Row(Strings.Settings_Gestures_ImportTitle, null, Status(importOk, importStatus), find, pick)
                : Row(Strings.Settings_Gestures_ImportTitle, Strings.Settings_Gestures_ImportDescription, find, pick);
            if (importSearched.Count > 0)
                idle = new StackPanel { Children = { idle, Row(Strings.Settings_Gestures_SearchedLocations, string.Format(Strings.Settings_Gestures_ExportHelp, string.Join("\n", importSearched.Take(6)) + (importSearched.Count > 6 ? "\n…" : ""))) } };
            return idle;
        }
        FrameworkElement row;
        if (importPreview is { } p)
        {
            var desc = string.Format(p.Unsupported.Count > 0 ? Strings.Settings_Gestures_ImportSummaryUnsupported : Strings.Settings_Gestures_ImportSummary, p.SourceVersion, p.GlobalCount, p.AppRuleCount, p.DisabledAppCount, p.Unsupported.Count);
            var preview = new List<FrameworkElement>
            {
                Row(Strings.Settings_Gestures_ImportTitle, desc,
                    Button(Strings.Common_Cancel, null, () => Collapse("wg-import", () => { importPreview = null; Render(); })),
                    Button(Strings.Common_Import, "check", () =>
                    {
                        try { app.ImportWGestures(p); importStatus = string.Format(Strings.Settings_Gestures_Imported, (object?)(p.GlobalCount)); importOk = true; }
                        catch (Exception e) { importStatus = string.Format(Strings.Settings_Gestures_ImportError, e.Message); importOk = false; }
                        Collapse("wg-import", () => { importPreview = null; Render(); });
                    })),
            };
            // 明细（161）：跳过哪些、哪些手画形状按方向近似转换了，导入前看得到，不悄悄丢掉
            if (p.Unsupported.Count > 0)
                preview.Add(Row(Strings.Settings_Gestures_ImportSkipped, ImportList(p.Unsupported.Select(u => $"{u.Where} · {u.GestureText}：{u.Reason}"))));
            if (p.Approximated is { Count: > 0 } approximated)
                preview.Add(Row(Strings.Settings_Gestures_ImportApproximated,
                    Strings.Settings_Gestures_ImportApproximatedDescription + "\n" + ImportList(approximated.Select(a => $"{a.Where} · {a.Name}：{PatternText(a.Pattern)}"))));
            row = Reveal("wg-import", preview, Idle);
        }
        else row = Idle();
        // 恢复默认：点一下先问一句，再点「恢复」才替换
        var reset = resetConfirm
            ? Row(Strings.Settings_Gestures_RestoreTitle, Strings.Settings_Gestures_RestoreWarning,
                Button(Strings.Common_Cancel, null, () => { resetConfirm = false; Render(); }),
                Button(Strings.Common_Restore, "check", () =>
                {
                    resetConfirm = false;
                    try { app.ResetGestures(); gestureError = null; }
                    catch (Exception e) { gestureError = e.Message; }
                    Render();
                }))
            : Row(Strings.Settings_Gestures_RestoreTitle, Strings.Settings_Gestures_DefaultDescription, Button(Strings.Common_ResetDefaults, "refresh", () => { resetConfirm = true; Render(); }));
        Group(Strings.Settings_Gestures_Migration, row, reset);
    }
    bool resetConfirm;

    void SaveGestureSettings(Func<G.GestureSettings, G.GestureSettings> change, bool render = false, bool delay = false) =>
        SaveGestures(x => x with { Settings = change(x.Settings) }, render, delay);

    void SaveGestures(Func<G.GestureConfig, G.GestureConfig> change, bool render = true, bool delay = false)
    {
        try {
            var current=app.GestureConfig;
            var next=change(current);
            int added=(int)(next.Settings.EnabledButtons & ~current.Settings.EnabledButtons);
            gestureError=OwnerMessages(new[]{2,4,8}.Where(b=>(added&b)!=0).SelectMany(b=>HotkeyPolicy.MouseOwners(app.Store.Current,b)));
            if(gestureError==null && next.Settings.PauseHotkey is {} pause && pause!=current.Settings.PauseHotkey)
                gestureError=OwnerMessages(HotkeyPolicy.Owners(app.Store.Current,null,new((KeyModifiers)(int)pause.Modifiers,pause.VirtualKey)));
            if(gestureError==null)app.SaveGestures(next);
            else render=true;
        }
        catch (Exception e) { gestureError = e.Message; render = true; }
        if (!render) return;
        if (delay) Later(); else Render();
    }
}
