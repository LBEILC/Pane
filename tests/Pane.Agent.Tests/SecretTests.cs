using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using Pane.Services.Clipboard;

// PANE-106：密钥库命令（secret add --from-clip / list / remove）的契约快照与行为测试。
// 剪贴板用假来源（不碰系统剪贴板），条目的敏感识别走真实的 SensitiveDetector；值全是按任务 200 6.2 格式随机生成的假 key。
internal static class SecretTests
{
    /// <summary>假剪贴板来源：条目存在字典里，取条目时按真实规则当场识别。</summary>
    internal sealed class FakeClips : ISecretClipSource
    {
        readonly Dictionary<string, ClipEntry> entries = new(StringComparer.Ordinal);
        public bool Enabled { get; set; } = true;
        public bool Ready { get; set; } = true;
        public int Removed { get; private set; }
        public Task<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken token) => Task.FromResult(Enabled && Ready);
        public ClipEntry? Evaluate(string id) => Ready && entries.TryGetValue(id, out var entry)
            ? entry with { Sensitivity = SensitiveDetector.Evaluate(entry.Kind, entry.Text, ClipSourceMarkers.None, null, true) } : null;
        public void Remove(string id) { if (entries.Remove(id)) Removed++; }
        public bool Has(string id) => entries.ContainsKey(id);
        public void Add(string id, string text, ClipKind kind = ClipKind.Text, string source = "Microsoft Edge") =>
            entries[id] = new ClipEntry(id, kind, text, null, null, null, null, source, null, new DateTimeOffset(2026, 12, 17, 10, 30, 41, TimeSpan.FromHours(8)), false);
    }

    /// <summary>按任务 200 6.2 的格式生成假 key。seed 固定时结果固定（契约快照要稳定），否则每次不同。</summary>
    internal sealed class FakeKeys(int? seed = null)
    {
        readonly Random random = seed is { } s ? new Random(s) : new Random();
        const string Alnum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        public string Token(int length) { var b = new StringBuilder(length); for (int i = 0; i < length; i++) b.Append(Alnum[random.Next(Alnum.Length)]); return b.ToString(); }
        public string OpenAi() => "sk-proj-" + Token(48);
        public string GitHub() => "ghp_" + Token(36);
        public string Anthropic() => "sk-ant-api03-" + Token(40);
        public string Env(out string[] values)
        {
            values = [OpenAi(), GitHub(), Anthropic()];
            return $"OPENAI_API_KEY={values[0]}\nGITHUB_TOKEN={values[1]}\nANTHROPIC_API_KEY={values[2]}\n";
        }
    }

    static readonly DateTimeOffset fixedTime = new(2026, 12, 17, 10, 32, 5, TimeSpan.FromHours(8));

    internal static (AgentService Service, SecretVault Vault, FakeClips Clips) Wired(string directory, bool clipboard = true, int? seed = null)
    {
        int counter = 0;
        var clips = new FakeClips { Enabled = clipboard };
        var vault = new SecretVault(directory, clips, () => fixedTime, seed == null ? null : () => "sec_fixture" + (++counter).ToString("D4"));
        vault.Load();
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(service, vault, clips, TimeSpan.Zero);
        return (service, vault, clips);
    }

    /// <summary>契约快照的「密钥库」一节：每条命令的成功输出和各错误码。</summary>
    internal static void Snapshot(StringBuilder text, Action<StringBuilder, AgentService, string[]> add)
    {
        string root = Directory.CreateTempSubdirectory("pane106-contract-").FullName;
        try
        {
            var keys = new FakeKeys(106);
            var (service, _, clips) = Wired(Path.Combine(root, "agent"), seed: 1);
            clips.Add("c1", keys.OpenAi());
            clips.Add("c2", keys.Env(out _));
            clips.Add("c3", "截图", ClipKind.Image);
            clips.Add("c4", "  short  ");
            clips.Add("c5", "postgres://app:" + keys.Token(20) + "@db.example.com:5432/main", ClipKind.Link);
            text.Append("## 密钥库（PANE-106：secret add / list / remove）\n\n");
            foreach (var argv in new string[][]
            {
                ["capabilities"],
                ["secret", "list"],
                ["secret", "add", "OPENAI_API_KEY", "--from-clip", "c1", "--service", "OpenAI", "--endpoint", "https://api.openai.com/v1", "--tag", "ai"],
                ["secret", "add", "openai_api_key", "--from-clip", "c2", "--part", "1"],
                ["secret", "add", "ENV_KEY", "--from-clip", "c2"],
                ["secret", "add", "ENV_KEY", "--from-clip", "c2", "--part", "9"],
                ["secret", "add", "ENV_KEY", "--from-clip", "c2", "--part", "2"],
                ["secret", "add", "OPENAI_API_KEY", "--from-clip", "c2", "--part", "3", "--replace", "--description", "个人账号", "--pretty"],
                ["secret", "add", "DB_URL", "--from-clip", "c5", "--keep-clip"],
                ["secret", "add", "BAD-NAME", "--from-clip", "c2"],
                ["secret", "add", "X", "--from-clip", "c3"],
                ["secret", "add", "X", "--from-clip", "c4"],
                ["secret", "add", "X", "--from-clip", "c1"],
                ["secret", "add", "X", "--from-memo", "mE3kQ9x2"],
                ["secret", "add", "X"],
                ["secret", "add"],
                ["secret", "add", "X", "--from-clip", "c2", "--from-memo", "m"],
                ["secret", "add", "X", "--from-clip", "c2", "--keep-clip", "--remove-clip"],
                ["secret", "add", "X", "--from-clip", "c2", "--type", "password"],
                ["secret", "add", "X", "--from-clip", "c2", "--endpoint", "ftp://example.com"],
                ["secret", "add", "X", "--from-clip", "c2", "--part", "0"],
                ["secret", "add", "X", "--from-clip", "c2", "--timeout", "3"],
                ["secret", "add", "X", "--from-clip", "c2", "--description", new string('长', 201)],
                ["secret", "add", "X", "--from-clip", "c2", "--foo"],
                ["secret", "list"],
                ["secret", "list", "--pretty"],
                ["secret", "list", "--query", "OPENAI"],
                ["secret", "list", "--tag", "AI"],
                ["secret", "list", "--type", "connection_string"],
                ["secret", "list", "--type", "password"],
                ["secret", "remove", "env_key"],
                ["secret", "remove", "ENV_KEY"],
                ["secret", "remove"],
                ["secret", "remove", "OPENAI_API_KEY", "--timeout", "601"],
                ["secret", "list"],
            }) add(text, service, argv);
            text.Append("## 密钥库：剪贴板能力停用 / 历史未就绪\n\n");
            clips.Enabled = false;
            add(text, service, ["secret", "add", "Y", "--from-clip", "c2", "--part", "1"]);
            clips.Enabled = true; clips.Ready = false;
            add(text, service, ["secret", "add", "Y", "--from-clip", "c2", "--part", "1"]);
        }
        finally { Directory.Delete(root, true); }
    }

    static AgentOutcome CallAs(AgentService service, AgentCaller caller, out AgentConnection connection, params string[] argv)
    {
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, @"C:\Users\你\project", "2.1.0", 4120, null, null);
        connection = new AgentConnection(request, caller, (_, _) => Task.CompletedTask);
        return service.HandleAsync(connection, default).GetAwaiter().GetResult();
    }

    static JsonNode Result(AgentOutcome outcome) => JsonNode.Parse(outcome.Response.Stdout!)!["result"]!;

    /// <summary>行为测试：调用方、Targets、来源、停用卸下、阶段二档位、不认识的值原样保留。</summary>
    internal static void Run()
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane106-agent-").FullName;
        try
        {
            var keys = new FakeKeys();
            string agentDir = Path.Combine(root, "agent");
            var (service, vault, clips) = Wired(agentDir);
            string key = keys.OpenAi();
            clips.Add("k1", key);
            var caller = new AgentCaller(["bash.exe", "node.exe", "claude.exe"], "claude.exe");
            var added = CallAs(service, caller, out var connection, "secret", "add", "OPENAI_API_KEY", "--from-clip", "k1", "--service", "OpenAI", "--tag", "ai", "--tag", "AI", "--tag", " ");
            Program.Check(added.Result == "ok" && added.Response.Exit == 0, "secret add 成功");
            var result = Result(added);
            Program.Check(result["clip_removed"]!.GetValue<bool>() && !clips.Has("k1"), "单片段条目默认从历史删除");
            Program.Check(result["hint"]!.GetValue<string>() == key[..4] + "…" + key[^4..], "hint 为前 4 + … + 后 4");
            Program.Check(!added.Response.Stdout!.Contains(key[8..]), "输出不含明文");
            string id = result["id"]!.GetValue<string>();
            Program.Check(id.StartsWith("sec_", StringComparison.Ordinal) && id.Length == 26, "id 为 sec_ + 16 字节 base64url");
            var info = vault.All.Single();
            Program.Check(info.Origin == SecretOrigin.AgentClipboard && info.CreatedBy == "claude.exe" && info.SourceRef == "k1" && info.Type == SecretType.ApiKey
                && info.Permission == SecretPermission.Direct && !info.AllowSync && info.Tags.SequenceEqual(["ai"]), "来源、调用方、来源条目、默认类型档位、标签去重");
            Program.Check(connection.Targets.Count == 2 && connection.Targets[0] is { Kind: AgentTargetKind.Clip, Id: "k1" } clipTarget
                && clipTarget.Label.StartsWith("文本 · Microsoft Edge (openai ", StringComparison.Ordinal) && !clipTarget.Label.Contains(key[8..])
                && connection.Targets[1] == new AgentCallTarget(AgentTargetKind.Secret, id, "OPENAI_API_KEY"), "Targets 记剪贴板条目和密钥，不含明文");
            Program.Check(vault.Reveal(id) == key, "存入的值就是条目的值");
            CallAs(service, caller, out var listing, "secret", "list", "--tag", "ai");
            Program.Check(listing.Count == 1 && listing.Targets.Count == 0, "secret list 只记返回条数，不逐条记");
            string metadata = File.ReadAllText(Path.Combine(agentDir, "vault.json"));
            Program.Check(!metadata.Contains(key[8..]) && !File.ReadAllText(Path.Combine(agentDir, "secrets", id), Encoding.Latin1).Contains(key[8..]), "vault.json 和加密文件里都没有明文");

            // 类型推断（5.4）：github → token，私钥 → other，连接串 → connection_string，没片段 → api_key。
            clips.Add("t1", keys.GitHub());
            clips.Add("t2", "-----BEGIN OPENSSH PRIVATE KEY-----\n" + keys.Token(64) + "\n" + keys.Token(64) + "\n-----END OPENSSH PRIVATE KEY-----");
            clips.Add("t3", "mongodb+srv://u:" + keys.Token(16) + "@cluster0.example.net/app", ClipKind.Link);
            clips.Add("t4", "  plain-value-" + keys.Token(12) + "  ");
            string Type(string clip, string name) => Result(Program.Call(service, "secret", "add", name, "--from-clip", clip))["type"]!.GetValue<string>();
            Program.Check(Type("t1", "GH") == "token" && Type("t2", "SSH_KEY") == "other" && Type("t3", "MONGO") == "connection_string" && Type("t4", "PLAIN") == "api_key", "按片段 kind 推断类型");
            Program.Check(vault.Find("plain")!.Hint == SensitiveHint.ForWholeText(vault.Reveal(vault.Find("PLAIN")!.Id)) && vault.Reveal(vault.Find("PLAIN")!.Id).StartsWith("plain-value-", StringComparison.Ordinal), "无片段取去掉首尾空白的整段");
            Program.Check(vault.Find("MONGO")!.Hint.StartsWith("mongodb+srv://cluster0.example.net/…", StringComparison.Ordinal) && vault.Find("SSH_KEY")!.Hint.StartsWith("BEGIN OPENSSH PRIVATE KEY…", StringComparison.Ordinal), "连接串、私钥按 6.5 掩码");

            // --replace：只更新给了的元数据，origin、CreatedBy 不变；--type 显式给出时覆盖。
            clips.Add("r1", keys.OpenAi());
            var replaced = CallAs(service, new AgentCaller(["codex.exe"], "codex.exe"), out _, "secret", "add", "openai_api_key", "--from-clip", "r1", "--replace", "--type", "token");
            var after = vault.Find("OPENAI_API_KEY")!;
            Program.Check(replaced.Result == "ok" && after.Id == id && after.Name == "OPENAI_API_KEY" && after.Service == "OpenAI" && after.Tags.SequenceEqual(["ai"])
                && after.Type == SecretType.Token && after.CreatedBy == "claude.exe" && after.Origin == SecretOrigin.AgentClipboard && after.SourceRef == "r1", "--replace 只更新给了的字段");

            // 能力停用：卸下内存；能力在处理途中被停用回 capability_disabled。
            vault.Unload();
            Program.Check(vault.All.Count == 0 && !vault.Active, "停用后卸下内存");
            bool threw = false;
            try { vault.Add(new SecretDraft("LATE"), keys.OpenAi()); } catch (InvalidOperationException) { threw = true; }
            Program.Check(threw, "停用时写操作抛 InvalidOperationException");
            Program.Check(Program.Call(service, "secret", "list").Result == "capability_disabled", "密钥库已卸下时命令回 capability_disabled");
            vault.Load();
            Program.Check(vault.All.Count == 5, "再启用读回全部");

            // 阶段二档位与扩展：vault.json 里不认识的类型、档位、字段原样保留；非 direct 的密钥删除、覆盖报 permission_unsupported。
            vault.Unload();
            var document = JsonNode.Parse(File.ReadAllText(Path.Combine(agentDir, "vault.json")))!;
            var gh = document["secrets"]!.AsArray().First(n => n!["name"]!.GetValue<string>() == "GH")!;
            gh["type"] = "oauth_client"; gh["permission"] = "ask_twice"; gh["future_field"] = new JsonObject { ["x"] = 1 };
            document["future_root"] = "kept";
            File.WriteAllText(Path.Combine(agentDir, "vault.json"), document.ToJsonString());
            vault.Load();
            var ghInfo = vault.Find("GH")!;
            Program.Check(ghInfo.Type == SecretType.Other && ghInfo.Permission == SecretPermission.Confirm, "不认识的类型按 Other、档位按 Confirm");
            Program.Check(Program.Call(service, "secret", "remove", "GH").Result == "permission_unsupported", "用前确认的密钥删除报 permission_unsupported");
            clips.Add("g2", keys.GitHub());
            Program.Check(Program.Call(service, "secret", "add", "GH", "--from-clip", "g2", "--replace").Result == "permission_unsupported" && clips.Has("g2"), "用前确认的密钥覆盖报 permission_unsupported，条目不动");
            Program.Check(Program.Call(service, "secret", "list", "--type", "oauth_client").Result == "invalid_argument", "--type 只认五种取值");
            var listed = JsonNode.Parse(Program.Call(service, "secret", "list", "--query", "gh").Response.Stdout!)!["result"]!["secrets"]!.AsArray();
            Program.Check(listed.Count == 1 && listed[0]!["type"]!.GetValue<string>() == "oauth_client" && listed[0]!["permission"]!.GetValue<string>() == "confirm" && listed[0]!["allow_sync"] == null, "列表给原始类型、不给值和 allow_sync");
            vault.Update(ghInfo.Id, new SecretDraft("GH", SecretType.Other, "GitHub", Permission: SecretPermission.Confirm));
            var rewritten = File.ReadAllText(Path.Combine(agentDir, "vault.json"));
            Program.Check(rewritten.Contains("\"oauth_client\"") && rewritten.Contains("\"ask_twice\"") && rewritten.Contains("future_field") && rewritten.Contains("\"future_root\": \"kept\""), "没改的原值和不认识的字段写回时保留");

            // 界面接口：手动添加、改名冲突、换值、删除、Changed。
            int changes = 0; vault.Changed += (_, _) => changes++;
            var manual = vault.Add(new SecretDraft("MANUAL_KEY", Service: " DeepSeek ", Endpoint: "https://api.deepseek.com"), "  " + key + "  ");
            Program.Check(manual.Origin == SecretOrigin.Manual && manual.Service == "DeepSeek" && vault.Reveal(manual.Id) == key && changes == 1, "界面手动添加");
            SecretProblem? problem = null;
            try { vault.Update(manual.Id, new SecretDraft("gh")); } catch (SecretVaultException e) { problem = e.Problem; }
            Program.Check(problem == SecretProblem.NameTaken, "改名撞名报 NameTaken");
            problem = null;
            try { vault.Add(new SecretDraft("SHORT"), "1234567"); } catch (SecretVaultException e) { problem = e.Problem; }
            Program.Check(problem == SecretProblem.ValueTooShort, "值少于 8 个字符");
            problem = null;
            try { vault.Add(new SecretDraft("ENDPOINT", Endpoint: "ftp://example.com"), key); } catch (SecretVaultException e) { problem = e.Problem; }
            Program.Check(problem == SecretProblem.InvalidEndpoint, "服务地址不是 http(s) 报 InvalidEndpoint");
            string other = keys.Anthropic();
            vault.ReplaceValue(manual.Id, other);
            Program.Check(vault.Reveal(manual.Id) == other && vault.Find("MANUAL_KEY")!.Hint == other[..4] + "…" + other[^4..], "换值后 hint 重新计算");
            vault.Delete(manual.Id);
            Program.Check(vault.Find("MANUAL_KEY") == null && !File.Exists(Path.Combine(agentDir, "secrets", manual.Id)), "删除元数据和加密文件");
            problem = null;
            try { vault.Reveal(manual.Id); } catch (SecretVaultException e) { problem = e.Problem; }
            Program.Check(problem == SecretProblem.NotFound, "删除后取值报 NotFound");
            Console.WriteLine($"PASS secret commands");
        }
        finally { Directory.Delete(root, true); }
    }
}
