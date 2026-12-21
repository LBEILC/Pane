using System.Text;
using Pane.Contracts;
using Pane.Services.Agent;
using Pane.Services.Clipboard;
using Pane.Settings;

// PANE-98：密钥库契约补的几项（任务 200 11.4）——LoadProblem、CanReveal 预检、SecretTypes.FromKind、
// AddFromClip 返回 ClipRemoved、说明超长与值含 NUL 的 SecretProblem。真实的 ClipboardHistory + 假剪贴板平台，临时数据目录，值全是随机生成的假 key。
static partial class Program
{
    static async Task Vault98Tests()
    {
        int before = checks;
        string root = TestResults.NewDirectory("98-vault-");
        var settings = new SettingsStore(root, Defaults());
        settings.Save(Defaults());
        var source = new FakeSource();
        using var history = new ClipboardHistory(settings, source, new FakeWriter(), new FakeImages());
        await history.Ready;
        history.SetSensitiveEnabled(true);
        string dir = Path.Combine(root, "agent");
        ISecretVault vault = Loaded(new SecretVault(dir, new ClipboardSecretSource(() => history, () => true)));

        // ---------- 类型推断在契约层，服务与界面同一条规则 ----------
        Check(SecretTypes.FromKind("webhook") == SecretType.Webhook && SecretTypes.FromKind("connection_string") == SecretType.ConnectionString
            && SecretTypes.FromKind("github") == SecretType.Token && SecretTypes.FromKind("jwt") == SecretType.Token
            && SecretTypes.FromKind("private_key") == SecretType.Other && SecretTypes.FromKind("openai") == SecretType.ApiKey
            && SecretTypes.FromKind(null) == SecretType.ApiKey && SecretTypes.FromKind("future_kind") == SecretType.ApiKey, "98 SecretTypes.FromKind 按 5.4 推类型");
        Check(SecretVault.InferType("slack") == SecretTypes.FromKind("slack"), "98 服务的 InferType 走契约规则");

        // ---------- AddFromClip 返回是否已从剪贴板历史删掉 ----------
        string key = "sk-proj-" + FakeToken(48);
        string single = await CopyFake(history, source, key);
        var stored = vault.AddFromClip(new SecretDraft("OPENAI_API_KEY"), single, null, null);
        Check(stored.ClipRemoved && stored.Secret.Name == "OPENAI_API_KEY" && history.EnsureSensitivity(single) == null, "98 单个 key 存入后 ClipRemoved=true，条目确实删了");
        string[] envKeys = ["sk-proj-" + FakeToken(48), "ghp_" + FakeToken(36)];
        string envClip = await CopyFake(history, source, $"OPENAI_API_KEY={envKeys[0]}\nGITHUB_TOKEN={envKeys[1]}\n");
        var kept = vault.AddFromClip(new SecretDraft("GITHUB_TOKEN", SecretTypes.FromKind("github")), envClip, 2, null);
        Check(!kept.ClipRemoved && history.EnsureSensitivity(envClip) != null && kept.Secret.Type == SecretType.Token, "98 多片段默认保留，ClipRemoved=false");
        var forced = vault.AddFromClip(new SecretDraft("OPENAI_2"), envClip, 1, true);
        Check(forced.ClipRemoved && history.EnsureSensitivity(envClip) == null, "98 强制删除时 ClipRemoved=true");

        // ---------- 说明超长、值含 NUL：SecretProblem，命令行仍是 invalid_argument ----------
        Check(VaultProblem(() => vault.Add(new SecretDraft("LONG_NOTE", Description: new string('说', 201)), "sk-proj-" + FakeToken(48))) == SecretProblem.DescriptionTooLong,
            "98 说明超过 200 字报 DescriptionTooLong");
        Check(VaultProblem(() => vault.Add(new SecretDraft("NUL_VALUE"), "sk-proj-" + FakeToken(20) + "\0" + FakeToken(20))) == SecretProblem.ValueHasNul,
            "98 值含 NUL 报 ValueHasNul");
        Check(VaultProblem(() => vault.ReplaceValue(stored.Secret.Id, "abc\0defghij")) == SecretProblem.ValueHasNul, "98 换值含 NUL 报 ValueHasNul");
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        SecretCommands.Register(service, (SecretVault)vault, new ClipboardSecretSource(() => history, () => true), TimeSpan.FromSeconds(2));
        string another = await CopyFake(history, source, "sk-proj-" + FakeToken(48));
        var tooLong = VaultCall(service, "secret", "add", "NOTE_X", "--from-clip", another, "--description", new string('说', 201));
        Check(tooLong.Result == "invalid_argument" && tooLong.Response.Stdout!.Contains("--description"), "98 命令行说明超长仍报 invalid_argument");

        // ---------- 多行值（私钥）：界面手动添加能存、能读回，hint 按私钥写 ----------
        string pem = "-----BEGIN PRIVATE KEY-----\n" + FakeToken(64) + "\n" + FakeToken(64) + "\n-----END PRIVATE KEY-----";
        var multi = vault.Add(new SecretDraft("DEPLOY_KEY", SecretType.Other), pem);
        Check(vault.Reveal(multi.Id) == pem && multi.Hint.StartsWith("BEGIN", StringComparison.Ordinal) && !multi.Hint.Contains(pem[30..60]), "98 多行私钥存入后原样读回，hint 不含正文");

        // ---------- CanReveal：能解开 true；解不开、没有这条、没加载 false；不返回明文、不改 LastUsed ----------
        Check(vault.CanReveal(stored.Secret.Id) && vault.All.First(s => s.Id == stored.Secret.Id).LastUsed == null, "98 CanReveal 能解开为 true，不更新 LastUsed");
        string valuePath = Path.Combine(dir, "secrets", kept.Secret.Id);
        byte[] original = File.ReadAllBytes(valuePath);
        File.WriteAllBytes(valuePath, Encoding.ASCII.GetBytes("not a dpapi blob " + FakeToken(16)));
        Check(!vault.CanReveal(kept.Secret.Id), "98 CanReveal 解不开为 false");
        File.Delete(valuePath);
        Check(!vault.CanReveal(kept.Secret.Id) && !vault.CanReveal("sec_absent"), "98 CanReveal 值文件不见了、没有这条为 false");
        File.WriteAllBytes(valuePath, original);
        Check(vault.CanReveal(kept.Secret.Id), "98 CanReveal 还原后为 true");
        ((SecretVault)vault).Unload();
        Check(!vault.CanReveal(stored.Secret.Id) && vault.LoadProblem == null, "98 停用后 CanReveal 为 false，LoadProblem 为 null");
        ((SecretVault)vault).Load();

        // ---------- LoadProblem 经接口可见：空库为 null，读不出 vault.json 有原因 ----------
        ISecretVault empty = Loaded(new SecretVault(Path.Combine(root, "empty-agent"), null));
        Check(empty.All.Count == 0 && empty.LoadProblem == null, "98 空库 LoadProblem 为 null");
        ISecretVault locked = new SecretVault(dir, null);
        using (new FileStream(Path.Combine(dir, "vault.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ((SecretVault)locked).Load();
            Check(locked.All.Count == 0 && !string.IsNullOrEmpty(locked.LoadProblem), "98 vault.json 读不出时 LoadProblem 给原因，和空库区分开");
        }
        Console.WriteLine($"PASS vault 98 assertions={checks - before}; systemClipboard=0; realKeys=0");
    }
}
