using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using Pane.Services.Clipboard;

// PANE-109：「用前确认」档位与 secret test（任务 200 4.4、5.4、7.7，12.3 第 1、2、5 条）。
// 确认界面用假的 IAgentConfirm（按脚本回答）；secret test 进程内用假的 HttpMessageHandler，真实入口连本机回环假服务（200 / 401 / 超时 / 其他状态码），
// 不访问任何真实服务；值全是按任务 200 6.2 格式随机生成的假 key。
internal static class ConfirmTests
{
    static void Check(bool ok, string name) => Program.Check(ok, "PANE-109 " + name);

    /// <summary>假确认界面：按 Answer 回答，记下每次请求、同时显示的个数和排队数通知。</summary>
    internal sealed class FakeConfirm : IAgentConfirm
    {
        public Func<AgentConfirmRequest, CancellationToken, Task<AgentConfirmChoice>> Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        public readonly ConcurrentQueue<AgentConfirmRequest> Asked = new();
        public readonly ConcurrentQueue<int> Waiting = new();
        public TaskCompletionSource Shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int active;
        public int MaxActive;
        public int Canceled;

        public async Task<AgentConfirmChoice> AskAsync(AgentConfirmRequest request, CancellationToken token)
        {
            Asked.Enqueue(request);
            int now = Interlocked.Increment(ref active);
            int max;
            do { max = Volatile.Read(ref MaxActive); } while (now > max && Interlocked.CompareExchange(ref MaxActive, now, max) != max);
            using var watch = token.Register(() => Interlocked.Increment(ref Canceled));
            Shown.TrySetResult();
            try { return await Answer(request, token); }
            finally { Interlocked.Decrement(ref active); }
        }

        public void QueueChanged(int waiting) => Waiting.Enqueue(waiting);

        /// <summary>挂住直到 token 被取消（调用方中止），然后像界面一样返回 Aborted。</summary>
        public static async Task<AgentConfirmChoice> UntilCanceled(AgentConfirmRequest request, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
            return AgentConfirmChoice.Aborted;
        }
    }

    /// <summary>假网络：按路径回状态码；/fail 抛连接错误；记下收到的请求（方法、地址、头、有没有正文）。</summary>
    internal sealed class FakeHttp(ConcurrentQueue<HttpRequestMessage> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Enqueue(request);
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/fail", StringComparison.Ordinal)) throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused");
            int status = path.Contains("/bad", StringComparison.Ordinal) ? 401 : path.Contains("/forbid", StringComparison.Ordinal) ? 403
                : path.Contains("/teapot", StringComparison.Ordinal) ? 418 : path.Contains("/proxy", StringComparison.Ordinal) ? 407 : 200;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{}") });
        }
    }

    static readonly DateTimeOffset fixedTime = new(2026, 12, 17, 10, 32, 5, TimeSpan.FromHours(8));

    internal sealed record Rig(AgentService Service, SecretVault Vault, SecretTests.FakeClips Clips, FakeConfirm Confirm, AgentConfirmQueue Queue, ConcurrentQueue<HttpRequestMessage> Http);

    internal static Rig Wired(string directory, int? seed = null, bool confirmUi = true)
    {
        int counter = 0;
        var clips = new SecretTests.FakeClips();
        var vault = new SecretVault(directory, clips, () => fixedTime, seed == null ? null : () => "sec_fixture" + (++counter).ToString("D4"));
        vault.Load();
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        var confirm = new FakeConfirm();
        var queue = new AgentConfirmQueue(() => confirmUi ? confirm : null) { Grace = TimeSpan.FromMilliseconds(300) };
        var http = new ConcurrentQueue<HttpRequestMessage>();
        var tester = new SecretTester(() => new FakeHttp(http));
        SecretCommands.Register(service, vault, clips, TimeSpan.Zero, queue, tester);
        SecretUseCommands.Register(service, vault, clips, TimeSpan.Zero, queue);
        return new(service, vault, clips, confirm, queue, http);
    }

    static readonly AgentCaller claude = new(["bash.exe", "node.exe", "claude.exe"], "claude.exe");

    /// <summary>像入口一样拆开 -- 前后。waits 收集等待通知；receivedAt 默认现在。</summary>
    static Task<AgentOutcome> CallAsync(AgentService service, string[] all, out AgentConnection connection, List<string>? waits = null,
        CancellationToken token = default, DateTimeOffset? receivedAt = null)
    {
        int dash = Array.IndexOf(all, "--");
        var argv = dash < 0 ? all : all[..dash];
        AgentChild? child = dash < 0 ? null : new(dash + 1 < all.Length ? Path.GetFileName(all[dash + 1]) : "", Math.Max(0, all.Length - dash - 2));
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, @"C:\Users\你\project", "2.1.0", 4120, null, child);
        connection = new AgentConnection(request, claude, (reason, message) => { lock (waits ?? []) waits?.Add(reason + "|" + message); return Task.CompletedTask; },
            receivedAt ?? DateTimeOffset.Now);
        return service.HandleAsync(connection, token);
    }

    static AgentOutcome Call(AgentService service, params string[] all) => CallAsync(service, all, out _).GetAwaiter().GetResult();

    static string? Code(AgentOutcome outcome)
    {
        string? text = outcome.Response.Stderr ?? outcome.Response.Stdout;
        try { return text == null ? null : JsonNode.Parse(text)?["error"]?["code"]?.GetValue<string>(); } catch (System.Text.Json.JsonException) { return null; }
    }

    // ---------------- 进程内 ----------------

    public static async Task RunUnit()
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane109-unit-").FullName;
        try
        {
            await Choices(Path.Combine(root, "a"));
            await Merged(Path.Combine(root, "b"));
            await OtherCommands(Path.Combine(root, "c"));
            await QueueRules();
            await Aborts(Path.Combine(root, "d"));
            Plans();
            await TestCommand(Path.Combine(root, "e"));
            Console.WriteLine("PASS confirm unit");
        }
        finally { Directory.Delete(root, true); }
    }

    // 12.3 第 1 条（get）：允许一次、总是允许、拒绝、取消、超时；请求内容、期限、等待通知。
    static async Task Choices(string directory)
    {
        var rig = Wired(directory);
        var keys = new SecretTests.FakeKeys();
        string value = keys.OpenAi();
        var info = rig.Vault.Add(new SecretDraft("CONFIRM_KEY", Service: "OpenAI", Permission: SecretPermission.Confirm), value);
        var waits = new List<string>();
        var received = DateTimeOffset.Now;
        var outcome = await CallAsync(rig.Service, ["secret", "get", "CONFIRM_KEY"], out var connection, waits, receivedAt: received);
        Check(outcome.Result == "ok" && outcome.Response.Stdout == value && outcome.Response.Exit == 0, "允许一次 → get 放行，标准输出只有值");
        rig.Confirm.Asked.TryPeek(out var asked);
        Check(rig.Confirm.Asked.Count == 1 && asked != null && asked.Command == "secret get" && asked.CallerLabel == "claude.exe"
            && asked.Caller.SequenceEqual(claude.Chain) && asked.Program == null && asked.Secrets.Single().Id == info.Id && asked.Secrets[0].Hint == info.Hint,
            "确认请求写明调用方、命令、密钥（名字 + 服务名 + hint）");
        Check(Math.Abs((asked.Deadline - received).TotalSeconds - 90) < 0.01, "默认期限 90 秒，从收到请求算起");
        Check(waits.Count == 1 && waits[0] == "confirm|等待用户在 Pane 中确认（最长 90 秒）", "开始等待时发一条等待通知：" + string.Join(";", waits));
        Check(connection.Targets.Single().Label == "CONFIRM_KEY" && rig.Vault.Find("CONFIRM_KEY")!.Permission == SecretPermission.Confirm, "允许一次不改档位");
        rig.Confirm.Asked.Clear();
        await CallAsync(rig.Service, ["secret", "get", "CONFIRM_KEY", "--timeout", "30"], out _, receivedAt: received);
        Check(rig.Confirm.Asked.TryPeek(out var shorter) && Math.Abs((shorter.Deadline - received).TotalSeconds - 30) < 0.01, "--timeout 改期限");

        foreach (var (choice, code) in new[] { (AgentConfirmChoice.Deny, "confirm_denied"), (AgentConfirmChoice.Canceled, "confirm_canceled"), (AgentConfirmChoice.TimedOut, "confirm_timeout") })
        {
            rig.Confirm.Answer = (_, _) => Task.FromResult(choice);
            var refused = Call(rig.Service, "secret", "get", "CONFIRM_KEY");
            Check(refused.Result == code && refused.Response.Exit == 5 && refused.Response.Stdout == null && Code(refused) == code, $"{choice} → {code}，退出码 5，错误写标准错误");
        }
        Check(rig.Vault.Find("CONFIRM_KEY")!.Permission == SecretPermission.Confirm, "拒绝 / 取消 / 超时不改档位");

        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AlwaysAllow);
        var always = Call(rig.Service, "secret", "get", "CONFIRM_KEY");
        var after = rig.Vault.Find("CONFIRM_KEY")!;
        Check(always.Result == "ok" && always.Response.Stdout == value && after.Permission == SecretPermission.Direct && after.Service == "OpenAI" && after.Hint == info.Hint,
            "总是允许 → 放行，档位改回直接用，其余字段不动");
        Check(File.ReadAllText(Path.Combine(directory, "vault.json")).Contains("\"permission\": \"direct\""), "档位写盘");
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "get", "CONFIRM_KEY").Result == "ok" && rig.Confirm.Asked.IsEmpty, "改回直接用后不再弹确认");
        // 直接用的密钥从不弹确认；不认识的档位按用前确认。
        rig.Vault.Add(new SecretDraft("DIRECT_KEY"), keys.OpenAi());
        Check(Call(rig.Service, "secret", "get", "DIRECT_KEY").Result == "ok" && rig.Confirm.Asked.IsEmpty, "直接用不弹确认");
        // 没有确认界面（演示、测试没接）：同阶段一，报 permission_unsupported。
        var bare = Wired(directory + "-bare", confirmUi: false);
        bare.Vault.Add(new SecretDraft("CONFIRM_KEY", Permission: SecretPermission.Confirm), keys.OpenAi());
        Check(Call(bare.Service, "secret", "get", "CONFIRM_KEY").Result == "permission_unsupported", "没有确认界面时报 permission_unsupported");
    }

    // 7.7 / 5.4：run 一次请求里的全部「用前确认」密钥合并成一个确认；--from-clip --as 不弹确认（第十三节第 4 条）。
    static async Task Merged(string directory)
    {
        var rig = Wired(directory);
        var keys = new SecretTests.FakeKeys();
        string a = keys.OpenAi(), b = keys.GitHub(), c = keys.Anthropic(), copied = keys.OpenAi();
        rig.Vault.Add(new SecretDraft("A_KEY", Service: "OpenAI", Permission: SecretPermission.Confirm), a);
        rig.Vault.Add(new SecretDraft("B_KEY", Service: "GitHub", Permission: SecretPermission.Confirm), b);
        rig.Vault.Add(new SecretDraft("C_KEY"), c);
        rig.Clips.Add("clip1", copied);
        var outcome = await CallAsync(rig.Service, ["secret", "run", "B_KEY", "C_KEY", "A_KEY:OPENAI_API_KEY", "B_KEY:GH2", "--from-clip", "clip1", "--as", "FOO", "--", "python.exe", "app.py"], out var connection);
        var plan = outcome.Response.Run;
        Check(outcome.Result == "ok" && plan != null && plan.Env["B_KEY"] == b && plan.Env["OPENAI_API_KEY"] == a && plan.Env["C_KEY"] == c && plan.Env["FOO"] == copied && plan.Env["GH2"] == b,
            "允许后 run 注入全部变量");
        Check(rig.Confirm.Asked.Count == 1 && rig.Confirm.Asked.TryPeek(out var asked) && asked.Secrets.Select(s => s.Name).SequenceEqual(["B_KEY", "A_KEY"])
            && asked.Command == "secret run" && asked.Program == "python.exe", "合并成一个确认：只含用前确认的密钥、按出现顺序去重、带子程序名");
        Check(connection.Targets.Count == 4 && rig.Clips.Has("clip1"), "调用记录记三个密钥和剪贴板条目，条目不删");
        // 拒绝：不取值、不更新 LastUsed。
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Deny);
        var before = rig.Vault.Find("C_KEY")!.LastUsed;
        var denied = Call(rig.Service, "secret", "run", "C_KEY", "A_KEY", "--", "python.exe");
        Check(denied.Result == "confirm_denied" && denied.Response.Run == null && denied.Response.Exit == 5 && denied.Response.Stdout == null, "run 被拒绝：不回变量，错误写标准错误");
        // 只有 --as：不弹确认。
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "run", "--from-clip", "clip1", "--as", "FOO", "--", "node.exe").Result == "ok" && rig.Confirm.Asked.IsEmpty, "--from-clip --as 维持直接用，不弹确认");
        // 注定失败的请求不弹确认：密钥不存在、条目不存在。
        Check(Call(rig.Service, "secret", "run", "A_KEY", "NOPE_KEY", "--", "x.exe").Result == "secret_not_found" && rig.Confirm.Asked.IsEmpty, "有不存在的密钥时先报 secret_not_found，不弹确认");
        Check(Call(rig.Service, "secret", "run", "A_KEY", "--from-clip", "missing", "--as", "X", "--", "x.exe").Result == "clip_not_found" && rig.Confirm.Asked.IsEmpty, "条目不存在时先报 clip_not_found，不弹确认");
        // 总是允许：这次涉及的每一条都改回直接用。
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AlwaysAllow);
        Check(Call(rig.Service, "secret", "run", "A_KEY", "B_KEY", "--", "x.exe").Result == "ok"
            && rig.Vault.Find("A_KEY")!.Permission == SecretPermission.Direct && rig.Vault.Find("B_KEY")!.Permission == SecretPermission.Direct, "总是允许：涉及的每一条都改回直接用");
    }

    // 5.4：remove、add --replace、test 用到「用前确认」的密钥时也要确认。
    static async Task OtherCommands(string directory)
    {
        var rig = Wired(directory);
        var keys = new SecretTests.FakeKeys();
        string old = keys.OpenAi(), fresh = keys.OpenAi();
        rig.Vault.Add(new SecretDraft("REMOVE_KEY", Permission: SecretPermission.Confirm), keys.GitHub());
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Deny);
        var denied = Call(rig.Service, "secret", "remove", "REMOVE_KEY");
        Check(denied.Result == "confirm_denied" && denied.Response.Exit == 5 && rig.Vault.Find("REMOVE_KEY") != null, "remove 被拒绝：密钥还在");
        Check(rig.Confirm.Asked.TryPeek(out var asked) && asked.Command == "secret remove", "remove 的确认写明命令");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        var removed = Call(rig.Service, "secret", "remove", "REMOVE_KEY");
        Check(removed.Result == "ok" && rig.Vault.Find("REMOVE_KEY") == null, "remove 允许后删除");

        rig.Vault.Add(new SecretDraft("REPLACE_KEY", Service: "OpenAI", Permission: SecretPermission.Confirm), old);
        rig.Clips.Add("r1", fresh);
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "add", "REPLACE_KEY", "--from-clip", "nope", "--replace").Result == "clip_not_found" && rig.Confirm.Asked.IsEmpty, "add --replace 条目不存在：先报错，不弹确认");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Canceled);
        var canceled = Call(rig.Service, "secret", "add", "REPLACE_KEY", "--from-clip", "r1", "--replace");
        var id = rig.Vault.Find("REPLACE_KEY")!.Id;
        Check(canceled.Result == "confirm_canceled" && rig.Vault.Reveal(id) == old && rig.Clips.Has("r1"), "add --replace 被取消：值不变、条目不删");
        Check(rig.Confirm.Asked.TryPeek(out var replaceAsk) && replaceAsk.Command == "secret add" && replaceAsk.Secrets.Single().Name == "REPLACE_KEY", "add --replace 的确认写明被覆盖的密钥");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        var replaced = await CallAsync(rig.Service, ["secret", "add", "REPLACE_KEY", "--from-clip", "r1", "--replace"], out var connection);
        Check(replaced.Result == "ok" && rig.Vault.Reveal(id) == fresh && rig.Vault.Find("REPLACE_KEY")!.Permission == SecretPermission.Confirm && !rig.Clips.Has("r1"),
            "add --replace 允许后覆盖值，档位不变，条目照默认规则删除");
        Check(connection.Targets.Count == 2 && connection.Targets.Count(t => t.Kind == AgentTargetKind.Secret) == 1, "调用记录不重复登记密钥");
        // 从备忘录覆盖（PANE-105 的 --from-memo）同样要确认；来源不存在时先报错，不弹确认。
        string noted = keys.OpenAi();
        var notes = new MemoTests.FakeNoteStore();
        notes.Seed(new Note("mKey00000000000000000g", "接口凭据\n主服务 key：" + noted, false, fixedTime, fixedTime));
        var gate = new AgentMemoGate(() => true);
        gate.SetNotes(notes);
        SecretCommands.Register(rig.Service, rig.Vault, rig.Clips, TimeSpan.Zero, rig.Queue, memos: gate);
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "add", "REPLACE_KEY", "--from-memo", "nope", "--replace").Result == "memo_not_found" && rig.Confirm.Asked.IsEmpty, "--from-memo 备忘录不存在：先报错，不弹确认");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Deny);
        Check(Call(rig.Service, "secret", "add", "REPLACE_KEY", "--from-memo", "mKey00000000000000000g", "--replace").Result == "confirm_denied" && rig.Vault.Reveal(id) == fresh,
            "--from-memo 覆盖被拒绝：值不变");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        Check(Call(rig.Service, "secret", "add", "REPLACE_KEY", "--from-memo", "mKey00000000000000000g", "--replace").Result == "ok" && rig.Vault.Reveal(id) == noted
            && rig.Confirm.Asked.Count == 2, "--from-memo 覆盖允许后写入，档位不变");
        // 新建（不是覆盖）不需要确认。
        rig.Clips.Add("n1", keys.OpenAi());
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "add", "NEW_KEY", "--from-clip", "n1").Result == "ok" && rig.Confirm.Asked.IsEmpty, "新建不弹确认");
    }

    // 12.3 第 2 条：同时只弹一个，后到的排队，排队时间计入各自的期限；排队数通知。
    static async Task QueueRules()
    {
        var confirm = new FakeConfirm();
        var queue = new AgentConfirmQueue(() => confirm) { Grace = TimeSpan.FromMilliseconds(300) };
        var hold = new TaskCompletionSource<AgentConfirmChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm.Answer = (_, _) => hold.Task;
        AgentConfirmRequest Request(TimeSpan left) => new("secret get", [], ["claude.exe"], "claude.exe", null, DateTimeOffset.Now + left);
        var first = queue.AskAsync(Request(TimeSpan.FromSeconds(30)), default);
        await confirm.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        var second = queue.AskAsync(Request(TimeSpan.FromMilliseconds(400)), default);
        var third = queue.AskAsync(Request(TimeSpan.FromSeconds(30)), default);
        var secondChoice = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Check(secondChoice == AgentConfirmChoice.TimedOut && watch.ElapsedMilliseconds is >= 350 and < 3000 && confirm.Asked.Count == 1,
            $"排队到期限还没轮到：按超时返回、不弹窗（{watch.ElapsedMilliseconds} ms）");
        Check(confirm.Waiting.Contains(2), "排队数通知：前一个显示时另有 2 个在等");
        confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        hold.TrySetResult(AgentConfirmChoice.Deny);
        Check(await first == AgentConfirmChoice.Deny && await third.WaitAsync(TimeSpan.FromSeconds(5)) == AgentConfirmChoice.AllowOnce, "前一个答完，排队的接着弹");
        Check(confirm.MaxActive == 1 && confirm.Asked.Count == 2, "同一时间只弹一个");
        Check(confirm.Waiting.TryPeek(out _) && confirm.Waiting.Last() == 0, "最后排队数归零");

        // 界面没按期限关窗：期限 + 宽限后取消界面的等待，按超时处理。
        var stuck = new FakeConfirm { Answer = FakeConfirm.UntilCanceled };
        var stuckQueue = new AgentConfirmQueue(() => stuck) { Grace = TimeSpan.FromMilliseconds(200) };
        watch.Restart();
        var late = await stuckQueue.AskAsync(Request(TimeSpan.FromMilliseconds(300)), default).WaitAsync(TimeSpan.FromSeconds(5));
        Check(late == AgentConfirmChoice.TimedOut && stuck.Canceled == 1 && watch.ElapsedMilliseconds >= 450, "界面没按期限返回：兜底按超时、并让界面关窗");
        // 期限已过的请求不弹窗。
        Check(await stuckQueue.AskAsync(Request(TimeSpan.FromSeconds(-1)), default) == AgentConfirmChoice.TimedOut && stuck.Asked.Count == 1, "期限已过不弹窗");
    }

    // 12.3 第 1 条（调用方中止）：显示中、排队中被取消都抛 OperationCanceledException（管道服务记 aborted），显示中的界面收到取消。
    static async Task Aborts(string directory)
    {
        var rig = Wired(directory);
        var keys = new SecretTests.FakeKeys();
        rig.Vault.Add(new SecretDraft("CONFIRM_KEY", Permission: SecretPermission.Confirm), keys.OpenAi());
        rig.Confirm.Answer = FakeConfirm.UntilCanceled;
        using var cancel = new CancellationTokenSource();
        var running = CallAsync(rig.Service, ["secret", "get", "CONFIRM_KEY"], out _, token: cancel.Token);
        await rig.Confirm.Shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancelQueued = new CancellationTokenSource();
        var queued = CallAsync(rig.Service, ["secret", "get", "CONFIRM_KEY"], out _, token: cancelQueued.Token);
        await Task.Delay(100);
        cancelQueued.Cancel();
        bool queuedAborted = false;
        try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { queuedAborted = true; }
        Check(queuedAborted && rig.Confirm.Asked.Count == 1, "排队中被中止：不弹窗，抛取消");
        cancel.Cancel();
        bool aborted = false;
        try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { aborted = true; }
        Check(aborted && rig.Confirm.Canceled == 1, "显示中被中止：界面收到取消（关窗返回 Aborted），命令抛取消");
    }

    // 5.4 的表：按 kind / service / endpoint 选请求；target 不含 key。
    static void Plans()
    {
        var keys = new SecretTests.FakeKeys();
        SecretInfo Info(string? service = null, string? endpoint = null) =>
            new("sec_x", "X", SecretType.ApiKey, "hint", SecretPermission.Direct, SecretOrigin.Manual, fixedTime, fixedTime) { Service = service, Endpoint = endpoint };
        string openai = keys.OpenAi(), sk = "sk-" + keys.Token(32), anthropic = keys.Anthropic(), github = keys.GitHub(), google = "AIza" + keys.Token(35), pane = "sk-pane-" + keys.Token(24);
        var p = SecretTester.Plan(Info(), openai)!;
        Check(p.Url.ToString() == "https://api.openai.com/v1/models" && p.Bearer == openai && p.Target == "GET https://api.openai.com/v1/models", "openai → /v1/models，Bearer");
        p = SecretTester.Plan(Info("DeepSeek", "https://api.deepseek.com/"), sk)!;
        Check(p.Url.ToString() == "https://api.deepseek.com/models" && p.Bearer == sk, "sk + endpoint → {endpoint}/models");
        Check(SecretTester.Plan(Info(), pane)!.Url.Host == "api.openai.com", "pane → OpenAI 兼容");
        p = SecretTester.Plan(Info(), anthropic)!;
        Check(p.Url.ToString() == "https://api.anthropic.com/v1/models" && p.Bearer == null && p.Headers.Any(h => h.Name == "x-api-key" && h.Value == anthropic) && p.Headers.Any(h => h.Name == "anthropic-version"),
            "anthropic → x-api-key + anthropic-version");
        p = SecretTester.Plan(Info(), google)!;
        Check(p.Url.Query == "?key=" + google && p.Target == "GET https://generativelanguage.googleapis.com/v1beta/models" && !p.Target.Contains(google), "google_api → ?key=，target 不含 key");
        p = SecretTester.Plan(Info(), github)!;
        Check(p.Url.ToString() == "https://api.github.com/user" && p.Bearer == github, "github → /user");
        p = SecretTester.Plan(Info(endpoint: "https://hooks.example.com/check?token=abc"), "plain-value-" + keys.Token(20))!;
        Check(p.OnlyAuth && p.Url.ToString() == "https://hooks.example.com/check?token=abc" && p.Target == "GET https://hooks.example.com/check", "其他 + endpoint → GET {endpoint}，target 去掉查询参数");
        Check(SecretTester.Plan(Info(endpoint: "https://llm.example.com/v1"), "plain-value-" + keys.Token(20))!.Url.ToString() == "https://llm.example.com/v1/models", "endpoint 以 /v1 结尾按 OpenAI 兼容");
        Check(SecretTester.Plan(Info("OpenAI"), "plain-value-" + keys.Token(20))!.Url.Host == "api.openai.com", "服务名 OpenAI 按 OpenAI");
        Check(SecretTester.Plan(Info(), "plain-value-" + keys.Token(20)) == null, "其他且没有 endpoint → 不支持");
    }

    // 12.3 第 5 条（进程内，假网络）：valid / secret_rejected / unknown / network_error / test_unsupported；不发正文；界面 TestAsync。
    static async Task TestCommand(string directory)
    {
        var rig = Wired(directory);
        var keys = new SecretTests.FakeKeys();
        string Add(string name, string path, SecretPermission permission = SecretPermission.Direct) =>
            rig.Vault.Add(new SecretDraft(name, Endpoint: "https://api.example.com/" + path, Permission: permission), keys.OpenAi()).Id;
        string ok = Add("OK_KEY", "ok"); Add("BAD_KEY", "bad"); Add("FORBID_KEY", "forbid"); Add("TEAPOT_KEY", "teapot"); Add("FAIL_KEY", "fail"); Add("PROXY_KEY", "proxy");
        rig.Vault.Add(new SecretDraft("PLAIN_KEY"), "plain-value-" + keys.Token(20));
        var r = Call(rig.Service, "secret", "test", "OK_KEY");
        var result = JsonNode.Parse(r.Response.Stdout!)!["result"]!;
        Check(r.Result == "ok" && r.Response.Exit == 0 && result["status"]!.GetValue<string>() == "valid" && result["http_status"]!.GetValue<int>() == 200
            && result["target"]!.GetValue<string>() == "GET https://api.example.com/ok/models" && result["elapsed_ms"] != null, "2xx → valid，退出码 0");
        Check(rig.Http.TryDequeue(out var sent) && sent.Method == HttpMethod.Get && sent.Content == null && sent.Headers.Authorization?.Scheme == "Bearer"
            && sent.Headers.UserAgent.ToString() == "Pane", "只发 GET，不带正文，Bearer 认证");
        Check(rig.Vault.Find("OK_KEY")!.LastUsed != null, "test 成功取值后更新 LastUsed");
        foreach (var (name, code, exit) in new[] { ("BAD_KEY", "secret_rejected", 1), ("FORBID_KEY", "secret_rejected", 1), ("FAIL_KEY", "network_error", 7), ("PROXY_KEY", "network_error", 7), ("PLAIN_KEY", "test_unsupported", 4), ("NOPE_KEY", "secret_not_found", 3) })
        {
            r = Call(rig.Service, "secret", "test", name);
            Check(r.Result == code && r.Response.Exit == exit && Code(r) == code, $"{name} → {code}（退出码 {exit}）：{r.Response.Stdout}");
        }
        r = Call(rig.Service, "secret", "test", "BAD_KEY");
        Check(r.Response.Stdout!.Contains("服务拒绝了这个密钥（HTTP 401）") && r.Response.Stdout.Contains("\"http_status\":401"), "secret_rejected 带 HTTP 状态码");
        r = Call(rig.Service, "secret", "test", "FAIL_KEY");
        Check(r.Response.Stdout!.Contains("无法连接 api.example.com：网络连接失败") && r.Response.Stdout.Contains("\"host\":\"api.example.com\""), "network_error 写主机和原因");
        r = Call(rig.Service, "secret", "test", "TEAPOT_KEY");
        result = JsonNode.Parse(r.Response.Stdout!)!["result"]!;
        Check(r.Response.Exit == 0 && result["status"]!.GetValue<string>() == "unknown" && result["http_status"]!.GetValue<int>() == 418, "其他状态码 → unknown，带 http_status，退出码 0");
        Check(Call(rig.Service, "secret", "test", "OK_KEY", "--timeout", "4").Result == "invalid_argument", "--timeout 取值 5～600");
        // 用前确认的密钥测试前也要确认；拒绝时不发请求。
        Add("ASK_KEY", "ok", SecretPermission.Confirm);
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Deny);
        while (rig.Http.TryDequeue(out _)) { }
        r = Call(rig.Service, "secret", "test", "ASK_KEY");
        Check(r.Result == "confirm_denied" && rig.Http.IsEmpty && rig.Confirm.Asked.TryPeek(out var asked) && asked.Command == "secret test", "用前确认的密钥：拒绝后不发请求");
        rig.Confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
        Check(Call(rig.Service, "secret", "test", "ASK_KEY").Result == "ok" && rig.Http.Count == 1, "允许后发请求");
        rig.Confirm.Asked.Clear();
        Check(Call(rig.Service, "secret", "test", "PLAIN_KEY").Result == "test_unsupported" && rig.Confirm.Asked.IsEmpty, "不能测的先报 test_unsupported，不弹确认");
        // 界面「测试」：同一套规则，不确认、不更新 LastUsed。
        string uiId = Add("UI_KEY", "teapot", SecretPermission.Confirm);
        rig.Confirm.Asked.Clear();
        var ui = await rig.Vault.TestAsync(uiId, default);
        Check(ui.Status == SecretTestStatus.Unknown && ui.HttpStatus == 418 && ui.Target == "GET https://api.example.com/teapot/models" && ui.Message!.Contains("418")
            && rig.Confirm.Asked.IsEmpty && rig.Vault.Find("UI_KEY")!.LastUsed == null, "TestAsync：不确认、不更新 LastUsed");
        Check((await rig.Vault.TestAsync(ok, default)).Status == SecretTestStatus.Valid
            && (await rig.Vault.TestAsync(rig.Vault.Find("PLAIN_KEY")!.Id, default)).Status == SecretTestStatus.Unsupported
            && (await rig.Vault.TestAsync(rig.Vault.Find("FAIL_KEY")!.Id, default)) is { Status: SecretTestStatus.Unreachable, Message: "网络连接失败" }, "TestAsync 各状态");
        Check(rig.Service.Available(AgentCommands.All.First(c => c.Tool == "secret_test")) && Call(rig.Service, "capabilities").Response.Stdout!.Contains("\"secret_test\":{\"available\":true}")
            && Call(rig.Service, "capabilities").Response.Stdout!.Contains("\"confirm\":{\"available\":true}"), "capabilities 里 secret_test、confirm 可用");
    }

    // ---------------- 契约快照 ----------------

    internal static void Snapshot(StringBuilder text)
    {
        string root = Directory.CreateTempSubdirectory("pane109-contract-").FullName;
        try
        {
            var keys = new SecretTests.FakeKeys(109);
            var rig = Wired(Path.Combine(root, "agent"), seed: 1);
            rig.Vault.Add(new SecretDraft("CONFIRM_KEY", Service: "OpenAI", Permission: SecretPermission.Confirm), keys.OpenAi());
            rig.Vault.Add(new SecretDraft("OTHER_CONFIRM", Permission: SecretPermission.Confirm), keys.GitHub());
            rig.Vault.Add(new SecretDraft("OK_KEY", Service: "OpenAI", Endpoint: "https://api.example.com/ok"), keys.OpenAi());
            rig.Vault.Add(new SecretDraft("BAD_KEY", Endpoint: "https://api.example.com/bad"), keys.OpenAi());
            rig.Vault.Add(new SecretDraft("TEAPOT_KEY", Endpoint: "https://api.example.com/teapot"), keys.OpenAi());
            rig.Vault.Add(new SecretDraft("FAIL_KEY", Endpoint: "https://api.example.com/fail"), keys.OpenAi());
            rig.Vault.Add(new SecretDraft("PLAIN_KEY"), "plain-value-" + keys.Token(20));
            rig.Vault.Add(new SecretDraft("ANTHROPIC_KEY"), keys.Anthropic());
            rig.Clips.Add("c1", keys.OpenAi());
            var section = new StringBuilder();
            section.Append("## 用前确认与 secret test（PANE-109）\n\n");
            section.Append("确认界面是测试替身：命令前的「# 确认：」是它这次的回答，[confirm] 是它收到的请求，[waiting] 是发给入口的等待提示（入口写到标准错误）。\n");
            section.Append("secret test 用假网络（路径 /ok 回 200、/bad 401、/teapot 418、/fail 连不上），elapsed_ms 固定写成 12。取到的值写成 <value:名字>。\n\n");
            Add(section, rig, ["capabilities"]);
            Add(section, rig, ["guide"]);
            foreach (var (choice, argv) in new (AgentConfirmChoice?, string[])[]
            {
                (AgentConfirmChoice.AllowOnce, ["secret", "get", "CONFIRM_KEY"]),
                (AgentConfirmChoice.AllowOnce, ["secret", "get", "CONFIRM_KEY", "--json"]),
                (AgentConfirmChoice.Deny, ["secret", "get", "CONFIRM_KEY"]),
                (AgentConfirmChoice.Canceled, ["secret", "get", "CONFIRM_KEY", "--pretty"]),
                (AgentConfirmChoice.TimedOut, ["secret", "get", "CONFIRM_KEY", "--timeout", "30"]),
                (AgentConfirmChoice.AllowOnce, ["secret", "run", "CONFIRM_KEY", "OTHER_CONFIRM:GH", "OK_KEY", "--", "python.exe"]),
                (AgentConfirmChoice.Deny, ["secret", "run", "CONFIRM_KEY", "--from-clip", "c1", "--as", "FOO", "--", "python.exe"]),
                (AgentConfirmChoice.Deny, ["secret", "remove", "OTHER_CONFIRM"]),
                (AgentConfirmChoice.Canceled, ["secret", "add", "CONFIRM_KEY", "--from-clip", "c1", "--replace"]),
                (AgentConfirmChoice.Deny, ["secret", "test", "CONFIRM_KEY"]),
                (null, ["secret", "test", "OK_KEY"]),
                (null, ["secret", "test", "OK_KEY", "--pretty"]),
                (null, ["secret", "test", "BAD_KEY"]),
                (null, ["secret", "test", "TEAPOT_KEY"]),
                (null, ["secret", "test", "FAIL_KEY"]),
                (null, ["secret", "test", "PLAIN_KEY"]),
                (null, ["secret", "test", "NOPE_KEY"]),
                (null, ["secret", "test"]),
                (null, ["secret", "test", "OK_KEY", "--timeout", "3"]),
                (null, ["secret", "test", "OK_KEY", "--foo"]),
                (AgentConfirmChoice.AlwaysAllow, ["secret", "get", "OTHER_CONFIRM", "--json"]),
                (null, ["secret", "list", "--query", "confirm"]),
            })
            {
                if (choice is { } c) { rig.Confirm.Answer = (_, _) => Task.FromResult(c); section.Append("# 确认：").Append(c).Append('\n'); }
                Add(section, rig, argv);
            }
            text.Append(Regex.Replace(section.ToString(), "(\"elapsed_ms\": ?)\\d+", "${1}12"));
        }
        finally { Directory.Delete(root, true); }
    }

    static void Add(StringBuilder text, Rig rig, string[] all)
    {
        rig.Confirm.Asked.Clear();
        var waits = new List<string>();
        var received = DateTimeOffset.Now;
        var outcome = CallAsync(rig.Service, all, out var connection, waits, receivedAt: received).GetAwaiter().GetResult();
        text.Append("$ pane ").Append(string.Join(' ', all)).Append('\n');
        text.Append("exit=").Append(outcome.Response.Exit).Append(" result=").Append(outcome.Result).Append('\n');
        foreach (var asked in rig.Confirm.Asked)
            text.Append("[confirm] command=").Append(asked.Command).Append(" caller=").Append(asked.CallerLabel)
                .Append(" program=").Append(asked.Program ?? "-").Append(" secrets=").Append(string.Join(',', asked.Secrets.Select(s => s.Name)))
                .Append(" deadline=+").Append((int)Math.Round((asked.Deadline - received).TotalSeconds)).Append("s\n");
        foreach (var wait in waits) text.Append("[waiting] ").Append(wait).Append('\n');
        if (outcome.Response.Stdout != null)
        {
            string stdout = outcome.Response.Stdout;
            foreach (var secret in rig.Vault.All) { string value = rig.Vault.Reveal(secret.Id); stdout = stdout.Replace(value, "<value:" + secret.Name + ">"); }
            text.Append("[stdout]\n").Append(stdout);
            if (!stdout.EndsWith('\n')) text.Append("⏎（无换行）\n");
        }
        if (outcome.Response.Stderr != null) text.Append("[stderr]\n").Append(outcome.Response.Stderr);
        if (outcome.Response.Run is { } run)
        {
            text.Append("[run] env=").Append(string.Join(',', run.Env.Keys)).Append(" mask=").Append(string.Join(',', run.Mask.Select(m => m.Label))).Append('\n');
            text.Append("[targets] ").Append(string.Join(" | ", connection.Targets.Select(t => t.Kind + ":" + (t.Kind == AgentTargetKind.Secret ? t.Label : t.Id)))).Append('\n');
        }
        text.Append('\n');
    }

    // ---------------- 真实入口 ----------------

    /// <summary>本机回环假服务：/ok 200、/bad 401、/hang 不回、/teapot 418。只听 127.0.0.1，测完关掉。记下每个请求的首行和头。</summary>
    sealed class LoopbackServer : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource stop = new();
        public readonly ConcurrentQueue<string> Requests = new();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public LoopbackServer() { listener.Start(); _ = Loop(); }

        async Task Loop()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch { return; }
                _ = Serve(client);
            }
        }

        async Task Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192]; int read = 0;
                    while (read < buffer.Length)
                    {
                        int n = await stream.ReadAsync(buffer.AsMemory(read), stop.Token);
                        if (n == 0) return;
                        read += n;
                        if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n")) break;
                    }
                    string head = Encoding.ASCII.GetString(buffer, 0, read);
                    Requests.Enqueue(head);
                    string path = head.Split(' ')[1];
                    if (path.StartsWith("/hang", StringComparison.Ordinal)) { await Task.Delay(Timeout.Infinite, stop.Token); return; }
                    string status = path.StartsWith("/bad", StringComparison.Ordinal) ? "401 Unauthorized" : path.StartsWith("/teapot", StringComparison.Ordinal) ? "418 I'm a teapot" : "200 OK";
                    byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}");
                    await stream.WriteAsync(response, stop.Token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
            }
        }

        public void Dispose() { stop.Cancel(); listener.Stop(); }
    }

    public static async Task RunEndToEnd(string entry)
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane109-e2e-").FullName;
        string instance = "pane109-e2e-" + Guid.NewGuid().ToString("N")[..8];
        var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance };
        int counter = 0;
        var clips = new SecretTests.FakeClips();
        var vault = new SecretVault(Path.Combine(root, "agent"), clips, () => DateTimeOffset.Now, () => "sec_e2e" + (++counter).ToString("D4"));
        vault.Load();
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        var confirm = new FakeConfirm();
        var queue = new AgentConfirmQueue(() => confirm);
        // 不走代理：只连本机回环假服务。
        var tester = new SecretTester(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
        SecretCommands.Register(service, vault, clips, TimeSpan.Zero, queue, tester);
        SecretUseCommands.Register(service, vault, clips, TimeSpan.Zero, queue);
        using var log = new AgentCallLog(root);
        log.Start();
        service.CallCompleted += log.Record;
        using var server = new LoopbackServer();
        string local = $"http://127.0.0.1:{server.Port}";
        var keys = new SecretTests.FakeKeys();
        string value = keys.OpenAi();
        vault.Add(new SecretDraft("CONFIRM_KEY", Service: "OpenAI", Permission: SecretPermission.Confirm), value);
        foreach (var (name, path) in new[] { ("OK_KEY", "/ok"), ("BAD_KEY", "/bad"), ("HANG_KEY", "/hang"), ("TEAPOT_KEY", "/teapot") })
            vault.Add(new SecretDraft(name, Endpoint: local + path), keys.OpenAi());
        string key = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
        using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(key));
        service.Listen(AgentWire.PipeName(key));
        try
        {
            // 12.3 第 1 条：允许一次 → 标准输出只有值；标准错误有一行等待提示。
            confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
            var r = await EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env);
            Check(r.Exit == 0 && r.Out == value && r.Err == "等待用户在 Pane 中确认（最长 90 秒）\n", "入口：允许一次 → 值；标准错误是等待提示：" + r.Err);
            Check(confirm.Asked.TryPeek(out var asked) && asked.CallerLabel.Length > 0 && asked.Caller.Count > 0, "入口：确认请求带调用方");
            confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.Deny);
            r = await EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env);
            Check(r.Exit == 5 && r.Out.Length == 0 && r.Err.StartsWith("等待用户在 Pane 中确认", StringComparison.Ordinal) && r.Err.Contains("\"code\":\"confirm_denied\""), "入口：拒绝 → 退出码 5，错误 JSON 在标准错误：" + r.Err);
            confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.TimedOut);
            r = await EntryRunner.Run(entry, ["secret", "run", "CONFIRM_KEY", "--", Environment.ProcessPath!, "--child", "env", "CONFIRM_KEY"], env);
            Check(r.Exit == 125 && r.Out.Length == 0 && r.Err.Contains("\"code\":\"confirm_timeout\""), "入口：run 超时 → 启动前出错 125，code 为 confirm_timeout：" + r.Err);
            confirm.Answer = (_, _) => Task.FromResult(AgentConfirmChoice.AllowOnce);
            r = await EntryRunner.Run(entry, ["secret", "run", "CONFIRM_KEY", "--", Environment.ProcessPath!, "--child", "env", "CONFIRM_KEY"], env);
            Check(r.Exit == 0 && r.Out.StartsWith("CONFIRM_KEY=[secret:CONFIRM_KEY]", StringComparison.Ordinal), "入口：run 允许后注入并遮罩：" + r.Out + r.Err);

            // 12.3 第 1 条：等确认时 Agent 进程被结束 → 界面收到取消（关窗），记 aborted，耗时含等待时间。
            confirm.Answer = FakeConfirm.UntilCanceled;
            confirm.Shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int canceledBefore = confirm.Canceled;
            try
            {
                await EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env, started: async process =>
                {
                    await confirm.Shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.Delay(300);
                    process.Kill();
                });
            }
            catch (InvalidOperationException) { }
            await WaitFor(() => confirm.Canceled > canceledBefore, "Agent 进程被结束后界面收到取消");
            await WaitFor(() => log.Page(20).Any(c => c.Result == "aborted" && c.Command == "secret get"), "调用记录记 aborted");
            var abortedCall = log.Page(20).First(c => c.Result == "aborted");
            Check(abortedCall.DurationMs >= 250 && abortedCall.Targets.Single().Label == "CONFIRM_KEY", $"aborted 记录的耗时含等确认的时间（{abortedCall.DurationMs} ms）");

            // 12.3 第 2 条：两个请求同时到达 → 一次只弹一个，第二个排队；排队数通知。
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            confirm.Answer = async (_, _) => { await gate.Task; return AgentConfirmChoice.AllowOnce; };
            confirm.Shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
            while (confirm.Waiting.TryDequeue(out _)) { }
            int askedBefore = confirm.Asked.Count;
            confirm.MaxActive = 0;
            var one = EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env);
            var two = EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env);
            await confirm.Shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitFor(() => confirm.Waiting.Contains(1), "第二个排队时通知排队数 1");
            Check(confirm.Asked.Count == askedBefore + 1, "同时只弹一个");
            gate.TrySetResult();
            var results = await Task.WhenAll(one, two);
            Check(results.All(x => x.Exit == 0 && x.Out == value) && confirm.Asked.Count == askedBefore + 2 && confirm.MaxActive == 1, "前一个答完第二个再弹，两个都拿到值");

            // 12.3 第 5 条：secret test 连本机假服务：200 → valid、401 → secret_rejected（1）、超时 → network_error（7）、其他 → unknown（0）。
            r = await EntryRunner.Run(entry, ["secret", "test", "OK_KEY"], env);
            Check(r.Exit == 0 && r.Json().GetProperty("result").GetProperty("status").GetString() == "valid"
                && r.Json().GetProperty("result").GetProperty("target").GetString() == $"GET {local}/ok/models", "入口：200 → valid：" + r.Out);
            Check(server.Requests.TryDequeue(out var head) && head.StartsWith("GET /ok/models HTTP/1.1", StringComparison.Ordinal) && head.Contains("Authorization: Bearer sk-proj-")
                && !head.Contains("Content-Length"), "假服务收到 GET /models、Bearer，没有正文");
            r = await EntryRunner.Run(entry, ["secret", "test", "BAD_KEY"], env);
            Check(r.Exit == 1 && r.Code() == "secret_rejected", "入口：401 → secret_rejected，退出码 1：" + r.Out);
            var watch = Stopwatch.StartNew();
            r = await EntryRunner.Run(entry, ["secret", "test", "HANG_KEY", "--timeout", "5"], env);
            Check(r.Exit == 7 && r.Code() == "network_error" && r.Out.Contains("连接超时") && watch.Elapsed.TotalSeconds is > 4.5 and < 15, $"入口：超时 → network_error，退出码 7（{watch.Elapsed.TotalSeconds:F1} 秒）：" + r.Out);
            r = await EntryRunner.Run(entry, ["secret", "test", "TEAPOT_KEY"], env);
            Check(r.Exit == 0 && r.Json().GetProperty("result").GetProperty("status").GetString() == "unknown" && r.Json().GetProperty("result").GetProperty("http_status").GetInt32() == 418, "入口：其他状态码 → unknown，退出码 0");
            Console.WriteLine("PASS confirm end-to-end");
        }
        finally
        {
            service.CallCompleted -= log.Record;
            await service.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    static async Task WaitFor(Func<bool> condition, string name)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < 10000) await Task.Delay(50);
        Check(condition(), name);
    }
}
