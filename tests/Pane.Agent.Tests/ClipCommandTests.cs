using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Agent;
using Pane.Services.Clipboard;
using Pane.Settings;
using static Program;

// PANE-104 测试：clip list / search / read，敏感条目元数据与兜底，图片临时目录与过期清理，
// 就绪等待与停用报错，CallCompleted 元数据，5 万条性能（list <= 100ms, search <= 300ms），并发一致性。
internal static class ClipCommandTests
{
    static readonly TimeZoneInfo UtcPlus8 = TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");

    /// <summary>可拨快的测试时钟（支持 ITimer，用于验证 24 小时过期和每小时定时清理，不真实 sleep）。</summary>
    internal sealed class TestClock : TimeProvider
    {
        readonly object gate = new();
        readonly List<FakeTimer> timers = [];
        DateTimeOffset now;

        public TestClock(DateTimeOffset start) => now = start.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => UtcPlus8;
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }

        public void Advance(TimeSpan delta)
        {
            List<TimerCallbackAndState> due = [];
            lock (gate)
            {
                now += delta;
                foreach (var t in timers.ToArray())
                    t.CollectDue(now, due);
            }
            foreach (var item in due) item.Callback(item.State);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            lock (gate) timers.Add(timer);
            return timer;
        }

        void Remove(FakeTimer timer) { lock (gate) timers.Remove(timer); }

        readonly record struct TimerCallbackAndState(TimerCallback Callback, object? State);

        sealed class FakeTimer : ITimer
        {
            readonly TestClock clock;
            readonly TimerCallback callback;
            readonly object? state;
            DateTimeOffset? nextFire;
            TimeSpan period;
            bool disposed;

            public FakeTimer(TestClock clock, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                this.clock = clock;
                this.callback = callback;
                this.state = state;
                this.period = period;
                nextFire = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
            }

            public void CollectDue(DateTimeOffset current, List<TimerCallbackAndState> due)
            {
                if (disposed || nextFire == null) return;
                while (nextFire != null && nextFire <= current)
                {
                    due.Add(new(callback, state));
                    if (period <= TimeSpan.Zero || period == Timeout.InfiniteTimeSpan)
                    {
                        nextFire = null;
                        break;
                    }
                    nextFire += period;
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed) return false;
                this.period = period;
                nextFire = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
                return true;
            }

            public void Dispose() { disposed = true; clock.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    internal sealed class FakeSource : IClipboardSource
    {
        public event Action<ClipboardContent>? Captured;
        public void Start() { }
        public void Stop() { }
        public void Emit(ClipboardContent content) => Captured?.Invoke(content);
        public void Dispose() { }
    }

    internal sealed class FakeWriter : IClipboardWriter
    {
        public Task PasteAsync(ClipEntry entry, bool plainText, nint target, CancellationToken token) => Task.CompletedTask;
    }

    internal sealed class FakeImages : IClipboardImages
    {
        public (int Width, int Height) Save(byte[] png, string full, string thumbnail)
        {
            File.WriteAllBytes(full, png);
            File.WriteAllBytes(thumbnail, CreateSolidPng(2, 2, 10, 20, 30));
            return ReadPngDimensions(png);
        }
    }

    /// <summary>构造合法的 24 位 RGB PNG（供 WIC 像素哈希和图片读取测试使用，无需外部依赖）。</summary>
    internal static byte[] CreateSolidPng(int width, int height, byte r, byte g, byte b)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR"u8, ihdr);

        using var raw = new MemoryStream();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0); // filter: none
            for (int x = 0; x < width; x++)
            {
                raw.WriteByte(r);
                raw.WriteByte(g);
                raw.WriteByte(b);
            }
        }
        using var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw.GetBuffer(), 0, (int)raw.Length);
        WriteChunk(ms, "IDAT"u8, idat.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    static (int Width, int Height) ReadPngDimensions(byte[] png)
    {
        if (png.Length >= 24)
            return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        return (1, 1);
    }

    static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        output.Write(buf);
        output.Write(type);
        output.Write(data);
        uint crc = Crc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc);
        output.Write(buf);
    }

    static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in type) c = StepCrc(c, b);
        foreach (byte b in data) c = StepCrc(c, b);
        return c ^ 0xFFFFFFFFu;
    }

    static uint StepCrc(uint c, byte b)
    {
        c ^= b;
        for (int i = 0; i < 8; i++)
            c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
        return c;
    }

    internal static PaneSettings Defaults() => new(1,
        new(false, true, ThemeMode.Dark, "#FF5874C9", 20, 1, new(.2, .2, 1, 1, 1, 0), new(.2, .2, 1, 1, 1, 0)),
        new(new(KeyModifiers.Ctrl, 32)),
        new(new(KeyModifiers.Ctrl, 86)));

    internal static SettingsStore CreateStore(string dir)
    {
        var store = new SettingsStore(dir, Defaults());
        store.Load();
        return store;
    }

    static string FakeOpenAiKey(string suffix) => "sk-proj-TestFakeKey0123456789ABCDEF" + suffix;
    static string FakeAnthropicKey(string suffix) => "sk-ant-api03-FakeAnthropicKey0123456789" + suffix;
    static string FakeGithubKey() => "ghp_FakeGitHubToken0123456789abcdefghijk";

    static JsonElement ParseOk(AgentOutcome outcome, string label)
    {
        Check(outcome.Response.Exit == 0 && outcome.Result == "ok", label + " 退出码 0");
        using var doc = JsonDocument.Parse(outcome.Response.Stdout!);
        var root = doc.RootElement;
        Check(root.GetProperty("ok").GetBoolean(), label + " ok=true");
        return root.GetProperty("result").Clone();
    }

    static JsonElement ParseErr(AgentOutcome outcome, string expectedCode, int expectedExit, string label)
    {
        Check(outcome.Response.Exit == expectedExit && outcome.Result == expectedCode,
            $"{label} 期望 {expectedCode}({expectedExit})，实际 {outcome.Result}({outcome.Response.Exit})");
        using var doc = JsonDocument.Parse(outcome.Response.Stdout!);
        var root = doc.RootElement;
        Check(!root.GetProperty("ok").GetBoolean(), label + " ok=false");
        var err = root.GetProperty("error");
        Check(err.GetProperty("code").GetString() == expectedCode, label + " error.code");
        return err.Clone();
    }

    static (AgentOutcome Outcome, AgentConnection Connection) CallWithConnection(
        AgentService service, string cwd, params string[] argv)
    {
        var request = new AgentRequest("0123456789abcdef0123456789abcdef", argv, cwd, "2.1.0", 4120, null, null);
        var caller = new AgentCaller(["pwsh.exe"], "pwsh.exe");
        var connection = new AgentConnection(request, caller, (_, _) => Task.CompletedTask);
        var outcome = service.HandleAsync(connection, default).GetAwaiter().GetResult();
        return (outcome, connection);
    }

    public static async Task RunAll(string? entry)
    {
        Strings.Initialize("zh-Hans");
        await TestSensitiveAndSearch();
        await TestFiltersPaginationAndRead();
        await TestImagesCacheClockAndFetch();
        await TestReadinessWaitAndModuleDisabled();
        await TestCallCompletedMetadata();
        await TestConcurrencyConsistency();
        await TestPerformance50k();
        if (entry != null) await TestRealPipeIntegration(entry);
        Console.WriteLine("PASS clip command tests");
    }

    // 验收 12.2 第 4 项 + 6.6 当场识别兜底 + 多片段 .env + 来源标记 + 手动标记图片。
    static async Task TestSensitiveAndSearch()
    {
        string root = Directory.CreateTempSubdirectory("pane104-sens-").FullName;
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(8)));
            var store = CreateStore(Path.Combine(root, "data"));
            store.Save(store.Current with { Clipboard = store.Current.Clipboard with { HonorExcludeMarker = false, Limit = 1000 } });

            var source = new FakeSource();
            using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
            history.CloudLink.Time = clock;
            await history.Ready;
            history.SetSensitiveEnabled(true);

            using var cache = new AgentImageCache(Path.Combine(root, "temp-agent"), clock);
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache, clock).Register(service);

            // 1. 普通条目
            source.Emit(new ClipboardContent(Text: "会议改到周四下午三点", Source: "微信", WindowTitle: "文件传输助手"));
            clock.Advance(TimeSpan.FromSeconds(10));

            // 2. 假 OpenAI Key（场景 12.2 第 4 项）
            string fakeOpenAi = FakeOpenAiKey("ab12");
            source.Emit(new ClipboardContent(Text: fakeOpenAi, Source: "Microsoft Edge", WindowTitle: "API keys - OpenAI Platform"));
            clock.Advance(TimeSpan.FromSeconds(10));

            // 3. 含 3 个假 key 的 .env
            string envText = $"OPENAI_API_KEY={FakeOpenAiKey("cc34")}\nANTHROPIC_API_KEY={FakeAnthropicKey("dd56")}\nGITHUB_TOKEN={FakeGithubKey()}";
            source.Emit(new ClipboardContent(Text: envText, Source: "Visual Studio Code", WindowTitle: ".env - demo"));
            clock.Advance(TimeSpan.FromSeconds(10));

            // 4. 带来源标记的普通文字（HonorExcludeMarker=false 时进历史并标为 marked）
            source.Emit(new ClipboardContent(Text: "super-secret-password-from-vault", Source: "KeePass", Exclude: true));
            clock.Advance(TimeSpan.FromSeconds(10));

            // 5. 手动标记敏感的图片条目
            source.Emit(new ClipboardContent(Png: CreateSolidPng(4, 4, 255, 0, 0), Source: "截图", WindowTitle: "敏感截图"));
            string imgId = history.Snapshot().First(e => e.Kind == ClipKind.Image).Id;
            history.SetSensitive(imgId, true);

            // clip list --limit 5
            var listRes = ParseOk(Call(service, "clip", "list", "--limit", "5"), "sensitive list");
            var items = listRes.GetProperty("items");
            Check(items.GetArrayLength() == 5, "列出 5 条");

            // 核对敏感条目字段集合（严格只含规定元数据，不含 preview / chars / text / tags / pinned / device / width / height）
            var forbidden = new[] { "preview", "chars", "text", "tags", "pinned", "device", "width", "height", "files", "file_count" };
            JsonElement openAiItem = default, envItem = default, markedItem = default, sensImgItem = default;
            foreach (var item in items.EnumerateArray())
            {
                string app = item.GetProperty("app").GetString()!;
                if (app == "Microsoft Edge") openAiItem = item;
                else if (app == "Visual Studio Code") envItem = item;
                else if (app == "KeePass") markedItem = item;
                else if (app == "截图") sensImgItem = item;
            }

            Check(openAiItem.GetProperty("sensitive").GetBoolean(), "OpenAI key 条目 sensitive=true");
            Check(openAiItem.GetProperty("kind").GetString() == "openai", "OpenAI key kind=openai");
            Check(openAiItem.GetProperty("hint").GetString() == "sk-p…ab12", "OpenAI key hint 为前 4 + … + 后 4");
            Check(openAiItem.GetProperty("window_title").GetString() == "API keys - OpenAI Platform", "窗口标题保留");
            Check(!openAiItem.GetRawText().Contains(fakeOpenAi, StringComparison.Ordinal), "输出不含明文 key");
            foreach (var key in forbidden) Check(!openAiItem.TryGetProperty(key, out _), "敏感条目不含字段 " + key);

            var envParts = envItem.GetProperty("parts");
            Check(envParts.GetArrayLength() == 3, ".env 识别出 3 个片段");
            Check(envParts[0].GetProperty("part").GetInt32() == 1 && envParts[0].GetProperty("label").GetString() == "OPENAI_API_KEY", "片段 1 label");
            Check(envParts[1].GetProperty("part").GetInt32() == 2 && envParts[1].GetProperty("label").GetString() == "ANTHROPIC_API_KEY", "片段 2 label");
            Check(envParts[2].GetProperty("part").GetInt32() == 3 && envParts[2].GetProperty("label").GetString() == "GITHUB_TOKEN", "片段 3 label");
            Check(!envParts[0].TryGetProperty("start", out _) && !envParts[0].TryGetProperty("length", out _), "片段不输出内部 UTF-16 下标");

            Check(markedItem.GetProperty("sensitive").GetBoolean() && markedItem.GetProperty("kind").GetString() == "marked", "来源标记 kind=marked");
            Check(sensImgItem.GetProperty("sensitive").GetBoolean() && sensImgItem.GetProperty("kind").GetString() == "manual", "手动标记图片 sensitive=true");
            foreach (var key in forbidden) Check(!sensImgItem.TryGetProperty(key, out _), "敏感图片不含 width/height 等字段：" + key);

            // clip read 敏感条目：带 content_withheld:true，退出码 0，不含明文
            string openAiId = openAiItem.GetProperty("id").GetString()!;
            var readSens = ParseOk(Call(service, "clip", "read", openAiId), "read sensitive");
            Check(readSens.GetProperty("sensitive").GetBoolean() && readSens.GetProperty("content_withheld").GetBoolean(), "敏感 clip read 带 content_withheld=true");
            Check(!readSens.TryGetProperty("text", out _) && !readSens.TryGetProperty("preview", out _), "敏感 clip read 不含正文与预览");

            // clip read 敏感图片：带 content_withheld:true，且不写临时文件也不写 --out
            string blockedOut = Path.Combine(root, "should-not-exist.png");
            var readSensImg = ParseOk(Call(service, "clip", "read", imgId, "--out", blockedOut), "read sensitive image");
            Check(readSensImg.GetProperty("content_withheld").GetBoolean() && !readSensImg.TryGetProperty("path", out _), "敏感图片不给路径");
            Check(!File.Exists(blockedOut), "敏感图片不写 --out");
            Check(!Directory.Exists(cache.DirectoryPath) || Directory.GetFiles(cache.DirectoryPath).Length == 0, "敏感图片不进临时目录");

            // clip search 不匹配敏感正文，但能匹配来源程序和窗口标题
            var searchSecret = ParseOk(Call(service, "clip", "search", "sk-proj"), "search secret body");
            Check(searchSecret.GetProperty("items").GetArrayLength() == 0, "search sk-proj 搜不到敏感条目");
            var searchMarkedBody = ParseOk(Call(service, "clip", "search", "super-secret-password"), "search marked body");
            Check(searchMarkedBody.GetProperty("items").GetArrayLength() == 0, "search 搜不到来源标记敏感条目正文");

            var searchApp = ParseOk(Call(service, "clip", "search", "Edge"), "search app");
            Check(searchApp.GetProperty("items").GetArrayLength() == 1 && searchApp.GetProperty("items")[0].GetProperty("id").GetString() == openAiId, "search Edge 能搜到敏感条目");
            Check(!searchApp.GetProperty("items")[0].GetRawText().Contains(fakeOpenAi, StringComparison.Ordinal), "按 app 搜到后仍只给元数据");

            var searchWin = ParseOk(Call(service, "clip", "search", "OpenAI Platform"), "search window_title");
            Check(searchWin.GetProperty("items").GetArrayLength() == 1 && searchWin.GetProperty("items")[0].GetProperty("id").GetString() == openAiId, "search 窗口标题能搜到敏感条目");

            // 6.6 当场识别兜底：直接灌入尚未扫描（Sensitivity == null）的敏感条目，且补扫未跑
            string unscannedId = Guid.NewGuid().ToString("N");
            string unscannedKey = FakeOpenAiKey("zz99");
            history.SeedEntriesForTest([
                new StoredClip(
                    new ClipEntry(unscannedId, ClipKind.Text, unscannedKey, null, null, null, null, "Chrome", null, clock.GetUtcNow().AddSeconds(1), false)
                    { WindowTitle = "Unscanned Key Tab", Sensitivity = null },
                    "t:unscanned-fake-fp")
            ]);
            // 先 search 正文：当场识别必须拦下，绝不命中
            var searchUnscanned = ParseOk(Call(service, "clip", "search", "zz99"), "search unscanned secret");
            Check(searchUnscanned.GetProperty("items").GetArrayLength() == 0, "未扫条目在 search 时当场识别并阻止正文命中");
            // 再直接 read 另一条未扫条目
            string unscannedId2 = Guid.NewGuid().ToString("N");
            history.SeedEntriesForTest([
                new StoredClip(
                    new ClipEntry(unscannedId2, ClipKind.Text, FakeOpenAiKey("yy88"), null, null, null, null, "Chrome", null, clock.GetUtcNow().AddSeconds(2), false)
                    { Sensitivity = null },
                    "t:unscanned-fake-fp-2")
            ]);
            var readUnscanned = ParseOk(Call(service, "clip", "read", unscannedId2), "read unscanned secret");
            Check(readUnscanned.GetProperty("sensitive").GetBoolean() && readUnscanned.GetProperty("content_withheld").GetBoolean(), "未扫条目在 read 时当场识别并扣留正文");

            Console.WriteLine("PASS TestSensitiveAndSearch");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task TestFiltersPaginationAndRead()
    {
        string root = Directory.CreateTempSubdirectory("pane104-list-").FullName;
        try
        {
            var baseTime = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.FromHours(8));
            var clock = new TestClock(baseTime);
            var store = CreateStore(Path.Combine(root, "data"));
            store.Save(store.Current with { Clipboard = store.Current.Clipboard with { Limit = 1000 } });

            var source = new FakeSource();
            using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
            history.CloudLink.Time = clock;
            await history.Ready;

            using var cache = new AgentImageCache(Path.Combine(root, "temp-agent"), clock);
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache, clock).Register(service);

            // 构造不同时间、类型、固定、标签、来源、文件、富文本的条目
            var entries = new List<StoredClip>();
            string idTextOld = "00000000000000000000000000000001";
            string idCode = "00000000000000000000000000000002";
            string idLink = "00000000000000000000000000000003";
            string idColor = "00000000000000000000000000000004";
            string idFiles = "00000000000000000000000000000005";
            string idRemoteFiles = "00000000000000000000000000000006";
            string idLong = "00000000000000000000000000000007";

            entries.Add(new StoredClip(new ClipEntry(idTextOld, ClipKind.Text, "旧消息内容", null, null, null, null, "微信", null, baseTime.AddHours(-5), true)
                { Tags = ["工作", "重要"], WindowTitle = "群聊", Rich = true }, "fp1"));
            entries.Add(new StoredClip(new ClipEntry(idCode, ClipKind.Code, "public class Foo {\n    return 1;\n}", null, null, null, null, "Visual Studio Code", null, baseTime.AddHours(-3), false)
                { Tags = ["工作"], WindowTitle = "Foo.cs" }, "fp2"));
            entries.Add(new StoredClip(new ClipEntry(idLink, ClipKind.Link, "https://example.com/docs", null, null, null, null, "Microsoft Edge", null, baseTime.AddHours(-1), false)
                { WindowTitle = "Docs" }, "fp3"));
            entries.Add(new StoredClip(new ClipEntry(idColor, ClipKind.Color, "#5874C9", null, null, null, null, "Figma", null, baseTime.AddMinutes(-20), true)
                { Tags = ["设计"] }, "fp4"));
            entries.Add(new StoredClip(new ClipEntry(idFiles, ClipKind.Files, null, [@"D:\项目\季度报表.xlsx", @"D:\项目\readme.md"], null, null, null, "资源管理器", null, baseTime.AddMinutes(-10), false), "fp5"));
            entries.Add(new StoredClip(new ClipEntry(idRemoteFiles, ClipKind.Files, null, [@"D:\cache\a.txt"], null, null, null, "资源管理器", null, baseTime.AddMinutes(-5), false)
            {
                SourceDevice = "书房台式机",
                FileItems =
                [
                    new ClipFileItem("f111111111111111111111", "v111111111111111111111", "a.txt", 123, "AA") { State = ClipFileState.Ready, LocalPath = @"D:\cache\a.txt" },
                    new ClipFileItem("f222222222222222222222", "v222222222222222222222", "big-video.mp4", 987654321, "BB") { State = ClipFileState.Remote },
                ]
            }, "fp6", Replica: new ClipReplica("owner", "r6", "dev-2", 1, 0, 0)));
            entries.Add(new StoredClip(new ClipEntry(idLong, ClipKind.Text, new string('A', 250) + "TAIL", null, null, null, null, "记事本", null, baseTime.AddMinutes(-1), false), "fp7"));

            history.CloudLink.DeviceName = id => id == "dev-2" ? "书房台式机" : null;
            history.SeedEntriesForTest(entries);

            // 1. 排序：按复制时间从新到旧（不把固定排前）
            var all = ParseOk(Call(service, "clip", "list", "--limit", "10"), "list all");
            var allIds = all.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray();
            Check(allIds.SequenceEqual([idLong, idRemoteFiles, idFiles, idColor, idLink, idCode, idTextOld]), "按复制时间从新到旧排序，不把固定排前");
            Check(all.GetProperty("next_cursor").ValueKind == JsonValueKind.Null, "无下一页时 next_cursor 为 null");
            // 预览截断前 200 字符，chars 为全文长度 254
            var longItem = all.GetProperty("items")[0];
            Check(longItem.GetProperty("preview").GetString()!.Length == 200 && longItem.GetProperty("chars").GetInt32() == 254, "preview 200 字符且 chars=254");

            // 2. 分页：每页 2 条，翻完 4 页（2+2+2+1），中途新复制不造成错位
            var seen = new List<string>();
            string? cursor = null;
            int pages = 0;
            while (true)
            {
                var argv = cursor == null ? new[] { "clip", "list", "--limit", "2" } : new[] { "clip", "list", "--limit", "2", "--cursor", cursor };
                var page = ParseOk(Call(service, argv), "page " + pages);
                foreach (var it in page.GetProperty("items").EnumerateArray()) seen.Add(it.GetProperty("id").GetString()!);
                pages++;
                if (pages == 1)
                {
                    // 翻页期间新复制一条，不应导致第 2 页重复或错位
                    clock.Advance(TimeSpan.FromSeconds(5));
                    source.Emit(new ClipboardContent(Text: "翻页中途新复制", Source: "微信"));
                }
                var nc = page.GetProperty("next_cursor");
                if (nc.ValueKind == JsonValueKind.Null) break;
                cursor = nc.GetString();
            }
            Check(seen.SequenceEqual(allIds), "游标翻页不重不漏，中途新复制不错位");

            // 3. 各种筛选
            var textLike = ParseOk(Call(service, "clip", "list", "--type", "text-like"), "type text-like");
            Check(textLike.GetProperty("items").GetArrayLength() == 6, "text-like 命中 4 种文字类（含中途新复制的 1 条）");

            var appFiltered = ParseOk(Call(service, "clip", "list", "--app", "micro"), "app prefix");
            Check(appFiltered.GetProperty("items").GetArrayLength() == 1 && appFiltered.GetProperty("items")[0].GetProperty("id").GetString() == idLink, "--app 不分大小写前缀匹配");

            var pinned = ParseOk(Call(service, "clip", "list", "--pinned"), "pinned");
            Check(pinned.GetProperty("items").GetArrayLength() == 2, "--pinned 命中 2 条");

            var multiTag = ParseOk(Call(service, "clip", "list", "--tag", "工作", "--tag", "重要"), "multi tag AND");
            Check(multiTag.GetProperty("items").GetArrayLength() == 1 && multiTag.GetProperty("items")[0].GetProperty("id").GetString() == idTextOld, "多 --tag 同时满足");

            var sinceRel = ParseOk(Call(service, "clip", "list", "--since", "30m"), "since 30m");
            Check(sinceRel.GetProperty("items").GetArrayLength() == 5, "--since 30m 命中最近 30 分钟内 5 条");

            var untilIso = ParseOk(Call(service, "clip", "list", "--until", "2026-12-17T10:00:00+08:00"), "until ISO");
            Check(untilIso.GetProperty("items").GetArrayLength() == 2, "--until ISO 命中 10:00 之前 2 条");

            // 4. clip search 文件名（本机和远端）
            var searchFile = ParseOk(Call(service, "clip", "search", "季度报表"), "search local file name");
            Check(searchFile.GetProperty("items").GetArrayLength() == 1 && searchFile.GetProperty("items")[0].GetProperty("id").GetString() == idFiles, "search 命中本机文件名");

            var searchRemoteFile = ParseOk(Call(service, "clip", "search", "big-video"), "search remote file name");
            Check(searchRemoteFile.GetProperty("items").GetArrayLength() == 1 && searchRemoteFile.GetProperty("items")[0].GetProperty("id").GetString() == idRemoteFiles, "search 命中远端文件名");

            // 5. clip read 文字切片与续读（富文本只给纯文字）
            var readSlice = ParseOk(Call(service, "clip", "read", idLong, "--max-chars", "100", "--start", "200"), "read slice");
            Check(readSlice.GetProperty("text").GetString() == new string('A', 50) + "TAIL", "续读内容正确");
            Check(!readSlice.TryGetProperty("truncated", out _), "读完不带 truncated");

            var readTrunc = ParseOk(Call(service, "clip", "read", idLong, "--max-chars", "10"), "read truncated");
            Check(readTrunc.GetProperty("text").GetString() == new string('A', 10) && readTrunc.GetProperty("truncated").GetBoolean(), "超出 max-chars 带 truncated=true");

            var readRich = ParseOk(Call(service, "clip", "read", idTextOld), "read rich text");
            Check(readRich.GetProperty("text").GetString() == "旧消息内容" && !readRich.TryGetProperty("html", out _) && !readRich.TryGetProperty("rtf", out _), "富文本只给纯文字");

            // 6. clip read 文件条目：本机无 remote_files，远端带 remote_files
            var readLocalFiles = ParseOk(Call(service, "clip", "read", idFiles), "read local files");
            Check(readLocalFiles.GetProperty("file_count").GetInt32() == 2 && readLocalFiles.GetProperty("files").GetArrayLength() == 2 && !readLocalFiles.TryGetProperty("remote_files", out _), "本机文件条目");

            var readRemoteFiles = ParseOk(Call(service, "clip", "read", idRemoteFiles), "read remote files");
            Check(readRemoteFiles.GetProperty("file_count").GetInt32() == 2 && readRemoteFiles.GetProperty("files").GetArrayLength() == 1, "远端文件只列本机已收好的路径");
            var rem = readRemoteFiles.GetProperty("remote_files");
            Check(rem.GetArrayLength() == 1 && rem[0].GetProperty("name").GetString() == "big-video.mp4" && rem[0].GetProperty("bytes").GetInt64() == 987654321, "remote_files 列未到本地的文件名和大小");
            Check(readRemoteFiles.GetProperty("device").GetString() == "书房台式机", "device 为来源设备名");

            // 7. 参数错误校验
            ParseErr(Call(service, "clip", "search"), "missing_argument", 2, "search 缺 query");
            ParseErr(Call(service, "clip", "search", "   "), "missing_argument", 2, "search 空白 query");
            ParseErr(Call(service, "clip", "list", "--limit", "0"), "invalid_argument", 2, "limit=0");
            ParseErr(Call(service, "clip", "list", "--limit", "201"), "invalid_argument", 2, "limit=201");
            ParseErr(Call(service, "clip", "list", "--type", "invalid"), "invalid_argument", 2, "invalid type");
            ParseErr(Call(service, "clip", "list", "--since", "not-a-time"), "invalid_argument", 2, "invalid since");
            ParseErr(Call(service, "clip", "list", "--cursor", "!!!bad!!!"), "invalid_argument", 2, "invalid cursor");
            ParseErr(Call(service, "clip", "read", "nonexistent"), "clip_not_found", 3, "不存在条目");
            ParseErr(Call(service, "clip", "read", idLong, "--fetch", "--thumbnail"), "conflicting_arguments", 2, "fetch 与 thumbnail 冲突");
            ParseErr(Call(service, "clip", "read", idLong, "--max-chars", "0"), "invalid_argument", 2, "max-chars=0");
            ParseErr(Call(service, "clip", "read", idLong, "--start", "-1"), "invalid_argument", 2, "start=-1");
            ParseErr(Call(service, "clip", "read", idLong, "--thumbnail"), "invalid_argument", 2, "文字条目传 --thumbnail");

            Console.WriteLine("PASS TestFiltersPaginationAndRead");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // 验收 12.2 第 10 项：图片读取、像素一致、复用顺延、24 小时过期（拨快时钟）、1 GB 淘汰、停用清空、--out、--fetch、--thumbnail。
    static async Task TestImagesCacheClockAndFetch()
    {
        string root = Directory.CreateTempSubdirectory("pane104-img-").FullName;
        try
        {
            var start = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8));
            var clock = new TestClock(start);
            var store = CreateStore(Path.Combine(root, "data"));
            var source = new FakeSource();
            using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
            history.CloudLink.Time = clock;
            await history.Ready;

            string tempAgentDir = Path.Combine(root, "Pane-agent");
            using var cache = new AgentImageCache(tempAgentDir, clock, maxBytes: 1024 * 1024);
            cache.StartPeriodicCleanup();

            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache, clock).Register(service);

            // 1. 复制一张截图
            byte[] png = CreateSolidPng(16, 12, 120, 180, 240);
            string origPixelHash = ClipboardPixels.Hash(png)!;
            source.Emit(new ClipboardContent(Png: png, Source: "截图", Screenshot: true));

            var listImg = ParseOk(Call(service, "clip", "list", "--type", "image", "--limit", "1"), "list image");
            Check(listImg.GetProperty("items").GetArrayLength() == 1, "查到图片条目");
            var imgMeta = listImg.GetProperty("items")[0];
            string imgId = imgMeta.GetProperty("id").GetString()!;
            Check(imgMeta.GetProperty("width").GetInt32() == 16 && imgMeta.GetProperty("height").GetInt32() == 12, "宽高正确");

            // 2. clip read -> 临时 PNG，像素与原图一致，不给历史原路径
            var read1 = ParseOk(Call(service, "clip", "read", imgId), "read image 1");
            string path1 = read1.GetProperty("path").GetString()!;
            Check(Path.GetDirectoryName(path1)!.Equals(tempAgentDir, StringComparison.OrdinalIgnoreCase), "在临时目录 Pane-agent 下");
            Check(read1.GetProperty("bytes").GetInt64() == png.Length, "bytes 正确");
            Check(read1.GetProperty("expires_at").GetString() == "2026-12-18T10:00:00+08:00", "过期时间为 24 小时后");
            byte[] copyBytes = File.ReadAllBytes(path1);
            Check(copyBytes.SequenceEqual(png) && ClipboardPixels.Hash(copyBytes) == origPixelHash, "PNG 字节与像素与原图完全一致");
            string internalPath = history.Lookup(imgId)!.Entry.ContentPath!;
            Check(!path1.Equals(internalPath, StringComparison.OrdinalIgnoreCase), "不直接返回剪贴板内部原文件路径");

            // 3. 10 小时后再读：复用已有副本并顺延过期时间
            clock.Advance(TimeSpan.FromHours(10));
            var read2 = ParseOk(Call(service, "clip", "read", imgId), "read image reuse");
            Check(read2.GetProperty("path").GetString() == path1, "24 小时内再读复用同一副本");
            Check(read2.GetProperty("expires_at").GetString() == "2026-12-18T20:00:00+08:00", "顺延过期时间 24 小时");

            // 4. 再过 15 小时（距首次 25 小时，距复用 15 小时）：定时清理跑过，但副本仍有效
            clock.Advance(TimeSpan.FromHours(15));
            Check(File.Exists(path1), "顺延后在 25 小时处仍保留");

            // 5. 再过 10 小时（距复用 25 小时）：每小时定时清理自动删掉过期副本
            clock.Advance(TimeSpan.FromHours(10));
            Check(!File.Exists(path1), "拨快时钟过 24 小时后被定时清理删除");

            // 6. --out 相对路径、out_exists、--overwrite、上级目录不存在
            string workDir = Path.Combine(root, "work");
            Directory.CreateDirectory(workDir);
            var (outRes, _) = CallWithConnection(service, workDir, "clip", "read", imgId, "--out", "shot.png");
            var outJson = ParseOk(outRes, "read --out");
            string outPath = Path.Combine(workDir, "shot.png");
            Check(outJson.GetProperty("path").GetString() == outPath && !outJson.TryGetProperty("expires_at", out _), "--out 相对路径按 cwd 解析且无 expires_at");
            Check(File.ReadAllBytes(outPath).SequenceEqual(png), "--out 内容与原图一致");

            var (existsRes, _) = CallWithConnection(service, workDir, "clip", "read", imgId, "--out", "shot.png");
            ParseErr(existsRes, "out_exists", 4, "目标已存在报 out_exists");

            var (overwriteRes, _) = CallWithConnection(service, workDir, "clip", "read", imgId, "--out", "shot.png", "--overwrite");
            ParseOk(overwriteRes, "--overwrite 覆盖成功");

            var (missingParentRes, _) = CallWithConnection(service, workDir, "clip", "read", imgId, "--out", Path.Combine(workDir, "no-such-dir", "a.png"));
            ParseErr(missingParentRes, "invalid_argument", 2, "上级目录不存在报 invalid_argument");

            // 7. 远端图片：默认 image_not_local，--thumbnail 返回缩略图，--fetch 走云下载
            string remoteId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            string thumbPath = Path.Combine(root, "remote.thumb.png");
            byte[] thumbPng = CreateSolidPng(4, 4, 50, 60, 70);
            File.WriteAllBytes(thumbPath, thumbPng);
            history.SeedEntriesForTest([
                new StoredClip(new ClipEntry(remoteId, ClipKind.Image, null, null, new ClipPicture(thumbPath), 800, 600, "微信", null, clock.GetUtcNow(), false)
                { Original = ClipOriginal.Remote, SourceDevice = "笔记本" }, "cloud:r1", Replica: new ClipReplica("owner", "r1", "dev-nb", 1, 0, 0, Thumb: "t1", Orig: "o1"))
            ]);
            history.CloudLink.DeviceName = id => id == "dev-nb" ? "笔记本" : null;

            ParseErr(Call(service, "clip", "read", remoteId), "image_not_local", 4, "远端原图默认报 image_not_local");

            var readThumb = ParseOk(Call(service, "clip", "read", remoteId, "--thumbnail"), "read --thumbnail");
            Check(readThumb.GetProperty("thumbnail").GetBoolean(), "--thumbnail 返回 thumbnail=true");
            string thumbOut = readThumb.GetProperty("path").GetString()!;
            Check(File.ReadAllBytes(thumbOut).SequenceEqual(thumbPng), "缩略图字节一致");

            // --fetch 失败（配额超限）
            history.CloudLink.FetchOriginal = (_, _) => Task.FromResult(new CloudResult("quota_exceeded"));
            var fetchFail = ParseErr(Call(service, "clip", "read", remoteId, "--fetch"), "fetch_failed", 7, "--fetch 配额失败报 fetch_failed");
            Check(fetchFail.GetProperty("message").GetString()!.Contains(Strings.Clipboard_OriginalQuota), "fetch_failed 携带原因");

            // --fetch 成功
            byte[] fetchedFullPng = CreateSolidPng(20, 20, 200, 100, 50);
            history.CloudLink.FetchOriginal = (cid, _) =>
            {
                var c = history.Lookup(cid)!;
                history.SetDownload(c, thumbnail: false, fetchedFullPng, ClipOriginal.Local);
                return Task.FromResult(new CloudResult());
            };
            var fetchOk = ParseOk(Call(service, "clip", "read", remoteId, "--fetch"), "--fetch 成功");
            Check(!fetchOk.TryGetProperty("thumbnail", out _), "原图不带 thumbnail");
            string fullOut = fetchOk.GetProperty("path").GetString()!;
            Check(fullOut != thumbOut && File.ReadAllBytes(fullOut).SequenceEqual(fetchedFullPng), "原图不与缩略图缓存冲突且字节一致");

            // 8. 能力停用清空临时目录
            Check(Directory.GetFiles(tempAgentDir).Length > 0, "停用前临时目录有文件");
            cache.StopAndClear();
            Check(Directory.GetFiles(tempAgentDir).Length == 0, "能力停用后临时目录清空");

            // 9. 目录超限按最旧的淘汰（用小容量上限 1000 字节验证）
            string evictDir = Path.Combine(root, "Pane-agent-evict");
            using var smallCache = new AgentImageCache(evictDir, clock, maxBytes: 1000);
            string srcA = Path.Combine(root, "a.bin"), srcB = Path.Combine(root, "b.bin"), srcC = Path.Combine(root, "c.bin");
            File.WriteAllBytes(srcA, new byte[450]);
            File.WriteAllBytes(srcB, new byte[450]);
            File.WriteAllBytes(srcC, new byte[450]);
            var cA = smallCache.GetOrCopy("e1", false, srcA);
            clock.Advance(TimeSpan.FromMinutes(1));
            var cB = smallCache.GetOrCopy("e2", false, srcB);
            clock.Advance(TimeSpan.FromMinutes(1));
            var cC = smallCache.GetOrCopy("e3", false, srcC);
            Check(!File.Exists(cA.Path) && File.Exists(cB.Path) && File.Exists(cC.Path), "超过容量上限从最旧的文件淘汰");

            Console.WriteLine("PASS TestImagesCacheClockAndFetch");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task TestReadinessWaitAndModuleDisabled()
    {
        string root = Directory.CreateTempSubdirectory("pane104-ready-").FullName;
        try
        {
            using var cache = new AgentImageCache(Path.Combine(root, "temp"));

            // 1. 剪贴板停用报 module_disabled
            var disabledSvc = new AgentService("2.1.0", id => id != ModuleIds.Clipboard, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(null, true)), cache).Register(disabledSvc);
            ParseErr(Call(disabledSvc, "clip", "list"), "module_disabled", 4, "剪贴板停用 clip list");
            ParseErr(Call(disabledSvc, "clip", "search", "x"), "module_disabled", 4, "剪贴板停用 clip search");
            ParseErr(Call(disabledSvc, "clip", "read", "abc"), "module_disabled", 4, "剪贴板停用 clip read");

            // 2. 启动中等待就绪：80ms 后就绪应成功
            var tcs = new TaskCompletionSource<IAgentClipboard>(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = CreateStore(Path.Combine(root, "data"));
            using var history = new ClipboardHistory(store, new FakeSource(), new FakeWriter(), new FakeImages());
            await history.Ready;

            var waitSvc = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(async ct => new AgentClipboardAccess(await tcs.Task.WaitAsync(ct), false), cache, readyTimeout: TimeSpan.FromSeconds(5)).Register(waitSvc);

            var req = new AgentRequest("11111111111111111111111111111111", ["clip", "list"], root, "2.1.0", 1, null, null);
            var pending = waitSvc.HandleAsync(new AgentConnection(req, null, (_, _) => Task.CompletedTask), default);
            await Task.Delay(80);
            Check(!pending.IsCompleted, "历史未就绪时在等待");
            tcs.SetResult(history);
            var ok = await pending;
            ParseOk(ok, "等待剪贴板就绪后成功");

            // 3. 超时报 history_unavailable（测试缩短超时到 120ms，产品默认 25 秒）
            var never = new TaskCompletionSource<IAgentClipboard>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeoutSvc = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(async ct => new AgentClipboardAccess(await never.Task.WaitAsync(ct), false), cache, readyTimeout: TimeSpan.FromMilliseconds(120)).Register(timeoutSvc);
            var timedOut = await timeoutSvc.HandleAsync(new AgentConnection(req, null, (_, _) => Task.CompletedTask), default);
            ParseErr(timedOut, "history_unavailable", 4, "等待超时报 history_unavailable");

            // 4. 共用 AgentClipboardGate：clip 命令与 secret --from-clip 共享同一个 25 秒上限与事件唤醒
            Check(AgentClipCommands.DefaultReadyTimeout == TimeSpan.FromSeconds(25) && SecretCommands.ClipWait == TimeSpan.FromSeconds(25), "统一 25 秒等待上限");
            bool clipEnabled = true;
            var sharedGate = new AgentClipboardGate(() => clipEnabled);
            var gateSvc = new AgentService("2.1.0", _ => clipEnabled, () => false, enabled: true);
            new AgentClipCommands(sharedGate.WaitAsync, cache, readyTimeout: TimeSpan.FromSeconds(5)).Register(gateSvc);
            var gatePending = gateSvc.HandleAsync(new AgentConnection(req, null, (_, _) => Task.CompletedTask), default);
            var secretPending = ((ISecretClipSource)sharedGate).WaitReadyAsync(TimeSpan.FromSeconds(5), default);
            await Task.Delay(50);
            Check(!gatePending.IsCompleted && !secretPending.IsCompleted, "共用门控未就绪时两边均等待");
            sharedGate.SetHistory(history);
            ParseOk(await gatePending, "共用门控唤醒 clip list");
            Check(await secretPending, "共用门控同时唤醒 secret --from-clip");

            // 启动失败（已配置启用但模块初始化失败）报 history_unavailable 而非 module_disabled
            var failedGate = new AgentClipboardGate(() => true, () => true);
            failedGate.NotifyModulesInitialized();
            var failedAccess = await failedGate.WaitAsync(TimeSpan.FromSeconds(1), default);
            Check(failedAccess.Clipboard == null && !failedAccess.ModuleDisabled, "剪贴板初始化失败归类为 history_unavailable");

            Console.WriteLine("PASS TestReadinessWaitAndModuleDisabled");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task TestCallCompletedMetadata()
    {
        string root = Directory.CreateTempSubdirectory("pane104-log-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(root, "data"));
            var source = new FakeSource();
            using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
            await history.Ready;
            history.SetSensitiveEnabled(true);

            using var cache = new AgentImageCache(Path.Combine(root, "temp"));
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache).Register(service);

            source.Emit(new ClipboardContent(Text: "会议纪要", Source: "微信"));
            string fakeKey = FakeOpenAiKey("99aa");
            source.Emit(new ClipboardContent(Text: fakeKey, Source: "Microsoft Edge"));
            var snap = history.Snapshot();
            string normalId = snap.First(e => e.Source == "微信").Id;
            string sensId = snap.First(e => e.Source == "Microsoft Edge").Id;

            var (listOut, listConn) = CallWithConnection(service, root, "clip", "list", "--limit", "5");
            ParseOk(listOut, "log clip list");
            Check(listConn.Command == "clip list" && listConn.Count == 2 && listConn.Targets.Count == 0 && listConn.Query == null, "clip list 调用记录字段");

            string longQuery = new string('词', 120);
            var (searchOut, searchConn) = CallWithConnection(service, root, "clip", "search", longQuery, "--type", "text", "--pinned");
            ParseOk(searchOut, "log clip search");
            Check(searchConn.Command == "clip search" && searchConn.Count == 0 && searchConn.Targets.Count == 0, "clip search 调用记录基础字段");
            Check(searchConn.Query == new string('词', 100) + " --type text --pinned", "clip search Query 截断 100 字并带筛选参数");

            var (readNormalOut, readNormalConn) = CallWithConnection(service, root, "clip", "read", normalId);
            ParseOk(readNormalOut, "log clip read normal");
            Check(readNormalConn.Command == "clip read" && readNormalConn.Count == null && readNormalConn.Query == null, "clip read 无 Count/Query");
            Check(readNormalConn.Targets.Count == 1 && readNormalConn.Targets[0] == new AgentCallTarget(AgentTargetKind.Clip, normalId, "文本 · 微信"), "普通条目 Target");

            var (readSensOut, readSensConn) = CallWithConnection(service, root, "clip", "read", sensId);
            ParseOk(readSensOut, "log clip read sens");
            Check(readSensConn.Targets.Count == 1 && readSensConn.Targets[0] == new AgentCallTarget(AgentTargetKind.Clip, sensId, "文本 · Microsoft Edge (openai sk-p…99aa)"), "敏感条目 Target 带 kind 和 hint 且无明文");
            Check(!readSensConn.Targets[0].Label.Contains(fakeKey, StringComparison.Ordinal), "Target 不含明文");

            Console.WriteLine("PASS TestCallCompletedMetadata");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // 并发写入（捕获、删除、云同步到达）期间读写一致性与不泄密测试。
    static async Task TestConcurrencyConsistency()
    {
        string root = Directory.CreateTempSubdirectory("pane104-conc-").FullName;
        try
        {
            var store = CreateStore(Path.Combine(root, "data"));
            store.Save(store.Current with { Clipboard = store.Current.Clipboard with { Limit = 5000 } });
            var source = new FakeSource();
            using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
            await history.Ready;
            history.SetSensitiveEnabled(true);

            using var cache = new AgentImageCache(Path.Combine(root, "temp"));
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache).Register(service);

            string secretMarker = "sk-proj-ConcurrentSecret0123456789ABCDEF";
            var ids = new ConcurrentQueue<string>();
            using var cts = new CancellationTokenSource();

            // 并发写线程：本机捕获、删除、云同步到达（含敏感条目）
            var writer1 = Task.Run(() =>
            {
                for (int i = 0; i < 120; i++)
                {
                    if (i % 5 == 0)
                        source.Emit(new ClipboardContent(Text: secretMarker + i.ToString("D4"), Source: "Edge", WindowTitle: "Keys"));
                    else
                        source.Emit(new ClipboardContent(Text: $"普通文本消息-{i}", Source: "微信", WindowTitle: "聊天"));

                    var snap = history.Snapshot();
                    if (snap.Count > 0) ids.Enqueue(snap[0].Id);
                    if (i % 7 == 0 && ids.TryDequeue(out var del)) history.Delete(del);
                }
            });

            var writer2 = Task.Run(() =>
            {
                for (int i = 0; i < 80; i++)
                {
                    string text = i % 4 == 0 ? secretMarker + "C" + i.ToString("D3") : $"云同步消息-{i}";
                    var incoming = new ClipEntry(Guid.NewGuid().ToString("N"), ClipKind.Text, text, null, null, null, null, "Notes", null, DateTimeOffset.UtcNow, false);
                    var replica = new ClipReplica("owner", "cloud-" + i, "dev-remote", i + 1, 0, 0);
                    history.CloudApply(incoming, replica, null, "hash-" + i, newRemote: true);
                }
            });

            // 并发读线程：list 翻页、search 敏感词与普通词、read
            var readerErrors = new ConcurrentBag<Exception>();
            var readers = Enumerable.Range(0, 4).Select(r => Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 80; i++)
                    {
                        var l = Call(service, "clip", "list", "--limit", "15");
                        Check(l.Response.Exit == 0, "并发 list 成功");
                        Check(!l.Response.Stdout!.Contains(secretMarker, StringComparison.Ordinal), "并发 list 绝不泄漏敏感明文");

                        var s1 = Call(service, "clip", "search", "ConcurrentSecret");
                        Check(s1.Response.Exit == 0 && ParseOk(s1, "并发 search secret").GetProperty("items").GetArrayLength() == 0, "并发 search 绝不命中敏感正文");

                        var s2 = Call(service, "clip", "search", "普通文本");
                        Check(s2.Response.Exit == 0 && !s2.Response.Stdout!.Contains(secretMarker, StringComparison.Ordinal), "并发 search 普通词不泄漏敏感明文");

                        if (ids.TryPeek(out var id))
                        {
                            var rd = Call(service, "clip", "read", id);
                            Check(rd.Response.Exit is 0 or 3, "并发 read 要么成功要么已删报 clip_not_found");
                            Check(!rd.Response.Stdout!.Contains(secretMarker, StringComparison.Ordinal), "并发 read 绝不泄漏敏感明文");
                        }
                    }
                }
                catch (Exception ex) { readerErrors.Add(ex); }
            })).ToArray();

            await Task.WhenAll([writer1, writer2, .. readers]);
            if (!readerErrors.IsEmpty) throw new AggregateException(readerErrors);
            Console.WriteLine("PASS TestConcurrencyConsistency");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // 性能测试（12.4）：5 万条历史下 clip list 第一页 <= 100 ms、clip search <= 300 ms（Pane 内处理时间）。
    static async Task TestPerformance50k()
    {
        string root = Directory.CreateTempSubdirectory("pane104-perf-").FullName;
        try
        {
            var baseTime = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.FromHours(8));
            var clock = new TestClock(baseTime);
            var store = CreateStore(Path.Combine(root, "data"));

            using var history = new ClipboardHistory(store, new FakeSource(), new FakeWriter(), new FakeImages());
            history.CloudLink.Time = clock;
            await history.Ready;

            const int total = 50_000;
            var seed = new List<StoredClip>(total);
            var normalSens = new ClipSensitivity(false, "", "", [], [], null, SensitiveDetector.CurrentVersion);
            string[] apps = ["微信", "Visual Studio Code", "Microsoft Edge", "记事本", "资源管理器"];
            for (int i = 0; i < total; i++)
            {
                string id = i.ToString("x32");
                var copiedAt = baseTime.AddSeconds(-total + i);
                string app = apps[i % apps.Length];
                ClipEntry entry;
                if (i % 1000 == 500)
                {
                    string key = FakeOpenAiKey((i % 10000).ToString("D4"));
                    var sens = SensitiveDetector.Evaluate(ClipKind.Text, key, ClipSourceMarkers.None, null, true);
                    entry = new ClipEntry(id, ClipKind.Text, key, null, null, null, null, "Microsoft Edge", null, copiedAt, false)
                    { WindowTitle = "API Keys", Sensitivity = sens };
                }
                else
                {
                    string text = i == 12345
                        ? "这是一条专门用于命中搜索测试的唯一关键词 PanePerfNeedle2026 内容"
                        : $"历史剪贴板第 {i} 条正文内容，用于性能基准测试与检索验证，来自 {app}";
                    entry = new ClipEntry(id, ClipKind.Text, text, null, null, null, null, app, null, copiedAt, i % 50 == 0)
                    { WindowTitle = "窗口-" + (i % 200), Sensitivity = normalSens };
                }
                seed.Add(new StoredClip(entry, "fp:" + i));
            }
            history.SeedEntriesForTest(seed);

            using var cache = new AgentImageCache(Path.Combine(root, "temp"), clock);
            var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
            new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache, clock).Register(service);

            // 预热 JIT
            for (int i = 0; i < 3; i++)
            {
                ParseOk(Call(service, "clip", "list"), "warmup list");
                ParseOk(Call(service, "clip", "search", "PanePerfNeedle2026"), "warmup search hit");
                ParseOk(Call(service, "clip", "search", "NoSuchTokenAnywhere9999"), "warmup search miss");
            }

            List<double> Measure(string[] argv, int runs, Action<JsonElement> verify)
            {
                var samples = new List<double>(runs);
                for (int i = 0; i < runs; i++)
                {
                    var sw = Stopwatch.StartNew();
                    var outcome = Call(service, argv);
                    sw.Stop();
                    samples.Add(sw.Elapsed.TotalMilliseconds);
                    verify(ParseOk(outcome, string.Join(' ', argv)));
                }
                return samples;
            }

            var listSamples = Measure(["clip", "list"], 15, r => Check(r.GetProperty("items").GetArrayLength() == 20, "50k list 返回 20 条"));
            var searchHitSamples = Measure(["clip", "search", "PanePerfNeedle2026"], 10, r => Check(r.GetProperty("items").GetArrayLength() == 1, "50k search 命中 1 条"));
            var searchMissSamples = Measure(["clip", "search", "NoSuchTokenAnywhere9999"], 10, r => Check(r.GetProperty("items").GetArrayLength() == 0, "50k search 未命中 0 条"));
            var searchCommonSamples = Measure(["clip", "search", "性能基准"], 10, r => Check(r.GetProperty("items").GetArrayLength() == 20, "50k search 高频词返回 20 条"));

            var listStat = EntryRunner.Stats(listSamples);
            var hitStat = EntryRunner.Stats(searchHitSamples);
            var missStat = EntryRunner.Stats(searchMissSamples);
            var commonStat = EntryRunner.Stats(searchCommonSamples);

            Console.WriteLine($"MEASURE perf-50k clip-list median={listStat.Median:F2}ms p95={listStat.P95:F2}ms max={listStat.Max:F2}ms");
            Console.WriteLine($"MEASURE perf-50k clip-search-hit median={hitStat.Median:F2}ms p95={hitStat.P95:F2}ms max={hitStat.Max:F2}ms");
            Console.WriteLine($"MEASURE perf-50k clip-search-miss median={missStat.Median:F2}ms p95={missStat.P95:F2}ms max={missStat.Max:F2}ms");
            Console.WriteLine($"MEASURE perf-50k clip-search-common median={commonStat.Median:F2}ms p95={commonStat.P95:F2}ms max={commonStat.Max:F2}ms");

            Check(listStat.P95 <= 100.0, $"5 万条 clip list P95 须 <= 100 ms（实际 {listStat.P95:F2} ms）");
            Check(hitStat.P95 <= 300.0, $"5 万条 clip search(hit) P95 须 <= 300 ms（实际 {hitStat.P95:F2} ms）");
            Check(missStat.P95 <= 300.0, $"5 万条 clip search(miss) P95 须 <= 300 ms（实际 {missStat.P95:F2} ms）");
            Check(commonStat.P95 <= 300.0, $"5 万条 clip search(common) P95 须 <= 300 ms（实际 {commonStat.P95:F2} ms）");
            Console.WriteLine("PASS TestPerformance50k");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // 真实 pane.exe 走管道端到端调用 clip list / search / read（含敏感与图片）。
    static async Task TestRealPipeIntegration(string entry)
    {
        string root = Directory.CreateTempSubdirectory("pane104-e2e-").FullName;
        string instance = "pane104-e2e-" + Guid.NewGuid().ToString("N")[..8];
        string key = AgentWire.InstanceKey(EntryRunner.Production(entry), instance, Environment.UserName);
        var env = new Dictionary<string, string?> { ["PANE_INSTANCE"] = instance };

        var store = CreateStore(Path.Combine(root, "data"));
        var source = new FakeSource();
        using var history = new ClipboardHistory(store, source, new FakeWriter(), new FakeImages());
        await history.Ready;
        history.SetSensitiveEnabled(true);

        using var cache = new AgentImageCache(Path.Combine(root, "temp-agent"));
        var service = new AgentService("2.1.0", _ => true, () => false, enabled: true);
        var recorded = new ConcurrentQueue<(AgentConnection Connection, string Result)>();
        service.CallCompleted += (conn, result, _) => recorded.Enqueue((conn, result));
        new AgentClipCommands(_ => Task.FromResult(new AgentClipboardAccess(history, false)), cache).Register(service);
        using var instanceMutex = new Mutex(false, AgentWire.InstanceMutex(key));
        service.Listen(AgentWire.PipeName(key));
        try
        {
            source.Emit(new ClipboardContent(Text: "端到端测试正文", Source: "微信", WindowTitle: "对话"));
            string fakeKey = FakeOpenAiKey("e2e1");
            source.Emit(new ClipboardContent(Text: fakeKey, Source: "Microsoft Edge", WindowTitle: "OpenAI"));
            byte[] png = CreateSolidPng(8, 8, 10, 200, 100);
            source.Emit(new ClipboardContent(Png: png, Source: "截图", Screenshot: true));

            var caps = await EntryRunner.Run(entry, ["capabilities"], env);
            Check(caps.Exit == 0 && caps.Json().GetProperty("result").GetProperty("features").GetProperty("clipboard_read").GetProperty("available").GetBoolean(), "pane.exe capabilities clipboard_read 可用");

            var list = await EntryRunner.Run(entry, ["clip", "list", "--limit", "5"], env);
            Check(list.Exit == 0 && list.Json().GetProperty("result").GetProperty("items").GetArrayLength() == 3, "pane.exe clip list 返回 3 条");
            Check(!list.Out.Contains(fakeKey, StringComparison.Ordinal), "pane.exe clip list 不含敏感明文");

            var searchKey = await EntryRunner.Run(entry, ["clip", "search", "e2e1"], env);
            Check(searchKey.Exit == 0 && searchKey.Json().GetProperty("result").GetProperty("items").GetArrayLength() == 0, "pane.exe clip search 不命中敏感正文");

            var snap = history.Snapshot();
            string sensId = snap.First(e => e.Source == "Microsoft Edge").Id;
            string imgId = snap.First(e => e.Kind == ClipKind.Image).Id;

            var readSens = await EntryRunner.Run(entry, ["clip", "read", sensId], env);
            Check(readSens.Exit == 0 && readSens.Json().GetProperty("result").GetProperty("content_withheld").GetBoolean(), "pane.exe clip read 敏感返回 content_withheld");

            var readImg = await EntryRunner.Run(entry, ["clip", "read", imgId], env);
            Check(readImg.Exit == 0, "pane.exe clip read 图片成功");
            string imgPath = readImg.Json().GetProperty("result").GetProperty("path").GetString()!;
            Check(File.Exists(imgPath) && File.ReadAllBytes(imgPath).SequenceEqual(png), "pane.exe 返回的图片 PNG 字节一致");

            await Task.Delay(100);
            Check(recorded.Any(r => r.Connection.Command == "clip read" && r.Connection.Targets.Any(t => t.Id == sensId)), "真实管道调用触发 CallCompleted 且带 Targets");
            Console.WriteLine("PASS TestRealPipeIntegration");
        }
        finally
        {
            await service.DisposeAsync();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
