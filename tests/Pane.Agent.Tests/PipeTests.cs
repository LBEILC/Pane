using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using Pane.Contracts;
using Pane.Services.Agent;
using static Program;

// 管道测试（任务 200 12.4）：真实 pane.exe 对进程内的 Agent 服务。并发、中途断开、Ctrl+C、停用切换、10 MB 回复、版本与帧上限。
internal static class PipeTests
{
    public static async Task Run(string entry)
    {
        string instance = "pane102-pipe-" + Guid.NewGuid().ToString("N")[..8];
        string key = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
        var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance };
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: false);
        var completed = new System.Collections.Concurrent.ConcurrentQueue<(AgentConnection Connection, string Result)>();
        service.CallCompleted += (connection, result, _) => completed.Enqueue((connection, result));
        // 测试处理：clip_list 回显 stdin；clip_search 按参数给出指定大小的回复；clip_read 阻塞直到放行或被取消。
        var gate = New();
        var blocked = New();
        var cancelled = New();
        service.Provide(AgentCommands.ClipboardRead);
        service.Register("clip_list", (call, _) => Task.FromResult(call.Ok(w => w.WriteString("stdin", call.Request.Stdin))));
        service.Register("clip_search", (call, _) =>
        {
            int size = int.Parse(call.Args[0]);
            return Task.FromResult(call.Ok(w => w.WriteString("text", new string('x', size))));
        });
        service.Register("clip_read", async (call, token) =>
        {
            blocked.TrySetResult();
            try { await gate.Task.WaitAsync(token); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            return call.Ok(w => w.WriteString("done", call.Args[0]));
        });
        using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(key));
        service.Listen(AgentWire.PipeName(key));
        try
        {
            // 场景 1、3b：停用时三条命令正常，业务命令立即回 capability_disabled，不拉起（PANE_APP_EXE 指向不存在的文件，拉起就会变成 pane_start_failed）。
            var version = await EntryRunner.Run(entry, ["--version"], env);
            Check(version.Exit == 0 && version.Json().GetProperty("result").GetProperty("pane").GetString() == "2.1.0", "--version 经管道返回");
            Check(version.Json().GetProperty("result").GetProperty("entry").GetString() is { Length: > 0 }, "--version 带入口版本");
            var off = await EntryRunner.Run(entry, ["clip", "list"], env);
            Check(off.Exit == 4 && off.Code() == "capability_disabled" && off.Ms < 3000, "停用时 clip list 立即回 capability_disabled");
            var caps = await EntryRunner.Run(entry, ["capabilities"], env);
            Check(caps.Exit == 0 && !caps.Json().GetProperty("result").GetProperty("enabled").GetBoolean(), "停用时 capabilities.enabled 为 false");
            var guide = await EntryRunner.Run(entry, ["guide"], env);
            Check(guide.Exit == 0 && guide.Out.StartsWith("# pane：Pane 的 Agent 接口（api 1）"), "guide 输出 Markdown");
            var get = await EntryRunner.Run(entry, ["secret", "get", "X"], env);
            Check(get.Exit == 4 && get.Out.Length == 0 && get.Code(stderr: true) == "capability_disabled", "secret get 的错误写标准错误、标准输出为空");
            var none = await EntryRunner.Run(entry, [], env);
            Check(none.Exit == 2 && none.Code() == "missing_command", "不带参数报 missing_command");
            Check(completed.IsEmpty, "能力停用时的请求不进调用记录");

            // 往返耗时：Pane 已运行时单次调用（含创建入口进程）。
            var samples = new List<double>();
            for (int i = 0; i < 65; i++) { var r = await EntryRunner.Run(entry, ["--version"], env); Check(r.Exit == 0, "往返样本成功"); if (i >= 5) samples.Add(r.Ms); }
            var small = EntryRunner.Stats(samples);
            Console.WriteLine($"MEASURE roundtrip --version n=60 median={small.Median:F1}ms p95={small.P95:F1}ms min={small.Min:F1}ms max={small.Max:F1}ms");

            // 停用 / 启用即时生效。
            service.SetEnabled(true);
            var on = await EntryRunner.Run(entry, ["clip", "list"], env);
            Check(on.Exit == 0 && on.Json().GetProperty("ok").GetBoolean(), "启用后即时可用");
            var stdin = await EntryRunner.Run(entry, ["clip", "list", "--stdin"], env, stdin: "你好\n第二行");
            Check(stdin.Json().GetProperty("result").GetProperty("stdin").GetString() == "你好\n第二行", "--stdin 内容按 UTF-8 传给 Pane");
            var tooMuch = await EntryRunner.Run(entry, ["clip", "list", "--stdin"], env, stdin: new string('a', AgentWire.MaxStdin + 1));
            Check(tooMuch.Exit == 2 && tooMuch.Code() == "invalid_argument", "标准输入超过 1 MB 报 invalid_argument");
            var emptyIn = await EntryRunner.Run(entry, ["clip", "list", "--stdin"], env, stdin: "");
            Check(emptyIn.Exit == 2 && emptyIn.Code() == "stdin_unavailable", "标准输入为空报 stdin_unavailable");
            await Task.Delay(100);
            var call = completed.LastOrDefault();
            Check(call.Result == "ok" && call.Connection?.Caller is { } caller && caller.Chain.Count > 0
                && caller.Chain[0].Equals(Path.GetFileName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase), "调用方链从入口的父进程开始，去掉 pane.exe");
            Console.WriteLine("INFO caller chain=" + string.Join(" > ", call.Connection!.Caller!.Chain) + " label=" + call.Connection.Caller.Label);

            // 切换中的请求：每条要么 capability_disabled，要么成功，不挂起、不出现别的结果。
            using (var toggling = new CancellationTokenSource())
            {
                var flip = Task.Run(async () => { bool value = false; while (!toggling.IsCancellationRequested) { service.SetEnabled(value = !value); await Task.Delay(15); } });
                var runs = Enumerable.Range(0, 16).Select(_ => EntryRunner.Run(entry, ["clip", "list"], env)).ToArray();
                var results = await Task.WhenAll(runs);
                toggling.Cancel(); await flip;
                Check(results.All(r => (r.Exit == 0 && r.Json().GetProperty("ok").GetBoolean()) || (r.Exit == 4 && r.Code() == "capability_disabled")), "停用启用切换中的请求结果确定");
                Console.WriteLine($"INFO toggle results ok={results.Count(r => r.Exit == 0)} disabled={results.Count(r => r.Exit == 4)}");
            }
            service.SetEnabled(true);

            // 并发：一条请求阻塞（替身挂起，相当于等确认）时，另外 8 个入口同时运行 --version 照常完成。
            var holding = EntryRunner.Run(entry, ["clip", "read", "held"], env);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => EntryRunner.Run(entry, ["--version"], env)));
            Check(parallel.All(r => r.Exit == 0), "阻塞期间并发请求都成功");
            Console.WriteLine($"MEASURE concurrent-while-blocked n=8 max={parallel.Max(r => r.Ms):F1}ms");
            Check(parallel.Max(r => r.Ms) < 3000, "阻塞期间并发请求不被拖慢");
            Check(!holding.IsCompleted, "阻塞的请求仍在等");
            gate.SetResult();
            var held = await holding;
            Check(held.Exit == 0 && held.Json().GetProperty("result").GetProperty("done").GetString() == "held", "放行后阻塞的请求拿到结果");

            // 中途断开：调用方被结束 → Pane 立即停止这次处理，记 aborted。
            gate = New(); blocked = New(); cancelled = New();
            completed.Clear();
            try
            {
                await EntryRunner.Run(entry, ["clip", "read", "killed"], env, started: async process =>
                {
                    await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    process.Kill();
                });
            }
            catch (InvalidOperationException) { }
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitFor(() => completed.Any(c => c.Result == "aborted"), "中途断开记 aborted");

            // 场景 15：等待中按 Ctrl+C（这里发 Ctrl+Break 给入口所在的新进程组）→ 退出码 130，Pane 记 aborted。
            if (EntryRunner.HasConsole())
            {
                blocked = New(); cancelled = New(); completed.Clear();
                var interrupted = await EntryRunner.Run(entry, ["clip", "read", "ctrl-c"], env, group: true, started: async process =>
                {
                    await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Check(EntryRunner.CtrlBreak(process.Id), "发出 Ctrl+Break");
                });
                Check(interrupted.Exit == 130 && interrupted.Code(stderr: true) == "interrupted" && interrupted.Out.Length == 0, "Ctrl+C 退出码 130、标准错误写 interrupted");
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitFor(() => completed.Any(c => c.Result == "aborted"), "Ctrl+C 后 Pane 记 aborted");
            }
            else Console.WriteLine("SKIP ctrl-c：测试进程没有控制台，无法发送控制台事件");
            gate.TrySetResult();

            // 超大回复：10 MB 文字照常返回；超过 16 MiB 改回 response_too_large。
            var big = await EntryRunner.Run(entry, ["clip", "search", (10 * 1024 * 1024).ToString()], env);
            Check(big.Exit == 0 && big.Out.Length > 10 * 1024 * 1024 && big.Json().GetProperty("result").GetProperty("text").GetString()!.Length == 10 * 1024 * 1024, "10 MB 回复完整");
            var mb = new List<double>();
            for (int i = 0; i < 12; i++) { var r = await EntryRunner.Run(entry, ["clip", "search", (1024 * 1024).ToString()], env); if (i >= 2) mb.Add(r.Ms); }
            var oneMb = EntryRunner.Stats(mb);
            Console.WriteLine($"MEASURE roundtrip 1MB n=10 median={oneMb.Median:F1}ms p95={oneMb.P95:F1}ms; 10MB once={big.Ms:F1}ms");
            var huge = await EntryRunner.Run(entry, ["clip", "search", (17 * 1024 * 1024).ToString()], env);
            Check(huge.Exit == 4 && huge.Code() == "response_too_large", "超过 16 MiB 回 response_too_large");

            // 协议：v 高于本版回 version_mismatch（按 v=1 的帧写）；收到超限长度直接断开。
            using (var pipe = new NamedPipeClientStream(".", AgentWire.PipeName(key), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await pipe.ConnectAsync(2000);
                await AgentWire.WriteFrameAsync(pipe, AgentWire.Encode(new AgentRequest(AgentWire.NewId(), ["--version"], null, "9.0.0", 1, null, null, V: 2)), default);
                var frame = AgentWire.Decode((await AgentWire.ReadFrameAsync(pipe, default))!);
                Check(frame.V == 1 && frame.Response!.Exit == 6 && frame.Response.Stdout!.Contains("version_mismatch"), "高版本请求回 version_mismatch");
            }
            using (var pipe = new NamedPipeClientStream(".", AgentWire.PipeName(key), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await pipe.ConnectAsync(2000);
                var header = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(header, AgentWire.MaxFrame + 1u);
                await pipe.WriteAsync(header);
                var buffer = new byte[16];
                using var limit = new CancellationTokenSource(3000);
                int read;
                try { read = await pipe.ReadAsync(buffer, limit.Token); } catch (IOException) { read = 0; }
                Check(read == 0, "超限帧长度直接断开");
            }
            var after = await EntryRunner.Run(entry, ["--version"], env);
            Check(after.Exit == 0, "坏连接之后服务照常");
            Check(service.Listening, "仍在监听");
            Console.WriteLine("PASS pipe tests");
        }
        finally { gate.TrySetResult(); await service.DisposeAsync(); }
    }

    // 续延异步执行，免得置位时把测试代码内联到管道线程上。
    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task WaitFor(Func<bool> condition, string name)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < 3000) await Task.Delay(20);
        Check(condition(), name);
    }
}
