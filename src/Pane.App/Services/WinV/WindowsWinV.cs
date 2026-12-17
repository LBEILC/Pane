using Pane.Localization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Pane.Services.WinV;

internal sealed class WindowsWinVRegistry : IWinVRegistry
{
    public const string HotkeysPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    public const string HistoryPath = @"Software\Microsoft\Clipboard";
    public RegistryValue Read(bool history)
    {
        using var key = Registry.CurrentUser.OpenSubKey(history ? HistoryPath : HotkeysPath);
        string name = history ? "EnableClipboardHistory" : "DisabledHotkeys";
        if (key == null || !key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return new();
        var kind = key.GetValueKind(name);
        if (kind != (history ? RegistryValueKind.DWord : RegistryValueKind.String)) throw new IOException(string.Format(Strings.Settings_WinV_RegistryType, name));
        object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!;
        return history ? new(true, Number: (int)value) : new(true, (string)value);
    }
    public void Write(bool history, RegistryValue value)
    {
        string path = history ? HistoryPath : HotkeysPath, name = history ? "EnableClipboardHistory" : "DisabledHotkeys";
        if (!value.Exists)
        { using var existing = Registry.CurrentUser.OpenSubKey(path, true); existing?.DeleteValue(name, false); return; }
        using var key = Registry.CurrentUser.CreateSubKey(path, true);
        key.SetValue(name, history ? (object)value.Number!.Value : value.Text!, history ? RegistryValueKind.DWord : RegistryValueKind.String);
    }
}

// 重启策略和 OS 调用分开：超时、启动兜底均能在假平台上测试。
internal interface IExplorerTarget : IDisposable
{
    string Identity { get; }
    bool? HasExited { get; }
    Task RequestRestartAsync(CancellationToken timeout);
}
internal interface IExplorerPlatform
{
    // 只有桌面和任务栏都不存在才能报告缺失；只出现一个窗口或查不到身份都属于未知。
    IExplorerTarget? Capture(out bool absent);
    bool? HasExited(string identity);
    void StartIfAbsent();
    Task Delay(CancellationToken token);
}
internal static class ExplorerIdentity
{
    public static bool TryParse(string identity, out int pid, out long ticks)
    {
        pid = 0;
        ticks = 0;
        int split = identity.IndexOf(':');
        return split > 0 && int.TryParse(identity.AsSpan(0, split), out pid) && pid > 0 &&
            long.TryParse(identity.AsSpan(split + 1), out ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks;
    }
}
internal static class ExplorerRestartSession
{
    public static void Check(int code)
    {
        if (code != 0) throw new IOException(string.Format(Strings.Settings_WinV_ExplorerError, code));
    }
    public static void Run(Func<int> shutdown, Func<int> restart, Action cancel, CancellationToken timeout)
    {
        int stopped;
        using (timeout.Register(cancel))
        {
            timeout.ThrowIfCancellationRequested();
            stopped = shutdown();
        }
        // 按 RmShutdown 文档，即使部分关闭失败也要恢复已经关闭的对象。
        int restarted = restart();
        Check(stopped);
        Check(restarted);
    }
}
internal sealed class ExplorerRestart(IExplorerPlatform platform) : IWinVExplorer
{
    const int WaitTicks = 40, StableTicks = 16; // 每步 250 毫秒，连续观察 4 秒，覆盖启动后数秒内退出。
    public string Identity { get { using var target = platform.Capture(out _); return target?.Identity ?? ""; } }
    public async Task RestartAsync(CancellationToken cancellationToken, string? previous = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var target = platform.Capture(out _) ?? throw new IOException(Strings.Settings_WinV_RestartIncomplete);
        if (target.Identity.Length == 0 || target.HasExited != false)
            throw new IOException(Strings.Settings_WinV_RestartIncomplete);

        // 重试时若已有不同的桌面，只核验恢复结果，不再请求关闭新桌面。
        if (previous != null && previous != target.Identity)
        {
            if (!await IsRecoveredAsync(previous, cancellationToken)) throw new IOException(Strings.Settings_WinV_RestartIncomplete);
            return;
        }
        Exception? failure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await target.RequestRestartAsync(timeout.Token); }
        catch (Exception e) { failure = e is OperationCanceledException ? new IOException(Strings.Settings_WinV_RestartTimeout, e) : e; }

        // 退出请求发出后不因外层取消而中断恢复。旧句柄要一直保留到观察结束。
        var result = await ObserveAsync(target, target.Identity, CancellationToken.None);
        if (result == Recovery.Missing && target.HasExited == true)
        {
            platform.StartIfAbsent();
            result = await ObserveAsync(target, target.Identity, CancellationToken.None);
        }
        if (result != Recovery.Stable) throw new IOException(Strings.Settings_WinV_RestartIncomplete, failure);
        if (failure != null) throw failure;
    }

    public async Task<bool> IsRecoveredAsync(string before, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // 重载后已没有原句柄。先核实旧进程退出，再独立观察新桌面，不能仅凭窗口换主就报成功。
        if (before.Length != 0 && platform.HasExited(before) != true) return false;
        return await ObserveAsync(null, before, token) == Recovery.Stable;
    }

    enum Recovery { Stable, Missing, Incomplete }
    async Task<Recovery> ObserveAsync(IExplorerTarget? old, string before, CancellationToken token)
    {
        string candidate = "";
        int stable = 0, missing = 0;
        bool sawReplacement = false;
        for (int i = 0; i <= WaitTicks + StableTicks; i++)
        {
            if (i > 0) await platform.Delay(token);
            using var current = platform.Capture(out bool absent);
            bool exited = old == null || old.HasExited == true;
            string id = current?.Identity ?? "";
            bool replacement = id.Length != 0 && id != before;
            sawReplacement |= replacement;
            if (exited && replacement && current!.HasExited == false)
            {
                stable = candidate == id ? stable + 1 : 0;
                candidate = id;
                if (stable >= StableTicks) return Recovery.Stable;
            }
            else
            {
                if (old == null) return Recovery.Incomplete; // 只核验已有桌面时，不等待或触发另一次恢复。
                candidate = ""; stable = 0;
            }

            // 即使旧进程刚退出，也给系统自动恢复留出时间。见过新实例后不再补启。
            missing = exited && absent && current == null ? missing + 1 : 0;
            if (i >= WaitTicks && !sawReplacement && missing > StableTicks) return Recovery.Missing;
            if (i >= WaitTicks && candidate.Length == 0 && (sawReplacement || missing == 0)) break;
        }
        return Recovery.Incomplete;
    }
}
internal sealed class WindowsExplorerPlatform : IExplorerPlatform
{
    sealed class Target(SafeProcessHandle handle, int pid, long created) : IExplorerTarget
    {
        public string Identity { get; } = pid + ":" + DateTime.FromFileTimeUtc(created).Ticks;
        public bool? HasExited => Exited(handle);
        public Task RequestRestartAsync(CancellationToken timeout) => Task.Run(() => Request(pid, created, timeout));
        public void Dispose() => handle.Dispose();
    }
    static bool? Exited(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) switch { 0 => true, 258 => false, _ => null };
    public bool? HasExited(string identity)
    {
        if (!ExplorerIdentity.TryParse(identity, out int pid, out long ticks)) return null;
        using var handle = OpenProcess(0x101000, false, pid);
        // 有效 PID 已不存在时返回 ERROR_INVALID_PARAMETER。权限不足等其他错误不提供退出证据。
        if (handle.IsInvalid) return Marshal.GetLastPInvokeError() == 87 ? true : null;
        if (!GetProcessTimes(handle, out long created, out _, out _, out _)) return null;
        // 同 PID 已被复用，旧进程已退出。绝不对复用者发出操作请求。
        return DateTime.FromFileTimeUtc(created).Ticks != ticks ? true : Exited(handle);
    }
    static nint Tray => FindWindowW("Shell_TrayWnd", null);
    static int Owner(nint window) => GetWindowThreadProcessId(window, out uint pid) == 0 ? 0 : (int)pid;
    public IExplorerTarget? Capture(out bool absent)
    {
        nint desktop = GetShellWindow(), tray = Tray;
        absent = desktop == 0 && tray == 0;
        if (desktop == 0 || tray == 0) return null;
        int pid = Owner(desktop);
        if (pid == 0 || Owner(tray) != pid) return null;
        // 同一个句柄读取创建时间并等待退出，避免按 PID 重新打开时指向别的进程。
        var handle = OpenProcess(0x101000, false, pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        try
        {
            if (handle.IsInvalid || !GetProcessTimes(handle, out long created, out _, out _, out _) ||
                GetShellWindow() != desktop || Tray != tray || Owner(desktop) != pid || Owner(tray) != pid ||
                WaitForSingleObject(handle, 0) != 258) return null;
            var target = new Target(handle, pid, created);
            handle = null;
            return target;
        }
        finally { handle?.Dispose(); }
    }
    public Task Delay(CancellationToken token) => Task.Delay(250, token);
    public void StartIfAbsent()
    {
        if (GetShellWindow() != 0 || Tray != 0) return;
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows), UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }) ?? throw new IOException(Strings.Settings_WinV_LaunchExplorerFailed);
    }
    static void Request(int pid, long time, CancellationToken timeout)
    {
        var key = new StringBuilder(33);
        ExplorerRestartSession.Check(RmStartSession(out uint session, 0, key));
        try
        {
            var target = new UniqueProcess { Pid = pid, Start = new() { dwLowDateTime = (int)time, dwHighDateTime = (int)(time >> 32) } };
            ExplorerRestartSession.Check(RmRegisterResources(session, 0, null, 1, [target], 0, null));
            // flags=0：不使用 RmForceShutdown；拒绝退出就报告失败。
            ExplorerRestartSession.Run(() => RmShutdown(session, 0, 0), () => RmRestart(session, 0, 0),
                () => RmCancelCurrentTask(session), timeout);
        }
        finally { RmEndSession(session); }
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [StructLayout(LayoutKind.Sequential)] struct UniqueProcess { public int Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Start; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string name, string? title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint session, uint files, string[]? names, uint applications, UniqueProcess[] processes, uint services, string[]? serviceNames);
    [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint session, uint flags, nint callback);
    [DllImport("rstrtmgr.dll")] static extern int RmRestart(uint session, uint flags, nint callback);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);
    [DllImport("rstrtmgr.dll")] static extern int RmCancelCurrentTask(uint session);
}
internal sealed class NoWinVHotkey : IWinVHotkey
{
    public Task<bool> SetAsync(bool enabled) => Task.FromResult(false);
}
