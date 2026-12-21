using Pane.Contracts;

namespace Pane.Services.Clipboard;

internal readonly record struct SensitiveWorkItem(
    int IndexHint,
    string Id,
    ClipKind Kind,
    string? Text,
    ClipSourceMarkers Markers,
    bool? Manual,
    string Fingerprint,
    ClipSensitivity? Previous);

internal sealed partial class ClipboardHistory
{
    bool sensitiveEnabled;
    readonly Queue<string> pendingSensitive = new();
    readonly HashSet<string> pendingSensitiveSet = new(StringComparer.Ordinal);

    internal static ClipSourceMarkers SourceMarkersOf(ClipboardContent c)
    {
        ClipSourceMarkers m = ClipSourceMarkers.None;
        if (c.Exclude) m |= ClipSourceMarkers.ExcludeFromMonitor;
        if (c.History == 0) m |= ClipSourceMarkers.NoHistory;
        if (c.Cloud == 0) m |= ClipSourceMarkers.NoCloud;
        return m;
    }

    internal bool SensitiveEnabled
    {
        get { lock (sync) return sensitiveEnabled; }
    }

    /// <summary>由敏感补扫服务在能力启停时切换：停用时新复制只记来源标记与窗口标题，不做识别（6.6）。</summary>
    internal void SetSensitiveEnabled(bool enabled)
    {
        lock (sync)
        {
            sensitiveEnabled = enabled;
            if (!enabled)
            {
                pendingSensitive.Clear();
                pendingSensitiveSet.Clear();
            }
        }
    }

    /// <summary>持有 sync 时调用：把刚捕获/同步/编辑的条目加入持久化前识别队列。</summary>
    void EnqueuePendingSensitive(string id)
    {
        if (!sensitiveEnabled) return;
        if (pendingSensitiveSet.Add(id)) pendingSensitive.Enqueue(id);
    }

    /// <summary>
    /// 持久化线程写盘前在锁外对刚到达的条目批量识别（每次最多 maxCount 条），避免拖慢复制捕获线程。
    /// 若本批更新了任一条目的识别结果则返回 true。
    /// </summary>
    bool ProcessPendingSensitivity(int maxCount = 32)
    {
        List<SensitiveWorkItem>? batch = null;
        bool entropy;
        lock (sync)
        {
            if (!sensitiveEnabled || pendingSensitive.Count == 0) return false;
            entropy = settings.Current.Agent.EntropyDetection;
            while (pendingSensitive.Count > 0 && (batch == null || batch.Count < maxCount))
            {
                string id = pendingSensitive.Dequeue();
                pendingSensitiveSet.Remove(id);
                int idx = entries.FindIndex(c => c.Entry.Id == id);
                if (idx < 0) continue;
                var clip = entries[idx];
                var prev = clip.EffectiveSensitivity;
                if (prev != null && prev.Version >= SensitiveDetector.CurrentVersion) continue;
                batch ??= new List<SensitiveWorkItem>(Math.Min(maxCount, pendingSensitive.Count + 1));
                batch.Add(new SensitiveWorkItem(idx, id, clip.Entry.Kind, clip.Entry.Text, clip.Markers, prev?.Manual, clip.Fingerprint, prev));
            }
        }

        if (batch is not { Count: > 0 }) return false;

        var evaluated = new List<(SensitiveWorkItem Item, ClipSensitivity Result)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            var result = SensitiveDetector.Evaluate(item.Kind, item.Text, item.Markers, item.Manual, entropy);
            evaluated.Add((item, result));
        }

        var (applied, _) = ApplyScanBatch(evaluated, scheduleSave: false);
        if (applied > 0)
        {
            lock (sync) dirty = true;
            return true;
        }
        return false;
    }

    /// <summary>手动标记或取消敏感（11.2 / 6.1）：true = 敏感，false = 取消且不再自动标回，null = 恢复自动识别。</summary>
    public void SetSensitive(string id, bool? sensitive)
    {
        SensitiveWorkItem work;
        bool enabled;
        bool entropy;
        lock (sync)
        {
            int idx = entries.FindIndex(c => c.Entry.Id == id);
            if (idx < 0) return;
            var clip = entries[idx];
            enabled = sensitiveEnabled;
            entropy = settings.Current.Agent.EntropyDetection;
            work = new SensitiveWorkItem(idx, id, clip.Entry.Kind, clip.Entry.Text, clip.Markers, sensitive, clip.Fingerprint, clip.EffectiveSensitivity);
        }

        ClipSensitivity? next;
        if (sensitive == false)
        {
            next = SensitiveDetector.Evaluate(work.Kind, work.Text, work.Markers, false, entropy);
        }
        else if (sensitive == true)
        {
            next = SensitiveDetector.Evaluate(work.Kind, work.Text, work.Markers, true, entropy);
        }
        else
        {
            next = enabled
                ? SensitiveDetector.Evaluate(work.Kind, work.Text, work.Markers, null, entropy)
                : null;
        }

        bool changed = false;
        lock (sync)
        {
            int idx = FindEntryIndex(work.IndexHint, id);
            if (idx >= 0 && entries[idx].Fingerprint == work.Fingerprint)
            {
                entries[idx].SetLiveSensitivity(next);
                Schedule(false);
                changed = true;
            }
        }
        if (changed) NotifyChanged();
    }

    /// <summary>
    /// 当场识别兜底（6.6）：若条目尚无当前版本的识别结果，在锁外立即计算并写回；已有当前版本时直接返回。
    /// </summary>
    internal ClipEntry? EnsureSensitivity(string id)
    {
        SensitiveWorkItem work;
        bool entropy;
        lock (sync)
        {
            int idx = entries.FindIndex(c => c.Entry.Id == id);
            if (idx < 0) return null;
            var clip = entries[idx];
            var cur = clip.EffectiveSensitivity;
            if (cur is { Version: >= SensitiveDetector.CurrentVersion })
                return DisplayEntry(clip);
            entropy = settings.Current.Agent.EntropyDetection;
            work = new SensitiveWorkItem(idx, id, clip.Entry.Kind, clip.Entry.Text, clip.Markers, cur?.Manual, clip.Fingerprint, cur);
        }

        var result = SensitiveDetector.Evaluate(work.Kind, work.Text, work.Markers, work.Manual, entropy);

        ClipEntry? finalEntry = null;
        bool updated = false;
        lock (sync)
        {
            int idx = FindEntryIndex(work.IndexHint, id);
            if (idx < 0) return null;
            var clip = entries[idx];
            if (clip.Fingerprint == work.Fingerprint && clip.EffectiveSensitivity?.Manual == work.Manual)
            {
                clip.SetLiveSensitivity(result);
                Schedule(false);
                updated = true;
            }
            finalEntry = DisplayEntry(clip);
        }
        if (updated) NotifyChanged();
        return finalEntry;
    }

    /// <summary>批量当场识别兜底，供 clip list / search 一次校验当前页所有条目。</summary>
    internal IReadOnlyDictionary<string, ClipEntry> EnsureSensitivityBatch(IReadOnlyList<string> ids)
    {
        var result = new Dictionary<string, ClipEntry>(ids.Count, StringComparer.Ordinal);
        if (ids.Count == 0) return result;

        var pending = new List<SensitiveWorkItem>();
        bool entropy;
        lock (sync)
        {
            entropy = settings.Current.Agent.EntropyDetection;
            var wanted = new HashSet<string>(ids, StringComparer.Ordinal);
            for (int i = 0; i < entries.Count && wanted.Count > 0; i++)
            {
                var clip = entries[i];
                if (!wanted.Remove(clip.Entry.Id)) continue;
                var cur = clip.EffectiveSensitivity;
                if (cur is { Version: >= SensitiveDetector.CurrentVersion })
                {
                    result[clip.Entry.Id] = DisplayEntry(clip);
                }
                else
                {
                    pending.Add(new SensitiveWorkItem(i, clip.Entry.Id, clip.Entry.Kind, clip.Entry.Text, clip.Markers,
                        cur?.Manual, clip.Fingerprint, cur));
                }
            }
        }

        if (pending.Count == 0) return result;

        var evaluated = new List<(SensitiveWorkItem Item, ClipSensitivity Result)>(pending.Count);
        for (int i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            evaluated.Add((item, SensitiveDetector.Evaluate(item.Kind, item.Text, item.Markers, item.Manual, entropy)));
        }

        int applied = 0;
        lock (sync)
        {
            foreach (var (item, sens) in evaluated)
            {
                int idx = FindEntryIndex(item.IndexHint, item.Id);
                if (idx < 0) continue;
                var clip = entries[idx];
                if (clip.Fingerprint == item.Fingerprint && clip.EffectiveSensitivity?.Manual == item.Manual)
                {
                    clip.SetLiveSensitivity(sens);
                    applied++;
                }
                result[item.Id] = DisplayEntry(clip);
            }
            if (applied > 0) Schedule(false);
        }
        if (applied > 0) NotifyChanged();
        return result;
    }

    internal int CountPendingScan()
    {
        lock (sync)
        {
            int count = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var s = entries[i].EffectiveSensitivity;
                if (s == null || s.Version < SensitiveDetector.CurrentVersion) count++;
            }
            return count;
        }
    }

    /// <summary>
    /// 重置已有条目的识别版本号为 0 以触发全量重扫（保留既有 Sensitive/Manual 结论，重扫窗口内不会漏标敏感）。
    /// </summary>
    internal int ResetSensitivityVersionsForRescan()
    {
        int total;
        lock (sync)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var clip = entries[i];
                if (clip.EffectiveSensitivity is { Version: > 0 } sens)
                    clip.SetLiveSensitivity(sens with { Version = 0 });
            }
            total = entries.Count;
            Schedule(false);
        }
        return total;
    }

    /// <summary>
    /// 按游标分批取出待补扫条目（每批最多 batchSize 条），仅短暂持锁并复用调用方缓冲区，保持 5 万条历史下 O(N) 与低内存。
    /// </summary>
    internal int TakeScanBatch(List<SensitiveWorkItem> buffer, int batchSize, ref int cursor)
    {
        buffer.Clear();
        lock (sync)
        {
            int count = entries.Count;
            if (count == 0) { cursor = 0; return 0; }
            if (cursor >= count) cursor = 0;

            int checkedCount = 0;
            int idx = cursor;
            while (checkedCount < count && buffer.Count < batchSize)
            {
                var clip = entries[idx];
                var s = clip.EffectiveSensitivity;
                if (s == null || s.Version < SensitiveDetector.CurrentVersion)
                {
                    buffer.Add(new SensitiveWorkItem(idx, clip.Entry.Id, clip.Entry.Kind, clip.Entry.Text, clip.Markers,
                        s?.Manual, clip.Fingerprint, s));
                }
                idx++;
                if (idx >= count) idx = 0;
                checkedCount++;
            }
            cursor = idx;
            return buffer.Count;
        }
    }

    /// <summary>
    /// 把一批锁外算好的识别结果按 IndexHint + Id 校验后原地写回（不克隆 ClipEntry/StoredClip，零 Dictionary 分配）；
    /// 期间被删除或被修改的条目丢弃（6.6）。
    /// </summary>
    internal (int Applied, int NewlySensitive) ApplyScanBatch(
        List<(SensitiveWorkItem Item, ClipSensitivity Result)> evaluated,
        bool scheduleSave)
    {
        if (evaluated.Count == 0) return (0, 0);

        int applied = 0;
        int newlySensitive = 0;
        lock (sync)
        {
            for (int i = 0; i < evaluated.Count; i++)
            {
                var (item, res) = evaluated[i];
                int idx = FindEntryIndex(item.IndexHint, item.Id);
                if (idx < 0) continue;

                var clip = entries[idx];
                if (clip.Fingerprint != item.Fingerprint) continue;
                var cur = clip.EffectiveSensitivity;
                if (cur?.Manual != item.Manual) continue;
                if (cur is { Version: >= SensitiveDetector.CurrentVersion }) continue;

                bool wasSensitive = cur?.Sensitive == true;
                clip.SetLiveSensitivity(res);
                applied++;
                if (!wasSensitive && res.Sensitive) newlySensitive++;
            }

            if (applied > 0 && scheduleSave) Schedule(false);
        }
        return (applied, newlySensitive);
    }

    int FindEntryIndex(int hint, string id)
    {
        if ((uint)hint < (uint)entries.Count && entries[hint].Entry.Id == id) return hint;
        for (int i = 0; i < entries.Count; i++)
            if (entries[i].Entry.Id == id) return i;
        return -1;
    }

    internal void FlushSensitivePersist()
    {
        lock (sync) Schedule(false);
    }

    /// <summary>供性能与补扫测试直接灌入大量存量历史条目（走本机索引，不触碰真实系统剪贴板）。</summary>
    internal void SeedEntriesForTest(IEnumerable<StoredClip> items)
    {
        lock (sync)
        {
            entries.AddRange(items);
            Schedule(false);
        }
    }
}
