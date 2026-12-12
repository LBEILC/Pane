// 剪贴板「不抢焦点」打开时的按键接管（issue 20，059）。归设计负责人定义；由工程实现（059）。
// 面板以不激活的方式显示，原来的窗口（重命名框、地址栏）一直保有焦点；面板开着时，下面这些键由服务在全局键盘钩子里拦下、转给面板，
// 不传给原窗口；其余按键照常落到原窗口。规则见 docs/design.md「剪贴板不抢焦点」。
namespace Pane.Contracts;

public enum PanelKey
{
    /// <summary>↑（不带 Ctrl / Alt / Win；自动重复照常一次次报）</summary>
    Up,
    /// <summary>↓</summary>
    Down,
    /// <summary>Enter</summary>
    Enter,
    /// <summary>Shift+Enter</summary>
    ShiftEnter,
    /// <summary>Alt+1～9（主键盘数字）；Number 为 1～9</summary>
    Quick,
    /// <summary>Ctrl+P</summary>
    Pin,
    /// <summary>Tab（只在 Begin 时 sendEnabled 为 true 才拦）</summary>
    Send,
    /// <summary>Esc</summary>
    Escape,
    /// <summary>打字：会产生字符的键（不带 Ctrl / Alt / Win，可带 Shift）。收到后界面切到激活方式、聚焦搜索框，再调 ReplayAndEnd</summary>
    Type,
    /// <summary>←（不带修饰键）</summary>
    Left,
    /// <summary>→（不带修饰键）</summary>
    Right,
    /// <summary>1～9（主键盘，不带修饰键）；Number 为 1～9</summary>
    Digit,
    /// <summary>
    /// Ctrl+C。超级面板：固定拦 Ctrl+C。剪贴板模式（PANE-55，2026-12-10 设计加）：可改的键，默认 Ctrl+C（Settings.ClipKeyActions.Copy），
    /// 按 SetBindings 给的组合拦，界面把选中条目只写回剪贴板、不粘贴。原生层（PanelKeys.h 的 bound）要放行 PanelCopy、绑定表加大一格，由工程加。
    /// </summary>
    Copy,
    /// <summary>Ctrl+R</summary>
    Retry,
    /// <summary>Ctrl+B（093 分词，设计加）：剪贴板模式下、分词能力开着时才拦，界面打开分词窗口；原生侧的路由由工程照 Ctrl+P 加</summary>
    Words,
    /// <summary>Ctrl+K（106）：剪贴板模式下拦，界面切到激活方式、打开这一条的操作列表</summary>
    More,
    /// <summary>Ctrl+T（106）：剪贴板模式下拦，界面切到激活方式、打开标签选择</summary>
    Tags,
    /// <summary>Ctrl+E（106）：剪贴板模式下拦，界面切到激活方式、原地编辑</summary>
    Edit,
    /// <summary>Ctrl+Shift+P（2026-11-25，130）：剪贴板模式下拦，钉住 / 取消钉住面板（不切到激活方式）。Ctrl+P（不带 Shift）仍是 Pin</summary>
    PinPanel,
    // ↓ 剪贴板二期（PANE-24，2026-12-01，任务 173）：都是可改的键，默认组合见 Settings.ClipKeyActions.Default；只在剪贴板模式下按 SetBindings 给的组合拦
    /// <summary>删除选中的条目（默认 Shift+Delete，同启动器删历史）</summary>
    Delete,
    /// <summary>切到下一个筛选（默认 Ctrl+Tab）</summary>
    NextFilter,
    /// <summary>切到上一个筛选（默认 Ctrl+Shift+Tab）</summary>
    PrevFilter,
    /// <summary>把选中的条目贴到屏幕（默认不设）</summary>
    PinToScreen,
}

/// <summary>
/// 剪贴板面板一项可改的快捷键（PANE-24，任务 173）：按下 Modifiers + VirtualKey 时报 Key。
/// Modifiers 用 <see cref="Pane.Settings.KeyModifiers"/> 的位（Ctrl=1、Alt=2、Shift=4、Win=8），要求完全相等（多按了别的修饰键不算）。
/// </summary>
public readonly record struct PanelKeyBinding(PanelKey Key, Pane.Settings.KeyModifiers Modifiers, ushort VirtualKey);

/// <summary>接管哪一组键。</summary>
public enum PanelKeyMode
{
    /// <summary>剪贴板（059 的规则，Tab 不拦）</summary>
    Clipboard,
    /// <summary>剪贴板，并且拦 Tab（启动器启用时）</summary>
    ClipboardWithSend,
    /// <summary>
    /// 超级面板：拦 ← → Digit(1～6) Enter Copy Retry Tab(报 Send) Escape。
    /// 不报 Type：打字照常落到原窗口。其余键照常落到原窗口。
    /// </summary>
    Super,
    /// <summary>
    /// 超级面板的文件夹列表 / 常用面板（148，设计加，2026-11-26）：拦 ← → ↑ ↓ Digit(1～9) Enter Escape。
    /// 不报 Type、不拦 Copy / Retry / Tab：打字和其余键照常落到原窗口（对话框场景里原窗口就是对话框）。
    /// 宿主按场景选：选中文字 / 文件用 <see cref="Super"/>，文件夹列表和常用面板用这个。
    /// </summary>
    SuperGrid,
    /// <summary>
    /// 超级面板选中文字时动作折成两排（184，设计加，2026-12-03）：在 <see cref="Super"/> 的基础上多拦 ↑ ↓（报 Up / Down）和 Digit(7～9)。
    /// 一排时仍用 <see cref="Super"/>（不拦 ↑ ↓，原窗口照常用）。原生层（PanelKeys.h 的 PanelMode）要按同样的值加这一项；
    /// 加好以前宿主不得传入这个值：界面由 <c>SuperView.RowsKeyModeReady</c> 控制，工程接好后在宿主启动时置 true。
    /// </summary>
    SuperRows,
}

/// <summary>Number 只在 Quick 时有值（1～9），其余为 0。</summary>
public readonly record struct PanelKeyPress(PanelKey Key, int Number = 0);

public interface IPanelKeyRouter
{
    /// <summary>
    /// 开始接管。target：面板打开前的前台窗口。返回 false 表示这次接管不了（目标窗口权限比 Pane 高、钩子挂不上等），
    /// 宿主改用原来的激活方式打开面板。已在接管中再调用：先 End 再重新开始。
    /// </summary>
    bool Begin(nint target, bool sendEnabled);

    /// <summary>按指定模式开始接管；布尔重载对应 Clipboard / ClipboardWithSend。</summary>
    bool Begin(nint target, PanelKeyMode mode);

    /// <summary>停止接管，之后不再拦新按下的键。面板收起、切到激活方式、粘贴前都会调。重复调用无害。</summary>
    void End();

    /// <summary>
    /// 收到 Type 之后：界面已经激活面板、搜索框拿到了焦点。停止接管，并把从那个键起排队的按键按原顺序重新发出（落进搜索框，输入法照常组字）。
    /// 不在接管中时什么也不做。
    /// </summary>
    void ReplayAndEnd();

    /// <summary>正在接管。</summary>
    bool Active { get; }

    /// <summary>拦下的按键。在界面线程上触发。</summary>
    event EventHandler<PanelKeyPress>? Pressed;

    /// <summary>
    /// 剪贴板模式（Clipboard / ClipboardWithSend）里可改的那些键（PANE-24，任务 173）。界面在启动时和设置改了之后调用，下一次 Begin 起生效
    /// （正在接管中也可以立即换表）。给了表之后，表里有的 PanelKey（ShiftEnter、Pin、PinPanel、More、Tags、Edit、Words、Send、Delete、NextFilter、PrevFilter、PinToScreen、Copy）
    /// 只认表里的组合；表里没有的这些键 = 不拦（用户清掉了快捷键）。表最多 13 项（12 项旧键 + Copy，PANE-55；界面把 Copy 排在最后，原生表还是 12 格时多出的 Copy 被丢掉，不影响旧键）。Up / Down / Enter / Escape / Quick / Type 固定，不受表影响。
    /// Send 仍只在 ClipboardWithSend 时拦，Words 仍只在分词开着时拦。没调用过时沿用原来写死的组合。超级面板的两种模式不受影响。
    /// </summary>
    void SetBindings(IReadOnlyList<PanelKeyBinding> bindings) { }
}
