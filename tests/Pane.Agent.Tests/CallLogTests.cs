using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pane.Contracts;
using Pane.Services.Agent;
using static Program;

// PANE-108 调用记录测试（任务 200 第八节、12.2 第 14/15 项）：
// 覆盖生命周期与启停保留、字段与分页、90 天/10000 条保留与压缩、半截行与损坏行恢复、
// 高并发不串行不丢行、aborted 场景，以及绝不记录假 key/正文/子进程参数的无泄露断言。
internal static class CallLogTests
{
    public static void RunUnit()
    {
        LifecycleAndRetentionAcrossRestart();
        FieldsAndFormatting();
        PaginationAndChangedEvent();
        ClockAdvanceAndDailyCompaction();
        MaxEntries10000AndCompaction();
        CorruptLinesAndHalfWrittenRecovery();
        ConcurrentRecordNoLossNoInterleave();
        Console.WriteLine("PASS call-log unit tests");
    }

    public static async Task RunEndToEnd(string entry)
    {
        string dataDir = Directory.CreateTempSubdirectory("pane108-e2e-").FullName;
        string instance = "pane108-e2e-" + Guid.NewGuid().ToString("N")[..8];
        string key = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
        var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance };

        const string fakeKey = "sk-proj-FAKE108TESTKEY0000000000000000";
        const string fakeClipBody = "CLIP_SECRET_BODY_PANE108_NEVER_LOG";
        const string fakeMemoBody = "MEMO_PRIVATE_BODY_PANE108_NEVER_LOG";
        const string fakeStdinBody = "STDIN_BODY_PANE108_NEVER_LOG";
        const string fakeChildArg = "--secret-arg-pane108-never-log";
        const string fakeChildOut = "CHILD_STDOUT_PANE108_NEVER_LOG";

        var service = new AgentService("2.1.0", _ => true, () => false, enabled: false);
        using var log = new AgentCallLog(dataDir);
        service.CallCompleted += log.Record;

        var blocked = New();
        var cancelled = New();
        var release = New();
        var concurrentReady = new CountdownEvent(8);
        var concurrentGate = New();

        service.Provide(AgentCommands.ClipboardRead);
        service.Provide(AgentCommands.Secrets);
        service.Register("clip_list", (call, _) =>
        {
            call.SetCount(3);
            return Task.FromResult(call.Ok(w => w.WriteString("echo", fakeClipBody)));
        });
        service.Register("clip_search", (call, _) =>
        {
            call.SetCount(1);
            call.SetQuery(AgentCallFormat.SearchQuery(call.Args.FirstOrDefault(), ["--type text", "--app Edge"]));
            return Task.FromResult(call.Ok(w => w.WriteString("body", fakeClipBody)));
        });
        service.Register("clip_read", async (call, token) =>
        {
            string id = call.Args[0];
            if (id == "concurrent")
            {
                call.AddTarget(AgentCallFormat.ClipTarget("c-" + call.Request.Id[..6], "文字", "记事本"));
                concurrentReady.Signal();
                await concurrentGate.Task.WaitAsync(token);
                await Task.Delay(80, token);
                return call.Ok(w => w.WriteString("text", fakeClipBody));
            }
            call.AddTarget(AgentCallFormat.ClipTarget(id, "文字", "Microsoft Edge", "openai", "sk-p…0000"));
            return call.Ok(w => w.WriteBoolean("content_withheld", true));
        });
        service.Register("secret_get", (call, _) =>
        {
            call.AddTarget(AgentCallFormat.SecretTarget("sec_108", call.Args[0]));
            return Task.FromResult(new AgentOutcome(new(call.Request.Id, 0, fakeKey, null), "ok"));
        });
        service.Register("secret_run", async (call, token) =>
        {
            call.AddTarget(AgentCallFormat.SecretTarget("sec_108", "OPENAI_API_KEY"));
            if (call.Args.Contains("wait"))
            {
                blocked.TrySetResult();
                try { await release.Task.WaitAsync(token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            }
            return call.Ok(w => w.WriteString("output", fakeChildOut));
        });
        service.Register("secret_add", (call, _) =>
        {
            call.AddTarget(AgentCallFormat.SecretTarget("sec_added", "DEEPSEEK_API_KEY"));
            call.AddTarget(AgentCallFormat.ClipTarget("clip_src", "文字", "微信", "sk", "sk-a…9999"));
            return Task.FromResult(call.Ok(w => w.WriteString("memo", fakeMemoBody)));
        });

        using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(key));
        service.Listen(AgentWire.PipeName(key));
        try
        {
            // 1. 能力停用时不记录，也不建文件。
            var disabledVersion = await EntryRunner.Run(entry, ["--version"], env);
            Check(disabledVersion.Exit == 0, "停用时 --version 成功");
            var disabledClip = await EntryRunner.Run(entry, ["clip", "list"], env);
            Check(disabledClip.Exit == 4 && disabledClip.Code() == "capability_disabled", "停用时 clip list 报 capability_disabled");
            Check(!File.Exists(log.FilePath) && log.Count == 0, "停用时不产生 calls.jsonl 也不记任何条目");

            // 2. 启用后开始记录（12.2 第 14 项）。
            log.Start();
            service.SetEnabled(true);

            var rVersion = await EntryRunner.Run(entry, ["--version"], env);
            Check(rVersion.Exit == 0, "启用后 --version 成功");
            var rList = await EntryRunner.Run(entry, ["clip", "list", "--stdin"], env, stdin: fakeStdinBody);
            Check(rList.Exit == 0, "clip list 成功");
            var rSearch = await EntryRunner.Run(entry, ["clip", "search", "OpenAI"], env);
            Check(rSearch.Exit == 0, "clip search 成功");
            var rRead = await EntryRunner.Run(entry, ["clip", "read", "9a0e3c11"], env);
            Check(rRead.Exit == 0, "clip read 成功");
            var rGet = await EntryRunner.Run(entry, ["secret", "get", "OPENAI_API_KEY"], env);
            Check(rGet.Exit == 0 && rGet.Out == fakeKey, "secret get 返回测试假 key");
            var rAdd = await EntryRunner.Run(entry, ["secret", "add"], env);
            Check(rAdd.Exit == 0, "secret add 成功");
            var rRun = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "python.exe", fakeChildArg, fakeKey], env);
            Check(rRun.Exit == 0, "secret run 成功");
            var rUnknown = await EntryRunner.Run(entry, [fakeKey], env);
            Check(rUnknown.Exit == 2 && rUnknown.Code() == "unknown_command", "未知命令报 unknown_command");

            // 3. 中途断开记 aborted（带命令、子程序名和已登记的目标）。
            try
            {
                await EntryRunner.Run(entry, ["secret", "run", "wait", "--", "node.exe", fakeChildArg], env, started: async process =>
                {
                    await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    process.Kill();
                });
            }
            catch (InvalidOperationException) { }
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitFor(() => log.Page(20).Any(c => c.Result == "aborted" && c.Program == "node.exe"), "强杀入口后调用记录记 aborted 且含 Program 与 Targets");
            var killedRecord = log.Page(20).First(c => c.Result == "aborted" && c.Program == "node.exe");
            Check(killedRecord.Command == "secret run" && killedRecord.Targets.Count == 1 && killedRecord.Targets[0].Label == "OPENAI_API_KEY",
                "aborted 记录保留 Command、Program 与已登记的目标");

            // 4. 12.2 第 15 项：等待中 Ctrl+Break（等价 Ctrl+C）→ 退出码 130，Pane 记 aborted。
            if (EntryRunner.HasConsole())
            {
                blocked = New(); cancelled = New();
                var interrupted = await EntryRunner.Run(entry, ["secret", "run", "wait", "--", "pwsh.exe", fakeChildArg], env, group: true, started: async process =>
                {
                    await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Check(EntryRunner.CtrlBreak(process.Id), "向等待中的入口发 Ctrl+Break");
                });
                Check(interrupted.Exit == 130 && interrupted.Code(stderr: true) == "interrupted", "Ctrl+Break 退出码 130");
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitFor(() => log.Page(20).Any(c => c.Result == "aborted" && c.Program == "pwsh.exe"), "Ctrl+Break 后 calls.jsonl 记 aborted");
            }
            release.TrySetResult();

            // 5. 并发端到端请求：8 个同时进入、同时放行完成，不串行、不丢行。
            int countBeforeConcurrent = log.Count;
            var watch = Stopwatch.StartNew();
            var parallelTasks = Enumerable.Range(0, 8)
                .Select(_ => EntryRunner.Run(entry, ["clip", "read", "concurrent"], env))
                .ToArray();
            Check(concurrentReady.Wait(TimeSpan.FromSeconds(10)), "8 个并发请求同时到达处理屏障");
            concurrentGate.SetResult();
            var parallelResults = await Task.WhenAll(parallelTasks);
            watch.Stop();
            Check(parallelResults.All(r => r.Exit == 0), "8 个并发请求全部成功");
            await WaitFor(() => log.Count == countBeforeConcurrent + 8, "并发请求全部写入调用记录，一条不丢");

            // 6. 校验每类命令字段与磁盘文件内容，并做无泄露断言。
            var all = log.Page(100);
            Check(all.Any(c => c.Command == "version" && c.Result == "ok" && c.Program == null && c.Query == null), "version 记录字段正确");
            Check(all.Any(c => c.Command == "clip list" && c.Count == 3 && c.Targets.Count == 0), "clip list 只记条数不逐条记目标");
            Check(all.Any(c => c.Command == "clip search" && c.Count == 1 && c.Query == "OpenAI --type text --app Edge"), "clip search 记搜索词与筛选参数");
            Check(all.Any(c => c.Command == "clip read" && c.Targets.Any(t => t.Kind == AgentTargetKind.Clip && t.Id == "9a0e3c11" && t.Label == "文字 · Microsoft Edge (openai sk-p…0000)")),
                "clip read 敏感条目记类型/来源/kind/hint");
            Check(all.Any(c => c.Command == "secret run" && c.Result == "ok" && c.Program == "python.exe" && c.Targets.Any(t => t.Kind == AgentTargetKind.Secret && t.Label == "OPENAI_API_KEY")),
                "secret run 记 Program 与密钥目标");
            Check(all.Any(c => c.Command == "unknown" && c.Result == "unknown_command"), "未知命令记 unknown，不记原始输入");
            Check(all.All(c => c.Caller.Count > 0 && !string.IsNullOrWhiteSpace(c.CallerLabel) && c.DurationMs >= 0), "每条记录都含调用方链、归类名称和非负耗时");

            string raw = File.ReadAllText(log.FilePath, Encoding.UTF8);
            string[] lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Check(lines.Length == log.Count, $"calls.jsonl 行数与内存一致：{lines.Length} vs {log.Count}");
            foreach (string line in lines) Check(AgentCallLog.TryParseLine(line, out _), "calls.jsonl 每一行都是合法独立 JSON");

            Check(!raw.Contains(fakeKey, StringComparison.Ordinal), "calls.jsonl 绝不出现测试假 key");
            Check(!raw.Contains(fakeClipBody, StringComparison.Ordinal), "calls.jsonl 绝不出现剪贴板正文");
            Check(!raw.Contains(fakeMemoBody, StringComparison.Ordinal), "calls.jsonl 绝不出现备忘录正文");
            Check(!raw.Contains(fakeStdinBody, StringComparison.Ordinal), "calls.jsonl 绝不出现 stdin 正文");
            Check(!raw.Contains(fakeChildArg, StringComparison.Ordinal), "calls.jsonl 绝不出现子进程参数");
            Check(!raw.Contains(fakeChildOut, StringComparison.Ordinal), "calls.jsonl 绝不出现子进程输出");

            // 7. 停用后保留磁盘记录，不再记录新请求。
            int savedCount = log.Count;
            service.SetEnabled(false);
            log.Stop();
            var afterStop = await EntryRunner.Run(entry, ["--version"], env);
            Check(afterStop.Exit == 0, "停用后 --version 照常返回");
            Check(log.Count == 0 && File.Exists(log.FilePath), "停用后释放内存但保留 calls.jsonl");
            log.Start();
            Check(log.Count == savedCount, "重新启用后完整读回停用前的调用记录");
            Console.WriteLine($"PASS call-log e2e count={log.Count} concurrent8Ms={watch.ElapsedMilliseconds}");
        }
        finally
        {
            concurrentGate.TrySetResult();
            release.TrySetResult();
            await service.DisposeAsync();
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    static void LifecycleAndRetentionAcrossRestart()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-life-").FullName;
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)));
            using (var log = new AgentCallLog(dir, clock))
            {
                Check(log.FilePath == Path.Combine(dir, "agent", "calls.jsonl"), "路径为 <数据目录>\\agent\\calls.jsonl");
                // 未 Start（能力停用）时不记录，不建文件。
                log.Record(MakeConnection(["--version"], clock.GetLocalNow()), "ok", TimeSpan.FromMilliseconds(5));
                Check(!File.Exists(log.FilePath) && log.Count == 0, "停用态不记且不创建文件");

                log.Start();
                // Caller == null（停用时的请求）或 result == capability_disabled 一律不记。
                log.Record(MakeConnection(["clip", "list"], clock.GetLocalNow(), withCaller: false), "ok", TimeSpan.FromMilliseconds(2));
                log.Record(MakeConnection(["clip", "list"], clock.GetLocalNow()), "capability_disabled", TimeSpan.FromMilliseconds(2));
                Check(log.Count == 0 && !File.Exists(log.FilePath), "停用请求与 capability_disabled 绝不记录");

                // 正常记录一条。
                log.Record(MakeConnection(["--version"], clock.GetLocalNow()), "ok", TimeSpan.FromMilliseconds(12));
                Check(log.Count == 1 && File.Exists(log.FilePath), "启用后记录成功并追加写入 calls.jsonl");

                // Stop 释放内存但保留磁盘文件，停用期间不再记录。
                log.Stop();
                Check(!log.IsActive && log.Count == 0 && log.Page(10).Count == 0 && File.Exists(log.FilePath), "Stop 后释放内存但保留磁盘文件");
                clock.Advance(TimeSpan.FromSeconds(10));
                log.Record(MakeConnection(["guide"], clock.GetLocalNow()), "ok", TimeSpan.FromMilliseconds(3));
                Check(log.Count == 0, "Stop 后不记录新请求");

                // 再次 Start 读回之前保存的 1 条。
                log.Start();
                Check(log.Count == 1 && log.Page(10)[0].Command == "version", "再次 Start 读回原有记录");
            }

            // 模拟 Pane 重启，再次加载。
            using (var reopened = new AgentCallLog(dir, clock))
            {
                reopened.Start();
                Check(reopened.Count == 1 && reopened.Page(10)[0].Command == "version", "重启后完整加载");
                reopened.Clear();
                Check(reopened.Count == 0 && !File.Exists(reopened.FilePath), "Clear 清空内存与磁盘文件");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static void FieldsAndFormatting()
    {
        // 验证目标和查询格式工具（第八节口径）。
        var normalClip = AgentCallFormat.ClipTarget("c1", "文字", "微信");
        Check(normalClip.Kind == AgentTargetKind.Clip && normalClip.Id == "c1" && normalClip.Label == "文字 · 微信", "普通剪贴板目标格式");
        var sensitiveClip = AgentCallFormat.ClipTarget("c2", "文字", "Microsoft Edge", "openai", "sk-p…ab12");
        Check(sensitiveClip.Label == "文字 · Microsoft Edge (openai sk-p…ab12)", "敏感剪贴板目标带 kind 和 hint");
        var noAppClip = AgentCallFormat.ClipTarget("c3", "图片", null);
        Check(noAppClip.Label == "图片", "无来源应用时不带多余分隔符");

        string longTitle = new string('标', 39) + "😀超出部分";
        var noteTarget = AgentCallFormat.NoteTarget("n1", longTitle);
        Check(noteTarget.Kind == AgentTargetKind.Note && noteTarget.Label.Length == 39, "备忘录标题截断 40 字且不切半 UTF-16 代理对");

        var secretTarget = AgentCallFormat.SecretTarget("sec_1", "OPENAI_API_KEY");
        Check(secretTarget.Kind == AgentTargetKind.Secret && secretTarget.Label == "OPENAI_API_KEY", "密钥目标只含 id 和名字");

        string longQuery = new string('词', 120);
        string? formattedQuery = AgentCallFormat.SearchQuery(longQuery, ["--type code", "--app VSCode"]);
        Check(formattedQuery == new string('词', 100) + " --type code --app VSCode", "搜索词截断到 100 字并保留筛选参数");
        Check(AgentCallFormat.SearchQuery("   ", null) == null, "空搜索返回 null");

        string dir = Directory.CreateTempSubdirectory("pane108-fields-").FullName;
        try
        {
            var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 11, 30, 0, TimeSpan.FromHours(8)));
            using var log = new AgentCallLog(dir, clock);
            log.Start();

            // secret run 带完整路径时只保留文件名；非 secret run 即使带 Child 也必须 Program == null。
            var runConn = MakeConnection(["secret", "run", "OPENAI_API_KEY"], clock.GetLocalNow(),
                child: new AgentChild(@"C:\Users\你\venv\python.exe", 5),
                caller: new AgentCaller(["bash.exe", "node.exe", "claude.exe"], "claude.exe"));
            runConn.Command = "secret run";
            runConn.AddTarget(secretTarget);
            log.Record(runConn, "ok", TimeSpan.FromMilliseconds(42.6));

            var nonRunConn = MakeConnection(["clip", "read", "c1"], clock.GetLocalNow(),
                child: new AgentChild("should-not-record.exe", 1),
                caller: AgentCaller.Elevated);
            nonRunConn.Command = "clip read";
            nonRunConn.AddTarget(normalClip);
            log.Record(nonRunConn, "ok", TimeSpan.FromMilliseconds(7));

            var unknownConn = MakeConnection(["sk-proj-SHOULD_NOT_BE_LOGGED_1234567890"], clock.GetLocalNow(), caller: AgentCaller.Unknown);
            log.Record(unknownConn, "unknown_command", TimeSpan.FromMilliseconds(1));

            var page = log.Page(10);
            Check(page.Count == 3, "写入 3 条记录");
            var runItem = page.First(c => c.Command == "secret run");
            Check(runItem.Program == "python.exe" && runItem.DurationMs == 43 && runItem.Caller.SequenceEqual(["bash.exe", "node.exe", "claude.exe"]) && runItem.CallerLabel == "claude.exe",
                "secret run 字段齐全且 Program 只留文件名");
            var clipItem = page.First(c => c.Command == "clip read");
            Check(clipItem.Program == null && clipItem.Caller.SequenceEqual(["elevated"]) && clipItem.CallerLabel == "elevated",
                "非 secret run 的 Program 为 null，elevated 调用方正确");
            var unknownItem = page.First(c => c.Result == "unknown_command");
            Check(unknownItem.Command == "unknown" && unknownItem.Caller.SequenceEqual(["unknown"]), "未知命令不落盘原始 argv[0]");
            Check(!File.ReadAllText(log.FilePath).Contains("SHOULD_NOT_BE_LOGGED"), "磁盘文件不含未知命令里的假 key");
        }
        finally { Directory.Delete(dir, true); }
    }

    static void PaginationAndChangedEvent()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-page-").FullName;
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.FromHours(8));
            var clock = new FakeClock(t0);
            using var log = new AgentCallLog(dir, clock);
            int changedCount = 0;
            // 在 Changed 回调里重入调用 Page / Count，验证不死锁。
            log.Changed += (_, _) => { changedCount++; _ = log.Count; _ = log.Page(1); };
            log.Start();

            // 故意以乱序时间写入（模拟并发请求先到后完成），验证分页严格按 At 从新到旧。
            var times = new[] { t0.AddSeconds(1), t0.AddSeconds(5), t0.AddSeconds(3), t0.AddSeconds(2), t0.AddSeconds(4) };
            for (int i = 0; i < times.Length; i++)
            {
                var conn = MakeConnection(["--version"], times[i], id: $"id-{i}");
                log.Record(conn, "ok", TimeSpan.FromMilliseconds(i + 1));
            }
            Check(changedCount == 5 && log.Count == 5, "每次写入触发 Changed 且计数准确");
            Check(log.Page(0).Count == 0 && log.Page(-1).Count == 0, "max <= 0 返回空");

            var p1 = log.Page(2);
            Check(p1.Count == 2 && p1[0].At == t0.AddSeconds(5) && p1[1].At == t0.AddSeconds(4), "第一页返回最新两条");
            var p2 = log.Page(2, p1[^1].At);
            Check(p2.Count == 2 && p2[0].At == t0.AddSeconds(3) && p2[1].At == t0.AddSeconds(2), "第二页续翻不重不漏");
            var p3 = log.Page(2, p2[^1].At);
            Check(p3.Count == 1 && p3[0].At == t0.AddSeconds(1), "第三页返回最旧一条");
            var p4 = log.Page(2, p3[^1].At);
            Check(p4.Count == 0, "翻到底返回空");

            log.Clear();
            Check(changedCount == 6 && log.Count == 0, "Clear 触发 Changed");
        }
        finally { Directory.Delete(dir, true); }
    }

    static void ClockAdvanceAndDailyCompaction()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-clock-").FullName;
        try
        {
            var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.FromHours(8));
            var clock = new FakeClock(start);
            using (var log = new AgentCallLog(dir, clock))
            {
                log.Start();
                log.Record(MakeConnection(["--version"], clock.GetLocalNow(), id: "day0"), "ok", TimeSpan.FromMilliseconds(1));

                // 拨快 50 天写第二条。
                clock.Advance(TimeSpan.FromDays(50));
                log.Record(MakeConnection(["guide"], clock.GetLocalNow(), id: "day50"), "ok", TimeSpan.FromMilliseconds(2));

                // 拨快到第 89 天：day0 仍在 90 天内，两条都保留。
                clock.Advance(TimeSpan.FromDays(39));
                Check(log.Count == 2, "89 天时两条均未过期");

                // 再拨快 2 天到第 91 天：每日定时器自动触发压缩，day0 从内存与磁盘同时删除。
                clock.Advance(TimeSpan.FromDays(2));
                Check(log.Count == 1 && log.Page(10)[0].Id == "day50", "91 天后每日定时压缩删掉超过 90 天的记录");
                string[] lines = File.ReadAllLines(log.FilePath, Encoding.UTF8);
                Check(lines.Length == 1 && lines[0].Contains("\"day50\"") && !lines[0].Contains("\"day0\""), "磁盘 calls.jsonl 已被每日压缩重写");
            }

            // 再拨快 100 天后重启（Pane 启动时压缩）：剩余条目也过期，磁盘清空。
            clock.Advance(TimeSpan.FromDays(100));
            using (var restarted = new AgentCallLog(dir, clock))
            {
                restarted.Start();
                Check(restarted.Count == 0 && !File.Exists(restarted.FilePath), "启动时压缩清掉全部过期记录");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static void MaxEntries10000AndCompaction()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-max-").FullName;
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(8));
            var clock = new FakeClock(t0.AddSeconds(10500));
            string path = Path.Combine(dir, "agent", "calls.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // 预写入 10250 条合法记录，验证启动时压缩裁剪到精确 10000 条（删最旧 250 条）。
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                for (int i = 0; i < 10250; i++)
                {
                    var call = new AgentCall($"call-{i:D5}", t0.AddSeconds(i), "clip list", "ok", 1, ["pwsh.exe"], "pwsh.exe", [], null, 5, null);
                    stream.Write(AgentCallLog.SerializeLine(call));
                }
            }

            using (var log = new AgentCallLog(dir, clock))
            {
                log.Start();
                Check(log.Count == AgentCallLog.MaxEntries, $"启动压缩保留 10000 条，实际 {log.Count}");
                var newest = log.Page(1)[0];
                var all = log.Page(10000);
                Check(newest.Id == "call-10249" && all[^1].Id == "call-00250", "保留最新 10000 条，最旧 250 条被删");
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                Check(lines.Length == AgentCallLog.MaxEntries, "启动压缩后磁盘 calls.jsonl 精确为 10000 行");

                // 继续追加 30 条，内存立即保持 10000 条；每日压缩时磁盘也压回 10000 行。
                for (int i = 0; i < 30; i++)
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    log.Record(MakeConnection(["--version"], clock.GetLocalNow(), id: $"extra-{i:D2}"), "ok", TimeSpan.FromMilliseconds(1));
                }
                Check(log.Count == AgentCallLog.MaxEntries && log.Page(1)[0].Id == "extra-29", "追加超上限后内存立刻保持 10000 条");
                Check(File.ReadAllLines(path, Encoding.UTF8).Length == 10030, "平时只追加写不每条重写全文件");

                clock.Advance(TimeSpan.FromDays(1));
                Check(File.ReadAllLines(path, Encoding.UTF8).Length == AgentCallLog.MaxEntries, "每日压缩把磁盘压回 10000 行");
                Check(log.Page(10000)[^1].Id == "call-00280", "磁盘和内存最旧一条一致前进到 call-00280");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static void CorruptLinesAndHalfWrittenRecovery()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-corrupt-").FullName;
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
            var clock = new FakeClock(t0.AddMinutes(10));
            string path = Path.Combine(dir, "agent", "calls.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var good1 = new AgentCall("good-1", t0.AddMinutes(1), "clip read", "ok", 10, ["claude.exe"], "claude.exe",
                [new(AgentTargetKind.Clip, "c1", "文字 · 微信")]);
            var good2 = new AgentCall("good-2", t0.AddMinutes(2), "secret run", "ok", 20, ["pwsh.exe"], "pwsh.exe",
                [new(AgentTargetKind.Secret, "s1", "OPENAI_API_KEY")], Program: "python.exe");

            // 构造夹杂空行、坏 JSON、缺字段、非法 target kind、以及末尾半截无换行的损坏文件。
            var content = new StringBuilder();
            content.Append(Encoding.UTF8.GetString(AgentCallLog.SerializeLine(good1)));
            content.Append("\n");
            content.Append("not json at all !!!\n");
            content.Append("[1, 2, 3]\n");
            content.Append("{\"id\":\"missing-fields\",\"command\":\"clip list\"}\n");
            content.Append("{\"id\":\"bad-target\",\"at\":\"2026-12-17T10:01:30+08:00\",\"command\":\"clip read\",\"result\":\"ok\",\"duration_ms\":1,\"caller\":[\"a.exe\"],\"caller_label\":\"a.exe\",\"targets\":[{\"kind\":\"bogus\",\"id\":\"1\",\"label\":\"x\"}]}\n");
            content.Append(Encoding.UTF8.GetString(AgentCallLog.SerializeLine(good2)));
            content.Append("{\"id\":\"half-written\",\"at\":\"2026-12-17T10:03:00+08:00\",\"comm"); // 故意截断且无 \n
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content.ToString()));

            using (var log = new AgentCallLog(dir, clock))
            {
                log.Start();
                var loaded = log.Page(10);
                Check(loaded.Count == 2 && loaded[0].Id == "good-2" && loaded[1].Id == "good-1", "跳过全部损坏行与半截行，保留 2 条合法记录");

                // 启动压缩已把文件重写干净且末尾带 \n。
                byte[] cleanBytes = File.ReadAllBytes(path);
                Check(cleanBytes.Length > 0 && cleanBytes[^1] == (byte)'\n', "启动恢复后文件以换行结尾");
                Check(File.ReadAllLines(path, Encoding.UTF8).Length == 2, "启动恢复后磁盘只剩 2 条合法行");

                // 模拟运行期外部写入导致末尾半截无换行，验证下一次追加前自动补换行，不破坏新行。
                File.AppendAllText(path, "{\"truncated\":", new UTF8Encoding(false));
                clock.Advance(TimeSpan.FromSeconds(5));
                log.Record(MakeConnection(["guide"], clock.GetLocalNow(), id: "good-3"), "ok", TimeSpan.FromMilliseconds(3));
            }

            // 重启再读：good-3 没被半截行污染，3 条好记录全部完好。
            using (var reopened = new AgentCallLog(dir, clock))
            {
                reopened.Start();
                var page = reopened.Page(10);
                Check(page.Count == 3 && page[0].Id == "good-3" && page[1].Id == "good-2" && page[2].Id == "good-1",
                    "半截行后追加的新记录独立成行，重启后 3 条全部完好");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static void ConcurrentRecordNoLossNoInterleave()
    {
        string dir = Directory.CreateTempSubdirectory("pane108-conc-").FullName;
        try
        {
            var t0 = new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.FromHours(8));
            var clock = new FakeClock(t0);
            const int workers = 64;
            using (var log = new AgentCallLog(dir, clock))
            {
                log.Start();
                using var barrier = new Barrier(workers);
                var tasks = Enumerable.Range(0, workers).Select(i => Task.Run(() =>
                {
                    var conn = MakeConnection(["clip", "read", $"item-{i}"], t0.AddMilliseconds(i), id: $"conc-{i:D3}");
                    conn.Command = "clip read";
                    conn.AddTarget(AgentCallFormat.ClipTarget($"clip-{i:D3}", "文字", "Edge"));
                    barrier.SignalAndWait();
                    log.Record(conn, "ok", TimeSpan.FromMilliseconds(i));
                })).ToArray();
                Task.WaitAll(tasks);

                Check(log.Count == workers, $"64 线程同时完成写入，内存一条不丢：{log.Count}");
                string[] lines = File.ReadAllLines(log.FilePath, Encoding.UTF8);
                Check(lines.Length == workers, $"磁盘精确 {workers} 行，实际 {lines.Length}");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (string line in lines)
                {
                    Check(AgentCallLog.TryParseLine(line, out var parsed), "并发写入的每一行都是完整无交错的 JSON");
                    ids.Add(parsed.Id);
                }
                for (int i = 0; i < workers; i++) Check(ids.Contains($"conc-{i:D3}"), $"并发记录不丢行：conc-{i:D3}");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    static AgentConnection MakeConnection(string[] argv, DateTimeOffset at, string? id = null, AgentCaller? caller = null, AgentChild? child = null, bool withCaller = true)
    {
        var request = new AgentRequest(id ?? AgentWire.NewId(), argv, @"C:\Users\你\project", "2.1.0", 4120, null, child);
        var resolvedCaller = withCaller ? (caller ?? new AgentCaller(["pwsh.exe"], "pwsh.exe")) : null;
        return new AgentConnection(request, resolvedCaller, (_, _) => Task.CompletedTask, at);
    }

    static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    static async Task WaitFor(Func<bool> condition, string name)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < 3000) await Task.Delay(20);
        Check(condition(), name);
    }

    // 轻量可控时钟（零额外依赖）：支持拨快时间并按周期触发注册的 ITimer。
    sealed class FakeClock(DateTimeOffset initial) : TimeProvider
    {
        readonly object gate = new();
        readonly List<FakeTimer> timers = [];
        readonly TimeZoneInfo localZone = TimeZoneInfo.CreateCustomTimeZone("FakeLocal", initial.Offset, "FakeLocal", "FakeLocal");
        DateTimeOffset now = initial;

        public override TimeZoneInfo LocalTimeZone => localZone;
        public override DateTimeOffset GetUtcNow() { lock (gate) return now.ToUniversalTime(); }

        public void Advance(TimeSpan delta)
        {
            List<FakeTimer> snapshot;
            DateTimeOffset target;
            lock (gate)
            {
                now += delta;
                target = now;
                snapshot = [.. timers];
            }
            foreach (var t in snapshot) t.FireIfDue(target);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DateTimeOffset current;
            lock (gate) current = now;
            var timer = new FakeTimer(this, callback, state, current, dueTime, period);
            lock (gate) timers.Add(timer);
            return timer;
        }

        void Remove(FakeTimer timer) { lock (gate) timers.Remove(timer); }

        sealed class FakeTimer : ITimer
        {
            readonly FakeClock owner;
            readonly TimerCallback callback;
            readonly object? state;
            readonly object gate = new();
            DateTimeOffset? nextFire;
            TimeSpan period;
            bool disposed;

            public FakeTimer(FakeClock owner, TimerCallback callback, object? state, DateTimeOffset created, TimeSpan dueTime, TimeSpan period)
            {
                this.owner = owner; this.callback = callback; this.state = state;
                this.period = period;
                nextFire = dueTime == Timeout.InfiniteTimeSpan ? null : created + dueTime;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (gate)
                {
                    if (disposed) return false;
                    this.period = period;
                    nextFire = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetLocalNow() + dueTime;
                    return true;
                }
            }

            public void FireIfDue(DateTimeOffset current)
            {
                while (true)
                {
                    lock (gate)
                    {
                        if (disposed || !nextFire.HasValue || current < nextFire.Value) return;
                        nextFire = period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan ? nextFire.Value + period : null;
                    }
                    callback(state);
                }
            }

            public void Dispose() { lock (gate) { disposed = true; nextFire = null; } owner.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
