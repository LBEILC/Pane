using System.Globalization;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Agent;

// 使用密钥的命令（任务 200 5.4、7.4～7.6，PANE-107）：secret get、secret run（含不存直接用 --from-clip … --as）。
// 「用前确认」的密钥（PANE-109）：get 弹确认；run 一次请求里涉及的全部「用前确认」密钥合并成一个确认（SecretConfirm）。
// --from-clip … --as 维持直接用，不弹确认（第十三节第 4 条）。没有确认界面时（演示、测试没接）仍报 permission_unsupported。
// run 由 Pane 取值、校验，回 env 与 mask；拉起子进程、注入、遮罩都在 pane.exe（7.4）。
internal static class SecretUseCommands
{
    static readonly AgentArgSpec getSpec = new(["NAME"], ["--timeout"], []);

    /// <summary>
    /// 登记 secret get / secret run。和 SecretCommands.Register 一起调用（同一个密钥库、剪贴板来源和确认排队）；clipWait 只给测试缩短。
    /// confirm 为 null 时「用前确认」的密钥报 permission_unsupported。
    /// </summary>
    public static void Register(AgentService service, SecretVault vault, ISecretClipSource clips, TimeSpan? clipWait = null, AgentConfirmQueue? confirm = null)
    {
        service.Provide(AgentCommands.Secrets);
        service.Register("secret_get", (invocation, token) => GetAsync(invocation, vault, confirm, token));
        service.Register("secret_run", (invocation, token) => RunAsync(invocation, vault, clips, clipWait ?? SecretCommands.ClipWait, confirm, token));
    }

    // ---------------- secret get ----------------

    static async Task<AgentOutcome> GetAsync(AgentInvocation invocation, SecretVault vault, AgentConfirmQueue? confirm, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, getSpec, out var args) is { } parseError) return parseError;
        if (SecretCommands.CheckTimeout(invocation, args) is { } timeoutError) return timeoutError;
        string name = args.Positionals[0];
        if (!SecretNames.Valid(name)) return SecretCommands.Invalid(invocation, "NAME", Strings.Agent_Reason_Name);
        SecretInfo? secret = null;
        var missing = SecretCommands.Guarded(invocation, () =>
        {
            secret = vault.Find(name);
            if (secret == null) return invocation.Fail("secret_not_found", [new("name", name)], name);
            invocation.AddTarget(AgentCallFormat.SecretTarget(secret.Id, secret.Name));
            return null!;   // 没问题：Guarded 原样返回 null，调用方据此继续
        }, name);
        if (missing != null) return missing;
        // 用前确认（PANE-109）：等用户允许后再取值。
        if (await SecretConfirm.CheckAsync(invocation, vault, confirm, [secret!], SecretConfirm.Seconds(args.Value("--timeout")), token).ConfigureAwait(false) is { } refused)
            return refused;
        return SecretCommands.Guarded(invocation, () =>
        {
            string value = vault.ReadValue(secret!.Id);
            vault.MarkUsed(secret.Id);
            // 默认标准输出只有值本身、不带换行（$(pane secret get X)）；--json 时是普通的成功 JSON。
            if (invocation.Json) return invocation.Ok(w => { w.WriteString("name", secret.Name); w.WriteString("value", value); });
            return new(new(invocation.Request.Id, 0, value, null), "ok");
        }, name);
    }

    // ---------------- secret run ----------------

    /// <summary>一组 --from-clip ID [--part N] --as VAR。</summary>
    sealed class ClipUse { public string? Clip; public int? Part; public string? Variable; }

    /// <summary>NAME 或 NAME:VAR。</summary>
    sealed record SecretUse(string Name, string Variable);

    static async Task<AgentOutcome> RunAsync(AgentInvocation invocation, SecretVault vault, ISecretClipSource clips, TimeSpan clipWait, AgentConfirmQueue? confirm, CancellationToken token)
    {
        // 参数：位置参数可重复（NAME、NAME:VAR）；--from-clip 开一组，--part 跟在它后面，--as 按出现顺序和 --from-clip 配对。
        var secrets = new List<SecretUse>();
        var groups = new List<ClipUse>();
        var names = new List<string>();   // 第 i 个 --as
        string? timeout = null;
        var list = invocation.Args;
        for (int i = 0; i < list.Count; i++)
        {
            string arg = list[i];
            if (arg is "--from-clip" or "--part" or "--as" or "--timeout")
            {
                if (i + 1 >= list.Count) return invocation.Fail("missing_argument", [new("argument", arg)], arg);
                string value = list[++i];
                switch (arg)
                {
                    case "--from-clip": groups.Add(new ClipUse { Clip = value }); break;
                    case "--as": names.Add(value); break;
                    case "--timeout": timeout = value; break;
                    case "--part":
                        if (groups.Count == 0) return invocation.Fail("missing_argument", [new("argument", "--from-clip")], "--from-clip");
                        if (groups[^1].Part != null) return SecretCommands.Invalid(invocation, "--part", Strings.Agent_Reason_PartOnce);
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1)
                            return SecretCommands.Invalid(invocation, "--part", Strings.Agent_Reason_Part);
                        groups[^1].Part = n;
                        break;
                }
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
                return invocation.Fail("unknown_option", [new("option", arg)], arg);
            int colon = arg.IndexOf(':', StringComparison.Ordinal);
            string name = colon < 0 ? arg : arg[..colon], variable = colon < 0 ? arg : arg[(colon + 1)..];
            if (!SecretNames.Valid(name)) return SecretCommands.Invalid(invocation, "NAME", Strings.Agent_Reason_Name);
            if (!SecretNames.Valid(variable)) return SecretCommands.Invalid(invocation, "VAR", Strings.Agent_Reason_Name);
            secrets.Add(new(name, variable));
        }
        if (groups.Count > names.Count) return invocation.Fail("missing_argument", [new("argument", "--as")], "--as");
        if (names.Count > groups.Count) return invocation.Fail("missing_argument", [new("argument", "--from-clip")], "--from-clip");
        for (int i = 0; i < groups.Count; i++)
        {
            if (!SecretNames.Valid(names[i])) return SecretCommands.Invalid(invocation, "--as", Strings.Agent_Reason_Name);
            groups[i].Variable = names[i];
        }
        if (secrets.Count == 0 && groups.Count == 0) return invocation.Fail("missing_argument", [new("argument", "NAME")], "NAME");
        // 同一个变量名出现两次（不分大小写，Windows 环境变量不分大小写）。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in secrets.Select(s => s.Variable).Concat(groups.Select(g => g.Variable!)))
            if (!seen.Add(variable))
                return invocation.Fail("invalid_argument", [new("argument", "VAR"), new("variable", variable)], "VAR", Strings.Agent_Reason_DuplicateVariable);
        if (timeout != null && (!int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 5 or > 600))
            return SecretCommands.Invalid(invocation, "--timeout", Strings.Agent_Reason_Timeout);
        if (invocation.Request.Child is not { Program.Length: > 0 }) return invocation.Fail("command_missing");

        // 剪贴板条目（--as）：剪贴板能力停用报 module_disabled，冷拉起时按需等历史就绪。
        if (groups.Count > 0)
        {
            if (!clips.Enabled) return SecretCommands.ClipboardDisabled(invocation);
            if (!await clips.WaitReadyAsync(clipWait, token).ConfigureAwait(false))
                return clips.Enabled ? invocation.Fail("history_unavailable") : SecretCommands.ClipboardDisabled(invocation);
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mask = new List<(string Label, string Value)>();
        var used = new List<string>();
        void Mask(string label, string value) { if (!mask.Any(m => m.Value == value)) mask.Add((label, value)); }

        // 密钥库里的：先全部查到，再把其中「用前确认」的合并成一个确认，允许后才取值（不让用户确认一个注定失败的请求，也不取了一半才停）。
        var found = new List<SecretInfo>();
        foreach (var use in secrets)
        {
            var problem = SecretCommands.Guarded(invocation, () =>
            {
                var secret = vault.Find(use.Name);
                if (secret == null) return invocation.Fail("secret_not_found", [new("name", use.Name)], use.Name);
                if (!used.Contains(secret.Id))
                {
                    used.Add(secret.Id);
                    found.Add(secret);
                    invocation.AddTarget(AgentCallFormat.SecretTarget(secret.Id, secret.Name));
                }
                return null!;   // 没问题：Guarded 原样返回 null，调用方据此继续
            }, use.Name);
            if (problem != null) return problem;
        }
        // --from-clip … --as 的条目也先查一遍（取值规则同 add，不删条目），免得用户允许后才发现条目不存在。
        foreach (var group in groups)
            if (TakeClip(invocation, vault, group, out _) is { } clipProblem) return clipProblem;
        if (await SecretConfirm.CheckAsync(invocation, vault, confirm, found, SecretConfirm.Seconds(timeout), token).ConfigureAwait(false) is { } refused)
            return refused;
        foreach (var use in secrets)
        {
            var problem = SecretCommands.Guarded(invocation, () =>
            {
                var secret = vault.Find(use.Name) ?? throw new SecretVaultException(SecretProblem.NotFound, use.Name);
                string value = vault.ReadValue(secret.Id);
                env[use.Variable] = value;
                // 标签用密钥的 NAME（不是 NAME:VAR 里的 VAR，7.4）。
                Mask(secret.Name, value);
                return null!;   // 没问题：Guarded 原样返回 null，调用方据此继续
            }, use.Name);
            if (problem != null) return problem;
        }
        // 不存直接用（7.6）：取值规则同 add，值不进密钥库，条目不删；标签用 VAR。
        foreach (var group in groups)
        {
            if (TakeClip(invocation, vault, group, out var taken) is { } problem) return problem;
            invocation.AddTarget(SecretCommands.ClipTarget(taken.Clip));
            env[group.Variable!] = taken.Value;
            Mask(group.Variable!, taken.Value);
        }
        foreach (var id in used) vault.MarkUsed(id);
        return new(new(invocation.Request.Id, 0, null, null, new AgentRunPlan(env, mask)), "ok");
    }

    /// <summary>按 --from-clip [--part] 取值（不删条目）；取不到返回要回给调用方的错误。</summary>
    static AgentOutcome? TakeClip(AgentInvocation invocation, SecretVault vault, ClipUse group, out (ClipEntry Clip, string Value) taken)
    {
        taken = default;
        try
        {
            var (clip, value, _, _) = vault.TakeFromClip(group.Clip!, group.Part);
            taken = (clip, value);
            return null;
        }
        catch (SecretVaultException error) when (error.Problem == SecretProblem.PartNotFound)
        {
            int part = group.Part ?? 1;
            return invocation.Fail("part_not_found", [new("part", part), new("parts", SecretCommands.Parts(error.Parts))], part);
        }
        catch (SecretVaultException error) { return SecretCommands.Problem(invocation, error, "", group.Clip); }
        catch (InvalidOperationException) { return invocation.Fail("capability_disabled"); }
        catch (ArgumentException) { return SecretCommands.Invalid(invocation, "--from-clip", Strings.Agent_Reason_ValueNul); }
    }
}
