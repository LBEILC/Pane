using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Pane.Services.Agent;

namespace Pane.Cli;

// pane.exe：读命令行和工作目录，必要时读标准输入，经专用管道交给运行中的 Pane，把回复原样写出、按回复设退出码。
// 只认 --、--stdin、--timeout 三个和转话有关的记号（另看一眼命令名和 --pretty，用来定读超时和自己报错的格式）。
internal static class Program
{
    static readonly CancellationTokenSource interrupt = new();

    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // 任务 163：不弹系统错误框（ProcessErrorMode 在模块初始化时已关掉），异常写标准错误，退出码 7。
            try { WriteRaw(Console.OpenStandardError(), Crash(e.ExceptionObject as Exception)); } catch { }
            Environment.Exit(7);
        };
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; interrupt.Cancel(); };
        try { return new Entry(args, interrupt.Token).Run(); }
        catch (Exception error) { WriteRaw(Console.OpenStandardError(), Crash(error)); return 7; }
    }

    static string Crash(Exception? error) =>
        EntryText.Error("internal_error", false, null, null, error?.GetType().Name ?? "Exception") + (error?.ToString() ?? "") + "\n";

    internal static void WriteRaw(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes);
        stream.Flush();
    }

    /// <summary>写出含密钥值的文本（secret get），写完把字节缓冲区和字符串本身清零，不在 pane.exe 里留副本（任务 200 7.5）。</summary>
    internal static void WriteSecret(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        try { stream.Write(bytes); stream.Flush(); }
        finally { Array.Clear(bytes); Scrub(text); }
    }

    /// <summary>
    /// 把从管道解出的字符串原地清零。只用于本进程从 JSON 新解出的字符串（不是字面量、不是驻留的），
    /// 写完即弃；空串是共享的字面量，跳过。
    /// </summary>
    internal static unsafe void Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        fixed (char* chars = text) new Span<char>(chars, text.Length).Clear();
    }
}

internal sealed class Entry(string[] args, CancellationToken interrupt)
{
    readonly string[] argv = args.TakeWhile(a => a != "--").ToArray();
    readonly string[]? child = Array.IndexOf(args, "--") is int dash and >= 0 ? args[(dash + 1)..] : null;
    bool Pretty => argv.Contains("--pretty");
    // secret get / secret run 的标准输出属于值或子进程，它们自己的错误一律写标准错误（4.2）。
    bool Raw => argv.Length >= 2 && argv[0] == "secret" && argv[1] is "get" or "run";
    bool IsGet => argv.Length >= 2 && argv[0] == "secret" && argv[1] == "get";
    // secret run 在子进程启动前的任何错误（Pane 回的和入口自己的），退出码统一改为 125（4.5、4.6 末段）；Ctrl+C 仍是 130。
    bool IsRun => argv.Length >= 2 && argv[0] == "secret" && argv[1] == "run";
    // 读超时：可能要用户确认或耗时的命令 180 秒（给了 --timeout 取 max(180, timeout+30)），其余 30 秒（3.4）。
    TimeSpan ReadTimeout
    {
        get
        {
            bool longer = argv.Length >= 2 && ((argv[0] == "secret" && (argv[1] is "get" or "run" or "remove" or "test" || (argv[1] == "add" && argv.Contains("--replace"))))
                || (argv[0] == "clip" && argv[1] == "read" && argv.Contains("--fetch")));
            if (!longer) return TimeSpan.FromSeconds(30);
            int index = Array.IndexOf(argv, "--timeout");
            int seconds = 180;
            if (index >= 0 && index + 1 < argv.Length && int.TryParse(argv[index + 1], out int timeout) && timeout > 0)
                seconds = Math.Max(180, Math.Min(timeout, 86400) + 30);
            return TimeSpan.FromSeconds(seconds);
        }
    }

    static string EntryVersion
    {
        get
        {
            var version = typeof(Entry).Assembly.GetName().Version;
            return version == null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        }
    }

    // 开发目录里（向上能找到 Pane.App.csproj）的入口连开发版，否则连正式版；PANE_INSTANCE 区分测试实例。和 RuntimeMode 同一口径。
    static bool Production
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "Pane.App.csproj"))) return false;
            return true;
        }
    }

    int Fail(string code, IReadOnlyList<KeyValuePair<string, object?>>? details = null, params object?[] values)
    {
        string text = EntryText.Error(code, Pretty, details, null, values);
        // 第 6 类连接错误等入口自己的错误：普通命令写标准输出（和 Pane 的错误一样），原始输出命令写标准错误。
        Program.WriteRaw(Raw || code == "interrupted" ? Console.OpenStandardError() : Console.OpenStandardOutput(), text);
        return RunExit(AgentErrors.ExitCode(code));
    }

    /// <summary>secret run 启动子进程前的错误统一用 125；126、127、130 原样。</summary>
    int RunExit(int exit) => IsRun && exit is not (0 or 126 or 127 or 130) ? 125 : exit;

    int Interrupted()
    {
        Program.WriteRaw(Console.OpenStandardError(), EntryText.Error("interrupted", false, null, null));
        return 130;
    }

    public int Run()
    {
        string? stdin = null;
        if (argv.Contains("--stdin"))
        {
            if (!Console.IsInputRedirected) return Fail("stdin_unavailable");
            using var input = Console.OpenStandardInput();
            var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = input.Read(chunk)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > AgentWire.MaxStdin)
                    return Fail("invalid_argument", [new("argument", "--stdin")], "--stdin", EntryText.StdinTooLarge());
            }
            stdin = new UTF8Encoding(false).GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
            if (stdin.Length == 0) return Fail("stdin_unavailable");
        }
        string key = AgentWire.InstanceKey(Production, Environment.GetEnvironmentVariable("PANE_INSTANCE"), Environment.UserName);
        var connected = Connect(key, out string? failure);
        if (connected == null) return failure == "interrupted" ? Interrupted() : Fail(failure!);
        var request = new AgentRequest(AgentWire.NewId(), argv, Environment.CurrentDirectory, EntryVersion, Environment.ProcessId, stdin,
            child == null ? null : new AgentChild(child.Length > 0 ? Path.GetFileName(child[0]) : "", Math.Max(0, child.Length - 1)));
        int exit; AgentRunPlan? plan;
        // 先断开管道再运行子进程：Pane 那边这次请求到此结束（调用记录已写），不必等子进程。
        using (connected) (exit, plan) = Exchange(connected, request).GetAwaiter().GetResult();
        if (plan == null) return exit;
        try
        {
            if (child is not { Length: > 0 } || child[0].Length == 0) return Fail("internal_error", null, "run");
            return ChildRunner.Run(child, plan, (code, details, values) => Fail(code, details, values));
        }
        finally
        {
            foreach (var value in plan.Env.Values) Program.Scrub(value);
            foreach (var (_, value) in plan.Mask) Program.Scrub(value);
        }
    }

    // ---------------- 连接与拉起（3.4） ----------------

    NamedPipeClientStream? TryConnect(string name, out bool elevated)
    {
        elevated = false;
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { pipe.Connect(200); return pipe; }
        catch (TimeoutException) { }
        // 管理员身份的 Pane 和普通权限的入口（或反过来）：拒绝访问，不拉起（会撞单实例互斥体）。
        catch (UnauthorizedAccessException) { elevated = true; }
        catch (IOException) { }
        pipe.Dispose();
        return null;
    }

    static bool Exists(string mutex)
    {
        try { if (Mutex.TryOpenExisting(mutex, out var handle)) { handle.Dispose(); return true; } return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    static TimeSpan StartTimeout =>
        int.TryParse(Environment.GetEnvironmentVariable("PANE_AGENT_START_TIMEOUT"), out int seconds) && seconds is >= 5 and <= 120
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(15);

    NamedPipeClientStream? Connect(string key, out string? failure)
    {
        failure = null;
        string name = AgentWire.PipeName(key);
        string instanceMutex = AgentWire.InstanceMutex(key);
        var watch = Stopwatch.StartNew();
        NamedPipeClientStream? pipe = null;
        bool elevated = false;
        // 1. 先查单实例互斥体（任务 200 3.4）：不存在说明 Pane 没在运行，跳过 200 ms 首探直接拉起；
        //    存在（含权限不足打不开）说明 Pane 已运行或正在启动，先首探。
        bool running = Exists(instanceMutex);
        if (running)
        {
            pipe = TryConnect(name, out elevated);
            if (pipe != null) return pipe;
            if (elevated) { failure = "pane_elevated"; return null; }
            // 首探期间原实例可能刚退出，再看一次决定是否需要拉起。
            running = Exists(instanceMutex);
        }
        var deadline = StartTimeout;
        Mutex? launchLock = null;
        Microsoft.Win32.SafeHandles.SafeProcessHandle? started = null;
        try
        {
            // 2. 单实例互斥体仍在：Pane 正在启动（或别的入口刚拉起了它），只等待；不在则取拉起短锁后拉起。
            if (!running)
            {
                launchLock = new Mutex(false, AgentWire.LaunchMutex(key));
                bool owned;
                try { owned = launchLock.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
                if (!owned) { launchLock.Dispose(); launchLock = null; }
                // 取到拉起锁后再看一次单实例互斥体，别的入口可能刚拉起完；仍不存在直接拉起，不做 200 ms 首探。
                else if (!Exists(instanceMutex))
                {
                    string? exe = PaneLauncher.Find(AppContext.BaseDirectory);
                    if (exe == null) { failure = "pane_start_failed"; return null; }
                    try { started = PaneLauncher.Start(exe); }
                    catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException) { failure = "pane_start_failed"; return null; }
                }
                else
                {
                    // 别的入口刚拉起，立刻探一次；连不上再走重连退避。
                    pipe = TryConnect(name, out elevated);
                    if (pipe != null) return pipe;
                    if (elevated) { failure = "pane_elevated"; return null; }
                }
            }
            int[] backoff = [30, 60, 100, 150];
            int attempt = 0, afterExit = -1;
            while (true)
            {
                if (interrupt.IsCancellationRequested) { failure = "interrupted"; return null; }
                if (watch.Elapsed >= deadline) { failure = "pane_start_timeout"; return null; }
                if (interrupt.WaitHandle.WaitOne(backoff[Math.Min(attempt, backoff.Length - 1)])) { failure = "interrupted"; return null; }
                attempt++;
                pipe = TryConnect(name, out elevated);
                if (pipe != null) return pipe;
                if (elevated) { failure = "pane_elevated"; return null; }
                if (started != null && afterExit < 0 && PaneLauncher.ExitCode(started) is int code)
                {
                    // 拉起的进程在管道可连之前就退出：非 0（便携目录只读、启动出错）立即失败；
                    // 0 多半是撞上了刚启动的已有实例，再试几次。
                    if (code != 0) { failure = "pane_start_failed"; return null; }
                    afterExit = attempt;
                }
                if (afterExit >= 0 && attempt - afterExit >= 3 && !Exists(instanceMutex)) { failure = "pane_start_failed"; return null; }
            }
        }
        finally
        {
            started?.Dispose();
            if (launchLock != null) { launchLock.ReleaseMutex(); launchLock.Dispose(); }
        }
    }

    // ---------------- 转话（3.2） ----------------

    async Task<(int Exit, AgentRunPlan? Run)> Exchange(NamedPipeClientStream pipe, AgentRequest request)
    {
        var timeout = ReadTimeout;
        using var timer = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, interrupt);
        try
        {
            await AgentWire.WriteFrameAsync(pipe, AgentWire.Encode(request), linked.Token).ConfigureAwait(false);
            while (true)
            {
                var payload = await AgentWire.ReadFrameAsync(pipe, linked.Token).ConfigureAwait(false);
                if (payload == null) return (Fail("pane_unreachable"), null);
                AgentFrame frame;
                // 帧里可能有密钥值（get 的值、run 的 env）：解出后立即清零原始字节。
                try { frame = AgentWire.Decode(payload); }
                finally { Array.Clear(payload); }
                if (frame.Type == "waiting")
                {
                    Program.WriteRaw(Console.OpenStandardError(), (frame.Message ?? "") + "\n");
                    continue;
                }
                if (frame.Type != "response" || frame.Response == null) continue;
                var response = frame.Response;
                // secret run 成功：Pane 回注入的变量和遮罩表，由入口拉起子进程（7.4）。
                if (response.Run != null) return (0, response.Run);
                if (response.Stdout != null)
                {
                    if (IsGet) Program.WriteSecret(Console.OpenStandardOutput(), response.Stdout);
                    else Program.WriteRaw(Console.OpenStandardOutput(), response.Stdout);
                }
                if (response.Stderr != null) Program.WriteRaw(Console.OpenStandardError(), response.Stderr);
                return (RunExit(response.Exit), null);
            }
        }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested)
        {
            // Ctrl+C：能写就先写一帧取消再断开；Pane 收到取消或发现断开都视同取消。
            try
            {
                using var quick = new CancellationTokenSource(200);
                await AgentWire.WriteFrameAsync(pipe, AgentWire.EncodeCancel(request.Id), quick.Token).ConfigureAwait(false);
            }
            catch { }
            return (Interrupted(), null);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            return (Fail("pane_no_response", [new("seconds", (int)timeout.TotalSeconds)], (int)timeout.TotalSeconds), null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or EndOfStreamException)
        {
            return (Fail("pane_unreachable"), null);
        }
    }
}
