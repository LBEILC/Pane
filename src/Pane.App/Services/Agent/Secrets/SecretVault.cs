using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Ai;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>
/// 密钥库取剪贴板条目的来源（任务 200 5.4、7.2）。产品里由 ClipboardSecretSource 接 ClipboardHistory；
/// 测试换成假的。只在 Pane 进程内用，不在界面契约里。
/// </summary>
internal interface ISecretClipSource
{
    /// <summary>剪贴板能力此刻是否启用（用户的选择）。停用时 --from-clip 报 module_disabled。</summary>
    bool Enabled { get; }
    /// <summary>等剪贴板历史就绪，最多 timeout。就绪返回 true；剪贴板能力停用或超时返回 false。</summary>
    Task<bool> WaitReadyAsync(TimeSpan timeout, CancellationToken token);
    /// <summary>取条目，并保证带当前版本的敏感识别结果（6.6 当场识别兜底）。不存在、历史没就绪时返回 null。</summary>
    ClipEntry? Evaluate(string id);
    /// <summary>从剪贴板历史删除这条（固定的、有标签的也删；同步开着时跟着删其他设备上的这条）。</summary>
    void Remove(string id);
}

/// <summary>按引用存入时给的字段。null 表示这次没给（--replace 时保留原值；新建时 Type 按片段 kind 推断）。</summary>
internal sealed record SecretFields(string Name, SecretType? Type = null, string? Service = null, string? Description = null,
    string? Endpoint = null, IReadOnlyList<string>? Tags = null, SecretPermission? Permission = null);

/// <param name="Clip">取值的剪贴板条目（调用记录用）。</param><param name="Replaced">覆盖了已有的同名密钥。</param>
internal sealed record SecretClipResult(SecretInfo Info, string TypeText, bool ClipRemoved, ClipEntry Clip, bool Replaced);

/// <param name="Replaced">覆盖了已有的同名密钥。</param>
internal sealed record SecretMemoResult(SecretInfo Info, string TypeText, bool Replaced);

/// <summary>
/// 密钥库（任务 200 第七节）：&lt;数据目录&gt;\agent\vault.json 存元数据（明文 JSON，原子写），secrets\&lt;Id&gt; 存值（SecretStore，当前用户 DPAPI）。
/// 界面（PANE-99）和命令处理共用一个实例。能力启用时 Load、停用时 Unload（卸下内存）；不同步、不导出。
/// 所有写操作在调用线程同步完成，内部一把锁串行化。
/// </summary>
internal sealed class SecretVault : ISecretVault
{
    public const int MinValue = 8, MaxValue = 16384, MaxDescription = 200;
    const int FileVersion = 1;

    /// <summary>一条记录：契约里的元数据，加上读到时的原始字符串（不认识的类型、档位、来源原样写回）和不认识的字段。</summary>
    sealed record Item(SecretInfo Info, string TypeText, string PermissionText, string OriginText, JsonObject? Extra);

    readonly string directory;
    readonly SecretStore values;
    readonly ISecretClipSource? clips;
    readonly Func<DateTimeOffset> clock;
    readonly Func<string> newId;
    readonly object gate = new();
    List<Item> items = [];
    List<JsonNode> unreadable = [];   // 缺 id / name 的记录：不展示，原样写回
    JsonObject? extraRoot;
    bool active, loaded;
    string? loadProblem;

    /// <summary>测试用：vault.json 的临时文件写完、替换之前调用（抛异常模拟写到一半中断）。</summary>
    internal Action<string>? BeforeCommit { get; set; }

    /// <param name="agentDirectory">&lt;数据目录&gt;\agent。</param>
    /// <param name="clips">剪贴板来源；null 时 AddFromClip 一律 ClipNotFound。</param>
    public SecretVault(string agentDirectory, ISecretClipSource? clips, Func<DateTimeOffset>? clock = null, Func<string>? newId = null)
    {
        directory = agentDirectory;
        values = new SecretStore(Path.Combine(agentDirectory, "secrets"));
        this.clips = clips;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.newId = newId ?? NewId;
    }

    public string DirectoryPath => directory;
    string VaultPath => Path.Combine(directory, "vault.json");

    /// <summary>已加载（能力启用中）。</summary>
    public bool Active { get { lock (gate) return active; } }
    /// <summary>加载失败的原因（读 vault.json 出错）；这时列表为空、写操作报 Storage，下次操作重试。</summary>
    public string? LoadProblem { get { lock (gate) return loadProblem; } }

    public event EventHandler? Changed;

    // ---------------- 生命周期（任务 200 第九节） ----------------

    /// <summary>能力启用：读入元数据。已加载时什么也不做。</summary>
    public void Load()
    {
        bool changed;
        lock (gate)
        {
            if (active && loaded) return;
            active = true;
            changed = TryLoadLocked();
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>能力停用：卸下内存里的元数据。文件保留。</summary>
    public void Unload()
    {
        bool changed;
        lock (gate)
        {
            changed = active && items.Count > 0;
            active = false; loaded = false; loadProblem = null;
            items = []; unreadable = []; extraRoot = null;
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    bool TryLoadLocked()
    {
        try
        {
            items = []; unreadable = []; extraRoot = null;
            if (File.Exists(VaultPath))
            {
                byte[] bytes = File.ReadAllBytes(VaultPath);
                JsonObject root;
                try { root = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException("not an object"); } // 不翻译：内部异常
                catch (JsonException)
                {
                    // 损坏的元数据不覆盖：挪到 vault.json.broken 留底，从空库开始（值文件都还在 secrets\）。
                    File.Move(VaultPath, VaultPath + ".broken", true);
                    root = [];
                }
                ReadRoot(root);
            }
            loaded = true; loadProblem = null;
            return items.Count > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            items = []; unreadable = []; extraRoot = null;
            loaded = false; loadProblem = error.Message;
            return false;
        }
    }

    /// <summary>没加载抛 InvalidOperationException；读不了 vault.json 抛 Storage（先重试一次）。</summary>
    internal void EnsureReady() { lock (gate) EnsureReadyLocked(); }

    void EnsureReadyLocked()
    {
        if (!active) throw new InvalidOperationException("密钥库未加载（Agent 接口未启用）"); // 不翻译：调用错误
        if (!loaded) TryLoadLocked();
        if (!loaded) throw Problem(SecretProblem.Storage, Format(Strings.Agent_StorageFailed_Message, loadProblem ?? ""));
    }

    // ---------------- 读 ----------------

    /// <summary>读 vault.json 失败过（LoadProblem 不为空）时先重试一次：界面「重试」就是重新取列表（PANE-98）。</summary>
    public IReadOnlyList<SecretInfo> All
    {
        get
        {
            lock (gate)
            {
                if (active && !loaded) TryLoadLocked();
                return active && loaded ? items.Select(i => i.Info).ToArray() : [];
            }
        }
    }

    /// <summary>按名字找（不分大小写），没有返回 null。没加载抛 InvalidOperationException，读不了 vault.json 抛 Storage。</summary>
    public SecretInfo? Find(string name)
    {
        lock (gate)
        {
            EnsureReadyLocked();
            return items.FirstOrDefault(i => SameName(i.Info.Name, name))?.Info;
        }
    }

    /// <summary>命令输出用：类型的原始字符串（不认识的值原样给出）、来源的原始字符串。</summary>
    internal (string Type, string Origin) Texts(string id)
    {
        lock (gate)
        {
            var item = items.FirstOrDefault(i => i.Info.Id == id);
            return item == null ? ("", "") : (item.TypeText, item.OriginText);
        }
    }

    public string Reveal(string id) => ReadValue(id);

    /// <summary>secret test 的网络部分（PANE-109，SecretCommands.Register 时接上）；没接时 TestAsync 抛 NotSupportedException。</summary>
    internal SecretTester? Tester { get; set; }

    /// <summary>
    /// 界面「测试」（PANE-109，任务 200 5.4 的表，默认超时 15 秒）：用户自己点的，不弹确认、不记调用记录、不更新 LastUsed。
    /// 没有这条抛 NotFound，解不开抛 Unreadable；没有对应规则返回 Unsupported。
    /// </summary>
    public async Task<SecretTestResult> TestAsync(string id, CancellationToken cancellationToken)
    {
        var tester = Tester ?? throw new NotSupportedException();
        SecretInfo info;
        lock (gate)
        {
            EnsureReadyLocked();
            info = items.FirstOrDefault(i => i.Info.Id == id)?.Info ?? throw Problem(SecretProblem.NotFound, Format(Strings.Agent_SecretNotFound_Message, id));
        }
        string value = ReadValue(id);
        return (await tester.RunAsync(info, value, TimeSpan.FromSeconds(SecretTester.DefaultTimeout), cancellationToken).ConfigureAwait(false)).Result;
    }

    /// <summary>值能否解开（界面预检）：解开后立即丢弃。没有这条、没加载、读不出 vault.json 都返回 false。</summary>
    public bool CanReveal(string id)
    {
        lock (gate)
        {
            if (!active || !loaded || items.All(i => i.Info.Id != id)) return false;
            return values.TryRead(id, out _) == SecretReadStatus.Ok;
        }
    }

    /// <summary>取明文（Reveal、以后的 secret get / run 用）。没有这条抛 NotFound；值文件没有、解不开、读不了抛 Unreadable。</summary>
    internal string ReadValue(string id)
    {
        lock (gate)
        {
            EnsureReadyLocked();
            var item = items.FirstOrDefault(i => i.Info.Id == id) ?? throw Problem(SecretProblem.NotFound, Format(Strings.Agent_SecretNotFound_Message, id));
            if (values.TryRead(id, out string? value) == SecretReadStatus.Ok) return value!;
            throw Problem(SecretProblem.Unreadable, Strings.Agent_SecretUnreadable_Message);
        }
    }

    /// <summary>get、run、test 成功取值后更新 LastUsed（PANE-107 / 109 用）。写盘失败不影响取值，不抛异常。</summary>
    internal void MarkUsed(string id)
    {
        lock (gate)
        {
            if (!active || !loaded) return;
            int index = items.FindIndex(i => i.Info.Id == id);
            if (index < 0) return;
            var before = items[index];
            items[index] = before with { Info = before.Info with { LastUsed = clock() } };
            try { SaveLocked(); }
            catch (SecretVaultException) { items[index] = before; return; }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 写（界面） ----------------

    public SecretInfo Add(SecretDraft draft, string value)
    {
        var fields = FromDraft(draft);
        value = (value ?? "").Trim();
        CheckValue(value);
        return Create(fields, draft.Type, value, HintFor(draft.Type, value), SecretOrigin.Manual, null, null);
    }

    public SecretFromClip AddFromClip(SecretDraft draft, string clipId, int? part, bool? removeClip)
    {
        var result = AddFromClip(FromDraft(draft), clipId, part, removeClip, SecretOrigin.Clipboard, null, false);
        return new(result.Info, result.ClipRemoved);
    }

    public SecretInfo Update(string id, SecretDraft draft)
    {
        var fields = FromDraft(draft);
        SecretInfo result;
        lock (gate)
        {
            EnsureReadyLocked();
            int index = items.FindIndex(i => i.Info.Id == id);
            if (index < 0) throw Problem(SecretProblem.NotFound, Format(Strings.Agent_SecretNotFound_Message, draft.Name));
            if (items.Any(i => i.Info.Id != id && SameName(i.Info.Name, fields.Name)))
                throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
            var before = items[index];
            var info = before.Info with
            {
                Name = fields.Name, Type = draft.Type, Permission = draft.Permission, Modified = clock(),
                Service = fields.Service, Description = fields.Description, Endpoint = fields.Endpoint, Tags = fields.Tags ?? [],
            };
            // 界面把不认识的类型、档位显示成 Other / Confirm；没改的话原值保留。
            items[index] = before with
            {
                Info = info,
                TypeText = draft.Type == before.Info.Type ? before.TypeText : TypeText(draft.Type),
                PermissionText = draft.Permission == before.Info.Permission ? before.PermissionText : PermissionText(draft.Permission),
            };
            Sort();
            SaveOrRollback(() => { items[items.FindIndex(i => i.Info.Id == id)] = before; Sort(); });
            result = info;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void ReplaceValue(string id, string value)
    {
        value = (value ?? "").Trim();
        CheckValue(value);
        lock (gate)
        {
            EnsureReadyLocked();
            var item = items.FirstOrDefault(i => i.Info.Id == id) ?? throw Problem(SecretProblem.NotFound, Format(Strings.Agent_SecretNotFound_Message, id));
            ReplaceLocked(item, value, HintFor(item.Info.Type, value), item.Info with { });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(string id)
    {
        lock (gate)
        {
            EnsureReadyLocked();
            int index = items.FindIndex(i => i.Info.Id == id);
            if (index < 0) return;
            var before = items[index];
            items.RemoveAt(index);
            SaveOrRollback(() => { items.Add(before); Sort(); });
            // 元数据已经不指向它了；删值文件失败只留下一个孤立的加密文件，不影响使用。
            try { values.Store(id, null); }
            catch (SecretStoreException) { }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------------- 写（按引用存入，任务 200 5.4） ----------------

    /// <summary>
    /// 从剪贴板条目存入。取值：指定 part 取第 part 个片段；只有一个片段取它；没有片段取去掉首尾空白的整段正文；多个片段没给 part 抛 PartRequired。
    /// 条目整段就是这个值（单片段或无片段）时默认删除条目，还有别的片段时默认保留；removeClip 强制。
    /// replace：同名已存在时覆盖值，只更新 fields 里给了的元数据，Origin、CreatedBy 不变。
    /// </summary>
    internal SecretClipResult AddFromClip(SecretFields fields, string clipId, int? part, bool? removeClip, SecretOrigin origin, string? createdBy, bool replace)
    {
        fields = Normalize(fields);
        lock (gate)
        {
            EnsureReadyLocked();
            if (!replace && items.Any(i => SameName(i.Info.Name, fields.Name)))
                throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
        }
        var (clip, value, kind, partCount) = TakeFromClip(clipId, part);
        string hint = kind != null ? SensitiveHint.ForPart(kind, value) : SensitiveHint.ForWholeText(value);
        bool remove = removeClip ?? partCount <= 1;

        SecretInfo info; string typeText; bool replaced;
        lock (gate)
        {
            EnsureReadyLocked();
            var existing = items.FirstOrDefault(i => SameName(i.Info.Name, fields.Name));
            if (existing != null && !replace) throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
            if (existing == null)
            {
                var type = fields.Type ?? InferType(kind);
                info = CreateLocked(fields, type, value, hint, origin, createdBy, clipId);
                typeText = TypeText(type);
                replaced = false;
            }
            else
            {
                var updated = existing.Info with
                {
                    Type = fields.Type ?? existing.Info.Type,
                    Service = fields.Service ?? existing.Info.Service,
                    Description = fields.Description ?? existing.Info.Description,
                    Endpoint = fields.Endpoint ?? existing.Info.Endpoint,
                    Tags = fields.Tags ?? existing.Info.Tags,
                    SourceRef = clipId,
                };
                info = ReplaceLocked(existing, value, hint, updated);
                typeText = items.First(i => i.Info.Id == info.Id).TypeText;
                replaced = true;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        bool removed = false;
        if (remove)
        {
            // 系统剪贴板当前的内容不动，只删历史里的这条。删失败不影响已存入的密钥。
            try { clips!.Remove(clipId); removed = clips.Evaluate(clipId) == null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return new(info, typeText, removed, clip, replaced);
    }

    /// <summary>
    /// 从剪贴板条目取值，不存入、不删条目（secret add --from-clip 与 secret run --from-clip … --as 共用，任务 200 5.4、7.6）。
    /// 取值：指定 part 取第 part 个片段；只有一个片段取它；没有片段取去掉首尾空白的整段正文；多个片段没给 part 抛 PartRequired。
    /// 值要 8～16384 个字符、不含 NUL（含 NUL 抛 ValueHasNul）。Kind 是所取片段的 kind，取整段时为 null；PartCount 是条目的片段数。
    /// 不要求密钥库已加载（--as 的值不进密钥库）。
    /// </summary>
    internal (ClipEntry Clip, string Value, string? Kind, int PartCount) TakeFromClip(string clipId, int? part)
    {
        var clip = clips?.Evaluate(clipId) ?? throw Problem(SecretProblem.ClipNotFound, Format(Strings.Agent_ClipNotFound_Message, clipId));
        if (clip.Kind is not (ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color))
            throw Problem(SecretProblem.ClipNotText, Strings.Agent_ClipNotText_Message);
        string text = clip.Text ?? "";
        var parts = clip.Sensitivity is { Sensitive: true } sensitivity ? sensitivity.Parts : [];
        var (value, kind) = TakeFromParts(text, parts, part);
        return (clip, value, kind, parts.Count);
    }

    /// <summary>
    /// 从备忘录存入（任务 200 5.4、6.7）：取值规则同 --from-clip，备忘录原文不改，Origin = AgentMemo。
    /// </summary>
    internal SecretMemoResult AddFromMemo(SecretFields fields, Note note, IReadOnlyList<SensitivePart> parts, int? part, string? createdBy, bool replace)
    {
        fields = Normalize(fields);
        lock (gate)
        {
            EnsureReadyLocked();
            if (!replace && items.Any(i => SameName(i.Info.Name, fields.Name)))
                throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
        }
        var (value, kind) = TakeFromParts(note.Text ?? "", parts, part);
        string hint = kind != null ? SensitiveHint.ForPart(kind, value) : SensitiveHint.ForWholeText(value);

        SecretInfo info; string typeText; bool replaced;
        lock (gate)
        {
            EnsureReadyLocked();
            var existing = items.FirstOrDefault(i => SameName(i.Info.Name, fields.Name));
            if (existing != null && !replace) throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
            if (existing == null)
            {
                var type = fields.Type ?? InferType(kind);
                info = CreateLocked(fields, type, value, hint, SecretOrigin.AgentMemo, createdBy, note.Id);
                typeText = TypeText(type);
                replaced = false;
            }
            else
            {
                var updated = existing.Info with
                {
                    Type = fields.Type ?? existing.Info.Type,
                    Service = fields.Service ?? existing.Info.Service,
                    Description = fields.Description ?? existing.Info.Description,
                    Endpoint = fields.Endpoint ?? existing.Info.Endpoint,
                    Tags = fields.Tags ?? existing.Info.Tags,
                    SourceRef = note.Id,
                };
                info = ReplaceLocked(existing, value, hint, updated);
                typeText = items.First(i => i.Info.Id == info.Id).TypeText;
                replaced = true;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return new(info, typeText, replaced);
    }

    internal static (string Value, string? Kind) TakeFromParts(string text, IReadOnlyList<SensitivePart> parts, int? part)
    {
        string value; string? kind;
        if (part != null || parts.Count == 1)
        {
            int index = part ?? 1;
            if (index < 1 || index > parts.Count || parts[index - 1] is not { } chosen || chosen.Start < 0 || chosen.Start + chosen.Length > text.Length)
                throw Problem(SecretProblem.PartNotFound, Format(Strings.Agent_PartNotFound_Message, index), parts);
            value = text.Substring(chosen.Start, chosen.Length).Trim();
            kind = chosen.Kind;
        }
        else if (parts.Count > 1) throw Problem(SecretProblem.PartRequired, Format(Strings.Agent_PartRequired_Message, parts.Count), parts);
        else { value = text.Trim(); kind = null; }
        CheckValue(value);
        return (value, kind);
    }

    // ---------------- 内部 ----------------

    SecretInfo Create(SecretFields fields, SecretType type, string value, string hint, SecretOrigin origin, string? createdBy, string? sourceRef)
    {
        SecretInfo info;
        lock (gate)
        {
            EnsureReadyLocked();
            if (items.Any(i => SameName(i.Info.Name, fields.Name)))
                throw Problem(SecretProblem.NameTaken, Format(Strings.Agent_SecretExists_Message, fields.Name));
            info = CreateLocked(fields, type, value, hint, origin, createdBy, sourceRef);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return info;
    }

    SecretInfo CreateLocked(SecretFields fields, SecretType type, string value, string hint, SecretOrigin origin, string? createdBy, string? sourceRef)
    {
        string id;
        do id = newId(); while (items.Any(i => i.Info.Id == id));
        var now = clock();
        var permission = fields.Permission ?? SecretPermission.Direct;
        var info = new SecretInfo(id, fields.Name, type, hint, permission, origin, now, now)
        {
            Service = fields.Service, Description = fields.Description, Endpoint = fields.Endpoint, Tags = fields.Tags ?? [],
            CreatedBy = createdBy, SourceRef = sourceRef,
        };
        // 先写值、再写元数据：元数据写不进去时删掉刚写的值，库保持原样。
        StoreValue(id, value);
        items.Add(new Item(info, TypeText(type), PermissionText(permission), OriginText(origin), null));
        Sort();
        SaveOrRollback(() =>
        {
            items.RemoveAll(i => i.Info.Id == id);
            try { values.Store(id, null); } catch (SecretStoreException) { }
        });
        return info;
    }

    /// <summary>换值并更新元数据。元数据写不进去时把值文件还原成原来的密文。</summary>
    SecretInfo ReplaceLocked(Item item, string value, string hint, SecretInfo updated)
    {
        string path = Path.Combine(directory, "secrets", item.Info.Id);
        byte[]? previous = null;
        try { if (File.Exists(path)) previous = File.ReadAllBytes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw Problem(SecretProblem.Storage, Format(Strings.Agent_StorageFailed_Message, error.Message)); }
        StoreValue(item.Info.Id, value);
        var info = updated with { Hint = hint, Modified = clock() };
        int index = items.FindIndex(i => i.Info.Id == item.Info.Id);
        items[index] = item with { Info = info, TypeText = info.Type == item.Info.Type ? item.TypeText : TypeText(info.Type) };
        Sort();
        SaveOrRollback(() =>
        {
            items[items.FindIndex(i => i.Info.Id == item.Info.Id)] = item; Sort();
            try { if (previous != null) { File.WriteAllBytes(path + ".tmp", previous); File.Move(path + ".tmp", path, true); } }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        });
        return info;
    }

    void StoreValue(string id, string value)
    {
        try { values.Store(id, value); }
        catch (SecretStoreException error) { throw Problem(SecretProblem.Storage, Format(Strings.Agent_StorageFailed_Message, error.Message)); }
    }

    void SaveOrRollback(Action rollback)
    {
        try { SaveLocked(); }
        catch { rollback(); throw; }
    }

    /// <summary>原子写：先写 vault.json.tmp 并刷到盘，再替换 vault.json。中途失败时 vault.json 仍是上一版。</summary>
    void SaveLocked()
    {
        string temporary = VaultPath + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                    WriteRoot(writer);
                stream.Flush(true);
            }
            BeforeCommit?.Invoke(temporary);
            File.Move(temporary, VaultPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Problem(SecretProblem.Storage, Format(Strings.Agent_StorageFailed_Message, error.Message));
        }
    }

    void Sort() => items.Sort((a, b) =>
    {
        int order = StringComparer.OrdinalIgnoreCase.Compare(a.Info.Name, b.Info.Name);
        return order != 0 ? order : StringComparer.Ordinal.Compare(a.Info.Name, b.Info.Name);
    });

    // ---------------- vault.json ----------------

    static readonly string[] knownFields =
        ["id", "name", "type", "hint", "permission", "origin", "created", "modified", "service", "description", "endpoint", "tags", "allow_sync", "last_used", "created_by", "source_ref"];

    void ReadRoot(JsonObject root)
    {
        if (root["secrets"] is JsonArray list)
            foreach (var node in list)
            {
                if (node is JsonObject entry && ReadItem(entry) is { } item && !items.Any(i => i.Info.Id == item.Info.Id || SameName(i.Info.Name, item.Info.Name)))
                    items.Add(item);
                else if (node != null) unreadable.Add(node.DeepClone());
            }
        var extra = new JsonObject();
        foreach (var (key, value) in root)
            if (key is not ("version" or "secrets")) extra[key] = value?.DeepClone();
        extraRoot = extra.Count > 0 ? extra : null;
        Sort();
    }

    static Item? ReadItem(JsonObject entry)
    {
        string? id = Text(entry, "id"), name = Text(entry, "name");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || !SecretNames.Valid(name)) return null;
        string typeText = Text(entry, "type") ?? "api_key", permissionText = Text(entry, "permission") ?? "direct", originText = Text(entry, "origin") ?? "manual";
        var created = Time(entry, "created") ?? DateTimeOffset.MinValue;
        var info = new SecretInfo(id, name, ParseType(typeText), Text(entry, "hint") ?? SensitiveHint.Masked, ParsePermission(permissionText),
            ParseOrigin(originText), created, Time(entry, "modified") ?? created)
        {
            Service = Text(entry, "service"), Description = Text(entry, "description"), Endpoint = Text(entry, "endpoint"),
            Tags = entry["tags"] is JsonArray tags ? tags.Select(t => t is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>().ToArray() : [],
            AllowSync = entry["allow_sync"] is JsonValue sync && sync.TryGetValue(out bool allow) && allow,
            LastUsed = Time(entry, "last_used"), CreatedBy = Text(entry, "created_by"), SourceRef = Text(entry, "source_ref"),
        };
        var extra = new JsonObject();
        foreach (var (key, value) in entry)
            if (!knownFields.Contains(key)) extra[key] = value?.DeepClone();
        return new Item(info, typeText, permissionText, originText, extra.Count > 0 ? extra : null);
    }

    void WriteRoot(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteNumber("version", FileVersion);
        w.WriteStartArray("secrets");
        foreach (var item in items)
        {
            var info = item.Info;
            w.WriteStartObject();
            w.WriteString("id", info.Id);
            w.WriteString("name", info.Name);
            w.WriteString("type", item.TypeText);
            w.WriteString("hint", info.Hint);
            w.WriteString("permission", item.PermissionText);
            w.WriteString("origin", item.OriginText);
            w.WriteString("created", info.Created.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("modified", info.Modified.ToString("O", CultureInfo.InvariantCulture));
            Optional(w, "service", info.Service);
            Optional(w, "description", info.Description);
            Optional(w, "endpoint", info.Endpoint);
            w.WriteStartArray("tags"); foreach (var tag in info.Tags) w.WriteStringValue(tag); w.WriteEndArray();
            w.WriteBoolean("allow_sync", info.AllowSync);
            if (info.LastUsed is { } used) w.WriteString("last_used", used.ToString("O", CultureInfo.InvariantCulture)); else w.WriteNull("last_used");
            Optional(w, "created_by", info.CreatedBy);
            Optional(w, "source_ref", info.SourceRef);
            if (item.Extra != null) foreach (var (key, value) in item.Extra) { w.WritePropertyName(key); if (value == null) w.WriteNullValue(); else value.WriteTo(w); }
            w.WriteEndObject();
        }
        foreach (var node in unreadable) node.WriteTo(w);
        w.WriteEndArray();
        if (extraRoot != null) foreach (var (key, value) in extraRoot) { w.WritePropertyName(key); if (value == null) w.WriteNullValue(); else value.WriteTo(w); }
        w.WriteEndObject();
    }

    static void Optional(Utf8JsonWriter w, string name, string? value) { if (value == null) w.WriteNull(name); else w.WriteString(name, value); }
    static string? Text(JsonObject node, string name) => node[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    static DateTimeOffset? Time(JsonObject node, string name) =>
        Text(node, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : null;

    // ---------------- 规则 ----------------

    internal static string TypeText(SecretType type) => type switch
    {
        SecretType.ApiKey => "api_key", SecretType.Token => "token", SecretType.Webhook => "webhook",
        SecretType.ConnectionString => "connection_string", _ => "other",
    };
    /// <summary>不认识的值按 Other（原值由调用方保留）。</summary>
    internal static SecretType ParseType(string text) => text switch
    {
        "api_key" => SecretType.ApiKey, "token" => SecretType.Token, "webhook" => SecretType.Webhook,
        "connection_string" => SecretType.ConnectionString, _ => SecretType.Other,
    };
    /// <summary>命令行 --type 的取值；不在这五个里返回 null。</summary>
    internal static SecretType? TryParseType(string text) => text is "api_key" or "token" or "webhook" or "connection_string" or "other" ? ParseType(text) : null;
    internal static string PermissionText(SecretPermission permission) => permission == SecretPermission.Direct ? "direct" : "confirm";
    /// <summary>不认识的值按 Confirm（更安全的一边）。</summary>
    internal static SecretPermission ParsePermission(string text) => text == "direct" ? SecretPermission.Direct : SecretPermission.Confirm;
    internal static string OriginText(SecretOrigin origin) => origin switch
    {
        SecretOrigin.Clipboard => "clipboard", SecretOrigin.AgentClipboard => "agent_clipboard", SecretOrigin.AgentMemo => "agent_memo", _ => "manual",
    };
    static SecretOrigin ParseOrigin(string text) => text switch
    {
        "clipboard" => SecretOrigin.Clipboard, "agent_clipboard" => SecretOrigin.AgentClipboard, "agent_memo" => SecretOrigin.AgentMemo, _ => SecretOrigin.Manual,
    };

    /// <summary>没给 --type 时按片段的 kind 推（任务 200 5.4），规则在契约层 SecretTypes.FromKind，界面共用。</summary>
    internal static SecretType InferType(string? kind) => SecretTypes.FromKind(kind);

    /// <summary>手动添加、换值时的 hint（6.5）：私钥、webhook、连接串按各自的写法，其余按整段正文。</summary>
    internal static string HintFor(SecretType type, string value)
    {
        string? kind = value.Contains("PRIVATE KEY-----", StringComparison.Ordinal) ? "private_key"
            : type switch { SecretType.Webhook => "webhook", SecretType.ConnectionString => "connection_string", _ => null };
        return kind != null ? SensitiveHint.ForPart(kind, value) : SensitiveHint.ForWholeText(value);
    }

    /// <summary>值 8～16384 个字符、不含 NUL（剪贴板文字里不会出现，界面先拦下，这里兜底抛 ValueHasNul）。</summary>
    static void CheckValue(string value)
    {
        if (value.Length < MinValue) throw Problem(SecretProblem.ValueTooShort, Strings.Agent_ValueTooShort_Message);
        if (value.Length > MaxValue) throw Problem(SecretProblem.ValueTooLong, Strings.Agent_ValueTooLong_Message);
        if (value.Contains('\0')) throw Problem(SecretProblem.ValueHasNul, Format(Strings.Agent_InvalidArgument_Message, "--from-clip", Strings.Agent_Reason_ValueNul));
    }

    static SecretFields FromDraft(SecretDraft draft) =>
        Normalize(new SecretFields(draft.Name, draft.Type, draft.Service, draft.Description, draft.Endpoint, draft.Tags ?? [], draft.Permission));

    /// <summary>校验名字和服务地址，去掉首尾空白，空串当作没填；标签去空、去重（不分大小写）。说明超过 200 字抛 DescriptionTooLong。</summary>
    static SecretFields Normalize(SecretFields fields)
    {
        string name = (fields.Name ?? "").Trim();
        if (!SecretNames.Valid(name)) throw Problem(SecretProblem.InvalidName, Format(Strings.Agent_InvalidArgument_Message, "NAME", Strings.Agent_Reason_Name));
        static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        string? endpoint = Clean(fields.Endpoint);
        if (endpoint != null && !ValidEndpoint(endpoint))
            throw Problem(SecretProblem.InvalidEndpoint, Format(Strings.Agent_InvalidArgument_Message, "--endpoint", Strings.Agent_Reason_Endpoint));
        string? description = Clean(fields.Description);
        if (description is { Length: > MaxDescription }) throw Problem(SecretProblem.DescriptionTooLong, Format(Strings.Agent_InvalidArgument_Message, "--description", Strings.Agent_Reason_Description));
        var tags = fields.Tags?.Select(t => t?.Trim()).OfType<string>().Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return fields with { Name = name, Service = Clean(fields.Service), Description = description, Endpoint = endpoint, Tags = tags };
    }

    internal static bool ValidEndpoint(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static SecretVaultException Problem(SecretProblem problem, string message, IReadOnlyList<SensitivePart>? parts = null) => new(problem, message, parts);
    static string Format(string format, params object?[] values) => string.Format(CultureInfo.CurrentCulture, format, values);

    /// <summary>sec_ + 16 字节随机数的 base64url。</summary>
    static string NewId() => "sec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>密钥名字规则（任务 200 5.4）：^[A-Za-z_][A-Za-z0-9_]{0,63}$，能直接当环境变量名。</summary>
internal static class SecretNames
{
    public static bool Valid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64) return false;
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (char c in name) if (!(char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
        return true;
    }
}
