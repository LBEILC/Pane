using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using Pane.Services.Clipboard;
using Pane.Services.Memo;

// PANE-105（任务 200 5.3、5.4、6.7、11.3、12.3 第 3、4 条）：
// memo list / search / read / add / append 与 secret add --from-memo 的契约快照、单元测试与端到端管道测试。
internal static class MemoTests
{
    static readonly DateTimeOffset FixedNow = new(2026, 12, 17, 10, 35, 0, TimeSpan.FromHours(8));

    /// <summary>假备忘录存储：用于固定时间、固定 id 的契约快照，以及模拟写盘失败 / 正在编辑。</summary>
    internal sealed class FakeNoteStore : INoteStore
    {
        readonly List<Note> list = [];
        int counter;
        public string Folder => @"C:\Users\你\Pane\备忘录";
        public event EventHandler? Changed;
        public INoteEditing? Editing { get; set; }
        public Exception? WriteError { get; set; }
        public DateTimeOffset Now { get; set; } = FixedNow;

        public IReadOnlyList<Note> All => list.OrderByDescending(n => n.Pinned).ThenByDescending(n => n.Modified).ToArray();
        public void Seed(Note note) => list.Add(note);
        public void Refresh() { }

        public Note Add(string text) => Add(text, []);
        public Note Add(string text, IReadOnlyList<string> tags, IReadOnlyDictionary<string, int?>? colors = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            if (text.Length > NoteStore.MaxTextLength) throw new NoteTooLongException(text.Length, NoteStore.MaxTextLength);
            if (WriteError != null) throw WriteError;
            string id = "memoFixture000000000" + (++counter).ToString("D2");
            var cleanTags = tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var note = new Note(id, text, false, Now, Now) { Tags = cleanTags };
            list.Add(note);
            Changed?.Invoke(this, EventArgs.Empty);
            return note;
        }

        public Note? Append(string id, string text)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(text);
            int idx = list.FindIndex(n => n.Id == id);
            if (idx < 0) return null;
            if (Editing?.HasUnsavedEdits(id) == true) throw new NoteBusyException(id);
            string combined = NoteStore.CombineForAppend(list[idx].Text, NoteStore.NormalizeLineEndings(text));
            if (combined.Length > NoteStore.MaxTextLength) throw new NoteTooLongException(combined.Length, NoteStore.MaxTextLength);
            if (WriteError != null) throw WriteError;
            var updated = list[idx] with { Text = combined, Modified = Now };
            list[idx] = updated;
            Changed?.Invoke(this, EventArgs.Empty);
            return updated;
        }

        public Note? Update(string id, string text) => throw new NotSupportedException();
        public void SetPinned(string id, bool pinned) => throw new NotSupportedException();
        public void Delete(string id) => throw new NotSupportedException();
        public void Restore(Note note) => throw new NotSupportedException();

        public IReadOnlyList<NoteMatch> Search(string query, int max)
        {
            if (string.IsNullOrWhiteSpace(query) || max <= 0) return [];
            var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var prefixes = words.Where(w => w.StartsWith('#')).Select(w => w[1..]).ToArray();
            var candidates = All.Where(n => prefixes.All(p => n.Tags.Any(t => t.StartsWith(p, StringComparison.OrdinalIgnoreCase))));
            if (prefixes.Length != 0)
            {
                query = string.Join(' ', words.Where(w => !w.StartsWith('#')));
                if (query.Length == 0)
                    return candidates.Take(max).Select(n => new NoteMatch(n, null, n.Text[..Math.Min(80, n.Text.Length)], null)).ToArray();
            }
            var pinyin = new Pane.Services.Launcher.PinyinTable();
            var matches = new List<NoteMatch>();
            foreach (var note in candidates)
            {
                var title = pinyin.Create(note.Title).Match(query);
                int body = note.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (title == null && body < 0) continue;
                int start = title != null ? 0 : Math.Max(0, body - 40);
                int end = title != null ? Math.Min(80, note.Text.Length) : Math.Min(note.Text.Length, body + query.Length + 40);
                matches.Add(new(note, title?.Spans, note.Text[start..end],
                    body >= start && body + query.Length <= end ? [new(body - start, query.Length)] : null));
            }
            return matches.OrderByDescending(m => m.TitleHighlights != null).ThenByDescending(m => m.Note.Modified).Take(max).ToArray();
        }
    }

    static AgentOutcome CallWith(AgentService service, AgentCaller? caller, string? stdin, out AgentConnection connection, params string[] argv)
    {
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, @"C:\Users\你\project", "2.1.0", 4120, stdin, null);
        connection = new AgentConnection(request, caller, (_, _) => Task.CompletedTask);
        return service.HandleAsync(connection, default).GetAwaiter().GetResult();
    }

    static JsonNode Result(AgentOutcome outcome) => JsonNode.Parse(outcome.Response.Stdout!)!["result"]!;

    /// <summary>契约快照的「备忘录」一节：五条 memo 命令、secret add --from-memo 的成功输出与全部错误码。</summary>
    internal static void Snapshot(StringBuilder text, Action<StringBuilder, AgentService, string[]> add)
    {
        string root = Directory.CreateTempSubdirectory("pane105-contract-").FullName;
        try
        {
            var clock = new ClipCommandTests.TestClock(FixedNow);
            var keys = new SecretTests.FakeKeys(105);
            string openAiKey = keys.OpenAi();
            string envText = keys.Env(out _);

            var editing = new NoteEditingTracker();
            var store = new FakeNoteStore { Editing = editing };
            const string idPinned = "mPin00000000000000000A";
            const string idMeeting = "mMtg00000000000000000Q";
            const string idSingleKey = "mKey00000000000000000g";
            const string idMultiKey = "mEnv00000000000000000w";

            store.Seed(new Note(idPinned, "置顶清单\n买牛奶和咖啡豆", true,
                new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 16, 9, 30, 0, TimeSpan.FromHours(8))) { Tags = ["生活"] });
            store.Seed(new Note(idMeeting, "# 周会结论\n周五前完成备忘录接口", false,
                new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), "书房台式机") { Tags = ["工作", "待办"] });
            store.Seed(new Note(idSingleKey, "接口凭据\n主服务 key：" + openAiKey, false,
                new DateTimeOffset(2026, 12, 17, 10, 10, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 17, 10, 15, 0, TimeSpan.FromHours(8))) { Tags = ["工作"] });
            store.Seed(new Note(idMultiKey, "环境配置\n" + envText, false,
                new DateTimeOffset(2026, 12, 17, 10, 5, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 17, 10, 10, 0, TimeSpan.FromHours(8))) { Tags = ["开发"] });

            bool memoEnabled = true;
            bool syncOn = true;
            var gate = new AgentMemoGate(() => memoEnabled);
            gate.SetNotes(store);

            int secCounter = 0;
            var clips = new SecretTests.FakeClips();
            var vault = new SecretVault(Path.Combine(root, "agent"), clips, () => FixedNow, () => "sec_memo" + (++secCounter).ToString("D4"));
            vault.Load();

            var service = new AgentService("2.1.0", id => id != ModuleIds.Memo || memoEnabled, () => false, enabled: true);
            new AgentMemoCommands(gate.WaitAsync, () => syncOn, () => true, clock, TimeSpan.Zero).Register(service);
            SecretCommands.Register(service, vault, clips, TimeSpan.Zero, memos: gate);

            text.Append("## 备忘录命令与 --from-memo（PANE-105）\n\n");
            add(text, service, ["capabilities"]);
            add(text, service, ["guide"]);
            add(text, service, ["memo", "list", "--limit", "2"]);
            string cursor = AgentMemoCommands.EncodeCursor(false, new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), idMeeting);
            add(text, service, ["memo", "list", "--limit", "3", "--cursor", cursor]);
            add(text, service, ["memo", "list", "--pinned"]);
            add(text, service, ["memo", "list", "--tag", "工作"]);
            add(text, service, ["memo", "search", "zhjl"]);
            add(text, service, ["memo", "search", "#工作"]);
            add(text, service, ["memo", "search", "主服务"]);
            add(text, service, ["memo", "search", "sk-proj"]);
            add(text, service, ["memo", "read", idMeeting]);
            add(text, service, ["memo", "read", idMultiKey]);
            add(text, service, ["memo", "add", "--text", "待办事项\n整理发布说明", "--tag", "工作"]);
            syncOn = false;
            var stdinAdd = CallWith(service, null, "标准输入备忘\n来自管道的正文", out _, "memo", "add", "--stdin");
            text.Append("$ pane memo add --stdin\n");
            text.Append("exit=").Append(stdinAdd.Response.Exit).Append(" result=").Append(stdinAdd.Result).Append('\n');
            if (stdinAdd.Response.Stdout != null) text.Append("[stdout]\n").Append(stdinAdd.Response.Stdout);
            text.Append('\n');
            syncOn = true;
            add(text, service, ["memo", "append", idMeeting, "--text", "补充：已通过单元测试"]);
            add(text, service, ["memo", "read", idMeeting]);

            // secret add --from-memo
            add(text, service, ["secret", "add", "MEMO_OPENAI_KEY", "--from-memo", idSingleKey, "--service", "OpenAI", "--tag", "ai"]);
            add(text, service, ["secret", "add", "MEMO_MULTI_KEY", "--from-memo", idMultiKey]);
            add(text, service, ["secret", "add", "MEMO_MULTI_KEY", "--from-memo", idMultiKey, "--part", "9"]);
            add(text, service, ["secret", "add", "MEMO_MULTI_KEY", "--from-memo", idMultiKey, "--part", "2"]);
            add(text, service, ["secret", "add", "MEMO_MISSING", "--from-memo", "missing-memo-id"]);
            add(text, service, ["secret", "add", "MEMO_CONFLICT", "--from-memo", idSingleKey, "--keep-clip"]);

            // 备忘录错误码
            editing.SetUnsaved(idMeeting);
            add(text, service, ["memo", "append", idMeeting, "--text", "编辑冲突"]);
            editing.SetUnsaved(null);
            add(text, service, ["memo", "read", "missing-memo-id"]);
            add(text, service, ["memo", "append", "missing-memo-id", "--text", "不存在"]);
            add(text, service, ["memo", "add"]);
            add(text, service, ["memo", "add", "--text", "冲突", "--stdin"]);
            add(text, service, ["memo", "add", "--stdin"]);
            add(text, service, ["memo", "add", "--text", "   "]);
            add(text, service, ["memo", "add", "--text", "标签超长", "--tag", new string('标', 31)]);
            add(text, service, ["memo", "list", "--limit", "0"]);
            add(text, service, ["memo", "list", "--cursor", "bad-cursor"]);
            add(text, service, ["memo", "search"]);
            var tooLong = CallWith(service, null, new string('字', NoteStore.MaxTextLength + 1), out _, "memo", "add", "--stdin");
            text.Append("$ pane memo add --stdin (1000001 chars)\n");
            text.Append("exit=").Append(tooLong.Response.Exit).Append(" result=").Append(tooLong.Result).Append('\n');
            if (tooLong.Response.Stdout != null) text.Append("[stdout]\n").Append(tooLong.Response.Stdout);
            text.Append('\n');

            store.WriteError = new IOException("磁盘只读");
            add(text, service, ["memo", "add", "--text", "写入失败测试"]);
            store.WriteError = null;

            text.Append("## 备忘录：能力停用与未就绪\n\n");
            memoEnabled = false;
            add(text, service, ["capabilities"]);
            add(text, service, ["memo", "list"]);
            add(text, service, ["secret", "add", "DISABLED_KEY", "--from-memo", idSingleKey]);
            memoEnabled = true;
            gate.SetNotes(null);
            add(text, service, ["memo", "list"]);
            add(text, service, ["secret", "add", "UNREADY_KEY", "--from-memo", idSingleKey]);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>进程内行为测试：真实 NoteStore、落盘、空一行规则、忙检测、长度上限、拼音+敏感复核、门控等待、--from-memo、调用记录。</summary>
    internal static async Task RunUnitAsync()
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane105-unit-").FullName;
        try
        {
            string memoDir = Path.Combine(root, "memo");
            string dataDir = Path.Combine(root, "data");
            var storageGate = new object();
            var editing = new NoteEditingTracker();
            var store = new NoteStore(() => memoDir, storageGate, File.Delete, editing: editing);
            await store.Completion;

            // 1. NoteStore.Append：空一行规则、Changed 通知、Modified 更新、落盘。
            int changedEvents = 0;
            store.Changed += (_, _) => changedEvents++;
            var n1 = store.Add("第一条\n正文第一段");
            await store.Completion;
            var beforeMod = n1.Modified;
            await Task.Delay(20);
            var a1 = store.Append(n1.Id, "追加段落一");
            await store.Completion;
            Program.Check(a1 != null && a1.Text == "第一条\n正文第一段\n\n追加段落一", "无末尾换行时追加空一行");
            Program.Check(a1!.Modified >= beforeMod && changedEvents >= 2, "追加更新 Modified 并触发 Changed");

            // 单换行末尾只补一个换行
            var n2 = store.Add("单换行\n内容\n");
            var a2 = store.Append(n2.Id, "接上");
            await store.Completion;
            Program.Check(a2!.Text == "单换行\n内容\n\n接上", "末尾单换行时补足空一行");

            // 已有空行不再多加
            var n3 = store.Add("已有空行\n内容\n\n");
            var a3 = store.Append(n3.Id, "接上");
            await store.Completion;
            Program.Check(a3!.Text == "已有空行\n内容\n\n接上", "末尾已有空行时不再加空行");

            // Windows CRLF 规范化为 LF
            var a3crlf = store.Append(n3.Id, "第二段\r\n第三行");
            await store.Completion;
            Program.Check(a3crlf!.Text == "已有空行\n内容\n\n接上\n\n第二段\n第三行", "追加文本 CRLF 规范化为 LF");

            // 窗口正在编辑（有未保存修改）抛 NoteBusyException；撤销后正常追加。
            editing.SetUnsaved(n1.Id);
            bool threwBusy = false;
            try { store.Append(n1.Id, "被拦截"); }
            catch (NoteBusyException ex) { threwBusy = ex.NoteId == n1.Id; }
            Program.Check(threwBusy, "窗口有未保存修改时 Append 抛 NoteBusyException");
            Program.Check(store.Find(n1.Id)!.Text == "第一条\n正文第一段\n\n追加段落一", "报忙时不修改正文");
            editing.SetUnsaved(null);
            var a1After = store.Append(n1.Id, "撤销后追加");
            await store.Completion;
            Program.Check(a1After!.Text.EndsWith("\n\n撤销后追加", StringComparison.Ordinal), "撤销未保存状态后正常追加");

            // 不存在的备忘录返回 null
            Program.Check(store.Append("missingNoteId00000000A", "x") == null, "不存在的备忘录 Append 返回 null");

            // 长度上限精确边界（1,000,000）
            var big = store.Add(new string('A', NoteStore.MaxTextLength - 4));
            await store.Completion;
            bool threwTooLong = false;
            try { store.Append(big.Id, "123"); } // -4 + "\n\n"(2) + 3 = Max + 1
            catch (ArgumentException) { threwTooLong = true; }
            Program.Check(threwTooLong, "合并后超过 1,000,000 字符抛 ArgumentException");
            var exact = store.Append(big.Id, "12"); // -4 + 2 + 2 = Max
            await store.Completion;
            Program.Check(exact!.Text.Length == NoteStore.MaxTextLength, "恰好 1,000,000 字符允许追加");

            // 2. 真实 NoteStore 接入 AgentMemoCommands + SecretCommands + AgentCallLog
            var keys = new SecretTests.FakeKeys();
            string key1 = keys.OpenAi();
            string key2 = keys.GitHub();
            string key3 = keys.Anthropic();
            var sensitiveNote = store.Add($"项目密钥\n说明：测试环境使用\nOPENAI_API_KEY={key1}\nGITHUB_TOKEN={key2}\n备注：仅供本地调试");
            var titleKeyNote = store.Add($"{key3}\n这条第一行直接贴了 key");
            await store.Completion;

            bool memoEnabled = true;
            var gate = new AgentMemoGate(() => memoEnabled);
            gate.SetNotes(store);
            var clips = new SecretTests.FakeClips();
            var vault = new SecretVault(Path.Combine(dataDir, "agent"), clips);
            vault.Load();
            using var callLog = new AgentCallLog(dataDir);
            callLog.Start();

            var service = new AgentService("2.1.0", id => id != ModuleIds.Memo || memoEnabled, () => false, enabled: true);
            service.CallCompleted += callLog.Record;
            new AgentMemoCommands(gate.WaitAsync, () => true).Register(service);
            SecretCommands.Register(service, vault, clips, TimeSpan.FromSeconds(5), memos: gate);

            var caller = new AgentCaller(["pwsh.exe", "claude.exe"], "claude.exe");

            // memo read：key 替换成 [sensitive:编号 kind hint]，parts 列出各片段，绝不含明文
            var readRes = CallWith(service, caller, null, out var readConn, "memo", "read", sensitiveNote.Id);
            Program.Check(readRes.Result == "ok" && readRes.Response.Exit == 0, "memo read 成功");
            Program.Check(!readRes.Response.Stdout!.Contains(key1[8..]) && !readRes.Response.Stdout!.Contains(key2[8..]), "memo read 输出不含明文 key");
            var readJson = Result(readRes);
            string maskedBody = readJson["text"]!.GetValue<string>();
            Program.Check(maskedBody.Contains($"[sensitive:1 openai {key1[..4]}…{key1[^4..]}]", StringComparison.Ordinal), "片段 1 格式正确");
            Program.Check(maskedBody.Contains($"[sensitive:2 github {key2[..4]}…{key2[^4..]}]", StringComparison.Ordinal), "片段 2 格式正确");
            Program.Check(readJson["has_sensitive"]!.GetValue<bool>() && readJson["parts"]!.AsArray().Count == 2, "parts 共 2 项");
            Program.Check(readJson["parts"]![0]!["label"]!.GetValue<string>() == "OPENAI_API_KEY" && readJson["parts"]![1]!["label"]!.GetValue<string>() == "GITHUB_TOKEN", "parts 带变量名 label");
            Program.Check(readConn.Targets.Count == 1 && readConn.Targets[0] == new AgentCallTarget(AgentTargetKind.Note, sensitiveNote.Id, "项目密钥"), "memo read 记录 NoteTarget");

            // 第一行就是 key 时，list 与 read 的 title 都已遮罩，不泄露明文
            var titleRead = CallWith(service, caller, null, out var titleConn, "memo", "read", titleKeyNote.Id);
            Program.Check(!titleRead.Response.Stdout!.Contains(key3[10..]), "标题含 key 时 read 不泄明文");
            Program.Check(!titleConn.Targets[0].Label.Contains(key3[10..]), "调用记录标题不泄明文");
            var listAll = CallWith(service, caller, null, out _, "memo", "list", "--limit", "50");
            Program.Check(!listAll.Response.Stdout!.Contains(key1[8..]) && !listAll.Response.Stdout!.Contains(key3[10..]), "memo list 输出不含任何明文 key");

            // memo search：搜 key 明文搜不到；搜 hint 前后缀也搜不到；搜正常正文与标题拼音能搜到且 snippet 已遮罩
            var searchKey = Result(CallWith(service, caller, null, out _, "memo", "search", key1[8..20]))["items"]!.AsArray();
            Program.Check(searchKey.Count == 0, "搜 key 中段明文搜不到");
            var searchHint = Result(CallWith(service, caller, null, out _, "memo", "search", key1[^4..]))["items"]!.AsArray();
            Program.Check(searchHint.Count == 0, "搜 key 末尾 4 位不误命中占位符 hint");
            var searchTitleKey = Result(CallWith(service, caller, null, out _, "memo", "search", key3[12..24]))["items"]!.AsArray();
            Program.Check(searchTitleKey.Count == 0, "标题含 key 时搜 key 明文搜不到");

            var searchNormal = Result(CallWith(service, caller, null, out var searchConn, "memo", "search", "本地调试"))["items"]!.AsArray();
            Program.Check(searchNormal.Count == 1 && searchNormal[0]!["id"]!.GetValue<string>() == sensitiveNote.Id, "搜非敏感正文命中");
            string snippet = searchNormal[0]!["snippet"]!.GetValue<string>();
            Program.Check(!snippet.Contains(key2[8..]) && snippet.Contains("[sensitive:2 github ", StringComparison.Ordinal), "snippet 从遮罩正文截取");
            Program.Check(searchConn.Query == "本地调试" && searchConn.Count == 1 && searchConn.Targets.Count == 0, "memo search 记录 query 与 count");

            var searchPinyin = Result(CallWith(service, caller, null, out _, "memo", "search", "xmmy"))["items"]!.AsArray();
            Program.Check(searchPinyin.Any(i => i!["id"]!.GetValue<string>() == sensitiveNote.Id), "标题拼音首字母搜索命中");

            // memo add：不自动打标签，新标签按规则创建（不带色点），长标题在调用记录里截断至 40 字
            string longTitle = new('标', 50);
            var added = CallWith(service, caller, $"{longTitle}\n正文内容", out var addConn, "memo", "add", "--stdin", "--tag", "自动测试标签");
            Program.Check(added.Result == "ok", "memo add --stdin 成功");
            string addedId = Result(added)["id"]!.GetValue<string>();
            Program.Check(Result(added)["sync"]!.GetValue<string>() == "on", "sync 字段为 on");
            Program.Check(store.Tags.Any(t => t.Name == "自动测试标签" && t.Color == null), "未定义标签新建且不带色点");
            Program.Check(addConn.Targets.Count == 1 && addConn.Targets[0].Id == addedId && addConn.Targets[0].Label.Length == 40, "调用记录标题截断为前 40 字");

            var addedNoTag = Result(CallWith(service, caller, null, out _, "memo", "add", "--text", "无标签备忘\n正文"));
            Program.Check(addedNoTag["tags"]!.AsArray().Count == 0, "不自动给 Agent 写的备忘录打标签");

            // secret add --from-memo：多片段报 part_required，指定 --part 成功，备忘录原文不变
            string originalSensitiveText = store.Find(sensitiveNote.Id)!.Text;
            var needPart = CallWith(service, caller, null, out _, "secret", "add", "FROM_MEMO_GH", "--from-memo", sensitiveNote.Id);
            Program.Check(needPart.Result == "part_required" && needPart.Response.Exit == 2, "多片段备忘录未指定 --part 报 part_required");
            var savedSecret = CallWith(service, caller, null, out var secConn, "secret", "add", "FROM_MEMO_GH", "--from-memo", sensitiveNote.Id, "--part", "2", "--service", "GitHub");
            Program.Check(savedSecret.Result == "ok" && savedSecret.Response.Exit == 0, "secret add --from-memo --part 2 成功");
            string secId = Result(savedSecret)["id"]!.GetValue<string>();
            var secInfo = vault.Find("FROM_MEMO_GH")!;
            Program.Check(secInfo.Origin == SecretOrigin.AgentMemo && secInfo.SourceRef == sensitiveNote.Id && secInfo.CreatedBy == "claude.exe" && secInfo.Type == SecretType.Token,
                "--from-memo 元数据：origin=agent_memo, source_ref, created_by, 类型推断");
            Program.Check(vault.Reveal(secId) == key2, "--from-memo 存入的值准确无误");
            Program.Check(store.Find(sensitiveNote.Id)!.Text == originalSensitiveText, "--from-memo 不修改备忘录原文");
            Program.Check(secConn.Targets.Count == 2 && secConn.Targets[0] == new AgentCallTarget(AgentTargetKind.Note, sensitiveNote.Id, "项目密钥")
                && secConn.Targets[1] == new AgentCallTarget(AgentTargetKind.Secret, secId, "FROM_MEMO_GH"), "--from-memo 记录备忘录与密钥两个目标");

            // 3. AgentMemoGate 就绪等待与模块初始化通知
            var asyncGate = new AgentMemoGate(() => true);
            var asyncService = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentMemoCommands(asyncGate.WaitAsync, () => false, readyTimeout: TimeSpan.FromSeconds(5)).Register(asyncService);
            var waitReq = new AgentRequest("0123456789abcdef0123456789abcdef", ["memo", "list"], @"D:\工作", "2.1.0", 4120, null, null);
            var waitTask = asyncService.HandleAsync(new AgentConnection(waitReq, null, (_, _) => Task.CompletedTask), CancellationToken.None);
            Program.Check(!waitTask.IsCompleted, "备忘录未就绪时命令挂起等待");
            await Task.Delay(40);
            asyncGate.SetNotes(store);
            var waitRes = await waitTask.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Check(waitRes.Result == "ok", "备忘录就绪后立即唤醒并成功");

            // 备忘录加载失败时不干等 25 秒
            var failedGate = new AgentMemoGate(() => true, () => true);
            failedGate.NotifyModulesInitialized();
            var failedAccess = await failedGate.WaitAsync(TimeSpan.FromSeconds(25), CancellationToken.None);
            Program.Check(failedAccess.Notes == null && !failedAccess.ModuleDisabled, "模块初始化失败立即返回未就绪");

            Console.WriteLine("PASS memo unit tests");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    /// <summary>端到端测试：通过真实 pane.exe + 命名管道测 memo add --stdin / append / read / search / secret add --from-memo。</summary>
    internal static async Task RunEndToEndAsync(string entry)
    {
        Strings.Initialize("zh-Hans");
        string root = Directory.CreateTempSubdirectory("pane105-e2e-").FullName;
        string instance = "t105-" + Guid.NewGuid().ToString("N")[..10];
        var keys = new SecretTests.FakeKeys();
        string fakeKey = keys.OpenAi();
        try
        {
            string memoDir = Path.Combine(root, "memo");
            string dataDir = Path.Combine(root, "data");
            var editing = new NoteEditingTracker();
            var store = new NoteStore(() => memoDir, new object(), File.Delete, editing: editing);
            await store.Completion;

            var gate = new AgentMemoGate(() => true);
            gate.SetNotes(store);
            var clips = new SecretTests.FakeClips();
            var vault = new SecretVault(Path.Combine(dataDir, "agent"), clips);
            vault.Load();
            using var callLog = new AgentCallLog(dataDir);
            callLog.Start();

            await using var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            service.CallCompleted += callLog.Record;
            new AgentMemoCommands(gate.WaitAsync, () => true).Register(service);
            SecretCommands.Register(service, vault, clips, TimeSpan.FromSeconds(5), memos: gate);
            var instanceKey = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
            // 入口先查单实例互斥体（3.4）：模拟正在运行的 Pane
            using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(instanceKey));
            service.Listen(AgentWire.PipeName(instanceKey));

            var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance, ["PANE_DATA_DIR"] = dataDir };

            // memo add --stdin（含假 key）
            var addRun = await EntryRunner.Run(entry, ["memo", "add", "--stdin", "--tag", "e2e"], env, stdin: $"端到端备忘\n正文含假密钥：{fakeKey}");
            Program.Check(addRun.Exit == 0, "e2e memo add --stdin 成功：" + addRun.Out + addRun.Err);
            string id = JsonNode.Parse(addRun.Out)!["result"]!["id"]!.GetValue<string>();
            Program.Check(JsonNode.Parse(addRun.Out)!["result"]!["has_sensitive"]!.GetValue<bool>(), "e2e 标出 has_sensitive=true");

            // memo append --stdin
            var appendRun = await EntryRunner.Run(entry, ["memo", "append", id, "--stdin"], env, stdin: "追加的待办事项");
            Program.Check(appendRun.Exit == 0, "e2e memo append --stdin 成功");

            // memo read：假 key 被遮罩，且包含追加内容
            var readRun = await EntryRunner.Run(entry, ["memo", "read", id], env);
            Program.Check(readRun.Exit == 0 && !readRun.Out.Contains(fakeKey[8..]), "e2e memo read 遮罩假 key");
            string readText = JsonNode.Parse(readRun.Out)!["result"]!["text"]!.GetValue<string>();
            Program.Check(readText.Contains("[sensitive:1 openai ", StringComparison.Ordinal) && readText.EndsWith("\n\n追加的待办事项", StringComparison.Ordinal),
                "e2e memo read 含遮罩占位与追加段");

            // memo search：搜假 key 搜不到，搜正常词搜得到
            var searchKeyRun = await EntryRunner.Run(entry, ["memo", "search", fakeKey[8..20]], env);
            Program.Check(searchKeyRun.Exit == 0 && JsonNode.Parse(searchKeyRun.Out)!["result"]!["items"]!.AsArray().Count == 0, "e2e 搜假 key 搜不到");
            var searchNormalRun = await EntryRunner.Run(entry, ["memo", "search", "追加的待办"], env);
            Program.Check(searchNormalRun.Exit == 0 && JsonNode.Parse(searchNormalRun.Out)!["result"]!["items"]!.AsArray().Count == 1, "e2e 搜正常词命中");

            // 正在编辑时报 memo_busy（退出码 4）
            editing.SetUnsaved(id);
            var busyRun = await EntryRunner.Run(entry, ["memo", "append", id, "--text", "冲突"], env);
            Program.Check(busyRun.Exit == 4 && busyRun.Out.Contains("\"memo_busy\"", StringComparison.Ordinal), "e2e 正在编辑报 memo_busy");
            editing.SetUnsaved(null);

            // secret add --from-memo
            var secretRun = await EntryRunner.Run(entry, ["secret", "add", "E2E_MEMO_KEY", "--from-memo", id, "--part", "1"], env);
            Program.Check(secretRun.Exit == 0 && vault.Reveal(vault.Find("E2E_MEMO_KEY")!.Id) == fakeKey, "e2e secret add --from-memo 成功");

            // 调用记录已落盘且不含明文 key
            string logText = File.ReadAllText(callLog.FilePath);
            Program.Check(callLog.Count >= 6 && !logText.Contains(fakeKey[8..]), "e2e 调用记录完整且不含明文");

            Console.WriteLine("PASS memo end-to-end tests");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
