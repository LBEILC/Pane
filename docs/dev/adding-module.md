# 新增一项能力

Pane 的每项功能都是一项「能力」（module）：启动器、剪贴板、手势、分词、备忘录……用户在 **设置 → 能力** 里逐项开关，停用的能力不占热键、不装钩子，它的设置分区也从侧栏收起。本文以一项假想的新能力「字数统计」（标识 `word-count`）为例，按顺序走一遍要动的地方，并对照现成的「分词」（`words`）写法。

相关文档：[架构](architecture.md) · [从源码构建](building.md) · [组件库](../components/index.html)

开始前建议先通读这几处，它们就是能力的骨架：

- `src/Pane.App/Contracts/Modules.cs`：`ModuleIds`、`ModuleInfo`、`IModuleCatalog`
- `src/Pane.App/Services/Modules/ModuleHost.cs`：能力宿主，`ICapabilityModule`
- `src/Pane.App/App.Modules.cs`：所有内置能力的登记和启停

## 1. 定一个标识

在 `src/Pane.App/Contracts/Modules.cs` 的 `ModuleIds` 里加一个常量：

```csharp
public const string WordCount = "word-count";   // 字数统计
```

标识会写进用户的 `settings.json`（`PaneSettings.Modules`），**发布后不能改**。用小写英文和连字符。

## 2. 定接口（Contracts）

界面只依赖接口。新建 `src/Pane.App/Contracts/WordCount.cs`，写清楚输入、输出、线程和出错时的行为：

```csharp
namespace Pane.Contracts;

/// <param name="Characters">字符数（不含空白）。</param>
/// <param name="Words">词数：中文按字、其他语言按空白分隔的词。</param>
public sealed record WordCountResult(int Characters, int Words, int Lines);

public interface IWordCounter
{
    /// <summary>在后台线程统计，不阻塞界面；取消时抛 OperationCanceledException。</summary>
    Task<WordCountResult> CountAsync(string text, CancellationToken cancellationToken);
}
```

对照：`Contracts/Words.cs` 的 `ITextSegmenter`。

## 3. 实现服务和假数据

- 真实实现放 `src/Pane.App/Services/WordCount/WordCounter.cs`（对照 `Services/Words/TextSegmenter.cs`）。
- 演示模式（`PANE_DEMO=1`）用的假实现放 `src/Pane.App/DesignData/WordCounterSample.cs`（对照 `DesignData/TextSegmenterSample.cs`）。假数据只用编出来的内容，不读用户真实的剪贴板和文件。
- 需要调用系统时，能用 .NET / WinRT 就不进原生层；确实要钩子或 C++ 才能做的，在 `src/Pane.Native/` 加 `extern "C"` 导出函数，C# 侧用 `[DllImport("Pane.Native.dll")]`，新 `.cpp` 记得加进 `src/Pane.App/scripts/native.ps1` 的编译列表（见 [架构 · Pane.Native](architecture.md#panenative原生层与-c-abi)）。

## 4. 登记能力（App.Modules.cs）

在 `src/Pane.App/App.Modules.cs` 里照现有写法加一个类。基类 `Capability` 的参数依次是：标识、「能力」页分类（`ModuleCategory`）、Lucide 图标名、软依赖（对方在才出现的联动）。

```csharp
public IWordCounter? WordCounter { get; private set; }

sealed class WordCountModule(App app) : Capability(app, ModuleIds.WordCount, ModuleCategory.Clipboard, "hash", ModuleIds.Clipboard)
{
    public override Task StartAsync(CancellationToken token)
    {
        App.WordCounter = App.demo ? new Pane.DesignData.WordCounterSample() : new Pane.Services.WordCount.WordCounter();
        return Task.CompletedTask;
    }
    public override Task StopAsync(CancellationToken token)
    {
        App.RemoveSecondary(SecondaryId.WordCount);   // 关掉并释放它的窗口
        App.WordCounter = null;
        return Task.CompletedTask;
    }
}
```

然后在同一文件 `StartModules()` 里 `new ModuleHost([...])` 的列表中加上 `new WordCountModule(this)`。**列表顺序就是「能力」页的显示顺序。**

规则：

- `StopAsync` 必须把这项能力占用的东西全部释放：热键、钩子、线程、计时器、窗口、事件订阅。启用 / 停用都要不重启生效。
- `StartAsync` 抛异常时宿主把它记成 `Failed`，异常消息的第一行显示在「能力」页卡片上，其他能力不受影响。所以给用户看的原因要用资源里的文字，对照 `App.Modules.cs` 里鼠标钩子装不上时抛出的 `Strings.Module_MouseHookFailed`。
- `Capability` 默认新装启用、只有软依赖。需要「默认停用」或「硬依赖」（对方没启用就不能启用自己）时，直接实现 `ICapabilityModule` 并自己构造 `ModuleInfo`（对照 `Services/Cloud/CloudModule.cs`）；硬依赖不能成环，宿主构造时会检查。

## 5. 界面

- 视图写在 `src/Pane.App/Views/WordCountView.xaml` 和 `.xaml.cs`。**控件只从 [组件库](../components/index.html) 取**：按钮、分段、开关、键帽、窗口外框都有现成的 WinUI 对应（`Themes/Controls.xaml`、`Views/Controls/`），尺寸、颜色、圆角只用 `Themes/Tokens.xaml` 里的令牌。组件库里没有的，先补组件再用。
- 小窗口用二级窗口宿主：在 `src/Pane.App/App.Secondary.cs` 的 `SecondaryId` 里加一项，再写一个 `App.WordCount.cs` 分部类负责打开，对照 `App.Words.cs` 的 `ShowWords`：

  ```csharp
  public void ShowWordCount(string text)
  {
      if (WordCounter is not { } counter || string.IsNullOrWhiteSpace(text)) return;
      Present(SecondaryId.WordCount, Strings.Module_WordCount_Name,
          () => new WordCountView(counter), v => ((WordCountView)v).Open(text));
  }
  ```

  呼出式的面板（像启动器、剪贴板那样常驻隐藏、按热键出现）用 `AddModulePanel` / `RemoveModulePanel`，对照 `LauncherModule`。
- 别的能力里指向你的入口（比如剪贴板条目上的「统计字数」按钮）用 `ModuleGate.On(ModuleIds.WordCount)` 判断，停用时入口直接不出现。
- 托盘、手势这类按命令调用的入口，在 `App.AllowModule` 的名字表里加上你的能力，停用时会提示「X 未启用」而不是静默失败。

## 6.「能力」页卡片

`src/Pane.App/Views/SettingsView.Modules.cs` 的 `ModuleCopy` 里加一行：名字、图标、一句话说明，以及和其他能力搭配时的用法（对方停用时自动加「（X 未启用）」）。

```csharp
ModuleIds.WordCount => (Strings.Module_WordCount_Name, "hash", Strings.Module_WordCount_Description,
    [(ModuleIds.Clipboard, Strings.Module_WordCount_WithClipboard)]),
```

没加这一行时卡片也能开关，只是没有说明文字。

## 7. 设置（可选）

能力有自己的选项时：

1. 在 `src/Pane.App/Settings/Models.cs` 加一个记录类型，并照 `Words` 的写法挂到 `PaneSettings` 上（旧设置文件里没有这一项时回落到默认值）：

   ```csharp
   public sealed record WordCountSettings(Hotkey? Hotkey = null, bool CountSpaces = false);
   // PaneSettings 里：
   WordCountSettings wordCount = new(); public WordCountSettings WordCount { get => wordCount; init => wordCount = value ?? new(); }
   ```

   设置用 `System.Text.Json` 源生成序列化（`SettingsStore.cs` 的 `SettingsJson`），从 `PaneSettings` 引用到的类型会自动包含，不用另外登记。
2. 在 `src/Pane.App/Views/SettingsView.xaml.cs` 的 `sections` 里加一个分区，倒数第二个参数传 `ModuleIds.WordCount`，能力停用时这个分区自动从侧栏收起：

   ```csharp
   new("word-count", Strings.Module_WordCount_Name, "hash", Strings.Settings_WordCount_Description, RenderWordCount, ModuleIds.WordCount, "input"),
   ```

3. 新建 `src/Pane.App/Views/SettingsView.WordCount.cs`，写 `RenderWordCount()`，对照 `SettingsView.Words.cs`。

## 8. 界面文字

- 所有用户能看到的字都进 `src/Pane.App/Localization/Strings.resx`，键名 `区域_含义`：`Module_WordCount_Name`、`Module_WordCount_Description`、`Module_WordCount_WithClipboard`、`Settings_WordCount_Description`……构建时生成 `Strings.g.cs`，代码里写 `Strings.Module_WordCount_Name`。
- 同一批键加进 `Strings.zh-Hant.resx`（繁体）。可以手写，也可以 `python scripts/generate-zh-hant.py` 从简体生成后再核对。
- 文案的写法：书面、简洁，按钮用动词开头，出错写成「X 失败」「无法 X，请……」。
- 运行 `powershell -ExecutionPolicy Bypass -File src/Pane.App/scripts/scan-strings.ps1`，确认代码里没有漏进资源的中文字面量。

## 9. 测试

- 能力宿主本身的行为（启停顺序、失败隔离、依赖）已经由 `tests/Pane.App.Tests/ModuleTests.cs` 用假的 `ICapabilityModule` 覆盖，一般不用再测。
- 服务逻辑写成不依赖界面的类，加一个控制台测试项目，或加进最接近的现有项目，对照 `tests/Pane.Words.Tests`。测试用自己构造的假数据，不读写真实剪贴板、不注册热键、不装钩子。
- 运行方法见 [从源码构建 · 运行测试](building.md#运行测试)。

## 提交前自查

- [ ] 在「能力」页反复启用、停用，不用重启就生效；停用后热键、钩子、窗口都释放了
- [ ] 指向它的入口在它停用时都不出现，或提示「未启用」
- [ ] `PANE_DEMO=1` 下界面用的是假数据，能正常打开
- [ ] `build.ps1 -Mode aot` 编译通过，并在 AOT 版里实际用过一遍
- [ ] 浅色、深色主题都看过；简体、繁体界面都看过
- [ ] 相关测试通过，`scan-strings.ps1` 没有新命中
- [ ] PR 说明里写清这项能力做什么、默认是否启用、和哪些能力联动；新增 NuGet 依赖要说明理由

社区贡献的能力合并时，维护者会在它的 `ModuleInfo` 上标 `ModuleSource.Community` 和作者的 GitHub 用户名。
