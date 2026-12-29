using Pane.Localization;
// 热键录入（原型 .hotkey）：显示成一串键帽；点一下进入录入（焦点光环），按下组合键即保存，Esc 取消；
// 全局功能键在松开后提交。面板键和发送按键按各自用途校验。
// 悬停时底色加深一层（issue 102：框看不出能点，用户以为自动配的键改不了），同原型 pane-hotkey:hover。
// Win 组合键（issue 148）：Win+D 这类系统已占用的到不了窗口，录入期间由原生层临时截下（Pane.Native/RecordKeys.h）。
// AllowDoubleTap（054）：干净地连按两下同一个修饰键就录成双击（左右区分），显示成「左 Ctrl」键帽后跟「×2」。
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pane.Settings;
using Windows.System;
using Windows.UI.Core;

namespace Pane.Views.Controls;

public sealed partial class HotkeyBox : UserControl
{
    readonly Border box;
    readonly Border hoverLayer;   // 垫在框下面的同色一层：悬停时显出来，透明底叠两层就是加深
    readonly StackPanel keys = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock labelProto;
    readonly Border kbdProto;
    readonly Brush stroke, ring;
    Hotkey value;
    bool recording;
    Hotkey? pending;
    TextBlock? warning;
    internal HotkeyUse Use { get; set; } = HotkeyUse.GlobalKeyboard;
    internal Func<Task>? WaitForSuspension { get; set; }
    Microsoft.UI.Xaml.Input.Pointer? captured;
    ushort capturedKey;
    bool primaryTap;
    internal ushort CapturedMouseKey => capturedKey;
    internal event Action<ushort>? MouseReleasedForRecording;
    internal static string Risk(Hotkey? key) => HotkeyPolicy.IsMouse(key)
        ? Strings.Settings_Hotkey_GlobalRisk + "\n" + Strings.Settings_Hotkey_MouseRisk : Strings.Settings_Hotkey_GlobalRisk;
    bool armed;
    int session;

    /// <param name="labelProto">提示文字样板（录入中、出错时的说明）；<paramref name="kbdProto"/> 键帽样板（Border + TextBlock）。</param>
    public HotkeyBox(Hotkey value, TextBlock labelProto, Border kbdProto, Brush fill, Brush stroke, Brush accent)
    {
        this.value = value; this.labelProto = labelProto; this.kbdProto = kbdProto; this.stroke = stroke;
        ring = new SolidColorBrush(((SolidColorBrush)accent).Color with { A = 0x73 });
        IsTabStop = true; UseSystemFocusVisuals = false;
        var radius = ((CornerRadius)Application.Current.Resources["PaneRadiusControl"]).TopLeft;
        box = new Border { MinWidth = 120, Height = PaneTokens.ControlMd, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(radius), Background = fill, BorderBrush = stroke, BorderThickness = new Thickness(1), Child = keys };
        hoverLayer = new Border { CornerRadius = box.CornerRadius, Background = fill, Opacity = 0, IsHitTestVisible = false };
        var input = new Grid { Children = { hoverLayer, box } };
        Content = input;
        Loaded += (_, _) => {
            if (Use != HotkeyUse.GlobalRestricted || warning != null) return;
            warning = new TextBlock { Text = Strings.Settings_Hotkey_GlobalRisk, MaxWidth = 168, Visibility = Visibility.Collapsed,
                TextWrapping = TextWrapping.Wrap, FontSize = labelProto.FontSize, FontFamily = labelProto.FontFamily,
                Foreground = labelProto.Foreground };
            Content = null;
            Content = new StackPanel { Spacing = 4, Children = { input, warning } };
        };
        Show();
        PointerEntered += (_, _) => hoverLayer.Opacity = 1;
        PointerExited += (_, _) => hoverLayer.Opacity = 0;
        PointerPressed += MousePressed;
        PointerReleased += MouseReleased;
        PointerCaptureLost += (_,e) => { if (captured?.PointerId==e.Pointer.PointerId) Stop(); };
        PointerCanceled += (_, _) => { hoverLayer.Opacity=0; if(recording)Stop(); };
        Tapped += (_, _) => { if (!recording && primaryTap) Start(); primaryTap=false; };
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        Unloaded += (_, _) => { if (recording) Stop(); };
        LostFocus += (_, _) => { if (recording) Stop(); };
    }

    public Hotkey Value => value;
    /// <summary>录到新组合键。返回 null 表示接受；返回文字表示拒绝，并在框里显示这句原因。</summary>
    public Func<Hotkey, string?>? Validate { get; set; }
    /// <summary>允许不带修饰键的单键（手势动作里的 F5、Delete、Backspace……）。全局热键不允许。</summary>
    public bool AllowBareKeys {
        get => Use is HotkeyUse.SendKeysAction or HotkeyUse.LocalPanelKey;
        set => Use = value ? HotkeyUse.SendKeysAction : HotkeyUse.GlobalKeyboard;
    }
    /// <summary>允许录成「连按两下某个修饰键」（启动器、剪贴板、分词、备忘录）。</summary>
    public bool AllowDoubleTap { get; set; }
    /// <summary><see cref="Names"/> 里表示「按两下」的那一项：画成普通文字，不画键帽、前面不加「+」。</summary>
    public const string TwiceMark = "×2";
    public event EventHandler<Hotkey>? Changed;
    /// <summary>进入 / 退出录入。宿主据此暂停全局热键，否则按下正在注册的组合键会被系统先拿走。</summary>
    public event EventHandler<bool>? RecordingChanged;

    /// <summary>直接进入录入（刚添加的应用快捷键：框一出现就等着按新组合键）。已在录入时不动。</summary>
    public void Record() { if (!recording) Start(); }

    async void Start()
    {
        int token = ++session;
        recording = true;
        armed = WaitForSuspension == null;
        box.BorderBrush = ring; box.BorderThickness = new Thickness(2);
        tapStage = 0;
        Message(Use == HotkeyUse.GlobalRestricted ? Strings.Settings_Hotkey_RestrictedHint : AllowBareKeys ? Strings.Common_RecordKey : AllowDoubleTap ? Strings.Common_RecordHotkeyOrDoubleTap : Strings.Common_RecordHotkey);
        Focus(FocusState.Programmatic);
        RecordingChanged?.Invoke(this, true);
        if (WaitForSuspension != null) {
            try { await WaitForSuspension(); if (session == token) armed = true; }
            catch (IOException) { if (session == token) Stop(); }
        }
        if (session == token && recording) TakeWinKeys();
    }

    // 正在录入、接着 Win 组合键的那一个（同一时刻只有一个框在录）
    static HotkeyBox? winKeys;

    unsafe void TakeWinKeys()
    {
        winKeys = this;
        if (PaneRecordKeysBegin(&OnWinChord) != 0) winKeys = null;   // 挂不上时照旧录系统没占用的
    }

    void ReleaseWinKeys()
    {
        if (winKeys != this) return;
        winKeys = null;
        PaneRecordKeysEnd();
    }

    // 钩子回调里不做事，排到界面线程的下一轮，免得超过系统的钩子时限
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void OnWinChord(uint modifiers, uint key)
    {
        if (winKeys is not { } box) return;
        int token = box.session;
        box.DispatcherQueue.TryEnqueue(() => {
            if (box.session != token || !box.recording || !box.armed) return;
            if (box.captured != null) { box.pending = null; box.Message(Strings.Settings_Hotkey_Invalid); return; }
            box.ClearCandidate();
            box.tapStage = 0;
            box.Accept(new Hotkey((KeyModifiers)modifiers, (ushort)key));
        });
    }

    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern unsafe int PaneRecordKeysBegin(delegate* unmanaged[Stdcall]<uint, uint, void> chord);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneRecordKeysEnd();

    void Stop()
    {
        ++session;
        ReleaseWinKeys();
        ClearCandidate();
        recording = false;
        box.BorderBrush = stroke; box.BorderThickness = new Thickness(1);
        Show();
        RecordingChanged?.Invoke(this, false);
    }

    void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!recording) { if (e.Key is VirtualKey.Enter or VirtualKey.Space) { Start(); e.Handled = true; } return; }
        e.Handled = true;
        if (e.Key == VirtualKey.Escape) { Stop(); return; }
        if (!armed || Use == HotkeyUse.GlobalRestricted && e.KeyStatus.WasKeyDown) return;
        if (captured!=null) { pending=null; Message(Strings.Settings_Hotkey_Invalid); return; }
        if (pending != null) {
            ClearCandidate();
        }
        if (IsModifier(e.Key)) { if (AllowDoubleTap) TapDown(e); return; }
        tapStage = 0;
        KeyModifiers mods = 0;
        if (Down(VirtualKey.Control)) mods |= KeyModifiers.Ctrl;
        if (Down(VirtualKey.Menu)) mods |= KeyModifiers.Alt;
        if (Down(VirtualKey.Shift)) mods |= KeyModifiers.Shift;
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) mods |= KeyModifiers.Win;
        Accept(new Hotkey(mods, (ushort)e.Key));
    }

    void Accept(Hotkey candidate)
    {
        if (HotkeyPolicy.IsMouse(candidate) || !HotkeyPolicy.Allows(candidate, Use)) {
            Message(Use == HotkeyUse.GlobalRestricted
                ? candidate.VirtualKey == 0x7B && candidate.Modifiers == KeyModifiers.None ? Strings.Settings_Hotkey_ReservedF12 : Strings.Settings_Hotkey_Invalid
                : Strings.Common_ModifierRequired);
            return;
        }
        if (Use == HotkeyUse.GlobalRestricted && HotkeyPolicy.IsFunction(candidate)) {
            if (Validate?.Invoke(candidate) is { } problem) { Message(problem); return; }
            pending = candidate;
            Show(candidate);
            if (warning != null) { warning.Text=Risk(candidate); warning.Visibility = Visibility.Visible; }
            return;
        }
        Commit(candidate);
    }

    void MousePressed(object sender,PointerRoutedEventArgs e)
    {
        var kind=e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        bool mouse=e.Pointer.PointerDeviceType==PointerDeviceType.Mouse;
        primaryTap=!mouse || kind==PointerUpdateKind.LeftButtonPressed;
        if(!recording || !armed || Use!=HotkeyUse.GlobalRestricted || !mouse)return;
        ushort key=kind switch { PointerUpdateKind.MiddleButtonPressed=>4,PointerUpdateKind.XButton1Pressed=>5,
            PointerUpdateKind.XButton2Pressed=>6,_=>0 };
        if(key==0)return;
        ClearCandidate();
        var candidate=new Hotkey(KeyModifiers.None,key);
        if(!CapturePointer(e.Pointer)){Stop();return;}
        captured=e.Pointer;capturedKey=key;e.Handled=true;tapStage=0;
        if(e.KeyModifiers!=VirtualKeyModifiers.None){Message(Strings.Settings_Hotkey_Invalid);return;}
        if(Validate?.Invoke(candidate) is {} problem){Message(problem);return;}
        pending=candidate;Show(candidate);
        if(warning!=null){warning.Text=Risk(candidate);warning.Visibility=Visibility.Visible;}
    }
    void MouseReleased(object sender,PointerRoutedEventArgs e)
    {
        if(captured?.PointerId!=e.Pointer.PointerId)return;
        var kind=e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        ushort key=kind switch { PointerUpdateKind.MiddleButtonReleased=>4,PointerUpdateKind.XButton1Released=>5,
            PointerUpdateKind.XButton2Released=>6,_=>0 };
        if(capturedKey!=key)return;
        e.Handled=true;
        if(key is 5 or 6)MouseReleasedForRecording?.Invoke(key);
        var next=pending;
        ClearCandidate();
        if(next!=null&&e.KeyModifiers==VirtualKeyModifiers.None)Commit(next);
    }

    void ClearCandidate()
    {
        pending = null;
        var pointer=captured;captured=null;capturedKey=0;
        if(pointer!=null)ReleasePointerCapture(pointer);
        if (warning != null) warning.Visibility = Visibility.Collapsed;
    }

    void Commit(Hotkey next)
    {
        if (Validate?.Invoke(next) is { } reason) { Message(reason); return; }
        value = next;
        Stop();
        Changed?.Invoke(this, value);
    }

    // 双击录入：按下 → 松开 → 按下 → 松开，同一个键、中间没有别的键。录入时比后台识别宽松一点（不卡按住多久），间隔仍要短。
    const long TapGap = 500;
    int tapStage;          // 0 没有，1 第一下按着，2 第一下已松开，3 第二下按着
    ushort tapKey;
    long tapAt;

    static bool IsModifier(VirtualKey k) => k is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
        or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftWindows or VirtualKey.RightWindows;

    static readonly VirtualKey[] Sides = [VirtualKey.LeftShift, VirtualKey.RightShift, VirtualKey.LeftControl, VirtualKey.RightControl, VirtualKey.LeftMenu, VirtualKey.RightMenu];

    void TapDown(KeyRoutedEventArgs e)
    {
        if (e.KeyStatus.WasKeyDown) return;   // 按住时的自动重复
        var held = Sides.Where(Down).ToArray();
        // 只有一个修饰键按着、而且不是 Win，才算一下
        if (held.Length != 1 || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) { tapStage = 0; return; }
        ushort vk = (ushort)held[0];
        long now = Environment.TickCount64;
        if (tapStage == 2 && vk == tapKey && now - tapAt <= TapGap) tapStage = 3;
        else { tapKey = vk; tapStage = 1; }
        tapAt = now;
    }

    void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (recording && pending != null && pending.VirtualKey == (ushort)e.Key) {
            e.Handled = true;
            var candidate = pending;
            ClearCandidate();
            Commit(candidate);
            return;
        }
        if (!recording || !armed || !AllowDoubleTap || !IsModifier(e.Key)) return;
        e.Handled = true;
        if (tapStage is not (1 or 3) || Down((VirtualKey)tapKey)) return;
        if (tapStage == 1) { tapStage = 2; tapAt = Environment.TickCount64; return; }
        tapStage = 0;
        Commit(new Hotkey(KeyModifiers.None, tapKey) { DoubleTap = true });
    }

    static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    void Message(string text)
    {
        keys.Children.Clear();
        keys.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, FontFamily = labelProto.FontFamily, FontSize = labelProto.FontSize, Foreground = labelProto.Foreground });
    }

    void Show(Hotkey? candidate = null)
    {
        var shown = candidate ?? value;
        keys.Children.Clear();
        if (shown.VirtualKey == 0) { Message(Strings.Common_ClickToRecord); return; }   // 还没录过
        bool first = true;
        foreach (var name in Names(shown))
        {
            if (name == TwiceMark) { keys.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, FontFamily = labelProto.FontFamily, FontSize = labelProto.FontSize, Foreground = labelProto.Foreground }); continue; }
            if (!first) keys.Children.Add(new TextBlock { Text = "+", VerticalAlignment = VerticalAlignment.Center, FontFamily = labelProto.FontFamily, FontSize = labelProto.FontSize, Foreground = labelProto.Foreground });
            first = false;
            keys.Children.Add(new Border { Style = kbdProto.Style, VerticalAlignment = VerticalAlignment.Center, Child = new TextBlock { Style = ((TextBlock)kbdProto.Child).Style, Text = name } });
        }
    }

    /// <summary>组合键的显示名，例如 Alt、Space（原型和设计文档里写作「Alt+空格」）。</summary>
    public static IEnumerable<string> Names(Hotkey h)
    {
        if (h.DoubleTap) { yield return KeyName(h.VirtualKey); yield return TwiceMark; yield break; }
        if (h.Modifiers.HasFlag(KeyModifiers.Ctrl)) yield return "Ctrl";
        if (h.Modifiers.HasFlag(KeyModifiers.Alt)) yield return "Alt";
        if (h.Modifiers.HasFlag(KeyModifiers.Shift)) yield return "Shift";
        if (h.Modifiers.HasFlag(KeyModifiers.Win)) yield return "Win";
        yield return KeyName(h.VirtualKey);
    }

    public static string Text(Hotkey h) => h.DoubleTap ? string.Format(Strings.Common_DoubleTapKey, (object?)KeyName(h.VirtualKey)) : string.Join("+", Names(h));

    // 不用 Enum.ToString（NativeAOT 下可能拿不到名字），常用键手写
    static string KeyName(ushort vk) => vk switch
    {
        4 => Strings.Settings_Hotkey_MouseMiddle, 5 => Strings.Settings_Hotkey_MouseBack, 6 => Strings.Settings_Hotkey_MouseForward,
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        0x20 => "Space", 0x09 => "Tab", 0x0D => "Enter", 0x08 => "Backspace", 0x2E => "Delete", 0x2D => "Insert",
        0x24 => "Home", 0x23 => "End", 0x21 => "PgUp", 0x22 => "PgDn",
        0xA0 => string.Format(Strings.Common_LeftKey, (object?)"Shift"), 0xA1 => string.Format(Strings.Common_RightKey, (object?)"Shift"),
        0xA2 => string.Format(Strings.Common_LeftKey, (object?)"Ctrl"), 0xA3 => string.Format(Strings.Common_RightKey, (object?)"Ctrl"),
        0xA4 => string.Format(Strings.Common_LeftKey, (object?)"Alt"), 0xA5 => string.Format(Strings.Common_RightKey, (object?)"Alt"),
        0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
        0xC0 => "`", 0xBD => "-", 0xBB => "=", 0xDB => "[", 0xDD => "]", 0xDC => "\\", 0xBA => ";", 0xDE => "'", 0xBC => ",", 0xBE => ".", 0xBF => "/",
        _ => string.Format(Strings.Common_KeyCode, (object?)(vk)),
    };
}
