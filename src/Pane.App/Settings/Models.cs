namespace Pane.Settings;
[Flags] public enum KeyModifiers { None=0, Ctrl=1, Alt=2, Shift=4, Win=8 }
public enum ThemeMode { System, Light, Dark }
public sealed record PaneSettings(int Version, GeneralSettings General, LauncherSettings Launcher, ClipboardSettings Clipboard) {
    AppLibrarySettings appLibrary = new();
    public AppLibrarySettings AppLibrary { get => appLibrary; init => appLibrary = value ?? new(); }
    AiSettings ai=new(); public AiSettings Ai { get=>ai; init=>ai=value??new(); } IconSettings icons=new(); public IconSettings Icons { get=>icons; init=>icons=value??new(); } SuperPanelSettings superPanel=new(); public SuperPanelSettings SuperPanel { get=>superPanel; init=>superPanel=value??new(); } UpdateSettings update=new(); public UpdateSettings Update { get=>update; init=>update=value??new(); } RenameSettings rename=new(); public RenameSettings Rename { get=>rename; init=>rename=value??new(); } FolderJumpSettings folderJump=new(); public FolderJumpSettings FolderJump { get=>folderJump; init=>folderJump=value??new(); }
    // 受限单键按动作标识保存在本机。旧字段始终保留原组合键或双敲。
    LocalHotkeyOverrides localHotkeys = new();
    public LocalHotkeyOverrides LocalHotkeys { get => localHotkeys; init => localHotkeys = value ?? new(); }
    Pane.Contracts.SyncOptions syncOptions = new();
    public Pane.Contracts.SyncOptions SyncOptions { get => syncOptions; init => syncOptions = value ?? new(); }
    public bool RemoteAppExclusionMigrated { get; init; }
    public bool LauncherSwitchesRestored { get; init; }
    public long LauncherSwitchesRestoredAt { get; init; }
    WordsSettings words=new(); public WordsSettings Words { get=>words; init=>words=value??new(); }
    JsonToolSettings json=new(); public JsonToolSettings Json { get=>json; init=>json=value??new(); }
    // 备忘录（设计加，2026-11-25，任务 123，docs/design.md「备忘录」）
    MemoSettings memo=new(); public MemoSettings Memo { get=>memo; init=>memo=value??new(); }
    // 截图（设计加，2026-11-27，任务 165，docs/design.md「截图第一期」）
    ScreenshotSettings screenshot=new(); public ScreenshotSettings Screenshot { get=>screenshot; init=>screenshot=value??new(); }
    StorageSettings storage=new(); public StorageSettings Storage { get=>storage; init=>storage=value??new(); }
    AgentSettings agent=new(); public AgentSettings Agent { get=>agent; init=>agent=value??new(); }
    // 能力模块的启用状态（设计加，2026-11-04，055）：键是 Pane.Contracts.ModuleIds，没写的用 ModuleInfo.DefaultEnabled。
    // 旧设置文件没有这项时，按旧的总开关迁移（Clipboard / SuperPanel / FolderJump 的 Enabled），见 docs/design.md「能力模块」
    Dictionary<string,bool>? modules; public Dictionary<string,bool>? Modules { get=>modules; init=>modules=value; } }
// 文件对话框跳转（设计加，2026-11-01，046）：用户要能在设置里调。Ctrl+G / Ctrl+Shift+G 可改（null = 默认组合）；
// AutoJump = 对话框刚打开时自动跳到最近用过的资源管理器文件夹（只跳一次）；ShowRecent = 菜单里列出最近用过的文件夹；MenuWhenMany（047）= 开着多个资源管理器时 Ctrl+G 改为弹菜单让用户选
// 设计加（2026-11-23，107）：对话框下方的搜索框——SearchBar 总开关（默认开）；OpenOnEnter：「打开」对话框里选中文件按 Enter 直接打开（默认），false = 仅填入文件名；
// FilterByType：对话框限定了文件类型时只给这些类型的文件
public sealed record FolderJumpSettings(bool Enabled=true, Hotkey? JumpHotkey=null, Hotkey? MenuHotkey=null, bool AutoJump=false, bool ShowRecent=true, bool MenuWhenMany=false,
    bool SearchBar=true, bool OpenOnEnter=true, bool FilterByType=true)
{
    public static readonly Hotkey DefaultJump=new(KeyModifiers.Ctrl,(ushort)'G'), DefaultMenu=new(KeyModifiers.Ctrl|KeyModifiers.Shift,(ushort)'G');
    [System.Text.Json.Serialization.JsonIgnore] public Hotkey Jump=>JumpHotkey??DefaultJump;
    [System.Text.Json.Serialization.JsonIgnore] public Hotkey Menu=>MenuHotkey??DefaultMenu;
}
// 分词（设计加，2026-11-09，093）：Hotkey = 在任意程序里选中文字后呼出分词窗口（null = 不设，默认）；可以是组合键或双击修饰键，规则同剪贴板热键；
// CloseAfterCopy = 复制后关闭窗口；DragPunctuation = 拖选时带上中间的标点；Join = 选中的几段不挨着时怎么接（记住上次选的）
public enum WordsJoin { Smart, Space, Line }
// 备忘录（设计加，2026-11-25，任务 123）：Hotkey = 呼出热键（默认不设，同分词），按下打开窗口并新建一条
// 2026-12-10（任务 198）拆成两个热键：Hotkey 保留原名和原义，界面上叫「新建备忘录」（动作 Id "memo"，老配置零迁移、降级安全）；
// OpenHotkey = 「打开备忘录」（动作 Id "memo-open"，只打开窗口、不新建）。两个都默认不设，窗口在前台时再按收起
public sealed record MemoSettings(Hotkey? Hotkey=null, Hotkey? OpenHotkey=null);
// 截图（设计加，2026-11-27，任务 165）：Hotkey = 截图热键（null = 默认 Ctrl+F1；本机功能键及鼠标键另存 LocalHotkeys）；
// SaveFolder = 「保存」存到哪（null = 「图片\Pane 截图」）
// 设计加（2026-12-01，PANE-24，issue 103，任务 173）：PinHotkey = 「贴图」热键——把剪贴板里现在的内容贴到屏幕上（null = 不设，默认；同分词、备忘录）；
// 截图选区时按它 = 把选区贴图（同工具条「贴图」F3）
// 截图二期（设计加，2026-12-02，PANE-26 / 27，任务 174）：DelayHotkey = 延时截图热键（null = 不设）；DelaySeconds = 倒计时 3 / 5 / 10 秒；
// DetectQr = 框好后自动识别二维码；ColorFormat / ColorTemplate = 放大镜和复制颜色的格式（Custom 时用模板，最长 64 字）；
// Beautify = 美化（null = 全关）；Presets = 自己存的区域尺寸（物理像素，最多 8 个，null = 没有）。
// 贴图进阶（设计加，2026-12-02，PANE-28，任务 175）：PinsToggleHotkey = 隐藏 / 显示全部贴图，PinRestoreHotkey = 恢复关闭的贴图，
// PinPassThroughHotkey = 取消贴图穿透；都是 null = 不设。
// 长截图与录屏（设计加，2026-12-02，PANE-29，任务 176 / 177 / 181）：RecordHotkey = 录屏热键（null = 不设）；
// Record = 录屏设置（null = 全用默认）；LongShotTrim = 长截图结束时自动裁掉两侧空白和滚动条（默认关）。
// 这些都只存本机，不跟云同步（同一期）。
// 离线文字识别（设计加，2026-12-07，PANE-46，任务 190）：Ocr = 识别引擎偏好和离线模型的保存位置（null = 全用默认）。
// 整项本机专属（模型装在哪台电脑、哪个盘各不相同）：LocalSettingsFields 已排除 Screenshot.Ocr，不同步、不导出、导入时保留本机的。
// 原位译文（设计加，2026-12-09，PANE-47，任务 196）：TranslateInPlace = 截图工具条和图片贴图的「翻译」直接在贴图上原位显示译文（默认；用户定老用户升级后也是，旧文件缺这一项读出来即 true）；false = 照旧打开翻译窗口。
// 提取文字热键（设计加，2026-12-23，PANE-119，issue 133）：ExtractHotkey = 按下后框选、松开即识别文字（null = 不设）。
// 选区内中键贴图（设计加，2026-12-09，PANE-51，任务 195）：截图层上点击鼠标中键直接贴图，默认开；随设置同步。
public sealed record ScreenshotSettings(Hotkey? Hotkey=null, string? SaveFolder=null, Hotkey? PinHotkey=null,
    Hotkey? DelayHotkey=null, int DelaySeconds=3, bool DetectQr=true, ColorFormat ColorFormat=ColorFormat.Hex, string? ColorTemplate=null,
    ScreenshotBeautify? Beautify=null, ScreenshotPreset[]? Presets=null,
    Hotkey? PinsToggleHotkey=null, Hotkey? PinRestoreHotkey=null, Hotkey? PinPassThroughHotkey=null,
    Hotkey? RecordHotkey=null, RecordSettings? Record=null, bool LongShotTrim=false, OcrSettings? Ocr=null,
    bool TranslateInPlace=true, bool SelectionMiddlePin=true, Hotkey? ExtractHotkey=null)
{
    [System.Text.Json.Serialization.JsonIgnore] public RecordSettings Recording=>Record??new();
    [System.Text.Json.Serialization.JsonIgnore] public OcrSettings OcrOptions=>Ocr??new();
    public static readonly Hotkey DefaultHotkey=new(KeyModifiers.Ctrl,0x70);   // VK_F1
    [System.Text.Json.Serialization.JsonIgnore] public Hotkey EffectiveHotkey=>Hotkey??DefaultHotkey;
    public static readonly int[] DelayChoices=[3,5,10];
    public const int MaxPresets=8, MaxTemplateLength=64;
    /// <summary>倒计时秒数：不是 3 / 5 / 10 时按 3。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int EffectiveDelay=>Array.IndexOf(DelayChoices,DelaySeconds)>=0?DelaySeconds:3;
    [System.Text.Json.Serialization.JsonIgnore] public ScreenshotBeautify Look=>Beautify??new();
    [System.Text.Json.Serialization.JsonIgnore] public ScreenshotPreset[] SizePresets=>Presets??[];
}

/// <summary>
/// 颜色格式（PANE-27）：Hex = #RRGGBB；Rgb = rgb(r, g, b)；Hsl = hsl(h, s%, l%)（整数）；Oklab = oklab(L a b)（三位小数，L 0～1）；
/// Custom = 自定义模板，占位符 {r} {g} {b}（0～255）、{R} {G} {B}（两位大写十六进制）、{h} {s} {l}（HSL 整数）、{L} {a} {bb}（Oklab 三位小数）、{{ }} 转义。
/// </summary>
public enum ColorFormat { Hex, Rgb, Hsl, Oklab, Custom }

/// <summary>
/// 文字识别引擎（PANE-46，任务 190）。System = 系统自带（Windows.Media.Ocr，不用下载）；
/// Offline = 离线增强模型（PP-OCRv6，设置里按需下载；没下载、下载中、损坏、找不到时自动用系统自带，结果里写明实际用的引擎）。
/// 两种都在本机识别，不联网、不发图片。名字不叫 OcrEngine：服务里同时引用 Windows.Media.Ocr，会和系统的 OcrEngine 重名。
/// </summary>
public enum OcrEngineKind { System, Offline }

/// <summary>
/// 文字识别设置（PANE-46，任务 190，docs/design.md「离线文字识别」）。整项只存本机（LocalSettingsFields 排除 Screenshot.Ocr）。
/// </summary>
/// <param name="Engine">优先用哪个引擎。默认 Offline：模型就绪就用离线模型，没下载时和 System 一样。界面只在模型已安装（含损坏、找不到）时显示这个选择。</param>
/// <param name="ModelDirectory">
/// 离线模型目录（完整路径，就是放模型文件的那一层；不是用户选的父文件夹）。null = 默认位置：安装版 <c>%LocalAppData%\Pane\ocr-models</c>，
/// 便携版 <c>data\ocr-models</c>（PANE_DATA_DIR / 开发隔离目录优先，同 RuntimeMode）。只由离线模型服务在迁移 / 换位置成功后写（IOcrModelManager.MoveAsync），界面不直接改。
/// 识别引擎（EXE / DLL）不放这里，固定在安装目录下，见任务 190「阶段 B」。
/// </param>
public sealed record OcrSettings(OcrEngineKind Engine=OcrEngineKind.Offline, string? ModelDirectory=null);

/// <summary>录屏输出格式（PANE-29）：Mp4 = H.264（系统 Media Foundation）；Gif = 动图（系统 WIC）。不做 WebP（2026-12-02 用户定）。</summary>
public enum RecordFormat { Mp4, Gif }

/// <summary>GIF 画质（PANE-29）：Clear = 长边 1280、15 帧每秒；Standard = 长边 960、10 帧每秒；Small = 长边 640、8 帧每秒。区域更小时不放大。</summary>
public enum GifQuality { Clear, Standard, Small }

/// <summary>
/// 录屏设置（PANE-29，任务 177 / 181）。Format：录屏条上切换，记住上次的选择；Fps：MP4 帧率 15 / 30；Gif：GIF 画质；
/// Countdown：开始前倒计时 0 / 3 / 5 秒；Cursor：录进鼠标指针；ShowInput：键鼠回显（点击圈和组合键，不显示普通输入的文字）；
/// SystemAudio / Microphone：录声音（只对 MP4，任务 181 验收后才显示开关）；Folder：保存文件夹，null = 「视频\Pane 录屏」。
/// </summary>
public sealed record RecordSettings(RecordFormat Format=RecordFormat.Mp4, int Fps=30, GifQuality Gif=GifQuality.Standard, int Countdown=3,
    bool Cursor=true, bool ShowInput=false, bool SystemAudio=false, bool Microphone=false, string? Folder=null)
{
    public static readonly int[] FpsChoices=[15,30], CountdownChoices=[0,3,5];
    /// <summary>MP4 帧率：不是 15 / 30 时按 30。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int EffectiveFps=>Array.IndexOf(FpsChoices,Fps)>=0?Fps:30;
    /// <summary>倒计时秒数：不是 0 / 3 / 5 时按 3。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int EffectiveCountdown=>Array.IndexOf(CountdownChoices,Countdown)>=0?Countdown:3;
    /// <summary>GIF 的长边上限和帧率。</summary>
    public static (int Edge, int Fps) GifSpec(GifQuality quality)=>quality switch { GifQuality.Clear=>(1280,15), GifQuality.Small=>(640,8), _=>(960,10) };
}

/// <summary>一个区域尺寸预设（物理像素）。</summary>
public sealed record ScreenshotPreset(int Width, int Height);

/// <summary>
/// 截图美化（PANE-27）：复制、保存、贴图时套在截图外面。工具条「美化」里切换，记住上次的选择。尺寸都是 DIP（出图时乘截图所在屏的缩放）。
/// Rounded：圆角半径 <see cref="Radius"/>；Shadow：向下 <see cref="ShadowOffset"/>、模糊 <see cref="ShadowBlur"/>、黑色 <see cref="ShadowOpacity"/>；
/// Background：0 = 无，1～5 = <see cref="Backgrounds"/> 的 135° 线性渐变，四周各留 <see cref="Padding"/>；
/// Watermark：开着且 WatermarkText 不为空时，右下角（图片里，离边 12）写一行，或 Tiled = 铺满（-30°，间距见设计文档）。
/// </summary>
public sealed record ScreenshotBeautify(bool Rounded=false, bool Shadow=false, int Background=0, bool Watermark=false, string? WatermarkText=null, bool WatermarkTiled=false)
{
    public const double Radius=10, ShadowOffset=10, ShadowBlur=28, ShadowOpacity=0.32, Padding=48;
    /// <summary>背景渐变（左上 → 右下）：雾蓝、青碧、暮橙、石墨、云白。0xRRGGBB。</summary>
    public static readonly (uint From, uint To)[] Backgrounds=[(0x8EA6E8,0xC9B8F0),(0x7FD4C8,0xA8C8F0),(0xF7B58A,0xF28FA6),(0x3A3F4B,0x1F2329),(0xF4F5F8,0xDCE1EA)];
    public const int MaxWatermarkLength=40;
    [System.Text.Json.Serialization.JsonIgnore] public bool HasWatermark=>Watermark&&!string.IsNullOrWhiteSpace(WatermarkText);
    /// <summary>出图时有没有要做的（水印开着但没填文字不算）。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Any=>Rounded||Shadow||Background is >=1 and <=5||HasWatermark;
}
/// <summary>JSON 工具（issue 135）：窗口里上次选的缩进（"2"、"4"、"tab"，认不出按 "2"）和「还原 Unicode」。</summary>
public sealed record JsonToolSettings(string? Indent="2", bool RestoreUnicode=true);
public sealed record WordsSettings(Hotkey? Hotkey=null, bool CloseAfterCopy=true, bool DragPunctuation=false, WordsJoin Join=WordsJoin.Smart);
// 软件内更新（设计加，2026-10-30，023）：AutoUpdate 开着就自动检查并在后台下载，下载好后提示重启更新
// 设计加（2026-11-05，issue 25、062）：InstallOnStartup = 下次启动时自动安装已下载好的更新（默认关）；
// IgnoredVersion = 提示条上点了「忽略」的版本；SeenVersion = 看过「更新后」提示的版本，NewsShown = 这一版的提示已经出现过几次（最多 3 次）；
// AutoInstallFailedVersion = 启动时自动安装失败过的版本，同一版本不再自动装（服务写）
// 设计加（2026-11-13，Mirror酱）：Source = 更新源；CDK 不在这里（服务用 DPAPI 单独存，见 IUpdateService.MirrorCdk）
public sealed record UpdateSettings(bool AutoUpdate=true, bool InstallOnStartup=false, string? IgnoredVersion=null,
    string? SeenVersion=null, int NewsShown=0, string? AutoInstallFailedVersion=null, Pane.Contracts.UpdateSource Source=Pane.Contracts.UpdateSource.GitHub);
// 批量重命名（设计加，2026-10-31，040）：存下来的规则组合（预设）；LastRules = 上次执行时的规则，下次打开窗口接着用
public sealed record RenamePreset(string Name, Pane.Contracts.RenameRule[] Rules);
public sealed record RenameSettings
{
    RenamePreset[] presets=[];
    public RenamePreset[] Presets { get=>presets; init=>presets=value??[]; }
    Pane.Contracts.RenameRule[] lastRules=[];
    public Pane.Contracts.RenameRule[] LastRules { get=>lastRules; init=>lastRules=value??[]; }
}
public enum SuperPanelButton { Middle=2, X1=4, X2=8 }
public sealed record SuperPanelSettings(bool Enabled=true, SuperPanelButton TriggerButton=SuperPanelButton.X1, int HoldMilliseconds=400, bool PauseInFullscreen=true, bool ClipboardFallback=true)
{
    string[] disabledPrograms=[];
    /// <summary>
    /// 停用超级面板的程序（完整路径，同一文件夹里的程序都算）。184 起它是「按程序规则」里「停用」那几条的镜像：
    /// 设置页只通过 <see cref="WithRules"/> 改，两项一起写；手势服务照旧只读这一项（不用改引擎），降级到老版本也照常生效。
    /// </summary>
    public string[] DisabledPrograms { get=>disabledPrograms; init=>disabledPrograms=value??[]; }
    /// <summary>
    /// 选中文字时的动作（设计加，2026-10-30；184 放宽到 12 个），按显示顺序；最多 <see cref="MaxActions"/> 个，1～6 个一排，7～12 个折成两排。
    /// Id 写法见 <see cref="SuperActionIds"/>：AI 预设动作 "ai:&lt;动作 Id&gt;"（与「设置 → AI」共用预设池）、内置动作（"search"、"copy" 等）、自定义动作 "custom:&lt;Id&gt;"。认不出的 Id 跳过。
    /// null = 默认：全部 AI 预设动作，再加搜索、复制，取前 6 个（老用户没改过的照旧）。自动翻译时的那一排是固定的，不受这项影响。
    /// </summary>
    public string[]? Actions { get; init; }
    /// <summary>选中文字时最多几个动作（184：6 → 12）。</summary>
    public const int MaxActions=12;
    /// <summary>一排最多几个（选中文字时）；超过折成两排，两排个数尽量平均（7 = 4 + 3）。</summary>
    public const int ActionsPerRow=6;
    /// <summary>默认显示几个（没改过设置时）。</summary>
    public const int DefaultActionCount=6;
    public static string[] DefaultActions(IEnumerable<string> aiActionIds)=>[.. aiActionIds.Select(id=>SuperActionIds.AiPrefix+id).Append(SuperActionIds.Search).Append(SuperActionIds.Copy).Take(DefaultActionCount)];
    /// <summary>选中文字时实际用的 Id 列表：没设过用默认；老配置原样沿用、不打乱顺序。</summary>
    public string[] TextActionIds(IEnumerable<string> aiActionIds)=>Actions??DefaultActions(aiActionIds);

    /// <summary>
    /// 选中文件时的动作（184，设计加，2026-12-03），按显示顺序；最多 <see cref="MaxFileActions"/> 个，一排 4 个、超过换行。
    /// 可放内置的文件动作（<see cref="SuperActionIds.FileBuiltins"/>）和场景含「选中文件」的自定义动作。null = 默认 <see cref="DefaultFileActions"/>。
    /// </summary>
    public string[]? FileActions { get; init; }
    public const int MaxFileActions=8;
    public static readonly string[] DefaultFileActions=[SuperActionIds.Rename,SuperActionIds.CopyFiles,SuperActionIds.CopyPath,SuperActionIds.CopyName];
    public string[] FileActionIds=>FileActions??DefaultFileActions;

    /// <summary>
    /// 常用面板下方的小工具与快捷入口（184，设计加），按显示顺序；最多 <see cref="MaxHomeTools"/> 个，一排 4 个、超过换行。
    /// 可放内置小工具（<see cref="SuperActionIds.HomeBuiltins"/>）和场景含「常用面板」的自定义动作。null = 默认 <see cref="DefaultHomeTools"/>（148 写死的五项，198 起在「新建备忘录」前加「打开备忘录」）。
    /// </summary>
    public string[]? HomeTools { get; init; }
    public const int MaxHomeTools=8;
    public static readonly string[] DefaultHomeTools=[SuperActionIds.Clipboard,SuperActionIds.Screenshot,SuperActionIds.MemoOpen,SuperActionIds.Memo,SuperActionIds.Files,SuperActionIds.Launcher];
    public string[] HomeToolIds=>HomeTools??DefaultHomeTools;

    SuperCustomAction[] customActions=[];
    /// <summary>
    /// 自定义动作（184，设计加）：发快捷键、打开程序 / 文件 / 文件夹 / 网址。只是一个池子，放不放进各场景由
    /// <see cref="Actions"/> / <see cref="FileActions"/> / <see cref="HomeTools"/> / 程序规则里的 "custom:&lt;Id&gt;" 决定。最多 <see cref="MaxCustomActions"/> 个。
    /// AI 动作不在这里：统一放「设置 → AI」的预设动作（<c>Ai.Actions</c>），这里只引用。
    /// </summary>
    public SuperCustomAction[] CustomActions { get=>customActions; init=>customActions=value??[]; }
    public const int MaxCustomActions=30;
    public SuperCustomAction? Custom(string id)=>id.StartsWith(SuperActionIds.CustomPrefix,StringComparison.Ordinal)?customActions.FirstOrDefault(a=>a is not null&&a.Id==id[SuperActionIds.CustomPrefix.Length..]):null;

    /// <summary>
    /// 按前台程序的规则（184，设计加）：停用、或在最前面追加至多 <see cref="MaxRuleActions"/> 个专属动作。只存顺序和「追加」的内容，
    /// 「停用」以 <see cref="DisabledPrograms"/> 为准（见 <see cref="Rules"/>）。null = 还没改过（老配置）：全部由 <see cref="DisabledPrograms"/> 生成。
    /// 一期不做「完全替换通用列表」（2026-12-03 用户定）。
    /// </summary>
    public SuperProgramRule[]? ProgramRules { get; init; }
    public const int MaxRuleActions=4;
    /// <summary>
    /// 实际生效的程序规则（老配置无损过渡）：先按 <see cref="ProgramRules"/> 的顺序，「停用」只认还在 <see cref="DisabledPrograms"/> 里的，
    /// 「追加」只认不在 <see cref="DisabledPrograms"/> 里的；<see cref="DisabledPrograms"/> 里还没有规则的程序接在后面、当「停用」。
    /// 同一程序只取第一条。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<SuperProgramRule> Rules
    {
        get
        {
            var disabled=new HashSet<string>(disabledPrograms.Where(p=>!string.IsNullOrWhiteSpace(p)),StringComparer.OrdinalIgnoreCase);
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list=new List<SuperProgramRule>();
            foreach(var r in ProgramRules??[])
            {
                if(r is null||string.IsNullOrWhiteSpace(r.Program)||!seen.Add(r.Program))continue;
                if(disabled.Contains(r.Program))list.Add(r with{Mode=SuperProgramRule.Disable});
                else if(r.Mode==SuperProgramRule.Prepend)list.Add(r);
            }
            foreach(var p in disabledPrograms)if(!string.IsNullOrWhiteSpace(p)&&seen.Add(p))list.Add(new(p,SuperProgramRule.Disable));
            return list;
        }
    }
    /// <summary>改程序规则只走这里：写 <see cref="ProgramRules"/>，同时把「停用」的程序镜像到 <see cref="DisabledPrograms"/>。</summary>
    public SuperPanelSettings WithRules(IEnumerable<SuperProgramRule> rules)
    {
        var list=rules.Where(r=>r is not null&&!string.IsNullOrWhiteSpace(r.Program)).DistinctBy(r=>r.Program,StringComparer.OrdinalIgnoreCase)
            .Select(r=>r.Mode==SuperProgramRule.Prepend?r with{Actions=[.. r.Actions.Distinct().Take(MaxRuleActions)]}:r with{Mode=SuperProgramRule.Disable,Actions=[]}).ToArray();
        return this with{ProgramRules=list,DisabledPrograms=[.. list.Where(r=>r.Mode==SuperProgramRule.Disable).Select(r=>r.Program)]};
    }
    /// <summary>
    /// 前台程序（完整路径）命中的规则；没命中返回 null。匹配同 <see cref="DisabledPrograms"/>：路径相同，或在同一文件夹里（同手势的按程序设置）。
    /// 完整路径优先于同文件夹。工程阶段 B 如另有统一的匹配器，改这里的实现即可，界面只调用这个方法。
    /// </summary>
    public SuperProgramRule? RuleFor(string? program)
    {
        if(string.IsNullOrWhiteSpace(program))return null;
        var rules=Rules;
        static string? Folder(string p){try{return System.IO.Path.GetDirectoryName(p);}catch(ArgumentException){return null;}}
        var name=System.IO.Path.GetFileName(program);
        // 只写了程序名（如 Code.exe，没有文件夹）的规则按程序名比
        return rules.FirstOrDefault(r=>string.Equals(r.Program,program,StringComparison.OrdinalIgnoreCase)||r.Program.IndexOfAny(['\\','/'])<0&&string.Equals(r.Program,name,StringComparison.OrdinalIgnoreCase))
            ??(Folder(program) is {Length:>0} dir?rules.FirstOrDefault(r=>string.Equals(Folder(r.Program),dir,StringComparison.OrdinalIgnoreCase)):null);
    }
    /// <summary>
    /// 常用面板的应用（148，设计加，2026-11-26，issue 88）：应用 id（同 <c>LauncherSettings.PinnedApps</c> 里的 app:…），按显示顺序，最多 <see cref="MaxApps"/> 个。
    /// 和启动器首页固定是两套。null = 还没设过：设置读入时（Normalize）拷一份 <c>Launcher.PinnedApps</c> 里 app: 开头的前 <see cref="AppsPerPage"/> 个写回，之后各管各的。
    /// Issue #127（2026-12-10 设计改）：超级面板每页 4 × 2 = <see cref="AppsPerPage"/> 个，多了翻页，1～8 打开当前页的应用；
    /// 上限从 8 放宽到 <see cref="MaxApps"/>（4 页）：再多翻页找不如直接在启动器里搜，设置页列表也还看得过来；只是一串 id，存储上不成问题。
    /// 读入时超过上限的截到前 <see cref="MaxApps"/> 个（老配置最多 8 个，不受影响）。
    /// </summary>
    public string[]? Apps { get; init; }
    public const int MaxApps=32;
    /// <summary>超级面板常用应用每页几个（4 × 2）；也是第一次从启动器首页固定拷过来的个数。</summary>
    public const int AppsPerPage=8;
}
public sealed record GlassThemeParameters(double TintOpacity, double LuminosityOpacity, double Saturation, double Highlight, double Shadow, double ExtraBlur);
public sealed record GeneralSettings(bool StartWithWindows, bool ShowTrayIcon, ThemeMode Theme, string AccentColor, double PanelRadius, double MotionSpeed, GlassThemeParameters GlassLight, GlassThemeParameters GlassDark,
    // 设计加（2026-11-26，issue 80，任务 154）：前台是全屏程序时，连按两下修饰键不呼出（组合键照常）。默认开，同手势 / 超级面板的「全屏程序中暂停」；
    // 「全屏」= 窗口铺满整块显示器且不是最大化窗口（任务栏自动隐藏或副屏上的最大化窗口不算）
    bool DoubleTapPauseInFullscreen=true) { public string[]? TrayItems { get; init; } /* 界面字体（设计加，2026-10-30）：本机字体的字族名；null = 默认（MiSans VF，没装时微软雅黑）。重启后生效 */ public string? UiFont { get; init; } /* 界面语言（设计加，2026-11-02，任务 048）：null = 跟随系统（繁体系统用繁体，其余用简体）；"zh-Hans" / "zh-Hant"，以后加 "en"。重启后生效 */ public string? UiLanguage { get; init; } }
// DoubleTap（设计加，2026-11-04，054，issue 18）：true = 连按两下单个修饰键呼出，这时 Modifiers = None，
// VirtualKey 只能是左右区分的修饰键 VK_LSHIFT / VK_RSHIFT / VK_LCONTROL / VK_RCONTROL / VK_LMENU / VK_RMENU（0xA0～0xA5）。
// 启动器、剪贴板、分词和备忘录支持双敲。宿主使用键盘钩子识别。
public sealed record Hotkey(KeyModifiers Modifiers, ushort VirtualKey)
{
    public static Hotkey Unset { get; } = new(KeyModifiers.None, 0);
    [System.Text.Json.Serialization.JsonIgnore] public bool IsUnset => !DoubleTap && Modifiers == KeyModifiers.None && VirtualKey == 0;
    public bool DoubleTap { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool IsValidDoubleTap=>DoubleTap&&Modifiers==KeyModifiers.None&&VirtualKey is >= 0xA0 and <= 0xA5;
}
public sealed class LocalHotkeyOverrides : Dictionary<string, Hotkey>
{
    public LocalHotkeyOverrides() { }
    public LocalHotkeyOverrides(LocalHotkeyOverrides source) : base(source, StringComparer.Ordinal) { }
}
public enum KeepInputMode { Clear, OneMinute, Always }
public sealed record FavoriteEntry(string Path, bool IsFolder);
// 设计加（2026-11-25，计划 B，issue 67 / 62，任务 122）：应用快捷键。AppId 是启动器里应用条目的 LauncherItem.Id（app:…），
// Name 只在应用找不到时显示；只支持组合键（不支持双击修饰键）
public sealed record AppHotkey(string AppId, string Name, Hotkey Hotkey);
public sealed record AppAliasEntry(string AppId, string Name, string[] Aliases);
// 不在搜索中显示的条目（设计加，2026-11-13，issue 49，任务 098）：Name 是隐藏时的标题，索引里找不到时设置页用它显示
public sealed record HiddenItemEntry(string Id, string Name);
public sealed record SearchEngine(string Name, string Keyword, string UrlTemplate)
{
    /// <summary>显示用的名字：内置站点没改过名时按界面语言显示（存的是简体），改过的照原样。</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Label => (Keyword, Name) switch
    {
        ("bing", "必应") => Pane.Localization.Strings.Engine_Bing, // 不翻译：内置默认值
        ("bd", "百度") => Pane.Localization.Strings.Engine_Baidu, // 不翻译：内置默认值
        ("b", "哔哩哔哩") => Pane.Localization.Strings.Engine_Bilibili, // 不翻译：内置默认值
        _ => Name,
    };
}
// 空启动器显示什么（设计加，2026-10-31，用户反馈要极简）：最近和固定 / 只显示固定 / 什么都不显示（只剩搜索栏）
// RecentOnly 是 issue 47 加的，排在最后，已存的设置值不变
public enum LauncherHome { RecentAndPinned, PinnedOnly, Nothing, RecentOnly }
public enum LauncherWidth { Compact, Standard, Wide }
public sealed record LauncherSettings(Hotkey Hotkey, LauncherPosition? Position=null,
    bool HideOnBlur=true, KeepInputMode KeepInput=KeepInputMode.OneMinute,   // 2026-11-19 用户定（issue 58）：默认 1 分钟内保留
    int AutoAttachSeconds=3, int FileResultCount=8, LauncherHome Home=LauncherHome.RecentAndPinned,
    // 设计加（2026-10-31，037）：RememberCommands = 记住 > 运行过的最近 20 条命令用来补全（空格开头的不记）；
    // WebSuggestions = 用搜索关键字搜网页时（如「bd 天气」）向那个站点取搜索建议，平时打字不联网
    bool RememberCommands=true, bool WebSuggestions=true,
    // 设计加（2026-11-05，issue 24、062）：宽度三档（510 / 592 / 756，一行 6 / 7 / 9 个应用）、应用最多几行（1～4）、文件最多几个（3 / 5 / 8 / 10）
    LauncherWidth Width=LauncherWidth.Standard, int AppRows=2, int FileRows=3,
    // 设计加（2026-11-24，Pane 云）：搜索行右侧显示 Pane 标志还是账号头像（没登录时照旧显示标志）；创始会员头像外圈的金属环
    bool CapsuleAvatar=false, bool FounderRing=true)
{
    // 设计加（2026-11-09，issue 38）：呼出时先只出搜索栏，再向下展开首页内容；默认关。「未输入时显示」为「都不显示」时不起作用
    public bool ExpandOnOpen { get; init; }
    // 设计加（2026-11-09，issue 39）：用关键字搜网页时记下搜过的词（见 IWebSearchHistory），默认开；旧设置文件没有这一项时为 true
    public bool RememberWebSearches { get; init; } = true;
    // 设计加（2026-11-25，issue 69 / 86，任务 121）：记住「输入什么、选了哪个」，同样的输入下次把选过的放进「最佳结果」（见 ISearchMemory），默认开；
    // 关掉后不记、也不用已有记录（「清空」才删）
    public bool LearnSelections { get; init; } = true;
    // 设计加（2026-11-28）：代替开始菜单，单按 Win 或点任务栏的开始按钮时按启动器热键处理（开着时收起），不再弹系统开始菜单；
    // Win 组合键照常。默认关；开着时挂键盘和鼠标钩子（见 Pane.Native/StartKey.h、StartButton.cpp）
    public bool StartKey { get; init; }
    // 只用开始键：StartKey 开着时不再注册启动器热键（如 Alt+Space），只能用 Win / 开始按钮打开。StartKey 关着时不起作用
    public bool StartOnly { get; init; }
    public StartTarget StartTarget { get; init; }
    // 设计加（2026-12-02，PANE-30，issue 96，任务 178）：未输入时在应用图块下方列出「最近文件」（Windows 的最近使用记录，个数 = FileRows）。
    // 默认关（用户定：屏幕共享时首页会露出文件名）；文件窗口未输入时的最近文件、「最近文件」命令不受它影响
    public bool HomeRecentFiles { get; init; }
    // 设计加（2026-12-02，PANE-32，issue 106，任务 180）：打开应用（Enter、点击、图块、Ctrl+数字、首选项、超级面板常用应用）时，
    // 应用在任务栏中已有窗口（含最小化）就还原并切换到该窗口，不再启动新的；Ctrl+K「打开新窗口」照常新开。默认开（用户定）；
    // 旧设置文件没有这一项时也是 true（153「缺字段不丢默认值」）。以管理员身份运行（Ctrl+Shift+Enter、菜单）总是新开
    public bool SwitchToOpenWindow { get; init; } = true;
    FavoriteEntry[] favorites=[];
    public FavoriteEntry[] Favorites { get=>favorites; init=>favorites=value??[]; }
    AppHotkey[] appHotkeys=[];
    public AppHotkey[] AppHotkeys { get=>appHotkeys; init=>appHotkeys=value??[]; }
    // 设计加（2026-11-26，issue 92，任务 146）：「总是以管理员身份运行」的应用 id（启动器 Ctrl+K 里开关）。
    // 这些应用按 Enter、点击、最佳结果、应用快捷键打开时都走以管理员身份运行（系统照常弹 UAC，点「否」静默）
    string[] adminApps=[];
    public string[] AdminApps { get=>adminApps; init=>adminApps=value??[]; }
    AppAliasEntry[] appAliases=[];
    public AppAliasEntry[] AppAliases { get=>appAliases; init=>appAliases=value??[]; }
    SearchEngine[] searchEngines=DefaultSearchEngines();
    // 设计改（2026-11-01，issue 8）：默认加上 Google。存过的列表如果和旧默认完全一样（没改过），读进来时换成新默认；改过的不动
    public SearchEngine[] SearchEngines { get=>searchEngines; init=>searchEngines=value==null||IsOldDefault(value)?DefaultSearchEngines():value; }
    static bool IsOldDefault(SearchEngine[] v)=>v.Length==4&&v[0]==new SearchEngine("必应","bing","https://www.bing.com/search?q={query}") // 不翻译：用户数据
        &&v[1]==new SearchEngine("百度","bd","https://www.baidu.com/s?wd={query}")&&v[2]==new SearchEngine("GitHub","gh","https://github.com/search?q={query}") // 不翻译：用户数据
        &&v[3]==new SearchEngine("哔哩哔哩","b","https://search.bilibili.com/all?keyword={query}"); // 不翻译：用户数据
    static SearchEngine[] DefaultSearchEngines()=>[
        new("必应", "bing", "https://www.bing.com/search?q={query}"), // 不翻译：用户数据
        new("Google", "g", "https://www.google.com/search?q={query}"),
        new("百度", "bd", "https://www.baidu.com/s?wd={query}"), // 不翻译：用户数据
        new("GitHub", "gh", "https://github.com/search?q={query}"),
        new("哔哩哔哩", "b", "https://search.bilibili.com/all?keyword={query}")]; // 不翻译：用户数据
    string defaultEngine="bing";
    public string DefaultEngine { get=>defaultEngine; init=>defaultEngine=value??"bing"; }
    // 编辑搜索站点（issue 147）：换掉这一个、位置不动；关键字改了时，默认站点和动作行里引用它的地方跟着改
    internal LauncherSettings ReplaceEngine(string keyword, SearchEngine next) => this with
    {
        SearchEngines = [.. SearchEngines.Select(e => e.Keyword == keyword ? next : e)],
        DefaultEngine = string.Equals(DefaultEngine, keyword, StringComparison.OrdinalIgnoreCase) ? next.Keyword : DefaultEngine,
        ActionRow = [.. ActionRow.Select(id => string.Equals(id, "web:" + keyword, StringComparison.OrdinalIgnoreCase) ? "web:" + next.Keyword : id)],
    };
    string[] pinnedApps=[];
    public string[] PinnedApps { get=>pinnedApps; init=>pinnedApps=value??[]; }
    // 设计加（2026-11-13，issue 50）：打字时左右键移动输入框里的光标，按 ↑ ↓ 进入结果后才切换格子；默认关（左右键直接切换格子，原来的习惯）
    public bool ArrowKeysMoveCaret { get; init; }
    // 设计加（2026-11-13，issue 49，任务 098）：搜索系统设置和组件（LauncherGroups.Settings），默认开；关掉后搜索不给这一组
    public bool SearchSystemSettings { get; init; } = true;
    // 设计加（2026-11-13，issue 49，任务 098）：不在搜索中显示的条目，先隐藏的在前；应用 Id 变化时跟着迁移（同别名）
    HiddenItemEntry[] hiddenItems=[];
    public HiddenItemEntry[] HiddenItems { get=>hiddenItems; init=>hiddenItems=value??[]; }
    // 启动器的动作行（设计加，2026-10-29）：顺序就是显示顺序，不在里面的不显示。
    // Id：ai:translate、ai:ask、files、ai:<预设动作 Id>、web:<搜索站点的关键字>；认不出的 Id 界面跳过
    string[] actionRow=DefaultActionRow();
    public string[] ActionRow { get=>actionRow; init=>actionRow=value??DefaultActionRow(); }
    internal static string[] DefaultActionRow()=>["ai:translate","ai:ask","files","ai:summary","web:bing","web:bd"];
    // 关键字直达（设计加，2026-11-03，052，issue 11 / 12）：启动器里「关键字 空格 内容」直接翻译、问 AI、进文件窗口。
    // 关键字不含空格、不分大小写；空数组 = 不用；和搜索站点的关键字重复时站点优先
    string[] translateKeywords=DefaultTranslateKeywords();
    public string[] TranslateKeywords { get=>translateKeywords; init=>translateKeywords=value??DefaultTranslateKeywords(); }
    internal static string[] DefaultTranslateKeywords()=>["fy","翻译"]; // 不翻译：默认关键字，用户数据
    string[] askKeywords=["ai"];
    public string[] AskKeywords { get=>askKeywords; init=>askKeywords=value??["ai"]; }
    string[] filesKeywords=["f"];
    public string[] FilesKeywords { get=>filesKeywords; init=>filesKeywords=value??["f"]; }
    // 设计加（2026-11-25，任务 123）：「bw 内容」Enter 直接存成一条新备忘录（界面解析，同上面三组关键字）
    string[] memoKeywords=["bw"];
    public string[] MemoKeywords { get=>memoKeywords; init=>memoKeywords=value??["bw"]; }
    // 设计加（2026-12-23，issue 135）：「json 内容」Enter 在 JSON 工具里打开（JSON 工具启用时才认）
    string[] jsonKeywords=["json"];
    public string[] JsonKeywords { get=>jsonKeywords; init=>jsonKeywords=value??["json"]; }
    // 便携软件（设计加，2026-11-04，057，issue 19，见 docs/design.md「便携软件」）：文件夹（扫描本身和下一层）、单独添加的程序、
    // 用 Pane 打开过而记住的程序（最多 100 个）。三种都进「应用」组。路径不分大小写去重，顺序就是设置页列表的顺序
    PortableEntry[] portable=[];
    public PortableEntry[] Portable { get=>portable; init=>portable=value??[]; }
    // 在 Pane 的文件结果里打开不在应用列表里的 .exe 时记住它；关掉后不再记新的，已记住的保留
    public bool RememberOpenedPrograms { get; init; } = true;
    // 搜索结果的板块（设计加，2026-12-01，PANE-23，issue 101，任务 173，docs/design.md「启动器结果板块」）：键见 LauncherSectionKeys，没写的 = 显示。
    // 只写和默认不同的；空字典 = 全部显示（旧设置文件没有这项时也是这样）。「系统设置」的隐藏仍记在 SearchSystemSettings，这里不写 settings = Hidden
    Dictionary<string,LauncherSectionMode> sections=[];
    public Dictionary<string,LauncherSectionMode> Sections { get=>sections; init=>sections=value??[]; }
    public LauncherSectionMode SectionMode(string key)=>key==LauncherSectionKeys.Settings&&!SearchSystemSettings?LauncherSectionMode.Hidden:sections.GetValueOrDefault(key,LauncherSectionMode.Shown);
}
// 启动器结果板块的显示方式（PANE-23）：显示 / 折叠（只出组名和「展开 N 个」那一行，点组名或按 Enter 展开，只在这次打开期间有效）/ 隐藏（不出现，服务也不去查）
public enum LauncherSectionMode { Shown, Collapsed, Hidden }
// 可以自定义的板块（PANE-23）：值同 Pane.Contracts.LauncherGroups（动作行是界面自己的组）。直达、定时、终端、关键字搜网页是输入本身决定的，不在这里
public static class LauncherSectionKeys
{
    public const string Calculation="calculation", Applications="applications", Settings="settings", Actions="actions", Files="files", Notes="notes";
    public static readonly string[] All=[Calculation,Applications,Settings,Actions,Files,Notes];
}
public enum PortableKind { Folder, Program, Learned }
/// <param name="AddedAt">加入时间；记住的程序满 100 个时，按启动器使用记录去掉最久没用的，没用过的按这个时间。</param>
public sealed record PortableEntry(string Path, PortableKind Kind, DateTimeOffset AddedAt);
public sealed record LauncherPosition(string MonitorId, double X, double Y);
// 本机专属位置；083 导出时跳过，不能随配置迁移到其他电脑。
// 任务 198（设计加，2026-12-10）：备忘录单独选位置。MemoDirectory = 备忘录文件夹（null = 默认 <数据目录>\备忘录，备忘录直接放在这个文件夹里）；
// MemoSeparate = false 表示老配置（备忘录还跟着大文件位置走），工程在启动时迁移一次：大文件位置是自定义的就写 <大文件位置>\备忘录，然后置 true
public sealed record StorageSettings(string? LargeFilesDirectory=null, string? MemoDirectory=null, bool MemoSeparate=false);
// Agent 接口（设计加，2026-12-17，任务 200）：EntropyDetection = 敏感识别里的「高熵长串识别」（默认开）。
// 整项本机专属：LocalSettingsFields 排除，不同步、不导出；旧设置文件没有这项时用默认值
public sealed record AgentSettings(bool EntropyDetection = true);
public enum ClipDedupeScope { Consecutive, History }
public enum ClipKeyHints { Button, Always, Off }
public sealed record ClipboardSettings(Hotkey Hotkey,
    bool RecordText=true,bool RecordImages=true,bool RecordFiles=true,int Limit=500,
    bool Dedupe=true,bool MoveToTopAfterPaste=true,bool HonorExcludeMarker=true,
    // 设计加（2026-10-31，033）：整个剪贴板功能的开关。关掉 = 不监听、不记录、不注册呼出热键、面板打不开、Win+V 替换先恢复；已有记录保留
    bool Enabled=true,long ImageLimitMegabytes=0,bool KeepHotkeyWithWinV=true,
    // 设计加（2026-11-23）：按键提示（默认收起为按钮）；面板高度（DIP，0 = 默认 640；拖动上下边缘时写入，换屏放不下时界面自己压低）；本机专属，083 导出时跳过
    ClipKeyHints KeyHints=ClipKeyHints.Button,double PanelHeight=0,
    // 设计加（2026-12-01，PANE-24「剪贴板二期」，任务 173）：宽度三档（320 / 372 / 456，标准 = 原来的 372）；
    // 高度：Fixed = 一直是 PanelHeight（原来的做法），Fit = 随内容，条目少时变矮，最高到 PanelHeight（拖边缘改的就是这个上限）
    ClipWidth Width=ClipWidth.Standard,ClipHeightMode HeightMode=ClipHeightMode.Fit,
    // 设计加（2026-12-07，187「剪贴板文件与局域网直传」）：从其他电脑接收的文件放在本机缓存目录，上限默认 2 GB（2048 MB），
    // 超出时按最久未用清理；未固定、没有标签的条目收到的文件超过 FileCacheDays 天自动清理（默认 14）。固定、有标签的不自动清。
    // 本机专属（各台电脑磁盘不同）：LocalSettingsFields 已排除，不同步、不导出；旧设置文件缺这两项时按这里的默认值读
    long FileCacheMegabytes=2048,int FileCacheDays=14,ClipDedupeScope DedupeScope=ClipDedupeScope.Consecutive,
    // 设计加（2026-12-10，issue 124）：自定义面板宽度（DIP）。0 = 沿用 Width 三档；拖动左右边缘松手时写入，双击边缘或在设置里点档位 / 恢复默认时归零。
    // 同 PanelHeight 本机专属（各台电脑屏幕不同）：LocalSettingsFields 已排除，不同步、不导出；旧设置文件缺这一项时读出 0
    double PanelWidth=0)
{
    /// <summary>面板最窄 = 紧凑档 320；拖动最宽到所在屏幕工作区的 90%（issue 124）。</summary>
    public const double MinPanelWidth=320,MaxPanelWidthFraction=0.9;
    /// <summary>三档预设宽度：紧凑 320 / 标准 372 / 加宽 456（PANE-24）。</summary>
    public static double PresetWidth(ClipWidth w)=>w switch {ClipWidth.Compact=>320,ClipWidth.Wide=>456,_=>372};
    /// <summary>
    /// 实际面板宽度：PanelWidth &gt; 0 用自定义宽度，否则用三档。夹在 [320, maxDip]（maxDip 是所在屏幕工作区宽度的 90%，不知道时不封顶）；
    /// 屏幕窄到放不下 320 时以屏幕为准。
    /// </summary>
    public double EffectiveWidth(double maxDip=double.PositiveInfinity)
    {
        double w=PanelWidth>0&&double.IsFinite(PanelWidth)?Math.Round(PanelWidth):PresetWidth(Width);
        if(!(maxDip>0))maxDip=double.PositiveInfinity;
        return Math.Clamp(w,Math.Min(MinPanelWidth,maxDip),Math.Max(Math.Min(MinPanelWidth,maxDip),maxDip));
    }
    /// <summary>存盘前整理：非数、负数、无穷记作 0（沿用三档）；过小的夹到 320，过大的夹到 8192（任何屏幕都放不下，读出时再按屏幕夹）。</summary>
    public static double NormalizePanelWidth(double w)=>double.IsFinite(w)&&w>0?Math.Round(Math.Clamp(w,MinPanelWidth,8192)):0;

    string[] excludedPrograms=[];
    public string[] ExcludedPrograms {get=>excludedPrograms;init=>excludedPrograms=value??[];}
    // 面板快捷键（设计加，2026-12-01，PANE-24，任务 173）：键是 ClipKeyActions 的 Id，值是改过的组合键；没写的用 ClipKeyActions.Default。
    // 值为 null = 这一项不用快捷键（只能从操作列表、按钮执行）
    Dictionary<string,Hotkey?> keys=[];
    public Dictionary<string,Hotkey?> Keys {get=>keys;init=>keys=value??[];}
    public Hotkey? KeyFor(string action)=>keys.TryGetValue(action,out var k)?k:ClipKeyActions.Default(action);
}
public enum ClipWidth { Compact, Standard, Wide }
public enum ClipHeightMode { Fit, Fixed }
// 剪贴板面板里能改快捷键的操作（PANE-24）。↑ ↓、Enter、Esc、Alt+1～9、打字搜索固定不改。默认值就是原来写死的键
public static class ClipKeyActions
{
    public const string PlainPaste="plain", Pin="pin", PinPanel="pin-panel", More="more", Edit="edit", Tags="tags", Words="words", Send="send",
        Delete="delete", NextFilter="next-filter", PrevFilter="prev-filter", PinToScreen="pin-to-screen",
        Copy="copy";   // 只复制、不粘贴（设计加，2026-12-10，PANE-55）：默认 Ctrl+C；搜索框里有选中文字时 Ctrl+C 仍复制那段文字
    public static readonly string[] All=[PlainPaste,Copy,More,Pin,PinPanel,Tags,Edit,Words,Send,Delete,NextFilter,PrevFilter,PinToScreen];
    const ushort Enter=0x0D, Tab=0x09, DeleteKey=0x2E;
    public static Hotkey? Default(string action)=>action switch
    {
        PlainPaste=>new(KeyModifiers.Shift,Enter),
        Copy=>new(KeyModifiers.Ctrl,(ushort)'C'),
        Pin=>new(KeyModifiers.Ctrl,(ushort)'P'),
        PinPanel=>new(KeyModifiers.Ctrl|KeyModifiers.Shift,(ushort)'P'),
        More=>new(KeyModifiers.Ctrl,(ushort)'K'),
        Edit=>new(KeyModifiers.Ctrl,(ushort)'E'),
        Tags=>new(KeyModifiers.Ctrl,(ushort)'T'),
        Words=>new(KeyModifiers.Ctrl,(ushort)'B'),
        Send=>new(KeyModifiers.None,Tab),
        Delete=>new(KeyModifiers.Shift,DeleteKey),
        NextFilter=>new(KeyModifiers.Ctrl,Tab),
        PrevFilter=>new(KeyModifiers.Ctrl|KeyModifiers.Shift,Tab),
        _=>null,   // PinToScreen：贴到屏幕，默认不设
    };
}
public sealed record GlassCommand(ThemeMode Theme, GlassThemeParameters Parameters);

public enum IconMode { Auto, ForceMask, Raw }
public sealed record IconSettings
{
    public bool MaskByDefault { get; init; }=true;
    // 文件和文件夹用系统图标（设计加，2026-10-31，036）：false = Pane 的彩色类型图标（默认），true = 跟资源管理器一样
    public bool SystemFileIcons { get; init; }
    Dictionary<string,IconMode> overrides=[];
    public Dictionary<string,IconMode> Overrides { get=>overrides; init=>overrides=value??[]; }
    Dictionary<string,string> customIcons=[];
    public Dictionary<string,string> CustomIcons { get=>customIcons; init=>customIcons=value??[]; }
}
