# Pane 架构

Pane 是一个常驻托盘的 Windows 桌面程序：一个进程，界面用 WinUI 3（C#），后台钩子和系统互操作放在 C++ 原生层。本文说明代码怎么分层、各目录放什么，以及一次「按热键 → 面板出现 → 调用服务」的路线。路径都相对仓库根目录。

相关文档：[从源码构建](building.md) · [新增一项能力](adding-module.md) · [组件库](../components/index.html)

## 总览

```mermaid
flowchart TB
  subgraph App["Pane.App（WinUI 3 宿主，C#）"]
    direction TB
    Entry["Program.cs / App.xaml.cs<br/>入口、单实例、命令分发"]
    Hosting["Hosting/<br/>玻璃窗口、托盘与热键、数据目录"]
    Views["Views/ · Themes/<br/>界面（XAML + code-behind）"]
    Contracts["Contracts/<br/>界面与服务之间的接口"]
    Services["Services/<br/>服务实现、能力宿主"]
    Settings["Settings/<br/>设置模型与存储"]
    Loc["Localization/<br/>界面文字资源"]
  end
  Gestures["Pane.Gestures<br/>手势识别与动作（C# 类库）"]
  Native["Pane.Native<br/>Pane.Native.dll · Pane.Screenshot.dll<br/>（C++，C ABI）"]
  Effect["Pane.App/Native<br/>Pane.Effect.dll · Pane.Capture.dll"]

  Entry --> Hosting
  Entry --> Services
  Hosting --> Views
  Views --> Contracts
  Services -. 实现 .-> Contracts
  Services --> Settings
  Views --> Loc
  Entry --> Gestures
  Services -- DllImport --> Native
  Gestures -- DllImport --> Native
  Hosting -- DllImport --> Effect
```

| 项目 | 类型 | 作用 |
|---|---|---|
| `src/Pane.App` | WinUI 3 应用（`Pane.App.csproj`，`net10.0-windows10.0.26100.0`，x64，unpackaged，自包含） | 产品本体：窗口、界面、服务、设置、托盘 |
| `src/Pane.Gestures` | C# 类库（`Pane.Gestures.csproj`，可 AOT） | 鼠标手势：识别、动作执行、配置读写、WGestures 配置导入 |
| `src/Pane.Native` | C++17 源码（不是 .csproj，由脚本用 `cl.exe` 编译） | 低级鼠标 / 键盘钩子、选区读取、剪贴板、启动、文件对话框跳转、截图等 |
| `src/Pane.Setup` | C# 程序外壳 | 安装包外壳：解出安装载荷，交给 `Pane.App.exe` 的安装入口（`Hosting/SetupEntry.cs`）完成安装；打包时同一项目还编出卸载程序和维护助手 |
| `tests/` | 控制台测试程序 | 每个目录一个可独立 `dotnet run` 的测试项目，见 [从源码构建](building.md#运行测试) |

## Pane.App 的分层

### 入口与命令分发

- `src/Pane.App/Program.cs`：`Main`。处理便携版、安装 / 卸载入口（`Hosting/SetupEntry.cs`）、单实例（`Hosting/SingleInstance.cs`），然后启动 WinUI 应用。项目里定义了 `DISABLE_XAML_GENERATED_MAIN`，入口完全由这里控制。
- `src/Pane.App/App.xaml.cs`：`App` 类。创建托盘与热键宿主 `ShellHost`、各面板，启动能力宿主；所有「做某件事」的请求都走字符串命令 `App.Command(string)`（例如 `"show-launcher"`），托盘菜单、热键、手势动作都调用它。
- `src/Pane.App/App.*.cs`：`App` 的分部类，一个功能一个文件，只负责把这个功能的视图、服务和宿主接起来，例如 `App.Modules.cs`（能力登记与启停）、`App.Words.cs`（分词窗口）、`App.Tray.cs`（托盘菜单）、`App.Secondary.cs`（二级窗口宿主）。

### Hosting/：窗口与进程宿主

| 文件 | 作用 |
|---|---|
| `GlassPanel.cs`、`SceneB.cs`、`GlassParameters.cs` | 磨砂玻璃窗口。Win32 弹出窗口 + `Windows.UI.Composition` 绘制材质、圆角裁剪、高光边和阴影，WinUI 内容通过 `DesktopWindowXamlSource` 叠在上面；不用系统窗口圆角和系统 Acrylic |
| `IPanelView.cs` | 视图放进 `GlassPanel` 要实现的接口：首选尺寸、出现前 / 出现后 / 隐藏后回调、请求改尺寸和关闭、拖动区域 |
| `ShellHost.cs`、`ShellHotkeyBindings.cs` | 托盘图标、全局热键注册、系统广播消息；收到热键后回调 `App.Command` |
| `SingleInstance.cs`、`RestartProcess.cs` | 单实例、重启 |
| `RuntimeMode.cs` | 决定数据目录：安装版用 `%APPDATA%\Pane`；便携版用程序旁的 `data`；**从源码构建运行时用 `src/Pane.App/bin/data`**，不会碰到已安装的 Pane；环境变量 `PANE_DATA_DIR` 可以覆盖 |
| `CrashLog.cs`、`NativeCrash*.cs`、`ProcessErrorMode.cs` | 崩溃记录；进程内关闭 Windows 错误报告弹框 |

### Contracts/：界面与服务之间的接口

界面只依赖 `Contracts/` 里的接口和记录类型，不直接依赖服务实现。每个文件对应一块能力或一类服务，例如：

| 文件 | 主要类型 |
|---|---|
| `Modules.cs` | `ModuleIds`（能力的稳定标识）、`ModuleInfo`、`ModuleState`、`ModuleChange`、`IModuleCatalog` |
| `Launcher.cs`、`Files.cs` | 启动器搜索、文件搜索 |
| `Clipboard.cs` | 剪贴板历史 `IClipboardHistory` |
| `Words.cs` | 分词 `ITextSegmenter`、`WordSplit`、`WordPiece` |
| `Notes.cs` | 备忘录 `INoteStore` |
| `Ai.cs` | AI 服务 |
| `Screenshot.cs` | 截图 |
| `Rename.cs`、`FolderJump.cs`、`PowerTimer.cs` | 批量重命名、文件对话框跳转、定时关机 |

接口上的注释写明线程约定（比如「在后台线程触发，界面自己切回界面线程」）和出错时的行为，实现时照着做。

### Services/：服务实现

- 大块能力一个子目录：`Services/Launcher/`、`Services/Clipboard/`、`Services/Ai/`、`Services/Memo/`、`Services/Words/`、`Services/Rename/`、`Services/Cloud/`、`Services/Updates/`、`Services/Setup/`、`Services/WinV/`、`Services/Icons/`；小的单文件服务直接放在 `Services/` 下（如 `PowerTimerService.cs`、`FolderJumpService.cs`、`SelectionService.cs`）。
- `Services/Modules/ModuleHost.cs`：能力宿主，实现 `IModuleCatalog`。按登记顺序启动启用的能力，处理启用 / 停用、硬依赖、失败状态（某一块启动失败不影响其他块），并把用户的选择写进设置。每项能力实现内部接口 `ICapabilityModule`（`Info`、`StartAsync`、`StopAsync`）。
- 调用原生层的服务用 `[DllImport("Pane.Native.dll")]` 声明入口，例如 `Services/PanelKeyRouter.cs`、`Services/SelectionService.cs`、`Services/Launcher/FileSearch.cs`。

### Views/ 与 Themes/：界面

- `Views/*.xaml` + `.xaml.cs`：各面板和窗口，例如 `LauncherView`、`ClipboardView`、`SuperView`、`WordsView`、`SettingsView`。设置页按分区拆成 `SettingsView.<分区>.cs`。
- `Views/Controls/`：Pane 自己的控件，和 [组件库](../components/index.html) 一一对应，例如 `PaneSwitch`、`PaneSegmented`、`PaneSlider`、`KeyCombo`、`KeyHints`、`HotkeyBox`、`PaneIcon`（Lucide 图标，路径数据在生成的 `LucideIcons.g.cs`）、`SlidingHighlight`、`MotionHold`。
- `Views/ModuleGate.cs`：`ModuleGate.On(id)`，界面用它决定指向其他能力的联动入口显不显示。
- `Themes/Tokens.xaml`：设计令牌（颜色、字号、控件高度、圆角、动效），和组件库的 `tokens.css` 一一对应；`Themes/Controls.xaml`：控件样式。
- `DesignData/`：界面用的假数据（`*Sample.cs`）。设置环境变量 `PANE_DEMO=1` 运行时，各能力换成这些假服务，不读真实剪贴板、不建索引，方便看界面和截图。

### Settings/：设置

- `Settings/Models.cs`：`PaneSettings` 及各分区的记录类型（`LauncherSettings`、`ClipboardSettings`、`WordsSettings`……），`PaneSettings.Modules` 记录每项能力的启用状态（键是 `ModuleIds` 里的标识）。
- `Settings/SettingsStore.cs`：读写数据目录下的 `settings.json`（`System.Text.Json` 源生成，兼容 AOT），提供 `Current` 和 `Save`。

### Localization/：界面文字

- `Strings.resx`（简体）和 `Strings.zh-Hant.resx`（繁体）是全部界面文字的唯一来源。键名格式 `区域_含义`（如 `Module_Words_Name`）。
- 构建时 `Localization/generate.ps1` 从 `Strings.resx` 生成 `Strings.g.cs`，代码里写 `Strings.Module_Words_Name`，拼错键名会直接编译失败。
- 繁体资源可以用 `scripts/generate-zh-hant.py`（需要 OpenCC）从简体生成，个别说法在 `Strings.zh-Hant.corrections.json` 里修正。

## Pane.Gestures：手势引擎

独立的 C# 类库，`Pane.App` 通过项目引用使用。

| 文件 | 作用 |
|---|---|
| `Models.cs` | `IGestureService`、`IWGesturesImporter` 等公开接口和配置模型 |
| `GestureService.cs`、`GestureSession.cs` | 接收原生钩子转来的鼠标轨迹，管理一次手势的开始、方向变化、结束 |
| `Recognition.cs` | `GestureRecognizer`（把轨迹识别成八方向序列）、`GestureMatcher`（按程序匹配规则） |
| `Commands.cs`、`CommandQueue.cs`、`SendKeysParser.cs` | 动作：发送快捷键、窗口操作、运行命令等；`ISystemOperations` 把系统调用隔离出来，测试用假实现 |
| `GestureConfigStore.cs` | 手势配置读写 |
| `WGesturesImporter.cs`、`WGestures2Importer.cs` | 导入 WGestures 1 / 2 的配置 |
| `WindowsSystem.cs`、`AppWindows.cs` | 调用 `Pane.Native.dll` 的钩子和窗口接口 |

## Pane.Native：原生层与 C ABI

低级鼠标钩子的回调必须快、不能被垃圾回收和界面线程卡住，所以钩子、选区读取（UI Automation）、剪贴板监听等放在 C++ 里，跑在各自的原生线程上。

- **编译**：`src/Pane.App/scripts/native.ps1` 用 Visual Studio 的 `cl.exe`（C++17，`/MT` 静态运行库）编译，输出到 `src/Pane.App/bin/native/`。`Pane.App.csproj` 在每次构建前自动运行它，产物作为内容文件复制到程序目录。
- **产物**：

  | DLL | 源文件 |
  |---|---|
  | `Pane.Native.dll` | `src/Pane.Native/` 下的 `Hook.cpp`（鼠标钩子）、`KeyboardHook.cpp`、`RecordKeys.cpp`（录入快捷键时临时截下 Win 组合键）、`Selection.cpp`、`Clipboard.cpp`、`Launcher.cpp`、`FolderJump.cpp`、`PanelKeys.cpp`、`StartButton.cpp`、`System.cpp`、`Setup.cpp`、`Fonts.cpp`、`IconCodec.cpp`、`FileSelection.cpp`、`FolderPicker.cpp`、`ScreenshotQr.cpp`，以及静态链接的二维码解码库 `quirc/` |
  | `Pane.Screenshot.dll` | `src/Pane.Native/Screenshot.cpp` |
  | `Pane.Effect.dll`、`Pane.Capture.dll` | `src/Pane.App/Native/Effect.cpp`（玻璃材质效果）、`DesktopCapture.cpp`（DXGI 截屏） |

- **C ABI**：导出函数一律用 `extern "C" __declspec(dllexport)`（`Hook.cpp` 里定义成宏 `API`），参数只用整数、指针、`wchar_t*` 这类 C 类型；C# 一侧用 `[DllImport]` 声明。不导出 C++ 类，不跨边界抛异常。
- **线程**：原生线程不直接调用托管代码处理逐个事件，只用 `PostMessage` 把结果发给界面线程上的窗口（见 `Services/PanelKeyRouter.cs`），避免钩子回调进入托管运行时。
- 只做策略判断、不碰系统的部分放在头文件里（如 `PressPolicy.h`、`LauncherOpenPolicy.h`、`FolderJumpPolicy.h`），`tests/Pane.Native.Tests/` 里的测试直接包含这类头文件做单元测试。

## 一次呼出的路线

以「按 `Alt+空格` 打开启动器，输入文字」为例：

1. `ShellHost` 收到全局热键，回调 `App.Command("show-launcher")`。
2. `App` 找到启动器能力登记的 `GlassPanel`（`App.Modules.cs` 里 `LauncherModule.StartAsync` 创建），在界面线程上显示它；窗口在程序启动时就建好并隐藏，呼出时直接复用。
3. `LauncherView` 拿到的是 `ILauncherSearch`（`Contracts/Launcher.cs`），真实运行时是 `Services/Launcher/LauncherSearch.cs`，演示模式是 `DesignData/LauncherSampleSearch.cs`。
4. 搜索在后台线程完成，结果以 `Contracts/` 里的记录类型返回，视图回到界面线程更新列表。
5. 联动入口（比如「交给 AI」）先用 `ModuleGate.On(ModuleIds.Ai)` 判断对方能力是否在运行。

## 约定

- **界面文字只进 `Strings.resx`**，代码里不写中文字面量（内部异常、日志除外，旁边注明「不翻译」）。`src/Pane.App/scripts/scan-strings.ps1` 会扫出遗漏。
- **先在 NativeAOT 下跑一遍**：发布版是 NativeAOT。在代码里按名字查资源再强转、往 `RichTextBlock.Blocks` 动态加内嵌控件等写法在 JIT 下正常、AOT 下会抛异常；JSON 用源生成。
- **界面依赖接口，不依赖实现**：新服务先在 `Contracts/` 定接口，再在 `Services/` 实现，`DesignData/` 里给一份假实现。
- **不打扰正在用的电脑**：涉及全局钩子、热键、剪贴板的测试用假平台；真要装钩子的测试程序必须能一键退出。
