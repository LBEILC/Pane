using Microsoft.Win32;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Services.Agent;
using Pane.Services.Setup;
using Pane.Settings;

// PANE-102：命令行入口的安装、更新、回滚、卸载与用户 PATH（任务 200 3.5、12.2 第 3d 项）。
// 全部在隔离目录里做：假 PATH 是 <根>\user-path.json，不碰真实注册表和快捷方式。
internal static class AgentSetupTests
{
    public static async Task<int> Run(PaneSettings defaults)
    {
        int count = 0;
        void Check(bool ok, string message) { count++; if (!ok) throw new Exception("102: " + message); }
        string root = Path.Combine(Path.GetTempPath(), "Pane-018-agent-" + Guid.NewGuid().ToString("N"));
        var paths = SetupPaths.Isolated(root) with { Root = Path.Combine(root, "install", "Pane") };
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "bin", "skill"));
        foreach (string fake in new[] { "menu", "desktop", "Pane-018-fresh/menu", "Pane-018-fresh/desktop" }) Directory.CreateDirectory(Path.Combine(root, fake));
        File.WriteAllText(Path.Combine(source, "Pane.App.exe"), "app");
        File.WriteAllText(Path.Combine(source, "Uninstall Pane.exe"), "uninstaller");
        void Payload(string entry, string skill)
        {
            File.WriteAllText(Path.Combine(source, "bin", "pane.exe"), entry);
            File.WriteAllText(Path.Combine(source, "bin", "skill", "SKILL.md"), skill);
        }
        string Bin(params string[] parts) => Path.Combine(new[] { paths.Bin }.Concat(parts).ToArray());
        var userPath = new FileUserPath(root);
        var processes = new Processes();
        Task Install(string version, ISetupIntegration integration) =>
            new SetupService(paths, source, version, integration, processes).InstallAsync(new(false, false, paths.Root), new Progress());
        try
        {
            Check(LaunchArguments.Parse(["--background"]) == LaunchCommand.Background, "--background 是后台拉起");
            Check(AgentRelease.Released, "已放出：安装默认写 PATH");

            // 新装、不写 PATH：bin 落位，app\bin 保留作增量更新基线，PATH 不动。
            Payload("entry-1", "skill-1");
            await Install("0.1.1", new SetupIntegration(paths, defaults, root, writePath: false));
            Check(File.ReadAllText(Bin("pane.exe")) == "entry-1" && File.ReadAllText(Bin("skill", "SKILL.md")) == "skill-1", "新装：<安装目录>\\bin 有 pane.exe 和 skill");
            Check(File.Exists(Path.Combine(paths.App, "bin", "pane.exe")), "app\\bin 保留");
            Check(!File.Exists(userPath.File) && userPath.Broadcasts == 0, "关着时安装不写 PATH");

            // 写 PATH：追加在末尾，保留原值（不展开 %USERPROFILE%）、值类型和其余项，广播一次。
            const string before = @"%USERPROFILE%\tools;C:\Users\你\bin";
            userPath.Write(new(true, before, RegistryValueKind.ExpandString));
            var writing = new SetupIntegration(paths, defaults, root, null, userPath);   // 默认就写（已放出）
            Payload("entry-2", "skill-2");
            await Install("0.1.2", writing);
            Check(userPath.Read() == new UserPathValue(true, before + ";" + paths.Bin, RegistryValueKind.ExpandString), "PATH 追加 bin，保留原值和类型");
            Check(userPath.Broadcasts == 1 && !writing.PathBlocked, "写入后广播一次");
            Check(File.ReadAllText(Bin("pane.exe")) == "entry-2" && File.ReadAllText(Bin("skill", "SKILL.md")) == "skill-2", "更新：入口和 skill 换成新版");

            // 已有等价项（大小写、外层引号、末尾 \ 不同）不重复写。
            string equivalent = "\"" + paths.Bin.ToUpperInvariant() + "\\\"";
            userPath.Write(new(true, @"D:\工具;" + equivalent, RegistryValueKind.String));
            await Install("0.1.3", writing);
            Check(userPath.Read() == new UserPathValue(true, @"D:\工具;" + equivalent, RegistryValueKind.String) && userPath.Broadcasts == 1, "等价项不重复写、不广播");
            userPath.Write(UserPathValue.Missing);
            await Install("0.1.3", writing);
            Check(userPath.Read() == new UserPathValue(true, paths.Bin, RegistryValueKind.ExpandString), "原来没有 PATH 时新建为 REG_EXPAND_SZ");

            // 旧入口正被一次阻塞中的调用占用（运行中的 exe 只允许改名、共享删除）：更新照样成功。
            Payload("entry-4", "skill-4");
            using (var busy = new FileStream(Bin("pane.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                await Install("0.1.4", writing);
                Check(File.ReadAllText(Bin("pane.exe")) == "entry-4", "旧入口被占用时更新照样成功");
            }
            SetupEntryDeploy.CleanupOld(paths.Bin);
            Check(Directory.GetFiles(paths.Bin, "pane.exe*.old").Length == 0, "旧入口释放后清理掉");

            // 安装失败回滚：PATH 和 bin 都回到安装前。
            userPath.Write(new(true, @"C:\Users\你\bin", RegistryValueKind.ExpandString));
            int broadcasts = userPath.Broadcasts;
            Payload("entry-5", "skill-5");
            try { await Install("0.1.5", new FailingIntegration(writing)); throw new Exception("应失败"); }
            catch (SetupException) { }
            Check(userPath.Read() == new UserPathValue(true, @"C:\Users\你\bin", RegistryValueKind.ExpandString), "失败回滚还原 PATH");
            Check(userPath.Broadcasts == broadcasts + 2, "写入和还原各广播一次");
            Check(File.ReadAllText(Bin("pane.exe")) == "entry-4" && File.ReadAllText(Bin("skill", "SKILL.md")) == "skill-4"
                && Directory.GetFiles(paths.Bin, "pane.exe*.old").Length == 0, "失败回滚还原入口");

            // 新装失败：回滚后不留 bin。
            string freshRoot = Path.Combine(root, "Pane-018-fresh");
            var fresh = SetupPaths.Isolated(freshRoot) with { Root = Path.Combine(freshRoot, "install", "Pane") };
            try
            {
                await new SetupService(fresh, source, "0.1.5", new FailingIntegration(new SetupIntegration(fresh, defaults, freshRoot)), processes)
                    .InstallAsync(new(false, false, fresh.Root), new Progress());
                throw new Exception("应失败");
            }
            catch (SetupException) { }
            Check(!Directory.Exists(fresh.Bin), "新装失败不留 bin");

            // PATH 写入被拦：安装照常完成，标出 PathBlocked。
            var denied = new SetupIntegration(paths, defaults, root, null, new DeniedPath(), writePath: true);
            var deniedService = new SetupService(paths, source, "0.1.6", denied, processes);
            await deniedService.InstallAsync(new(false, false, paths.Root), new Progress());
            Check(((ISetupService)deniedService).PathBlocked && File.ReadAllText(Bin("pane.exe")) == "entry-5", "PATH 被拦时安装照常完成并经契约标出（完成页据此提示）");

            // 卸载：不受放出开关控制，只删 PATH 里等于 bin 的那一项，删掉 bin。
            userPath.Write(new(true, @"C:\Users\你\bin;" + paths.Bin + @"\;D:\工具", RegistryValueKind.ExpandString));
            await new SetupService(paths, source, "0.1.6", new SetupIntegration(paths, defaults, root, null, userPath), processes).UninstallAsync(true, new Progress());
            Check(userPath.Read() == new UserPathValue(true, @"C:\Users\你\bin;D:\工具", RegistryValueKind.ExpandString), "卸载只删这一项");
            Check(!Directory.Exists(paths.Bin) && !File.Exists(paths.Exe), "卸载删掉 bin");
            Check(UserPathEdit.Remove(new(true, paths.Bin, RegistryValueKind.String), paths.Bin) == UserPathValue.Missing, "删完为空时删掉这个值");
            Check(UserPathEdit.Remove(new(true, @"C:\a;;C:\b", RegistryValueKind.String), paths.Bin) == null, "没有这一项不写");
        }
        finally { TestTemp.Delete(root, "Pane-018-agent-"); }
        Console.WriteLine($"PASS agent setup assertions={count}; realRegistry=0; realPath=0");
        return count;
    }

    sealed class Processes : ISetupProcesses
    {
        public bool Running => false;
        public void SetPaths(SetupPaths paths) { }
        public void Stop() { }
        public void Launch(bool background = false) { }
    }
    sealed class Progress : IProgress<SetupProgress> { public void Report(SetupProgress value) { } }
    sealed class DeniedPath : IUserPath
    {
        public UserPathValue Read() => UserPathValue.Missing;
        public void Write(UserPathValue value) => throw new UnauthorizedAccessException("拒绝访问");
        public void Broadcast() { }
    }
    sealed class FailingIntegration(ISetupIntegration inner) : ISetupIntegration
    {
        public string? InstalledVersion => inner.InstalledVersion;
        public string? InstallLocation => inner.InstallLocation;
        public void SetPaths(SetupPaths paths) => inner.SetPaths(paths);
        public bool StartWithWindows => inner.StartWithWindows;
        public object Capture() => inner.Capture();
        public void Restore(object state) => inner.Restore(state);
        public bool Apply(string version, long bytes, SetupOptions options) { inner.Apply(version, bytes, options); throw new IOException("登记写入后失败"); }
        public void Remove() => inner.Remove();
    }
}
