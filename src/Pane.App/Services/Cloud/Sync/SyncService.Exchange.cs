using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Cloud;

internal sealed partial class SyncService
{
    bool Enabled(string category, SyncOptions options) =>
        category == "settings" && options.Settings || category == "usage" && options.Usage || categories.TryGetValue(category,out var handler) && handler.Enabled(options);

    // 先记下实际改动与时间，再发送请求。网络失败后沿用同一份待提交内容。
    void Capture(SyncJournal j, byte[] key, string device, SyncOptions options, HashSet<string>? replaceCloud = null)
    {
        foreach(var category in categories.Values) if (category.Enabled(options)) category.Capture(j,key,device);
        if (options.Settings)
        {
            while (edits.TryDequeue(out var edit))
            {
                var before = SyncData.Leaves(edit.Before);
                foreach(var (path,value) in SyncData.Leaves(edit.After))
                    if (!before.TryGetPropertyValue(path,out var old) || !JsonNode.DeepEquals(value,old)) editTimes[path] = edit.At;
            }
            var settings = store.Current;
            var leaves = SyncData.Leaves(settings);
            long migration = settings.LauncherSwitchesRestoredAt > j.LauncherSwitchesRestoredAt ? settings.LauncherSwitchesRestoredAt : 0;
            foreach (var (path,value) in leaves)
            {
                bool known = j.Settings.TryGetPropertyValue(path,out var old);
                long restoredAt = path is "Launcher.RememberOpenedPrograms" or "Launcher.RememberWebSearches" or
                    "Launcher.SearchSystemSettings" or "Launcher.LearnSelections" ? migration : 0;
                bool unchanged = known && JsonNode.DeepEquals(old,value);
                if (unchanged && restoredAt == 0) continue;
                var id = SyncCrypto.Id(key,"settings",path);
                var previous = j.Records.GetValueOrDefault(id);
                if (previous?.Unknown != null) continue;
                // 从未覆盖的默认项只作接收基线。重置已有记录或明确要求覆盖云端时才发送默认值。
                if (previous == null && SyncData.InheritedField(path, settings) && replaceCloud?.Contains(id) != true) continue;
                if (unchanged && (long?)previous?.Body?["at"] >= restoredAt) continue;
                var rec = Local(j,id,"settings",device);
                rec.Body!["k"] = path;
                rec.Body["val"] = WithExtensions(value,old,rec.Body["val"]);
                // 即使没有同步基线，恢复也算当时的一次本机编辑。
                long at = known || restoredAt > 0 ? EditTime(path) : 0;
                if (restoredAt > 0 && (bool?)value == true)
                    at = Math.Max(restoredAt, editTimes.GetValueOrDefault(path));
                rec.Body["at"] = known ? Math.Max(at, (long?)rec.Body["at"] + 1 ?? 0) : at;
            }
            j.Settings = leaves;
            j.LauncherSwitchesRestoredAt = settings.LauncherSwitchesRestoredAt;
        }
        if (options.Usage)
        {
            var own = SyncCrypto.Id(key,"usage",device);
            if (j.Records.GetValueOrDefault(own)?.Unknown != null) return;
            var usage = SyncData.Usage(store.DirectoryPath);
            if (!JsonNode.DeepEquals(j.Usage,usage))
            {
                var rec = Local(j,own,"usage",device);
                foreach(var (name,value) in usage) rec.Body![name] = value?.DeepClone();
                rec.Body!["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                j.Usage = usage;
            }
        }
    }
    long EditTime(string path)
    {
        if (editTimes.TryGetValue(path,out var at)) return at;
        return new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(store.DirectoryPath,"settings.json"))).ToUnixTimeMilliseconds();
    }
    // 只更新本版本认识的子字段。对象型热键或列表条目的扩展字段沿用云端值。
    static JsonNode? WithExtensions(JsonNode? value,JsonNode? known,JsonNode? original)
    {
        if (value is JsonObject fields && original is JsonObject before)
        {
            var result = before.DeepClone().AsObject();
            foreach(var (name,node) in fields) result[name] = WithExtensions(node,known?[name],before[name]);
            return result;
        }
        if (value is JsonArray items && known is JsonArray previous && original is JsonArray raw)
        {
            var result = new JsonArray();
            var knownItems = previous.ToList();
            foreach(var item in items)
            {
                int index = knownItems.FindIndex(v => JsonNode.DeepEquals(v,item) || item is JsonObject obj &&
                    new[]{"Id","Name","Keyword"}.Any(k => obj[k] != null && JsonNode.DeepEquals(obj[k],v?[k])));
                ((IList<JsonNode?>)result).Add(index >= 0 && index < raw.Count ? WithExtensions(item,previous[index],raw[index]) : item?.DeepClone());
            }
            return result;
        }
        return value?.DeepClone();
    }
    static SyncRecord Local(SyncJournal j,string id,string c,string device)
    {
        if (!j.Records.TryGetValue(id,out var rec)) j.Records[id] = rec = new() { Category = c };
        rec.Body ??= new() { ["v"] = 1 };
        rec.Device = device;
        rec.Dirty = true;
        return rec;
    }

    async Task<bool> Initial(SyncJournal j,string owner,byte[] key,string device,SyncOptions options,CancellationToken ct)
    {
        var cloud = new List<JsonObject>();
        string? checkpoint = null;
        long? cloudCursor = null;
        do
        {
            var reply = await Backend.ReadInitialAsync(checkpoint, ct);
            if ((bool?)reply["incomplete"] == true) throw new LibraryError("missing_parent");
            foreach (var node in Rows(reply,"changes")) cloud.Add(node);
            checkpoint = (string)reply["checkpoint"]!;
            cloudCursor = (long?)reply["seq"];
            if ((bool?)reply["more"] != true) break;
        } while(true);
        ct.ThrowIfCancellationRequested();
        if (IsFree) cloud = CurrentHeads(cloud);
        bool switched = j.Account != null && j.Account != owner;
        if (switched && j.Records.Values.Any(r => r.Base > 0 && r.Body != null) && cloud.Count > 0 && choice == null)
        {
            Status(SyncState.Paused,SyncPauseReason.NeedsMergeChoice);
            return false;
        }
        var previous = switched ? j.Records.Values.Where(r => r.Category == "settings" && r.Body != null).ToDictionary(r => (string)r.Body!["k"]!) : null;
        if (switched)
        {
            j.Records.Clear(); j.Settings.Clear(); j.Usage = null; j.LastSuccess = null;
        }
        var mode = j.Overwrite ? SyncMergeChoice.UseLocal : switched ? choice : null;
        var seen = cloud.Select(r => (string)r["id"]!).ToHashSet();
        foreach(var (id,r) in j.Records.ToArray())
        {
            if (IsFree || seen.Contains(id) || r.Unknown != null) continue;
            if (r.Category == "settings" && r.Body?["k"] is {} path && !j.Settings.ContainsKey(path.GetValue<string>())) continue;
            if (r.Category == "settings" && r.Body != null ||
                r.Category == "usage" && id == SyncCrypto.Id(key,"usage",device))
            { r.Base = 0; r.Dirty = true; }
            else if (r.Category is not ("notes" or "clip" or "cliptags" or "control")) j.Records.Remove(id);
        }
        // 全量快照没有墓碑。本机有值但没有对应记录时，让 Capture 用当前值重新建队。
        if (options.Settings)
            foreach(string path in j.Settings.Select(p => p.Key).ToArray())
            {
                string id = SyncCrypto.Id(key,"settings",path);
                if (!seen.Contains(id) && j.Records.GetValueOrDefault(id)?.Body == null) j.Settings.Remove(path);
            }
        Capture(j,key,device,options, mode == SyncMergeChoice.UseLocal ? seen : null);
        if (NotesEnabled(options))
            foreach (var (id, r) in j.Records.ToArray())
            {
                if (IsFree || r.Category != "notes" || seen.Contains(id) || r.Unknown != null) continue;
                if (r.Dirty) r.Base = 0;
                else if (r.Body != null)
                    await Receive(j,new() { ["id"]=id, ["c"]="notes", ["seq"]=0, ["deleted"]=true },key,device,options,new(),ct,initial:true);
            }
        if (mode == SyncMergeChoice.Merge)
            foreach(var r in j.Records.Values.Where(r => r.Category == "settings" && r.Body != null))
            {
                var old = previous!.GetValueOrDefault((string)r.Body!["k"]!);
                r.Body["at"] = old?.Body != null && JsonNode.DeepEquals(old.Body["val"],r.Body["val"]) ? (long?)old.Body["at"] ?? 0 : EditTime((string)r.Body["k"]!);
            }
        var patch = new JsonObject();
        if (mode == SyncMergeChoice.UseCloud && options.Settings)
        {
            var defaults = SyncData.Leaves(store.Defaults);
            foreach(var (path,_) in j.Settings)
            {
                var id = SyncCrypto.Id(key,"settings",path);
                if (!seen.Contains(id)) { patch[path] = defaults[path]?.DeepClone(); j.Records.Remove(id); }
            }
        }
        string own = SyncCrypto.Id(key,"usage",device);
        foreach(var wire in cloud)
        {
            var id = (string)wire["id"]!;
            var c = (string)wire["c"]!;
            if (mode == SyncMergeChoice.UseLocal && Enabled(c,options))
            {
                if (IsFree)
                {
                    if (wire["data"] is {} encrypted)
                    {
                        var payload = JsonNode.Parse(SyncCrypto.Decrypt(key,c,id,encrypted.GetValue<string>()));
                        if ((int?)payload?["v"] != 1 && !(c == "notes" && (int?)payload?["v"] == 2 && payload["definition"] != null)) continue;
                    }
                    if (!j.Records.TryGetValue(id, out var replacement)) j.Records[id] = replacement = new() { Category=c };
                    if (c == "usage" && id != own) replacement.Body = null;
                    replacement.Dirty = true;
                    continue;
                }
                var remote = Decode(wire,key);
                if (remote.Unknown == null && (c == "usage" || remote.Body?["k"] is {} k && j.Settings.ContainsKey((string)k!)))
                {
                    if (!j.Records.TryGetValue(id,out var rec)) j.Records[id] = rec = new() { Category = c };
                    if (rec.Body != null && remote.Body != null)
                        foreach (var (name,value) in remote.Body)
                            if (!rec.Body.ContainsKey(name)) rec.Body[name] = value?.DeepClone();
                    rec.Base = remote.Base; rec.DeleteFirst = true; rec.Dirty = true;
                    continue;
                }
            }
            await Receive(j,wire,key,device,options,patch,ct,initial:true,forceCloud:mode == SyncMergeChoice.UseCloud);
        }
        if (mode == SyncMergeChoice.UseCloud && options.Usage)
        {
            SyncData.ReplaceUsage(store,seen.Contains(own) ? j.Records[own].Body : null);
            j.Usage = SyncData.Usage(store.DirectoryPath);
            if (!seen.Contains(own)) j.Records.Remove(own);
        }
        Apply(j,patch,options,own);
        ct.ThrowIfCancellationRequested();
        j.NotesEnabled = NotesEnabled(options);
        j.ClipboardEnabled = ClipboardEnabled(options); j.SettingsEnabled = options.Settings; j.UsageEnabled = options.Usage;
        j.ClipboardFilesEnabled = j.ClipboardEnabled && options.ClipScope == ClipSyncScope.TextAndImages;
        j.KeyId = IsFree ? LibraryEnvelope.KeyId(key) : CloudKeys.Check(key);
        j.Account = owner; j.Initialized = true; SaveCheckpoint(j, checkpoint!,cloudCursor);
        j.Save(file);
        choice = null;
        return true;
    }
    // 初次接入只合并每条记录尚未被后继取代的版本，历史中间态不写进本机备忘录。
    static List<JsonObject> CurrentHeads(List<JsonObject> rows)
    {
        var heads = new Dictionary<string,List<JsonObject>>();
        foreach (var row in rows)
        {
            string id = (string)row["id"]!;
            if (!heads.TryGetValue(id,out var versions)) heads[id] = versions = [];
            versions.RemoveAll(v => (long?)row["parents"]?[(string)v["dev"]!] >= (long)v["seq"]!);
            versions.Add(row);
        }
        return heads.Values.SelectMany(list => list.OrderBy(r => (string?)r["opId"],StringComparer.Ordinal)).ToList();
    }
    static void SaveCheckpoint(SyncJournal j, string checkpoint, long? cloudCursor)
    {
        j.Checkpoint = checkpoint;
        if (cloudCursor.HasValue) j.Cursor = cloudCursor.Value;
    }
    static string? Checkpoint(SyncJournal j) => j.Checkpoint ?? (j.Cursor == 0 ? null : j.Cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));
    static IEnumerable<JsonObject> Rows(JsonObject reply,string name) =>
        (reply[name] as JsonArray ?? []).Select(n => n!.AsObject());
    static SyncRecord Decode(JsonObject wire,byte[] key)
    {
        string c = (string)wire["c"]!, id = (string)wire["id"]!;
        var rec = new SyncRecord { Category = c, Device = (string?)wire["dev"] ?? "", Base = (long)wire["seq"]! };
        if (c is not ("usage" or "settings")) rec.Unknown = wire.DeepClone().AsObject();
        else if ((bool?)wire["deleted"] != true)
        {
            rec.Body = JsonNode.Parse(SyncCrypto.Decrypt(key,c,id,(string)wire["data"]!))!.AsObject();
            if ((int?)rec.Body["v"] != 1) { rec.Unknown = wire.DeepClone().AsObject(); rec.Body = null; }
            else if (c == "settings" && SyncCrypto.Id(key,c,(string)rec.Body["k"]!) != id)
                throw new InvalidDataException();
        }
        return rec;
    }
    async Task Receive(SyncJournal j,JsonObject wire,byte[] key,string device,SyncOptions options,JsonObject patch,CancellationToken ct,bool initial = false,bool forceCloud = false)
    {
        string id = (string)wire["id"]!;
        string category = (string)wire["c"]!;
        if (IsFree && (category is "clip" or "cliptags" or "control" ||
            category is "notes" or "settings" or "usage" && !Enabled(category,options))) return;
        var old = j.Records.GetValueOrDefault(id);
        string? writer = (string?)wire["dev"];
        var applied = old?.Applied;
        if (IsFree && writer != null && (long?)applied?[writer] >= (long)wire["seq"]!) return;
        await MergeRecord(j, wire, key, device, options, patch, ct, initial, forceCloud);
        if (IsFree && writer != null && j.Records.TryGetValue(id,out var updated))
        {
            updated.Applied = applied ?? new JsonObject();
            updated.Applied[writer] = (long)wire["seq"]!;
        }
    }
    async Task MergeRecord(SyncJournal j,JsonObject wire,byte[] key,string device,SyncOptions options,JsonObject patch,CancellationToken ct,bool initial,bool forceCloud)
    {
        string id = (string)wire["id"]!;
        if (categories.TryGetValue((string)wire["c"]!,out var handler) && handler.Enabled(options))
        {
            await handler.Receive(j,wire,key,initial,ct);
            return;
        }
        if ((string?)wire["c"] == "notes") return;
        var remote = Decode(wire,key);
        j.Records.TryGetValue(id,out var local);
        if (!IsFree && !initial && local != null && local.Base >= remote.Base) return;
        if (IsFree && (string?)wire["opId"] == local?.Operation && local?.Operation != null) return;
        if (IsFree)
        {
            remote.Operation = (string?)wire["opId"];
            remote.Writer = (string?)wire["dev"];
        }
        var c = remote.Category;
        bool concurrent = IsFree && local?.Writer is {} prev && ((long?)wire["parents"]?[prev] ?? 0) < local.Base;
        if (concurrent && c == "usage" && local!.Body?["counts"] is JsonObject existing && remote.Body?["counts"] is JsonObject merged)
            foreach (var (name,count) in existing) merged[name] = Math.Max((int?)merged[name] ?? 0,(int)count!);
        if (local != null && (local.Dirty || (!initial || concurrent) && c == "settings" && remote.Body != null && local.Body != null) && !forceCloud && remote.Unknown == null)
        {
            long left = (long?)local.Body?["at"] ?? 0, right = (long?)remote.Body?["at"] ?? 0;
            if (local.DeleteFirst || c == "usage" && id == SyncCrypto.Id(key,c,device) ||
                c == "settings" && (!initial || concurrent || left > 0) && (left > right || left == right && string.CompareOrdinal(local.Device,remote.Device)>0))
            {
                if (!IsFree || !concurrent)
                {
                    local.Base = remote.Base;
                    local.Dirty = true;
                }
                if (remote.Body != null && local.Body != null)
                {
                    foreach(var (name,value) in remote.Body)
                        if (!local.Body.ContainsKey(name)) local.Body[name] = value?.DeepClone();
                    if (c == "settings" && (string?)local.Body["k"] is {} pathKey)
                        local.Body["val"] = WithExtensions(local.Body["val"],j.Settings[pathKey],remote.Body["val"]);
                }
                return;
            }
        }
        j.Records[id] = remote;
        if (c != "settings" || !options.Settings || remote.Unknown != null) return;
        var path = (string?)(remote.Body ?? local?.Body)?["k"];
        if (path == null || !j.Settings.ContainsKey(path)) return;
        patch[path] = (remote.Body == null ? SyncData.Leaves(store.Defaults)[path] : remote.Body["val"])?.DeepClone();
    }
    void Apply(SyncJournal j,JsonObject patch,SyncOptions options,string own)
    {
        if (patch.Count > 0)
            store.UpdateFromSync(current =>
            {
                var now = SyncData.Leaves(current);
                var safe = new JsonObject();
                foreach(var (path,value) in patch)
                {
                    if (!JsonNode.DeepEquals(now[path],j.Settings[path])) continue;
                    if (!JsonNode.DeepEquals(now[path],value)) safe[path] = value?.DeepClone();
                    j.Settings[path] = value?.DeepClone();
                }
                if (safe.Count == 0) return current;
                var next = SyncData.Apply(current,safe);
                var projected = SyncData.Leaves(next);
                foreach(var (path,_) in safe) j.Settings[path] = projected[path]?.DeepClone();
                return next;
            });
        if (!options.Usage) return;
        var counts = new Dictionary<string,int>();
        var commands = new List<string>();
        foreach(var (id,r) in j.Records.OrderByDescending(p => (long?)p.Value.Body?["at"] ?? 0))
        {
            if (id == own || r.Category != "usage" || r.Body == null) continue;
            foreach(var (item,count) in r.Body["counts"]?.AsObject() ?? new())
                counts[item] = (int)Math.Clamp(counts.GetValueOrDefault(item) + (long)count!,0,int.MaxValue);
            foreach(var raw in r.Body["history"]?.AsArray() ?? []) if ((string?)raw is {} s) commands.Add(s);
        }
        store.OtherCounts = counts;
        store.OtherCommands = commands.Distinct(StringComparer.Ordinal).ToArray();
    }
    void FlushLocal(string owner, byte[] key, string device, SyncOptions options)
    {
        if (!File.Exists(file)) return;
        var durable = SyncJournal.Read(file);
        if (!durable.Initialized || durable.Account != owner) return;
        // 从上次完整落盘的检查点重新采集，轮次中途取消不能保存已前进一半的合并状态。
        Capture(durable,key,device,options);
        durable.Save(file);
    }
    // Pane 云单条记录上限（按解码后的密文算），见 docs/cloud-sync-api.md「推送」。超过时服务端整批回 413 too_large。
    // 网盘和 WebDAV 没有这个限制。
    static int RecordLimit(string category) => category switch { "usage" => 512 * 1024, _ => 64 * 1024 };
    async Task Exchange(SyncJournal j,byte[] key,string device,SyncOptions options,bool forceUsage,CancellationToken ct)
    {
        // 超过单条上限的记录本轮留在本机，不能让它拖住整批；下一轮重新编码后再判断。
        var oversized = new HashSet<SyncRecord>(ReferenceEqualityComparer.Instance);
        bool Eligible(SyncRecord r)
        {
            if(!r.Dirty || !Enabled(r.Category,options) || oversized.Contains(r))return false;
            if(r.Category=="clip" && r.Body!=null && (options.ClipScope==ClipSyncScope.Text && (string?)r.Body["kind"]=="Image" ||
                r.LocalProgram!=null && options.ExcludedApps?.Contains(r.LocalProgram,StringComparer.OrdinalIgnoreCase)==true))return false;
            return r.Category!="usage" || forceUsage || Environment.TickCount64>=Interlocked.Read(ref usageDue);
        }
        bool more;
        do
        {
            ct.ThrowIfCancellationRequested();
            if (j.Pending == null) Capture(j,key,device,options);
            j.Save(file);
            var batch = new JsonArray();
            var pending = j.Records.Where(p => Eligible(p.Value)).OrderBy(p=>p.Value.Category=="clip" && ((bool?)p.Value.Body?["pinned"]==true || p.Value.Body?["tags"] is JsonArray {Count:>0})?0:p.Value.Category=="control"?1:2);
            bool deleting = pending.Any(p => p.Value.DeleteFirst);
            int bytes = 0;
            foreach(var (id,r) in pending.Where(p => j.Pending == null && (!deleting || p.Value.DeleteFirst)).Take(j.Overwrite ? int.MaxValue : 500))
            {
                JsonObject change = new() { ["id"] = id, ["c"] = r.Category, ["base"] = r.Base };
                if (categories.TryGetValue(r.Category,out var handler))
                {
                    // 编码时会上传块并把块 id 写进记录。中途失败也先存下已上传的，下一轮复用，不换新 id 重传。
                    try { change = await handler.Encode(id,r,key,ct); }
                    catch { if (options.Clipboard) j.Save(file); throw; }
                }
                else if (r.DeleteFirst || r.Body == null) change["deleted"] = true;
                else change["data"] = SyncCrypto.Encrypt(key,r.Category,id,r.Body.ToJsonString());
                if (!IsFree && (string?)change["data"] is {} data && CloudKeys.Decode(data).Length > RecordLimit(r.Category))
                {
                    oversized.Add(r);
                    continue;
                }
                bytes +=((string?)change["data"])?.Length + 128 ?? 128;
                if (!j.Overwrite && bytes > 4*1024*1024-1024 && batch.Count != 0) break;
                ((IList<JsonNode?>)batch).Add(change);
            }
            if(batch.Count>0 && options.Clipboard)j.Save(file);
            var reply = await Backend.ExchangeAsync(batch, Checkpoint(j), ct);
            ct.ThrowIfCancellationRequested();
            foreach(var accepted in Rows(reply,"accepted"))
            {
                string acceptedId = (string)accepted["id"]!;
                var r = j.Records[acceptedId];
                bool editedAfterSend = j.Pending?["snapshots"] is JsonObject snapshots && snapshots.TryGetPropertyValue(acceptedId,out var sent) && !JsonNode.DeepEquals(sent,r.Body);
                r.Base = (long)accepted["seq"]!;
                r.Device = device;
                if ((string?)accepted["opId"] is {} op)
                {
                    r.Operation = op; r.Writer = device; r.WriterName = Environment.MachineName;
                    (r.Applied ??= new JsonObject())[device] = r.Base;
                }
                if(r.Category=="clip")AcknowledgeClip((string)accepted["id"]!,r);
                if (r.Category == "notes") r.NoteBaseHash = NotesCategory.TextHash(editedAfterSend ? j.Pending!["snapshots"]![acceptedId] as JsonObject : r.Body);
                r.Dirty = editedAfterSend || r.DeleteFirst && r.Body != null;
                r.DeleteFirst = false;
            }
            Capture(j,key,device,options);
            var patch = new JsonObject();
            foreach(var wire in Rows(reply,"conflicts").Concat(Rows(reply,"changes"))) await Receive(j,wire,key,device,options,patch,ct);
            foreach(var rejected in Rows(reply,"rejected"))
            {
                if (!categories.TryGetValue((string)rejected["c"]!,out var handler)) throw new InvalidDataException();
                handler.Rejected(j,rejected);
            }
            Apply(j,patch,options,SyncCrypto.Id(key,"usage",device));
            ct.ThrowIfCancellationRequested();
            SaveCheckpoint(j, (string)reply["checkpoint"]!, (long?)reply["seq"]);
            j.Pending = null;
            j.Overwrite = false;
            j.Save(file);
            more = (bool?)reply["more"] == true || j.Records.Values.Any(Eligible);
        } while(more);
    }
}
