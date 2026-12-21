using Pane.Localization;
using Pane.Contracts;
namespace Pane.Services.Setup;

// 工程内部的可替换系统边界，不改变设计定义的产品接口。
internal interface ISetupIntegration
{
    string? InstalledVersion { get; }
    string? InstallLocation { get; }
    void SetPaths(SetupPaths paths);
    bool StartWithWindows { get; }
    object Capture();
    void Restore(object snapshot);
    bool Apply(string version, long bytes, SetupOptions options);
    void Remove();
    /// <summary>最近一次 Apply 想把 &lt;安装目录&gt;\bin 写进用户 PATH 但被拦了（任务 200 3.5）。</summary>
    bool PathBlocked => false;
}
internal interface ISetupProcesses
{
    bool Running { get; }
    void SetPaths(SetupPaths paths);
    void Stop();
    void Launch(bool background = false);
}

internal sealed class SetupService : ISetupService, IUninstallService
{
    SetupPaths paths;
    readonly string source, version;
    readonly ISetupIntegration integration;
    readonly ISetupProcesses processes;
    readonly Action<string, string>? copy;
    readonly Func<string, Task>? restoreWinV;
    readonly Action<string, string>? move;
    readonly Action<int>? delay;
    readonly Action<string, string>? moveEntry;
    string step = "开始操作", operationSource = ""; // 不翻译：日志
    string? operationTarget;
    bool uninstalling;
    public SetupService(SetupPaths paths, string source, string version, ISetupIntegration integration,
        ISetupProcesses processes, Action<string, string>? copy = null, bool autoUpdate = false, Func<string, Task>? restoreWinV = null, Action<string, string>? move = null, Action<int>? delay = null,
        Action<string, string>? moveEntry = null)
    {
        this.paths = integration.InstallLocation is { Length: > 0 } location ? paths with { Root = SetupFiles.Full(location) } : paths;
        this.source = source; this.version = version; this.integration = integration; this.processes = processes; this.copy = copy;
        this.restoreWinV = restoreWinV; this.move = move; this.delay = delay; this.moveEntry = moveEntry;
        integration.SetPaths(this.paths); processes.SetPaths(this.paths);
        AutoUpdate = autoUpdate && (File.Exists(this.paths.Exe) || integration.InstalledVersion != null);
    }
    public bool AutoUpdate { get; }
    public InstallPathCheck CheckInstallPath(string folder) => SetupInstallPath.Check(folder);
    public SetupInfo Info => new(version, SetupFiles.VersionOf(paths.Exe) ?? integration.InstalledVersion,
        processes.Running, paths.Root, SetupFiles.Size(source), !File.Exists(paths.Exe) || integration.StartWithWindows);
    UninstallInfo IUninstallService.Info => new(SetupFiles.VersionOf(paths.Exe) ?? integration.InstalledVersion ?? version,
        processes.Running, paths.Data, SetupFiles.Size(paths.Data));
    public void LaunchInstalled() => processes.Launch();
    internal Task Operation { get; private set; } = Task.CompletedTask;
    public bool AutostartBlocked { get; private set; }
    // 安装完成页据此提示手动把 <安装目录>\bin 加进 PATH（PANE-98）。
    public bool PathBlocked => integration.PathBlocked;
    public Task InstallAsync(SetupOptions options, IProgress<SetupProgress> progress)
    {
        AutostartBlocked = false;
        return Operation = Task.Run(() => Install(options, progress));
    }
    void Install(SetupOptions options, IProgress<SetupProgress> progress)
    {
        uninstalling = false;
        string target;
        try { Track("解析安装路径", options.InstallPath); target = SetupFiles.Full(options.InstallPath); } // 不翻译：日志
        catch (Exception error) { Log(error); throw Failure(error); }
        bool installed = File.Exists(paths.Exe) || integration.InstalledVersion != null;
        if (installed && !target.Equals(SetupFiles.Full(paths.Root), StringComparison.OrdinalIgnoreCase))
            throw new SetupException(Strings.Setup_UpdateLocation);
        var check = SetupInstallPath.Check(target, appendPane: false, allowExisting: installed);
        if (check.Error != null) throw new SetupException(check.Error);
        paths = paths with { Root = target };
        integration.SetPaths(paths); processes.SetPaths(paths);
        using var operation = Lock();
        string stage = Path.Combine(paths.Root, "app.new"), old = Path.Combine(paths.Root, "app.old"), previous = Path.Combine(paths.Root, "app.previous");
        bool movedCurrent = false, movedOld = false, activated = false, stopped = false;
        bool running = processes.Running;
        object? snapshot = null;
        byte[]? previousUninstaller = null;
        bool uninstallerChanged = false;
        SetupEntryDeploy? entry = null;
        try
        {
            Track("备份卸载程序", paths.Uninstaller); SetupFiles.Check(paths.Uninstaller); // 不翻译：日志
            previousUninstaller = File.Exists(paths.Uninstaller) ? File.ReadAllBytes(paths.Uninstaller) : null;
            Track("检查暂存目录", stage, previous); // 不翻译：日志
            if (Directory.Exists(stage) || Directory.Exists(previous)) throw new IOException("存在未完成的安装，请先检查 app.new / app.previous"); // 不翻译：日志异常
            Track("检查安装源", source); // 不翻译：日志
            if (!File.Exists(Path.Combine(source, "Pane.App.exe"))) throw new IOException("安装包缺少程序文件"); // 不翻译：日志异常
            Track("备份登记", paths.Root, paths.Data); snapshot = integration.Capture(); // 不翻译：日志
            progress.Report(new(.1, Strings.Setup_CopyingFiles));
            Track("复制程序", source, stage); // 不翻译：日志
            (copy ?? SetupFiles.Copy)(source, stage);
            progress.Report(new(.5, Strings.Setup_StoppingPane));
            Track("停止程序", paths.App); // 不翻译：日志
            processes.Stop(); stopped = true;
            progress.Report(new(.65, Strings.Setup_UpdatingFiles));
            if (Directory.Exists(old)) { Move(old, previous); movedOld = true; }
            if (Directory.Exists(paths.App)) { Move(paths.App, old); movedCurrent = true; }
            Move(stage, paths.App); activated = true;
            // 命令行入口（任务 200 3.5）：app\bin 留作增量更新的基线，复制一份到 <安装目录>\bin。
            string entrySource = Path.Combine(paths.App, "bin");
            if (SetupEntryDeploy.Available(entrySource))
            {
                Track("部署命令行入口", entrySource, paths.Bin); // 不翻译：日志
                entry = new SetupEntryDeploy(entrySource, paths.Bin);
                entry.Apply(moveEntry);
            }
            progress.Report(new(.8, Strings.Setup_CreatingRegistration));
            Track("登记安装", paths.Root, paths.Data); // 不翻译：日志
            SetupFiles.Check(paths.Uninstaller);
            uninstallerChanged = true;
            File.Copy(Path.Combine(paths.App, "Uninstall Pane.exe"), paths.Uninstaller, true);
            AutostartBlocked = integration.Apply(version, SetupFiles.Size(paths.App), options);
        }
        catch (Exception error)
        {
            string failedStep = step;
            Log(error);
            try
            {
                if (uninstallerChanged)
                { SetupFiles.Check(paths.Uninstaller); if (previousUninstaller == null) File.Delete(paths.Uninstaller); else File.WriteAllBytes(paths.Uninstaller, previousUninstaller); }
                if (entry != null) { Track("回滚命令行入口", paths.Bin); entry.Rollback(); } // 不翻译：日志
                if (activated) Move(paths.App, stage);
                if (movedCurrent) Move(old, paths.App);
                if (movedOld) Move(previous, old);
                // 前置冲突时不删除其他操作留下的暂存目录。
                if (snapshot != null) { Track("回滚暂存目录", stage); SetupFiles.Delete(stage); Track("回滚登记", paths.Root, paths.Data); integration.Restore(snapshot); } // 不翻译：日志
                if (stopped && running && File.Exists(paths.Exe)) { Track("回滚启动旧程序", paths.Exe); processes.Launch(true); } // 不翻译：日志
            }
            catch (Exception rollback)
            {
                Log(rollback);
                var failure = new SetupException(Strings.Setup_RollbackIncomplete, new AggregateException(error, rollback));
                failure.Data["Step"] = failedStep; failure.Data["Reason"] = $"{error.Message} (0x{error.HResult:X8})";
                failure.Data["RollbackStep"] = step; failure.Data["RollbackReason"] = $"{rollback.Message} (0x{rollback.HResult:X8})";
                throw failure;
            }
            step = failedStep;
            throw Failure(error);
        }
        // 提交点之后的历史副本清理不再触发回滚，以免已部分删除的 previous 覆盖完好的旧版。
        if (movedOld) { try { Track("清理历史副本", previous); SetupFiles.Delete(previous); } catch (IOException error) { Log(error); } catch (UnauthorizedAccessException error) { Log(error); } } // 不翻译：日志
        if (entry != null) SetupEntryDeploy.CleanupOld(paths.Bin);
        progress.Report(new(1, Strings.Setup_InstallComplete));
    }
    public Task UninstallAsync(bool removeData, IProgress<SetupProgress> progress) => Operation = Task.Run(() =>
    {
        uninstalling = true;
        using var operation = Lock();
        try
        {
            Track("停止程序", paths.App); progress.Report(new(.1, Strings.Setup_StoppingPane)); processes.Stop(); // 不翻译：日志
            // 恢复先于移除登记和数据；失败保留安装与原值备份，供用户重试。
            Track("恢复 Win+V", paths.Data); // 不翻译：日志
            if (restoreWinV != null) restoreWinV(paths.Data).GetAwaiter().GetResult();
            else if (File.Exists(Path.Combine(paths.Data, "winv-original.json")))
                throw new IOException("卸载缺少 Win+V 恢复服务"); // 不翻译：日志异常
            progress.Report(new(.35, Strings.Setup_RemovingRegistration)); Track("移除登记", paths.Root); integration.Remove(); // 不翻译：日志
            progress.Report(new(.6, Strings.Setup_DeletingFiles));
            foreach (string name in new[] { "app", "app.old", "app.new", "app.previous" }) { Track("删除程序", Path.Combine(paths.Root, name)); SetupFiles.Delete(Path.Combine(paths.Root, name)); } // 不翻译：日志
            Track("删除卸载程序", paths.Uninstaller); SetupFiles.Check(paths.Uninstaller); File.Delete(paths.Uninstaller); // 不翻译：日志
            Track("删除命令行入口", paths.Bin); DeleteEntry(); // 不翻译：日志
            if (removeData) { progress.Report(new(.85, Strings.Setup_DeletingData)); Track("删除数据", paths.Data); SetupFiles.Delete(paths.Data); } // 不翻译：日志
            operation.Dispose();
            if (Directory.Exists(paths.Root) && !Directory.EnumerateFileSystemEntries(paths.Root).Any())
                { Track("删除空安装目录", paths.Root); SetupFiles.Check(paths.Root); Directory.Delete(paths.Root); } // 不翻译：日志
            progress.Report(new(1, Strings.Setup_UninstallComplete));
        }
        catch (Exception error) { Log(error); throw Failure(error); }
    });
    // 停掉 Pane 后，阻塞中的 pane.exe 会随连接断开很快退出；稍等再删。仍删不掉只记日志，不让卸载失败。
    void DeleteEntry()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { SetupFiles.Delete(paths.Bin); return; }
            // 只对占用、拒绝访问重试；链接检查失败照现有规矩直接失败。
            catch (Exception error) when (error is UnauthorizedAccessException || (uint)error.HResult is 0x80070020 or 0x80070005 or 0x80070091)
            {
                if (attempt >= 10) { Log(error); return; }
                (delay ?? Thread.Sleep)(200);
            }
        }
    }
    IDisposable Lock()
    {
        try
        {
            Track("获取安装锁", paths.Root); SetupFiles.Check(paths.Root); Directory.CreateDirectory(paths.Root); // 不翻译：日志
            SetupFiles.Check(Path.Combine(paths.Root, ".setup.lock"));
            return new FileStream(Path.Combine(paths.Root, ".setup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception error) { Log(error); throw Failure(new SetupException(Strings.Setup_CannotStart, error)); }
    }
    void Track(string name, string source, string? target = null)
    { step = name; operationSource = source; operationTarget = target; UninstallChain.Log(name, "begin", path: source); }
    void Move(string source, string target)
    {
        Track("移动目录", source, target); // 不翻译：日志
        SetupFiles.Check(source); SetupFiles.Check(target);
        SetupDiagnostics.Move(source, target, move, delay);
    }
    void Log(Exception error) { UninstallChain.Log(step, "failed", error, operationSource); SetupDiagnostics.Write(paths.Data, error, step, operationSource, operationTarget); }
    SetupException Failure(Exception error)
    {
        var failure = error as SetupException ?? new SetupException(
            AutostartService.AccessDenied(error) ? Strings.Setup_AccessDenied :
            (uint)error.HResult is 0x80070020 or 0x80070021 ? Strings.Setup_DirectoryBusy :
            (error.HResult & 0xffff) is 112 or 39 ? Strings.Setup_DiskFull : Strings.Setup_OperationFailed, error);
        // Step / Reason 经 Data 给出，SetupException.Step / Reason 读取，安装界面失败页显示（设计接，061）
        var result = uninstalling ? new SetupException(string.Format(Strings.Setup_UninstallOperationFailed, failure.Message, step, UninstallChain.LogPath), error) : failure;
        result.Data["Step"] = step;
        var cause = error is SetupException && error.InnerException != null ? error.InnerException : error;
        result.Data["Reason"] = $"{cause.Message} (0x{cause.HResult:X8})";
        return result;
    }
}
