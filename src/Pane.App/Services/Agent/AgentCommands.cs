using System.Text.Json;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Agent;

/// <summary>能力项（capabilities 的 features）。Module 是要求启用的能力模块，null 表示不依赖。</summary>
internal sealed record AgentFeature(string Id, string? Module);

/// <summary>命令的一项参数说明，用于生成 guide 命令一览及后续 MCP 参数描述。</summary>
internal sealed record AgentParam(Func<string> Syntax, Func<string> Description)
{
    public AgentParam(string syntax, Func<string> description) : this(() => syntax, description) { }
}

/// <param name="Name">命令行写法，如 clip list；没有组的写 guide / capabilities / version。</param>
/// <param name="Tool">以后包 MCP 时的工具名，如 clip_list（任务 200 4.1）。</param>
/// <param name="Usage">用法行。</param>
/// <param name="Summary">命令一句话说明。</param>
/// <param name="Params">参数说明列表。</param>
/// <param name="Example">最常用的调用示例。</param>
/// <param name="Basic">能力停用时也回答的三条（guide、--version、capabilities），不依赖其他能力。</param>
internal sealed record AgentCommand(
    string Name,
    string Tool,
    Func<string> Usage,
    Func<string> Summary,
    IReadOnlyList<AgentParam> Params,
    Func<string> Example,
    AgentFeature? Feature,
    bool Basic = false)
{
    /// <summary>在 guide 命令一览中显示的标题（version 显示为 pane --version）。</summary>
    public string Heading => Tool == "version" ? "pane --version" : "pane " + Name;
}

/// <summary>交给命令处理的一次调用。Args 是命令名之后的参数（已去掉 --pretty、--json）。</summary>
internal sealed record AgentInvocation(AgentConnection Connection, AgentCommand Command, IReadOnlyList<string> Args, bool Pretty, bool Json)
{
    public AgentRequest Request => Connection.Request;
    /// <summary>原始输出命令（secret get / run）的错误写标准错误。</summary>
    public bool Raw => Command.Tool is "secret_get" or "secret_run";
    public AgentOutcome Ok(Action<Utf8JsonWriter> result) => new(new(Request.Id, 0, AgentOutput.Success(Pretty, result), null), "ok");
    public AgentOutcome Fail(string code, IReadOnlyList<KeyValuePair<string, object?>>? details = null, params object?[] values) =>
        AgentCommands.Fail(Request, code, Pretty, Raw, details, values);
    /// <summary>登记本次调用访问的对象（剪贴板条目、备忘录、密钥），供调用记录（PANE-108）留底；不含正文和明文。</summary>
    public void AddTarget(AgentCallTarget target) => Connection.AddTarget(target);
    public void AddTarget(AgentTargetKind kind, string id, string label) => Connection.AddTarget(new(kind, id, label));
    /// <summary>登记 list / search 返回的条数。</summary>
    public void SetCount(int count) => Connection.Count = count;
    /// <summary>登记 search 的搜索词（前 100 个字）与筛选参数。</summary>
    public void SetQuery(string? query) => Connection.Query = query;
}

/// <summary>命令处理：阶段一之后的任务（PANE-104、106、107、105、109）用 AgentService.Register 接上。</summary>
internal delegate Task<AgentOutcome> AgentHandler(AgentInvocation invocation, CancellationToken token);

/// <summary>命令表：guide 正文、capabilities 和以后的 MCP 工具描述都从这里生成，是唯一来源（任务 200 3.1、第二节）。</summary>
internal static class AgentCommands
{
    public static readonly AgentFeature ClipboardRead = new("clipboard_read", ModuleIds.Clipboard);
    public static readonly AgentFeature MemoRead = new("memo_read", ModuleIds.Memo);
    public static readonly AgentFeature MemoWrite = new("memo_write", ModuleIds.Memo);
    public static readonly AgentFeature Secrets = new("secrets", null);
    public static readonly AgentFeature SecretTest = new("secret_test", null);
    public static readonly AgentFeature Confirm = new("confirm", null);
    public static readonly AgentFeature[] Features = [ClipboardRead, MemoRead, MemoWrite, Secrets, SecretTest, Confirm];

    static readonly AgentParam[] clipFilterParams =
    [
        new("--type T", () => Strings.Agent_Param_ClipType),
        new("--app A", () => Strings.Agent_Param_ClipApp),
        new("--since S", () => Strings.Agent_Param_ClipSince),
        new("--until U", () => Strings.Agent_Param_ClipUntil),
        new("--pinned", () => Strings.Agent_Param_ClipPinned),
        new("--tag T", () => Strings.Agent_Param_FilterTag),
        new("--limit N", () => Strings.Agent_Param_Limit),
        new("--cursor C", () => Strings.Agent_Param_Cursor),
    ];

    public static readonly AgentCommand[] All =
    [
        new("guide", "guide", () => Strings.Agent_Usage_Guide, () => Strings.Agent_Summary_Guide,
            [new("--json", () => Strings.Agent_Param_GuideJson)],
            () => Strings.Agent_Example_Guide, null, true),
        new("capabilities", "capabilities", () => Strings.Agent_Usage_Capabilities, () => Strings.Agent_Summary_Capabilities,
            [],
            () => Strings.Agent_Example_Capabilities, null, true),
        new("version", "version", () => Strings.Agent_Usage_Version, () => Strings.Agent_Summary_Version,
            [],
            () => Strings.Agent_Example_Version, null, true),
        new("clip list", "clip_list", () => Strings.Agent_Usage_ClipList, () => Strings.Agent_Summary_ClipList,
            clipFilterParams,
            () => Strings.Agent_Example_ClipList, ClipboardRead),
        new("clip search", "clip_search", () => Strings.Agent_Usage_ClipSearch, () => Strings.Agent_Summary_ClipSearch,
            [new("<query>", () => Strings.Agent_Param_ClipQuery), ..clipFilterParams],
            () => Strings.Agent_Example_ClipSearch, ClipboardRead),
        new("clip read", "clip_read", () => Strings.Agent_Usage_ClipRead, () => Strings.Agent_Summary_ClipRead,
            [
                new("<id>", () => Strings.Agent_Param_ClipId),
                new("--max-chars N", () => Strings.Agent_Param_ClipMaxChars),
                new("--start N", () => Strings.Agent_Param_ClipStart),
                new("--out PATH", () => Strings.Agent_Param_ClipOut),
                new("--overwrite", () => Strings.Agent_Param_ClipOverwrite),
                new("--fetch", () => Strings.Agent_Param_ClipFetch),
                new("--thumbnail", () => Strings.Agent_Param_ClipThumbnail),
            ],
            () => Strings.Agent_Example_ClipRead, ClipboardRead),
        new("memo list", "memo_list", () => Strings.Agent_Usage_MemoList, () => Strings.Agent_Summary_MemoList,
            [
                new("--tag T", () => Strings.Agent_Param_FilterTag),
                new("--pinned", () => Strings.Agent_Param_MemoPinned),
                new("--limit N", () => Strings.Agent_Param_Limit),
                new("--cursor C", () => Strings.Agent_Param_Cursor),
            ],
            () => Strings.Agent_Example_MemoList, MemoRead),
        new("memo search", "memo_search", () => Strings.Agent_Usage_MemoSearch, () => Strings.Agent_Summary_MemoSearch,
            [
                new("<query>", () => Strings.Agent_Param_MemoQuery),
                new("--limit N", () => Strings.Agent_Param_MemoSearchLimit),
            ],
            () => Strings.Agent_Example_MemoSearch, MemoRead),
        new("memo read", "memo_read", () => Strings.Agent_Usage_MemoRead, () => Strings.Agent_Summary_MemoRead,
            [new("<id>", () => Strings.Agent_Param_MemoId)],
            () => Strings.Agent_Example_MemoRead, MemoRead),
        new("memo add", "memo_add", () => Strings.Agent_Usage_MemoAdd, () => Strings.Agent_Summary_MemoAdd,
            [
                new("--text T", () => Strings.Agent_Param_MemoAddText),
                new("--stdin", () => Strings.Agent_Param_MemoAddStdin),
                new("--tag T", () => Strings.Agent_Param_AddTag),
            ],
            () => Strings.Agent_Example_MemoAdd, MemoWrite),
        new("memo append", "memo_append", () => Strings.Agent_Usage_MemoAppend, () => Strings.Agent_Summary_MemoAppend,
            [
                new("<id>", () => Strings.Agent_Param_MemoId),
                new("--text T", () => Strings.Agent_Param_MemoAppendText),
                new("--stdin", () => Strings.Agent_Param_MemoAppendStdin),
            ],
            () => Strings.Agent_Example_MemoAppend, MemoWrite),
        new("secret add", "secret_add", () => Strings.Agent_Usage_SecretAdd, () => Strings.Agent_Summary_SecretAdd,
            [
                new("NAME", () => Strings.Agent_Param_SecretAddName),
                new("--from-clip ID", () => Strings.Agent_Param_SecretAddFromClip),
                new("--from-memo ID", () => Strings.Agent_Param_SecretAddFromMemo),
                new("--part N", () => Strings.Agent_Param_SecretAddPart),
                new("--type T", () => Strings.Agent_Param_SecretAddType),
                new("--service S", () => Strings.Agent_Param_SecretService),
                new("--description D", () => Strings.Agent_Param_SecretDescription),
                new("--endpoint URL", () => Strings.Agent_Param_SecretEndpoint),
                new("--tag T", () => Strings.Agent_Param_AddTag),
                new("--keep-clip", () => Strings.Agent_Param_SecretKeepClip),
                new("--remove-clip", () => Strings.Agent_Param_SecretRemoveClip),
                new("--replace", () => Strings.Agent_Param_SecretReplace),
                new("--timeout S", () => Strings.Agent_Param_Timeout),
            ],
            () => Strings.Agent_Example_SecretAdd, Secrets),
        new("secret list", "secret_list", () => Strings.Agent_Usage_SecretList, () => Strings.Agent_Summary_SecretList,
            [
                new("--query Q", () => Strings.Agent_Param_SecretListQuery),
                new("--tag T", () => Strings.Agent_Param_FilterTag),
                new("--type T", () => Strings.Agent_Param_SecretListType),
            ],
            () => Strings.Agent_Example_SecretList, Secrets),
        new("secret get", "secret_get", () => Strings.Agent_Usage_SecretGet, () => Strings.Agent_Summary_SecretGet,
            [
                new("NAME", () => Strings.Agent_Param_SecretGetName),
                new("--timeout S", () => Strings.Agent_Param_Timeout),
            ],
            () => Strings.Agent_Example_SecretGet, Secrets),
        new("secret run", "secret_run", () => Strings.Agent_Usage_SecretRun, () => Strings.Agent_Summary_SecretRun,
            [
                new("NAME|NAME:VAR", () => Strings.Agent_Param_SecretRunNames),
                new("--from-clip ID", () => Strings.Agent_Param_SecretRunFromClip),
                new("--part N", () => Strings.Agent_Param_SecretRunPart),
                new("--as VAR", () => Strings.Agent_Param_SecretRunAs),
                new("--timeout S", () => Strings.Agent_Param_Timeout),
                new(() => Strings.Agent_Param_SecretRunCommandSyntax, () => Strings.Agent_Param_SecretRunCommand),
            ],
            () => Strings.Agent_Example_SecretRun, Secrets),
        new("secret test", "secret_test", () => Strings.Agent_Usage_SecretTest, () => Strings.Agent_Summary_SecretTest,
            [
                new("NAME", () => Strings.Agent_Param_SecretTestName),
                new("--timeout S", () => Strings.Agent_Param_SecretTestTimeout),
            ],
            () => Strings.Agent_Example_SecretTest, SecretTest),
        new("secret remove", "secret_remove", () => Strings.Agent_Usage_SecretRemove, () => Strings.Agent_Summary_SecretRemove,
            [
                new("NAME", () => Strings.Agent_Param_SecretRemoveName),
                new("--timeout S", () => Strings.Agent_Param_Timeout),
            ],
            () => Strings.Agent_Example_SecretRemove, Secrets),
    ];

    static readonly string[] groups = ["clip", "memo", "secret"];

    public static AgentOutcome Fail(AgentRequest request, string code, bool pretty, bool raw,
        IReadOnlyList<KeyValuePair<string, object?>>? details = null, params object?[] values)
    {
        string text = AgentOutput.Error(code, pretty, details, values);
        return new(new(request.Id, AgentErrors.ExitCode(code), raw ? null : text, raw ? text : null), code);
    }

    /// <summary>
    /// 解析命令名。pane（不带参数）报 missing_command；help、--help、-h 等同 guide；--version 即 version。
    /// 组名后缺动作或动作不认识报 unknown_command。--pretty、--json 在哪个位置都认。
    /// </summary>
    internal static (AgentCommand? Command, IReadOnlyList<string> Args, string? Unknown) Resolve(IReadOnlyList<string> argv)
    {
        var rest = argv.Where(a => a is not "--pretty" and not "--json").ToList();
        if (rest.Count == 0) return (null, [], null);
        string first = rest[0];
        string? name = first switch
        {
            "help" or "--help" or "-h" or "guide" => "guide",
            "--version" => "version",
            "capabilities" => "capabilities",
            _ => null,
        };
        if (name != null) return (All.First(c => c.Name == name), rest.Skip(1).ToList(), null);
        if (groups.Contains(first))
        {
            if (rest.Count >= 2 && All.FirstOrDefault(c => c.Name == first + " " + rest[1]) is { } command) return (command, rest.Skip(2).ToList(), null);
            return (null, [], rest.Count >= 2 && !rest[1].StartsWith('-') ? first + " " + rest[1] : first);
        }
        return (null, [], first);
    }
}

/// <summary>参数规则：位置参数名、带值参数、开关、可重复参数（任务 200 4.1：参数扁平，--名字 值）。</summary>
internal sealed record AgentArgSpec(string[] Positionals, string[] Values, string[] Flags, string[]? Repeated = null);

internal sealed class AgentArgs
{
    public List<string> Positionals { get; } = [];
    public Dictionary<string, List<string>> Values { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
    public string? Value(string name) => Values.TryGetValue(name, out var list) ? list[^1] : null;
    public bool Has(string flag) => Flags.Contains(flag);

    /// <summary>解析失败时返回错误（unknown_option / missing_argument），参数不全由调用方再查。</summary>
    public static AgentOutcome? Parse(AgentInvocation invocation, AgentArgSpec spec, out AgentArgs args)
    {
        args = new AgentArgs();
        var list = invocation.Args;
        for (int i = 0; i < list.Count; i++)
        {
            string token = list[i];
            if (token.StartsWith("--", StringComparison.Ordinal) && token.Length > 2)
            {
                if (spec.Flags.Contains(token)) { args.Flags.Add(token); continue; }
                if (spec.Values.Contains(token) || spec.Repeated?.Contains(token) == true)
                {
                    if (i + 1 >= list.Count) return invocation.Fail("missing_argument", [new("argument", token)], token);
                    if (!args.Values.TryGetValue(token, out var values)) args.Values[token] = values = [];
                    values.Add(list[++i]);
                    continue;
                }
                return invocation.Fail("unknown_option", [new("option", token)], token);
            }
            if (args.Positionals.Count < spec.Positionals.Length) { args.Positionals.Add(token); continue; }
            return invocation.Fail("unknown_option", [new("option", token)], token);
        }
        if (args.Positionals.Count < spec.Positionals.Length)
        {
            string missing = spec.Positionals[args.Positionals.Count];
            return invocation.Fail("missing_argument", [new("argument", missing)], missing);
        }
        return null;
    }
}

/// <summary>阶段一自带的三条命令。</summary>
internal static class AgentBasics
{
    static readonly AgentArgSpec none = new([], [], []);

    public static AgentOutcome Guide(AgentInvocation invocation, string text)
    {
        if (AgentArgs.Parse(invocation, none, out _) is { } error) return error;
        if (!invocation.Json) return new(new(invocation.Request.Id, 0, text.EndsWith('\n') ? text : text + "\n", null), "ok");
        return invocation.Ok(w => { w.WriteNumber("api", AgentWire.Api); w.WriteString("text", text); });
    }

    public static AgentOutcome Version(AgentInvocation invocation, string pane)
    {
        if (AgentArgs.Parse(invocation, none, out _) is { } error) return error;
        return invocation.Ok(w => { w.WriteString("pane", pane); w.WriteString("entry", invocation.Request.EntryVersion); w.WriteNumber("api", AgentWire.Api); });
    }

    /// <param name="reason">每个能力项此刻不可用的原因，null 表示可用。</param>
    public static AgentOutcome Capabilities(AgentInvocation invocation, bool enabled, Func<AgentFeature, string?> reason, IEnumerable<string> commands)
    {
        if (AgentArgs.Parse(invocation, none, out _) is { } error) return error;
        return invocation.Ok(w =>
        {
            w.WriteNumber("api", AgentWire.Api);
            w.WriteBoolean("enabled", enabled);
            w.WriteStartObject("features");
            foreach (var feature in AgentCommands.Features)
            {
                w.WriteStartObject(feature.Id);
                string? why = reason(feature);
                w.WriteBoolean("available", why == null);
                if (why != null) w.WriteString("reason", why);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteStartArray("commands");
            foreach (var tool in commands) w.WriteStringValue(tool);
            w.WriteEndArray();
        });
    }

    /// <summary>guide 正文：嵌入的 Markdown（简体、繁体各一份），「命令一览」从命令表生成，只列此刻可用的命令。</summary>
    public static string GuideText(bool traditional, IEnumerable<AgentCommand> available)
    {
        string name = traditional ? "Pane.Agent.Guide.zh-Hant.md" : "Pane.Agent.Guide.zh-Hans.md";
        using var stream = typeof(AgentBasics).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("缺少 guide 资源"); // 不翻译：内部异常
        using var reader = new StreamReader(stream);
        var list = available.Where(c => c.Tool != "guide").ToList();
        // 顺序同任务 200 10.2：业务命令在前，capabilities、--version 在后。
        var ordered = list.Where(c => !c.Basic).Concat(list.Where(c => c.Basic));
        return reader.ReadToEnd().Replace("\r\n", "\n")
            .Replace("{{api}}", AgentWire.Api.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{{commands}}", string.Join("\n\n", ordered.Select(FormatCommand)));
    }

    /// <summary>把单条命令渲染为「标题 + 用法行 + 一句话说明 + 参数说明 + 示例」。</summary>
    internal static string FormatCommand(AgentCommand command)
    {
        var lines = new List<string>(command.Params.Count + 5)
        {
            "### " + command.Heading,
            "",
            "`" + command.Usage() + "`",
            "",
            command.Summary(),
            "",
        };
        foreach (var param in command.Params)
            lines.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.Agent_Guide_Param, param.Syntax(), param.Description()));
        lines.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, Strings.Agent_Guide_Example, command.Example()));
        return string.Join("\n", lines);
    }
}
