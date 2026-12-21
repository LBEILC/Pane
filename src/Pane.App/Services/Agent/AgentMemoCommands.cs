using System.Globalization;
using System.Text;
using System.Text.Json;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Clipboard;
using Pane.Services.Launcher;
using Pane.Services.Memo;

namespace Pane.Services.Agent;

/// <summary>
/// memo list / memo search / memo read / memo add / memo append 命令处理（任务 200 5.3、6.7，PANE-105）。
/// </summary>
internal sealed class AgentMemoCommands
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;
    public const int MaxTagLength = 30;
    public static TimeSpan DefaultReadyTimeout => AgentMemoGate.ReadyTimeout;

    static readonly AgentArgSpec ListSpec = new(
        [],
        ["--limit", "--cursor"],
        ["--pinned"],
        ["--tag"]);

    static readonly AgentArgSpec SearchSpec = new(
        ["query"],
        ["--limit"],
        []);

    static readonly AgentArgSpec ReadSpec = new(
        ["id"],
        [],
        []);

    static readonly AgentArgSpec AddSpec = new(
        [],
        ["--text"],
        ["--stdin"],
        ["--tag"]);

    static readonly AgentArgSpec AppendSpec = new(
        ["id"],
        ["--text"],
        ["--stdin"]);

    readonly Func<CancellationToken, Task<AgentMemoAccess>> acquireNotes;
    readonly Func<bool> isSyncOn;
    readonly Func<bool> entropyDetection;
    readonly TimeProvider time;
    readonly TimeSpan readyTimeout;
    readonly Lazy<PinyinTable> pinyin = new(() => new());

    public AgentMemoCommands(
        Func<CancellationToken, Task<AgentMemoAccess>> acquireNotes,
        Func<bool> isSyncOn,
        Func<bool>? entropyDetection = null,
        TimeProvider? time = null,
        TimeSpan? readyTimeout = null)
    {
        this.acquireNotes = acquireNotes;
        this.isSyncOn = isSyncOn;
        this.entropyDetection = entropyDetection ?? (() => true);
        this.time = time ?? TimeProvider.System;
        this.readyTimeout = readyTimeout ?? DefaultReadyTimeout;
    }

    public void Register(AgentService service)
    {
        service.Provide(AgentCommands.MemoRead);
        service.Provide(AgentCommands.MemoWrite);
        service.Register("memo_list", ListAsync);
        service.Register("memo_search", SearchAsync);
        service.Register("memo_read", ReadAsync);
        service.Register("memo_add", AddAsync);
        service.Register("memo_append", AppendAsync);
    }

    // ---------------- memo list ----------------

    async Task<AgentOutcome> ListAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, ListSpec, out var args) is { } parseError) return parseError;
        if (!TryParseLimit(invocation, args, out int limit, out var limitError)) return limitError!;

        MemoCursor? cursor = null;
        if (args.Value("--cursor") is { } cursorRaw)
        {
            if (!TryDecodeCursor(cursorRaw, out var parsedCursor))
                return Invalid(invocation, "--cursor", Strings.Agent_Invalid_Cursor);
            cursor = parsedCursor;
        }

        if (!TryParseTags(invocation, args, checkLength: false, out var tags, out var tagError)) return tagError!;
        bool pinnedOnly = args.Has("--pinned");

        var (notes, waitError) = await WaitForNotesAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        // 顺序同备忘录窗口：固定在前，再按修改时间从新到旧；同一毫秒以 Id 决胜保证翻页稳定。
        IEnumerable<Note> ordered = notes!.All
            .OrderByDescending(n => n.Pinned)
            .ThenByDescending(n => n.Modified.UtcTicks)
            .ThenBy(n => n.Id, StringComparer.Ordinal);

        if (pinnedOnly) ordered = ordered.Where(n => n.Pinned);
        if (tags.Count > 0)
            ordered = ordered.Where(n => tags.All(t => n.Tags.Any(nt => string.Equals(nt, t, StringComparison.OrdinalIgnoreCase))));
        if (cursor is { } c)
            ordered = ordered.Where(n => IsAfterCursor(n, c));

        var taken = ordered.Take(limit + 1).ToList();
        bool hasMore = taken.Count > limit;
        if (hasMore) taken.RemoveAt(limit);

        bool entropy = entropyDetection();
        var items = new List<(Note Note, string MaskedTitle, bool HasSensitive)>(taken.Count);
        foreach (var note in taken)
        {
            var parts = EvaluateParts(note.Text, entropy);
            string masked = MaskText(note.Text, parts);
            items.Add((note, TitleOf(masked), parts.Count > 0));
        }

        invocation.SetCount(items.Count);
        string? nextCursor = hasMore && items.Count > 0 ? EncodeCursor(items[^1].Note) : null;
        return invocation.Ok(w =>
        {
            w.WriteStartArray("items");
            foreach (var item in items)
            {
                w.WriteStartObject();
                WriteMemoFields(w, item.Note, item.MaskedTitle, item.HasSensitive);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (nextCursor == null) w.WriteNull("next_cursor");
            else w.WriteString("next_cursor", nextCursor);
        });
    }

    // ---------------- memo search ----------------

    async Task<AgentOutcome> SearchAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, SearchSpec, out var args) is { } parseError) return parseError;
        string query = args.Positionals[0];
        if (string.IsNullOrWhiteSpace(query))
            return invocation.Fail("missing_argument", [new("argument", "query")], "query");
        if (!TryParseLimit(invocation, args, out int limit, out var limitError)) return limitError!;

        invocation.SetQuery(AgentCallFormat.SearchQuery(query, null));

        var (notes, waitError) = await WaitForNotesAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        // 取足量候选，防止前排被敏感复核丢弃后挤占实际命中名额。
        int candidateMax = Math.Max(notes!.All.Count, limit);
        var candidates = notes.Search(query, candidateMax);

        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool hasTagPrefix = words.Any(w => w.StartsWith('#'));
        string textQuery = hasTagPrefix
            ? string.Join(' ', words.Where(w => !w.StartsWith('#')))
            : query;

        bool entropy = entropyDetection();
        var results = new List<(Note Note, string MaskedTitle, bool HasSensitive, string Snippet)>();
        foreach (var match in candidates)
        {
            if (results.Count >= limit) break;
            var note = match.Note;
            var parts = EvaluateParts(note.Text, entropy);
            string masked = MaskText(note.Text, parts);
            string maskedTitle = TitleOf(masked);

            if (textQuery.Length == 0)
            {
                // 纯 #标签 搜索：不涉及正文关键字命中，snippet 从遮罩后正文截取。
                results.Add((note, maskedTitle, parts.Count > 0, SliceSafe(masked, 0, 80)));
                continue;
            }

            if (parts.Count == 0)
            {
                results.Add((note, maskedTitle, false, match.Snippet));
                continue;
            }

            // 有敏感片段：在剔除敏感片段后的文本上复核（不命中 key 明文，也不误命中 [sensitive:...] 占位符里的 hint/kind）。
            if (!TryVerifyAndBuildSnippet(note.Text, parts, masked, match.TitleHighlights != null, textQuery, out string snippet))
                continue;

            results.Add((note, maskedTitle, true, snippet));
        }

        invocation.SetCount(results.Count);
        return invocation.Ok(w =>
        {
            w.WriteStartArray("items");
            foreach (var item in results)
            {
                w.WriteStartObject();
                WriteMemoFields(w, item.Note, item.MaskedTitle, item.HasSensitive);
                w.WriteString("snippet", item.Snippet);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    // ---------------- memo read ----------------

    async Task<AgentOutcome> ReadAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, ReadSpec, out var args) is { } parseError) return parseError;
        string id = args.Positionals[0];
        if (string.IsNullOrWhiteSpace(id))
            return invocation.Fail("missing_argument", [new("argument", "id")], "id");

        var (notes, waitError) = await WaitForNotesAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        var note = FindNote(notes!, id);
        if (note == null)
            return invocation.Fail("memo_not_found", [new("id", id)], id);

        var parts = EvaluateParts(note.Text, entropyDetection());
        string masked = MaskText(note.Text, parts);
        string maskedTitle = TitleOf(masked);
        invocation.AddTarget(AgentCallFormat.NoteTarget(note.Id, maskedTitle));

        return invocation.Ok(w =>
        {
            WriteMemoFields(w, note, maskedTitle, parts.Count > 0);
            w.WriteString("text", masked);
            WriteParts(w, parts);
        });
    }

    // ---------------- memo add ----------------

    async Task<AgentOutcome> AddAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, AddSpec, out var args) is { } parseError) return parseError;
        if (!TryReadInputText(invocation, args, out string text, out var textError)) return textError!;
        if (!TryParseTags(invocation, args, checkLength: true, out var tags, out var tagError)) return tagError!;

        var (notes, waitError) = await WaitForNotesAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        Note note;
        Task? persisted = null;
        try
        {
            if (notes is NoteStore real)
                note = real.AddAndTrack(text, tags, out persisted);
            else
                note = tags.Count > 0 ? notes!.Add(text, tags) : notes!.Add(text);

            if (persisted != null)
                await persisted.WaitAsync(token).ConfigureAwait(false);
        }
        catch (NoteTooLongException)
        {
            return invocation.Fail("memo_too_long");
        }
        catch (ArgumentException)
        {
            return invocation.Fail("memo_too_long");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return invocation.Fail("storage_failed", null, ex.Message);
        }

        var parts = EvaluateParts(note.Text, entropyDetection());
        string maskedTitle = TitleOf(MaskText(note.Text, parts));
        invocation.AddTarget(AgentCallFormat.NoteTarget(note.Id, maskedTitle));
        string sync = isSyncOn() ? "on" : "off";

        return invocation.Ok(w =>
        {
            WriteMemoFields(w, note, maskedTitle, parts.Count > 0);
            w.WriteString("sync", sync);
        });
    }

    // ---------------- memo append ----------------

    async Task<AgentOutcome> AppendAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, AppendSpec, out var args) is { } parseError) return parseError;
        string id = args.Positionals[0];
        if (string.IsNullOrWhiteSpace(id))
            return invocation.Fail("missing_argument", [new("argument", "id")], "id");
        if (!TryReadInputText(invocation, args, out string text, out var textError)) return textError!;

        var (notes, waitError) = await WaitForNotesAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        Note? note;
        Task? persisted = null;
        try
        {
            if (notes is NoteStore real)
                note = real.AppendAndTrack(id, text, out persisted);
            else
                note = notes!.Append(id, text);

            if (note == null)
                return invocation.Fail("memo_not_found", [new("id", id)], id);

            if (persisted != null)
                await persisted.WaitAsync(token).ConfigureAwait(false);
        }
        catch (NoteBusyException)
        {
            return invocation.Fail("memo_busy", [new("id", id)]);
        }
        catch (NoteTooLongException)
        {
            return invocation.Fail("memo_too_long");
        }
        catch (ArgumentException)
        {
            return invocation.Fail("memo_too_long");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return invocation.Fail("storage_failed", null, ex.Message);
        }

        var parts = EvaluateParts(note.Text, entropyDetection());
        string maskedTitle = TitleOf(MaskText(note.Text, parts));
        invocation.AddTarget(AgentCallFormat.NoteTarget(note.Id, maskedTitle));
        string sync = isSyncOn() ? "on" : "off";

        return invocation.Ok(w =>
        {
            WriteMemoFields(w, note, maskedTitle, parts.Count > 0);
            w.WriteString("sync", sync);
        });
    }

    // ---------------- 敏感识别、遮罩与搜索复核（任务 200 6.7） ----------------

    internal static IReadOnlyList<SensitivePart> EvaluateParts(string text, bool entropyDetection)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var sens = SensitiveDetector.Evaluate(ClipKind.Text, text, ClipSourceMarkers.None, null, entropyDetection);
        return sens.Sensitive ? sens.Parts : [];
    }

    /// <summary>把正文里识别出的敏感片段替换为 [sensitive:编号 kind hint]（6.7）。</summary>
    internal static string MaskText(string text, IReadOnlyList<SensitivePart> parts)
    {
        if (parts.Count == 0 || string.IsNullOrEmpty(text)) return text;
        var sb = new StringBuilder(text.Length + parts.Count * 24);
        int cursor = 0;
        foreach (var part in parts)
        {
            if (part.Start < cursor || part.Start + part.Length > text.Length) continue;
            if (part.Start > cursor) sb.Append(text, cursor, part.Start - cursor);
            sb.Append("[sensitive:")
              .Append(part.Index.ToString(CultureInfo.InvariantCulture))
              .Append(' ')
              .Append(part.Kind)
              .Append(' ')
              .Append(part.Hint)
              .Append(']');
            cursor = part.Start + part.Length;
        }
        if (cursor < text.Length) sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    internal static string TitleOf(string text)
    {
        int end = text.IndexOf('\n');
        return (end < 0 ? text : text[..end]).TrimStart('#').Trim();
    }

    bool TryVerifyAndBuildSnippet(
        string original,
        IReadOnlyList<SensitivePart> parts,
        string masked,
        bool candidateTitleMatched,
        string textQuery,
        out string snippet)
    {
        snippet = "";

        // 构造非敏感正文（每个敏感片段压成一个 \0 分隔符，既阻断跨片段拼接假命中，又避免命中 [sensitive:...] 里的 hint/kind），
        // 同时记录每个非敏感段在 cleanText 与 masked 中的起始偏移以便精准定位 snippet。
        var cleanBuilder = new StringBuilder(original.Length);
        var segments = new List<(int CleanStart, int MaskedStart, int Length)>(parts.Count + 1);
        int origPos = 0, maskedPos = 0;
        foreach (var part in parts)
        {
            if (part.Start < origPos || part.Start + part.Length > original.Length) continue;
            int plainLen = part.Start - origPos;
            if (plainLen > 0)
            {
                segments.Add((cleanBuilder.Length, maskedPos, plainLen));
                cleanBuilder.Append(original, origPos, plainLen);
                maskedPos += plainLen;
            }
            cleanBuilder.Append('\0');
            string placeholder = $"[sensitive:{part.Index.ToString(CultureInfo.InvariantCulture)} {part.Kind} {part.Hint}]";
            maskedPos += placeholder.Length;
            origPos = part.Start + part.Length;
        }
        if (origPos < original.Length)
        {
            int tailLen = original.Length - origPos;
            segments.Add((cleanBuilder.Length, maskedPos, tailLen));
            cleanBuilder.Append(original, origPos, tailLen);
        }
        string cleanText = cleanBuilder.ToString();

        // 标题复核：标题行不含敏感片段时直接信任 INoteStore.Search 的拼音结果；含敏感片段时在剔除片段后的标题上用拼音复核。
        int firstNewline = original.IndexOf('\n');
        int titleEnd = firstNewline < 0 ? original.Length : firstNewline;
        bool titleHasSensitive = parts.Any(p => p.Start < titleEnd);
        bool titleHit;
        if (!titleHasSensitive)
        {
            titleHit = candidateTitleMatched;
        }
        else
        {
            string cleanTitle = TitleOf(cleanText).Replace('\0', ' ');
            titleHit = pinyin.Value.Create(cleanTitle).Match(textQuery) != null;
        }

        int cleanBodyHit = cleanText.IndexOf(textQuery, StringComparison.OrdinalIgnoreCase);
        if (!titleHit && cleanBodyHit < 0) return false;

        if (titleHit)
        {
            snippet = SliceSafe(masked, 0, 80);
            return true;
        }

        // 把非敏感正文里的命中偏移映射回遮罩正文，前后各取 40 个字符。
        int maskedHit = 0;
        foreach (var seg in segments)
        {
            if (cleanBodyHit >= seg.CleanStart && cleanBodyHit < seg.CleanStart + seg.Length)
            {
                maskedHit = seg.MaskedStart + (cleanBodyHit - seg.CleanStart);
                break;
            }
        }
        int start = Math.Max(0, maskedHit - 40);
        int end = Math.Min(masked.Length, maskedHit + textQuery.Length + 40);
        snippet = SliceSafe(masked, start, end - start);
        return true;
    }

    // ---------------- 就绪等待与参数解析 ----------------

    async Task<(INoteStore? Notes, AgentOutcome? Error)> WaitForNotesAsync(AgentInvocation invocation, CancellationToken token)
    {
        using var limit = new CancellationTokenSource(readyTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        AgentMemoAccess access;
        try
        {
            access = await acquireNotes(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (null, invocation.Fail("storage_failed", null, Strings.Agent_Memo_Unavailable));
        }

        if (access.ModuleDisabled)
            return (null, invocation.Fail("module_disabled", [new("module", ModuleIds.Memo)], Strings.Memo_Title));
        if (access.Notes == null)
            return (null, invocation.Fail("storage_failed", null, Strings.Agent_Memo_Unavailable));
        return (access.Notes, null);
    }

    static bool TryReadInputText(AgentInvocation invocation, AgentArgs args, out string text, out AgentOutcome? error)
    {
        text = "";
        error = null;
        string? textArg = args.Value("--text");
        bool useStdin = args.Has("--stdin");

        if (textArg != null && useStdin)
        {
            error = invocation.Fail("conflicting_arguments", [new("a", "--text"), new("b", "--stdin")], "--text", "--stdin");
            return false;
        }
        if (textArg == null && !useStdin)
        {
            error = invocation.Fail("missing_argument", [new("argument", "--text")], "--text");
            return false;
        }

        string raw;
        if (useStdin)
        {
            if (string.IsNullOrEmpty(invocation.Request.Stdin))
            {
                error = invocation.Fail("stdin_unavailable");
                return false;
            }
            raw = invocation.Request.Stdin;
        }
        else
        {
            raw = textArg!;
        }

        string normalized = NoteStore.NormalizeLineEndings(raw);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = Invalid(invocation, useStdin ? "--stdin" : "--text", Strings.Agent_Invalid_Empty);
            return false;
        }
        if (normalized.Length > NoteStore.MaxTextLength)
        {
            error = invocation.Fail("memo_too_long");
            return false;
        }

        text = normalized;
        return true;
    }

    static bool TryParseLimit(AgentInvocation invocation, AgentArgs args, out int limit, out AgentOutcome? error)
    {
        limit = DefaultLimit;
        error = null;
        if (args.Value("--limit") is not { } raw) return true;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MaxLimit)
        {
            error = Invalid(invocation, "--limit", Strings.Agent_Invalid_Limit);
            return false;
        }
        return true;
    }

    static bool TryParseTags(AgentInvocation invocation, AgentArgs args, bool checkLength, out List<string> tags, out AgentOutcome? error)
    {
        tags = [];
        error = null;
        if (!args.Values.TryGetValue("--tag", out var rawTags)) return true;
        foreach (var rawTag in rawTags)
        {
            string trimmed = rawTag.Trim();
            if (trimmed.Length == 0)
            {
                error = Invalid(invocation, "--tag", Strings.Agent_Invalid_Empty);
                return false;
            }
            if (checkLength && trimmed.Length > MaxTagLength)
            {
                error = Invalid(invocation, "--tag", Strings.Agent_Invalid_MemoTag);
                return false;
            }
            tags.Add(trimmed);
        }
        return true;
    }

    static Note? FindNote(INoteStore store, string id) =>
        store is NoteStore real ? real.Find(id) : store.All.FirstOrDefault(n => n.Id == id);

    // ---------------- 输出与游标 ----------------

    void WriteMemoFields(Utf8JsonWriter w, Note note, string maskedTitle, bool hasSensitive)
    {
        w.WriteString("id", note.Id);
        w.WriteString("title", maskedTitle);
        w.WriteBoolean("pinned", note.Pinned);
        w.WriteStartArray("tags");
        for (int i = 0; i < note.Tags.Count; i++) w.WriteStringValue(note.Tags[i]);
        w.WriteEndArray();
        w.WriteString("created_at", FormatTime(note.Created));
        w.WriteString("modified_at", FormatTime(note.Modified));
        if (note.From == null) w.WriteNull("from");
        else w.WriteString("from", note.From);
        w.WriteNumber("chars", note.Text.Length);
        w.WriteBoolean("has_sensitive", hasSensitive);
    }

    static void WriteParts(Utf8JsonWriter w, IReadOnlyList<SensitivePart> parts)
    {
        w.WriteStartArray("parts");
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            w.WriteStartObject();
            w.WriteNumber("part", p.Index);
            w.WriteString("kind", p.Kind);
            w.WriteString("hint", p.Hint);
            if (p.Label == null) w.WriteNull("label");
            else w.WriteString("label", p.Label);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    string FormatTime(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, time.LocalTimeZone).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    internal readonly record struct MemoCursor(bool Pinned, long ModifiedUtcTicks, string Id);

    internal static string EncodeCursor(Note note) => EncodeCursor(note.Pinned, note.Modified, note.Id);

    internal static string EncodeCursor(bool pinned, DateTimeOffset modified, string id)
    {
        string raw = (pinned ? "1" : "0") + "|" + modified.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "|" + id;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool TryDecodeCursor(string value, out MemoCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) return false;
        try
        {
            string padded = value.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod == 1) return false;
            if (mod > 0) padded += new string('=', 4 - mod);
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            int sep1 = decoded.IndexOf('|');
            if (sep1 != 1) return false;
            bool pinned;
            if (decoded[0] == '1') pinned = true;
            else if (decoded[0] == '0') pinned = false;
            else return false;
            int sep2 = decoded.IndexOf('|', sep1 + 1);
            if (sep2 <= sep1 + 1 || sep2 == decoded.Length - 1) return false;
            if (!DateTimeOffset.TryParseExact(decoded.AsSpan(sep1 + 1, sep2 - sep1 - 1), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                return false;
            string id = decoded[(sep2 + 1)..];
            if (string.IsNullOrWhiteSpace(id)) return false;
            cursor = new MemoCursor(pinned, dt.UtcTicks, id);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    static bool IsAfterCursor(Note note, MemoCursor cursor)
    {
        if (cursor.Pinned != note.Pinned) return cursor.Pinned && !note.Pinned;
        long ticks = note.Modified.UtcTicks;
        if (ticks != cursor.ModifiedUtcTicks) return ticks < cursor.ModifiedUtcTicks;
        return string.CompareOrdinal(note.Id, cursor.Id) > 0;
    }

    static string SliceSafe(string value, int start, int length)
    {
        if (length <= 0 || start >= value.Length) return "";
        if (start > 0 && char.IsLowSurrogate(value[start])) { start++; length--; }
        if (length <= 0 || start >= value.Length) return "";
        int end = Math.Min(value.Length, start + length);
        if (end > start && end < value.Length && char.IsHighSurrogate(value[end - 1])) end--;
        return end <= start ? "" : value[start..end];
    }

    static AgentOutcome Invalid(AgentInvocation invocation, string argument, string reason) =>
        invocation.Fail("invalid_argument", [new("argument", argument)], argument, reason);
}
