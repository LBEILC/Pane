using System.Globalization;
using System.Text.Json;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Agent;

// 密钥库命令（任务 200 5.4，PANE-106）：secret add --from-clip / --from-memo、secret list、secret remove；secret test（PANE-109）。
// get / run / --as 在 SecretUseCommands（PANE-107）。
// 「用前确认」的密钥（PANE-109）：remove、add --replace、test 先弹确认（SecretConfirm）；没有确认界面时报 permission_unsupported。
internal static class SecretCommands
{
    /// <summary>Pane 内等剪贴板历史就绪的上限（复用 AgentClipboardGate.ReadyTimeout，任务 200 3.4、第十四节）。</summary>
    public static TimeSpan ClipWait => AgentClipboardGate.ReadyTimeout;

    static readonly AgentArgSpec addSpec = new(["NAME"],
        ["--from-clip", "--from-memo", "--part", "--type", "--service", "--description", "--endpoint", "--timeout"],
        ["--keep-clip", "--remove-clip", "--replace"], ["--tag"]);
    static readonly AgentArgSpec listSpec = new([], ["--query", "--type"], [], ["--tag"]);
    static readonly AgentArgSpec removeSpec = new(["NAME"], ["--timeout"], []);
    static readonly AgentArgSpec testSpec = new(["NAME"], ["--timeout"], []);

    /// <summary>
    /// 登记 secrets 能力项和 add / list / remove；confirm 不为 null 时登记 confirm 能力项（「用前确认」可用）；
    /// tester 不为 null 时登记 secret_test 能力项和 secret test。clipWait 只给测试缩短；memos 为 null 时 --from-memo 回 not_available。
    /// </summary>
    public static void Register(AgentService service, SecretVault vault, ISecretClipSource clips, TimeSpan? clipWait = null,
        AgentConfirmQueue? confirm = null, SecretTester? tester = null, ISecretMemoSource? memos = null)
    {
        service.Provide(AgentCommands.Secrets);
        if (confirm != null) service.Provide(AgentCommands.Confirm);
        service.Register("secret_add", (invocation, token) => AddAsync(invocation, vault, clips, memos, clipWait ?? ClipWait, confirm, token));
        service.Register("secret_list", (invocation, _) => Task.FromResult(Guarded(invocation, () => List(invocation, vault))));
        service.Register("secret_remove", (invocation, token) => RemoveAsync(invocation, vault, confirm, token));
        if (tester == null) return;
        vault.Tester = tester;
        service.Provide(AgentCommands.SecretTest);
        service.Register("secret_test", (invocation, token) => TestAsync(invocation, vault, tester, confirm, token));
    }

    // ---------------- secret add ----------------

    static async Task<AgentOutcome> AddAsync(AgentInvocation invocation, SecretVault vault, ISecretClipSource clips, ISecretMemoSource? memos, TimeSpan clipWait,
        AgentConfirmQueue? confirm, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, addSpec, out var args) is { } parseError) return parseError;
        string name = args.Positionals[0];
        if (!SecretNames.Valid(name)) return Invalid(invocation, "NAME", Strings.Agent_Reason_Name);
        string? clipId = args.Value("--from-clip"), memoId = args.Value("--from-memo");
        if (clipId != null && memoId != null) return Conflict(invocation, "--from-clip", "--from-memo");
        if (clipId == null && memoId == null) return invocation.Fail("missing_argument", [new("argument", "--from-clip")], "--from-clip");
        if (args.Has("--keep-clip") && args.Has("--remove-clip")) return Conflict(invocation, "--keep-clip", "--remove-clip");
        int? part = null;
        if (args.Value("--part") is { } partText)
        {
            if (!int.TryParse(partText, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1) return Invalid(invocation, "--part", Strings.Agent_Reason_Part);
            part = n;
        }
        SecretType? type = null;
        if (args.Value("--type") is { } typeText && (type = SecretVault.TryParseType(typeText)) == null) return Invalid(invocation, "--type", Strings.Agent_Reason_Type);
        string? endpoint = args.Value("--endpoint");
        if (!string.IsNullOrWhiteSpace(endpoint) && !SecretVault.ValidEndpoint(endpoint.Trim())) return Invalid(invocation, "--endpoint", Strings.Agent_Reason_Endpoint);
        string? description = args.Value("--description");
        if (description != null && description.Trim().Length > SecretVault.MaxDescription) return Invalid(invocation, "--description", Strings.Agent_Reason_Description);
        if (CheckTimeout(invocation, args) is { } timeoutError) return timeoutError;

        bool replace = args.Has("--replace");
        var fields = new SecretFields(name, type, args.Value("--service"), description, endpoint,
            args.Values.TryGetValue("--tag", out var tags) ? tags : null);

        if (memoId != null)
        {
            if (args.Has("--keep-clip")) return Conflict(invocation, "--from-memo", "--keep-clip");
            if (args.Has("--remove-clip")) return Conflict(invocation, "--from-memo", "--remove-clip");
            if (memos == null) return invocation.Fail("not_available");
            if (!memos.Enabled) return MemoDisabled(invocation);
            if (!await memos.WaitReadyAsync(clipWait, token).ConfigureAwait(false))
                return memos.Enabled ? invocation.Fail("storage_failed", null, Strings.Agent_Memo_Unavailable) : MemoDisabled(invocation);

            if (await ConfirmReplace(() =>
            {
                if (memos.Evaluate(memoId) is not { } found) return invocation.Fail("memo_not_found", [new("id", memoId)], memoId);
                SecretVault.TakeFromParts(found.Note.Text ?? "", found.Parts, part);
                return null;
            }, null, "--from-memo").ConfigureAwait(false) is { } memoRefused) return memoRefused;
            return Guarded(invocation, () =>
            {
                var evaluated = memos.Evaluate(memoId);
                if (evaluated == null) return invocation.Fail("memo_not_found", [new("id", memoId)], memoId);
                var (note, parts) = evaluated.Value;
                var result = vault.AddFromMemo(fields, note, parts, part, invocation.Connection.Caller?.Label, replace);
                string maskedTitle = AgentMemoCommands.TitleOf(AgentMemoCommands.MaskText(note.Text, parts));
                invocation.AddTarget(AgentCallFormat.NoteTarget(note.Id, maskedTitle));
                invocation.AddTarget(AgentCallFormat.SecretTarget(result.Info.Id, result.Info.Name));
                return invocation.Ok(w =>
                {
                    w.WriteString("name", result.Info.Name);
                    w.WriteString("id", result.Info.Id);
                    w.WriteString("type", result.TypeText);
                    w.WriteString("hint", result.Info.Hint);
                    w.WriteBoolean("clip_removed", false);
                });
            }, name, sourceOption: "--from-memo");
        }

        if (!clips.Enabled) return ClipboardDisabled(invocation);
        if (!await clips.WaitReadyAsync(clipWait, token).ConfigureAwait(false))
            return clips.Enabled ? invocation.Fail("history_unavailable") : ClipboardDisabled(invocation);

        if (await ConfirmReplace(() => { vault.TakeFromClip(clipId!, part); return null; }, clipId, "--from-clip").ConfigureAwait(false) is { } refused) return refused;
        return Guarded(invocation, () =>
        {
            bool? removeClip = args.Has("--remove-clip") ? true : args.Has("--keep-clip") ? false : null;
            var result = vault.AddFromClip(fields, clipId!, part, removeClip, SecretOrigin.AgentClipboard, invocation.Connection.Caller?.Label, replace);
            invocation.AddTarget(ClipTarget(result.Clip));
            invocation.AddTarget(AgentCallFormat.SecretTarget(result.Info.Id, result.Info.Name));
            return invocation.Ok(w =>
            {
                w.WriteString("name", result.Info.Name);
                w.WriteString("id", result.Info.Id);
                w.WriteString("type", result.TypeText);
                w.WriteString("hint", result.Info.Hint);
                w.WriteBoolean("clip_removed", result.ClipRemoved);
            });
        }, name, clipId);

        // 覆盖「用前确认」的密钥（PANE-109）：先看来源（剪贴板条目、备忘录）能不能取到值，再问用户，允许后才覆盖。
        // 返回 null 表示可以继续（不是覆盖、原来就是直接用、或用户允许）。覆盖时会重新登记目标，这里登记的先清掉。
        async Task<AgentOutcome?> ConfirmReplace(Func<AgentOutcome?> precheck, string? clip, string sourceOption)
        {
            if (!replace) return null;
            SecretInfo? existing = null;
            var problem = Guarded(invocation, () =>
            {
                existing = vault.Find(name);
                return existing is { Permission: not SecretPermission.Direct } ? precheck()! : null!;
            }, name, clip, sourceOption);
            if (problem != null) return problem;
            if (existing is not { Permission: not SecretPermission.Direct }) return null;
            invocation.AddTarget(AgentCallFormat.SecretTarget(existing.Id, existing.Name));
            if (await SecretConfirm.CheckAsync(invocation, vault, confirm, [existing], SecretConfirm.Seconds(args.Value("--timeout")), token).ConfigureAwait(false) is { } refusal)
                return refusal;
            invocation.Connection.SetTargets([]);
            return null;
        }
    }

    // ---------------- secret list ----------------

    static AgentOutcome List(AgentInvocation invocation, SecretVault vault)
    {
        if (AgentArgs.Parse(invocation, listSpec, out var args) is { } parseError) return parseError;
        string? typeText = args.Value("--type");
        if (typeText != null && SecretVault.TryParseType(typeText) == null) return Invalid(invocation, "--type", Strings.Agent_Reason_Type);
        string? query = args.Value("--query");
        var tags = args.Values.TryGetValue("--tag", out var list) ? list : [];
        vault.EnsureReady();
        var secrets = vault.All.Where(s =>
        {
            var (type, _) = vault.Texts(s.Id);
            if (typeText != null && type != typeText) return false;
            if (!tags.All(t => s.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))) return false;
            if (string.IsNullOrEmpty(query)) return true;
            return Contains(s.Name, query) || Contains(s.Service, query) || Contains(s.Description, query) || s.Tags.Any(t => Contains(t, query));
        }).ToList();
        invocation.SetCount(secrets.Count);   // 调用记录：list 只记返回条数，不逐条记（第八节）
        return invocation.Ok(w =>
        {
            w.WriteStartArray("secrets");
            foreach (var s in secrets)
            {
                var (type, origin) = vault.Texts(s.Id);
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WriteString("id", s.Id);
                w.WriteString("type", type);
                Nullable(w, "service", s.Service);
                Nullable(w, "description", s.Description);
                Nullable(w, "endpoint", s.Endpoint);
                w.WriteStartArray("tags"); foreach (var tag in s.Tags) w.WriteStringValue(tag); w.WriteEndArray();
                w.WriteString("permission", SecretVault.PermissionText(s.Permission));
                w.WriteString("hint", s.Hint);
                w.WriteString("origin", origin);
                w.WriteString("created_at", Time(s.Created));
                w.WriteString("modified_at", Time(s.Modified));
                if (s.LastUsed is { } used) w.WriteString("last_used_at", Time(used)); else w.WriteNull("last_used_at");
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    // ---------------- secret remove ----------------

    static async Task<AgentOutcome> RemoveAsync(AgentInvocation invocation, SecretVault vault, AgentConfirmQueue? confirm, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, removeSpec, out var args) is { } parseError) return parseError;
        if (CheckTimeout(invocation, args) is { } timeoutError) return timeoutError;
        string name = args.Positionals[0];
        SecretInfo? secret = null;
        var missing = Guarded(invocation, () =>
        {
            secret = vault.Find(name);
            if (secret == null) return invocation.Fail("secret_not_found", [new("name", name)], name);
            invocation.AddTarget(AgentCallFormat.SecretTarget(secret.Id, secret.Name));
            return null!;   // 没问题：Guarded 原样返回 null，调用方据此继续
        }, name);
        if (missing != null) return missing;
        // 删除「用前确认」的密钥前要确认（PANE-109）。
        if (await SecretConfirm.CheckAsync(invocation, vault, confirm, [secret!], SecretConfirm.Seconds(args.Value("--timeout")), token).ConfigureAwait(false) is { } refused)
            return refused;
        return Guarded(invocation, () =>
        {
            vault.Delete(secret!.Id);
            return invocation.Ok(w => { w.WriteString("name", secret.Name); w.WriteBoolean("removed", true); });
        }, name);
    }

    // ---------------- secret test ----------------

    static async Task<AgentOutcome> TestAsync(AgentInvocation invocation, SecretVault vault, SecretTester tester, AgentConfirmQueue? confirm, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, testSpec, out var args) is { } parseError) return parseError;
        if (CheckTimeout(invocation, args) is { } timeoutError) return timeoutError;
        string name = args.Positionals[0];
        if (!SecretNames.Valid(name)) return Invalid(invocation, "NAME", Strings.Agent_Reason_Name);
        SecretInfo? secret = null;
        string? value = null;
        var missing = Guarded(invocation, () =>
        {
            secret = vault.Find(name);
            if (secret == null) return invocation.Fail("secret_not_found", [new("name", name)], name);
            invocation.AddTarget(AgentCallFormat.SecretTarget(secret.Id, secret.Name));
            // 先看能不能测（解不开、没有对应规则），再问用户，不让用户确认一个注定失败的请求。
            value = vault.ReadValue(secret.Id);
            if (SecretTester.Plan(secret, value) == null) return invocation.Fail("test_unsupported", [new("name", secret.Name)]);
            return null!;   // 没问题：Guarded 原样返回 null，调用方据此继续
        }, name);
        if (missing != null) return missing;
        // 「用前确认」的密钥测试前也要确认（5.4）。--timeout 是网络请求的超时（默认 15 秒），确认用默认期限 90 秒。
        if (await SecretConfirm.CheckAsync(invocation, vault, confirm, [secret!], SecretConfirm.DefaultTimeout, token).ConfigureAwait(false) is { } refused)
            return refused;
        var timeout = TimeSpan.FromSeconds(args.Value("--timeout") is { } text ? SecretConfirm.Seconds(text) : SecretTester.DefaultTimeout);
        // 入口的读超时是 max(180, --timeout + 30)（3.4）：等确认用掉的时间从网络超时里扣，保证总是 Pane 先回结果。
        var received = invocation.Connection.ReceivedAt ?? DateTimeOffset.Now;
        var budget = received + TimeSpan.FromSeconds(Math.Max(180, timeout.TotalSeconds + 30) - 25) - DateTimeOffset.Now;
        if (budget < timeout) timeout = budget < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : budget;
        var outcome = await tester.RunAsync(secret!, value!, timeout, token).ConfigureAwait(false);
        var result = outcome.Result;
        switch (result.Status)
        {
            case SecretTestStatus.Valid or SecretTestStatus.Unknown:
                vault.MarkUsed(secret!.Id);
                return invocation.Ok(w =>
                {
                    w.WriteString("name", secret.Name);
                    w.WriteString("status", result.Status == SecretTestStatus.Valid ? "valid" : "unknown");
                    if (result.HttpStatus is { } status) w.WriteNumber("http_status", status); else w.WriteNull("http_status");
                    w.WriteString("target", result.Target);
                    w.WriteNumber("elapsed_ms", (long)result.Elapsed.TotalMilliseconds);
                });
            case SecretTestStatus.Rejected:
                vault.MarkUsed(secret!.Id);
                return invocation.Fail("secret_rejected",
                    [new("name", secret.Name), new("http_status", result.HttpStatus ?? 0), new("target", result.Target)], result.HttpStatus ?? 0);
            case SecretTestStatus.Unreachable:
                return invocation.Fail("network_error",
                    [new("name", secret!.Name), new("host", outcome.Host), new("target", result.Target)], outcome.Host, outcome.Reason);
            default:
                return invocation.Fail("test_unsupported", [new("name", secret!.Name)]);
        }
    }

    // ---------------- 公共 ----------------

    /// <summary>把密钥库的失败换成错误码（任务 200 4.6，SecretProblem 一一对应）。能力在处理途中被停用时回 capability_disabled。</summary>
    internal static AgentOutcome Guarded(AgentInvocation invocation, Func<AgentOutcome> body, string? name = null, string? clipId = null, string sourceOption = "--from-clip")
    {
        try { return body(); }
        catch (SecretVaultException error) { return Problem(invocation, error, name ?? "", clipId); }
        catch (InvalidOperationException) { return invocation.Fail("capability_disabled"); }
        catch (ArgumentException) { return Invalid(invocation, sourceOption, Strings.Agent_Reason_ValueNul); }
    }

    internal static AgentOutcome Problem(AgentInvocation invocation, SecretVaultException error, string name, string? clipId)
    {
        return error.Problem switch
        {
            SecretProblem.InvalidName => Invalid(invocation, "NAME", Strings.Agent_Reason_Name),
            SecretProblem.InvalidEndpoint => Invalid(invocation, "--endpoint", Strings.Agent_Reason_Endpoint),
            SecretProblem.NameTaken => invocation.Fail("secret_exists", [new("name", name)], name),
            SecretProblem.NotFound => invocation.Fail("secret_not_found", [new("name", name)], name),
            SecretProblem.ValueTooShort => invocation.Fail("value_too_short"),
            SecretProblem.ValueTooLong => invocation.Fail("value_too_long"),
            SecretProblem.ClipNotFound => invocation.Fail("clip_not_found", [new("id", clipId)], clipId),
            SecretProblem.ClipNotText => invocation.Fail("clip_not_text"),
            SecretProblem.PartRequired => invocation.Fail("part_required",
                [new("count", error.Parts?.Count ?? 0), new("parts", Parts(error.Parts))], error.Parts?.Count ?? 0),
            SecretProblem.PartNotFound => invocation.Fail("part_not_found",
                [new("part", PartArgument(invocation)), new("parts", Parts(error.Parts))], PartArgument(invocation)),
            SecretProblem.Unreadable => invocation.Fail("secret_unreadable"),
            SecretProblem.ValueHasNul => Invalid(invocation, "--from-clip", Strings.Agent_Reason_ValueNul),
            SecretProblem.DescriptionTooLong => Invalid(invocation, "--description", Strings.Agent_Reason_Description),
            _ => invocation.Fail("storage_failed", null, StorageReason(error.Message)),
        };
    }

    /// <summary>details.parts：各片段的编号、kind、hint、label（不含位置和明文）。</summary>
    internal static Action<Utf8JsonWriter> Parts(IReadOnlyList<SensitivePart>? parts) => w =>
    {
        w.WriteStartArray();
        foreach (var p in parts ?? [])
        {
            w.WriteStartObject();
            w.WriteNumber("part", p.Index);
            w.WriteString("kind", p.Kind);
            w.WriteString("hint", p.Hint);
            if (p.Label == null) w.WriteNull("label"); else w.WriteString("label", p.Label);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    };

    static object PartArgument(AgentInvocation invocation)
    {
        int index = invocation.Args.ToList().IndexOf("--part");
        return index >= 0 && index + 1 < invocation.Args.Count && int.TryParse(invocation.Args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 1;
    }

    /// <summary>storage_failed 的 {reason}：SecretVault 给的是完整的「保存失败：…」，这里只取冒号后面的原因。</summary>
    static string StorageReason(string message)
    {
        string prefix = Strings.Agent_StorageFailed_Message.Replace("{0}", "", StringComparison.Ordinal);
        return message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
    }

    internal static AgentOutcome? CheckTimeout(AgentInvocation invocation, AgentArgs args)
    {
        // --timeout：get / run / remove / add --replace 是等用户确认的期限，secret test 是网络请求的超时；取值都是 5～600 秒。
        if (args.Value("--timeout") is { } text && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds is < 5 or > 600))
            return Invalid(invocation, "--timeout", Strings.Agent_Reason_Timeout);
        return null;
    }

    internal static AgentOutcome ClipboardDisabled(AgentInvocation invocation) =>
        invocation.Fail("module_disabled", [new("module", ModuleIds.Clipboard)], Strings.Common_Clipboard);

    internal static AgentOutcome MemoDisabled(AgentInvocation invocation) =>
        invocation.Fail("module_disabled", [new("module", ModuleIds.Memo)], Strings.Memo_Title);

    internal static AgentOutcome Invalid(AgentInvocation invocation, string argument, string reason) =>
        invocation.Fail("invalid_argument", [new("argument", argument)], argument, reason);

    static AgentOutcome Conflict(AgentInvocation invocation, string a, string b) =>
        invocation.Fail("conflicting_arguments", [new("arguments", new[] { a, b })], a, b);

    /// <summary>调用记录里剪贴板条目的说明（统一复用 AgentClipCommands.BuildClipTarget，本地化类型名，不含正文）。</summary>
    internal static AgentCallTarget ClipTarget(ClipEntry entry) => AgentClipCommands.BuildClipTarget(entry);

    static bool Contains(string? text, string query) => text != null && text.Contains(query, StringComparison.OrdinalIgnoreCase);
    static void Nullable(Utf8JsonWriter w, string name, string? value) { if (value == null) w.WriteNull(name); else w.WriteString(name, value); }

    /// <summary>ISO 8601 带时区，到秒（任务 200 4.2），按存入时的时区写。</summary>
    internal static string Time(DateTimeOffset time) => time.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
