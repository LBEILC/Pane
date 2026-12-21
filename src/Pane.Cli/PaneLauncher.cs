using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Pane.Cli;

// Pane 没运行时在后台拉起（任务 200 3.4 第 3 步）。
internal static class PaneLauncher
{
    const string ProductCode = "{03C4C620-F0FD-437A-BED3-DFE6C3DBBDB3}";

    /// <summary>
    /// 按顺序找主程序。设了 PANE_APP_EXE（开发和测试用）时只用它，文件不在就算找不到，
    /// 不再往下找，免得测试误拉起用户装着的正式版。
    /// </summary>
    internal static string? Find(string entryDirectory, Func<string?>? installLocation = null)
    {
        if (Environment.GetEnvironmentVariable("PANE_APP_EXE") is { Length: > 0 } configured)
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;
        foreach (var candidate in new[]
        {
            Path.Combine(entryDirectory, "Pane.App.exe"),
            Path.Combine(entryDirectory, "..", "app", "Pane.App.exe"),
            Path.Combine(entryDirectory, "..", "Pane.App.exe"),
        })
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        string? location = (installLocation ?? ReadInstallLocation)();
        if (!string.IsNullOrWhiteSpace(location))
        {
            string installed = Path.Combine(location, "app", "Pane.App.exe");
            if (File.Exists(installed)) return Path.GetFullPath(installed);
        }
        return null;
    }

    static string? ReadInstallLocation()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + ProductCode);
            return key?.GetValue("InstallLocation") as string;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    static readonly HashSet<string> dropped = new(StringComparer.OrdinalIgnoreCase)
        { "PANE_OBSERVE", "PANE_VERIFY", "PANE_DEMO", "PANE_RESULT", "PANE_THEME", "PANE_PSEUDO_LOC", "PANE_CYCLE_CAPTURE", "PANE_APP_EXE" };

    /// <summary>界面演示与诊断用的内部变量不传给后台拉起的 Pane；PANE_INSTANCE、PANE_DATA_DIR 保留。</summary>
    internal static bool Dropped(string name) => name.StartsWith("PANE_DESIGN_", StringComparison.OrdinalIgnoreCase) || dropped.Contains(name);

    /// <summary>
    /// 以 --background 拉起，返回进程句柄。不继承任何句柄：否则 Pane 会一直占着调用方捕获输出用的管道，
    /// Agent 那边读不到结束。能脱离调用方的作业对象就脱离（有的终端、Agent 在关闭时结束整个作业）。
    /// </summary>
    internal static SafeProcessHandle Start(string exe)
    {
        var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            string name = (string)item.Key;
            if (Dropped(name)) continue;
            string value = (string?)item.Value ?? "";
            // Pane 以自己的目录为工作目录启动，相对的数据目录要先按调用方的工作目录解析。
            if (name.Equals("PANE_DATA_DIR", StringComparison.OrdinalIgnoreCase) && value.Length > 0) value = Path.GetFullPath(value);
            environment[name] = value;
        }
        var block = new StringBuilder();
        foreach (var (name, value) in environment) block.Append(name).Append('=').Append(value).Append('\0');
        block.Append('\0');
        string commandLine = "\"" + exe + "\" --background";
        string directory = Path.GetDirectoryName(exe)!;
        const uint unicodeEnvironment = 0x400, noWindow = 0x08000000, breakaway = 0x01000000, newGroup = 0x200;
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        nint environmentBlock = Marshal.StringToHGlobalUni(block.ToString());
        try
        {
            foreach (uint flags in new[] { unicodeEnvironment | noWindow | newGroup | breakaway, unicodeEnvironment | noWindow | newGroup })
            {
                // CreateProcessW 可能改写命令行缓冲区，每次都给一份新的。
                nint line = Marshal.StringToHGlobalUni(commandLine);
                try
                {
                    if (CreateProcessW(exe, line, 0, 0, false, flags, environmentBlock, directory, ref startup, out var info))
                    {
                        CloseHandle(info.hThread);
                        return new SafeProcessHandle(info.hProcess, true);
                    }
                }
                finally { Marshal.FreeHGlobal(line); }
                int error = Marshal.GetLastWin32Error();
                // 调用方的作业不允许脱离时退回普通方式。
                if (error != 5 || (flags & breakaway) == 0) throw new Win32Exception(error);
            }
            throw new Win32Exception(5);
        }
        finally { Marshal.FreeHGlobal(environmentBlock); }
    }

    /// <summary>进程已退出时返回退出码，否则 null。</summary>
    internal static int? ExitCode(SafeProcessHandle process) =>
        WaitForSingleObject(process, 0) == 0 && GetExitCodeProcess(process, out uint code) ? unchecked((int)code) : null;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int cb; public nint lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    static extern bool CreateProcessW(string application, nint commandLine, nint processAttributes, nint threadAttributes,
        bool inheritHandles, uint flags, nint environment, string directory, ref StartupInfo startup, out ProcessInformation information);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint code);
}
