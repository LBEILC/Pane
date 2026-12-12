using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Cloud;
using Pane.Services.Modules;
using Pane.Services.Ocr;
using Pane.Services.Translation;
using Pane.Settings;

internal static class TranslationTests
{
    sealed class FixtureAi : IAiService
    {
        public int Calls;
        public bool Configured;
        public string Answer = "";
        public string? Prompt;
        public AiStatus Status => Configured ? AiStatus.Ready : AiStatus.NotConfigured;
        public string CurrentModelName => "fixture-model";
        public IReadOnlyList<AiAction> Actions => [];
        public event EventHandler? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public async IAsyncEnumerable<string> RunAsync(AiRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            if (!Configured) throw new AiCredentialException("fixture");
            Prompt = request.Text;
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return Answer;
        }
    }

    sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }

    internal static async Task<int> Run(PaneSettings defaults)
    {
        int count = 0;
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); count++; }
        async Task Problem(TranslationProblem expected, Func<Task> call)
        {
            try { await call(); } catch (TranslationException e) { Check(e.Problem == expected, "翻译错误映射 " + expected); return; }
            throw new InvalidOperationException("缺少翻译错误 " + expected);
        }
        string root = TestResults.NewDirectory("translation-");
        var store = new SettingsStore(root, defaults);
        store.Load();
        var infos = new[] { new ModuleInfo("translation", ModuleCategory.Translate, "translate", true, []) };
        foreach (bool enabled in new[] { false, true })
        {
            foreach (var modules in new Dictionary<string, bool>?[] { null, new() { ["ai"] = enabled } })
                Check(ModuleSettings.Normalize(defaults with { Modules = modules, Ai = defaults.Ai with { Disabled = !enabled } }, infos)
                    .Modules!["translation"] == enabled, "旧模块继承 AI");
            var explicitChoice = defaults with { Modules = new() { ["ai"] = enabled, ["translation"] = !enabled } };
            Check(ModuleSettings.Normalize(explicitChoice, infos).Modules!["translation"] != enabled, "已有翻译选择");
            store.Save(explicitChoice);
            store.UpdateFromSync(s => s with { Modules = new() { ["ai"] = enabled } });
            Check(store.Current.Modules!["translation"] != enabled, "旧同步保留本机选择");
            store.UpdateFromSync(s => s with { Modules = null, Ai = s.Ai with { Disabled = !enabled } });
            Check(store.Current.Modules!["translation"] != enabled && store.Current.Modules["ai"] == enabled, "整表缺省仍保留已有翻译选择");
        }
        store.Save(defaults with { Modules = new() { ["ai"] = false } });
        int syncEvents = 0;
        store.SyncedModulesChanged += () => syncEvents++;
        store.UpdateFromSync(s => s with { Modules = new() { ["ai"] = true } });
        Check(store.Current.Modules!["translation"] && syncEvents == 1, "两端旧设置按来端 AI 补齐");
        var legacy = JsonSerializer.SerializeToNode(defaults, SettingsJson.Default.PaneSettings)!.AsObject();
        legacy["Screenshot"]!.AsObject().Remove("TranslateInPlace");
        legacy["Ai"]!.AsObject().Remove("Translation");
        var loaded = legacy.Deserialize(SettingsJson.Default.PaneSettings)!;
        Check(loaded.Screenshot.TranslateInPlace && loaded.Ai.TranslationOptions.Source == TranslationSource.Ai, "旧字段默认");

        bool enabledAi = false;
        var ai = new FixtureAi();
        int hits = 0;
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond = (_, _) => throw new InvalidOperationException("意外联网");
        using var service = new TranslationService(store, ai, () => enabledAi,
            _ => new FixtureHandler((r, ct) => { hits++; return respond(r, ct); }));
        int changes = 0;
        service.Changed += (_, _) => changes++;
        TranslationRequest request = new([new(3, "First"), new(9, "Second")], "zh");
        async Task<string> Text(string input, string target = "zh")
        {
            var chunks = new List<string>();
            await foreach (string chunk in service.TranslateTextAsync(input, target, default)) chunks.Add(chunk);
            return chunks.Single();
        }
        Check(service.Status == TranslationStatus.AiDisabled, "停用 AI 状态");
        await Problem(TranslationProblem.AiDisabled, () => service.TranslateBlocksAsync(request, default));
        await Problem(TranslationProblem.AiDisabled, () => Text("Hello"));
        Check(ai.Calls == 0 && hits == 0, "AI 停用零请求");
        enabledAi = true;
        Check(service.Status == TranslationStatus.AiUnavailable, "AI 未配置状态");
        try { await Text("Hello"); throw new InvalidOperationException("未配置仍成功"); } catch (AiCredentialException) { count++; }
        ai.Configured = true;
        foreach (string answer in new[] { "[3] 一", "[3] 一\n[3] 二", "[7] 一\n[9] 二", "一\n二", "[3] 一\n[9] " })
        {
            ai.Answer = answer;
            await Problem(TranslationProblem.Mismatch, () => service.TranslateBlocksAsync(request, default));
        }
        ai.Answer = "[9] 二\n[3] 一";
        var batch = await service.TranslateBlocksAsync(request, default);
        Check(batch.Items.SequenceEqual([new(3, "一"), new(9, "二")]) && ai.Prompt!.Contains("[9] Second"), "编号逐项对应");
        int aiCalls = ai.Calls;
        enabledAi = false;

        const string key = "fixture-private-translation-key";
        var options = new TranslationSettings(TranslationSource.Online, AzureRegion: "eastasia", YoudaoAppId: "app-fixture", LibreUrl: "http://127.0.0.1:4691");
        void Select(TranslationVendor vendor)
        {
            options = options with { Vendor = vendor };
            store.Save(store.Current with { Ai = store.Current.Ai with { Translation = options } });
        }
        static HttpResponseMessage Reply(int status, string body) => new((HttpStatusCode)status) { Content = new StringContent(body) };
        Select(TranslationVendor.Azure);
        Check(service.Status == TranslationStatus.NotConfigured, "在线未配置");
        service.SaveSecret(options.Vendor, key);
        respond = async (r, ct) =>
        {
            Check(r.RequestUri!.Query == "?api-version=3.0&to=zh-Hans" && r.Headers.GetValues("Ocp-Apim-Subscription-Region").Single() == "eastasia", "Azure 区域与语言");
            using var json = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            Check(json.RootElement.EnumerateArray().Select(x => x.EnumerateObject().Single().Name).All(x => x == "Text"), "仅文本字段");
            return Reply(200, """[{"translations":[{"text":"一"}]},{"translations":[{"text":"二"}]}]""");
        };
        Check(service.Status == TranslationStatus.Ready && await Text("  First \r\n\r\n\tSecond\n") == "  一 \r\n\r\n\t二\n", "在线整段、保留空行缩进");
        Check((await service.TranslateBlocksAsync(request, default)).Items.Count == 2 && ai.Calls == aiCalls, "禁用 AI 时在线两条路径");
        int before = hits;
        await Problem(TranslationProblem.Unsupported, () => Text("First", "xx"));
        Check(hits == before, "非法语向不发送");
        foreach (var status in new[] { 401, 403 })
        {
            respond = (_, _) => Task.FromResult(Reply(status, key));
            await Problem(TranslationProblem.Credential, () => Text("Hello"));
        }
        foreach (var language in new[] { "en", "ja" })
        {
            respond = (r, _) =>
            {
                Check(r.RequestUri!.Query.EndsWith("to=" + language), "Azure 英日目标语");
                return Task.FromResult(Reply(200, """[{"translations":[{"text":"ok"}]}]"""));
            };
            await Text("Hello", language);
        }
        respond = (_, _) => throw new HttpRequestException("fixture");
        await Problem(TranslationProblem.Network, () => Text("Hello"));
        respond = (_, _) => throw new TaskCanceledException();
        await Problem(TranslationProblem.Network, () => Text("Hello"));
        respond = (_, _) => Task.FromResult(Reply(200, "[]"));
        await Problem(TranslationProblem.Mismatch, () => service.TranslateBlocksAsync(request, default));
        before = hits;
        respond = (_, _) => { var response = Reply(429, key); response.Headers.RetryAfter = new(TimeSpan.Zero); return Task.FromResult(response); };
        await Problem(TranslationProblem.RateLimited, () => Text("Hello"));
        Check(hits == before + 2, "持续限流只重试一次");
        var sizes = new List<int>();
        respond = async (r, ct) =>
        {
            using var json = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            var rows = json.RootElement.GetArrayLength();
            sizes.Add(rows);
            return Reply(200, "[" + string.Join(',', Enumerable.Repeat("""{"translations":[{"text":"ok"}]}""", rows)) + "]");
        };
        var many = Enumerable.Range(0, 1001).Select(i => new TranslationItem(i, "x")).ToList();
        many.Add(new(1001, new string('x', 50000)));
        many.Add(new(1002, new string('x', 50001)));
        var limited = await service.TranslateBlocksAsync(new(many, "en"), default);
        Check(sizes.SequenceEqual([1000, 1, 1]) && limited.Items[^1].Problem == TranslationProblem.TooLong, "Azure 按条数及字符分批、单块超长保留局部失败");
        options = options with { AzureRegion = null };
        Select(TranslationVendor.Azure);
        respond = (r, _) =>
        {
            Check(!r.Headers.Contains("Ocp-Apim-Subscription-Region"), "全局资源无区域头");
            return Task.FromResult(Reply(403, """{"error":{"code":403001}}"""));
        };
        await Problem(TranslationProblem.Quota, () => Text("First"));
        Select(TranslationVendor.DeepL);
        service.SaveSecret(options.Vendor, key + ":fx");
        int deepHits = 0;
        respond = async (r, ct) =>
        {
            Check(r.RequestUri!.Host == "api-free.deepl.com" && r.Headers.Authorization?.Scheme == "DeepL-Auth-Key", "DeepL Free 认证");
            using var json = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            var values = json.RootElement.GetProperty("text");
            Check(json.RootElement.GetProperty("target_lang").GetString() == "ZH-HANS", "DeepL 目标语");
            Check(values.GetArrayLength() == (deepHits == 0 ? 50 : 1), "不重发已成功批次");
            if (++deepHits == 2)
            {
                var retry = Reply(429, "");
                retry.Headers.RetryAfter = new(TimeSpan.Zero);
                return retry;
            }
            return Reply(200, "{\"translations\":[" + string.Join(',', values.EnumerateArray().Select(_ => """{"text":"好"}""")) + "]}");
        };
        batch = await service.TranslateBlocksAsync(new(Enumerable.Range(0, 51).Select(i => new TranslationItem(i, "a")).ToArray(), "zh"), default);
        Check(deepHits == 3 && batch.Items.Count == 51, "429 只重试当前批次");
        service.SaveSecret(options.Vendor, key);
        respond = (r, _) => { Check(r.RequestUri!.Host == "api.deepl.com", "DeepL Pro"); return Task.FromResult(Reply(456, key)); };
        await Problem(TranslationProblem.Quota, () => Text("Hello"));
        Select(TranslationVendor.Youdao);
        service.SaveSecret(options.Vendor, key);
        var longText = "abcdefghijklmnopqrstuvwxyz";
        respond = async (r, ct) =>
        {
            var fields = (await r.Content!.ReadAsStringAsync(ct)).Split('&').Select(pair => pair.Split('=')).ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));
            string signed = "app-fixtureabcdefghij26qrstuvwxyz" + fields["salt"] + fields["curtime"] + key;
            Check(fields["sign"] == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(signed))) &&
                fields["to"] == "zh-CHS" && fields["q"] == longText, "有道 v3 截断签名");
            return Reply(200, """{"errorCode":"401"}""");
        };
        await Problem(TranslationProblem.Quota, () => Text(longText));
        respond = (_, _) => Task.FromResult(Reply(200, """{"errorCode":"202"}"""));
        await Problem(TranslationProblem.Credential, () => Text("Hello"));
        Select(TranslationVendor.Libre);
        int libreHits = 0;
        respond = async (r, ct) =>
        {
            using var json = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            Check(r.RequestUri!.IsLoopback && !json.RootElement.TryGetProperty("api_key", out _) &&
                json.RootElement.GetProperty("source").GetString() == "auto", "Libre 匿名回环");
            var q = json.RootElement.GetProperty("q");
            libreHits++;
            return q.ValueKind == JsonValueKind.Array ? Reply(422, "") : Reply(200, """{"translatedText":"译"}""");
        };
        Check((await service.TranslateBlocksAsync(request, default)).Items.All(i => i.Text == "译") && libreHits == 3, "Libre 数组不支持逐条回落");
        service.SaveSecret(options.Vendor, key);
        respond = async (r, ct) =>
        {
            using var json = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
            Check(json.RootElement.GetProperty("q").GetString() == "Hello" && json.RootElement.GetProperty("api_key").GetString() == key, "固定连接测试");
            return Reply(200, """{"translatedText":"你好"}""");
        };
        Check(await service.TestAsync(options.Vendor, default) == "你好", "Libre 测试连接");
        options = options with { LibreUrl = "http://localhost:4691" };
        Select(options.Vendor);
        before = hits;
        await Problem(TranslationProblem.NotConfigured, () => Text("First"));
        Check(service.SecretMask(options.Vendor) == null && hits == before, "跨主机不带旧凭据");
        service.SaveSecret(options.Vendor, "");
        Check(service.Status == TranslationStatus.Ready && changes > 0, "删除密钥可回到匿名服务");
        foreach (string bad in new[] { "http://example.org", "https://user:pwd@example.org", "https://example.org?k=v", "file:///x" })
            Check(!TranslationSettings.ValidLibreUrl(bad), "拒绝不安全地址");

        var file = File.ReadAllText(Path.Combine(root, "settings.json"));
        var exported = JsonNode.Parse(file)!.AsObject();
        LocalSettingsFields.Apply(exported, null);
        Check(!file.Contains(key) && exported["Ai"]!["Translation"] == null && !exported.ToJsonString().Contains(key), "设置和备份不含凭据");
        var leaves = SyncData.Leaves(store.Current);
        Check(leaves.All(p => !p.Key.StartsWith("Ai.Translation.", StringComparison.Ordinal)) &&
            SyncData.IsLocal("Ai.Translation.LibreUrl") && !leaves.ToJsonString().Contains(key), "同步排除翻译配置");
        var patched = SyncData.Apply(store.Current, new JsonObject { ["Ai"] = new JsonObject {
            ["Translation"] = new JsonObject { ["LibreUrl"] = "https://example.org" } } });
        Check(patched.Ai.Translation == store.Current.Ai.Translation, "整项同步也保留本机翻译凭据绑定");
        Check(Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories).All(f => !File.ReadAllText(f).Contains(key)) &&
            Directory.EnumerateFiles(root, "*.bin").All(f => !Encoding.UTF8.GetString(File.ReadAllBytes(f)).Contains(key)), "日志及密文");
        foreach (bool stop in new[] { false, true })
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            respond = async (_, ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); return Reply(200, ""); };
            var pending = Text("Hello");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (stop) service.Dispose(); else service.SaveSecret(options.Vendor, key);
            try { await pending; throw new InvalidOperationException("未取消过期请求"); } catch (OperationCanceledException) { count++; }
        }

        // 用真实 HTTP 栈验证自建服务的固定路径，以及 307 时不会把请求正文里的凭据转发出去。
        await using (var destination = new UpdateServer())
        await using (var local = new UpdateServer())
        {
            options = options with { LibreUrl = local.Url.GetLeftPart(UriPartial.Authority) };
            store.Save(store.Current with { Ai = store.Current.Ai with { Translation = options, ProxyMode = AiProxyMode.None } });
            using var direct = new TranslationService(store, ai, () => false);
            direct.SaveSecret(TranslationVendor.Libre, key);
            local.Respond = path =>
            {
                Check(path == "/translate", "自建服务路径");
                return Task.FromResult<UpdateServer.Reply?>(new(200, Encoding.UTF8.GetBytes("""{"translatedText":"你好"}"""), "application/json"));
            };
            Check(await direct.TestAsync(TranslationVendor.Libre, default) == "你好", "真实回环 HTTP 请求");
            local.Respond = _ => Task.FromResult<UpdateServer.Reply?>(new(307, [], Location: destination.Url.AbsoluteUri));
            await Problem(TranslationProblem.Other, () => direct.TestAsync(TranslationVendor.Libre, default));
            Check(destination.Requests == 0, "重定向不转发凭据");
        }

        store.Save(store.Current with { Ai = store.Current.Ai with { Translation = null } });
        var aiStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var realAi = new AiService(store, new AiEndpoints { WrapHandler = original =>
        {
            original.Dispose();
            return new FixtureHandler(async (_, ct) =>
            {
                aiStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Reply(200, "");
            });
        } }))
        using (var withAi = new TranslationService(store, realAi, () => true))
        {
            realAi.SaveApiKey("fixture-before");
            var pending = withAi.TranslateBlocksAsync(request, default);
            await aiStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            realAi.SaveApiKey("fixture-after");
            try { await pending; throw new InvalidOperationException("AI 换密钥后旧请求仍返回"); }
            catch (OperationCanceledException) { count++; }
        }

        void Layout(OcrBackdrop expected)
        {
            var pixels = new byte[200 * 90 * 4];
            for (int y = 0; y < 90; y++) for (int x = 0; x < 200; x++)
            {
                byte channel = expected switch { OcrBackdrop.Solid => 235, OcrBackdrop.Gradient => (byte)x, _ => (byte)((x + y) % 2 * 255) };
                int p = (y * 200 + x) * 4;
                pixels[p] = pixels[p + 1] = pixels[p + 2] = channel;
                pixels[p + 3] = 255;
            }
            pixels.AsSpan((12 * 200 + 15) * 4, 8 * 4).Clear();
            var lines = new OcrTextLine[] { new("First line", new(10,10,80,12)), new("第二栏", new(115,10,65,12)),
                new("second line", new(11,26,76,12)), new("正文", new(115,26,64,12)), new("按钮", new(10,60,23,12)), new("竖排", new(178,38,9,35)) };
            var layout = LayoutAnalysis.Build(new(200,90,pixels), OcrRecognitionResult.FromSystem("fixture") with { Lines = lines }, 4, default);
            var first = layout.Blocks.First();
            Check(first.Lines.Count == 2 && first.Text == "First line second line" && first.LineHeight == 16 && first.Backdrop == expected, "同栏合块、采样 " + expected);
            Check(layout.Blocks.Count == 4 && layout.Blocks[1].Text == "第二栏正文" && layout.Blocks.Count(b => b.Vertical) == 1 && layout.Angle == 4, "独立列、竖排和按钮");
            if (expected == OcrBackdrop.Solid) Check(first.Background == 0xebebeb && first.Foreground == 0, "准确采样纯色与字色");
            if (expected == OcrBackdrop.Gradient) Check(first.Gradient is { Vertical: false } g && g.Start < g.End, "渐变方向和端点");
        }
        foreach (var backdrop in Enum.GetValues<OcrBackdrop>()) Layout(backdrop);
        try { LayoutAnalysis.Build(new(1,1,new byte[4]), OcrRecognitionResult.FromSystem(null), null, new(true)); throw new InvalidOperationException("未取消识别"); }
        catch (OperationCanceledException) { count++; }
        Console.WriteLine($"PASS translation assertions={count}");
        return count;
    }
}
