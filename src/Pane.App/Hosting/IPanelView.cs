using Microsoft.UI.Xaml;
using Windows.Foundation;
namespace Pane.Hosting;
public interface IPanelView
{
    Size PreferredSize { get; }
    event EventHandler<Size>? SizeRequested;
    event EventHandler? CloseRequested;
    void OnShowing(PanelShowContext context);
    void OnShown();
    void OnHidden();
    UIElement? DragRegion { get; }
}
public sealed record PanelShowContext(nint PreviousForegroundWindow, Point? AnchorPhysical, bool Activate);
/// <summary>
/// 从收起状态打开时窗口先用的尺寸（设计加，2026-11-09，issue 38）。宿主在 OnShowing 之后读：
/// null = 直接用视图最后要的尺寸；给出较小的尺寸（启动器「从搜索栏展开」给搜索栏）= 从它开始，用改尺寸的弹簧长到视图要的尺寸。
/// </summary>
public interface IPanelOpeningSize { Size? OpeningSize { get; } }
/// <summary>
/// 从收起状态打开时，首屏内容（图标）要异步加载的视图（issue 152）：宿主在 OnShowing 之后读，先隐身等它完成再现身、开始淡入，
/// 免得面板和文字先出来、图标过一会儿才补上。最多等 <see cref="GlassPanel.FirstContentWaitMs"/>，超时照常出现。
/// </summary>
public interface IPanelFirstContent { Task FirstContent { get; } }
// Center：工作区正中，改尺寸时保持居中（手势提示框，设计加）
// Tray：托盘菜单，贴着右键那一刻的鼠标点、往任务栏的反方向展开（设计加，2026-10-30，做法照 NovelAIPromptStudio）
public enum PanelPlacement { UpperCenter, Pointer, BottomCenter, Center, Tray, Exact }
// Exact：玻璃左上角放在 Show 给的物理像素点上（对话框搜索框，设计加，2026-11-23）；之后由 SetBounds 跟着对话框挪
/// <summary>
/// 视图把内容拖出窗口（PANE-30，issue 96，2026-12-02 设计定，任务 178）：启动器的文件行、剪贴板的条目（PANE-115，issue 143）拖到聊天窗口、网页上传区域、资源管理器。
/// 视图在拖放真正发起（按住移动超过 6 像素）时发 <see cref="DragOutStarted"/>，拖放结束时发 <see cref="DragOutEnded"/>（参数：true = 已放下，false = 取消）。
/// 宿主（工程实现）：拖动期间失焦不收起；鼠标离开面板范围后面板淡出（不透明度 0）并让鼠标穿透，下面的窗口照常接收放下，鼠标回到面板范围内不必恢复；
/// 结束时恢复不透明度和交互。放下后由视图自己发 CloseRequested 收起（同打开一项后收起），钉住的面板放下后恢复显示、不收起；取消时面板留在原处、焦点回到面板。
/// 两个事件都在界面线程发出，成对出现。
/// </summary>
public interface IPanelDragSource
{
    event EventHandler? DragOutStarted;
    event EventHandler<bool>? DragOutEnded;
}
/// <summary>
/// 二级窗口（文件、翻译、AI 对话）：和设置窗口同一套宿主，失去焦点不关、有任务栏按钮、可改大小；
/// Esc 不关窗口（视图自己处理），关闭用关闭按钮、Ctrl+W（视图发 CloseRequested）、Alt+F4。
/// </summary>
public interface ISecondaryView : IPanelView
{
    /// <summary>右上角图钉：「总在最前」开 / 关。</summary>
    event EventHandler<bool>? TopmostChanged;
    /// <summary>可拖边框改到的最小尺寸。</summary>
    Size MinimumSize { get; }
}
