using System.Text;
using Pane.Contracts;
using Pane.Localization;
using Pane.Cli;
using Pane.Services.Agent;

// PANE-102 测试入口。
//   Pane.Agent.Tests.exe [--entry <pane.exe>] [--update-snapshots]
// 不带 --entry 只跑进程内的契约快照与解析测试；带上时再跑真实入口的管道、拉起测试。
// 用 --background 且设了 PANE_FAKE_LOG 启动时，本程序扮演「被拉起的 Pane」（见 FakePane）。
internal static partial class Program
{
    static int checks;
    internal static void Check(bool ok, string name) { checks++; if (!ok) throw new Exception("PANE-102: " + name); }

    static async Task<int> Main(string[] args)
    {
        if (args is ["--background"] && Environment.GetEnvironmentVariable("PANE_FAKE_LOG") is { Length: > 0 } log)
            return await FakePane.Run(log);
        // PANE-107：被 pane secret run 拉起时扮演子程序（见 RunTests.Child）。
        if (args is ["--child", ..]) return RunTests.Child(args[1..]);
        Console.OutputEncoding = Encoding.UTF8;
        int index = Array.IndexOf(args, "--entry");
        string? entry = index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
        bool update = args.Contains("--update-snapshots");
        using var temporary = TestTemp.EnvironmentScope.Enter("Pane-Agent-");
        try
        {
            Contract.Run(update);
            Parsing();
            CallLogTests.RunUnit();
            await ClipCommandTests.RunAll(entry);
            SecretTests.Run();
            RunTests.RunUnit();
            await ConfirmTests.RunUnit();
            await MemoTests.RunUnitAsync();
            if (entry != null)
            {
                Check(File.Exists(entry), "入口存在");
                await PipeTests.Run(entry);
                await CallLogTests.RunEndToEnd(entry);
                await RunTests.RunEndToEnd(entry);
                await ConfirmTests.RunEndToEnd(entry);
                await MemoTests.RunEndToEndAsync(entry);
                await LaunchTests.Run(entry);
            }
            Console.WriteLine($"PASS agent assertions={checks}");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    internal static AgentOutcome Call(AgentService service, params string[] argv) => CallWithStdin(service, null, argv);
    internal static AgentOutcome CallWithStdin(AgentService service, string? stdin, params string[] argv)
    {
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, @"C:\Users\你\project", "2.1.0", 4120, stdin, null);
        return service.HandleAsync(new AgentConnection(request, null, (_, _) => Task.CompletedTask), default).GetAwaiter().GetResult();
    }

    static void Parsing()
    {
        Strings.Initialize("zh-Hans");
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: false);
        string guide = Call(service, "guide").Response.Stdout!;
        foreach (var alias in new[] { "help", "--help", "-h" })
            Check(Call(service, alias).Response.Stdout == guide, "帮助别名等同 guide：" + alias);
        Check(Call(service, "--pretty", "--version").Response.Exit == 0, "--pretty 在命令前也认");
        Check(Call(service, "guide", "--pretty").Response.Stdout == guide, "guide 的 Markdown 不受 --pretty 影响");
        Check(!guide.Contains("{{") && guide.Contains("### pane capabilities") && guide.Contains("### pane --version"), "命令一览由命令表生成，只列可用的");
        string listing = guide[guide.IndexOf("## 命令一览", StringComparison.Ordinal)..guide.IndexOf("## 常见流程", StringComparison.Ordinal)];
        string expectedBasicListing = "## 命令一览\n\n"
            + AgentBasics.FormatCommand(AgentCommands.All.First(c => c.Tool == "capabilities")) + "\n\n"
            + AgentBasics.FormatCommand(AgentCommands.All.First(c => c.Tool == "version")) + "\n\n";
        Check(listing == expectedBasicListing, "阶段一骨架里不可用的命令不进命令一览");
        // 停用时：业务命令一律 capability_disabled；原始输出命令的错误写标准错误、标准输出为空。
        foreach (var command in AgentCommands.All.Where(c => !c.Basic))
        {
            var outcome = Call(service, command.Name.Split(' '));
            bool raw = command.Tool is "secret_get" or "secret_run";
            Check(outcome.Response.Exit == 4 && outcome.Result == "capability_disabled", "停用回 capability_disabled：" + command.Name);
            Check(raw ? outcome.Response.Stdout == null && outcome.Response.Stderr!.Contains("capability_disabled")
                      : outcome.Response.Stderr == null && outcome.Response.Stdout!.Contains("capability_disabled"), "错误写到对的流：" + command.Name);
        }
        // 启用后：登记了处理的命令才可用，未实现的回 not_available（退出码 4）。
        service.SetEnabled(true);
        foreach (var command in AgentCommands.All.Where(c => !c.Basic))
            Check(Call(service, command.Name.Split(' ')).Result == "not_available", "未实现回 not_available：" + command.Name);
        Check(Call(service, "capabilities").Response.Stdout!.Contains("\"commands\":[\"guide\",\"capabilities\",\"version\"]"), "骨架阶段 commands 只有三条");
        // 后续任务的接入点：登记处理与能力项后进 commands 和 guide；所需能力模块停用时报 module_disabled。
        bool clipboard = true;
        var wired = new AgentService("2.1.0", id => id != ModuleIds.Clipboard || clipboard, () => false, enabled: true);
        wired.Provide(AgentCommands.ClipboardRead);
        wired.Register("clip_list", (invocation, _) => Task.FromResult(invocation.Ok(w => w.WriteNumber("n", 1))));
        Check(Call(wired, "clip", "list").Response.Stdout == "{\"ok\":true,\"result\":{\"n\":1}}\n", "登记的处理被调用");
        string wiredGuide = Call(wired, "guide").Response.Stdout!;
        string clipListBlock = AgentBasics.FormatCommand(AgentCommands.All.First(c => c.Tool == "clip_list"));
        Check(Call(wired, "capabilities").Response.Stdout!.Contains("\"clip_list\"")
            && wiredGuide.Contains("## 命令一览\n\n" + clipListBlock + "\n\n### pane capabilities"), "登记后进 commands 与 guide");
        // 命令表简繁完整性：全部 17 条命令（含阶段二 memo 五条与 secret test）都有用法、说明、参数说明和示例。
        foreach (bool traditional in new[] { false, true })
        {
            Strings.Initialize(traditional ? "zh-Hant" : "zh-Hans");
            string fullGuide = AgentBasics.GuideText(traditional, AgentCommands.All);
            foreach (var command in AgentCommands.All)
            {
                Check(!string.IsNullOrWhiteSpace(command.Usage()), "用法非空：" + command.Name);
                Check(!string.IsNullOrWhiteSpace(command.Summary()), "说明非空：" + command.Name);
                Check(!string.IsNullOrWhiteSpace(command.Example()), "示例非空：" + command.Name);
                foreach (var param in command.Params)
                {
                    Check(!string.IsNullOrWhiteSpace(param.Syntax()), "参数名非空：" + command.Name);
                    Check(!string.IsNullOrWhiteSpace(param.Description()), "参数说明非空：" + command.Name + " " + param.Syntax());
                }
                if (command.Tool != "guide")
                {
                    string block = AgentBasics.FormatCommand(command);
                    Check(fullGuide.Contains(block), "全量 guide 包含命令块：" + command.Name);
                    Check(block.Contains(traditional ? "- 範例：`" : "- 示例：`"), "命令块含示例行：" + command.Name);
                }
            }
            if (traditional)
            {
                string hantListing = fullGuide[fullGuide.IndexOf("## 命令一覽", StringComparison.Ordinal)..fullGuide.IndexOf("## 常見流程", StringComparison.Ordinal)];
                Check(!hantListing.Contains("示例：") && !hantListing.Contains("剪贴板") && !hantListing.Contains("密钥") && !hantListing.Contains("备忘录"),
                    "繁体命令一览不含简体残余");
            }
        }
        Strings.Initialize("zh-Hans");
        clipboard = false;
        var off = Call(wired, "clip", "list");
        Check(off.Result == "module_disabled" && off.Response.Stdout!.Contains("剪贴板未启用"), "剪贴板停用报 module_disabled");
        Check(Call(wired, "clip", "search").Result == "not_available", "同一能力项下没登记处理的命令仍是 not_available");
        // 退出码表与错误码一一对应。
        foreach (var code in AgentOutput.Codes) Check(AgentErrors.ExitCodes.ContainsKey(code), "错误码有退出码：" + code);
        foreach (var code in EntryText.Codes) Check(AgentErrors.ExitCodes.ContainsKey(code), "入口错误码有退出码：" + code);
        Check(AgentErrors.ExitCodes.Keys.All(code => AgentOutput.Codes.Contains(code) || EntryText.Codes.Contains(code) || code is "stdin_unavailable"),
            "每个错误码都有一侧负责写文案");
        // 调用方归类（3.3）：程序名优先，其次脚本宿主的入口脚本包名，再次最近的壳；不按整条命令行子串匹配。
        Check(CallerInspector.Classify(["bash.exe", "node.exe", "claude.exe"], new Dictionary<int, string>()) == "claude.exe", "已知 Agent 程序名优先");
        Check(CallerInspector.Classify(["cmd.exe", "node.exe", "WindowsTerminal.exe"], new Dictionary<int, string> { [1] = @"C:\Users\你\AppData\Roaming\npm\node_modules\@openai\codex\bin\codex.js" }) == "@openai/codex", "脚本宿主按入口脚本包名");
        Check(CallerInspector.Classify(["python.exe", "pwsh.exe"], new Dictionary<int, string> { [0] = @"D:\claude-code\app.py" }) == "pwsh.exe", "目录名像 Agent 不误判");
        Check(CallerInspector.Classify(["foo.exe", "bar.exe"], new Dictionary<int, string>()) == "foo.exe", "都不认识取第一项");
        Check(CallerInspector.EntryScript("\"C:\\node\\node.exe\" --no-warnings C:\\x\\cli.js --flag") == @"C:\x\cli.js", "入口脚本跳过选项");
        // 入口的环境变量过滤与主程序查找（3.4）。
        Check(PaneLauncher.Dropped("PANE_VERIFY") && PaneLauncher.Dropped("pane_observe") && PaneLauncher.Dropped("PANE_DESIGN_ACCOUNT") && PaneLauncher.Dropped("PANE_DEMO"), "去掉演示和诊断变量");
        Check(!PaneLauncher.Dropped("PANE_INSTANCE") && !PaneLauncher.Dropped("PANE_DATA_DIR"), "保留实例与数据目录");
        string root = Directory.CreateTempSubdirectory("pane102-find-").FullName;
        try
        {
            string installed = Path.Combine(root, "Pane"), bin = Path.Combine(installed, "bin"), app = Path.Combine(installed, "app");
            Directory.CreateDirectory(bin); Directory.CreateDirectory(app);
            string? saved = Environment.GetEnvironmentVariable("PANE_APP_EXE");
            Environment.SetEnvironmentVariable("PANE_APP_EXE", null);
            try
            {
                Check(PaneLauncher.Find(bin, () => null) == null, "都找不到返回 null");
                File.WriteAllText(Path.Combine(installed, "Pane.App.exe"), "");
                Check(PaneLauncher.Find(bin, () => null) == Path.Combine(installed, "Pane.App.exe"), "便携版 ..\\Pane.App.exe");
                File.WriteAllText(Path.Combine(app, "Pane.App.exe"), "");
                Check(PaneLauncher.Find(bin, () => null) == Path.Combine(app, "Pane.App.exe"), "安装版 ..\\app\\Pane.App.exe 优先于便携版");
                File.WriteAllText(Path.Combine(bin, "Pane.App.exe"), "");
                Check(PaneLauncher.Find(bin, () => null) == Path.Combine(bin, "Pane.App.exe"), "同目录（开发目录）最先");
                string other = Path.Combine(root, "elsewhere");
                Directory.CreateDirectory(Path.Combine(other, "app")); File.WriteAllText(Path.Combine(other, "app", "Pane.App.exe"), "");
                Check(PaneLauncher.Find(Path.Combine(root, "none"), () => other) == Path.Combine(other, "app", "Pane.App.exe"), "卸载登记的安装位置兜底");
                Environment.SetEnvironmentVariable("PANE_APP_EXE", Path.Combine(root, "missing.exe"));
                Check(PaneLauncher.Find(bin, () => other) == null, "PANE_APP_EXE 设了就只用它");
            }
            finally { Environment.SetEnvironmentVariable("PANE_APP_EXE", saved); }
        }
        finally { Directory.Delete(root, true); }
        Check(EntryText.Traditional(0x0404) && EntryText.Traditional(0x0C04) && EntryText.Traditional(0x1404) && !EntryText.Traditional(0x0804) && !EntryText.Traditional(0x0409), "入口按系统界面语言选简繁");
        Check(AgentWire.InstanceKey(true, null, "user") != AgentWire.InstanceKey(false, null, "user") && AgentWire.InstanceKey(true, "a", "user") != AgentWire.InstanceKey(true, "b", "user"), "实例键区分正式版、开发版和测试实例");
        Check(AgentWire.InstanceKey(true, null, "user").Length == 24 && AgentWire.PipeName("K") == "Pane-agent-K", "管道名口径");
        Console.WriteLine($"PASS parsing assertions={checks}");
    }
}
