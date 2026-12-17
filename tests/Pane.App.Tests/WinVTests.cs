using Pane.Contracts;
using Pane.Localization;
using Pane.Services.WinV;
using Pane.Services.Setup;
using Pane.Settings;
using System.Text.Json;

internal static class WinVTests
{
    public static async Task<int> Run()
    {
        int count = 0;
        void Check(bool ok, string name) { count++; if (!ok) throw new Exception("030: " + name); }
        string root = Path.Combine(Path.GetTempPath(), "Pane-018-030-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestRegistrationDuringRestart(root, Check);
            foreach (var original in new[] { new RegistryValue(), new(true, ""), new(true, "EX"), new(true, "EV"), new(true, "v") })
            {
                string dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
                var registry = new FakeRegistry { Hotkeys = original };
                var explorer = new FakeExplorer(); var key = new FakeHotkey();
                var service = new WinVReplacement(dir, registry, explorer, key);
                int events = 0; service.Changed += (_, _) => events++;
                registry.BeforeWrite = () => Check(File.Exists(Path.Combine(dir, "winv-original.json")), "写系统前备份存在");
                await service.InitializeAsync();
                Check(service.State == WinVState.Off && registry.Writes == 0 && key.Calls == 0, "默认关闭无副作用");
                await service.EnableAsync(false, default);
                Check(service.State == WinVState.Pending && explorer.Restarts == 0 && key.Calls == 0, "下次登录不注册不重启");
                Check(registry.Hotkeys.Text!.Contains('V', StringComparison.OrdinalIgnoreCase), "追加 V 或保留已有 V");
                await service.SetSystemHistoryDisabledAsync(true, default);
                Check(service.SystemHistoryDisabled && registry.History == new RegistryValue(true, Number: 0), "只关闭历史");
                var keys = registry.Hotkeys;
                await service.SetSystemHistoryDisabledAsync(false, default);
                Check(!service.SystemHistoryDisabled && !registry.History.Exists && registry.Hotkeys == keys, "只恢复历史不改热键");
                await service.DisableAsync(false, default);
                Check(service.State == WinVState.Off && registry.Hotkeys == original && !registry.History.Exists, "未生效关闭直接 Off 且原样恢复");
                Check(events == 5, "变更事件");
                key.Result = true;
                await service.EnableAsync(true, default);
                Check(service.State == WinVState.On && explorer.Restarts == 1, "注册成功才 On");
                registry.History = new(true, Number: 1);
                await service.SetSystemHistoryDisabledAsync(true, default);
                await service.DisableAsync(false, default);
                Check(service.State == WinVState.RestorePending && !key.Enabled && registry.Hotkeys == original && registry.History.Number == 1, "生效后关闭并恢复历史");
                var resumed = new WinVReplacement(dir, registry, explorer, key);
                await resumed.InitializeAsync();
                Check(resumed.State == WinVState.RestorePending, "同一桌面启动保留恢复等待");
                explorer.Identity = "login-2";
                resumed = new(dir, registry, explorer, key); await resumed.InitializeAsync();
                Check(resumed.State == WinVState.Off, "登录后恢复 Off");
            }
            {
                var registry = new FakeRegistry { Hotkeys = new(true, "EX") };
                var explorer = new FakeExplorer(); var key = new FakeHotkey(); string dir = Path.Combine(root, "conflict");
                var service = new WinVReplacement(dir, registry, explorer, key);
                await service.EnableAsync(true, default);
                Check(service.State == WinVState.Pending && service.Error != null, "注册冲突不误报成功");
                registry.Hotkeys = new(true, "EXVQ");
                await service.EnableAsync(false, default);
                Check(registry.Hotkeys.Text == "EXVQ", "重试保留用户新增字符");
                await service.DisableAsync(false, default);
                Check(registry.Hotkeys.Text == "EXQ" && service.State == WinVState.RestorePending, "注册冲突后关闭仍需恢复且保留其他字符");
                await service.DisableAsync(true, default);
                Check(service.State == WinVState.Off && service.Error == null, "恢复重试清错误");
                await service.EnableAsync(false, default);
                key.Result = true; explorer.Identity = "login";
                service = new(dir, registry, explorer, key); await service.InitializeAsync();
                Check(service.State == WinVState.On && key.Enabled, "启动按实际注册恢复 On");
                service.RegistrationChanged(false);
                Check(service.State == WinVState.Pending, "暂停热键不保留虚假 On");
                service.RegistrationChanged(true);
                Check(service.State == WinVState.On, "恢复注册更新 On");
                registry.Fail = true;
                await service.DisableAsync(false, default);
                Check(service.Error != null && !key.Enabled && File.Exists(Path.Combine(dir, "winv-original.json")), "恢复失败保留记录并释放热键");
                registry.Fail = false;
                await service.RestoreForUninstallAsync();
                Check(registry.Hotkeys.Text == "EXQ" && service.Error == null, "恢复失败后可重试");
            }
            {
                var registry = new FakeRegistry(); var explorer = new FakeExplorer { Fail = true }; var key = new FakeHotkey();
                string dir = Path.Combine(root, "failure"); var service = new WinVReplacement(dir, registry, explorer, key);
                await service.EnableAsync(true, default);
                Check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0, "重启失败不注册");
                var restartError = service.Error;
                service.RegistrationChanged(true);
                Check(service.State == WinVState.Pending && service.Error == restartError, "宿主注册成功仍保留重试入口和重启失败提示");
                await service.DisableAsync(false, default);
                Check(!registry.Hotkeys.Exists && service.State == WinVState.RestorePending, "重启失败可恢复");
                await service.SetSystemHistoryDisabledAsync(true, default);
                Check(service.Error != null && !registry.History.Exists, "未启用拒绝历史开关");
                File.WriteAllText(Path.Combine(dir, "winv-original.json"), "broken");
                service = new(dir, registry, explorer, key);
                await service.InitializeAsync();
                Check(service.Error != null, "损坏记录报告错误");
                try { await service.RestoreForUninstallAsync(); Check(false, "损坏备份应阻止卸载"); } catch (IOException) { Check(true, "损坏备份阻止卸载"); }
            }
            await TestExplorerRestart(root, Check);
            await TestRestartRetries(root, Check);
            await TestRegistrationOrder(root, Check);
            await TestRecoveryEvidence(root, Check);
            {
                string dir = Path.Combine(root, "crash"); Directory.CreateDirectory(dir);
                var journal = new WinVJournal { Version = 1, Enabled = true, HotkeysTouched = true, HistoryTouched = true,
                    Hotkeys = new(true, "Q"), History = new(true, Number: 0), Explorer = "previous-login" };
                string file = Path.Combine(dir, "winv-original.json");
                File.WriteAllText(file, JsonSerializer.Serialize(journal, WinVJson.Default.WinVJournal));
                var registry = new FakeRegistry { Hotkeys = journal.Hotkeys, History = journal.History };
                var key = new FakeHotkey(); var explorer = new FakeExplorer();
                var service = new WinVReplacement(dir, registry, explorer, key); await service.InitializeAsync();
                Check(service.State == WinVState.Pending && registry.Hotkeys.Text == "QV" && registry.History.Number == 0, "写前崩溃启动补完");
                Check(key.Calls == 1 && service.Error == Strings.Settings_WinV_Occupied, "启动首次注册失败报告占用");
                service.RegistrationChanged(true);
                Check(service.State == WinVState.On && service.Error == null, "宿主重新注册成功清除占用提示");
                await service.RestoreForUninstallAsync();
                Check(registry.Hotkeys.Text == "Q" && registry.History.Number == 0, "历史原来已关闭仍原样恢复");
                journal.Enabled = false; journal.Restoring = true; registry.Hotkeys = new(true, "QV");
                File.WriteAllText(file, JsonSerializer.Serialize(journal, WinVJson.Default.WinVJournal));
                service = new(dir, registry, explorer, key); await service.InitializeAsync();
                Check(registry.Hotkeys.Text == "Q" && service.State == WinVState.RestorePending, "跨登录补恢复不能提前 Off");
                explorer.Identity = "another-login";
                service = new(dir, registry, explorer, key); await service.InitializeAsync();
                Check(service.State == WinVState.Off, "补恢复后的下一次登录 Off");
                int writes = registry.Writes;
                using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
                try { await service.EnableAsync(true, cancellation.Token); Check(false, "应取消"); } catch (OperationCanceledException) { Check(true, "操作前取消"); }
                Check(registry.Writes == writes && explorer.Restarts == 0, "取消不触碰边界");
            }
            {
                string dir = Path.Combine(root, "uninstall");
                var paths = SetupPaths.Isolated(root) with { Root = dir }; Directory.CreateDirectory(paths.App); Directory.CreateDirectory(paths.Data);
                File.WriteAllText(paths.Exe, "fake");
                var registry = new FakeRegistry { Hotkeys = new(true, "Q"), History = new(true, Number: 1) };
                var service = new WinVReplacement(paths.Data, registry, new FakeExplorer(), new FakeHotkey { Result = true });
                await service.EnableAsync(true, default); await service.SetSystemHistoryDisabledAsync(true, default);
                var integration = new FakeIntegration(); var processes = new FakeProcesses();
                var setup = new SetupService(paths, dir, "0.1.1", integration, processes, restoreWinV: async data =>
                {
                    Check(processes.Stopped && Directory.Exists(paths.Data), "卸载先停实例，删除数据前恢复");
                    await new WinVReplacement(data, registry, new FakeExplorer(), new NoWinVHotkey()).RestoreForUninstallAsync();
                });
                registry.Fail = true;
                try { await setup.UninstallAsync(true, new Progress<SetupProgress>()); Check(false, "失败应阻止卸载"); } catch (SetupException) { Check(true, "恢复失败阻止卸载"); }
                Check(File.Exists(paths.Exe) && File.Exists(Path.Combine(paths.Data, "winv-original.json")) && !integration.Removed, "恢复失败保留安装与备份");
                registry.Fail = false;
                await setup.UninstallAsync(true, new Progress<SetupProgress>());
                Check(registry.Hotkeys.Text == "Q" && registry.History.Number == 1 && integration.Removed && !Directory.Exists(paths.Data), "卸载恢复后才删除数据");
            }
            {
                string dir = Path.Combine(root, "blocked-data"); File.WriteAllText(dir, "fixture");
                var registry = new FakeRegistry(); var explorer = new FakeExplorer();
                var service = new WinVReplacement(dir, registry, explorer, new FakeHotkey());
                await service.EnableAsync(false, default);
                await service.EnableAsync(false, default);
                Check(service.Error != null && registry.Writes == 0, "备份写失败及重试都不能修改系统");
                File.Delete(dir);
                await service.EnableAsync(false, default);
                Check(service.Error == null && registry.Hotkeys.Text == "V" && File.Exists(Path.Combine(dir, "winv-original.json")), "目录修复后先备份再应用");
                registry.Fail = true;
                await service.SetSystemHistoryDisabledAsync(true, default);
                Check(service.Error != null && !service.SystemHistoryDisabled && !registry.History.Exists, "历史写失败不误报已关闭");
                registry.Fail = false;
                await service.SetSystemHistoryDisabledAsync(true, default);
                Check(service.Error == null && service.SystemHistoryDisabled, "历史写失败后可重试");
                await service.DisableAsync(false, default);
                Check(!registry.Hotkeys.Exists && service.State == WinVState.Off, "失败恢复后可完整关闭");
            }
            var old = JsonSerializer.Deserialize("{\"Hotkey\":{\"Modifiers\":2,\"VirtualKey\":32},\"UToolsHotkeyReleased\":true}", SettingsJson.Default.LauncherSettings);
            Check(old?.Hotkey.VirtualKey == 32, "旧 uTools 字段忽略且正常读配置");
        }
        finally { TestTemp.Delete(root, "Pane-018-030-"); }
        Console.WriteLine($"PASS winv assertions={count}; realRegistry=0; explorer=0; realHotkeys=0");
        return count;
    }
    sealed class FakeRegistry : IWinVRegistry
    {
        public RegistryValue Hotkeys = new(), History = new(); public int Writes; public bool Fail; public Action? BeforeWrite;
        public RegistryValue Read(bool history) => history ? History : Hotkeys;
        public void Write(bool history, RegistryValue value) { BeforeWrite?.Invoke(); if (Fail) throw new IOException("fake denied"); Writes++; if (history) History = value; else Hotkeys = value; }
    }
    sealed class FakeHotkey : IWinVHotkey
    {
        public bool Result, Requested, Enabled;
        public int Calls;
        public Action<bool>? RegistrationChanged;
        public Task<bool> SetAsync(bool enabled)
        {
            Calls++;
            Requested = enabled;
            Apply();
            return Task.FromResult(Enabled);
        }
        public void Apply()
        {
            Enabled = Requested && Result;
            RegistrationChanged?.Invoke(Enabled);
        }
    }
    sealed class FakeExplorer : IWinVExplorer
    {
        public string Identity { get; set; } = "shell";
        public int Restarts;
        public bool Fail;
        public Task<bool> IsRecoveredAsync(string before, CancellationToken token) =>
            Task.FromResult(Identity.Length != 0 && Identity != before);
        public Task RestartAsync(CancellationToken token, string? previous = null)
        {
            Restarts++;
            if (Fail) throw new IOException("fake restart");
            Identity += "-next";
            return Task.CompletedTask;
        }
    }
    sealed class FakeExplorerPlatform : IExplorerPlatform
    {
        public const string Old = "42:1", New = "42:2"; // 同 PID，不同创建时间
        public string? Shell = Old;
        public bool? OldExited = false;
        public string? CheckedIdentity;
        public bool? HasExited(string identity)
        {
            CheckedIdentity = identity;
            return Shell == identity ? false : OldExited;
        }
        public int Starts, Requests, Ticks, Handles, ShutdownCode, RestartCode;
        public string Order = "";
        public Action<FakeExplorerPlatform>? OnRequest, OnTick, OnStart, BeforeStart;
        public IExplorerTarget? Capture(out bool absent)
        {
            absent = Shell == null;
            if (string.IsNullOrEmpty(Shell)) return null; // 空串模拟仅一个窗口或身份不明。
            Handles++;
            return new Target(this, Shell);
        }
        sealed class Target(FakeExplorerPlatform owner, string identity) : IExplorerTarget
        {
            bool requested;
            public string Identity => identity;
            public bool? HasExited => requested ? owner.OldExited : owner.Shell != identity;
            public void Dispose() => owner.Handles--;
            public Task RequestRestartAsync(CancellationToken timeout)
            {
                requested = true;
                owner.Requests++;
                ExplorerRestartSession.Run(
                    () => { owner.Order += "S"; owner.OnRequest?.Invoke(owner); return owner.ShutdownCode; },
                    () => { owner.Order += "R"; return owner.RestartCode; },
                    () => owner.Order += "C", timeout);
                return Task.CompletedTask;
            }
        }
        public void StartIfAbsent()
        {
            BeforeStart?.Invoke(this);
            if (Shell != null) return;
            if (OldExited != true || Handles != 1) throw new Exception("未保留已退出的目标句柄");
            Starts++;
            OnStart?.Invoke(this);
        }
        public Task Delay(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Handles > 1 || ++Ticks > 120) throw new Exception("观察无界或句柄泄漏");
            OnTick?.Invoke(this);
            return Task.CompletedTask;
        }
    }

    static async Task TestRegistrationDuringRestart(string root, Action<bool, string> check)
    {
        var platform = new FakeExplorerPlatform { ShutdownCode = 351, OnRequest = p => p.Shell = null };
        var key = new FakeHotkey();
        var registry = new FakeRegistry();
        var service = new WinVReplacement(Path.Combine(root, "rebind"), registry, new ExplorerRestart(platform), key);
        key.RegistrationChanged = service.RegistrationChanged;
        await service.EnableAsync(false, default);
        await service.InitializeAsync();
        check(key.Requested && !key.Enabled && service.Error == Strings.Settings_WinV_Occupied,
            "首次注册失败后宿主仍保留请求");

        // 宿主重新应用配置时可能已能注册，但此时旧桌面仍在退出。
        WinVState? during = null;
        platform.OnTick = p =>
        {
            if (p.Ticks != 1) return;
            key.Result = true; key.Apply();
            during = service.State;
        };
        await service.EnableAsync(true, default);
        var failed = service.State;
        var error = service.Error;
        key.Result = false; key.Apply();
        key.Result = true; key.Apply();
        var rebound = service.State;
        bool retained = error != null && service.Error == error;
        platform.Shell = FakeExplorerPlatform.New;
        platform.OldExited = true;
        int before = platform.Ticks;
        await service.EnableAsync(true, default);
        check(during == WinVState.Pending && failed == WinVState.Pending && rebound == WinVState.Pending,
            "观察中及失败后宿主注册不能覆盖重试状态");
        check(retained, "暂停和重新注册保留重启错误");
        check(platform.Ticks >= before + 16 && platform.Requests == 1 && platform.Starts == 0 &&
            key.Calls == 2 && key.Enabled && service.State == WinVState.On && service.Error == null,
            "重试核验稳定后重新注册并清错");
        key.Result = false; key.Apply();
        check(service.State == WinVState.Pending && service.Error == null, "恢复后暂停热键");
        key.Result = true; key.Apply();
        check(service.State == WinVState.On && service.Error == null, "恢复后重新注册");
        await service.DisableAsync(false, default);
        service.RegistrationChanged(true);
        check(service.State == WinVState.RestorePending && !key.Requested && !key.Enabled && !registry.Hotkeys.Exists,
            "解除接管后忽略迟到的注册通知");
    }

    static async Task TestExplorerRestart(string root, Action<bool, string> check)
    {
        const string old = FakeExplorerPlatform.Old, next = FakeExplorerPlatform.New;
        static void Exit(FakeExplorerPlatform p) { p.OldExited = true; p.Shell = null; }
        static void Ready(FakeExplorerPlatform p) { p.OldExited = true; p.Shell = next; }
        async Task Verify(FakeExplorerPlatform p, bool success, int starts, string name)
        {
            IOException? failure = null;
            try { await new ExplorerRestart(p).RestartAsync(default); }
            catch (IOException e) { failure = e; }
            check((failure == null) == success && p.Starts == starts && p.Handles == 0, name);
            if (p.ShutdownCode != 0)
                check(p.Order == "SR" && (failure?.InnerException ?? failure)?.Message.Contains(p.ShutdownCode.ToString()) == true,
                    "部分关闭失败也先恢复，保留关闭错误");
        }

        var normal = new FakeExplorerPlatform { OnRequest = Ready };
        await Verify(normal, true, 0, "正常恢复，重用 PID 仍能区分新旧进程");
        check(normal.Ticks >= 16, "不能凭首次任务栏出现判定成功");
        var returned = new FakeExplorerPlatform { Shell = next };
        await new ExplorerRestart(returned).RestartAsync(default, "");
        check(returned.Requests == 0 && returned.Starts == 0 && returned.Handles == 0 && returned.Ticks >= 16,
            "上次无可靠目标，重试只核验当前桌面");
        await Verify(new() { OnRequest = Exit, OnStart = Ready }, true, 1, "确认退出后仅补启一次");
        await Verify(new() { OnRequest = Exit }, false, 1, "补启后立即退出不循环启动");
        await Verify(new() { OnRequest = Exit, OnStart = p => p.Shell = old }, false, 1, "补启只见旧身份");
        await Verify(new() { OnRequest = Exit, BeforeStart = Ready }, true, 0, "启动前系统已接管");
        await Verify(new() { OnRequest = p => p.Shell = null }, false, 0, "旧进程活着但无任务栏");
        await Verify(new() { ShutdownCode = 351 }, false, 0, "关闭失败，旧桌面仍可用");
        await Verify(new() { Shell = "" }, false, 0, "起始身份未知不触发补启");
        await Verify(new() { OnRequest = p => { p.Shell = null; p.OldExited = null; } }, false, 0, "不能确认旧句柄退出");
        await Verify(new() { OnRequest = p => { Exit(p); p.Shell = ""; } }, false, 0, "窗口不齐或身份未知");
        await Verify(new() { OnRequest = p => p.Shell = next }, false, 0, "新桌面出现但旧进程残留");
        await Verify(new() { OnRequest = Ready, ShutdownCode = 351, RestartCode = 352 }, false, 0, "系统已恢复仍传递部分关闭错误");
        await Verify(new() { OnRequest = Exit, ShutdownCode = 351, OnStart = Ready }, false, 1, "部分关闭失败但目标确已退出仍恢复");
        await Verify(new() { OnRequest = Ready, RestartCode = 352 }, false, 0, "保留重启错误");
        await Verify(new() { OnRequest = Ready, OnTick = p => { if (p.Ticks == 12) p.Shell = null; } }, false, 0, "新实例三秒后退出不重复补启");
        await Verify(new() { OnRequest = Exit, OnStart = Ready, OnTick = p => { if (p.Ticks == 52) p.Shell = null; } }, false, 1, "补启后任务栏闪现不报成功");
        var late = new FakeExplorerPlatform { OnRequest = Exit, OnTick = p => { if (p.Ticks == 39) Ready(p); } };
        await Verify(late, true, 0, "观察末尾出现新桌面，等稳定后再返回");
        check(late.Ticks >= 55, "延迟出现也需完整稳定期");
        var lateExit = new FakeExplorerPlatform { OnRequest = p => p.Shell = null,
            OnTick = p => { if (p.Ticks == 39) Exit(p); }, OnStart = Ready };
        await Verify(lateExit, true, 1, "晚退出的旧进程也有自动恢复等待期");
        check(lateExit.Ticks >= 71, "旧进程退出后等待，补启后重新观察");
        var changed = new FakeExplorerPlatform { OnRequest = Ready, OnTick = p => { if (p.Ticks == 12) p.Shell = "43:3"; } };
        await Verify(changed, true, 0, "桌面身份变化重新计时");
        check(changed.Ticks >= 28, "不能累加不同身份的稳定时长");
        using var cancel = new CancellationTokenSource();
        string sequence = "";
        try
        {
            ExplorerRestartSession.Run(() => { sequence += "S"; cancel.Cancel(); return 1223; },
                () => { sequence += "R"; return 0; }, () => sequence += "C", cancel.Token);
            check(false, "取消结果应抛错");
        }
        catch (IOException e) { check(sequence == "SCR" && e.Message.Contains("1223"), "取消关闭后仍执行恢复"); }
        var untouched = new FakeExplorerPlatform();
        try { await new ExplorerRestart(untouched).RestartAsync(cancel.Token); check(false, "重启前取消"); }
        catch (OperationCanceledException) { check(untouched.Requests == 0 && untouched.Handles == 0, "预先取消不请求退出"); }
        using var after = new CancellationTokenSource();
        var recovering = new FakeExplorerPlatform { OnRequest = p => { Exit(p); after.Cancel(); }, OnStart = Ready };
        await new ExplorerRestart(recovering).RestartAsync(after.Token);
        check(recovering.Starts == 1 && recovering.Handles == 0, "已请求退出后，外层取消不打断桌面恢复");

        string dir = Path.Combine(root, "restart");
        var platform = new FakeExplorerPlatform { ShutdownCode = 351, OnRequest = p => p.Shell = null };
        var registry = new FakeRegistry { Hotkeys = new(true, "Q") };
        var key = new FakeHotkey { Result = true };
        WinVReplacement Open() => new(dir, registry, new ExplorerRestart(platform), key);
        var service = Open();
        await service.EnableAsync(true, default);
        check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0 && platform.Order == "SR", "关闭失败仍保留重试");
        await service.SetSystemHistoryDisabledAsync(true, default);
        check(service.Error != null, "独立操作不抹掉重启问题");
        await service.EnableAsync(true, default);
        service = Open(); await service.InitializeAsync();
        check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0 &&
            platform.Requests == 1 && platform.Starts == 0 && platform.Handles == 0, "无桌面重试及重载均不能盲启或误报接管");
        platform.Shell = old;
        service = Open(); await service.InitializeAsync();
        check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0, "旧桌面还在，重新打开不能当作重启成功");
        Ready(platform);
        platform.Ticks = 0;
        platform.OnTick = p => { if (p.Ticks == 12) p.Shell = null; };
        service = Open(); await service.InitializeAsync();
        check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0 && platform.Handles == 0,
            "服务重载也要验证桌面持续稳定");
        platform.OnTick = null;
        Ready(platform);
        await service.EnableAsync(true, default);
        check(service.State == WinVState.On && service.Error == null && key.Enabled && platform.Requests == 1, "重试时已有新桌面不再关闭");
        platform.Ticks = 0; platform.OldExited = false;
        await service.DisableAsync(true, default);
        check(service.State == WinVState.RestorePending && service.Error != null && !key.Enabled &&
            registry.Hotkeys.Text == "Q" && !registry.History.Exists, "恢复失败仍还原原值并释放热键");
        service = Open(); await service.InitializeAsync();
        check(service.State == WinVState.RestorePending && service.Error != null, "空身份不能令恢复提前完成");
        platform.Shell = "45:4";
        await service.DisableAsync(true, default);
        check(service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 2,
            "新身份出现但旧进程仍存活，继续等待");
        platform.OldExited = true;
        await service.DisableAsync(true, default);
        check(service.State == WinVState.Off && service.Error == null && platform.Requests == 2 &&
            platform.Starts == 0 && platform.Handles == 0, "恢复重试识别新身份并清除错误");
    }

    static async Task TestRecoveryEvidence(string root, Action<bool, string> check)
    {
        const string old = FakeExplorerPlatform.Old, next = FakeExplorerPlatform.New;
        check(ExplorerIdentity.TryParse("42:123456789012345678", out int pid, out long ticks) &&
            pid == 42 && ticks == 123456789012345678 && !ExplorerIdentity.TryParse("42:", out _, out _) &&
            !ExplorerIdentity.TryParse("0:11", out _, out _) && !ExplorerIdentity.TryParse("bad", out _, out _),
            "解析完整进程身份，拒绝缺失 PID 或创建时间");
        var platform = new FakeExplorerPlatform { Shell = next, OldExited = true };
        var explorer = new ExplorerRestart(platform);
        check(await explorer.IsRecoveredAsync(old, default) && platform.CheckedIdentity == old &&
            platform.Ticks == 16 && platform.Handles == 0, "PID 复用时按原创建时间核验退出，等待新身份稳定");
        using var cancellation = new CancellationTokenSource();
        platform.OnTick = _ => cancellation.Cancel();
        try { await explorer.RestartAsync(cancellation.Token, old); check(false, "重试核验中应可取消"); }
        catch (OperationCanceledException)
        {
            check(platform.Requests == 0 && platform.Starts == 0 && platform.Handles == 0, "取消只读核验释放全部句柄");
        }

        var registry = new FakeRegistry { Hotkeys = new(true, "Q"), History = new(true, Number: 1) };
        var key = new FakeHotkey();
        string dir = Path.Combine(root, "evidence");
        WinVReplacement Open() => new(dir, registry, new ExplorerRestart(platform), key);
        platform = new() { OnRequest = p => { p.OldExited = true; p.Shell = next; } };
        var service = Open();
        await service.EnableAsync(false, default);
        await service.InitializeAsync();
        check(platform.Ticks == 0 && key.Calls == 1 && service.Error == Strings.Settings_WinV_Occupied,
            "无回调宿主按返回值报告占用，未重启时普通加载不等待");
        await service.EnableAsync(true, default);
        check(platform.Requests == 1 && service.State == WinVState.Pending, "延后接管再明确要求重启，仍执行首次重启");
        registry.Hotkeys = new(true, "QVZ");
        key.Result = true;
        platform.OnRequest = p => p.Shell = "43:3";
        await service.EnableAsync(true, default);
        check(platform.Requests == 2 && registry.Hotkeys.Text == "QVZ" && service.State == WinVState.On,
            "配置已变，旧核验不能跳过明确请求的重启，保留其他字符");
        await service.SetSystemHistoryDisabledAsync(true, default);
        registry.Fail = true;
        await service.DisableAsync(true, default);
        check(!key.Enabled && service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 2,
            "写回失败停在恢复等待，不重启");
        service.RegistrationChanged(true);
        check(service.Error != null && service.State == WinVState.RestorePending, "迟到的注册成功不清除写回错误");
        registry.Fail = false;
        platform.OnRequest = p => p.Shell = "44:4";
        await service.DisableAsync(true, default);
        check(platform.Requests == 3 && registry.Hotkeys.Text == "QZ" && registry.History.Number == 1 &&
            service.State == WinVState.Off && service.Error == null && platform.Handles == 0, "写回重试恢复历史和用户新增字符");
        service.RegistrationChanged(true);
        check(service.State == WinVState.Off, "关闭后忽略迟到的通知");

        foreach (bool immediate in new[] { false, true })
        {
            dir = Path.Combine(root, immediate ? "unknown-now" : "unknown-later");
            platform = new() { OnRequest = p => { p.OldExited = true; p.Shell = next; } };
            service = Open();
            await service.EnableAsync(true, default);
            platform.Shell = "";
            await service.DisableAsync(immediate, default);
            string file = Path.Combine(dir, "winv-original.json");
            var record = JsonSerializer.Deserialize(File.ReadAllText(file), WinVJson.Default.WinVJournal)!;
            check(record.RestoredAtUtcTicks > 0 && record.Restoring, "写回时无身份，记录完成时间");
            platform.Shell = "43:" + (record.RestoredAtUtcTicks + 1);
            service = Open(); await service.InitializeAsync();
            check(service.State == WinVState.Off && platform.Requests == 1 && platform.Ticks == (immediate ? 32 : 16),
                "写回后才创建的桌面可直接核验，普通登录无固定等待");
        }

        // 旧版记录没有写回时间，首次看清桌面时只能建立基准，不能假定它已经重启。
        dir = Path.Combine(root, "old-record");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "winv-original.json"),
            """{"Version":1,"Restoring":true,"Explorer":"","RestartFrom":""}""");
        platform = new() { OnRequest = p => { p.OldExited = true; p.Shell = next; } };
        service = Open(); await service.InitializeAsync();
        check(service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 0,
            "旧版空身份记录不能误报或盲启");
        await service.DisableAsync(true, default);
        check(service.State == WinVState.Off && platform.Requests == 1 && platform.Handles == 0,
            "取得目标身份后允许用户明确重试，不永久卡住");

        dir = Path.Combine(root, "old-enable");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "winv-original.json"),
            """{"Version":1,"Enabled":true,"Explorer":"42:1","RestartFrom":"42:1"}""");
        registry.Hotkeys = new(true, "V");
        key.Result = false;
        platform = new() { Shell = next, OldExited = true };
        service = Open(); await service.InitializeAsync();
        key.Result = true;
        await service.EnableAsync(true, default);
        check(service.State == WinVState.On && platform.Requests == 0 && platform.Ticks == 16,
            "旧版重载核验成功后注册占用，重试不再关闭新桌面");

        string blocked = Path.Combine(dir, "winv-original.json.tmp");
        platform.OnRequest = p => { p.Shell = "46:5"; Directory.CreateDirectory(blocked); };
        await service.DisableAsync(true, default);
        check(service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 1,
            "恢复完成记录写入失败，保留重试");
        Directory.Delete(blocked);
        await service.DisableAsync(true, default);
        check(service.State == WinVState.Off && service.Error == null && platform.Requests == 1 && platform.Handles == 0,
            "记录可写后只核验，不重复重启");
    }
    static async Task TestRestartRetries(string root, Action<bool, string> check)
    {
        const string first = "1:11", second = "2:22", third = "3:33";
        static void Ready(FakeExplorerPlatform p) { p.Shell = second; p.OldExited = true; }
        foreach (string scenario in new[] { "A1", "A2", "A3", "B", "B2", "C1", "C2" })
        {
            var platform = new FakeExplorerPlatform { Shell = first, OnRequest = Ready };
            var registry = new FakeRegistry { Hotkeys = new(true, "Q") };
            var key = new FakeHotkey { Result = true };
            WinVReplacement Open()
            {
                var service = new WinVReplacement(Path.Combine(root, scenario), registry, new ExplorerRestart(platform), key);
                key.RegistrationChanged = service.RegistrationChanged;
                return service;
            }
            var service = Open();
            if (scenario is "A1" or "A2")
            {
                platform.OnRequest = p => p.Shell = second;
                await service.EnableAsync(true, default);
                check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0, scenario + " 首轮旧进程仍在");
                if (scenario == "A1") await service.EnableAsync(true, default);
                else { service = Open(); await service.InitializeAsync(); }
                check(service.State == WinVState.Pending && service.Error != null && key.Calls == 0 &&
                    platform.Requests == 1, scenario + " 重试或重载时旧进程仍在，不得接管");
                platform.OldExited = null;
                await service.EnableAsync(true, default);
                check(service.State == WinVState.Pending && platform.CheckedIdentity == first && key.Calls == 0,
                    scenario + " 原身份访问受限，不能确认退出");
                platform.OldExited = true;
                await service.EnableAsync(true, default);
                check(service.State == WinVState.On && platform.Requests == 1 && key.Enabled, scenario + " 确认退出后仅核验");
            }
            else if (scenario == "A3")
            {
                await service.EnableAsync(true, default);
                platform.OldExited = false;
                platform.OnRequest = p => p.Shell = third;
                await service.DisableAsync(true, default);
                await service.DisableAsync(true, default);
                check(service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 2 &&
                    !key.Enabled && registry.Hotkeys.Text == "Q", "A3 关闭后重试，旧进程仍在不能报恢复");
                platform.OldExited = true;
                service = Open(); await service.InitializeAsync();
                check(service.State == WinVState.Off && platform.Requests == 2 && service.Error == null, "A3 退出后重载可恢复");
            }
            else if (scenario is "B" or "B2")
            {
                key.Result = false;
                if (scenario == "B2") platform.ShutdownCode = 351;
                await service.EnableAsync(true, default);
                if (scenario == "B2")
                {
                    platform.ShutdownCode = 0;
                    await service.EnableAsync(true, default);
                }
                check(platform.Requests == 1 && service.Error == Strings.Settings_WinV_Occupied && key.Calls == 1,
                    scenario + " 已核验稳定，仅注册失败");
                platform.OnRequest = p => p.Shell = third;
                await service.EnableAsync(true, default);
                check(platform.Requests == 1 && key.Calls == 2 && service.State == WinVState.Pending,
                    scenario + " 热键占用后只重试注册");
                int ticks = platform.Ticks;
                service = Open(); await service.InitializeAsync();
                check(platform.Ticks == ticks && key.Calls == 3, scenario + " 正常启动不等待桌面");
                key.Result = true;
                await service.EnableAsync(true, default);
                check(platform.Requests == 1 && key.Calls == 4 && service.State == WinVState.On && service.Error == null,
                    scenario + " 重载后仍只注册");
            }
            else
            {
                await service.EnableAsync(true, default);
                platform.Shell = "";
                platform.OldExited = false;
                await service.DisableAsync(true, default);
                check(service.State == WinVState.RestorePending && service.Error != null && registry.Hotkeys.Text == "Q",
                    scenario + " 无身份时先恢复原值");
                platform.Shell = second;
                if (scenario == "C1") await service.DisableAsync(true, default);
                else { service = Open(); await service.InitializeAsync(); }
                check(service.State == WinVState.RestorePending && service.Error != null && platform.Requests == 1,
                    scenario + " 同一桌面再现不能证明恢复");
                platform.OldExited = true;
                platform.Shell = third;
                service = Open(); await service.InitializeAsync();
                check(service.State == WinVState.Off && service.Error == null && platform.Requests == 1,
                    scenario + " 之后确认新桌面可恢复");
            }
            check(platform.Handles == 0 && platform.Starts == 0, scenario + " 无句柄残留或补启");
        }
    }

    // 让宿主完成请求并再次应用设置后，才分发排队的注册续体。
    sealed class RegistrationQueue : SynchronizationContext
    {
        readonly Queue<Action> work = new();
        public override void Post(SendOrPostCallback callback, object? state) => work.Enqueue(() => callback(state));
        public void Drain() { while (work.TryDequeue(out var callback)) callback(); }
    }
    sealed class DeferredHotkey : IWinVHotkey
    {
        public readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> SetAsync(bool enabled) => enabled ? Result.Task : Task.FromResult(false);
    }
    static async Task TestRegistrationOrder(string root, Action<bool, string> check)
    {
        foreach (string scenario in new[] { "F1", "F2", "F3" })
        {
            bool first = scenario == "F2";
            var key = new DeferredHotkey();
            var service = new WinVReplacement(Path.Combine(root, scenario), new FakeRegistry(), new FakeExplorer(), key);
            var queue = new RegistrationQueue();
            var previous = SynchronizationContext.Current;
            Task enable;
            try
            {
                SynchronizationContext.SetSynchronizationContext(queue);
                enable = service.EnableAsync(true, default);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            service.RegistrationChanged(first);
            key.Result.SetResult(first);
            service.RegistrationChanged(!first);
            if (scenario == "F3") service.RegistrationChanged(false); // 成功后又暂停，不能沿用之前的占用错误。
            queue.Drain();
            await enable;
            check(service.State == (scenario == "F1" ? WinVState.On : WinVState.Pending) && service.Error == null,
                scenario + " 较旧的注册结果不能覆盖较新通知");
            service.RegistrationChanged(true);
            check(service.State == WinVState.On && service.Error == null, scenario + " 返回后送达的新通知仍然生效");
            await service.DisableAsync(false, default);
            service.RegistrationChanged(true);
            check(service.State == WinVState.RestorePending, scenario + " 恢复期间忽略旧通知");
        }
    }
    sealed class FakeProcesses : ISetupProcesses { public bool Stopped; public bool Running => !Stopped; public void SetPaths(SetupPaths paths) { } public void Stop() => Stopped = true; public void Launch(bool background = false) { } }
    sealed class FakeIntegration : ISetupIntegration
    {
        public bool Removed; public string? InstalledVersion => null; public string? InstallLocation => null; public bool StartWithWindows => false;
        public void SetPaths(SetupPaths paths) { } public object Capture() => new(); public void Restore(object snapshot) { } public bool Apply(string version, long bytes, SetupOptions options) => false; public void Remove() => Removed = true;
    }
}
