using System.Text;
using Pane.Contracts;
using Pane.Localization;
using Pane.Cli;
using Pane.Services.Agent;
using Pane.Services.Clipboard;
using Pane.Settings;

// 契约快照（任务 200 12.4）：每条命令的成功输出、每个错误码的输出和退出码，固定成样本比对。
// 这是以后包 MCP 的依据：改动要升 api 或只做新增。有意改动时用 --update-snapshots 重写样本，并在提交里说明。
internal static class Contract
{
    static string SnapshotPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pane.Agent.Tests.csproj"))) return Path.Combine(directory.FullName, "contract.snapshot.txt");
        throw new FileNotFoundException("找不到 Pane.Agent.Tests.csproj");
    }

    static void Add(StringBuilder text, AgentService service, params string[] argv)
    {
        var outcome = Program.Call(service, argv);
        text.Append("$ pane ").Append(string.Join(' ', argv)).Append('\n');
        text.Append("exit=").Append(outcome.Response.Exit).Append(" result=").Append(outcome.Result).Append('\n');
        if (outcome.Response.Stdout != null) text.Append("[stdout]\n").Append(outcome.Response.Stdout);
        if (outcome.Response.Stderr != null) text.Append("[stderr]\n").Append(outcome.Response.Stderr);
        text.Append('\n');
    }

    public static string Render()
    {
        var text = new StringBuilder();
        text.Append("# PANE-102 契约快照（api ").Append(AgentWire.Api).Append("）。由 tests/Pane.Agent.Tests 生成，不要手改。\n\n");
        Strings.Initialize("zh-Hans");
        text.Append("## 能力停用\n\n");
        var disabled = new AgentService("2.1.0", _ => true, () => false, enabled: false);
        foreach (var argv in new string[][] { ["--version"], ["--version", "--pretty"], ["capabilities"], ["capabilities", "--pretty"], ["guide"], ["guide", "--json"] })
            Add(text, disabled, argv);
        foreach (var command in AgentCommands.All.Where(c => !c.Basic)) Add(text, disabled, command.Name.Split(' '));
        text.Append("## 用法错误\n\n");
        foreach (var argv in new string[][] { [], ["foo"], ["clip"], ["clip", "foo"], ["capabilities", "--foo"], ["--version", "extra"], ["guide", "--json", "--pretty", "x"] })
            Add(text, disabled, argv);
        text.Append("## 能力启用（阶段一骨架：业务命令尚未接通）\n\n");
        var enabled = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        Add(text, enabled, "capabilities");
        foreach (var command in AgentCommands.All.Where(c => !c.Basic)) Add(text, enabled, command.Name.Split(' '));
        text.Append("## 能力项已接通但剪贴板能力停用\n\n");
        var moduleOff = new AgentService("2.1.0", id => id != ModuleIds.Clipboard, () => false, enabled: true);
        moduleOff.Provide(AgentCommands.ClipboardRead);
        moduleOff.Register("clip_list", (invocation, _) => Task.FromResult(invocation.Ok(_ => { })));
        Add(text, moduleOff, "capabilities");
        Add(text, moduleOff, "clip", "list");
        AppendClipContract(text);
        SecretTests.Snapshot(text, Add);
        RunTests.Snapshot(text);
        ConfirmTests.Snapshot(text);
        MemoTests.Snapshot(text, Add);
        text.Append("## 错误码（Pane 一侧，简体）\n\n");
        foreach (var code in AgentOutput.Codes)
            text.Append(code).Append(" exit=").Append(AgentErrors.ExitCode(code)).Append('\n').Append(AgentOutput.Error(code, false, null, "{a}", "{b}"));
        text.Append("\n## 错误码（入口一侧，简体）\n\n");
        foreach (var code in EntryText.Codes)
            text.Append(code).Append(" exit=").Append(AgentErrors.ExitCode(code)).Append('\n').Append(EntryText.Error(code, false, null, false, "{a}", "{b}"));
        text.Append("\n## 繁体\n\n");
        Strings.Initialize("zh-Hant");
        var hant = new AgentService("2.1.0", _ => true, () => true, enabled: false);
        Add(text, hant, "guide");
        foreach (var code in AgentOutput.Codes) text.Append(AgentOutput.Error(code, false, null, "{a}", "{b}"));
        foreach (var code in EntryText.Codes) text.Append(EntryText.Error(code, false, null, true, "{a}", "{b}"));
        Strings.Initialize("zh-Hans");
        text.Append("\n## 退出码\n\n");
        foreach (var (code, exit) in AgentErrors.ExitCodes.OrderBy(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal))
            text.Append(code).Append('=').Append(exit).Append('\n');
        return text.ToString();
    }

    static void AppendClipContract(StringBuilder text)
    {
        text.Append("## 剪贴板命令（PANE-104）\n\n");
        string root = Directory.CreateTempSubdirectory("pane104-snap-").FullName;
        try
        {
            var clock = new ClipCommandTests.TestClock(new DateTimeOffset(2026, 12, 17, 10, 35, 0, TimeSpan.FromHours(8)));
            var store = ClipCommandTests.CreateStore(Path.Combine(root, "data"));
            using var history = new ClipboardHistory(store, new ClipCommandTests.FakeSource(), new ClipCommandTests.FakeWriter(), new ClipCommandTests.FakeImages());
            history.CloudLink.Time = clock;
            history.CloudLink.DeviceName = id => id == "dev-2" ? "书房台式机" : null;
            history.Ready.GetAwaiter().GetResult();

            string imgPath = Path.Combine(root, "orig.png");
            string thumbPath = Path.Combine(root, "remote.thumb.png");
            File.WriteAllBytes(imgPath, ClipCommandTests.CreateSolidPng(4, 4, 10, 20, 30));
            File.WriteAllBytes(thumbPath, ClipCommandTests.CreateSolidPng(2, 2, 40, 50, 60));

            const string idText = "3f1c8a00000000000000000000000001";
            const string idSens = "9a0e3c00000000000000000000000002";
            const string idImg = "77c20000000000000000000000000003";
            const string idRemoteImg = "77c20000000000000000000000000004";
            const string idRemoteFiles = "88d30000000000000000000000000005";

            string fakeKey = "sk-proj-SnapshotFakeKey0123456789ab12";
            var sens = SensitiveDetector.Evaluate(ClipKind.Text, fakeKey, ClipSourceMarkers.None, null, true);
            var normalSens = new ClipSensitivity(false, "", "", [], [], null, SensitiveDetector.CurrentVersion);

            history.SeedEntriesForTest([
                new StoredClip(new ClipEntry(idText, ClipKind.Text, "会议改到周四下午三点", null, null, null, null, "微信", null,
                    new DateTimeOffset(2026, 12, 17, 10, 32, 5, TimeSpan.FromHours(8)), false) { WindowTitle = "文件传输助手", Sensitivity = normalSens }, "fp1"),
                new StoredClip(new ClipEntry(idSens, ClipKind.Text, fakeKey, null, null, null, null, "Microsoft Edge", null,
                    new DateTimeOffset(2026, 12, 17, 10, 30, 41, TimeSpan.FromHours(8)), false) { WindowTitle = "API keys - OpenAI Platform", Sensitivity = sens }, "fp2"),
                new StoredClip(new ClipEntry(idImg, ClipKind.Image, null, null, new ClipPicture(thumbPath), 4, 4, "截图", null,
                    new DateTimeOffset(2026, 12, 17, 10, 33, 0, TimeSpan.FromHours(8)), false, imgPath) { Sensitivity = normalSens }, "fp3"),
                new StoredClip(new ClipEntry(idRemoteImg, ClipKind.Image, null, null, new ClipPicture(thumbPath), 800, 600, "微信", null,
                    new DateTimeOffset(2026, 12, 17, 10, 31, 0, TimeSpan.FromHours(8)), false) { Original = ClipOriginal.Remote, Sensitivity = normalSens },
                    "fp4", Replica: new ClipReplica("owner", "r4", "dev-2", 1, 0, 0)),
                new StoredClip(new ClipEntry(idRemoteFiles, ClipKind.Files, null, [@"D:\项目\已下载.txt"], null, null, null, "资源管理器", null,
                    new DateTimeOffset(2026, 12, 17, 10, 34, 0, TimeSpan.FromHours(8)), true)
                {
                    Tags = ["工作"],
                    Sensitivity = normalSens,
                    FileItems =
                    [
                        new ClipFileItem("f111111111111111111111", "v111111111111111111111", "已下载.txt", 1024, "AA") { State = ClipFileState.Ready, LocalPath = @"D:\项目\已下载.txt" },
                        new ClipFileItem("f222222222222222222222", "v222222222222222222222", "视频.mp4", 52428800, "BB") { State = ClipFileState.Remote }
                    ]
                }, "fp5", Replica: new ClipReplica("owner", "r5", "dev-2", 1, 0, 0)),
            ]);

            string tempAgentDir = Path.Combine(root, "Pane-agent");
            using var cache = new AgentImageCache(tempAgentDir, clock, suffixFactory: () => "k3f9");
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache, clock).Register(service);

            var section = new StringBuilder();
            Add(section, service, "capabilities");
            Add(section, service, "clip", "list", "--limit", "2");
            string cursor = AgentClipCommands.EncodeCursor(new DateTimeOffset(2026, 12, 17, 10, 33, 0, TimeSpan.FromHours(8)), idImg);
            Add(section, service, "clip", "list", "--limit", "3", "--cursor", cursor);
            Add(section, service, "clip", "search", "会议");
            Add(section, service, "clip", "search", "sk-proj");
            Add(section, service, "clip", "search", "Edge");
            Add(section, service, "clip", "read", idText);
            Add(section, service, "clip", "read", idText, "--start", "2", "--max-chars", "4");
            Add(section, service, "clip", "read", idSens);
            Add(section, service, "clip", "read", idImg);
            Add(section, service, "clip", "read", idRemoteImg);
            Add(section, service, "clip", "read", idRemoteImg, "--thumbnail");
            Add(section, service, "clip", "read", idRemoteFiles);
            Add(section, service, "clip", "read", "missing-id");
            Add(section, service, "clip", "search");
            Add(section, service, "clip", "list", "--type", "bad");
            Add(section, service, "clip", "list", "--limit", "0");
            Add(section, service, "clip", "read", idRemoteImg, "--fetch", "--thumbnail");

            // 脱敏本机临时目录路径，保证快照不含本机隐私且跨机器一致。
            string escapedDir = tempAgentDir.Replace("\\", "\\\\");
            section.Replace(escapedDir, @"C:\\Users\\你\\AppData\\Local\\Temp\\Pane-agent");
            text.Append(section);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    public static void Run(bool update)
    {
        string path = SnapshotPath();
        string actual = Render();
        if (update || !File.Exists(path))
        {
            File.WriteAllText(path, actual, new UTF8Encoding(false));
            Console.WriteLine("snapshot written: " + Path.GetFileName(path));
        }
        string expected = File.ReadAllText(path).Replace("\r\n", "\n");
        if (expected != actual)
        {
            var a = expected.Split('\n'); var b = actual.Split('\n');
            int line = 0; while (line < Math.Min(a.Length, b.Length) && a[line] == b[line]) line++;
            throw new Exception($"契约快照不一致（第 {line + 1} 行）：\n期望：{(line < a.Length ? a[line] : "<结束>")}\n实际：{(line < b.Length ? b[line] : "<结束>")}");
        }
        Program.Check(true, "契约快照一致");
        int commands = AgentCommands.All.Length;
        Console.WriteLine($"PASS contract snapshot commands={commands} paneCodes={AgentOutput.Codes.Length} entryCodes={EntryText.Codes.Count()}");
    }
}
