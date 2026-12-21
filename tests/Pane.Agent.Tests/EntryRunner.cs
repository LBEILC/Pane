using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal sealed record EntryResult(int Exit, string Out, string Err, double Ms)
{
    public JsonElement Json() { using var document = JsonDocument.Parse(Out); return document.RootElement.Clone(); }
    public string? Code(bool stderr = false)
    {
        string text = stderr ? Err : Out;
        try { using var document = JsonDocument.Parse(text); return document.RootElement.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null; }
        catch (JsonException) { return null; }
    }
}

// 运行真实的 pane.exe。默认把 PANE_APP_EXE 指到一个不存在的文件，任何情况下都不会拉起用户装着的 Pane。
internal static class EntryRunner
{
    static readonly string[] proxies = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"];

    /// <summary>启动参数：去掉代理变量，PANE_APP_EXE 指向不存在的文件，再叠加 env（null 表示删掉）。</summary>
    public static ProcessStartInfo Start(string program, string[] args, IReadOnlyDictionary<string, string?> env, bool stdin = false, string? cwd = null, bool group = false)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin,
            // 新进程组（Ctrl+Break 测试）时和本进程共用控制台，不新开窗口。
            CreateNoWindow = !group, CreateNewProcessGroup = group,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = cwd ?? Environment.CurrentDirectory,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in proxies) start.Environment.Remove(name);
        start.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
        start.Environment["PANE_APP_EXE"] = Path.Combine(Path.GetTempPath(), "no-such-pane", "Pane.App.exe");
        foreach (var (name, value) in env) { if (value == null) start.Environment.Remove(name); else start.Environment[name] = value; }
        return start;
    }

    /// <summary>运行任意程序（如 PowerShell），环境同 Run。</summary>
    public static Task<EntryResult> RunProgram(string program, string[] args, IReadOnlyDictionary<string, string?> env, int timeoutMs = 40000) =>
        Run(program, args, env, timeoutMs: timeoutMs);

    public static async Task<EntryResult> Run(string entry, string[] args, IReadOnlyDictionary<string, string?> env, string? stdin = null,
        string? cwd = null, int timeoutMs = 40000, Func<Process, Task>? started = null, bool group = false)
    {
        var start = Start(entry, args, env, stdin != null, cwd, group);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (stdin != null)
        {
            var bytes = new UTF8Encoding(false).GetBytes(stdin);
            try { await process.StandardInput.BaseStream.WriteAsync(bytes); } catch (IOException) { }
            process.StandardInput.Close();
        }
        if (started != null) await started(process);
        using (var limit = new CancellationTokenSource(timeoutMs))
        {
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { process.Kill(); throw new TimeoutException("入口没有在限定时间内退出：" + string.Join(' ', args)); }
        }
        double ms = watch.Elapsed.TotalMilliseconds;
        // 入口退出后输出管道必须马上结束：拉起的 Pane 不能继承调用方的输出句柄。
        var both = Task.WhenAll(output, error);
        if (await Task.WhenAny(both, Task.Delay(5000)) != both) throw new TimeoutException("入口退出后输出管道仍未关闭（句柄被继承）");
        return new(process.ExitCode, output.Result, error.Result, ms);
    }

    public static bool HasConsole() => GetConsoleProcessList(new uint[4], 4) > 0;
    public static bool CtrlBreak(int pid) => GenerateConsoleCtrlEvent(1, (uint)pid);

    [DllImport("kernel32.dll")] static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint group);

    public static (double Median, double P95, double Min, double Max) Stats(IEnumerable<double> values)
    {
        var list = values.Order().ToArray();
        double Percentile(double p) => list[Math.Min(list.Length - 1, (int)Math.Ceiling(p * list.Length) - 1)];
        return (list.Length % 2 == 1 ? list[list.Length / 2] : (list[list.Length / 2 - 1] + list[list.Length / 2]) / 2, Percentile(.95), list[0], list[^1]);
    }

    /// <summary>和入口同一口径：入口所在目录向上能找到 Pane.App.csproj 时连开发版。</summary>
    public static bool Production(string entry)
    {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(entry)!); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Pane.App.csproj"))) return false;
        return true;
    }
}
