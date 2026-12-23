// 截图第一期（2026-11-27，用户定范围）：界面（截图层上的选区、标注、工具条，贴图）和截图服务之间的接口。
// 归设计负责人定义，工程照着实现（任务 165）；截图二期 A / B（PANE-26 / 27）见任务 174，贴图进阶（PANE-28）见任务 175，
// 长截图与录屏（PANE-29）见任务 176 / 177，录屏声音见任务 181，离线文字识别（PANE-46）见任务 190。交互见 docs/design.md「截图第一期」，原型 prototype/screenshot.html。
namespace Pane.Contracts;

/// <summary>虚拟桌面上的矩形，物理像素（多显示器时可以是负坐标）。</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;
}

/// <summary>
/// 一张位图：BGRA8，每行 <c>Width * 4</c> 字节、没有填充，不透明（Alpha 都是 255）。物理像素。
/// 冻结的画面、界面合成好（裁剪 + 标注）交回来复制 / 保存的结果都用它。
/// </summary>
/// <param name="Alpha">
/// 截图二期（PANE-27，任务 174）：true = 像素带透明度（直通 alpha，不预乘），只有「美化」没开背景时的圆角外和阴影会这样；
/// 复制（PNG 保留透明，DIB 垫白底）、保存（PNG 保留透明）照这个处理。默认 false = 不透明，同一期。
/// </param>
public sealed record ScreenshotImage(int Width, int Height, byte[] Pixels, bool Alpha = false);

/// <summary>一块显示器冻结时的画面。Bounds：显示器矩形（虚拟桌面物理坐标）；Scale：这块显示器的缩放比例（1.0 = 100%）。</summary>
public sealed record ScreenshotMonitor(ScreenshotImage Image, ScreenRect Bounds, double Scale, bool Primary);

public enum ScreenshotElementKind { Window, Control }

/// <summary>吸附用的一个矩形：顶层窗口（去掉 DWM 阴影后的可见边框）或窗口里的控件。Name 只用于调试和无障碍朗读，可能为 null。</summary>
/// <param name="Window">PANE-28（任务 175）：Kind = Window 时是这个顶层窗口的句柄，「实时贴图」用；控件和查不到时为 0。</param>
public sealed record ScreenshotElement(ScreenRect Bounds, ScreenshotElementKind Kind, string? Name, nint Window = 0);

/// <summary>
/// 一次冻结：截图层显示期间一直持有，关掉截图层时 Dispose（放掉位图、窗口表和控件缓存）。
/// 画面里照常有屏幕上开着的 Pane 窗口和贴图（166 起不排除捕获），只有发起截图的那个面板会先藏起来。
/// </summary>
public interface IScreenshotFrame : IDisposable
{
    /// <summary>每块显示器一张，顺序同系统枚举显示器的顺序。</summary>
    IReadOnlyList<ScreenshotMonitor> Monitors { get; }

    /// <summary>
    /// 冻结那一刻、物理坐标 (x, y) 下 Z 序最上面的可见顶层窗口；有可见子窗口（HWND）时从内到外排在它前面，顶层窗口在最后。
    /// 只查冻结时记下的窗口表，界面线程调用，鼠标移动时每次都调，要快（1 ms 以内）。点在桌面上时返回空列表。
    /// </summary>
    IReadOnlyList<ScreenshotElement> WindowsAt(int x, int y);

    /// <summary>
    /// 同一点下从内到外的完整一串：最内层控件 … 顶层窗口（最后一个就是 <see cref="WindowsAt"/> 给的窗口）。
    /// 控件用 UI Automation 在后台线程查、带缓存；单次超过 50 ms 或查不到就只给窗口。鼠标移到新位置时取消上一次。
    /// 界面先用 <see cref="WindowsAt"/> 画吸附框，这个返回后再细化到控件；按住 Ctrl 等「只吸窗口」的情况不调它。
    /// </summary>
    Task<IReadOnlyList<ScreenshotElement>> ElementsAtAsync(int x, int y, CancellationToken cancellationToken);
}

/// <summary>谁发起的截图（只用于统计和排查，界面行为一样）。</summary>
public enum ScreenshotSource { Hotkey, Tray, Launcher, SuperPanel, Gesture }

public interface IScreenshotService
{
    /// <summary>
    /// 要截图了：热键、托盘、手势命令由服务触发；启动器、超级面板由界面调 <see cref="Request"/> 触发。
    /// 宿主收到后 <see cref="FreezeAsync"/> → 打开截图层。界面线程触发。截图层已经开着时不再触发。
    /// </summary>
    event EventHandler<ScreenshotSource>? Requested;

    /// <summary>界面发起截图（启动器「截图」、超级面板小工具）。调用方不用自己关面板：宿主先把发起的面板立即藏起来、等合成一帧再冻结（166）。</summary>
    void Request(ScreenshotSource source);

    /// <summary>冻结所有显示器当前画面。单屏 2560×1440 目标 100 ms 以内。失败抛异常（界面提示「截图失败」）。</summary>
    Task<IScreenshotFrame> FreezeAsync(CancellationToken cancellationToken);

    /// <summary>写系统剪贴板（PNG + DIB）。剪贴板历史照常收这一条，来源程序显示「截图」。</summary>
    Task CopyAsync(ScreenshotImage image, CancellationToken cancellationToken);

    /// <summary>
    /// 存 PNG，返回完整路径。文件名「Pane 截图 yyyy-MM-dd HHmmss.png」，重名加「 (2)」「 (3)」…；
    /// <paramref name="folder"/> 为 null 用 <see cref="Pane.Settings.ScreenshotSettings.SaveFolder"/>，那也为 null 就是「图片\Pane 截图」，不存在就建。
    /// </summary>
    Task<string> SaveAsync(ScreenshotImage image, string? folder, CancellationToken cancellationToken);

    /// <summary>存到 Pane 的临时目录（截完直接「识别图片」用），返回路径。临时文件 1 天后清掉。</summary>
    Task<string> SaveTempAsync(ScreenshotImage image, CancellationToken cancellationToken);

    /// <summary>
    /// 设置：热键。宿主启动时和设置变化时调用，立即生效。能力停用时宿主不调、也不注册热键。
    /// </summary>
    void Apply(Pane.Settings.ScreenshotSettings settings);

    /// <summary>最近一次注册热键失败的说明，如「Ctrl+F1 被其他程序占用」；之后注册成功或改了组合就清掉，没问题为 null。设置页显示。</summary>
    string? HotkeyProblem { get; }
    event EventHandler? ProblemChanged;

    // ↓ 贴图热键（PANE-24，issue 103，2026-12-01 设计加，任务 173）。Apply 时按 ScreenshotSettings.PinHotkey 一起注册（null = 不注册）

    /// <summary>
    /// 按了「贴图」热键（截图层没开着时）。界面线程触发。宿主收到后调 <see cref="ReadPinAsync"/>，有内容就在鼠标所在屏幕中间打开贴图，
    /// 没有就提示「剪贴板中没有可贴图的内容」。截图层开着时不触发这个事件，改报 <see cref="PinInCapture"/>。
    /// </summary>
    event EventHandler? PinRequested { add { } remove { } }

    /// <summary>截图层开着时按了「贴图」热键：等于工具条「贴图」（F3），有选区就把选区贴图。界面线程触发。</summary>
    event EventHandler? PinInCapture { add { } remove { } }

    /// <summary>贴图热键注册失败的说明（同 <see cref="HotkeyProblem"/>），没问题为 null。变化时同样发 <see cref="ProblemChanged"/>。</summary>
    string? PinHotkeyProblem => null;

    /// <summary>
    /// 读系统剪贴板，变成可以贴到屏幕的内容（只读一次，不改剪贴板，不进剪贴板历史）。顺序：图片（PNG &gt; DIBV5 &gt; DIB）→ 文字。
    /// 文字整段是一个颜色值（#RGB、#RRGGBB、rgb(…)）时给 <see cref="PinContentKind.Color"/>。都没有返回 null。剪贴板被占用时有限重试，仍失败抛异常。
    /// </summary>
    Task<PinContent?> ReadPinAsync(CancellationToken cancellationToken) => Task.FromResult<PinContent?>(null);

    /// <summary>
    /// 剪贴板历史里的一条变成可以贴到屏幕的内容（剪贴板面板「贴到屏幕」，PANE-24）：图片条目读存着的原图（不是缩略图），
    /// 文字、链接条目给 Text，颜色条目给 Color；文件条目只有一个图片文件时读那个文件，其余返回 null。
    /// </summary>
    Task<PinContent?> ReadPinAsync(ClipEntry entry, CancellationToken cancellationToken) => Task.FromResult<PinContent?>(null);

    // ↓ 截图二期 A / B（PANE-26 / 27，2026-12-02 设计加，任务 174）。都带默认实现：工程实现前界面照常编译运行，
    //   延时截图没有反应、翻译提示无法识别文字、二维码不出、美化原样输出、颜色只给 HEX。交互见 docs/design.md「截图二期」。

    /// <summary>
    /// 整屏延时截图（任务 174；任务 194 起界面只在 <see cref="DelayAreaSupported"/> 为 false 时拿它代替选区版，延时热键在工程实现 194 前也走它）。按 <see cref="Pane.Settings.ScreenshotSettings.DelaySeconds"/> 倒计时：
    /// 立即发一次 <see cref="Countdown"/>(N)，之后每秒一次，到 0 时发 <see cref="Countdown"/>(0) 再发 <see cref="Requested"/>（来源照传）。
    /// 倒计时中：再调一次或再按延时热键 = 取消；按截图热键或调 <see cref="Request"/> = 立即截图；Esc（倒计时期间临时注册，结束即注销）、锁屏、能力停用 = 取消。
    /// 截图层已经开着时不做事。发起的面板（启动器、超级面板、托盘菜单）由宿主在开始倒计时时藏起来。
    /// </summary>
    void RequestDelayed(ScreenshotSource source) { }

    /// <summary>取消正在进行的倒计时（没有就不做事），发 <see cref="Countdown"/>(-1)。</summary>
    void CancelDelayed() { }

    /// <summary>倒计时变化，界面线程触发。界面据此显示、更新、收起倒计时提示；Remaining = 0 时界面立即收起（宿主随后 DwmFlush 再冻结）。</summary>
    event EventHandler<ScreenshotCountdown>? Countdown { add { } remove { } }

    // ↓ 选区后延时截图（2026-12-09 设计加，2.0 实测反馈，任务 194，docs/design.md「截图二期 → 延时截图」）。
    //   改成「先框选、再倒计时」：托盘、启动器、延时热键都以「延时模式」打开截图层，框好后点「开始倒计时」才倒计时；
    //   到点重新冻结，截图层带着原来的选区打开（选区由界面自己记着、自己恢复，服务不管）。
    //   都带默认实现：工程实现前 DelayAreaSupported = false，界面用上面的整屏 RequestDelayed 代替（没有选区框），延时热键仍是旧的整屏倒计时。

    /// <summary>服务支持选区后延时截图（<see cref="RequestDelayed(ScreenshotSource, ScreenRect)"/> 画选区框、延时热键改发 <see cref="DelayRequested"/>）。</summary>
    bool DelayAreaSupported => false;

    /// <summary>
    /// 选区后延时截图：截图层已经关掉、桌面是活的，按 <see cref="Pane.Settings.ScreenshotSettings.DelaySeconds"/> 倒计时，到点截 <paramref name="area"/>（虚拟桌面物理像素，只在一块屏上）。
    /// 和整屏版一样：立即发一次 <see cref="Countdown"/>(N)，每秒一次，到 0 时发 <see cref="Countdown"/>(0)、DwmFlush，再发 <see cref="Requested"/>（来源照传）；
    /// 取消、立即截、临时 Esc、锁屏 / 睡眠 / 能力停用取消的规则同整屏版。<see cref="ScreenshotCountdown.Monitor"/> 是选区所在的屏，<see cref="ScreenshotCountdown.Area"/> = <paramref name="area"/>。
    /// 区别：倒计时期间在选区外侧画 2 px 主题色框（同录屏倒计时的框：原生窗口、鼠标穿透、排除捕获），发 Countdown(0) 时一起收起；不在屏幕中间出提示（界面自己放倒计时条）。
    /// 正在倒计时（任一种）时调用 = 取消。截图层开着、长截图或录制中不做事。默认实现退回整屏版。
    /// </summary>
    void RequestDelayed(ScreenshotSource source, ScreenRect area) => RequestDelayed(source);

    /// <summary>
    /// 按了延时截图热键、且没有在倒计时（倒计时中按 = 取消，服务自己处理，不发这个事件）。界面线程触发；截图层开着时也照发（界面切到延时模式）。
    /// 界面收到后以延时模式打开截图层（<see cref="Request"/>），或把开着的截图层切到延时模式。<see cref="DelayAreaSupported"/> 为 true 时延时热键只走这里，不再直接整屏倒计时。
    /// </summary>
    event EventHandler? DelayRequested { add { } remove { } }

    /// <summary>各个热键注册失败的说明（同 <see cref="HotkeyProblem"/>），没问题为 null。变化时发 <see cref="ProblemChanged"/>。</summary>
    string? ProblemOf(ScreenshotHotkey which) => which switch
    {
        ScreenshotHotkey.Capture => HotkeyProblem,
        ScreenshotHotkey.Pin => PinHotkeyProblem,
        _ => null,
    };

    /// <summary>
    /// 本机识别文字（截图工具条「翻译」、贴图「翻译」，issue 104）：系统 OCR，按界面语言和已装的识别语言选；行高不到 20 像素的小字放大 2 倍再认。
    /// 按行拼接，行内按词间距补空格（中文之间不补）。系统没有识别能力或语言（未打包被拒、没有语言包）返回 null；认不出文字返回 ""。不联网、不发图片。
    /// 任务 190 起界面改调 <see cref="RecognizeAsync"/>；这个方法保留为「只用系统 OCR」，供 RecognizeAsync 回落和旧调用方使用，语义不变。
    /// </summary>
    Task<string?> RecognizeTextAsync(ScreenshotImage image, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// 扫二维码（只认二维码，quirc）：选区定下来后界面在后台调一次，选区一变就取消。最多返回 4 个，按从上到下、从左到右排。
    /// 长边超过 2048 先降采样找、再回原图解码。Bounds 是相对 <paramref name="image"/> 的像素矩形。认不出返回空列表，不抛异常（取消除外）。
    /// </summary>
    Task<IReadOnlyList<ScreenshotQrCode>> ScanQrAsync(ScreenshotImage image, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ScreenshotQrCode>>([]);

    /// <summary>
    /// 美化出图：圆角、阴影、背景渐变、文字水印（参数和画法见 <see cref="Pane.Settings.ScreenshotBeautify"/>）。尺寸都是 DIP，乘 <paramref name="scale"/>（截图所在屏的缩放）换成像素。
    /// 有背景：四周各加 Padding，输出不透明。没背景：圆角外和阴影是透明的，输出 <c>Alpha = true</c>，开了阴影时四周加阴影需要的边。
    /// 什么都没开时原样返回。界面在复制、保存、贴图之前调；识别图片和翻译用美化前的图。
    /// </summary>
    Task<ScreenshotImage> BeautifyAsync(ScreenshotImage image, Pane.Settings.ScreenshotBeautify style, double scale, CancellationToken cancellationToken) => Task.FromResult(image);

    /// <summary>
    /// 按颜色格式写色值（放大镜、C 复制、色卡贴图共用）。规则见 docs/design.md「截图二期」→「颜色格式」和 <see cref="Pane.Settings.ColorFormat"/>；
    /// Custom 用 <paramref name="template"/>，模板为空或无效时按 HEX。固定用不变文化（小数点是「.」）。
    /// </summary>
    string FormatColor(byte r, byte g, byte b, Pane.Settings.ColorFormat format, string? template) => $"#{r:X2}{g:X2}{b:X2}";

    /// <summary>检查自定义颜色模板，有问题返回给用户看的说明（资源 <c>Settings_Screenshot_TemplateUnknown</c> 等），没问题返回 null。设置页输入时调。</summary>
    string? CheckColorTemplate(string template) => null;

    // ↓ 贴图进阶（PANE-28，2026-12-02 设计加，任务 175）。热键在 Apply 时按 ScreenshotSettings 一起注册（null = 不注册），截图层开着时也照常触发

    /// <summary>按了「隐藏 / 显示全部贴图」热键。界面线程触发，宿主调 <c>App.TogglePins()</c>。</summary>
    event EventHandler? PinsToggleRequested { add { } remove { } }

    /// <summary>按了「恢复关闭的贴图」热键。界面线程触发，宿主调 <c>App.RestorePins()</c>。</summary>
    event EventHandler? PinRestoreRequested { add { } remove { } }

    /// <summary>按了「取消贴图穿透」热键。界面线程触发，宿主调 <c>App.ReleasePassThrough()</c>。</summary>
    event EventHandler? PinPassThroughOffRequested { add { } remove { } }

    /// <summary>把动图贴图的原始 GIF 存到「保存」文件夹（命名同 <see cref="SaveAsync"/>，扩展名 .gif），返回完整路径。</summary>
    Task<string> SaveAnimationAsync(byte[] gif, string? folder, CancellationToken cancellationToken) => Task.FromException<string>(new NotSupportedException());

    /// <summary>
    /// 实时窗口贴图：把顶层窗口 <paramref name="window"/> 中 <paramref name="source"/> 那一块（虚拟桌面物理像素）用 DWM 缩略图实时显示在 <paramref name="at"/>。
    /// 贴图窗口是本进程的原生顶层窗口，外观和手势同普通贴图（docs/design.md「贴图进阶」→「实时窗口贴图」）。源窗口不可用（已关闭、是 Pane 自己、受保护）返回 null。
    /// </summary>
    ILivePin? OpenLivePin(nint window, ScreenRect source, ScreenRect at) => null;

    // ↓ 长截图与录屏（PANE-29，2026-12-02 设计加，任务 176 / 177 / 181）。都带默认实现：工程实现前工具条不出「长截图」「录屏」，
    //   托盘、启动器不出「录屏」，界面照常编译运行。交互见 docs/design.md「长截图与录屏」，原型 prototype/screenshot.html。

    /// <summary>能做长截图（任务 176 实现后为 true）。false 时截图工具条不出「长截图」。</summary>
    bool LongShotSupported => false;

    /// <summary>
    /// 开始长截图（截图工具条「长截图」，截图层已经关掉、桌面恢复成活的）。<paramref name="area"/> 是选区（虚拟桌面物理像素，只在一块屏上）；
    /// <paramref name="window"/> 是单击吸附得到、之后没改过选区时的顶层窗口（按窗口采集，被遮挡也不影响），否则为 0（按屏幕区域采集）。
    /// 立即把选区当前画面作为第一段，选区外侧画主题色框（原生窗口、鼠标穿透、不进采集画面），之后用户滚动就实时拼接。
    /// <paramref name="previewWidth"/> × <paramref name="previewHeight"/>：面板里预览区的物理像素大小，<see cref="LongShotProgress.Preview"/> 按它缩小。
    /// 截图层、其他长截图或录制正在进行时返回 null；系统不支持时抛异常（界面提示「长截图失败：原因」）。
    /// </summary>
    ILongShot? StartLongShot(ScreenRect area, nint window, int previewWidth, int previewHeight) => null;

    /// <summary>
    /// 四向长截图（任务 185，PANE-42，2026-12-03 设计加）：同上，另给横向预览框 <paramref name="stripWidth"/> × <paramref name="stripHeight"/>（物理像素）。
    /// 主轴锁定到 <see cref="LongShotDirection.Left"/> / <see cref="LongShotDirection.Right"/> 后，<see cref="LongShotProgress.Preview"/> 按横向框缩小（见 <see cref="LongShotProgress"/>）。
    /// 界面只调这一个；默认实现转给上面的四参数版（只支持纵向），工程实现四向后改为实现这一个。
    /// </summary>
    ILongShot? StartLongShot(ScreenRect area, nint window, int previewWidth, int previewHeight, int stripWidth, int stripHeight)
        => StartLongShot(area, window, previewWidth, previewHeight);

    /// <summary>能录哪些（任务 177 实现 MP4 / GIF，任务 181 加声音）。None 时截图工具条、托盘、启动器都不出「录屏」。</summary>
    RecordSupport RecordSupport => RecordSupport.None;

    /// <summary>
    /// 按了录屏热键（<see cref="Pane.Settings.ScreenshotSettings.RecordHotkey"/>，Apply 时注册，null = 不注册；截图层开着、录制中也照常触发）。界面线程触发。
    /// 界面决定做什么：正在录制 = 停止并保存；倒计时中 = 取消；截图层开着 = 切到录屏模式；否则以录屏模式打开截图层（宿主照 <see cref="Requested"/> 的流程冻结）。
    /// </summary>
    event EventHandler? RecordRequested { add { } remove { } }

    /// <summary>
    /// 按了提取文字热键（<see cref="Pane.Settings.ScreenshotSettings.ExtractHotkey"/>，Apply 时注册，null = 不注册；截图层开着时也照常触发）。界面线程触发。
    /// 界面决定做什么：截图层开着且有选区 = 提取选区的文字；没有选区 = 切到取字模式；没开 = 以取字模式打开截图层（宿主照 <see cref="Requested"/> 的流程冻结）。
    /// </summary>
    event EventHandler? ExtractRequested { add { } remove { } }

    /// <summary>
    /// 开始录制（录屏条「开始录制」，截图层已经关掉）。先按 <see cref="RecordRequest.Countdown"/> 倒计时（期间临时注册 Esc，发 <see cref="IScreenRecording.CancelRequested"/>），
    /// 再录制。区域外侧画框（原生窗口、鼠标穿透、不进录制画面）。立即失败（编码器不可用、区域无效）抛异常；截图层、长截图或另一段录制进行时返回 null。
    /// </summary>
    IScreenRecording? StartRecording(RecordRequest request) => null;

    /// <summary>把一个文件（录好的 MP4 / GIF）以文件形式放进系统剪贴板（同资源管理器复制文件），可直接粘贴到聊天或文件夹。不进剪贴板历史。</summary>
    Task CopyFileAsync(string path, CancellationToken cancellationToken) => Task.FromException(new NotSupportedException());

    // ↓ 离线文字识别（PANE-46，issue 117，2026-12-07 设计加，任务 190）。都带默认实现：阶段 B 之前「提取文字」「翻译」照旧走系统 OCR
    //   （上面的 RecognizeTextAsync），设置页不出「离线增强模型」。交互见 docs/design.md「离线文字识别」，原型 prototype/settings.html#screenshot。

    /// <summary>离线模型包的管理（下载、取消、换位置、删除）。null = 这个构建没有离线识别能力（阶段 B 之前），设置页只说明系统自带识别。</summary>
    IOcrModelManager? OcrModels => null;

    /// <summary>
    /// 识别文字（截图工具条「提取文字」「翻译」、贴图菜单同名两项都走这里；界面不再直接调 <see cref="RecognizeTextAsync"/>）。
    /// 引擎：<see cref="OcrRequest.Engine"/> 为 null 时按 <see cref="Pane.Settings.OcrSettings.Engine"/>；要离线但模型不是 Ready（没下载、下载 / 迁移中、损坏、找不到）、
    /// 或离线识别进程失败（崩溃、超时、CPU 不支持、格式不对）时，这一次改用系统 OCR，结果里 <see cref="OcrRecognitionResult.Fallback"/> 写明原因。
    /// 两个引擎都不可用：<see cref="OcrOutcome.Unavailable"/>。不联网、不发图片；不会因为失败自动改走「识别图片」。取消抛 <see cref="OperationCanceledException"/>，不回落。
    /// 默认实现（阶段 B 之前）：只用系统 OCR，没有模型服务时 Fallback = None。
    /// </summary>
    async Task<OcrRecognitionResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = await RecognizeTextAsync(request.Image, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var fallback = request.Engine == Pane.Settings.OcrEngineKind.System || OcrModels is not { } models ? OcrFallback.None
            : models.State.Status switch
            {
                OcrModelStatus.Ready => OcrFallback.Failed,
                OcrModelStatus.Damaged => OcrFallback.Damaged,
                OcrModelStatus.Missing => OcrFallback.Missing,
                OcrModelStatus.Downloading or OcrModelStatus.Verifying or OcrModelStatus.Moving => OcrFallback.Busy,
                _ => OcrFallback.NotInstalled,
            };
        return OcrRecognitionResult.FromSystem(text, fallback);
    }
}

// ---------------- 文字识别与离线模型（PANE-46，任务 190） ----------------
// 类型名都避开 Windows.Media.Ocr 里的 OcrEngine / OcrResult / OcrLine / OcrWord（服务同时引用两个命名空间）。

/// <summary>一次识别请求。<paramref name="Image"/>：选区合成后的位图（带标注、不带美化，物理像素）。<paramref name="Engine"/>：null = 按设置；System = 只用系统 OCR（不启动离线识别进程）。</summary>
public sealed record OcrRequest(ScreenshotImage Image, Pane.Settings.OcrEngineKind? Engine = null);

/// <summary>识别结果的大类。Text = 有文字；NoText = 认不出文字（空白图、纯图形）；Unavailable = 两个引擎都不能用（系统没有识别语言、离线也没就绪或失败）。</summary>
public enum OcrOutcome { Text, NoText, Unavailable }

/// <summary>
/// 想用离线模型却改用了系统 OCR 的原因（界面在结果窗口底栏说明）。None = 用的就是想用的引擎（或这个构建没有离线能力）；
/// NotInstalled = 还没下载（界面给「下载离线增强模型」入口，不当成问题）；Damaged = 模型文件缺失或校验不符；Missing = 模型文件夹找不到（拔盘、改名、没权限）；
/// Busy = 正在下载、校验或迁移；Failed = 离线识别进程失败（<see cref="OcrRecognitionResult.Detail"/> 给原因）。
/// </summary>
public enum OcrFallback { None, NotInstalled, Damaged, Missing, Busy, Failed }

/// <summary>
/// 一行文字。<paramref name="Bounds"/>：相对请求图片的物理像素外接矩形（离线模型的四边形取外接矩形；系统 OCR 取词框并集）。
/// <paramref name="Confidence"/>：0～1，离线模型给，系统 OCR 为 null。首版界面不画框，留给以后「在图上选字」。
/// </summary>
public sealed record OcrTextLine(string Text, ScreenRect Bounds, double? Confidence = null);

/// <summary>
/// 识别结果。<paramref name="Text"/>：按阅读顺序用换行连起来的全文（中日韩字之间不补空格，保留拉丁词之间的空格）；没有文字时为 ""。
/// <paramref name="Engine"/>：实际用的引擎。<paramref name="EngineVersion"/>：离线时是模型包版本（如「PP-OCRv6 small 2026.12.1」），系统时为 null。
/// <paramref name="Lines"/>：逐行结果（可以为空列表，系统 OCR 旧实现不给行）。<paramref name="Detail"/>：Fallback = Failed 或 Outcome = Unavailable 时给用户看的原因，可为 null。
/// </summary>
public sealed record OcrRecognitionResult(OcrOutcome Outcome, string Text, Pane.Settings.OcrEngineKind Engine, IReadOnlyList<OcrTextLine> Lines,
    string? EngineVersion = null, OcrFallback Fallback = OcrFallback.None, string? Detail = null)
{
    /// <summary>把旧的 <see cref="IScreenshotService.RecognizeTextAsync"/> 结果包成新结果：null = 不可用，空白 = 没有文字。</summary>
    public static OcrRecognitionResult FromSystem(string? text, OcrFallback fallback = OcrFallback.None) => new(
        text is null ? OcrOutcome.Unavailable : string.IsNullOrWhiteSpace(text) ? OcrOutcome.NoText : OcrOutcome.Text,
        text?.Trim('\r', '\n') ?? "", Pane.Settings.OcrEngineKind.System, [], null, fallback);
}

/// <summary>模型包的种类。Base = 通用包（引擎 + 简繁中 / 英 / 日识别模型），首版只有它；Extension = 语言扩展包（如韩文，等真值样本验收后才开放，界面首版不画）。</summary>
public enum OcrPackKind { Base, Extension }

/// <summary>
/// 一个可装的模型包（来自这个 Pane 构建内置的允许清单，不联网就能读）。
/// <paramref name="Id"/>：稳定标识（基础包 "cjk"）；<paramref name="Version"/>：包版本（如 "2026.12.1"）；<paramref name="Model"/>：给用户看的模型名（如 "PP-OCRv6 small"）；
/// <paramref name="Languages"/>：BCP-47 语言标记（基础包 zh-Hans、zh-Hant、en、ja）；<paramref name="DownloadBytes"/>：要下载的字节数（基础包含引擎，约 31.0 MiB）；
/// <paramref name="ModelBytes"/>：展开后放在模型目录的字节数（约 30.3 MiB）；<paramref name="EngineBytes"/>：放在安装目录的识别引擎字节数（约 13.6 MiB，扩展包为 0）。
/// </summary>
public sealed record OcrPackInfo(string Id, OcrPackKind Kind, string Version, string Model, IReadOnlyList<string> Languages,
    long DownloadBytes, long ModelBytes, long EngineBytes);

/// <summary>
/// 离线模型的状态。NotInstalled = 没下载；Downloading = 下载中（有进度）；Verifying = 校验、解压中；Moving = 迁移到新位置中（有进度）；
/// Ready = 可用；Damaged = 文件缺失或校验不符（识别时改用系统 OCR）；Missing = 模型文件夹找不到（拔盘、改名、没权限；配置保留，不会静默下到系统盘）；
/// Failed = 上次下载失败且没有可用的包（<see cref="OcrModelState.Error"/> 给原因；有旧包可用时状态仍是 Ready，只带 Error）。
/// </summary>
public enum OcrModelStatus { NotInstalled, Downloading, Verifying, Moving, Ready, Damaged, Missing, Failed }

/// <summary>
/// 离线模型此刻的状态（界面整块按它画，只读、不可变）。
/// <paramref name="Directory"/>：模型目录（设置里的 ModelDirectory，null 时为默认位置的完整路径）；<paramref name="IsDefaultDirectory"/>：是不是默认位置。
/// <paramref name="Version"/>：已装的包版本（Ready / Damaged 时有）；<paramref name="ModelBytes"/> / <paramref name="EngineBytes"/>：已装的实际占用（没装为 0）。
/// <paramref name="Done"/> / <paramref name="Total"/>：Downloading 时是已下载 / 总字节，Moving 时是已复制 / 总字节，其余为 0。
/// <paramref name="Error"/>：最近一次下载、迁移、删除失败给用户看的原因（Failed 时必有；Ready 时也可能有，如迁移失败、仍用原位置）；下一次操作开始时清掉。
/// <paramref name="Extensions"/>：已装的扩展包 Id（预留，首版总是空）。
/// </summary>
public sealed record OcrModelState(OcrModelStatus Status, string Directory, bool IsDefaultDirectory, string? Version = null,
    long ModelBytes = 0, long EngineBytes = 0, long Done = 0, long Total = 0, string? Error = null, IReadOnlyList<string>? Extensions = null)
{
    /// <summary>正在下载、校验或迁移（这时界面只给「取消」）。</summary>
    public bool Busy => Status is OcrModelStatus.Downloading or OcrModelStatus.Verifying or OcrModelStatus.Moving;
    /// <summary>有已装的包（可用或需要修复），设置页出「识别引擎」选择和「删除」。</summary>
    public bool Installed => Status is OcrModelStatus.Ready or OcrModelStatus.Damaged or OcrModelStatus.Missing || Version != null;
}

/// <summary>
/// 检查用户选的文件夹能不能放模型（<see cref="IOcrModelManager.CheckFolderAsync"/>）。Usable = 可以放（空的或没有 Pane 的模型）；
/// HasPack = 已有完整、校验通过、和这个 Pane 兼容的包，可以原位复用（不用下载）；Unusable = 不能用（<see cref="OcrFolderCheck.Problem"/> 给原因）。
/// </summary>
public enum OcrFolderVerdict { Usable, HasPack, Unusable }

/// <summary>
/// 文件夹检查结果。<paramref name="Directory"/>：实际要用的模型目录——所选文件夹本身带 Pane 模型目录标记就是它，否则是它下面的「Pane OCR」子文件夹。
/// <paramref name="FreeBytes"/>：所在卷的可用空间；<paramref name="Version"/>：HasPack 时已有包的版本；<paramref name="Problem"/>：Unusable 时给用户看的原因
/// （系统 / 安装目录、和当前目录嵌套、网络位置、重解析点、没有写权限、空间不足等，文案用 <c>Settings_Ocr_Folder*</c> 资源）。
/// </summary>
public sealed record OcrFolderCheck(string Directory, OcrFolderVerdict Verdict, long FreeBytes, string? Version = null, string? Problem = null);

/// <summary>
/// 换位置的方式（<see cref="IOcrModelManager.MoveAsync"/>）。Migrate = 把当前可用的包复制到新位置、逐个校验、切换，成功后删掉原位置里 Pane 自己的模型文件（只删清单里的）；
/// Reuse = 新位置已有完整的包，校验后直接用（不下载；原位置的包不动）；Switch = 只换位置（当前没有可用的包，之后在新位置下载）。
/// </summary>
public enum OcrMoveMode { Migrate, Reuse, Switch }

/// <summary>
/// 离线模型包的管理（PANE-46，任务 190）。只管模型数据和识别引擎文件，不管识别本身（识别走 <see cref="IScreenshotService.RecognizeAsync"/>）。
/// 规则：只在用户点「下载」后才建目录、才联网；只访问内置清单里的受信下载源；包按清单逐文件校验 SHA-256 后才启用；删除、迁移只动清单里的文件，
/// 目录里其他文件和用户选的父文件夹一律保留。识别引擎（EXE / DLL）只放在安装目录下固定位置，按程序内置哈希校验后才加载，不放进模型目录。细则见任务 190「阶段 B」。
/// </summary>
public interface IOcrModelManager
{
    /// <summary>当前状态。</summary>
    OcrModelState State { get; }

    /// <summary>这个构建能装的包（内置允许清单）。第一项是基础包；首版只有基础包，扩展包（韩文等）验收前不列出。</summary>
    IReadOnlyList<OcrPackInfo> Packs { get; }

    /// <summary>默认模型目录的完整路径（安装版 %LocalAppData%\Pane\ocr-models，便携版 data\ocr-models）。</summary>
    string DefaultDirectory { get; }

    /// <summary>状态或进度变化。界面线程触发；进度最多每 250 毫秒一次。</summary>
    event EventHandler? Changed;

    /// <summary>
    /// 下载并安装基础包到当前目录（没装时「下载」、Damaged 时「修复」、Failed 时「重试」都调它；已就绪时不做事）。支持断点续传（同版本的分片还在就接着下）。
    /// 进度经 <see cref="State"/>（Downloading → Verifying → Ready）和 <see cref="Changed"/> 报。失败抛 <see cref="OcrModelException"/>（Message 给用户看），
    /// 状态变 Failed（或保留可用的旧包并带 Error）；取消抛 <see cref="OperationCanceledException"/>，回到开始前的状态，保留分片。
    /// </summary>
    Task DownloadAsync(CancellationToken cancellationToken);

    /// <summary>取消正在进行的下载或迁移（同取消对应调用的令牌；没有就不做事）。</summary>
    void Cancel();

    /// <summary>检查选择器返回的文件夹；传 null 时直接检查默认模型目录。不写文件、不建目录。</summary>
    Task<OcrFolderCheck> CheckFolderAsync(string? folder, CancellationToken cancellationToken);

    /// <summary>
    /// 换模型位置。<paramref name="directory"/>：<see cref="OcrFolderCheck.Directory"/>，null = 回到默认位置。成功后服务自己把
    /// <see cref="Pane.Settings.OcrSettings.ModelDirectory"/> 存进设置（默认位置存 null）；失败抛 <see cref="OcrModelException"/>，取消抛
    /// <see cref="OperationCanceledException"/>，两种情况都继续用原位置。迁移期间识别改用系统 OCR（Fallback = Busy）。
    /// </summary>
    Task MoveAsync(string? directory, OcrMoveMode mode, CancellationToken cancellationToken);

    /// <summary>
    /// 删除离线模型和识别引擎（只删清单里的文件；目录空了才删目录），之后识别回到系统 OCR。返回释放的字节数。
    /// 识别进程在用时先停掉再删；删不掉的文件（被占用）下次启动再删，不报错。设置里的 Engine 不改（再下载后自动用离线）。
    /// </summary>
    Task<long> DeleteAsync(CancellationToken cancellationToken);
}

/// <summary>离线模型的下载、迁移、删除失败。Message 是给用户看的原因（界面资源 <c>Settings_Ocr_Error*</c>，或服务自己格式化的说明）。</summary>
public sealed class OcrModelException(string message, Exception? inner = null) : Exception(message, inner);

// ---------------- 长截图（PANE-29，任务 176） ----------------

/// <summary>
/// 长截图的上限（物理像素）。主轴方向的长度到 MaxExtent（纵向是高、横向是宽）或总像素到 MaxPixels 自动停止拼接（<see cref="LongShotStatus.Limit"/>）；
/// 超过 MaxComposePixels 只能保存，不能复制。
/// </summary>
public static class LongShotLimits
{
    /// <summary>宽、高单边最大值（任务 185 起四向共用）。</summary>
    public const int MaxExtent = 32768;
    /// <summary>旧名（任务 176，只有纵向时的高度上限），等于 <see cref="MaxExtent"/>，留着兼容。</summary>
    public const int MaxHeight = MaxExtent;
    public const long MaxPixels = 96_000_000, MaxComposePixels = 32_000_000;
}

/// <summary>
/// 长截图的拼接方向（任务 185，PANE-42）：新内容从哪一边出来。Ready 时为 Down（还没锁定）；用户第一次有效滚动后锁定主轴，本次长截图不再变。
/// Down：往下滚、图向下长（任务 176 原有）；Up：往上滚、图向上长；Right：往右滚、图向右长；Left：往左滚、图向左长。
/// </summary>
public enum LongShotDirection { Down, Up, Left, Right }

/// <summary>
/// 长截图的状态（面板上的一行字，四向通用）。Ready：还没滚动；Stitching：正在拼接；AutoScrolling：正在自动滚动；AutoPaused：用户动了鼠标，自动滚动已暂停；
/// Mismatch：找不到和上一段的重叠，没有写入，等用户往回滚；TooFast：一次滚过的距离超过选区主轴方向尺寸（纵向是高、横向是宽）的 2/3，没有写入，等用户往回滚；
/// Bottom：连续几次滚动都没有新内容（可能到了拼接方向的尽头，四向都用这一个；自动滚动停下，手动仍可继续）；Limit：到上限，已停止拼接；
/// SourceLost：窗口关了、锁屏、显示器变了，已停止拼接；AutoBlocked：无法替这个窗口滚动（以管理员身份运行、不支持水平滚轮等），已回到手动。
/// 停止拼接以后已拼好的部分照样能复制、保存。
/// </summary>
public enum LongShotStatus { Ready, Stitching, AutoScrolling, AutoPaused, Mismatch, TooFast, Bottom, Limit, SourceLost, AutoBlocked }

/// <summary>
/// 长截图进度。预览、拼缝、新写入都按 <paramref name="Direction"/> 取「最新的一端」：
/// <list type="bullet">
/// <item>Down：拼好的图缩到预览框宽度，取最底下不超过预览框高度的一截；新写入在底部。</item>
/// <item>Up：缩到预览框宽度，取最顶上不超过预览框高度的一截；新写入在顶部。</item>
/// <item>Right：缩到横向框高度，取最右边不超过横向框宽度的一截；新写入在右侧。</item>
/// <item>Left：缩到横向框高度，取最左边不超过横向框宽度的一截；新写入在左侧。</item>
/// </list>
/// 纵向用 StartLongShot 的 previewWidth × previewHeight，横向用 stripWidth × stripHeight（服务只实现四参数版时一直是纵向）。
/// </summary>
/// <param name="Width">拼好的图宽（物理像素，自动裁剪前）。</param>
/// <param name="Height">拼好的图高（物理像素，自动裁剪前）。</param>
/// <param name="Preview">拼好的图缩小后最新一端的那一截（BGRA，见上）；没有变化时沿用上一张（同一个对象）。</param>
/// <param name="Seams">拼缝在 <paramref name="Preview"/> 里沿主轴的坐标（像素）：纵向是纵坐标（从上往下），横向是横坐标（从左往右）；只列落在这一截里的。</param>
/// <param name="Appended">这次新写入的部分在 <paramref name="Preview"/> 最新一端占多少（像素，纵向是高、横向是宽），界面在那一块闪一下主题色；没有新写入为 0。</param>
/// <param name="FixedTop">主轴起点一侧不随内容滚动的固定区（物理像素，框上打斜线，只保留一次）：纵向是选区顶部的高度（标题栏、吸顶栏），横向是选区左侧的宽度。</param>
/// <param name="FixedBottom">主轴终点一侧的固定区（物理像素）：纵向是选区底部的高度，横向是选区右侧的宽度；结束时接在图的对应一端。</param>
/// <param name="Direction">拼接方向（任务 185）。Ready 时为 Down；锁定后不变。</param>
public sealed record LongShotProgress(LongShotStatus Status, int Width, int Height, ScreenshotImage? Preview, IReadOnlyList<int> Seams, int Appended, int FixedTop = 0, int FixedBottom = 0,
    LongShotDirection Direction = LongShotDirection.Down)
{
    /// <summary>横向（Left / Right）：面板切成横向长条预览、停靠在选区下方。</summary>
    public bool Horizontal => Direction is LongShotDirection.Left or LongShotDirection.Right;
}

/// <summary>
/// 一次长截图（任务 176）。所有成员界面线程调用、界面线程回调。Dispose = 取消：停止采集和自动滚动、关掉框、删掉临时条带，不提示。
/// </summary>
public interface ILongShot : IDisposable
{
    LongShotProgress Progress { get; }
    /// <summary>状态、尺寸、预览变了（拼接时最多每秒 10 次）。</summary>
    event EventHandler<LongShotProgress>? Changed;
    /// <summary>长截图进行中按了截图热键：界面当成「复制」（图太长时当成「保存」）。服务这时不发 <see cref="IScreenshotService.Requested"/>。</summary>
    event EventHandler? FinishRequested;
    /// <summary>按了 Esc（长截图期间临时注册，结束即注销）：界面当成「取消」。</summary>
    event EventHandler? CancelRequested;
    /// <summary>
    /// 自动滚动。设成 true：鼠标指针移到选区中间（只移这一次）再开始按锁定的方向滚（Down / Up 发纵向滚轮，Right / Left 发水平滚轮；还没锁定时按 Down 开始并锁定），每次等画面停稳、按新增行数调间隔；
    /// 用户移动鼠标（超过 6 像素）、鼠标下不再是目标窗口、前台变了时停下并发 AutoPaused；到底发 Bottom；没法替它滚发 AutoBlocked。设成 false 立即停。
    /// </summary>
    bool AutoScroll { get; set; }
    /// <summary>停止拼接，按设置自动裁剪（<see cref="Pane.Settings.ScreenshotSettings.LongShotTrim"/>）后合成一整张（复制用）。像素数超过 MaxComposePixels 时抛异常（界面先挡住）。</summary>
    Task<ScreenshotImage> ComposeAsync(CancellationToken cancellationToken);
    /// <summary>停止拼接，自动裁剪后按条带写 PNG（不在内存里拼整张），命名和文件夹同 <see cref="IScreenshotService.SaveAsync"/>，返回完整路径。</summary>
    Task<string> SaveAsync(string? folder, CancellationToken cancellationToken);
}

// ---------------- 录屏（PANE-29，任务 177；声音任务 181） ----------------

/// <summary>能录的东西。Mp4 / Gif：系统有对应编码（N 版系统可能没有 H.264 编码器，只给 Gif）；SystemAudio / Microphone：任务 181 验收后才给，界面据此显示两个声音开关。</summary>
[Flags]
public enum RecordSupport { None = 0, Mp4 = 1, Gif = 2, SystemAudio = 4, Microphone = 8 }

/// <summary>录屏的上限：GIF 最长 60 秒；MP4 最长 2 小时；所在磁盘剩余不到 1 GB 时自动停止（<see cref="RecordingNote.LimitReached"/> / <see cref="RecordingNote.DiskLow"/>）。</summary>
public static class RecordLimits
{
    public static readonly TimeSpan MaxGif = TimeSpan.FromSeconds(60), MaxMp4 = TimeSpan.FromHours(2);
    public const long MinFreeBytes = 1L << 30;
}

/// <summary>
/// 一次录制的参数。Area：区域（虚拟桌面物理像素，只在一块屏上）；Window：单击吸附得到、之后没改过选区时的顶层窗口（按窗口录：跟着窗口走、被遮挡照录，
/// 窗口改大小时画面等比缩放、补边），否则为 0（按屏幕区域录）；Options：录屏设置（格式、帧率、GIF 画质、倒计时、鼠标指针、键鼠回显、声音、文件夹）。
/// 声音只在 MP4、且 <see cref="IScreenshotService.RecordSupport"/> 有对应项时生效。
/// </summary>
public sealed record RecordRequest(ScreenRect Area, nint Window, Pane.Settings.RecordSettings Options)
{
    /// <summary>倒计时秒数（0 = 直接开始）。</summary>
    public int Countdown => Options.EffectiveCountdown;
}

/// <summary>
/// 录制的状态。Countdown：倒计时中（<see cref="RecordingProgress.Countdown"/> 还剩几秒）；Recording；Paused；
/// Ending：服务自己要停（到上限、磁盘不够、窗口关了、锁屏、设备丢失），界面收到后调 <see cref="IScreenRecording.StopAsync"/> 收尾；
/// Saving：正在写完文件；Saved：已保存；Cancelled：倒计时中取消；Failed：写文件失败（<see cref="IScreenRecording.StopAsync"/> 抛异常）。
/// </summary>
public enum RecordingStatus { Countdown, Recording, Paused, Ending, Saving, Saved, Cancelled, Failed }

/// <summary>
/// 录制中要告诉用户的事（每种只发一次）：LimitReached / DiskLow / SourceClosed / Interrupted 伴随 Ending；
/// SystemAudioUnavailable / MicrophoneUnavailable：那一路声音用不了（没有设备、被拒绝、拔掉了），画面照录。
/// </summary>
public enum RecordingNote { None, LimitReached, DiskLow, SourceClosed, Interrupted, SystemAudioUnavailable, MicrophoneUnavailable }

/// <param name="Countdown">Status = Countdown 时还剩几秒。</param>
/// <param name="Elapsed">已录时长（不含暂停）。</param>
/// <param name="Bytes">已写的字节数（估计，MP4 写完前不含索引）。</param>
/// <param name="Area">区域现在在哪（按窗口录时窗口挪了会变），界面据此挪录制条。</param>
public readonly record struct RecordingProgress(RecordingStatus Status, int Countdown, TimeSpan Elapsed, long Bytes, ScreenRect Area, RecordingNote Note = RecordingNote.None);

/// <param name="Path">保存的文件（默认「视频\Pane 录屏\Pane 录屏 yyyy-MM-dd HHmmss.mp4」，重名加「 (2)」…；文件夹见 <see cref="Pane.Settings.RecordSettings.Folder"/>）。</param>
/// <param name="Poster">结果卡片的封面：第一帧缩到宽 560 像素以内（BGRA），取不到为 null。</param>
/// <param name="Partial">录制意外中断，只保存了中断前完整的部分。</param>
public sealed record RecordingResult(string Path, Pane.Settings.RecordFormat Format, TimeSpan Duration, long Bytes, int Width, int Height, ScreenshotImage? Poster, bool Partial = false);

/// <summary>
/// 一段录制（任务 177）。所有成员界面线程调用、界面线程回调。保存前 Dispose = 放弃：停止、删掉临时文件、关掉框，不提示；
/// <see cref="StopAsync"/> 已返回结果后 Dispose 只释放资源，不删已保存的文件。
/// 录制期间不拦 Esc（被录的程序要用）；停止靠录制条、录屏热键或托盘「停止录制」。
/// </summary>
public interface IScreenRecording : IDisposable
{
    RecordingProgress Progress { get; }
    /// <summary>状态变化时发；录制中每 250 毫秒发一次（计时、字节数）。</summary>
    event EventHandler<RecordingProgress>? Changed;
    /// <summary>倒计时中按了 Esc：界面当成「取消」。</summary>
    event EventHandler? CancelRequested;
    /// <summary>暂停（不推进时间轴，框变虚线）；倒计时中、已停止时不做事。</summary>
    void Pause();
    void Resume();
    /// <summary>停止并保存，返回结果；倒计时中调 = 取消（任务以 <see cref="OperationCanceledException"/> 结束）。可重复调用，返回同一个结果。</summary>
    Task<RecordingResult> StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// 倒计时：Remaining = 还剩几秒（&gt; 0）、0 = 马上冻结（界面立即收起提示）、-1 = 已取消。Monitor = 鼠标所在显示器（提示显示在这块屏上）；
/// 选区后延时截图（任务 194）时 Monitor = 选区所在的屏、Area = 选区，整屏倒计时为 null。
/// </summary>
public readonly record struct ScreenshotCountdown(int Remaining, ScreenRect Monitor, ScreenRect? Area = null);

/// <summary>截图能力的各个热键（报占用用）。</summary>
public enum ScreenshotHotkey { Capture, Pin, Delay, PinsToggle, PinRestore, PinPassThroughOff, Record, ExtractText }

/// <summary>认出的一个二维码。Text：解码后的文字（按二维码自己声明的编码转，默认 UTF-8，最多 4096 字）；Bounds：在扫描图里的位置。</summary>
public sealed record ScreenshotQrCode(string Text, ScreenRect Bounds);

/// <summary>
/// 一张实时窗口贴图（PANE-28，任务 175 实现）。界面拿它接右键菜单和集中管理（隐藏 / 显示全部、关闭全部、分组、穿透），和普通贴图一视同仁。
/// 所有成员界面线程调用、界面线程回调。
/// </summary>
public interface ILivePin
{
    /// <summary>贴图窗口关了（用户双击、Esc、菜单关闭，或源窗口关闭）。</summary>
    event EventHandler? Closed;
    /// <summary>贴图上点了右键，参数是那一刻的鼠标物理坐标。界面弹贴图右键菜单。</summary>
    event EventHandler<(int X, int Y)>? MenuRequested;
    /// <summary>不透明度 0.2～1。</summary>
    double Opacity { get; set; }
    /// <summary>鼠标穿透（点击落到下面的窗口；描边换成虚线）。</summary>
    bool ClickThrough { get; set; }
    /// <summary>显示 / 隐藏（隐藏时注销缩略图，不占合成）。</summary>
    bool Visible { get; set; }
    /// <summary>折叠成 64 × 64（DIP）缩略图；单击展开。</summary>
    bool Folded { get; set; }
    /// <summary>分组色点（0xRRGGBB），null = 不分组。</summary>
    uint? GroupColor { get; set; }
    /// <summary>右键菜单开着时描主题色（同普通贴图）。</summary>
    bool MenuOpen { get; set; }
    void ResetSize();
    void Close();
}

/// <summary>
/// 贴图窗口宿主的额外能力（PANE-28，任务 175 在 Hosting/ScreenshotWindow 上实现）。界面按 <c>is IPinWindowHost</c> 判断，没实现前不出对应入口。
/// </summary>
public interface IPinWindowHost
{
    /// <summary>显示 / 隐藏（不关窗、不丢内容；隐藏期间不抢焦点）。</summary>
    void SetVisible(bool visible);
    /// <summary>鼠标穿透：开着时点击、滚轮、拖动都落到下面的窗口（另一个进程也一样），先放掉捕获、关掉菜单；关掉时恢复原来的样式。</summary>
    void SetClickThrough(bool on);
    /// <summary>
    /// 把窗口左上角挪到虚拟桌面物理像素 (x, y)，不改大小、层序、激活（界面拖动贴图时每次 PointerMoved 调）。
    /// 拖动跨屏换 DPI 时，WM_DPICHANGED 不得按系统建议矩形改位置（会被拉回、跳动），保持本次 MoveTo 的位置和原有物理像素大小。
    /// 贴图不再用 WM_NCLBUTTONDOWN 模态移动循环（Issue #103 真机问题，任务 175）。
    /// </summary>
    void MoveTo(int x, int y);
}

/// <summary>贴到屏幕上的是什么（PANE-24 / PANE-28）。贴图进阶（PANE-28）起三种都画：图片（含动图）、文字卡片、色卡。</summary>
public enum PinContentKind { Image, Text, Color }

/// <param name="Image">Kind = Image 时的像素（同截图的 BGRA）。</param>
/// <param name="Text">Kind = Text 时的原文（最多 20000 字，超了截断）；Kind = Color 时是规范化的 #RRGGBB。</param>
/// <param name="Gif">PANE-28（任务 175）：Kind = Image 且来源是 GIF（剪贴板的 GIF 格式、复制的 .gif 文件、历史里的 .gif 文件）时的原始字节（最多 32 MB），Image 是第一帧。界面播放动画，「复制」给第一帧，「保存」存原 GIF。</param>
public sealed record PinContent(PinContentKind Kind, ScreenshotImage? Image = null, string? Text = null, byte[]? Gif = null);
