using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Pane.Services.Agent;

namespace Pane.Cli;

// secret run 的子进程（任务 200 7.4）：由 pane.exe 拉起，继承调用方终端的工作目录、环境变量、标准输入和控制台（同一控制台组，Ctrl+C 自然传到），
// 环境叠加注入的变量（同名覆盖），标准输出、标准错误分别经遮罩写出，退出码透传。
internal static class ChildRunner
{
    /// <summary>
    /// 按 PATH 和 PATHEXT 找程序（任务 200 7.4 第 2 步）。带目录（含 \ 或 /，或盘符）的按调用方工作目录解析，不再查 PATH；
    /// 不带目录的只在 PATH 里按顺序找，不查当前目录（同 PowerShell，避免当前目录里的同名程序顶替）。
    /// 有扩展名时先试原名，再依次试加上 PATHEXT 的各个扩展名。找不到返回 null。
    /// </summary>
    internal static string? Find(string program, string? path, string? pathExt, string directory)
    {
        if (program.Length == 0 || program.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || program.IndexOfAny(['*', '?']) >= 0) return null;
        var extensions = (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => e.StartsWith('.')).ToArray();
        bool hasDirectory = program.IndexOfAny(['\\', '/']) >= 0 || Path.IsPathRooted(program) || (program.Length >= 2 && program[1] == ':');
        IEnumerable<string> bases = hasDirectory
            ? [Path.GetFullPath(program, directory)]
            : (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(d => d.Trim('"')).Where(d => d.Length > 0 && d.IndexOfAny(Path.GetInvalidPathChars()) < 0)
                .Select(d => { try { return Path.GetFullPath(Path.Combine(d, program), directory); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; } })
                .OfType<string>();
        bool hasExtension = Path.HasExtension(program);
        foreach (var candidate in bases)
        {
            if (hasExtension && File.Exists(candidate)) return candidate;
            foreach (var extension in extensions)
                if (File.Exists(candidate + extension)) return candidate + extension;
        }
        return null;
    }

    internal static bool IsBatch(string file) =>
        Path.GetExtension(file).Equals(".cmd", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(file).Equals(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// .cmd / .bat 经 cmd.exe 运行时 /c 后面的整段（任务 200 7.4：按 cmd 的规则转义）。
    /// 整段外面一对引号（/s 去掉它，里面原样交给 cmd 解析）；脚本路径总带引号；每个参数在含空白或 cmd 特殊字符时加引号，
    /// 引号写成两个引号，% 写成 %%cd:~,%（cmd 在命令行里没有 % 的转义，这样展开后只剩一个 %，不会被当成变量），
    /// 引号前和末尾的反斜杠加倍（批处理用 %* 把参数转给 exe 时，exe 按 C 运行库规则解析）。
    /// 参数含换行、回车或 NUL 无法安全传给 cmd，返回 null。
    /// </summary>
    internal static string? BatchCommandLine(string script, IReadOnlyList<string> args)
    {
        var line = new StringBuilder("\"");
        Append(line, script, true);
        foreach (var arg in args)
        {
            if (arg.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0) return null;
            line.Append(' ');
            Append(line, arg, false);
        }
        return line.Append('"').ToString();

        static void Append(StringBuilder line, string arg, bool force)
        {
            const string special = " \t\"&<>|^()%!,;=+'`~[]{}";
            bool quote = force || arg.Length == 0 || arg.AsSpan().IndexOfAny(special) >= 0;
            if (quote) line.Append('"');
            int slashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') { line.Append('\\', slashes * 2); line.Append("\"\""); }
                else
                {
                    line.Append('\\', slashes);
                    if (c == '%') line.Append("%%cd:~,%");
                    else line.Append(c);
                }
                slashes = 0;
            }
            line.Append('\\', quote ? slashes * 2 : slashes);
            if (quote) line.Append('"');
        }
    }

    /// <summary>拉起子进程，遮罩输出，返回退出码。启动前的错误（找不到 127、不能运行 126、pane 自己出错 125）错误 JSON 写标准错误。</summary>
    public static int Run(IReadOnlyList<string> child, AgentRunPlan plan, Func<string, IReadOnlyList<KeyValuePair<string, object?>>?, object?[], int> fail)
    {
        string program = child[0];
        string directory = Environment.CurrentDirectory;
        // 子进程环境 = pane.exe 的环境 + 注入的变量（同名覆盖）。按这个环境的 PATH、PATHEXT 找程序。
        string? Variable(string name) => plan.Env.TryGetValue(name, out var injected) ? injected : Environment.GetEnvironmentVariable(name);
        string? file = Find(program, Variable("PATH"), Variable("PATHEXT"), directory);
        if (file == null) return fail("command_not_found", [new("program", program)], [program]);

        var start = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false,
            WorkingDirectory = directory,
        };
        var args = child.Skip(1).ToArray();
        if (IsBatch(file))
        {
            // 不让 CreateProcess 直接运行批处理（它自己拼 cmd 命令行，参数里的 & 之类会被执行）；固定用系统目录里的 cmd.exe，
            // /d 不跑 AutoRun，/e:ON 让 %cd:~,% 生效，/v:OFF 不做 ! 延迟展开，/s 只去掉整段外面那对引号。
            string? line = BatchCommandLine(file, args);
            if (line == null) return fail("invalid_argument", [new("argument", "--")], ["--", EntryText.BatchNewline()]);
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Arguments = "/d /e:ON /v:OFF /s /c " + line;
        }
        else
        {
            start.FileName = file;
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        foreach (var (name, value) in plan.Env) start.Environment[name] = value;

        var patterns = MaskPatterns.Create(plan.Mask);
        Process process;
        try { process = Process.Start(start) ?? throw new Win32Exception(); }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        { return fail("command_not_found", [new("program", program)], [program]); }
        catch (Win32Exception) { return fail("command_not_executable", [new("program", program)], [program]); }
        using (process)
        {
            var output = MaskPump.RunAsync(process.StandardOutput.BaseStream, Console.OpenStandardOutput(), patterns, MaskPump.Hold);
            var error = MaskPump.RunAsync(process.StandardError.BaseStream, Console.OpenStandardError(), patterns, MaskPump.Hold);
            process.WaitForExit();
            // 子进程退出后，它留下的孙进程可能还开着输出管道；等两条管道读完（孙进程关掉为止），和直接运行时的终端行为一致。
            Task.WaitAll(output, error);
            return process.ExitCode;
        }
    }
}
