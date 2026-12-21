using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pane.Services.Agent;

/// <param name="Chain">调用方链：程序文件名，从近到远，去掉 pane.exe 自己和 explorer.exe；取不到为 ["unknown"]，管理员身份的入口打不开为 ["elevated"]。</param>
/// <param name="Label">归类出的调用方名称（调用记录和确认弹窗显示它）。</param>
internal sealed record AgentCaller(IReadOnlyList<string> Chain, string Label)
{
    public static readonly AgentCaller Unknown = new(["unknown"], "unknown");
    public static readonly AgentCaller Elevated = new(["elevated"], "elevated");
}

// 调用方识别（任务 200 3.3）：只用于调用记录和确认弹窗上的说明，不是安全边界。
// 沿父进程链向上追，遇到 explorer.exe 或打不开就停，不做全系统进程快照。不落盘任何进程的命令行。
internal static unsafe class CallerInspector
{
    const uint QueryLimited = 0x1000, VmRead = 0x0010;
    const int MaxDepth = 12;

    // 已知 Agent / IDE 程序名，可以增补。
    static readonly HashSet<string> agents = new(StringComparer.OrdinalIgnoreCase)
    {
        "claude.exe", "codex.exe", "cursor.exe", "code.exe", "code - insiders.exe", "windsurf.exe", "aider.exe",
        "opencode.exe", "gemini.exe", "kiro.exe", "trae.exe", "zed.exe", "goose.exe", "qwen.exe", "copilot.exe",
    };
    static readonly HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase) { "node.exe", "python.exe", "python3.exe" };
    // 脚本宿主的入口脚本路径里认出的包名。
    static readonly string[] packages = ["@anthropic-ai/claude-code", "@openai/codex", "@google/gemini-cli", "@qwen-code/qwen-code", "opencode-ai"];
    static readonly string[] shells = ["windowsterminal.exe", "pwsh.exe", "powershell.exe", "cmd.exe", "bash.exe"];

    public static AgentCaller Inspect(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) ? Inspect((int)pid) : AgentCaller.Unknown;

    /// <summary>从进程 pid（入口 pane.exe）开始向上追。</summary>
    public static AgentCaller Inspect(int pid)
    {
        var names = new List<string>();
        var scripts = new Dictionary<int, string>();
        long? childCreated = null;
        var visited = new HashSet<int>();
        bool first = true;
        for (int depth = 0; depth < MaxDepth && pid > 0 && visited.Add(pid); depth++)
        {
            nint handle = OpenProcess(QueryLimited, false, (uint)pid);
            if (handle == 0)
            {
                // 入口本身就打不开：多半是管理员身份的终端里跑的入口，Pane 是普通权限。
                if (first && Marshal.GetLastWin32Error() == 5) return AgentCaller.Elevated;
                break;
            }
            int parent = 0;
            string name;
            try
            {
                if (GetProcessTimes(handle, out long created, out _, out _, out _))
                {
                    // 防进程号复用：父进程的创建时间不能晚于子进程。
                    if (childCreated.HasValue && created > childCreated.Value) break;
                    childCreated = created;
                }
                name = Path.GetFileName(ImagePath(handle) ?? "");
                if (BasicInfo(handle, out int ppid, out nint peb))
                {
                    parent = ppid;
                    if (hosts.Contains(name) && peb != 0 && ReadCommandLine(pid, peb) is { } line && EntryScript(line) is { } script)
                        scripts[names.Count] = script;
                }
            }
            finally { CloseHandle(handle); }
            if (name.Length == 0) break;
            if (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) break;
            names.Add(name);
            first = false;
            if (parent <= 0 || parent == pid) break;
            pid = parent;
        }
        // 第一项是入口自己。
        if (names.Count > 0 && names[0].Equals("pane.exe", StringComparison.OrdinalIgnoreCase))
        {
            names.RemoveAt(0);
            scripts = scripts.ToDictionary(p => p.Key - 1, p => p.Value);
        }
        if (names.Count == 0) return AgentCaller.Unknown;
        return new(names, Classify(names, scripts));
    }

    /// <summary>归类：链上第一个已知 Agent / IDE → 脚本宿主入口脚本里的已知包名 → 最近的终端或壳 → 链的第一项。</summary>
    internal static string Classify(IReadOnlyList<string> chain, IReadOnlyDictionary<int, string> scripts)
    {
        foreach (var name in chain) if (agents.Contains(name)) return name;
        for (int i = 0; i < chain.Count; i++)
            if (scripts.TryGetValue(i, out var script))
            {
                string path = script.Replace('\\', '/');
                foreach (var package in packages)
                    if (path.Contains("/" + package + "/", StringComparison.OrdinalIgnoreCase) || path.Contains("/node_modules/" + package, StringComparison.OrdinalIgnoreCase))
                        return package;
            }
        foreach (var name in chain) if (shells.Contains(name, StringComparer.OrdinalIgnoreCase)) return name;
        return chain[0];
    }

    /// <summary>脚本宿主命令行里的入口脚本：第一个不以 - 开头的参数。只读出用于归类，不保存。</summary>
    internal static string? EntryScript(string commandLine)
    {
        nint argv = CommandLineToArgvW(commandLine, out int count);
        if (argv == 0) return null;
        try
        {
            for (int i = 1; i < count; i++)
            {
                string? arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                if (!string.IsNullOrEmpty(arg) && arg[0] != '-') return arg;
            }
            return null;
        }
        finally { LocalFree(argv); }
    }

    static string? ImagePath(nint handle)
    {
        char* buffer = stackalloc char[1024];
        uint size = 1024;
        return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0 ? new string(buffer, 0, (int)size) : null;
    }

    static bool BasicInfo(nint handle, out int parent, out nint peb)
    {
        ProcessBasicInformation info = default;
        if (NtQueryInformationProcess(handle, 0, &info, sizeof(ProcessBasicInformation), out _) == 0)
        { parent = (int)info.InheritedFromUniqueProcessId; peb = info.PebBaseAddress; return true; }
        parent = 0; peb = 0; return false;
    }

    // 64 位进程：PEB+0x20 → RTL_USER_PROCESS_PARAMETERS，+0x70 → CommandLine。
    static string? ReadCommandLine(int pid, nint peb)
    {
        nint handle = OpenProcess(QueryLimited | VmRead, false, (uint)pid);
        if (handle == 0) return null;
        try
        {
            if (!IsWow64Process(handle, out bool wow64) || wow64) return null;
            nint parameters = 0;
            if (!ReadProcessMemory(handle, peb + 0x20, &parameters, (nuint)sizeof(nint), out _) || parameters == 0) return null;
            UnicodeString line = default;
            if (!ReadProcessMemory(handle, parameters + 0x70, &line, (nuint)sizeof(UnicodeString), out _) || line.Length == 0 || line.Buffer == 0) return null;
            int bytes = Math.Min((int)line.Length, 8192);
            var raw = new char[bytes / 2];
            fixed (char* target = raw)
                if (!ReadProcessMemory(handle, line.Buffer, target, (nuint)bytes, out nuint read) || read == 0) return null;
            return new string(raw);
        }
        finally { CloseHandle(handle); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation { public nint ExitStatus, PebBaseAddress; public nuint AffinityMask; public nint BasePriority; public nuint UniqueProcessId, InheritedFromUniqueProcessId; }
    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryFullProcessImageNameW(nint process, uint flags, char* name, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsWow64Process(nint process, out bool wow64);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadProcessMemory(nint process, nint address, void* buffer, nuint size, out nuint read);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int infoClass, void* info, int length, out int returned);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
}
