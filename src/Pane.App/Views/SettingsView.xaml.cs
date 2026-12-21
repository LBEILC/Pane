using Pane.Localization;
// 设置窗口逻辑（设计负责人）。结构照原型 settings.js：SECTIONS → group() / row() 拼成分组列表。
// 已有设置模型的项（主题、主题色、圆角、动效、玻璃参数、托盘、热键、启动器位置）直接读写 SettingsStore，改了立即生效；
// 演示模式没有真实服务，状态用 DesignData 里的假数据。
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

public sealed partial class SettingsView : UserControl, IPanelView
{
    // Mod：这个分区属于哪块能力（055），能力停用时分区从导航里收起；null = 不属于任何能力，总在
    // Group：导航分组（2026-11-23）。top / end 不写组名只留间距，input / mouse 有组名；一组里的分区都停用时组名也不出
    sealed record Section(string Id, string Name, string Glyph, string Desc, Action Render, string? Mod = null, string Group = "top");

    readonly App app = (App)Application.Current;
    readonly List<Section> sections;
    readonly List<Grid> navItems = [];
    readonly SlidingHighlight navHighlight, navHover;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer rerender, navBuild;
    bool navReset;
    Section current;
    string lookKey = "";
    bool glassOpen, navPlaced;
    GeneralSettings? live;   // 拖动玻璃滑杆时还没存盘的值

    public SettingsView()
    {
        InitializeComponent();
        Scroller.ViewChanged += (_, _) => OnBodyScrolled();
        sections =
        [
            // 2026-11-23 用户定：按关联分四组（docs/design.md「设置页」导航分组）；通用拆出外观，原「图标」并进外观；加快捷键总览
            new("general", Strings.Settings_General, "gear", Strings.Settings_General_Description, RenderGeneral),
            new("appearance", Strings.Settings_Appearance, "palette", Strings.Settings_Appearance_Description, RenderAppearance),
            new("hotkeys", Strings.Settings_Hotkeys, "keyboard", Strings.Settings_Hotkeys_Description, RenderHotkeys),
            new("modules", Strings.Settings_Modules, "blocks", Strings.Settings_Modules_Description, RenderModules),
            new("launcher", Strings.Settings_Launcher, "search", Strings.Settings_Launcher_Description, RenderLauncher, ModuleIds.Launcher, "input"),
            new("applibrary", Strings.Module_AppLibrary_Name, "app", Strings.Settings_AppLibrary_Description, RenderAppLibrary, ModuleIds.AppLibrary, "input"),   // 任务 196
            new("clipboard", Strings.Settings_Clipboard, "clipboard", Strings.Settings_Clipboard_Description, RenderClipboard, ModuleIds.Clipboard, "input"),
            new("words", Strings.Module_Words_Name, "words", Strings.Settings_Words_Description, RenderWords, ModuleIds.Words, "input"),
            new("memo", Strings.Memo_Title, "note", Strings.Settings_Memo_Description, RenderMemo, ModuleIds.Memo, "input"),
            new("screenshot", Strings.Screenshot_Title, "scissors", Strings.Settings_Screenshot_Description, RenderScreenshot, ModuleIds.Screenshot, "input"),   // 截图（2026-11-27，165）
            // 翻译（2026-12-09 从 AI 拆出，任务 196）：跟着「翻译」能力，停用 AI 也在
            new("translate", Strings.Common_Translate, "translate", Strings.Settings_Translate_Description, RenderTranslate, ModuleIds.Translation, "input"),
            new("ai", "AI", "ai", Strings.Settings_Ai_Description, RenderAi, ModuleIds.Ai, "input"),
            // Agent 接口（PANE-99，任务 200 第九节）：能力启用时才出现
            new("agent", Strings.Module_Agent_Name, "terminal", Strings.Settings_Agent_Description, RenderAgent, ModuleIds.Agent, "input"),
            new("gesture", Strings.Settings_Gestures, "gesture", Strings.Settings_Gestures_Description, RenderGesture, ModuleIds.Gestures, "mouse"),
            new("superpanel", Strings.Settings_SuperPanel, "pointer", Strings.Settings_SuperPanel_Description, RenderSuper, ModuleIds.SuperPanel, "mouse"),
            new("dialog", Strings.Settings_FolderJump, "folder", Strings.Settings_FolderJump_Description, RenderFolderJump, ModuleIds.FolderJump, "mouse"),
            // 账号（2026-11-24）：「Pane 云」能力启用时才出现，排在数据前（docs/cloud.md「个人资料、头像、铭牌」）
            new("account", Strings.Settings_Account, "user", Strings.Settings_Account_Description, RenderAccount, ModuleIds.Cloud, "end"),
            new("data", Strings.Settings_Data, "database", Strings.Settings_Data_Description, RenderData, null, "end"),
            new("about", Strings.Settings_About, "info", Strings.Settings_About_Description, RenderAbout, null, "end"),
        ];
        current = sections[0];
        // 设计预览（只在演示模式）：PANE_DESIGN_TOOLTIP=1 打开后直接显示关闭按钮的提示气泡，截图核对 Controls.xaml 的 ToolTip 样式
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_TOOLTIP") == "1")
            Loaded += async (_, _) =>
            {
                await Task.Delay(150);   // 截图脚本 show 之后很快就取图，早点打开，取图时淡入已经播完
                var tip = new ToolTip { Content = Strings.Common_CloseEscapeHint };
                ToolTipService.SetToolTip(CloseButton, tip);
                tip.IsOpen = true;
            };
        // 设计测量（只在演示模式，2026-11-27 issue 93「来回点很卡」）：PANE_DESIGN_NAVTIMING=输出文件，
        // 打开后把每个分区切三轮，记下建页 + 排版的毫秒数
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_NAVTIMING") is { Length: > 0 } timingFile)
            Loaded += (_, _) =>
            {
                var lines = new List<string>();
                var start = current;
                for (int round = 0; round < 3; round++)
                    foreach (var sec in sections.Where(Visible).ToList())
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        Show(sec);
                        UpdateLayout();
                        lines.Add($"{round}\t{sec.Id}\t{watch.Elapsed.TotalMilliseconds:F1}\t{Body.Children.Count}");
                    }
                Show(start);
                File.WriteAllLines(timingFile, lines);
            };
        // 设计预览（只在演示模式）：PANE_DESIGN_NAVHOVER=第几项（从 0 数），把悬停态停在导航这一项上（后台截图拍不到真实悬停）
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_NAVHOVER"), out var hoverAt))
            Loaded += async (_, _) => { await Task.Delay(400); if (hoverAt < navItems.Count) { navHover.MoveTo(navItems[hoverAt]); NavColors(navItems[hoverAt], true); } };
        // 设计预览：PANE_DESIGN_SETTINGS=分区 Id（可加 @像素 先滚下去，如 gesture@700），或 glass（通用页展开「玻璃参数（高级）」并滚到底）
        var design = Environment.GetEnvironmentVariable("PANE_DESIGN_SETTINGS");
        if (design?.Split('@') is [var id, var px] && double.TryParse(px, out var y))
        {
            design = id;
            // 页面长时刚加载那一下内容高度还不够，滚不到位；稍后再滚一次
            Loaded += async (_, _) => { Scroller.ChangeView(null, y, null, true); await Task.Delay(800); Scroller.ChangeView(null, y, null, true); };
        }
        // 设计预览（只在演示模式）：PANE_DESIGN_ICONS=list 预置几条按应用设置；search:关键字 同时打开「添加应用」搜索框
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_ICONS") is { Length: > 0 } iconPreview)
        {
            SaveIcons(x => x with { Overrides = new() { ["app:photoshop"] = IconMode.ForceMask, ["app:obs"] = IconMode.Auto, ["app:steam"] = IconMode.Raw }, CustomIcons = new() { ["app:obs"] = "obs.png" } });
            if (iconPreview.StartsWith("search:", StringComparison.Ordinal)) iconQuery = iconPreview[7..];
        }
        // 设计预览（只在演示模式）：PANE_DESIGN_PORTABLE=1 预置几条便携软件（扫到的、找不到的、单个程序）和 5 个记住的程序；=open 同时展开记住的程序
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_PORTABLE") is "1" or "open")
        {
            learnedOpen = Environment.GetEnvironmentVariable("PANE_DESIGN_PORTABLE") == "open";
            var now = DateTimeOffset.Now;
            PortableEntry[] seed =
            [
                new(@"D:\绿色软件", PortableKind.Folder, now), new(@"D:\便携工具", PortableKind.Folder, now), new(@"C:\Windows\System32\notepad.exe", PortableKind.Program, now), // 不翻译：演示数据
                .. Enumerable.Range(1, 5).Select(i => new PortableEntry($@"D:\下载\工具{i}.exe", PortableKind.Learned, now)), // 不翻译：演示数据
            ];
            SaveLauncher(x => x with { Portable = seed });
        }
        // 设计预览（只在演示模式）：PANE_DESIGN_SUPER_APPS=all 把演示应用目录整个设成超级面板常用应用，=数字 只设前几个（Issue #127，看多于 8 个时的长列表和「第 N 页」说明）
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_SUPER_APPS") is { } seedApps && (seedApps == "all" || int.TryParse(seedApps, out var seedCount) && seedCount > 1))
            SaveSuper(x => x with { Apps = [.. app.AppIcons.Apps().Select(a => a.Id).Distinct().Take(seedApps == "all" ? SuperPanelSettings.MaxApps : int.Parse(seedApps, System.Globalization.CultureInfo.InvariantCulture))] });
        // 设计预览（只在演示模式）：PANE_DESIGN_AI_ENDPOINTS=1 预置两个自定义服务商（065），当前选中 Anthropic 格式的那个
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_AI_ENDPOINTS") == "1")
            SaveAi(x => x with
            {
                Provider = AiProvider.Api, ApiEndpoint = "custom-0000c1a0",
                Endpoints = [new("custom-00000e1a", "公司中转", "https://llm.example.com/v1", AiApiFormat.OpenAi, "gpt-6-luna", null), // 不翻译：演示数据
                    new("custom-0000c1a0", "Claude", "https://api.anthropic.com/v1", AiApiFormat.Anthropic, "claude-sonnet-5-5", null)], // 不翻译：演示数据
            });
        // 设计预览（只在演示模式）：PANE_DESIGN_GESTURE_EDIT=new 或手势序号，直接打开手势编辑器
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_GESTURE_EDIT") is { Length: > 0 } edit)
            draft = NewDraft(int.TryParse(edit, out var gi) ? gi : -1);
        // 设计预览（只在演示模式）：PANE_DESIGN_REVEAL=glass / fonts / app，打开约 1.2 秒后自动展开、再过 1.2 秒自动收起（录展开动效用）；
        // 超级面板的编辑器：super-tools / super-text / super-ai / super-custom（加 :save 第二下改成保存）。PANE_DESIGN_REVEAL_TIMES=开合次数（默认 1）
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_REVEAL") is { Length: > 0 } reveal)
        {
            int times = int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_REVEAL_TIMES"), out var k) && k > 0 ? k : 1;
            async void Play(object s, RoutedEventArgs e)
            {
                Loaded -= Play;
                for (int n = 0; n < 2 * times; n++) { await Task.Delay(1200); if (designToggles.TryGetValue(reveal, out var t)) t(); }
            }
            Loaded += Play;
        }
        DesignSwapPreview();   // 设计预览（只在演示模式）：PANE_DESIGN_SWAP 内容切换录帧（SettingsView.SwapPreview.cs）
        DesignModulesPreview();   // 设计预览（只在演示模式）：PANE_DESIGN_MODULES_PLAY 能力开关回放录帧（SettingsView.ModulesPreview.cs）
        // 设计预览（只在演示模式）：PANE_DESIGN_WINV_CONFIRM=1 直接展开「用 Pane 替换 Win+V」的确认
        winvConfirm = Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_WINV_CONFIRM") == "1";
        // 设计预览（只在演示模式）：ai-chatgpt = AI 分区切到「ChatGPT 账号」
        if (design == "ai-chatgpt" && Environment.GetEnvironmentVariable("PANE_DEMO") == "1") { SaveAi(x => x with { Provider = AiProvider.ChatGpt }); design = "ai"; }
        // 设计预览（只在演示模式）：translate-online（旧名 ai-translate）=「翻译」分区切到在线翻译（配合 PANE_DESIGN_TRANSLATE；PANE_DESIGN_TRANSLATE_VENDOR=Youdao|DeepL|Libre 换服务商）；
        // translate = 「翻译」分区照设置显示（PANE_DESIGN_MODULES=ai 先停用 AI，看「启用 AI」那一行）
        if (design is "translate-online" or "ai-translate" && Environment.GetEnvironmentVariable("PANE_DEMO") == "1")
        {
            var vendor = Enum.TryParse<TranslationVendor>(Environment.GetEnvironmentVariable("PANE_DESIGN_TRANSLATE_VENDOR"), out var v) ? v : TranslationVendor.Azure;
            SaveAi(x => x with { Translation = x.TranslationOptions with { Source = TranslationSource.Online, Vendor = vendor } });
            design = "translate";
        }
        if (design == "glass") { glassOpen = true; Loaded += (_, _) => DispatcherQueue.TryEnqueue(() => Scroller.ChangeView(null, Scroller.ScrollableHeight, null, true)); }
        else if (sections.Find(s => s.Id == design) is { } preview) current = preview;
        // 设计预览（只在演示模式）：PANE_DESIGN_MODULES=launcher,super-panel 先停用这几块能力（看「能力」页和导航收起）
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_MODULES") is { Length: > 0 } off)
            foreach (var modId in off.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (app.Modules.Modules.Any(m => m.Id == modId)) _ = app.Modules.ApplyAsync(app.Modules.Preview(modId, false), CancellationToken.None);
        navHighlight = new SlidingHighlight(NavLayer);
        navHover = new SlidingHighlight(NavHoverLayer, hover: true);
        BuildNav();
        var logo = Path.Combine(AppContext.BaseDirectory, "Assets", "pane-app.svg");
        if (File.Exists(logo)) Logo.Source = new SvgImageSource(new Uri(logo));

        // 焦点变了不自动滚（issue 46）：窗口重新拿回焦点时宿主把焦点放到第一个可聚焦控件（页面顶上那个），
        // 自动滚的话页面每次都跳回顶部。只有键盘 Tab 切过去时才滚到控件；代码聚焦的输入框各自滚
        Body.GotFocus += (_, e) => { if (e.OriginalSource is Control { FocusState: FocusState.Keyboard } c) c.StartBringIntoView(); };

        rerender = DispatcherQueue.CreateTimer();
        rerender.IsRepeating = false;
        rerender.Tick += OnRerender;
        // 点导航：高亮和字色马上变，建页晚一点（2026-11-27 issue 93「来回点很卡」）。
        // 高亮是合成动画，先提交出去，建页时界面线程忙也照样滑；连着点只建最后点的那一页
        navBuild = DispatcherQueue.CreateTimer();
        navBuild.IsRepeating = false;
        navBuild.Interval = TimeSpan.FromMilliseconds(30);
        navBuild.Tick += OnNavBuild;
        // 主题、主题色、圆角变了要整页重建（代码建的元素拿的是旧主题的画刷）；
        // 等分段 / 开关的动画播完再建（原型 rerenderAfterAnim）
        lookKey = LookKey();
        app.Glass.Changed += OnGlassChanged;
        app.MouseStatusChanged += OnMouseStatus;
        app.HotkeyOccupied += OnHotkeyOccupied;
        if (app.FileSearchStatus is { } fs) fs.Changed += OnFileSearchChanged;
        app.AppIcons.Changed += OnIconsChanged;
        app.AiSetup.Changed += OnAiChanged;
        if (app.Updates is { } up) up.Changed += OnUpdateChanged;
        if (app.WinV is { } wv) wv.Changed += OnWinVChanged;
        if (PortableApps is { } pa) pa.Changed += OnFileSearchChanged;   // 扫描完成：同样只重建启动器分区
        Data.Changed += OnDataChanged;   // 数据分区（082）
        if (AppAliases is { } aa) aa.Changed += OnFileSearchChanged;   // 别名改了（启动器里设的）：重建启动器分区
        if (app.AppHotkeys is { } ah) ah.Changed += OnAppHotkeysChanged;   // 应用快捷键（122）注册结果变了：重建快捷键页
        app.Modules.Changed += OnModulesChanged;
        HookVault();   // 密钥库（PANE-99）：Agent 增删时刷新列表
        Unloaded += OnUnloaded;
        Show(current);
    }

    void OnRerender(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Render();

    // 设置窗口关闭时宿主销毁视图：退订应用级事件、停掉计时器、释放附着的合成视觉，让视图能被回收
    void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unloaded -= OnUnloaded;
        app.Glass.Changed -= OnGlassChanged;
        app.MouseStatusChanged -= OnMouseStatus;
        app.HotkeyOccupied -= OnHotkeyOccupied;
        if (app.FileSearchStatus is { } fs) fs.Changed -= OnFileSearchChanged;
        app.AppIcons.Changed -= OnIconsChanged;
        app.AiSetup.Changed -= OnAiChanged;
        if (app.Updates is { } up) up.Changed -= OnUpdateChanged;
        if (app.WinV is { } wv) wv.Changed -= OnWinVChanged;
        if (PortableApps is { } pa) pa.Changed -= OnFileSearchChanged;
        Data.Changed -= OnDataChanged;
        if (AppAliases is { } aa) aa.Changed -= OnFileSearchChanged;
        if (app.AppHotkeys is { } ah) ah.Changed -= OnAppHotkeysChanged;
        app.Modules.Changed -= OnModulesChanged;
        UnhookVault();   // 同时清掉显示过的明文
        if (ocrWatched is { } ocr) { ocr.Changed -= OnOcrChanged; ocrWatched = null; }   // 离线文字识别（PANE-46）
        signIn?.Cancel();
        app.SetHotkeysSuspended(false);
        rerender.Stop();
        rerender.Tick -= OnRerender;
        navBuild.Stop();
        navBuild.Tick -= OnNavBuild;
        if (modulesTimer is { } mt) { mt.Stop(); mt.Tick -= OnModulesTick; }
        navHighlight.Dispose(); navHover.Dispose();
        Body.Children.Clear();
        Nav.Children.Clear();
        Logo.Source = null;
    }

    string LookKey() => $"{app.Glass.Dark}|{app.Glass.Current.AccentColor}|{app.Glass.Current.PanelRadius}";
    void OnGlassChanged(object? sender, EventArgs e) { var key = LookKey(); if (key != lookKey) { lookKey = key; Later(); } }
    void OnMouseStatus() { if(app.Store.Current.LocalHotkeys.Values.Any(HotkeyPolicy.IsMouse)) Later(); }
    void OnHotkeyOccupied(object? sender, HotkeyConflict e) => Later();
    // 可能在后台线程触发
    // 正在 CDK 框里打字时不重建（重建会换掉输入框、丢焦点）：记下来，离开输入框时再刷新（SettingsView.About.cs）
    void OnUpdateChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (current.Id != "about") return;
        if (cdkBox is { FocusState: not FocusState.Unfocused }) { updateRenderPending = true; return; }
        Later(0);
    });
    void OnFileSearchChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "launcher") Later(0); });
    void Later(double ms = 320) { rerender.Stop(); rerender.Interval = TimeSpan.FromMilliseconds(ms * app.Glass.Current.MotionSpeed); rerender.Start(); }

    // ================= 外壳 =================

    bool Visible(Section s) => s.Mod is null || app.Modules.IsActive(s.Mod);

    // 导航只列启用了的能力的分区；当前分区所属的能力被停用了，就回到「能力」页
    void BuildNav()
    {
        Nav.Children.Clear();
        navItems.Clear();
        navHover.Hide();
        if (!Visible(current)) current = sections.First(s => s.Id == "modules");
        navPlaced = false;
        string? last = null;
        foreach (var s in sections.Where(Visible))
        {
            if (last != null && s.Group != last)
            {
                // 组名同启动器的组名（xs、次要文字色）；top / end 不写组名，只留 12 的间距
                var label = s.Group switch { "input" => Strings.Settings_NavGroup_Input, "mouse" => Strings.Settings_NavGroup_Mouse, _ => null };
                Nav.Children.Add(label is null ? new Border { Height = 6 }
                    : new TextBlock { Text = label, Margin = new Thickness(10, 6, 10, 2), FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground, CharacterSpacing = 20 });
            }
            last = s.Group;
            // 建好马上按选中 / 未选中上色（PANE-110：原来要等下一次整页重建才上色，能力增减时导航有约 0.3 秒颜色不对）
            var item = NavItem(s);
            NavColors(item, false);
            Nav.Children.Add(item);
        }
    }

    Grid NavItem(Section s)
    {
        var text = new TextBlock { Text = s.Name, VerticalAlignment = VerticalAlignment.Center, FontFamily = LabelProto.FontFamily, FontSize = LabelProto.FontSize };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new PaneIcon { Glyph = s.Glyph, Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(text);
        var item = new Grid { Height = 32, Padding = new Thickness(10, 0, 10, 0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Tag = s };
        item.Children.Add(row);
        item.Tapped += (_, _) => Navigate(s);
        // 悬停（2026-11-27 issue 93：原来只有点中才有反馈）：淡底滑到这一项，没选中的字和图标提亮（同原型 .nav button:hover）
        item.PointerEntered += (_, _) => { navHover.MoveTo(item); NavColors(item, true); };
        item.PointerExited += (_, _) => NavColors(item, false);
        item.SizeChanged += (_, _) => { if (!navPlaced && ReferenceEquals(item.Tag, current)) { navPlaced = true; navHighlight.MoveTo(item, false); } };
        navItems.Add(item);
        return item;
    }

    // 子项的 PointerExited 会冒泡上来：还在导航范围里（项之间的缝）不收，免得滑动变成闪
    void OnNavPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!PaneHover.Inside(Nav, e)) navHover.Hide();
    }

    void NavColors(Grid item, bool hovered)
    {
        bool on = ReferenceEquals(item.Tag, current);
        var row = (StackPanel)item.Children[0];
        var brush = on || hovered ? LabelProto.Foreground : SmallProto.Foreground;
        ((PaneIcon)row.Children[0]).Foreground = brush;
        var text = (TextBlock)row.Children[1];
        text.Foreground = brush;
        text.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void Navigate(Section s)
    {
        navReset |= s != current;
        current = s;
        if (navPlaced && navItems.Find(i => ReferenceEquals(i.Tag, s)) is { } item) navHighlight.MoveTo(item);
        foreach (var i in navItems) NavColors(i, false);
        navBuild.Stop();
        navBuild.Start();
    }

    void OnNavBuild(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        bool reset = navReset;
        navReset = false;
        Render(resetScroll: reset);
    }

    void Show(Section s)
    {
        bool changed = s != current || navReset;
        navBuild.Stop();
        navReset = false;
        current = s;
        if (navPlaced && navItems.Find(i => ReferenceEquals(i.Tag, s)) is { } item) navHighlight.MoveTo(item);
        Render(resetScroll: changed);
    }

    /// <summary>打开到某个分区（各处「去设置」用，issue 11）；认不出的 Id 不动。</summary>
    public void ShowSection(string id)
    {
        if (sections.Find(s => s.Id == id) is { } s && Visible(s)) Show(s);
    }

    void Render() => Render(false);

    void Render(bool resetScroll)
    {
        rerender.Stop();
        if (resetScroll) { actionRowOrder = null; CancelSwap(); if (current.Id != "agent") ForgetVaultValues(); }   // 离开 Agent 接口：显示过的密钥明文不留   // 换分区：动作行按显示顺序重新排；内容切换作废
        // 刚拨的开关 / 分段还在播动画：推迟到播完再重建（换分区 resetScroll 不等，旧控件本来就不要了）
        // 设置页自己的展开 / 收起 / 新条目长出来、内容切换也一样（SettingsView.Layout.cs HoldRender、swapHold）。
        // 要做内容切换的这一次（BeginSwap）不等滑块、不等上一次切换：刚点的分段整个搬进新页面接着滑，上一次切换停在当前帧接着交接
        double wait = swapName != null ? RevealRemaining : Math.Max(Math.Max(Pane.Views.Controls.MotionHold.Remaining, RevealRemaining), SwapRemaining);
        if (!resetScroll && wait > 0)
        {
            rerender.Interval = TimeSpan.FromMilliseconds(wait + 16);
            rerender.Start();
            return;
        }
        // 热键框正在录入：不换掉它，录完再重建（SettingsView.Controls.cs TrackRecording）
        if (!resetScroll && recordingBox is { IsLoaded: true }) { renderAfterRecording = true; return; }
        double offset = Scroller.VerticalOffset;
        foreach (var item in navItems) NavColors(item, false);
        SectionTitle.Text = current.Name;
        SectionDesc.Text = current.Desc;
        SwapBeforeBuild();
        Body.Children.Clear();
        current.Render();
        appearing.Clear();   // 刚存好的新条目只在这一次重建里长出来
        SwapAfterBuild();
        if (resetScroll) { SetHeadCollapsed(false, animate: false); Scroller.ChangeView(null, 0, null, true); }
        else DispatcherQueue.TryEnqueue(() => Scroller.ChangeView(null, offset, null, true));
    }

    void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    // ---------------- 页头收起（2026-11-26 用户定「渐隐 + 收起」，原型 settings.html） ----------------
    // 滚过 4 px 收起：说明收起、标题 title → lg、下面出现细分隔线；回到 1 px 以内恢复。
    // 收起后页头变矮、内容区变高，内容不够长时会滚不动又展开，来回跳：可滚动距离超过 48 才收。
    bool headCollapsed;
    Microsoft.UI.Xaml.Media.Animation.Storyboard? headMotion;

    void OnBodyScrolled()
    {
        if (!headCollapsed && Scroller.VerticalOffset > 4 && Scroller.ScrollableHeight > 48) SetHeadCollapsed(true, animate: true);
        else if (headCollapsed && Scroller.VerticalOffset <= 1) SetHeadCollapsed(false, animate: true);
    }

    void SetHeadCollapsed(bool collapsed, bool animate)
    {
        if (headCollapsed == collapsed && headMotion == null) return;
        headCollapsed = collapsed;
        headMotion?.Stop();
        headMotion = null;
        double title = (double)Application.Current.Resources[collapsed ? "PaneTextLg" : "PaneTextTitle"];
        if (!animate)
        {
            SectionTitle.FontSize = title;
            SectionDesc.MaxHeight = collapsed ? 0 : double.PositiveInfinity;
            SectionDesc.Opacity = collapsed ? 0 : 1;
            HeadLine.Opacity = collapsed ? 1 : 0;
            return;
        }
        if (!collapsed && double.IsInfinity(SectionDesc.MaxHeight)) SectionDesc.MaxHeight = 0;
        double from = double.IsInfinity(SectionDesc.MaxHeight) ? SectionDesc.ActualHeight : SectionDesc.MaxHeight;
        var ms = TimeSpan.FromMilliseconds(200 * ((App)Application.Current).Glass.Current.MotionSpeed + 1);
        var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };
        var board = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        void Add(DependencyObject target, string property, double? start, double to, bool dependent)
        {
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { To = to, Duration = ms, EasingFunction = ease, EnableDependentAnimation = dependent };
            if (start is { } s0) a.From = s0;
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(a, target);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(a, property);
            board.Children.Add(a);
        }
        Add(SectionTitle, "FontSize", null, title, true);
        Add(SectionDesc, "MaxHeight", from, collapsed ? 0 : DescHeight(), true);
        Add(SectionDesc, "Opacity", null, collapsed ? 0 : 1, false);
        Add(HeadLine, "Opacity", null, collapsed ? 1 : 0, false);
        board.Completed += (_, _) =>
        {
            if (!ReferenceEquals(headMotion, board)) return;
            headMotion = null;
            SectionTitle.FontSize = title;
            SectionDesc.Opacity = collapsed ? 0 : 1;
            HeadLine.Opacity = collapsed ? 1 : 0;
            SectionDesc.MaxHeight = collapsed ? 0 : double.PositiveInfinity;
        };
        headMotion = board;
        board.Begin();
    }

    // 说明文字完整显示时的高度（可能折成两行）
    double DescHeight()
    {
        // 收起时 MaxHeight 是 0，量它自己量不出来：用同样字体的临时文字块量
        var probe = new TextBlock { Text = SectionDesc.Text, TextWrapping = TextWrapping.Wrap, FontFamily = SectionDesc.FontFamily, FontSize = SectionDesc.FontSize };
        probe.Measure(new Size(Math.Max(1, SectionDesc.ActualWidth > 0 ? SectionDesc.ActualWidth : Head.ActualWidth - Head.Padding.Left - Head.Padding.Right - 40), double.PositiveInfinity));
        return probe.DesiredSize.Height > 0 ? probe.DesiredSize.Height : 20;
    }

    // ================= IPanelView =================

    public Size PreferredSize => new(900, 620);
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public void OnShowing(PanelShowContext context) { }
    public void OnShown() { }
    public void OnHidden() { }
    public UIElement? DragRegion => Head;
}
