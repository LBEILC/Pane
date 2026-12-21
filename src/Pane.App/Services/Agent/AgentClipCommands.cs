using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>等待剪贴板服务就绪的结果。ModuleDisabled = 剪贴板能力已停用；Clipboard = null 且非停用表示超时或加载失败。</summary>
internal readonly record struct AgentClipboardAccess(IAgentClipboard? Clipboard, bool ModuleDisabled);

/// <summary>
/// clip list / clip search / clip read 命令处理（任务 200 5.2、PANE-104）。
/// </summary>
internal sealed partial class AgentClipCommands
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;
    public const int DefaultMaxChars = 200_000;
    public const int PreviewChars = 200;
    public const int QueryLogMaxChars = 100;
    public static TimeSpan DefaultReadyTimeout => AgentClipboardGate.ReadyTimeout;

    static readonly AgentArgSpec ListSpec = new(
        [],
        ["--type", "--app", "--since", "--until", "--limit", "--cursor"],
        ["--pinned"],
        ["--tag"]);

    static readonly AgentArgSpec SearchSpec = new(
        ["query"],
        ["--type", "--app", "--since", "--until", "--limit", "--cursor"],
        ["--pinned"],
        ["--tag"]);

    static readonly AgentArgSpec ReadSpec = new(
        ["id"],
        ["--max-chars", "--start", "--out"],
        ["--overwrite", "--fetch", "--thumbnail"]);

    readonly Func<CancellationToken, Task<AgentClipboardAccess>> acquireClipboard;
    readonly AgentImageCache imageCache;
    readonly TimeProvider time;
    readonly TimeSpan readyTimeout;

    public AgentClipCommands(
        Func<CancellationToken, Task<AgentClipboardAccess>> acquireClipboard,
        AgentImageCache imageCache,
        TimeProvider? time = null,
        TimeSpan? readyTimeout = null)
    {
        this.acquireClipboard = acquireClipboard;
        this.imageCache = imageCache;
        this.time = time ?? TimeProvider.System;
        this.readyTimeout = readyTimeout ?? DefaultReadyTimeout;
    }

    public void Register(AgentService service)
    {
        service.Provide(AgentCommands.ClipboardRead);
        service.Register("clip_list", ListAsync);
        service.Register("clip_search", SearchAsync);
        service.Register("clip_read", ReadAsync);
    }

    async Task<AgentOutcome> ListAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, ListSpec, out var args) is { } parseError) return parseError;
        if (!TryBuildFilter(invocation, args, query: null, out var filter, out var filterError)) return filterError!;

        var (clipboard, waitError) = await WaitForClipboardAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        var page = clipboard!.Query(filter!);
        invocation.SetCount(page.Items.Count);
        string? nextCursor = page.HasMore && page.Items.Count > 0
            ? EncodeCursor(page.Items[^1].CopiedAt, page.Items[^1].Id)
            : null;
        return invocation.Ok(w => WritePage(w, page.Items, nextCursor));
    }

    async Task<AgentOutcome> SearchAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, SearchSpec, out var args) is { } parseError) return parseError;
        string query = args.Positionals[0];
        if (string.IsNullOrWhiteSpace(query))
            return invocation.Fail("missing_argument", [new("argument", "query")], "query");
        if (!TryBuildFilter(invocation, args, query, out var filter, out var filterError)) return filterError!;

        // 调用记录（第八节）：记录 search 的搜索词（前 100 字）和筛选参数。
        invocation.SetQuery(FormatSearchLogQuery(query, args));

        var (clipboard, waitError) = await WaitForClipboardAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        var page = clipboard!.Query(filter!);
        invocation.SetCount(page.Items.Count);
        string? nextCursor = page.HasMore && page.Items.Count > 0
            ? EncodeCursor(page.Items[^1].CopiedAt, page.Items[^1].Id)
            : null;
        return invocation.Ok(w => WritePage(w, page.Items, nextCursor));
    }

    async Task<AgentOutcome> ReadAsync(AgentInvocation invocation, CancellationToken token)
    {
        if (AgentArgs.Parse(invocation, ReadSpec, out var args) is { } parseError) return parseError;
        string id = args.Positionals[0];
        if (string.IsNullOrWhiteSpace(id))
            return invocation.Fail("missing_argument", [new("argument", "id")], "id");

        int maxChars = DefaultMaxChars;
        if (args.Value("--max-chars") is { } maxCharsRaw)
        {
            if (!int.TryParse(maxCharsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxChars) || maxChars < 1)
                return Invalid(invocation, "--max-chars", Strings.Agent_Invalid_PositiveInt);
        }

        int start = 0;
        if (args.Value("--start") is { } startRaw)
        {
            if (!int.TryParse(startRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0)
                return Invalid(invocation, "--start", Strings.Agent_Invalid_NonNegativeInt);
        }

        bool fetch = args.Has("--fetch");
        bool thumbnail = args.Has("--thumbnail");
        if (fetch && thumbnail)
            return invocation.Fail("conflicting_arguments", [new("a", "--fetch"), new("b", "--thumbnail")], "--fetch", "--thumbnail");

        bool overwrite = args.Has("--overwrite");
        string? outArg = args.Value("--out");
        string? resolvedOut = null;
        if (outArg != null)
        {
            if (!TryResolveOutPath(outArg, invocation.Request.Cwd, out resolvedOut, out string? pathReason))
                return Invalid(invocation, "--out", pathReason!);
        }

        var (clipboard, waitError) = await WaitForClipboardAsync(invocation, token).ConfigureAwait(false);
        if (waitError != null) return waitError;

        var entry = clipboard!.GetEvaluated(id);
        if (entry == null)
            return invocation.Fail("clip_not_found", [new("id", id)], id);

        // 调用记录（第八节）：剪贴板条目 id +「类型 · 来源应用」（敏感的加 kind 和 hint）。
        invocation.AddTarget(BuildClipTarget(entry));

        // 敏感条目：只返回元数据形状，加 content_withheld:true，退出码 0（任务 200 5.2）。
        if (entry.Sensitivity is { Sensitive: true })
        {
            return invocation.Ok(w => WriteEntryFields(w, entry, isRead: true));
        }

        if (entry.Kind != ClipKind.Image)
        {
            if (resolvedOut != null) return Invalid(invocation, "--out", Strings.Agent_Invalid_ImageOnlyOption);
            if (fetch) return Invalid(invocation, "--fetch", Strings.Agent_Invalid_ImageOnlyOption);
            if (thumbnail) return Invalid(invocation, "--thumbnail", Strings.Agent_Invalid_ImageOnlyOption);
            if (overwrite) return Invalid(invocation, "--overwrite", Strings.Agent_Invalid_ImageOnlyOption);

            if (entry.Kind == ClipKind.Files)
            {
                return invocation.Ok(w =>
                {
                    WriteEntryFields(w, entry, isRead: true);
                    WriteRemoteFiles(w, entry);
                });
            }

            // 文字类（text / code / link / color）：富文本只给纯文字，支持 --start / --max-chars 续读。
            string full = entry.Text ?? "";
            string slice;
            bool truncated;
            if (start >= full.Length)
            {
                slice = "";
                truncated = false;
            }
            else
            {
                int remaining = full.Length - start;
                truncated = remaining > maxChars;
                int take = truncated ? maxChars : remaining;
                slice = full.Substring(start, take);
            }

            return invocation.Ok(w =>
            {
                WriteEntryFields(w, entry, isRead: true);
                w.WriteString("text", slice);
                if (truncated) w.WriteBoolean("truncated", true);
            });
        }

        // 图片条目（任务 200 5.2）。
        // 提前检查 --out 目标存在性，避免 --fetch 消耗流量后才发现目标文件已存在。
        if (resolvedOut != null && !overwrite && File.Exists(resolvedOut))
            return invocation.Fail("out_exists", [new("path", resolvedOut)]);

        string? sourcePath;
        if (thumbnail)
        {
            sourcePath = entry.Thumbnail?.Path;
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
                return invocation.Fail("fetch_failed", [new("id", entry.Id)], Strings.Clipboard_ImageMissing);
        }
        else
        {
            sourcePath = entry.ContentPath;
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
            {
                if (!fetch)
                {
                    if (entry.Original != ClipOriginal.Local || entry.SourceDevice != null)
                        return invocation.Fail("image_not_local", [new("id", entry.Id)]);
                    return invocation.Fail("storage_failed", [new("id", entry.Id)], Strings.Clipboard_ImageMissing);
                }

                var fetched = await clipboard.FetchOriginalAsync(entry.Id, token).ConfigureAwait(false);
                if (!fetched.Ok)
                {
                    if (fetched.Entry == null && fetched.Reason == null)
                        return invocation.Fail("clip_not_found", [new("id", entry.Id)], entry.Id);
                    return invocation.Fail("fetch_failed", [new("id", entry.Id)], fetched.Reason ?? Strings.Clipboard_ImageMissing);
                }
                entry = fetched.Entry!;
                sourcePath = entry.ContentPath;
                if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
                    return invocation.Fail("fetch_failed", [new("id", entry.Id)], Strings.Clipboard_ImageMissing);
            }
        }

        if (resolvedOut != null)
        {
            if (Path.GetFullPath(sourcePath).Equals(resolvedOut, StringComparison.OrdinalIgnoreCase))
                return Invalid(invocation, "--out", Strings.Agent_Invalid_Path);

            long writtenBytes;
            try
            {
                writtenBytes = CopyToOut(sourcePath, resolvedOut, overwrite);
            }
            catch (OutExistsException)
            {
                return invocation.Fail("out_exists", [new("path", resolvedOut)]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return invocation.Fail("storage_failed", null, ex.Message);
            }

            return invocation.Ok(w =>
            {
                WriteEntryFields(w, entry, isRead: true);
                w.WriteNumber("bytes", writtenBytes);
                w.WriteString("path", resolvedOut);
                if (thumbnail) w.WriteBoolean("thumbnail", true);
            });
        }

        AgentCachedImage cached;
        try
        {
            cached = imageCache.GetOrCopy(entry.Id, thumbnail, sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return invocation.Fail("storage_failed", null, ex.Message);
        }

        return invocation.Ok(w =>
        {
            WriteEntryFields(w, entry, isRead: true);
            w.WriteNumber("bytes", cached.Bytes);
            w.WriteString("path", cached.Path);
            w.WriteString("expires_at", FormatTime(cached.ExpiresAt));
            if (thumbnail) w.WriteBoolean("thumbnail", true);
        });
    }

    async Task<(IAgentClipboard? Clipboard, AgentOutcome? Error)> WaitForClipboardAsync(AgentInvocation invocation, CancellationToken token)
    {
        using var limit = new CancellationTokenSource(readyTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
        AgentClipboardAccess access;
        try
        {
            access = await acquireClipboard(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (null, invocation.Fail("history_unavailable"));
        }

        if (access.ModuleDisabled)
            return (null, invocation.Fail("module_disabled", [new("module", ModuleIds.Clipboard)], Strings.Common_Clipboard));
        if (access.Clipboard == null)
            return (null, invocation.Fail("history_unavailable"));
        return (access.Clipboard, null);
    }

    bool TryBuildFilter(AgentInvocation invocation, AgentArgs args, string? query, out AgentClipFilter? filter, out AgentOutcome? error)
    {
        filter = null;
        error = null;

        AgentClipTypeFilter? typeFilter = null;
        if (args.Value("--type") is { } typeRaw)
        {
            if (!TryParseType(typeRaw, out var parsedType))
            {
                error = Invalid(invocation, "--type", Strings.Agent_Invalid_ClipType);
                return false;
            }
            typeFilter = parsedType;
        }

        string? appPrefix = args.Value("--app");
        if (appPrefix != null && string.IsNullOrWhiteSpace(appPrefix))
        {
            error = Invalid(invocation, "--app", Strings.Agent_Invalid_Empty);
            return false;
        }

        var now = time.GetUtcNow();
        DateTimeOffset? since = null;
        if (args.Value("--since") is { } sinceRaw)
        {
            if (!TryParseTime(sinceRaw, now, isUntil: false, out var parsedSince, out _))
            {
                error = Invalid(invocation, "--since", Strings.Agent_Invalid_Time);
                return false;
            }
            since = parsedSince;
        }

        DateTimeOffset? until = null;
        bool untilExclusive = false;
        if (args.Value("--until") is { } untilRaw)
        {
            if (!TryParseTime(untilRaw, now, isUntil: true, out var parsedUntil, out untilExclusive))
            {
                error = Invalid(invocation, "--until", Strings.Agent_Invalid_Time);
                return false;
            }
            until = parsedUntil;
        }

        int limit = DefaultLimit;
        if (args.Value("--limit") is { } limitRaw)
        {
            if (!int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MaxLimit)
            {
                error = Invalid(invocation, "--limit", Strings.Agent_Invalid_Limit);
                return false;
            }
        }

        AgentClipCursor? cursor = null;
        if (args.Value("--cursor") is { } cursorRaw)
        {
            if (!TryDecodeCursor(cursorRaw, out var parsedCursor))
            {
                error = Invalid(invocation, "--cursor", Strings.Agent_Invalid_Cursor);
                return false;
            }
            cursor = parsedCursor;
        }

        List<string> tags = [];
        if (args.Values.TryGetValue("--tag", out var tagValues))
        {
            foreach (var rawTag in tagValues)
            {
                string trimmed = rawTag.Trim();
                if (trimmed.Length == 0)
                {
                    error = Invalid(invocation, "--tag", Strings.Agent_Invalid_Empty);
                    return false;
                }
                tags.Add(trimmed);
            }
        }

        filter = new AgentClipFilter(typeFilter, appPrefix, since, until, untilExclusive, args.Has("--pinned"), tags, cursor, limit, query);
        return true;
    }

    void WritePage(Utf8JsonWriter w, IReadOnlyList<ClipEntry> items, string? nextCursor)
    {
        w.WriteStartArray("items");
        for (int i = 0; i < items.Count; i++)
        {
            w.WriteStartObject();
            WriteEntryFields(w, items[i], isRead: false);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (nextCursor == null) w.WriteNull("next_cursor");
        else w.WriteString("next_cursor", nextCursor);
    }

    void WriteEntryFields(Utf8JsonWriter w, ClipEntry entry, bool isRead)
    {
        w.WriteString("id", entry.Id);
        w.WriteString("type", TypeName(entry.Kind));

        if (entry.Sensitivity is { Sensitive: true } sens)
        {
            // 敏感条目只给规定元数据，不给 preview / chars / text / tags 等（任务 200 5.2、第六节）。
            w.WriteBoolean("sensitive", true);
            w.WriteString("kind", sens.Kind);
            w.WriteString("hint", sens.Hint);
            w.WriteString("copied_at", FormatTime(entry.CopiedAt));
            w.WriteString("app", entry.Source);
            if (entry.WindowTitle == null) w.WriteNull("window_title");
            else w.WriteString("window_title", entry.WindowTitle);
            w.WriteStartArray("parts");
            for (int i = 0; i < sens.Parts.Count; i++)
            {
                var p = sens.Parts[i];
                w.WriteStartObject();
                w.WriteNumber("part", p.Index);
                w.WriteString("kind", p.Kind);
                w.WriteString("hint", p.Hint);
                if (p.Label == null) w.WriteNull("label");
                else w.WriteString("label", p.Label);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (isRead) w.WriteBoolean("content_withheld", true);
            return;
        }

        w.WriteBoolean("sensitive", false);
        switch (entry.Kind)
        {
            case ClipKind.Text:
            case ClipKind.Code:
            case ClipKind.Link:
            case ClipKind.Color:
                string text = entry.Text ?? "";
                w.WriteString("preview", TruncateSafe(text, PreviewChars));
                w.WriteNumber("chars", text.Length);
                break;
            case ClipKind.Image:
                if (entry.ImageWidth is { } width) w.WriteNumber("width", width); else w.WriteNull("width");
                if (entry.ImageHeight is { } height) w.WriteNumber("height", height); else w.WriteNull("height");
                break;
            case ClipKind.Files:
                var localFiles = entry.Files ?? [];
                w.WriteStartArray("files");
                for (int i = 0; i < localFiles.Count; i++) w.WriteStringValue(localFiles[i]);
                w.WriteEndArray();
                int count = entry.FileItems != null ? entry.FileItems.Count : localFiles.Count;
                w.WriteNumber("file_count", count);
                break;
        }

        w.WriteString("copied_at", FormatTime(entry.CopiedAt));
        w.WriteString("app", entry.Source);
        if (entry.WindowTitle == null) w.WriteNull("window_title");
        else w.WriteString("window_title", entry.WindowTitle);
        w.WriteBoolean("pinned", entry.Pinned);
        w.WriteStartArray("tags");
        for (int i = 0; i < entry.Tags.Count; i++) w.WriteStringValue(entry.Tags[i]);
        w.WriteEndArray();
        if (entry.SourceDevice == null) w.WriteNull("device");
        else w.WriteString("device", entry.SourceDevice);
    }

    static void WriteRemoteFiles(Utf8JsonWriter w, ClipEntry entry)
    {
        if (entry.FileItems == null) return;
        List<ClipFileItem>? pending = null;
        for (int i = 0; i < entry.FileItems.Count; i++)
        {
            var item = entry.FileItems[i];
            if (item.State != ClipFileState.Ready || string.IsNullOrEmpty(item.LocalPath))
                (pending ??= []).Add(item);
        }
        if (pending is not { Count: > 0 }) return;
        w.WriteStartArray("remote_files");
        for (int i = 0; i < pending.Count; i++)
        {
            w.WriteStartObject();
            w.WriteString("name", pending[i].Name);
            w.WriteNumber("bytes", pending[i].Length);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    string FormatTime(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, time.LocalTimeZone).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    internal static string TypeName(ClipKind kind) => kind switch
    {
        ClipKind.Text => "text",
        ClipKind.Code => "code",
        ClipKind.Link => "link",
        ClipKind.Color => "color",
        ClipKind.Image => "image",
        ClipKind.Files => "files",
        _ => "text",
    };

    static bool TryParseType(string raw, out AgentClipTypeFilter type)
    {
        switch (raw.ToLowerInvariant())
        {
            case "text": type = AgentClipTypeFilter.Text; return true;
            case "code": type = AgentClipTypeFilter.Code; return true;
            case "link": type = AgentClipTypeFilter.Link; return true;
            case "color": type = AgentClipTypeFilter.Color; return true;
            case "image": type = AgentClipTypeFilter.Image; return true;
            case "files": type = AgentClipTypeFilter.Files; return true;
            case "text-like": type = AgentClipTypeFilter.TextLike; return true;
            default: type = default; return false;
        }
    }

    [GeneratedRegex(@"^(\d+)([smhdSMHD])$")]
    private static partial Regex RelativeTimeRegex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex IsoDateOnlyRegex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(Z|z|[+-]\d{2}:?\d{2})?$")]
    private static partial Regex IsoDateTimeRegex();

    bool TryParseTime(string raw, DateTimeOffset now, bool isUntil, out DateTimeOffset result, out bool exclusive)
    {
        result = default;
        exclusive = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var rel = RelativeTimeRegex().Match(raw);
        if (rel.Success)
        {
            if (!long.TryParse(rel.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long amount) || amount <= 0)
                return false;
            char unit = char.ToLowerInvariant(rel.Groups[2].Value[0]);
            double seconds = unit switch
            {
                's' => amount,
                'm' => amount * 60.0,
                'h' => amount * 3600.0,
                'd' => amount * 86400.0,
                _ => -1,
            };
            // 防止 TimeSpan / DateTimeOffset 溢出（约 100 年上限）。
            if (seconds <= 0 || seconds > 36500.0 * 86400.0) return false;
            result = now - TimeSpan.FromSeconds(seconds);
            return true;
        }

        if (IsoDateOnlyRegex().IsMatch(raw))
        {
            if (!DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return false;
            var localDate = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            if (isUntil)
            {
                var nextDay = localDate.AddDays(1);
                result = new DateTimeOffset(nextDay, time.LocalTimeZone.GetUtcOffset(nextDay));
                exclusive = true;
            }
            else
            {
                result = new DateTimeOffset(localDate, time.LocalTimeZone.GetUtcOffset(localDate));
            }
            return true;
        }

        var dtMatch = IsoDateTimeRegex().Match(raw);
        if (!dtMatch.Success) return false;

        if (dtMatch.Groups[1].Success)
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result);

        if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDt))
            return false;
        var unspecified = DateTime.SpecifyKind(localDt, DateTimeKind.Unspecified);
        result = new DateTimeOffset(unspecified, time.LocalTimeZone.GetUtcOffset(unspecified));
        return true;
    }

    internal static string EncodeCursor(DateTimeOffset copiedAt, string id)
    {
        string raw = copiedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "|" + id;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool TryDecodeCursor(string value, out AgentClipCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512) return false;
        try
        {
            string padded = value.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod == 1) return false;
            if (mod > 0) padded += new string('=', 4 - mod);
            byte[] bytes = Convert.FromBase64String(padded);
            string decoded = Encoding.UTF8.GetString(bytes);
            int sep = decoded.IndexOf('|');
            if (sep <= 0 || sep == decoded.Length - 1) return false;
            if (!DateTimeOffset.TryParseExact(decoded.AsSpan(0, sep), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                return false;
            string id = decoded[(sep + 1)..];
            if (string.IsNullOrWhiteSpace(id)) return false;
            cursor = new AgentClipCursor(dt.UtcTicks, id);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    static bool TryResolveOutPath(string raw, string? cwd, out string? fullPath, out string? reason)
    {
        fullPath = null;
        reason = null;
        if (string.IsNullOrWhiteSpace(raw)) { reason = Strings.Agent_Invalid_Empty; return false; }
        try
        {
            if (Path.IsPathFullyQualified(raw))
            {
                fullPath = Path.GetFullPath(raw);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(cwd)) { reason = Strings.Agent_Invalid_Path; return false; }
                fullPath = Path.GetFullPath(raw, cwd);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = Strings.Agent_Invalid_Path;
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            reason = Strings.Agent_Invalid_Path;
            return false;
        }
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            reason = Strings.Agent_Invalid_ParentMissing;
            return false;
        }
        return true;
    }

    sealed class OutExistsException : Exception;

    static long CopyToOut(string sourcePath, string destinationPath, bool overwrite)
    {
        if (!overwrite)
        {
            using var source = File.OpenRead(sourcePath);
            FileStream target;
            try
            {
                target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183)
            {
                throw new OutExistsException();
            }
            try
            {
                using (target) source.CopyTo(target);
                return source.Length;
            }
            catch
            {
                try { File.Delete(destinationPath); } catch { }
                throw;
            }
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
        return new FileInfo(destinationPath).Length;
    }

    /// <summary>调用记录里剪贴板条目的统一说明（「类型 · 来源应用」，敏感的附加 kind 和 hint，不含正文）。</summary>
    internal static AgentCallTarget BuildClipTarget(ClipEntry entry)
    {
        string kindLabel = entry.Kind switch
        {
            ClipKind.Text => Strings.Common_Text,
            ClipKind.Code => Strings.Agent_ClipKind_Code,
            ClipKind.Link => Strings.Agent_ClipKind_Link,
            ClipKind.Color => Strings.Agent_ClipKind_Color,
            ClipKind.Image => Strings.Common_Image,
            ClipKind.Files => Strings.Common_File,
            _ => Strings.Common_Text,
        };
        if (entry.Sensitivity is { Sensitive: true } sens)
            return AgentCallFormat.ClipTarget(entry.Id, kindLabel, entry.Source, sens.Kind, sens.Hint);
        return AgentCallFormat.ClipTarget(entry.Id, kindLabel, entry.Source);
    }

    static string? FormatSearchLogQuery(string query, AgentArgs args)
    {
        List<string>? filters = null;
        void AddOpt(string name, string? val) { if (val != null) (filters ??= []).Add($"{name} {val}"); }
        AddOpt("--type", args.Value("--type"));
        AddOpt("--app", args.Value("--app"));
        AddOpt("--since", args.Value("--since"));
        AddOpt("--until", args.Value("--until"));
        if (args.Has("--pinned")) (filters ??= []).Add("--pinned");
        if (args.Values.TryGetValue("--tag", out var tags))
            foreach (var t in tags) (filters ??= []).Add($"--tag {t.Trim()}");
        return AgentCallFormat.SearchQuery(query, filters);
    }

    static string TruncateSafe(string value, int maxChars)
    {
        if (value.Length <= maxChars) return value;
        int len = maxChars;
        if (len > 0 && char.IsHighSurrogate(value[len - 1])) len--;
        return value[..len];
    }

    static AgentOutcome Invalid(AgentInvocation invocation, string argument, string reason) =>
        invocation.Fail("invalid_argument", [new("argument", argument)], argument, reason);
}
