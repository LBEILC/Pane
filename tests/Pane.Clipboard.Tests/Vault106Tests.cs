using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Agent;
using Pane.Services.Ai;
using Pane.Services.Clipboard;
using Pane.Settings;

// PANE-106：密钥库存储与 secret add --from-clip / list / remove（任务 200 第七节、5.4、12.2 第 5、6 项、12.4「存储」「导出」）。
// 真实的 ClipboardHistory + 假剪贴板平台（不读写系统剪贴板），临时数据目录，值全是随机生成的假 key。
static partial class Program
{
    static readonly Random vaultRandom = new();
    static string FakeToken(int length)
    {
        const string alnum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var b = new StringBuilder(length);
        for (int i = 0; i < length; i++) b.Append(alnum[vaultRandom.Next(alnum.Length)]);
        return b.ToString();
    }

    static AgentOutcome VaultCall(AgentService service, params string[] argv)
    {
        var request = new AgentRequest(Guid.NewGuid().ToString("N"), argv, @"C:\Users\你\project", "2.1.0", 4120, null, null);
        var connection = new AgentConnection(request, new AgentCaller(["node.exe", "claude.exe"], "claude.exe"), (_, _) => Task.CompletedTask);
        return service.HandleAsync(connection, default).GetAwaiter().GetResult();
    }

    static JsonNode VaultResult(AgentOutcome outcome) => JsonNode.Parse(outcome.Response.Stdout!)!;

    static async Task<string> CopyFake(ClipboardHistory history, FakeSource source, string text)
    {
        var before = history.Snapshot().Select(e => e.Id).ToHashSet();
        source.Emit(new ClipboardContent(Text: text, Program: "msedge.exe", Source: "Microsoft Edge", WindowTitle: "API keys - Fixture"));
        for (int i = 0; i < 200; i++)
        {
            var added = history.Snapshot().FirstOrDefault(e => !before.Contains(e.Id) && e.Text == text);
            if (added != null) return added.Id;
            await Task.Delay(10);
        }
        throw new Exception("106 假条目没有进历史");
    }

    static async Task Vault106Tests()
    {
        int before = checks;
        string root = TestResults.NewDirectory("106-vault-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults());
        var source = new FakeSource();
        using var history = new ClipboardHistory(settings, source, new FakeWriter(), new FakeImages());
        await history.Ready;
        history.SetSensitiveEnabled(true);   // Agent 能力启用时复制即识别（6.6）
        string agentDir = Path.Combine(root, "agent");
        var clips = new ClipboardSecretSource(() => history, () => true);
        var vault = new SecretVault(agentDir, clips);
        vault.Load();
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(service, vault, clips, TimeSpan.FromSeconds(2));

        // ---------- 12.2 #6：存入、条目从历史消失、列表有 hint、重名、--replace ----------
        string key = "sk-proj-" + FakeToken(48);
        string clip = await CopyFake(history, source, key);
        var added = VaultCall(service, "secret", "add", "OPENAI_API_KEY", "--from-clip", clip, "--service", "OpenAI", "--endpoint", "https://api.openai.com/v1");
        Check(added.Result == "ok" && VaultResult(added)["result"]!["clip_removed"]!.GetValue<bool>(), "106#6 存入成功，clip_removed:true");
        Check(history.Snapshot().All(e => e.Id != clip) && history.EnsureSensitivity(clip) == null, "106#6 剪贴板历史里这条消失");
        string id = VaultResult(added)["result"]!["id"]!.GetValue<string>();
        string hint = key[..4] + "…" + key[^4..];
        var listed = VaultResult(VaultCall(service, "secret", "list"))["result"]!["secrets"]!.AsArray();
        Check(listed.Count == 1 && listed[0]!["name"]!.GetValue<string>() == "OPENAI_API_KEY" && listed[0]!["hint"]!.GetValue<string>() == hint
            && listed[0]!["endpoint"]!.GetValue<string>() == "https://api.openai.com/v1" && !listed.ToJsonString().Contains(key[8..]), "106#6 secret list 有它和 hint，不含值");
        string again = await CopyFake(history, source, key);
        Check(VaultCall(service, "secret", "add", "OPENAI_API_KEY", "--from-clip", again).Result == "secret_exists", "106#6 再加一次报 secret_exists");
        Check(history.EnsureSensitivity(again) != null, "106#6 secret_exists 时条目不动");
        string rotated = "sk-proj-" + FakeToken(48);
        string third = await CopyFake(history, source, rotated);
        var replaced = VaultCall(service, "secret", "add", "OPENAI_API_KEY", "--from-clip", third, "--replace");
        Check(replaced.Result == "ok" && VaultResult(replaced)["result"]!["id"]!.GetValue<string>() == id && vault.Reveal(id) == rotated
            && vault.Find("OPENAI_API_KEY")!.Service == "OpenAI", "106#6 加 --replace 成功，覆盖值、保留元数据");

        // ---------- 12.2 #5：.env 里 3 个假 key ----------
        string[] envKeys = ["sk-proj-" + FakeToken(48), "ghp_" + FakeToken(36), "sk-ant-api03-" + FakeToken(40)];
        string env = $"OPENAI_API_KEY={envKeys[0]}\nGITHUB_TOKEN={envKeys[1]}\nANTHROPIC_API_KEY={envKeys[2]}\n";
        string envClip = await CopyFake(history, source, env);
        var entry = history.EnsureSensitivity(envClip)!;
        Check(entry.Sensitivity is { Sensitive: true, Parts.Count: 3 } s && s.Parts.Select(p => p.Label).SequenceEqual(["OPENAI_API_KEY", "GITHUB_TOKEN", "ANTHROPIC_API_KEY"]),
            "106#5 parts 3 项，label 为各变量名");
        var required = VaultCall(service, "secret", "add", "X", "--from-clip", envClip);
        var parts = VaultResult(required)["error"]!["details"]!["parts"]!.AsArray();
        Check(required.Result == "part_required" && required.Response.Exit == 2 && parts.Count == 3
            && parts.Select(p => p!["label"]!.GetValue<string>()).SequenceEqual(["OPENAI_API_KEY", "GITHUB_TOKEN", "ANTHROPIC_API_KEY"])
            && !required.Response.Stdout!.Contains(envKeys[1][8..]), "106#5 不给 --part 报 part_required，details.parts 只有元数据");
        var second = VaultCall(service, "secret", "add", "X", "--from-clip", envClip, "--part", "2");
        Check(second.Result == "ok" && !VaultResult(second)["result"]!["clip_removed"]!.GetValue<bool>() && history.EnsureSensitivity(envClip) != null
            && VaultResult(second)["result"]!["type"]!.GetValue<string>() == "token", "106#5 加 --part 2 成功，条目保留");
        Check(vault.Reveal(vault.Find("X")!.Id) == envKeys[1], "106#5 取的是第 2 个片段");
        var forced = VaultCall(service, "secret", "add", "Y", "--from-clip", envClip, "--part", "3", "--remove-clip");
        Check(forced.Result == "ok" && VaultResult(forced)["result"]!["clip_removed"]!.GetValue<bool>() && history.EnsureSensitivity(envClip) == null, "106#5 --remove-clip 强制删除");

        // 普通条目（不敏感）也能存：取去掉首尾空白的整段；--keep-clip 保留。
        string plain = await CopyFake(history, source, "  token-for-fixture-" + FakeToken(10) + "  ");
        var kept = VaultCall(service, "secret", "add", "PLAIN", "--from-clip", plain, "--keep-clip");
        Check(kept.Result == "ok" && !VaultResult(kept)["result"]!["clip_removed"]!.GetValue<bool>() && history.EnsureSensitivity(plain) != null
            && vault.Reveal(vault.Find("PLAIN")!.Id).StartsWith("token-for-fixture-", StringComparison.Ordinal), "106 普通条目取整段，--keep-clip 保留");
        Check(VaultCall(service, "secret", "remove", "plain").Result == "ok" && vault.Find("PLAIN") == null, "106 secret remove");

        // 剪贴板能力停用：module_disabled；历史还没就绪：history_unavailable。
        var off = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(off, vault, new ClipboardSecretSource(() => history, () => false), TimeSpan.FromMilliseconds(50));
        Check(VaultCall(off, "secret", "add", "Z", "--from-clip", plain).Result == "module_disabled", "106 剪贴板停用报 module_disabled");
        var starting = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(starting, vault, new ClipboardSecretSource(() => null, () => true), TimeSpan.FromMilliseconds(150));
        Check(VaultCall(starting, "secret", "add", "Z", "--from-clip", plain).Result == "history_unavailable", "106 历史没就绪报 history_unavailable");

        // ---------- 存储：值只在 DPAPI 加密文件里 ----------
        string vaultJson = File.ReadAllText(Path.Combine(agentDir, "vault.json"));
        foreach (string value in new[] { rotated, envKeys[1], envKeys[2] })
        {
            Check(!vaultJson.Contains(value[8..]), "106 vault.json 不含值");
            foreach (var file in Directory.EnumerateFiles(Path.Combine(agentDir, "secrets")))
                Check(!File.ReadAllText(file, Encoding.Latin1).Contains(value[8..]) && !Encoding.Unicode.GetString(File.ReadAllBytes(file)).Contains(value[8..]), "106 加密文件里没有明文");
        }

        VaultStorageTests(root);
        await VaultExportTests(root, settings, vault);
        SecretStoreCompatibility(root);
        Console.WriteLine($"PASS vault 106 assertions={checks - before}; systemClipboard=0; realKeys=0");
    }

    static SecretProblem? VaultProblem(Action action)
    {
        try { action(); return null; }
        catch (SecretVaultException error) { return error.Problem; }
    }

    // 12.4「存储」：别的用户的加密文件 / 损坏文件 → secret_unreadable；vault.json 写到一半中断能读回旧版本。
    static void VaultStorageTests(string root)
    {
        string dir = Path.Combine(root, "storage", "agent");
        var vault = new SecretVault(dir, null);
        vault.Load();
        string a = "sk-proj-" + FakeToken(48), b = "ghp_" + FakeToken(36);
        var first = vault.Add(new SecretDraft("FIRST"), a);
        var second = vault.Add(new SecretDraft("SECOND", SecretType.Token), b);
        string secrets = Path.Combine(dir, "secrets");
        Check(vault.Reveal(first.Id) == a && new SecretStore(secrets).TryRead("absent", out var none) == SecretReadStatus.Missing && none == null, "106 DPAPI 读写；没有文件为 Missing");

        // 别的用户的加密文件：DPAPI 数据块里的主密钥 GUID（第 24～39 字节）指向本用户没有的主密钥，CryptUnprotectData 解不开。
        string secondPath = Path.Combine(secrets, second.Id);
        byte[] original = File.ReadAllBytes(secondPath);
        byte[] foreign = (byte[])original.Clone();
        Guid.NewGuid().TryWriteBytes(foreign.AsSpan(24, 16));
        File.WriteAllBytes(secondPath, foreign);
        Check(VaultProblem(() => vault.Reveal(second.Id)) == SecretProblem.Unreadable, "106 别的用户的加密文件 → Unreadable");
        Check(new SecretStore(secrets).TryRead(second.Id, out _) == SecretReadStatus.Unreadable, "106 TryRead 区分解不开");
        // 损坏：截断、随机字节、空文件。
        foreach (var broken in new[] { original[..(original.Length / 2)], Encoding.ASCII.GetBytes("not a dpapi blob " + FakeToken(16)), Array.Empty<byte>() })
        {
            File.WriteAllBytes(secondPath, broken);
            Check(VaultProblem(() => vault.Reveal(second.Id)) == SecretProblem.Unreadable, "106 损坏的加密文件 → Unreadable");
        }
        File.Delete(secondPath);
        Check(VaultProblem(() => vault.Reveal(second.Id)) == SecretProblem.Unreadable, "106 值文件不见了 → Unreadable");
        // 命令行映射成 secret_unreadable 由 PANE-107 的 get / run 输出；这里核对错误码表。
        Check(Pane.Services.Agent.AgentErrors.ExitCode("secret_unreadable") == 7, "106 secret_unreadable 退出码 7");
        File.WriteAllBytes(secondPath, original);
        Check(vault.Reveal(second.Id) == b, "106 还原后能读");

        // vault.json 写到一半中断：临时文件写完、替换前抛异常 → 库保持原样，新实例读回旧版本，刚写的值文件被删掉。
        string vaultPath = Path.Combine(dir, "vault.json");
        string before = File.ReadAllText(vaultPath);
        vault.BeforeCommit = path => { File.WriteAllText(path, "{\"version\":1,\"secrets\":[{\"id\":"); throw new IOException("模拟中断"); };
        Check(VaultProblem(() => vault.Add(new SecretDraft("THIRD"), "sk-proj-" + FakeToken(48))) == SecretProblem.Storage, "106 写元数据失败报 Storage");
        Check(vault.All.Count == 2 && vault.Find("THIRD") == null && Directory.GetFiles(secrets).Length == 2, "106 失败后内存和值文件回滚");
        string rotated = "sk-proj-" + FakeToken(48);
        Check(VaultProblem(() => vault.ReplaceValue(first.Id, rotated)) == SecretProblem.Storage && vault.Reveal(first.Id) == a, "106 换值写元数据失败时值文件还原");
        Check(VaultProblem(() => vault.Delete(first.Id)) == SecretProblem.Storage && vault.Find("FIRST") != null && vault.Reveal(first.Id) == a, "106 删除写元数据失败时不删值");
        vault.BeforeCommit = null;
        Check(File.ReadAllText(vaultPath) == before && File.Exists(vaultPath + ".tmp"), "106 中断后 vault.json 仍是上一版，半截临时文件留在旁边");
        var reopened = new SecretVault(dir, null);
        reopened.Load();
        Check(reopened.All.Select(s => s.Name).SequenceEqual(["FIRST", "SECOND"]) && reopened.Reveal(first.Id) == a && reopened.LoadProblem == null, "106 中断后读回旧版本");
        var third = reopened.Add(new SecretDraft("THIRD"), "sk-proj-" + FakeToken(48));
        Check(!File.Exists(vaultPath + ".tmp") && new SecretVault(dir, null) is var check && Loaded(check).All.Count == 3, "106 下一次正常写入覆盖临时文件");

        // vault.json 读不了（被别的程序独占）：列表为空、写报 Storage，不覆盖文件；释放后重试成功。
        var locked = new SecretVault(dir, null);
        using (new FileStream(vaultPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            locked.Load();
            Check(locked.All.Count == 0 && locked.LoadProblem != null, "106 读不了 vault.json 时列表为空、记下原因");
            Check(VaultProblem(() => locked.Add(new SecretDraft("FOURTH"), "sk-proj-" + FakeToken(48))) == SecretProblem.Storage, "106 读不了时写报 Storage");
        }
        Check(locked.Find("THIRD")?.Id == third.Id && locked.All.Count == 3 && locked.LoadProblem == null, "106 释放后重试读回");

        // 损坏的 vault.json：挪到 vault.json.broken 留底，从空库开始，不丢原文件。
        File.WriteAllText(vaultPath, "{\"version\":1,\"secrets\":[ 坏");
        var corrupt = Loaded(new SecretVault(dir, null));
        Check(corrupt.All.Count == 0 && File.ReadAllText(vaultPath + ".broken").Contains("坏") && !File.Exists(vaultPath), "106 损坏的 vault.json 挪到 .broken");
        Check(corrupt.Add(new SecretDraft("FRESH"), "sk-proj-" + FakeToken(48)).Name == "FRESH" && File.Exists(vaultPath), "106 损坏后照常可用");
    }

    static SecretVault Loaded(SecretVault vault) { vault.Load(); return vault; }

    // 7.3：agent\ 不进导出。用真实密钥库写出的文件，导出包里既没有 agent/ 下的条目，也没有值、id、hint。
    static async Task VaultExportTests(string root, SettingsStore settings, SecretVault vault)
    {
        var info = vault.All.First();
        string value = vault.Reveal(info.Id);
        Check(Directory.Exists(Path.Combine(root, "agent", "secrets")) && File.Exists(Path.Combine(root, "agent", "vault.json")), "106 密钥库在 <数据目录>\\agent\\");
        string zip = Path.Combine(root, "export-106.zip");
        IDataTransfer transfer = new DataStorage(settings, () => null, () => { });
        await transfer.ExportAsync(zip, new(true, true, ClipboardExport.WithImages), null, default);
        using var archive = ZipFile.OpenRead(zip);
        Check(!archive.Entries.Any(e => e.FullName.StartsWith("agent/", StringComparison.OrdinalIgnoreCase) || e.FullName.Contains("vault", StringComparison.OrdinalIgnoreCase)
            || e.FullName.Contains("sec_", StringComparison.Ordinal)), "106 导出包没有 agent/ 下的文件");
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            string content = await reader.ReadToEndAsync();
            Check(!content.Contains(value[8..]) && !content.Contains(info.Id) && !content.Contains(info.Hint), "106 导出内容没有密钥的值、id、hint：" + entry.FullName);
        }
    }

    // AI、翻译、云用的 Read / Write 行为不变：没有 → null，解不开 → 写日志并返回 null，写失败 → AiCredentialException。
    static void SecretStoreCompatibility(string root)
    {
        string dir = Path.Combine(root, "legacy-secrets");
        var store = new SecretStore(dir);
        Check(store.Read("ai-key.bin") == null, "106 兼容：没有文件返回 null");
        string fixture = "legacy-fixture-" + FakeToken(20);
        store.Write("ai-key.bin", fixture);
        Check(store.Read("ai-key.bin") == fixture, "106 兼容：读写往返");
        File.WriteAllBytes(Path.Combine(dir, "ai-key.bin"), Encoding.ASCII.GetBytes("broken"));
        Check(store.Read("ai-key.bin") == null && File.Exists(Path.Combine(dir, "logs", "credentials.log")), "106 兼容：解不开写日志、返回 null");
        store.Write("ai-key.bin", null);
        Check(!File.Exists(Path.Combine(dir, "ai-key.bin")), "106 兼容：写 null 删除");
        string blocked = Path.Combine(root, "blocked-file");
        File.WriteAllText(blocked, "");
        bool credential = false;
        try { new SecretStore(blocked).Write("x.bin", fixture); } catch (AiCredentialException) { credential = true; }
        Check(credential, "106 兼容：写失败抛 AiCredentialException");
    }
}
