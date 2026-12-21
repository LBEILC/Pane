using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Clipboard;

/// <summary>clip list / search 的 --type 筛选值。</summary>
internal enum AgentClipTypeFilter { Text, Code, Link, Color, Image, Files, TextLike }

/// <summary>翻页游标（按复制时间 UTC ticks + 条目 id 续翻，任务 200 5.2）。</summary>
internal readonly record struct AgentClipCursor(long UtcTicks, string Id);

internal sealed record AgentClipFilter(
    AgentClipTypeFilter? Type,
    string? AppPrefix,
    DateTimeOffset? Since,
    DateTimeOffset? Until,
    bool UntilExclusive,
    bool PinnedOnly,
    IReadOnlyList<string> Tags,
    AgentClipCursor? Cursor,
    int Limit,
    string? Query);

internal sealed record AgentClipPage(IReadOnlyList<ClipEntry> Items, bool HasMore);

internal sealed record AgentClipFetchResult(bool Ok, string? Reason, ClipEntry? Entry);

/// <summary>Agent 剪贴板命令读取剪贴板历史的内部接口（由 ClipboardHistory 实现）。</summary>
internal interface IAgentClipboard
{
    /// <summary>按筛选、搜索词和游标返回一页条目（确保敏感识别为当前版本，且 search 不匹配敏感条目正文）。</summary>
    AgentClipPage Query(AgentClipFilter filter);
    /// <summary>按 id 取单条并当场确保敏感识别为当前版本；不存在返回 null。</summary>
    ClipEntry? GetEvaluated(string id);
    /// <summary>按现有「粘贴时下载原图」流程从 Pane 云下载原图。</summary>
    Task<AgentClipFetchResult> FetchOriginalAsync(string id, CancellationToken token);
}

// Agent 剪贴板命令查询与按需下载原图（任务 200 5.2 / 6.6 / 12.4，PANE-104）。
// 5 万条历史下用 top-K 最小堆与锁外文本扫描满足 list <= 100 ms、search <= 300 ms，并保持并发写入一致。
internal sealed partial class ClipboardHistory : IAgentClipboard
{
    readonly record struct OrderKey(long Ticks, string Id);

    sealed class AscendingOrderComparer : IComparer<OrderKey>
    {
        public static readonly AscendingOrderComparer Instance = new();
        public int Compare(OrderKey a, OrderKey b)
        {
            int c = a.Ticks.CompareTo(b.Ticks);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        }
    }

    readonly record struct Candidate(int IndexHint, StoredClip Clip, ClipSensitivity? Sensitivity);

    AgentClipPage IAgentClipboard.Query(AgentClipFilter filter) =>
        filter.Query == null ? QueryList(filter) : QuerySearch(filter);

    ClipEntry? IAgentClipboard.GetEvaluated(string id) => EnsureSensitivity(id);

    async Task<AgentClipFetchResult> IAgentClipboard.FetchOriginalAsync(string id, CancellationToken token)
    {
        ClipEntry? entry;
        lock (sync)
        {
            var clip = entries.Find(e => e.Entry.Id == id);
            if (clip == null) return new(false, null, null);
            entry = DisplayEntry(clip);
            if (entry.Kind == ClipKind.Image && !string.IsNullOrEmpty(entry.ContentPath) && File.Exists(entry.ContentPath))
                return new(true, null, entry);
        }

        if (entry.Original == ClipOriginal.NotSynced)
            return new(false, string.Format(Strings.Clipboard_OriginalNotSynced, entry.SourceDevice ?? Strings.Clipboard_OtherDevice), entry);

        var fetch = CloudLink.FetchOriginal;
        if (fetch == null)
            return new(false, Strings.Clipboard_ImageMissing, entry);

        var result = await fetch(id, token).ConfigureAwait(false);
        if (!result.Ok)
        {
            string reason = result.Error switch
            {
                "blob_expired" => Strings.Clipboard_OriginalExpired,
                "quota_exceeded" => Strings.Clipboard_OriginalQuota,
                "network" => Strings.Cloud_Error_Network,
                _ => Strings.Clipboard_ImageMissing,
            };
            return new(false, reason, entry);
        }

        var updated = EnsureSensitivity(id);
        if (updated == null) return new(false, null, null);
        if (string.IsNullOrEmpty(updated.ContentPath) || !File.Exists(updated.ContentPath))
            return new(false, Strings.Clipboard_ImageMissing, updated);
        return new(true, null, updated);
    }

    AgentClipPage QueryList(AgentClipFilter filter)
    {
        int need = filter.Limit + 1;
        var heap = new PriorityQueue<(StoredClip Clip, ClipSensitivity? Sens), OrderKey>(need, AscendingOrderComparer.Instance);
        OrderKey minKey = default;
        bool entropy;
        List<(StoredClip Clip, ClipEntry Display, ClipSensitivity? Sens)> page;
        bool hasMore;

        lock (sync)
        {
            entropy = settings.Current.Agent.EntropyDetection;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var clip = entries[i];
                var e = clip.Entry;
                var key = new OrderKey(e.CopiedAt.UtcTicks, e.Id);
                if (heap.Count == need && AscendingOrderComparer.Instance.Compare(key, minKey) <= 0) continue;
                if (!MatchesCheapFilters(e, filter)) continue;

                var item = (clip, clip.EffectiveSensitivity);
                if (heap.Count < need)
                {
                    heap.Enqueue(item, key);
                    if (heap.Count == need) heap.TryPeek(out _, out minKey);
                }
                else
                {
                    heap.EnqueueDequeue(item, key);
                    heap.TryPeek(out _, out minKey);
                }
            }

            int total = heap.Count;
            if (total == 0) return new([], false);
            var ordered = new (StoredClip Clip, ClipSensitivity? Sens)[total];
            for (int i = total - 1; i >= 0; i--) ordered[i] = heap.Dequeue();

            hasMore = total > filter.Limit;
            int count = Math.Min(total, filter.Limit);
            page = new(count);
            for (int i = 0; i < count; i++)
                page.Add((ordered[i].Clip, DisplayEntry(ordered[i].Clip), ordered[i].Sens));
        }

        return FinalizePage(page, hasMore, entropy);
    }

    AgentClipPage QuerySearch(AgentClipFilter filter)
    {
        string query = filter.Query!;
        int need = filter.Limit + 1;
        List<Candidate> candidates;
        bool entropy;

        // 仅短暂持锁做廉价筛选并拷贝引用，文本扫描与当场敏感识别全部在锁外完成，不阻塞复制/同步写入。
        lock (sync)
        {
            entropy = settings.Current.Agent.EntropyDetection;
            candidates = new(Math.Min(entries.Count, 1024));
            for (int i = 0; i < entries.Count; i++)
            {
                var clip = entries[i];
                if (!MatchesCheapFilters(clip.Entry, filter)) continue;
                candidates.Add(new(i, clip, clip.EffectiveSensitivity));
            }
        }

        if (candidates.Count == 0) return new([], false);

        var heap = new PriorityQueue<(StoredClip Clip, ClipSensitivity? Sens), OrderKey>(need, AscendingOrderComparer.Instance);
        OrderKey minKey = default;
        List<(SensitiveWorkItem Item, ClipSensitivity Result)>? newlyEvaluated = null;

        // 逆序扫描（新条目通常在尾部），优先填满 top-K，让旧条目被时间戳剪枝直接跳过。
        for (int i = candidates.Count - 1; i >= 0; i--)
        {
            var cand = candidates[i];
            var e = cand.Clip.Entry;
            var key = new OrderKey(e.CopiedAt.UtcTicks, e.Id);
            if (heap.Count == need && AscendingOrderComparer.Instance.Compare(key, minKey) <= 0) continue;

            var sens = cand.Sensitivity;
            bool metaMatched = MatchesMetadata(e, query);
            if (!metaMatched)
            {
                if (!MatchesBody(e, query)) continue;

                // 敏感条目正文不参与匹配（任务 200 5.2）；若尚无当前版本识别结果，当场识别后再决定是否允许命中（6.6）。
                if (sens is { Version: >= SensitiveDetector.CurrentVersion })
                {
                    if (sens.Sensitive) continue;
                }
                else
                {
                    var evaluated = SensitiveDetector.Evaluate(e.Kind, e.Text, cand.Clip.Markers, sens?.Manual, entropy);
                    (newlyEvaluated ??= []).Add((
                        new SensitiveWorkItem(cand.IndexHint, e.Id, e.Kind, e.Text, cand.Clip.Markers, sens?.Manual, cand.Clip.Fingerprint, sens),
                        evaluated));
                    sens = evaluated;
                    if (evaluated.Sensitive) continue;
                }
            }

            var item = (cand.Clip, sens);
            if (heap.Count < need)
            {
                heap.Enqueue(item, key);
                if (heap.Count == need) heap.TryPeek(out _, out minKey);
            }
            else
            {
                heap.EnqueueDequeue(item, key);
                heap.TryPeek(out _, out minKey);
            }
        }

        if (newlyEvaluated is { Count: > 0 })
        {
            var (applied, _) = ApplyScanBatch(newlyEvaluated, scheduleSave: true);
            if (applied > 0) NotifyChanged();
        }

        int total = heap.Count;
        if (total == 0) return new([], false);

        var ordered = new (StoredClip Clip, ClipSensitivity? Sens)[total];
        for (int i = total - 1; i >= 0; i--) ordered[i] = heap.Dequeue();

        bool hasMore = total > filter.Limit;
        int count = Math.Min(total, filter.Limit);
        var page = new List<(StoredClip Clip, ClipEntry Display, ClipSensitivity? Sens)>(count);

        lock (sync)
        {
            for (int i = 0; i < count; i++)
            {
                var (clip, sens) = ordered[i];
                var display = DisplayEntrySnapshot(clip, sens);
                page.Add((clip, display, display.Sensitivity));
            }
        }

        return FinalizePage(page, hasMore, entropy);
    }

    /// <summary>确保当前页每条输出都有当前版本的敏感识别结果（6.6 兜底），并发删除时在本地快照上补评防止泄漏明文。</summary>
    AgentClipPage FinalizePage(List<(StoredClip Clip, ClipEntry Display, ClipSensitivity? Sens)> page, bool hasMore, bool entropy)
    {
        List<string>? missingIds = null;
        for (int i = 0; i < page.Count; i++)
        {
            var sens = page[i].Sens;
            if (sens == null || sens.Version < SensitiveDetector.CurrentVersion)
                (missingIds ??= []).Add(page[i].Display.Id);
        }

        if (missingIds == null)
        {
            var fast = new ClipEntry[page.Count];
            for (int i = 0; i < page.Count; i++) fast[i] = page[i].Display;
            return new(fast, hasMore);
        }

        var refreshed = EnsureSensitivityBatch(missingIds);
        var items = new ClipEntry[page.Count];
        for (int i = 0; i < page.Count; i++)
        {
            var (clip, display, sens) = page[i];
            if (sens is { Version: >= SensitiveDetector.CurrentVersion })
            {
                items[i] = display;
            }
            else if (refreshed.TryGetValue(display.Id, out var latest))
            {
                items[i] = latest;
            }
            else
            {
                // 条目在两次持锁之间已被并发删除：对快照副本现场评估，确保绝不输出未识别的敏感明文。
                var evaluated = SensitiveDetector.Evaluate(display.Kind, display.Text, clip.Markers, sens?.Manual, entropy);
                items[i] = display with { Sensitivity = evaluated };
            }
        }
        return new(items, hasMore);
    }

    ClipEntry DisplayEntrySnapshot(StoredClip clip, ClipSensitivity? knownSens)
    {
        var live = clip.EffectiveSensitivity;
        var sens = live is { Version: >= SensitiveDetector.CurrentVersion } ? live : knownSens ?? live;
        var entry = clip.Entry;
        if (!ReferenceEquals(entry.Sensitivity, sens)) entry = entry with { Sensitivity = sens };
        if (clip.Replica is not { Origin: { } origin } replica)
            return entry.Kind == ClipKind.Files ? entry with { FileItems = null } : entry;
        return entry with
        {
            SourceDevice = CloudLink.DeviceName?.Invoke(origin) ?? Strings.Clipboard_OtherDevice,
            Original = entry.Original == ClipOriginal.QuotaExceeded && replica.QuotaMonth != CloudLink.Month ||
                entry.Original == ClipOriginal.Downloading && !downloads.Contains(entry.Id) ? ClipOriginal.Remote : entry.Original
        };
    }

    static bool MatchesCheapFilters(ClipEntry entry, AgentClipFilter filter)
    {
        if (filter.Cursor is { } cursor)
        {
            long ticks = entry.CopiedAt.UtcTicks;
            if (ticks > cursor.UtcTicks) return false;
            if (ticks == cursor.UtcTicks && string.CompareOrdinal(entry.Id, cursor.Id) >= 0) return false;
        }
        if (filter.Type is { } type && !MatchesType(entry.Kind, type)) return false;
        if (filter.PinnedOnly && !entry.Pinned) return false;
        if (filter.Since is { } since && entry.CopiedAt < since) return false;
        if (filter.Until is { } until && (filter.UntilExclusive ? entry.CopiedAt >= until : entry.CopiedAt > until)) return false;
        if (filter.AppPrefix is { } app && !entry.Source.StartsWith(app, StringComparison.OrdinalIgnoreCase)) return false;
        if (filter.Tags.Count > 0)
        {
            if (entry.Tags.Count < filter.Tags.Count) return false;
            for (int i = 0; i < filter.Tags.Count; i++)
            {
                bool found = false;
                for (int j = 0; j < entry.Tags.Count; j++)
                    if (entry.Tags[j].Equals(filter.Tags[i], StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                if (!found) return false;
            }
        }
        return true;
    }

    static bool MatchesType(ClipKind kind, AgentClipTypeFilter filter) => filter switch
    {
        AgentClipTypeFilter.Text => kind == ClipKind.Text,
        AgentClipTypeFilter.Code => kind == ClipKind.Code,
        AgentClipTypeFilter.Link => kind == ClipKind.Link,
        AgentClipTypeFilter.Color => kind == ClipKind.Color,
        AgentClipTypeFilter.Image => kind == ClipKind.Image,
        AgentClipTypeFilter.Files => kind == ClipKind.Files,
        AgentClipTypeFilter.TextLike => kind is ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color,
        _ => false,
    };

    static bool MatchesMetadata(ClipEntry entry, string query) =>
        (!string.IsNullOrEmpty(entry.Source) && entry.Source.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrEmpty(entry.WindowTitle) && entry.WindowTitle.Contains(query, StringComparison.OrdinalIgnoreCase));

    static bool MatchesBody(ClipEntry entry, string query)
    {
        if (entry.Kind == ClipKind.Files)
        {
            if (entry.FileItems != null)
            {
                for (int i = 0; i < entry.FileItems.Count; i++)
                    if (entry.FileItems[i].Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            if (entry.Files != null)
            {
                for (int i = 0; i < entry.Files.Count; i++)
                {
                    string path = entry.Files[i];
                    string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    if (string.IsNullOrEmpty(name)) name = path;
                    if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }
        return !string.IsNullOrEmpty(entry.Text) && entry.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}
