using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

// pane.exe 与 Pane 之间的专用管道协议（任务 200 第 3.2 节）。本文件同时编进 Pane.App 和 Pane.Cli（入口），
// 只用 BCL，不用反射序列化（入口是 NativeAOT）。
namespace Pane.Services.Agent;

internal static class AgentWire
{
    /// <summary>管道协议版本（信封里的 v）。命令契约版本是 Api，两者分开演进。</summary>
    public const int Version = 1;
    /// <summary>命令契约版本（输出里的 api，任务 200 4.1）。</summary>
    public const int Api = 1;
    /// <summary>单帧上限 16 MiB。</summary>
    public const int MaxFrame = 16 * 1024 * 1024;
    /// <summary>--stdin 读入上限 1 MB。</summary>
    public const int MaxStdin = 1024 * 1024;
    /// <summary>同时处理的连接数上限。</summary>
    public const int MaxConnections = 16;

    /// <summary>实例键：和 SingleInstance 同一口径，正式版、开发版、测试实例各不相同。</summary>
    public static string InstanceKey(bool production, string? instance, string user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user + "|" + (production ? "production" : "development") + "|" + instance)))[..24];
    public static string PipeName(string key) => "Pane-agent-" + key;
    public static string InstanceMutex(string key) => "Local\\Pane-" + key;
    public static string LaunchMutex(string key) => "Local\\Pane-agent-launch-" + key;

    /// <summary>请求 id：32 位十六进制。</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>读一帧。对方在帧开头正常关闭时返回 null；长度为 0 或超过上限、中途断开时抛 InvalidDataException / EndOfStreamException。</summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        int read = 0;
        while (read < 4)
        {
            int n = await stream.ReadAsync(header.AsMemory(read), token).ConfigureAwait(false);
            if (n == 0) { if (read == 0) return null; throw new EndOfStreamException(); }
            read += n;
        }
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > MaxFrame) throw new InvalidDataException("帧长度超限"); // 不翻译：协议异常
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return payload;
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] payload, CancellationToken token)
    {
        if (payload.Length == 0 || payload.Length > MaxFrame) throw new InvalidDataException("帧长度超限"); // 不翻译：协议异常
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    static byte[] Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    public static byte[] Encode(AgentRequest request) => Write(w =>
    {
        w.WriteNumber("v", request.V); w.WriteString("type", "request"); w.WriteString("id", request.Id);
        w.WriteStartArray("argv"); foreach (var arg in request.Argv) w.WriteStringValue(arg); w.WriteEndArray();
        w.WriteString("cwd", request.Cwd);
        w.WriteStartObject("entry"); w.WriteString("version", request.EntryVersion); w.WriteNumber("pid", request.EntryPid); w.WriteEndObject();
        if (request.Stdin == null) w.WriteNull("stdin"); else w.WriteString("stdin", request.Stdin);
        if (request.Child == null) w.WriteNull("child");
        else { w.WriteStartObject("child"); w.WriteString("program", request.Child.Program); w.WriteNumber("argc", request.Child.Argc); w.WriteEndObject(); }
    });

    public static byte[] Encode(AgentResponse response) => Write(w =>
    {
        w.WriteNumber("v", Version); w.WriteString("type", "response"); w.WriteString("id", response.Id);
        w.WriteNumber("exit", response.Exit);
        if (response.Stdout == null) w.WriteNull("stdout"); else w.WriteString("stdout", response.Stdout);
        if (response.Stderr == null) w.WriteNull("stderr"); else w.WriteString("stderr", response.Stderr);
        if (response.Run != null)
        {
            w.WriteStartObject("run");
            w.WriteStartObject("env"); foreach (var (name, value) in response.Run.Env) w.WriteString(name, value); w.WriteEndObject();
            w.WriteStartArray("mask");
            foreach (var (label, value) in response.Run.Mask) { w.WriteStartObject(); w.WriteString("label", label); w.WriteString("value", value); w.WriteEndObject(); }
            w.WriteEndArray();
            w.WriteEndObject();
        }
    });

    public static byte[] EncodeWaiting(string id, string reason, string message) => Write(w =>
    { w.WriteNumber("v", Version); w.WriteString("type", "waiting"); w.WriteString("id", id); w.WriteString("reason", reason); w.WriteString("message", message); });

    public static byte[] EncodeCancel(string id) => Write(w =>
    { w.WriteNumber("v", Version); w.WriteString("type", "cancel"); w.WriteString("id", id); });

    /// <summary>解析一帧；格式不对抛 InvalidDataException。</summary>
    public static AgentFrame Decode(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            int v = root.GetProperty("v").GetInt32();
            string type = root.GetProperty("type").GetString() ?? "";
            string id = root.TryGetProperty("id", out var idNode) && idNode.ValueKind == JsonValueKind.String ? idNode.GetString()! : "";
            static string? Text(JsonElement node, string name) =>
                node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            switch (type)
            {
                case "request":
                {
                    var argv = root.GetProperty("argv").EnumerateArray().Select(a => a.GetString() ?? throw new InvalidDataException()).ToArray();
                    string? entryVersion = null; int entryPid = 0;
                    if (root.TryGetProperty("entry", out var entry) && entry.ValueKind == JsonValueKind.Object)
                    {
                        entryVersion = Text(entry, "version");
                        if (entry.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number) entryPid = pid.GetInt32();
                    }
                    AgentChild? child = null;
                    if (root.TryGetProperty("child", out var c) && c.ValueKind == JsonValueKind.Object)
                        child = new(Text(c, "program") ?? "", c.TryGetProperty("argc", out var argc) && argc.ValueKind == JsonValueKind.Number ? argc.GetInt32() : 0);
                    return new(v, type, id, new AgentRequest(id, argv, Text(root, "cwd"), entryVersion, entryPid, Text(root, "stdin"), child, v), null, null, null);
                }
                case "response":
                {
                    AgentRunPlan? run = null;
                    if (root.TryGetProperty("run", out var r) && r.ValueKind == JsonValueKind.Object)
                    {
                        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in r.GetProperty("env").EnumerateObject()) env[p.Name] = p.Value.GetString() ?? "";
                        var mask = r.GetProperty("mask").EnumerateArray().Select(m => (Text(m, "label") ?? "", Text(m, "value") ?? "")).ToArray();
                        run = new(env, mask);
                    }
                    var response = new AgentResponse(id, root.GetProperty("exit").GetInt32(), Text(root, "stdout"), Text(root, "stderr"), run);
                    return new(v, type, id, null, response, null, null);
                }
                case "waiting":
                    return new(v, type, id, null, null, Text(root, "reason"), Text(root, "message"));
                case "cancel":
                    return new(v, type, id, null, null, null, null);
                default:
                    throw new InvalidDataException("未知帧类型"); // 不翻译：协议异常
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("帧格式无效", error); // 不翻译：协议异常
        }
    }
}

/// <param name="Argv">pane 后面、-- 之前的全部参数，原样。</param>
/// <param name="Cwd">调用方工作目录，用于把 --out 等相对路径解析成绝对路径。</param>
/// <param name="Stdin">参数里有 --stdin 时入口读到的标准输入，否则为 null。</param>
/// <param name="Child">只有 secret run：子程序文件名和参数个数（-- 后面没有程序时 Program 为空串）。</param>
internal sealed record AgentRequest(string Id, IReadOnlyList<string> Argv, string? Cwd, string? EntryVersion, int EntryPid,
    string? Stdin, AgentChild? Child, int V = AgentWire.Version);

internal sealed record AgentChild(string Program, int Argc);

/// <param name="Stdout">要原样写到标准输出的完整文本；null 表示不写。</param>
/// <param name="Stderr">要原样写到标准错误的完整文本；null 表示不写。</param>
/// <param name="Run">只有 secret run 成功时：注入的环境变量与遮罩表（PANE-107 接通）。</param>
internal sealed record AgentResponse(string Id, int Exit, string? Stdout, string? Stderr, AgentRunPlan? Run = null);

internal sealed record AgentRunPlan(IReadOnlyDictionary<string, string> Env, IReadOnlyList<(string Label, string Value)> Mask);

internal sealed record AgentFrame(int V, string Type, string Id, AgentRequest? Request, AgentResponse? Response, string? Reason, string? Message);

/// <summary>错误码与退出码（任务 200 4.5、4.6）。入口和 Pane 共用这张表。</summary>
internal static class AgentErrors
{
    public static readonly IReadOnlyDictionary<string, int> ExitCodes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["missing_command"] = 2, ["unknown_command"] = 2, ["missing_argument"] = 2, ["unknown_option"] = 2, ["invalid_argument"] = 2,
        ["conflicting_arguments"] = 2, ["stdin_unavailable"] = 2, ["command_missing"] = 2, ["part_required"] = 2,
        ["clip_not_found"] = 3, ["memo_not_found"] = 3, ["secret_not_found"] = 3, ["part_not_found"] = 3,
        ["capability_disabled"] = 4, ["module_disabled"] = 4, ["not_available"] = 4, ["history_unavailable"] = 4, ["clip_not_text"] = 4,
        ["image_not_local"] = 4, ["out_exists"] = 4, ["secret_exists"] = 4, ["value_too_short"] = 4, ["value_too_long"] = 4,
        ["permission_unsupported"] = 4, ["memo_busy"] = 4, ["memo_too_long"] = 4, ["response_too_large"] = 4, ["test_unsupported"] = 4,
        ["confirm_denied"] = 5, ["confirm_canceled"] = 5, ["confirm_timeout"] = 5,
        ["pane_start_failed"] = 6, ["pane_start_timeout"] = 6, ["pane_unreachable"] = 6, ["pane_elevated"] = 6, ["pane_no_response"] = 6, ["version_mismatch"] = 6,
        ["secret_unreadable"] = 7, ["storage_failed"] = 7, ["fetch_failed"] = 7, ["network_error"] = 7, ["internal_error"] = 7,
        ["secret_rejected"] = 1,
        ["command_not_executable"] = 126, ["command_not_found"] = 127,
        ["interrupted"] = 130,
    };

    public static int ExitCode(string code) => ExitCodes.TryGetValue(code, out int exit) ? exit : 7;

    /// <summary>
    /// 写错误 JSON：{"ok":false,"error":{"code","message","hint","details"}}，末尾带换行。hint 为 null 时不写。
    /// details 的值可以是 string、int、long、bool、null、字符串序列，或写出一个完整 JSON 值的 Action&lt;Utf8JsonWriter&gt;。
    /// </summary>
    public static string Json(string code, string message, string? hint, IReadOnlyList<KeyValuePair<string, object?>>? details, bool pretty) =>
        AgentJson.Object(pretty, w =>
        {
            w.WriteBoolean("ok", false);
            w.WriteStartObject("error");
            w.WriteString("code", code); w.WriteString("message", message);
            if (hint != null) w.WriteString("hint", hint);
            if (details is { Count: > 0 })
            {
                w.WriteStartObject("details");
                foreach (var (key, value) in details) { w.WritePropertyName(key); AgentJson.Value(w, value); }
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
}

internal static class AgentJson
{
    /// <summary>输出用的 JSON：默认紧凑单行，pretty 时缩进 2 格；中文不转义；末尾带换行。</summary>
    public static string Object(bool pretty, Action<Utf8JsonWriter> body)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = pretty, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, IndentSize = 2, NewLine = "\n" }))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + "\n";
    }

    public static void Value(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case bool b: w.WriteBooleanValue(b); break;
            case IEnumerable<string> list: w.WriteStartArray(); foreach (var item in list) w.WriteStringValue(item); w.WriteEndArray(); break;
            case Action<Utf8JsonWriter> write: write(w); break;   // 结构化的值（如 part_required 的 details.parts），自己写一个完整的 JSON 值
            default: w.WriteStringValue(value.ToString()); break;
        }
    }
}
