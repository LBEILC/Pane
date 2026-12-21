using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Pane.Contracts;

namespace Pane.Services.Agent;

/// <summary>
/// 调用记录对象与查询文案格式（任务 200 第八节）：给各命令处理复用，保证只留元数据、不记正文和明文。
/// </summary>
internal static class AgentCallFormat
{
    public const int MaxNoteTitleLength = 40;
    public const int MaxQueryLength = 100;

    /// <summary>剪贴板条目目标：普通为「类型 · 来源应用」，敏感条目附加 kind 和 hint。</summary>
    public static AgentCallTarget ClipTarget(string id, string typeLabel, string? app, string? sensitiveKind = null, string? sensitiveHint = null)
    {
        string baseLabel = string.IsNullOrWhiteSpace(app) ? SingleLine(typeLabel) : $"{SingleLine(typeLabel)} · {SingleLine(app)}";
        if (!string.IsNullOrWhiteSpace(sensitiveKind) || !string.IsNullOrWhiteSpace(sensitiveHint))
        {
            string detail = string.Join(' ', new[] { SingleLine(sensitiveKind), SingleLine(sensitiveHint) }.Where(s => s.Length > 0));
            if (detail.Length > 0) baseLabel = $"{baseLabel} ({detail})";
        }
        return new(AgentTargetKind.Clip, id, baseLabel);
    }

    /// <summary>备忘录目标：只记 id 和标题前 40 个字，不含正文。</summary>
    public static AgentCallTarget NoteTarget(string id, string? title) =>
        new(AgentTargetKind.Note, id, Truncate(SingleLine(title), MaxNoteTitleLength));

    /// <summary>密钥目标：只记 id 和名字，不含密钥值。</summary>
    public static AgentCallTarget SecretTarget(string id, string name) =>
        new(AgentTargetKind.Secret, id, SingleLine(name));

    /// <summary>search 的搜索词（前 100 个字）和筛选参数；都为空时返回 null。</summary>
    public static string? SearchQuery(string? query, IEnumerable<string>? filters = null)
    {
        var parts = new List<string>();
        string head = Truncate(SingleLine(query), MaxQueryLength);
        if (head.Length > 0) parts.Add(head);
        if (filters != null)
            foreach (var filter in filters)
            {
                string clean = SingleLine(filter);
                if (clean.Length > 0) parts.Add(clean);
            }
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    internal static string SingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool space = false;
        foreach (char c in text.Trim())
        {
            if (c is '\r' or '\n' or '\t')
            {
                if (!space) { sb.Append(' '); space = true; }
            }
            else
            {
                sb.Append(c);
                space = false;
            }
        }
        return sb.ToString();
    }

    internal static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        if (maxChars <= 0) return "";
        int length = maxChars;
        // 避免把 UTF-16 代理对从中间截断。
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }
}

/// <summary>
/// Agent 调用记录服务（任务 200 第八节、PANE-108）。
/// 存 &lt;数据目录&gt;\agent\calls.jsonl，每行一条紧凑 JSON 追加写；保留 90 天、最多 10000 条，
/// 启动时与每天一次原子压缩；能力停用时停止记录并释放内存、保留磁盘文件；只存本机，不同步、不导出、不算遥测。
/// </summary>
internal sealed class AgentCallLog : IAgentCallLog, IDisposable
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);
    public const int MaxEntries = 10000;
    public static readonly TimeSpan CompactionInterval = TimeSpan.FromDays(1);
    // 长期不重启时，自上次压缩后文件行数超出上限一定余量也顺带压缩一次，防止单日高频调用无限膨胀。
    const int CompactionSlack = 2000;

    static readonly Encoding Utf8Read = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly object gate = new();
    readonly TimeProvider clock;
    readonly List<AgentCall> entries = [];
    ITimer? timer;
    bool active;
    bool disposed;
    int diskLines;

    public AgentCallLog(string dataDirectory, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        FilePath = Path.Combine(dataDirectory, "agent", "calls.jsonl");
    }

    /// <summary>记录文件的绝对路径：&lt;数据目录&gt;\agent\calls.jsonl。</summary>
    public string FilePath { get; }
    string TempPath => FilePath + ".tmp";

    public event EventHandler? Changed;

    /// <summary>当前是否处于记录状态（Agent 能力启用时为 true）。</summary>
    public bool IsActive { get { lock (gate) return active; } }

    public int Count
    {
        get
        {
            lock (gate)
            {
                if (!active || entries.Count == 0) return 0;
                return entries.Count - FirstValidIndexLocked(clock.GetLocalNow() - Retention);
            }
        }
    }

    /// <summary>
    /// 启用调用记录：加载 calls.jsonl、跳过损坏行与过期行并按需立即压缩，开启每日定时压缩。
    /// 重复调用幂等；能力启动或从停用切到启用时调用。
    /// </summary>
    public void Start()
    {
        bool notify = false;
        lock (gate)
        {
            if (disposed || active) return;
            LoadAndCompactLocked();
            active = true;
            timer = clock.CreateTimer(OnCompactionTimer, null, CompactionInterval, CompactionInterval);
            notify = entries.Count > 0;
        }
        if (notify) RaiseChanged();
    }

    /// <summary>
    /// 停用调用记录：停止记录新请求、停止定时器并释放内存缓存，但保留磁盘上的 calls.jsonl。
    /// 重复调用幂等。
    /// </summary>
    public void Stop()
    {
        bool notify = false;
        ITimer? oldTimer = null;
        lock (gate)
        {
            if (!active) return;
            active = false;
            oldTimer = timer;
            timer = null;
            notify = entries.Count > 0;
            entries.Clear();
            diskLines = 0;
        }
        oldTimer?.Dispose();
        if (notify) RaiseChanged();
    }

    /// <summary>
    /// 订阅 AgentService.CallCompleted 的处理方法。在管道线程上并发调用，不能抛异常。
    /// 能力停用时的请求（Caller 为 null、服务未启用或结果是 capability_disabled）不记。
    /// </summary>
    public void Record(AgentConnection connection, string result, TimeSpan duration)
    {
        if (connection.Caller == null || string.IsNullOrEmpty(result) || result == "capability_disabled") return;
        AgentCall call = BuildCall(connection, result, duration);
        byte[] line = SerializeLine(call);
        bool recorded = false;
        lock (gate)
        {
            if (disposed || !active) return;
            InsertSortedLocked(call);
            TrimLocked(clock.GetLocalNow() - Retention);
            if (AppendLineLocked(line)) diskLines++;
            if (diskLines > MaxEntries + CompactionSlack)
            {
                RewriteLocked();
                diskLines = entries.Count;
            }
            recorded = true;
        }
        if (recorded) RaiseChanged();
    }

    public IReadOnlyList<AgentCall> Page(int max, DateTimeOffset? before = null)
    {
        if (max <= 0) return [];
        lock (gate)
        {
            if (!active || entries.Count == 0) return [];
            var cutoff = clock.GetLocalNow() - Retention;
            var result = new List<AgentCall>(Math.Min(max, entries.Count));
            for (int i = entries.Count - 1; i >= 0 && result.Count < max; i--)
            {
                var item = entries[i];
                if (item.At < cutoff) break;
                if (before.HasValue && item.At >= before.Value) continue;
                result.Add(item);
            }
            return result;
        }
    }

    public void Clear()
    {
        bool notify = false;
        lock (gate)
        {
            if (disposed) return;
            notify = entries.Count > 0 || File.Exists(FilePath);
            entries.Clear();
            diskLines = 0;
            TryDeleteFile(FilePath);
            TryDeleteFile(TempPath);
        }
        if (notify) RaiseChanged();
    }

    /// <summary>压缩掉超过 90 天或超过 10000 条的旧记录，并原子重写 calls.jsonl。</summary>
    public void Compact()
    {
        bool notify = false;
        lock (gate)
        {
            if (disposed || !active) return;
            int before = entries.Count;
            TrimLocked(clock.GetLocalNow() - Retention);
            bool countChanged = entries.Count != before;
            if (countChanged || diskLines != entries.Count || (entries.Count == 0 && File.Exists(FilePath)))
            {
                RewriteLocked();
                diskLines = entries.Count;
            }
            notify = countChanged;
        }
        if (notify) RaiseChanged();
    }

    public void Dispose()
    {
        ITimer? oldTimer = null;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            active = false;
            oldTimer = timer;
            timer = null;
            entries.Clear();
            diskLines = 0;
        }
        oldTimer?.Dispose();
    }

    // ---------------- 内部实现 ----------------

    void OnCompactionTimer(object? state)
    {
        try { Compact(); }
        catch (Exception error) { Trace.WriteLine(error); }
    }

    void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception error) { Trace.WriteLine(error); }
    }

    AgentCall BuildCall(AgentConnection connection, string result, TimeSpan duration)
    {
        string id = string.IsNullOrEmpty(connection.Request.Id) ? AgentWire.NewId() : connection.Request.Id;
        var at = connection.ReceivedAt ?? (duration > TimeSpan.Zero ? clock.GetLocalNow() - duration : clock.GetLocalNow());
        string? command = connection.Command;
        if (command == null)
        {
            var (resolved, _, unknown) = AgentCommands.Resolve(connection.Request.Argv);
            // 未知命令不落盘原始 argv[0]，防止误传密钥时泄露进调用记录。
            command = resolved?.Name ?? (unknown == null ? "" : "unknown");
        }
        int durationMs = (int)Math.Clamp(Math.Round(duration.TotalMilliseconds), 0, int.MaxValue);
        IReadOnlyList<string> caller = connection.Caller!.Chain is { Count: > 0 } chain ? [.. chain] : ["unknown"];
        string callerLabel = string.IsNullOrWhiteSpace(connection.Caller.Label) ? caller[0] : connection.Caller.Label;

        // 只有 secret run 记录子程序文件名，其他命令一律为 null；子进程参数不记录。
        string? program = null;
        if (command == "secret run")
        {
            string? rawProgram = connection.Program ?? connection.Request.Child?.Program;
            if (!string.IsNullOrWhiteSpace(rawProgram))
            {
                string fileName = Path.GetFileName(rawProgram.Trim());
                if (fileName.Length > 0) program = fileName;
            }
        }

        var targets = connection.Targets;
        int? count = connection.Count is >= 0 ? connection.Count : null;
        string? query = string.IsNullOrWhiteSpace(connection.Query) ? null : connection.Query;
        return new(id, at, command, result, durationMs, caller, callerLabel, targets, program, count, query);
    }

    void LoadAndCompactLocked()
    {
        entries.Clear();
        diskLines = 0;
        if (!File.Exists(FilePath)) return;

        var cutoff = clock.GetLocalNow() - Retention;
        bool needsRewrite = false;
        var loaded = new List<(AgentCall Call, int Order)>();
        int order = 0;

        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n') needsRewrite = true;
                stream.Seek(0, SeekOrigin.Begin);
            }
            using var reader = new StreamReader(stream, Utf8Read, detectEncodingFromByteOrderMarks: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) { needsRewrite = true; continue; }
                if (!TryParseLine(line, out var call)) { needsRewrite = true; continue; }
                if (call.At < cutoff) { needsRewrite = true; continue; }
                loaded.Add((call, order++));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
            return;
        }

        // 按 At 升序稳定排序（并发请求可能按完成顺序而非到达顺序落盘），超 10000 条保留最新的。
        loaded.Sort(static (a, b) =>
        {
            int cmp = a.Call.At.CompareTo(b.Call.At);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        int skip = loaded.Count > MaxEntries ? loaded.Count - MaxEntries : 0;
        if (skip > 0) needsRewrite = true;
        for (int i = skip; i < loaded.Count; i++) entries.Add(loaded[i].Call);

        if (needsRewrite) RewriteLocked();
        diskLines = entries.Count;
    }

    void InsertSortedLocked(AgentCall call)
    {
        if (entries.Count == 0 || call.At >= entries[^1].At)
        {
            entries.Add(call);
            return;
        }
        int i = entries.Count - 1;
        while (i > 0 && entries[i - 1].At > call.At) i--;
        entries.Insert(i, call);
    }

    void TrimLocked(DateTimeOffset cutoff)
    {
        int expired = FirstValidIndexLocked(cutoff);
        if (expired > 0) entries.RemoveRange(0, expired);
        if (entries.Count > MaxEntries) entries.RemoveRange(0, entries.Count - MaxEntries);
    }

    int FirstValidIndexLocked(DateTimeOffset cutoff)
    {
        int lo = 0, hi = entries.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (entries[mid].At < cutoff) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    bool AppendLineLocked(byte[] line)
    {
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        // 每次追加后立即关闭句柄，避免常驻写句柄挡住外部读取或测试清理目录；若碰上瞬时共享冲突短暂重试。
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using var stream = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                }
                stream.Seek(0, SeekOrigin.End);
                stream.Write(line);
                stream.Flush(false);
                return true;
            }
            catch (IOException) when (attempt < 3) { Thread.Sleep(5); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine(error);
                return false;
            }
        }
        return false;
    }

    void RewriteLocked()
    {
        if (entries.Count == 0)
        {
            TryDeleteFile(FilePath);
            TryDeleteFile(TempPath);
            return;
        }
        string? directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        try
        {
            using (var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var call in entries) stream.Write(SerializeLine(call));
                stream.Flush(true);
            }
            File.Move(TempPath, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error);
            TryDeleteFile(TempPath);
        }
    }

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
    }

    // ---------------- JSONL 编解码（无反射，NativeAOT 友好） ----------------

    internal static byte[] SerializeLine(AgentCall call)
    {
        var buffer = new MemoryStream(256);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("id", call.Id);
            w.WriteString("at", call.At.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("command", call.Command);
            w.WriteString("result", call.Result);
            w.WriteNumber("duration_ms", call.DurationMs);
            w.WriteStartArray("caller");
            foreach (var item in call.Caller) w.WriteStringValue(item);
            w.WriteEndArray();
            w.WriteString("caller_label", call.CallerLabel);
            if (call.Program != null) w.WriteString("program", call.Program);
            w.WriteStartArray("targets");
            foreach (var target in call.Targets)
            {
                w.WriteStartObject();
                w.WriteString("kind", target.Kind switch
                {
                    AgentTargetKind.Clip => "clip",
                    AgentTargetKind.Note => "note",
                    AgentTargetKind.Secret => "secret",
                    _ => "clip",
                });
                w.WriteString("id", target.Id);
                w.WriteString("label", target.Label);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (call.Count.HasValue) w.WriteNumber("count", call.Count.Value);
            if (call.Query != null) w.WriteString("query", call.Query);
            w.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    internal static bool TryParseLine(string line, out AgentCall call)
    {
        call = null!;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (!TryRequiredString(root, "id", nonEmpty: true, out var id)) return false;
            if (!TryRequiredString(root, "at", nonEmpty: true, out var atText) ||
                !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)) return false;
            if (!TryRequiredString(root, "command", nonEmpty: false, out var command)) return false;
            if (!TryRequiredString(root, "result", nonEmpty: true, out var result)) return false;
            if (!root.TryGetProperty("duration_ms", out var durationNode) || durationNode.ValueKind != JsonValueKind.Number ||
                !durationNode.TryGetInt32(out int durationMs) || durationMs < 0) return false;

            if (!root.TryGetProperty("caller", out var callerNode) || callerNode.ValueKind != JsonValueKind.Array) return false;
            var caller = new List<string>();
            foreach (var item in callerNode.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString())) return false;
                caller.Add(item.GetString()!);
            }
            if (caller.Count == 0) return false;

            if (!TryRequiredString(root, "caller_label", nonEmpty: true, out var callerLabel)) return false;

            if (!TryOptionalString(root, "program", out var program)) return false;
            if (!TryOptionalNonNegativeInt(root, "count", out var count)) return false;
            if (!TryOptionalString(root, "query", out var query)) return false;

            var targets = new List<AgentCallTarget>();
            if (root.TryGetProperty("targets", out var targetsNode) && targetsNode.ValueKind != JsonValueKind.Null)
            {
                if (targetsNode.ValueKind != JsonValueKind.Array) return false;
                foreach (var item in targetsNode.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) return false;
                    if (!TryRequiredString(item, "kind", nonEmpty: true, out var kindText) || !TryParseKind(kindText, out var kind)) return false;
                    if (!TryRequiredString(item, "id", nonEmpty: true, out var targetId)) return false;
                    if (!TryRequiredString(item, "label", nonEmpty: false, out var label)) return false;
                    targets.Add(new(kind, targetId, label));
                }
            }

            call = new(id, at, command, result, durationMs, caller, callerLabel, targets, program, count, query);
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    static bool TryRequiredString(JsonElement obj, string name, bool nonEmpty, out string value)
    {
        value = "";
        if (!obj.TryGetProperty(name, out var node) || node.ValueKind != JsonValueKind.String) return false;
        string? text = node.GetString();
        if (text == null || (nonEmpty && text.Length == 0)) return false;
        value = text;
        return true;
    }

    static bool TryOptionalString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var node) || node.ValueKind == JsonValueKind.Null) return true;
        if (node.ValueKind != JsonValueKind.String) return false;
        value = node.GetString();
        return true;
    }

    static bool TryOptionalNonNegativeInt(JsonElement obj, string name, out int? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var node) || node.ValueKind == JsonValueKind.Null) return true;
        if (node.ValueKind != JsonValueKind.Number || !node.TryGetInt32(out int parsed) || parsed < 0) return false;
        value = parsed;
        return true;
    }

    static bool TryParseKind(string text, out AgentTargetKind kind)
    {
        if (text.Equals("clip", StringComparison.OrdinalIgnoreCase)) { kind = AgentTargetKind.Clip; return true; }
        if (text.Equals("note", StringComparison.OrdinalIgnoreCase)) { kind = AgentTargetKind.Note; return true; }
        if (text.Equals("secret", StringComparison.OrdinalIgnoreCase)) { kind = AgentTargetKind.Secret; return true; }
        kind = default;
        return false;
    }
}
