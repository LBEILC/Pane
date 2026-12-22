# 从源码构建

本文说明怎样在自己的电脑上编译、运行和测试 Pane。下面的示例假设仓库克隆在 `D:\Pane`，命令都在仓库根目录的 PowerShell 里执行。

相关文档：[架构](architecture.md) · [新增一项能力](adding-module.md) · [组件库](../components/index.html)

## 环境

| 需要 | 说明 |
|---|---|
| Windows 11 x64 | 开发和调试只支持 Windows 11；产品本身另外实验性兼容 Windows 10 2004（19041）及以上 |
| [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 项目的目标框架是 `net10.0-windows10.0.26100.0`；仓库没有 `global.json`，装最新的 .NET 10 SDK 即可。`src/Directory.Build.props` 把自包含运行时和 NativeAOT 编译器固定在 10.0.15，第一次构建时会从 NuGet 下载 |
| Visual Studio 2022 或 [Build Tools for Visual Studio 2022](https://visualstudio.microsoft.com/downloads/) | 安装「使用 C++ 的桌面开发」工作负载，确保勾选 **MSVC x64/x86 生成工具** 和 **Windows 11 SDK（10.0.26100）**。原生层用 `cl.exe` 编译，NativeAOT 发布也要用它的链接器。脚本通过 `vswhere.exe` 自动找到安装位置 |
| Git | 构建脚本从 Git 读取提交哈希和提交数写进版本号，所以要用 `git clone` 获取源码，不要用 GitHub 的「Download ZIP」 |
| 可选：Python 3 + `opencc` | 只有从简体资源重新生成繁体资源（`scripts/generate-zh-hant.py`）时需要 |

```powershell
git clone https://github.com/LBEILC/Pane.git D:\Pane
cd D:\Pane
```

## 编译

`src/Pane.App/scripts/build.ps1` 会先编译原生层（`src/Pane.App/scripts/native.ps1`，输出到 `src/Pane.App/bin/native/`），再 `dotnet publish` 应用。版本号取自 `src/Pane.App/ReleaseNotes/` 里最新的更新说明。

```powershell
# 开发版（JIT）：编译快，日常改代码用，输出到 src/Pane.App/bin/jit
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/build.ps1 -Mode jit

# 发布形态（NativeAOT）：和官方安装包一样的编译方式，输出到 src/Pane.App/bin/aot
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/build.ps1 -Mode aot

# 不加 -Mode 时两种都编
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/build.ps1
```

改了界面代码，提交前至少用 `-Mode aot` 编一次、跑一下用到的界面：有些写法只在 NativeAOT 下出错（见 [架构 · 约定](architecture.md#约定)）。

只想确认 C# 能编译时，也可以直接 `dotnet build src/Pane.App/Pane.App.csproj -c Release`（同样会先编译原生层）。

## 运行

从源码编译出的 Pane 把设置和数据放在 `src/Pane.App/bin/data`，不会读写已安装版本的 `%APPDATA%\Pane`。

```powershell
# 用真实服务运行（会注册热键、装鼠标钩子、监听剪贴板，和安装版一样）
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/run.ps1 -Mode jit
```

- `run.ps1` 发现已安装的正式版正在运行时会拒绝启动，免得两边抢热键和钩子；先从托盘退出正式版再运行。
- 退出：右键托盘图标 →「退出」，或在运行 `run.ps1` 的窗口按 `Ctrl+C`。
- 只看界面、不想动真实的剪贴板和热键时，用演示模式：各能力换成 `src/Pane.App/DesignData/` 里的假数据。

  ```powershell
  $env:PANE_DEMO = '1'
  & .\src\Pane.App\bin\jit\Pane.App.exe
  Remove-Item Env:PANE_DEMO
  ```

- 想把数据放到别处，运行前设置 `PANE_DATA_DIR`（例如 `D:\Pane-data`）。

## 运行测试

测试都是控制台程序，每个目录可以单独 `dotnet run`，失败时非 0 退出并打印原因。下面这几套用假平台，不会操作真实的输入、剪贴板或注册表，可以放心在自己的电脑上跑。先编一次开发版，让 `src/Pane.App/bin/native/Pane.Native.dll` 存在：

```powershell
powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/build.ps1 -Mode jit

dotnet run --project tests/Pane.App.Tests -c Release        # 能力宿主、设置、更新、安装逻辑等
dotnet run --project tests/Pane.Gestures.Tests -c Release -- --unit-only
dotnet run --project tests/Pane.Launcher.Tests -c Release   # 搜索、排序、别名、启动
dotnet run --project tests/Pane.Clipboard.Tests -c Release -- D:\Pane\src\Pane.App\bin\native\Pane.Native.dll
dotnet run --project tests/Pane.Ai.Tests -c Release
dotnet run --project tests/Pane.Localization.Tests -c Release   # 语言选择、资源完整性
dotnet run --project tests/Pane.Words.Tests -c Release          # 分词
```

`scripts/verify-public.ps1 -Root D:\Pane` 会按同样的顺序完成「JIT 构建 + 前五套测试」，并在全部通过后清掉构建输出。

文件名索引（`src/Pane.Native/FileIndex.cpp`）有单独的原生测试：`tests/Pane.Native.Tests/build-file-index.ps1` 编译出 `bin/FileIndexTests.exe`，不带参数运行时拿随机数据和逐条比对的结果对照，只写临时目录；其余模式（跟进真实磁盘、和磁盘逐条核对、泄漏等）见 `FileIndexTests.cpp` 末尾。

其余目录（`tests/Pane.Native.Tests`、`tests/Pane.Selection.WebView.Tests`、`tests/Pane.Setup.Tests`、`tests/Pane.App.Probes` 等）会装真实的钩子、驱动别的窗口或走安装流程，主要用于发版前的专门验证；需要时先读对应目录里的脚本，确认它做什么再运行，并保证测完能立刻退出。

## 打包安装程序

一般贡献不需要打包。需要时：

```powershell
powershell -ExecutionPolicy Bypass -File scripts/package.ps1 -PolicyPath D:\Pane-policy.md -SkipPatchHistory
```

- 产物（安装包 `Pane-Setup-<版本>.exe`、便携版 `Pane-Portable-<版本>.zip`）在 `dist/`。
- 打包时会逐个扫描载荷文件，防止把本机隐私（用户名路径等）打进安装包。`-PolicyPath` 指向一个 Markdown 文件，里面放一个以 ` ```forbidden ` 开头的代码块，每行一个不区分大小写的正则，例如你自己的 Windows 用户名。
- `-SkipPatchHistory`：没有以前的发布记录时跳过增量更新包的生成。
- 官方安装包内置的 MiSans 字体子集不在本仓库中；从源码打包时界面使用本机字体。

## 常见问题

- **找不到 `cl.exe` / `vswhere.exe`**：确认装了「使用 C++ 的桌面开发」工作负载；`vswhere.exe` 默认在 `C:\Program Files (x86)\Microsoft Visual Studio\Installer`，不在默认位置时把它所在目录加进 `PATH`。
- **`无法读取提交哈希`**：源码不是用 `git clone` 获取的，或者在仓库外运行了脚本。
- **改了 `Strings.resx` 但代码里找不到新键**：重新构建一次，`Strings.g.cs` 在构建时生成。
- **热键没反应**：可能被其他程序占用（例如也用 `Alt+空格` 的工具），在设置里换一个，或先退出占用它的程序。
