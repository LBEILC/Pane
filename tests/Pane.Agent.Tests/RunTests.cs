using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pane.Cli;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using static Program;

// PANE-107：secret get / secret run / --from-clip --as 的契约快照、遮罩测试（任务 200 12.4）和真实入口的场景（12.2 第 7、8、9、15 项）。
// 值全是按 6.2 格式随机生成的假 key；子程序是本测试程序自己（--child 模式）和系统自带的 cmd。不用 python（可能是应用商店的占位程序）。
internal static class RunTests
{
    // ---------------- 子程序替身 ----------------

    /// <summary>Pane.Agent.Tests.exe --child &lt;模式&gt; …：被 pane secret run 拉起时扮演子程序。输出一律按 UTF-8 原始字节写。</summary>
    public static int Child(string[] args)
    {
        var stdout = Console.OpenStandardOutput();
        var stderr = Console.OpenStandardError();
        static void Write(Stream stream, string text) { var bytes = Encoding.UTF8.GetBytes(text); stream.Write(bytes); stream.Flush(); }
        static string Value(string name) => Environment.GetEnvironmentVariable(name) ?? "<unset>";
        switch (args[0])
        {
            case "env":
                // 打印值本身（应被遮住）和值的摘要（证明注入的是对的值）。
                foreach (var name in args[1..]) Write(stdout, $"{name}={Value(name)} sha={Hash(Value(name))}\n");
                return 0;
            case "stderr":
                Write(stderr, "err:" + Value(args[1]) + "\n");
                Write(stdout, "out:ok\n");
                return 3;
            case "url":
                Write(stdout, "q=" + Uri.EscapeDataString(Value(args[1])) + "&lower=" + LowerHex(Uri.EscapeDataString(Value(args[1]))) + "\n");
                return 0;
            case "args":
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                {
                    json.WriteStartArray();
                    foreach (var arg in args[1..]) json.WriteStringValue(arg);
                    json.WriteEndArray();
                }
                stdout.Write(buffer.WrittenSpan); stdout.Flush();
                return 0;
            }
            case "split":
            {
                // 先写值的开头一截再停住（像在等输入），过一会儿再写剩下的。
                string value = Value(args[1]);
                int cut = int.Parse(args[2]);
                Write(stdout, "head:" + value[..cut]);
                Thread.Sleep(int.Parse(args[3]));
                Write(stdout, value[cut..] + "\nagain:" + value + "\n");
                return 0;
            }
            case "big":
            {
                long total = long.Parse(args[1]) * 1024 * 1024;
                string? value = args.Length > 2 ? Value(args[2]) : null;
                WriteBig(stdout, total, value);
                return 0;
            }
            case "stdin":
            {
                using var input = Console.OpenStandardInput();
                var data = new MemoryStream();
                input.CopyTo(data);
                Write(stdout, "stdin=" + Encoding.UTF8.GetString(data.ToArray()) + "\n");
                return 0;
            }
            case "cwd":
                Write(stdout, "cwd=" + Environment.CurrentDirectory + "\n");
                return 0;
            case "mark":
                File.WriteAllText(args[1], "started");
                Thread.Sleep(int.Parse(args[2]));
                return 0;
            default:
                return 99;
        }
    }

    /// <summary>大量输出：每行 100 字节左右的普通文字（含 sk- 这类会让匹配进入中间状态的字节），每 1000 行夹一个值。</summary>
    internal static long WriteBig(Stream stream, long total, string? value)
    {
        var block = BigBlock(value);
        long written = 0;
        while (written < total)
        {
            int n = (int)Math.Min(block.Length, total - written);
            stream.Write(block, 0, n);
            written += n;
        }
        stream.Flush();
        return written;
    }

    internal static byte[] BigBlock(string? value)
    {
        var text = new StringBuilder();
        for (int line = 0; text.Length < 256 * 1024; line++)
        {
            text.Append("line ").Append(line.ToString("D6")).Append(" sample output with sk- like tokens ghp_ and https://example.com/a?b=c ");
            if (value != null && line % 1000 == 500) text.Append(value);
            text.Append(" 结果正常\n");
        }
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>网址编码里的十六进制改成小写（%2F → %2f），其余不动。</summary>
    static string LowerHex(string escaped) =>
        System.Text.RegularExpressions.Regex.Replace(escaped, "%[0-9A-F]{2}", m => m.Value.ToLowerInvariant());

    static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    // ---------------- 契约快照 ----------------

    sealed class BlockingClips(SecretTests.FakeClips inner) : ISecretClipSource
    {
        public bool Block;
        public TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Enabled => inner.Enabled;
        public async Task<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken token)
        {
            if (!Block) return await inner.WaitReadyAsync(timeout, token);
            Blocked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return false;
        }
        public ClipEntry? Evaluate(string id) => inner.Evaluate(id);
        public void Remove(string id) => inner.Remove(id);
    }

    static readonly DateTimeOffset fixedTime = new(2026, 12, 17, 10, 32, 5, TimeSpan.FromHours(8));

    static (AgentService Service, SecretVault Vault, SecretTests.FakeClips Clips, BlockingClips Blocking) Wired(string directory, int? seed = null)
    {
        int counter = 0;
        var clips = new SecretTests.FakeClips();
        var blocking = new BlockingClips(clips);
        var vault = new SecretVault(directory, blocking, () => fixedTime, seed == null ? null : () => "sec_fixture" + (++counter).ToString("D4"));
        vault.Load();
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(service, vault, blocking, TimeSpan.Zero);
        SecretUseCommands.Register(service, vault, blocking, TimeSpan.Zero);
        return (service, vault, clips, blocking);
    }

    /// <summary>像入口一样拆开 -- 前后：前面是 argv，后面是子程序（只给文件名和参数个数）。</summary>
    static AgentOutcome CallRun(AgentService service, string[] all, out AgentConnection connection, AgentCaller? caller = null)
    {
        int dash = Array.IndexOf(all, "--");
        var argv = dash < 0 ? all : all[..dash];
        AgentChild? child = dash < 0 ? null : new(dash + 1 < all.Length ? Path.GetFileName(all[dash + 1]) : "", Math.Max(0, all.Length - dash - 2));
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, @"C:\Users\你\project", "2.1.0", 4120, null, child);
        connection = new AgentConnection(request, caller, (_, _) => Task.CompletedTask);
        return service.HandleAsync(connection, default).GetAwaiter().GetResult();
    }

    /// <summary>契约快照的「密钥使用」一节（新增，不改既有各节）：get 的原始输出与 --json、run 回给入口的变量名和遮罩标签、各错误码。</summary>
    internal static void Snapshot(StringBuilder text)
    {
        string root = Directory.CreateTempSubdirectory("pane107-contract-").FullName;
        try
        {
            var keys = new SecretTests.FakeKeys(107);
            var (service, vault, clips, _) = Wired(Path.Combine(root, "agent"), seed: 1);
            vault.Add(new SecretDraft("OPENAI_API_KEY", Service: "OpenAI"), keys.OpenAi());
            vault.Add(new SecretDraft("DEEPSEEK_KEY"), "sk-" + keys.Token(32));
            vault.Add(new SecretDraft("CONFIRM_KEY", Permission: SecretPermission.Confirm), keys.GitHub());
            clips.Add("c1", keys.OpenAi());
            clips.Add("c2", keys.Env(out _));
            clips.Add("c3", "截图", ClipKind.Image);
            clips.Add("c4", "  short  ");
            text.Append("## 密钥使用（PANE-107：secret get / run / --from-clip --as）\n\n");
            text.Append("下面的 exit 是 Pane 回给入口的退出码；secret run 在子进程启动前的错误由入口统一改为 125（任务 200 4.6 末段），找不到程序 127、不能运行 126 由入口判断。\n\n");
            foreach (var all in new string[][]
            {
                ["capabilities"],
                ["secret", "get", "OPENAI_API_KEY"],
                ["secret", "get", "openai_api_key", "--json"],
                ["secret", "get", "OPENAI_API_KEY", "--json", "--pretty"],
                ["secret", "get", "MISSING_KEY"],
                ["secret", "get", "BAD-NAME"],
                ["secret", "get", "CONFIRM_KEY"],
                ["secret", "get"],
                ["secret", "get", "OPENAI_API_KEY", "--timeout", "3"],
                ["secret", "get", "OPENAI_API_KEY", "--from-clip", "c1"],
                ["secret", "run", "OPENAI_API_KEY", "--", "python.exe", "app.py"],
                ["secret", "run", "DEEPSEEK_KEY:OPENAI_API_KEY", "OPENAI_API_KEY:OPENAI_KEY_2", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c2", "--part", "2", "--as", "GH", "--from-clip", "c1", "--as", "FOO", "--", "node.exe"],
                ["secret", "run", "OPENAI_API_KEY", "--from-clip", "c1", "--as", "COPIED", "--timeout", "30", "--", "cmd.exe", "/c", "set"],
                ["secret", "run", "OPENAI_API_KEY"],
                ["secret", "run", "OPENAI_API_KEY", "--"],
                ["secret", "run", "--", "python.exe"],
                ["secret", "run", "MISSING_KEY", "--", "python.exe"],
                ["secret", "run", "CONFIRM_KEY", "--", "python.exe"],
                ["secret", "run", "BAD-NAME", "--", "python.exe"],
                ["secret", "run", "OPENAI_API_KEY:1BAD", "--", "python.exe"],
                ["secret", "run", "OPENAI_API_KEY", "DEEPSEEK_KEY:openai_api_key", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c1", "--as", "X", "--from-clip", "c2", "--as", "x", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c1", "--", "python.exe"],
                ["secret", "run", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--part", "1", "--from-clip", "c2", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c2", "--part", "1", "--part", "2", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c2", "--part", "0", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c1", "--as", "BAD-VAR", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c2", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c2", "--part", "9", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "missing", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c3", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "--from-clip", "c4", "--as", "FOO", "--", "python.exe"],
                ["secret", "run", "OPENAI_API_KEY", "--timeout", "601", "--", "python.exe"],
                ["secret", "run", "OPENAI_API_KEY", "--foo", "--", "python.exe"],
                ["secret", "run", "OPENAI_API_KEY", "--timeout"],
            }) Add(text, service, vault, all);
            text.Append("## 密钥使用：剪贴板能力停用 / 历史未就绪\n\n");
            clips.Enabled = false;
            Add(text, service, vault, ["secret", "run", "--from-clip", "c1", "--as", "FOO", "--", "python.exe"]);
            Add(text, service, vault, ["secret", "run", "OPENAI_API_KEY", "--", "python.exe"]);
            clips.Enabled = true; clips.Ready = false;
            Add(text, service, vault, ["secret", "run", "--from-clip", "c1", "--as", "FOO", "--", "python.exe"]);
        }
        finally { Directory.Delete(root, true); }
    }

    static void Add(StringBuilder text, AgentService service, SecretVault vault, string[] all)
    {
        var outcome = CallRun(service, all, out var connection);
        text.Append("$ pane ").Append(string.Join(' ', all)).Append('\n');
        text.Append("exit=").Append(outcome.Response.Exit).Append(" result=").Append(outcome.Result).Append('\n');
        if (outcome.Response.Stdout != null)
        {
            // get 的原始值不进快照（随机生成），只记长度；--json 时把值换成占位。
            string stdout = outcome.Response.Stdout;
            foreach (var secret in vault.All) { string value = vault.Reveal(secret.Id); stdout = stdout.Replace(value, "<value:" + secret.Name + ">"); }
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

    // ---------------- 进程内：参数、取值、遮罩 ----------------

    public static void RunUnit()
    {
        Strings.Initialize("zh-Hans");
        Behaviour();
        MaskBoundaries();
        MaskForms();
        MaskHold().GetAwaiter().GetResult();
        MaskThroughput();
        BatchQuoting();
        Lookup();
        Console.WriteLine("PASS secret run unit");
    }

    static void Behaviour()
    {
        string root = Directory.CreateTempSubdirectory("pane107-unit-").FullName;
        try
        {
            var keys = new SecretTests.FakeKeys();
            var (service, vault, clips, _) = Wired(Path.Combine(root, "agent"));
            string openai = keys.OpenAi(), deepseek = "sk-" + keys.Token(32), copied = keys.Anthropic();
            var a = vault.Add(new SecretDraft("OPENAI_API_KEY"), openai);
            vault.Add(new SecretDraft("DEEPSEEK_KEY"), deepseek);
            clips.Add("c1", copied);
            clips.Add("env", keys.Env(out var envValues));
            Check(vault.Find("OPENAI_API_KEY")!.LastUsed == null, "新存入的没有 LastUsed");
            var caller = new AgentCaller(["bash.exe", "claude.exe"], "claude.exe");
            var ok = CallRun(service, ["secret", "run", "OPENAI_API_KEY", "DEEPSEEK_KEY:OPENAI_BASE_KEY", "--from-clip", "c1", "--as", "COPIED", "--from-clip", "env", "--part", "2", "--as", "GH",
                "--", @"C:\Tools\python.exe", "x.py"], out var connection, caller);
            var run = ok.Response.Run!;
            Check(ok.Result == "ok" && ok.Response.Exit == 0 && ok.Response.Stdout == null && ok.Response.Stderr == null, "run 成功只回 env 与 mask");
            Check(run.Env["OPENAI_API_KEY"] == openai && run.Env["OPENAI_BASE_KEY"] == deepseek && run.Env["COPIED"] == copied && run.Env["GH"] == envValues[1], "env：NAME、NAME:VAR、--as（含 --part）");
            Check(run.Mask.SequenceEqual([("OPENAI_API_KEY", openai), ("DEEPSEEK_KEY", deepseek), ("COPIED", copied), ("GH", envValues[1])]), "mask 标签：密钥用 NAME（不是 VAR），--as 用 VAR");
            Check(vault.Find("OPENAI_API_KEY")!.LastUsed == fixedTime && vault.Find("DEEPSEEK_KEY")!.LastUsed == fixedTime, "成功取值时更新 LastUsed");
            Check(clips.Has("c1") && clips.Has("env") && vault.All.Count == 2, "--as 的条目不删、不进密钥库");
            Check(connection.Program == "python.exe" && connection.Command == "secret run", "调用记录：命令与子程序文件名");
            var targets = connection.Targets;
            Check(targets.Count == 4 && targets[0] == AgentCallFormat.SecretTarget(a.Id, "OPENAI_API_KEY") && targets[1].Label == "DEEPSEEK_KEY"
                && targets[2] is { Kind: AgentTargetKind.Clip, Id: "c1" } && targets[2].Label.StartsWith("文本 · Microsoft Edge (anthropic ", StringComparison.Ordinal)
                && targets[3] is { Kind: AgentTargetKind.Clip, Id: "env" }, "Targets：用到的密钥和剪贴板条目");
            Check(targets.All(t => !t.Label.Contains(openai[8..]) && !t.Label.Contains(copied[14..]) && !t.Label.Contains(deepseek[3..])), "Targets 不含值");
            // 同一个密钥用两次只记一次、只取一次。
            var twice = CallRun(service, ["secret", "run", "OPENAI_API_KEY", "OPENAI_API_KEY:SECOND", "--", "x.exe"], out var twiceConnection);
            Check(twice.Response.Run!.Env.Count == 2 && twice.Response.Run.Mask.Count == 1 && twiceConnection.Targets.Count == 1, "同一密钥两个变量名：mask 去重、只记一次");
            // 失败时不更新 LastUsed、不回 run。
            vault.MarkUsed(a.Id);
            var before = vault.Find("DEEPSEEK_KEY")!.LastUsed;
            var failed = CallRun(service, ["secret", "run", "DEEPSEEK_KEY", "MISSING", "--", "x.exe"], out _);
            Check(failed.Result == "secret_not_found" && failed.Response.Run == null && failed.Response.Stdout == null && failed.Response.Stderr!.Contains("MISSING"), "找不到时错误写标准错误");
            // get：只有值，不带换行；--json；能力停用（密钥库卸下）。
            var get = Program.Call(service, "secret", "get", "openai_api_key");
            Check(get.Response.Stdout == openai && get.Response.Stderr == null && get.Result == "ok", "get 标准输出只有值、不分大小写找");
            var json = JsonDocument.Parse(Program.Call(service, "secret", "get", "OPENAI_API_KEY", "--json").Response.Stdout!).RootElement.GetProperty("result");
            Check(json.GetProperty("name").GetString() == "OPENAI_API_KEY" && json.GetProperty("value").GetString() == openai, "get --json");
            vault.Unload();
            Check(Program.Call(service, "secret", "get", "OPENAI_API_KEY").Result == "capability_disabled", "密钥库卸下时 get 回 capability_disabled");
            vault.Load();
            // 值文件解不开：secret_unreadable（退出码 7）。
            File.WriteAllBytes(Path.Combine(root, "agent", "secrets", a.Id), [1, 2, 3, 4]);
            var unreadable = Program.Call(service, "secret", "get", "OPENAI_API_KEY");
            Check(unreadable.Result == "secret_unreadable" && unreadable.Response.Exit == 7 && unreadable.Response.Stdout == null, "get 解不开报 secret_unreadable");
            Check(CallRun(service, ["secret", "run", "OPENAI_API_KEY", "--", "x.exe"], out _).Result == "secret_unreadable", "run 解不开报 secret_unreadable");
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>参照实现：整段一次性做「最靠前、同起点最长」的不重叠替换。</summary>
    static byte[] Reference(byte[] text, IReadOnlyList<(byte[] Pattern, byte[] Replacement)> patterns)
    {
        var output = new List<byte>();
        for (int i = 0; i < text.Length;)
        {
            int best = -1;
            for (int p = 0; p < patterns.Count; p++)
                if (patterns[p].Pattern.Length <= text.Length - i && text.AsSpan(i, patterns[p].Pattern.Length).SequenceEqual(patterns[p].Pattern)
                    && (best < 0 || patterns[p].Pattern.Length > patterns[best].Pattern.Length)) best = p;
            if (best < 0) { output.Add(text[i]); i++; }
            else { output.AddRange(patterns[best].Replacement); i += patterns[best].Pattern.Length; }
        }
        return output.ToArray();
    }

    static List<(byte[] Pattern, byte[] Replacement)> ReferencePatterns(IEnumerable<(string Label, string Value)> values, uint console, uint ansi)
    {
        var list = new List<(byte[], byte[])>();
        var seen = new HashSet<string>();
        foreach (var (label, value) in values)
        {
            if (value.Length < MaskPatterns.MinValueLength) continue;
            foreach (var form in MaskPatterns.Forms(value, console, ansi))
                if (seen.Add(Convert.ToBase64String(form))) list.Add((form, Encoding.UTF8.GetBytes("[secret:" + label + "]")));
        }
        return list;
    }

    /// <summary>按给定的分块送入，流结束时 Flush。</summary>
    static byte[] Masked(MaskPatterns patterns, byte[] text, IEnumerable<int> cuts)
    {
        var sink = new ArrayBufferWriter<byte>();
        var masker = new StreamMasker(patterns);
        int last = 0;
        foreach (int cut in cuts.Append(text.Length)) { masker.Write(text.AsSpan(last, cut - last), sink); last = cut; }
        masker.Flush(sink);
        return sink.WrittenSpan.ToArray();
    }

    static void MaskBoundaries()
    {
        var keys = new SecretTests.FakeKeys(1070);
        string a = keys.OpenAi(), b = keys.GitHub();
        var values = new List<(string, string)> { ("A", a), ("B", b) };
        var patterns = MaskPatterns.Create(values, 65001, 65001);
        var reference = ReferencePatterns(values, 65001, 65001);
        var text = Encoding.UTF8.GetBytes($"前缀 {a} 中间 sk-proj-短 {b}{a} 结尾 {a[..20]}");
        var expected = Reference(text, reference);
        Check(Encoding.UTF8.GetString(expected) == "前缀 [secret:A] 中间 sk-proj-短 [secret:B][secret:A] 结尾 " + a[..20], "参照实现结果正确");
        // 任意字节位置切成两块、三块都遮得住（中文的 UTF-8 多字节也会被切开）。
        for (int i = 0; i <= text.Length; i++)
        {
            Check(Masked(patterns, text, [i]).AsSpan().SequenceEqual(expected), "两块：在第 " + i + " 字节切开");
            for (int j = i; j <= text.Length; j += 7) Check(Masked(patterns, text, [i, j]).AsSpan().SequenceEqual(expected), $"三块：{i}、{j}");
        }
        Check(Masked(patterns, text, Enumerable.Range(1, text.Length - 1)).AsSpan().SequenceEqual(expected), "每次一个字节");

        // 多值重叠（随机）：小字母表下大量共享前缀、互相包含、首尾相接，任意分块和参照实现逐字节一致。
        var random = new Random(107);
        int cases = 0;
        for (int round = 0; round < 400; round++)
        {
            string Word(int length) { var c = new char[length]; for (int k = 0; k < length; k++) c[k] = "abc"[random.Next(3)]; return new string(c); }
            var set = new List<(string, string)>();
            for (int k = 0, n = random.Next(1, 6); k < n; k++)
            {
                string word = Word(random.Next(8, 14));
                // 一部分值故意包含另一个值、或者是另一个值加前后缀（7.4：重叠时先匹配最长的）。
                if (set.Count > 0 && random.Next(3) == 0) { var (_, contained) = set[random.Next(set.Count)]; word = Word(random.Next(0, 3)) + contained + Word(random.Next(0, 3)); }
                set.Add(("V" + k, word));
            }
            var sample = new StringBuilder();
            for (int k = 0; k < 30; k++) sample.Append(random.Next(3) == 0 ? set[random.Next(set.Count)].Item2 : Word(random.Next(1, 8)));
            var bytes = Encoding.UTF8.GetBytes(sample.ToString());
            var table = MaskPatterns.Create(set, 65001, 65001);
            var want = Reference(bytes, ReferencePatterns(set, 65001, 65001));
            for (int t = 0; t < 6; t++)
            {
                var cuts = new SortedSet<int>();
                for (int k = random.Next(0, 12); k > 0; k--) cuts.Add(random.Next(0, bytes.Length + 1));
                Check(Masked(table, bytes, cuts).AsSpan().SequenceEqual(want), "随机重叠与分块，第 " + round + " 轮");
                cases++;
            }
        }
        // 包含关系：长的值整体换掉，不会只换里面的短值而露出其余部分。
        string inner = keys.Token(16), outer = "prefix-" + inner + "-suffix";
        var nested = MaskPatterns.Create([("INNER", inner), ("OUTER", outer)], 65001, 65001);
        Check(Encoding.UTF8.GetString(Masked(nested, Encoding.UTF8.GetBytes("x" + outer + "y" + inner + "z"), [9])) == "x[secret:OUTER]y[secret:INNER]z", "包含关系取最长的");
        // 短于 8 个字符的值不遮。
        Check(MaskPatterns.Create([("S", "1234567")], 65001, 65001).Count == 0, "短于 8 个字符不遮");
        Console.WriteLine($"PASS mask boundaries bytes={text.Length} random-cases={cases}");
    }

    static void MaskForms()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var keys = new SecretTests.FakeKeys(1071);
        // 含中文的值（如带中文的口令）：UTF-8 和 GBK 字节不同，两种都要遮。
        string chinese = "口令-" + keys.Token(12) + "-密钥";
        // 含 / + = 的值：网址编码形式和原值不同。
        string base64ish = keys.Token(10) + "/" + keys.Token(6) + "+" + keys.Token(6) + "==";
        var values = new List<(string, string)> { ("CN", chinese), ("B64", base64ish) };
        var table = MaskPatterns.Create(values, 936, 936);
        var output = new MemoryStream();
        void Put(byte[] bytes) => output.Write(bytes);
        Put(Encoding.UTF8.GetBytes("utf8:" + chinese + "\n"));
        Put(gbk.GetBytes("gbk:" + chinese + "\n"));
        Put(Encoding.ASCII.GetBytes("url:" + Uri.EscapeDataString(base64ish) + "\nlower:" + LowerHex(Uri.EscapeDataString(base64ish)) + "\nraw:" + base64ish + "\n"));
        Put(Encoding.ASCII.GetBytes("urlcn:" + Uri.EscapeDataString(chinese) + "\n"));
        var bytes = output.ToArray();
        var masked = Masked(table, bytes, [bytes.Length / 3, bytes.Length / 2]);
        // 按字节比：GBK 那一行除了值以外是 ASCII。
        string Ascii(byte[] data) => Encoding.Latin1.GetString(data);
        string result = Ascii(masked);
        Check(result == "utf8:[secret:CN]\ngbk:[secret:CN]\nurl:[secret:B64]\nlower:[secret:B64]\nraw:[secret:B64]\nurlcn:[secret:CN]\n", "UTF-8、GBK、网址编码（大小写）都遮住：" + result);
        // 当前控制台是 UTF-8、系统 ANSI 是 GBK 时两种都加；没有控制台时用 ANSI。
        byte[] gbkBytes = gbk.GetBytes(chinese);
        Check(MaskPatterns.Forms(chinese, 65001, 936).Count(f => f.AsSpan().SequenceEqual(gbkBytes)) == 1 && MaskPatterns.Forms(chinese, 0, 936).Count(f => f.AsSpan().SequenceEqual(gbkBytes)) == 1
            && MaskPatterns.Forms(chinese, 65001, 936).Count() == 4, "控制台 UTF-8 / 没有控制台时用系统 ANSI 代码页（UTF-8、GBK、网址编码大小写）");
        Check(MaskPatterns.Forms(keys.OpenAi(), 936, 936).Count() == 1, "纯 ASCII 的值只有一种形式（各形式相同去重）");
        // 不能用代码页无损表示的值（GBK 没有的字符）不生成那种形式。
        Check(MaskPatterns.Forms("emoji-😀-" + keys.Token(8), 1252, 1252).Count() == 3, "代码页表示不了时跳过（UTF-8 + 网址编码大小写）");
        Console.WriteLine("PASS mask forms utf8/gbk/url");
    }

    /// <summary>记录写入时间的输出流。</summary>
    sealed class Recorder : Stream
    {
        readonly Stopwatch watch = Stopwatch.StartNew();
        public readonly List<(double Ms, byte[] Data)> Writes = [];
        public byte[] All { get { lock (Writes) return Writes.SelectMany(w => w.Data).ToArray(); } }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) { lock (Writes) Writes.Add((watch.Elapsed.TotalMilliseconds, buffer.ToArray())); }
        public override void Flush() { }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    static async Task MaskHold()
    {
        var keys = new SecretTests.FakeKeys(1072);
        string value = keys.OpenAi();
        var table = MaskPatterns.Create([("K", value)], 65001, 65001);
        using var server = new AnonymousPipeServerStream(PipeDirection.Out);
        using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
        var recorder = new Recorder();
        var pump = MaskPump.RunAsync(client, recorder, table, MaskPump.Hold);
        var watch = Stopwatch.StartNew();
        // 写出值的开头一截后停住：压着不写，500 ms 后写出（最多泄露这一截）。
        server.Write(Encoding.UTF8.GetBytes("ok " + value[..14])); server.Flush();
        await Task.Delay(300);
        Check(Encoding.UTF8.GetString(recorder.All) == "ok ", "开头一截先压着：" + Encoding.UTF8.GetString(recorder.All));
        await Task.Delay(700);
        var flushed = recorder.Writes.Last();
        Check(Encoding.UTF8.GetString(recorder.All) == "ok " + value[..14] && flushed.Ms is > 450 and < 900, $"500 ms 无新数据就写出（{flushed.Ms:F0} ms）");
        // 之后补齐的剩余部分照样换成 [secret:K]，后面再出现的完整值也遮住。
        server.Write(Encoding.UTF8.GetBytes(value[14..] + " / " + value + " end\n")); server.Flush();
        server.Close();
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        string all = Encoding.UTF8.GetString(recorder.All);
        Check(all == "ok " + value[..14] + "[secret:K] / [secret:K] end\n", "卡住后只泄露开头一截，后续仍遮住：" + all);
        Check(!all.Contains(value[14..]), "值的其余部分没有出现");
        Console.WriteLine($"PASS mask hold flushed-at={flushed.Ms:F0}ms");
    }

    /// <summary>吞吐（进程内）：100 MB 按 64 KB 分块经遮罩，对比直接拷贝。</summary>
    static void MaskThroughput()
    {
        var keys = new SecretTests.FakeKeys(1073);
        string[] values = [keys.OpenAi(), keys.GitHub(), keys.Anthropic()];
        var table = MaskPatterns.Create(values.Select((v, i) => ("K" + i, v)), 936, 936);
        var block = BigBlock(values[0]);
        const long total = 100L * 1024 * 1024;
        var sink = new ArrayBufferWriter<byte>(1024 * 1024);
        double Measure(Action<ReadOnlySpan<byte>> feed)
        {
            var watch = Stopwatch.StartNew();
            for (long done = 0; done < total; done += 64 * 1024)
            {
                int offset = (int)(done % (block.Length - 64 * 1024));
                feed(block.AsSpan(offset, 64 * 1024));
                sink.ResetWrittenCount();
            }
            return total / 1024.0 / 1024.0 / watch.Elapsed.TotalSeconds;
        }
        double copy = Measure(chunk => sink.Write(chunk));
        var masker = new StreamMasker(table);
        long replaced = 0;
        double masked = Measure(chunk =>
        {
            masker.Write(chunk, sink);
            var span = sink.WrittenSpan;
            for (int i = span.IndexOf("[secret:"u8); i >= 0; i = span.IndexOf("[secret:"u8)) { replaced++; span = span[(i + 8)..]; }
        });
        Console.WriteLine($"MEASURE mask in-process 100MB copy={copy:F0}MB/s masked={masked:F0}MB/s replaced={replaced}");
        Check(replaced > 0 && masked > 200, "进程内遮罩吞吐 > 200 MB/s");
    }

    static void BatchQuoting()
    {
        Check(ChildRunner.BatchCommandLine(@"C:\x\a b.cmd", []) == "\"\"C:\\x\\a b.cmd\"\"", "脚本路径总带引号，整段外面再一对");
        Check(ChildRunner.BatchCommandLine(@"C:\x\a.cmd", ["plain", "a b", "", "x&y", "100%", "q\"q", @"trail\"]) ==
            "\"\"C:\\x\\a.cmd\" plain \"a b\" \"\" \"x&y\" \"100%%cd:~,%\" \"q\"\"q\" trail\\\"", "引号、%、空参数与特殊字符");
        Check(ChildRunner.BatchCommandLine(@"C:\x\a.cmd", [@"c:\dir with space\"]) == "\"\"C:\\x\\a.cmd\" \"c:\\dir with space\\\\\"\"", "带引号时末尾反斜杠加倍");
        Check(ChildRunner.BatchCommandLine(@"C:\x\a.cmd", ["a\nb"]) == null, "参数含换行时拒绝");
        Check(ChildRunner.IsBatch(@"C:\x\A.CMD") && ChildRunner.IsBatch("b.Bat") && !ChildRunner.IsBatch("c.exe"), ".cmd / .bat 判断不分大小写");
    }

    static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static void Lookup()
    {
        string root = Directory.CreateTempSubdirectory("pane107-lookup-").FullName;
        try
        {
            string first = Path.Combine(root, "first"), second = Path.Combine(root, "second dir"), cwd = Path.Combine(root, "cwd");
            foreach (var d in new[] { first, second, cwd }) Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(second, "tool.cmd"), "");
            File.WriteAllText(Path.Combine(second, "tool.exe"), "");
            File.WriteAllText(Path.Combine(first, "tool.bat"), "");
            File.WriteAllText(Path.Combine(cwd, "local.exe"), "");
            File.WriteAllText(Path.Combine(first, "script.py"), "");
            string path = first + ";\"" + second + "\";;";
            Check(Same(ChildRunner.Find("tool", path, ".COM;.EXE;.BAT;.CMD", cwd), Path.Combine(first, "tool.bat")), "按 PATH 顺序，目录优先于扩展名顺序");
            Check(Same(ChildRunner.Find("tool", second + ";" + first, ".COM;.EXE;.BAT;.CMD", cwd), Path.Combine(second, "tool.exe")), "同一目录按 PATHEXT 顺序");
            Check(Same(ChildRunner.Find("tool.cmd", path, null, cwd), Path.Combine(second, "tool.cmd")), "带扩展名先试原名；PATHEXT 缺省时用默认");
            Check(ChildRunner.Find("local", path, ".EXE", cwd) == null, "不带目录时不查当前目录");
            Check(Same(ChildRunner.Find(@".\local", path, ".EXE", cwd), Path.Combine(cwd, "local.exe")), "带目录的按工作目录解析");
            Check(ChildRunner.Find(Path.Combine(first, "script.py"), path, ".EXE", cwd) == Path.Combine(first, "script.py"), "带完整路径和扩展名时原名存在就用（运行时报 126）");
            Check(ChildRunner.Find("missing", path, ".EXE", cwd) == null && ChildRunner.Find("", path, ".EXE", cwd) == null, "找不到返回 null");
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------------- 真实入口（12.2 第 7、8、9、15 项） ----------------

    public static async Task RunEndToEnd(string entry)
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane107-e2e-").FullName;
        string instance = "pane107-e2e-" + Guid.NewGuid().ToString("N")[..8];
        string pipeKey = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
        var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance };
        var (service, vault, clips, blocking) = Wired(Path.Combine(root, "agent"));
        var completed = new System.Collections.Concurrent.ConcurrentQueue<(AgentConnection Connection, string Result)>();
        service.CallCompleted += (connection, result, _) => completed.Enqueue((connection, result));
        var keys = new SecretTests.FakeKeys();
        string openai = keys.OpenAi(), other = "sk-" + keys.Token(40), copied = keys.GitHub();
        vault.Add(new SecretDraft("OPENAI_API_KEY", Service: "OpenAI"), openai);
        vault.Add(new SecretDraft("OTHER_KEY"), other);
        vault.Add(new SecretDraft("CONFIRM_KEY", Permission: SecretPermission.Confirm), keys.OpenAi());
        clips.Add("clip1", copied);
        string self = Environment.ProcessPath!;
        string selfName = Path.GetFileName(self);
        using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(pipeKey));
        service.Listen(AgentWire.PipeName(pipeKey));
        try
        {
            // 第 7 项：注入同名变量，输出被遮罩；子程序拿到的确实是这个值（摘要一致）。
            var r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "env", "OPENAI_API_KEY"], env);
            Check(r.Exit == 0 && r.Out == $"OPENAI_API_KEY=[secret:OPENAI_API_KEY] sha={Hash(openai)}\n" && r.Err.Length == 0, "secret run 注入并遮罩：" + r.Out + r.Err);
            Check(vault.Find("OPENAI_API_KEY")!.LastUsed != null, "run 成功后更新 LastUsed");
            await WaitFor(() => completed.Any(c => c.Result == "ok" && c.Connection.Program == selfName), "调用记录带子程序名");
            var call = completed.Last(c => c.Connection.Program == selfName).Connection;
            Check(call.Command == "secret run" && call.Targets.Single().Label == "OPENAI_API_KEY", "调用记录 Targets 记用到的密钥");
            // cmd 打印环境变量（经 PATH 找到 cmd.exe）。
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "cmd", "/d", "/c", "echo %OPENAI_API_KEY%"], env);
            Check(r.Exit == 0 && r.Out.Trim() == "[secret:OPENAI_API_KEY]", "cmd /c echo 输出被遮罩：" + r.Out);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "cmd", "/d", "/c", "exit 7"], env);
            Check(r.Exit == 7 && r.Out.Length == 0 && r.Err.Length == 0, "退出码透传：" + r.Exit);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "pane-no-such-program-107", "x"], env);
            Check(r.Exit == 127 && r.Out.Length == 0 && r.Code(stderr: true) == "command_not_found", "程序不存在 127：" + r.Err);
            string bad = Path.Combine(root, "broken.exe");
            File.WriteAllText(bad, "not a program");
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", bad], env);
            Check(r.Exit == 126 && r.Code(stderr: true) == "command_not_executable", "找到但不能运行 126：" + r.Err);
            // NAME:VAR：以 VAR 注入，遮罩标签仍是 NAME。
            r = await EntryRunner.Run(entry, ["secret", "run", "OTHER_KEY:OPENAI_API_KEY", "--", self, "--child", "env", "OPENAI_API_KEY", "OTHER_KEY"], env);
            Check(r.Exit == 0 && r.Out == $"OPENAI_API_KEY=[secret:OTHER_KEY] sha={Hash(other)}\nOTHER_KEY=<unset> sha={Hash("<unset>")}\n", "NAME:VAR 注入成功：" + r.Out);
            // 标准错误分别遮罩；子程序的退出码照样透传。
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "stderr", "OPENAI_API_KEY"], env);
            Check(r.Exit == 3 && r.Err == "err:[secret:OPENAI_API_KEY]\n" && r.Out == "out:ok\n", "标准错误也遮罩：" + r.Err);
            // 网址编码形式。
            string slashy = keys.Token(12) + "/" + keys.Token(8) + "+=";
            vault.Add(new SecretDraft("URL_KEY"), slashy);
            r = await EntryRunner.Run(entry, ["secret", "run", "URL_KEY", "--", self, "--child", "url", "URL_KEY"], env);
            Check(r.Out == "q=[secret:URL_KEY]&lower=[secret:URL_KEY]\n", "网址编码形式遮住：" + r.Out);
            // 标准输入、工作目录继承；同名变量覆盖调用方环境。
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "stdin"], env, stdin: "来自调用方的输入");
            Check(r.Out == "stdin=来自调用方的输入\n", "标准输入继承：" + r.Out);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "cwd"], env, cwd: root);
            Check(r.Out.TrimEnd() == "cwd=" + root, "工作目录继承：" + r.Out);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "env", "OPENAI_API_KEY"], new Dictionary<string, string?>(env) { ["OPENAI_API_KEY"] = "caller-value-0000" });
            Check(r.Out.EndsWith($"sha={Hash(openai)}\n", StringComparison.Ordinal), "注入的变量覆盖调用方的同名变量");
            // 启动前的错误：退出码 125，错误 JSON 在标准错误，标准输出为空。
            foreach (var (args, code) in new (string[], string)[]
            {
                (["secret", "run", "MISSING_KEY", "--", self], "secret_not_found"),
                (["secret", "run", "OPENAI_API_KEY"], "command_missing"),
                (["secret", "run", "OPENAI_API_KEY", "--"], "command_missing"),
                (["secret", "run", "OPENAI_API_KEY", "OTHER_KEY:openai_api_key", "--", self], "invalid_argument"),
                (["secret", "run", "CONFIRM_KEY", "--", self], "permission_unsupported"),
            })
            {
                r = await EntryRunner.Run(entry, args, env);
                Check(r.Exit == 125 && r.Out.Length == 0 && r.Code(stderr: true) == code, $"启动前出错 125：{string.Join(' ', args)} → {r.Exit} {r.Err}");
            }

            // .cmd / .bat：经 cmd.exe /c，参数按 cmd 规则转义；不带扩展名时按 PATHEXT 找到。
            string scripts = Path.Combine(root, "scripts dir");
            Directory.CreateDirectory(scripts);
            File.WriteAllText(Path.Combine(scripts, "echoargs.cmd"), "@\"" + self + "\" --child args %*\r\n");
            File.WriteAllText(Path.Combine(scripts, "exitcode.bat"), "@exit /b 9\r\n");
            string[] tricky = ["plain", "a b", "", "\"quoted\"", "x&echo injected", "100%", "%OPENAI_API_KEY%", "%PATH%", "^caret", "!bang!", "a|b", "<in>", "trail\\",
                @"C:\dir with space\", "semi;colon", "comma,eq=", "back\\\"slash", "(paren)", "中文 参数"];
            var withPath = new Dictionary<string, string?>(env) { ["PATH"] = scripts + ";" + Environment.GetEnvironmentVariable("PATH") };
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "echoargs", .. tricky], withPath);
            string[]? received = r.Exit == 0 ? JsonSerializer.Deserialize<string[]>(r.Out, TestJson.Default.StringArray) : null;
            Check(received != null && received.SequenceEqual(tricky), "批处理参数原样到达：" + r.Out + r.Err);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", Path.Combine(scripts, "exitcode.bat")], env);
            Check(r.Exit == 9, ".bat 退出码透传：" + r.Exit);
            r = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", "echoargs", "a\nb"], withPath);
            Check(r.Exit == 125 && r.Code(stderr: true) == "invalid_argument", "批处理参数含换行报 invalid_argument：" + r.Err);

            // 第 8 项：get 的标准输出只有值、无换行；PowerShell 的 $env:K = pane secret get 得到的就是假 key。
            r = await EntryRunner.Run(entry, ["secret", "get", "OPENAI_API_KEY"], env);
            Check(r.Exit == 0 && r.Out == openai && r.Err.Length == 0, "get 标准输出只有值、无换行");
            r = await EntryRunner.Run(entry, ["secret", "get", "OPENAI_API_KEY", "--json"], env);
            Check(r.Exit == 0 && r.Json().GetProperty("result").GetProperty("value").GetString() == openai, "get --json");
            r = await EntryRunner.Run(entry, ["secret", "get", "MISSING_KEY"], env);
            Check(r.Exit == 3 && r.Out.Length == 0 && r.Code(stderr: true) == "secret_not_found", "名字不存在：标准输出为空、标准错误是错误 JSON、退出码 3");
            r = await EntryRunner.Run(entry, ["secret", "get", "CONFIRM_KEY"], env);
            Check(r.Exit == 4 && r.Out.Length == 0 && r.Code(stderr: true) == "permission_unsupported", "用前确认的密钥报 permission_unsupported");
            string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(shell))
            {
                string script = "$env:K = & $env:PANE_TEST_ENTRY secret get OPENAI_API_KEY; [Console]::Out.Write('len=' + $env:K.Length + ';ok=' + ($env:K -ceq $env:PANE_TEST_EXPECT))";
                var ps = await EntryRunner.RunProgram(shell, ["-NoProfile", "-NonInteractive", "-Command", script],
                    new Dictionary<string, string?>(env) { ["PANE_TEST_ENTRY"] = entry, ["PANE_TEST_EXPECT"] = openai });
                Check(ps.Out == $"len={openai.Length};ok=True", "PowerShell $env:K 等于假 key、无多余换行：" + ps.Out + ps.Err);
            }
            else Console.WriteLine("SKIP powershell：系统目录里没有 powershell.exe");

            // 第 9 项：--from-clip --as 直接用：注入、遮罩为 [secret:FOO]，条目不删、不进密钥库。
            int before = vault.All.Count;
            completed.Clear();
            r = await EntryRunner.Run(entry, ["secret", "run", "--from-clip", "clip1", "--as", "FOO", "--", self, "--child", "env", "FOO"], env);
            Check(r.Exit == 0 && r.Out == $"FOO=[secret:FOO] sha={Hash(copied)}\n", "--as 注入并遮罩为 [secret:FOO]：" + r.Out + r.Err);
            Check(clips.Has("clip1") && vault.All.Count == before, "--as 的条目不删、不进密钥库");
            await WaitFor(() => completed.Any(c => c.Result == "ok"), "--as 记调用记录");
            var clipCall = completed.Last(c => c.Result == "ok").Connection;
            Check(clipCall.Targets.Single() is { Kind: AgentTargetKind.Clip, Id: "clip1" } t && t.Label.Contains("github") && !t.Label.Contains(copied[6..]), "调用记录记剪贴板条目 id、kind、hint");

            // 500 ms 防卡住：子程序写出值的开头一截后停 1.5 秒，入口在约 500 ms 时写出这一截；补齐的部分仍换成 [secret:…]。
            var timed = await RunTimed(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "split", "OPENAI_API_KEY", "12", "1500"], env);
            Check(timed.Text == "head:" + openai[..12] + "[secret:OPENAI_API_KEY]\nagain:[secret:OPENAI_API_KEY]\n", "卡住后只泄露开头一截：" + timed.Text);
            Check(timed.FirstHeadMs > 0 && timed.TotalMs - timed.FirstHeadMs > 700, $"开头一截在子程序停住期间写出（首段 {timed.FirstHeadMs:F0} ms，结束 {timed.TotalMs:F0} ms）");

            // 吞吐：子程序输出 100 MB（每 1000 行夹一个值），经 pane secret run 与直接运行对比。
            var direct = await RunCount(self, ["--child", "big", "100", "OPENAI_API_KEY"], new Dictionary<string, string?>(env) { ["OPENAI_API_KEY"] = openai }, openai);
            var through = await RunCount(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "big", "100", "OPENAI_API_KEY"], env, openai);
            // 对照：注入一个开头字节在输出里几乎不出现的值，量出多经一个进程转手本身的开销（匹配几乎不介入）。
            vault.Add(new SecretDraft("RARE_KEY"), "QZ" + keys.Token(30));
            var relay = await RunCount(entry, ["secret", "run", "RARE_KEY", "--", self, "--child", "big", "100", "OPENAI_API_KEY"], new Dictionary<string, string?>(env) { ["OPENAI_API_KEY"] = openai }, openai);
            double Rate((int Exit, long Bytes, double Seconds, long Masks, long Leaks) x) => x.Bytes / 1048576.0 / x.Seconds;
            Console.WriteLine($"MEASURE run 100MB direct={direct.Seconds:F2}s ({Rate(direct):F0}MB/s) relay-only={relay.Seconds:F2}s ({Rate(relay):F0}MB/s) masked={through.Seconds:F2}s ({Rate(through):F0}MB/s) replaced={through.Masks} leaked={through.Leaks}");
            Check(through.Exit == 0 && through.Leaks == 0 && through.Masks > 0 && direct.Leaks > 0 && relay.Leaks == direct.Leaks, "100 MB 输出里的值全部遮住");
            Check(Rate(through) > 150 && Rate(through) > Rate(relay) * 0.6, "遮罩吞吐：> 150 MB/s，且不低于只转手时的 60%");

            // 第 15 项：入口等待中按 Ctrl+C（这里发 Ctrl+Break 给入口所在的新进程组）→ 退出码 130，Pane 记 aborted。
            if (EntryRunner.HasConsole())
            {
                blocking.Block = true; completed.Clear();
                var interrupted = await EntryRunner.Run(entry, ["secret", "run", "--from-clip", "clip1", "--as", "FOO", "--", self, "--child", "env", "FOO"], env, group: true, started: async process =>
                {
                    await blocking.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Check(EntryRunner.CtrlBreak(process.Id), "发出 Ctrl+Break");
                });
                blocking.Block = false;
                Check(interrupted.Exit == 130 && interrupted.Code(stderr: true) == "interrupted" && interrupted.Out.Length == 0, "等待中 Ctrl+C：退出码 130、标准错误写 interrupted：" + interrupted.Exit + interrupted.Err);
                await blocking.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await WaitFor(() => completed.Any(c => c.Result == "aborted"), "Ctrl+C 后 Pane 记 aborted");
                var aborted = completed.First(c => c.Result == "aborted").Connection;
                Check(aborted.Command == "secret run" && aborted.Program == selfName, "aborted 记录带命令和子程序名");
                // 子程序运行中按 Ctrl+C：传到同一控制台组里的子程序，pane 透传子程序的退出码。
                string mark = Path.Combine(root, "child-started");
                var during = await EntryRunner.Run(entry, ["secret", "run", "OPENAI_API_KEY", "--", self, "--child", "mark", mark, "20000"], env, group: true, started: async process =>
                {
                    var watch = Stopwatch.StartNew();
                    while (!File.Exists(mark) && watch.ElapsedMilliseconds < 10000) await Task.Delay(20);
                    Check(File.Exists(mark), "子程序已启动");
                    Check(EntryRunner.CtrlBreak(process.Id), "向子程序运行中的进程组发 Ctrl+Break");
                });
                Console.WriteLine($"INFO ctrl-break during child exit=0x{during.Exit:X8}");
                Check(during.Exit == unchecked((int)0xC000013A) && during.Err.Length == 0, "子程序被 Ctrl+Break 结束，退出码透传（STATUS_CONTROL_C_EXIT）");
            }
            else Console.WriteLine("SKIP ctrl-c：测试进程没有控制台，无法发送控制台事件");
            Console.WriteLine("PASS secret run end-to-end");
        }
        finally
        {
            blocking.Block = false;
            await service.DisposeAsync();
            Directory.Delete(root, true);
        }
    }

    /// <summary>运行并逐块记下标准输出到达的时间。</summary>
    static async Task<(string Text, double FirstHeadMs, double TotalMs)> RunTimed(string entry, string[] args, IReadOnlyDictionary<string, string?> env)
    {
        var start = EntryRunner.Start(entry, args, env);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var stream = process.StandardOutput.BaseStream;
        var data = new MemoryStream();
        var buffer = new byte[4096];
        double first = -1;
        int n;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            data.Write(buffer, 0, n);
            if (first < 0 && Encoding.UTF8.GetString(data.ToArray()).StartsWith("head:", StringComparison.Ordinal) && data.Length > 5) first = watch.Elapsed.TotalMilliseconds;
        }
        await process.WaitForExitAsync();
        await error;
        return (Encoding.UTF8.GetString(data.ToArray()), first, watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>运行并只数标准输出的字节、替换次数和值泄露次数（不留整份输出）。</summary>
    static async Task<(int Exit, long Bytes, double Seconds, long Masks, long Leaks)> RunCount(string program, string[] args, IReadOnlyDictionary<string, string?> env, string value)
    {
        var start = EntryRunner.Start(program, args, env);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var stream = process.StandardOutput.BaseStream;
        var buffer = new byte[64 * 1024];
        long bytes = 0, masks = 0, leaks = 0;
        // 值和替换文字都不会跨过 64 字节以上，按「上一块末尾 64 字节 + 本块」数，不重复计数。
        var tail = Array.Empty<byte>();
        byte[] marker = "[secret:"u8.ToArray();
        byte[] needle = Encoding.UTF8.GetBytes(value);
        int n;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            bytes += n;
            var window = tail.Concat(buffer.Take(n)).ToArray();
            masks += Count(window, marker, tail.Length);
            leaks += Count(window, needle, tail.Length);
            tail = window[Math.Max(0, window.Length - 64)..];
        }
        await process.WaitForExitAsync();
        await error;
        return (process.ExitCode, bytes, watch.Elapsed.TotalSeconds, masks, leaks);
    }

    /// <summary>数出现次数，只数结束位置在 skip 之后的（上一块已经数过的不再数）。</summary>
    static long Count(byte[] data, byte[] needle, int skip)
    {
        long count = 0;
        var span = data.AsSpan();
        int offset = 0;
        while (true)
        {
            int i = span[offset..].IndexOf(needle);
            if (i < 0) return count;
            if (offset + i + needle.Length > skip) count++;
            offset += i + 1;
        }
    }

    static async Task WaitFor(Func<bool> condition, string name)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < 3000) await Task.Delay(20);
        Check(condition(), name);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class TestJson : System.Text.Json.Serialization.JsonSerializerContext;
