using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Cloud;
using Pane.Settings;

internal static class AiCloudTests
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    static async Task ExpectProblem(Func<Task> request, AiCloudProblem problem, bool cloud = true)
    {
        try { await request(); }
        catch (AiCloudException e) when (e.Problem == problem && e.Cloud == cloud) { return; }
        throw new InvalidOperationException("云错误映射 " + problem);
    }

    sealed class Handler : HttpMessageHandler
    {
        internal int Calls, WalletCalls, SecretCalls;
        internal bool ImageSent;
        internal string Secret { get; } = "sk-pane-" + Guid.NewGuid().ToString("N");
        internal int Status = 200;
        internal string Error = "", Gateway = "https://ai.lubeiluchen.com/v1";
        internal string? Model, Effort, Patch;
        internal readonly TaskCompletionSource Refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        const string Row = """{"id":37,"name":"example","key_mask":"••••1234","used_micro":5000000001,"created_at":1700000000,"disabled":false}""";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (req.Method == HttpMethod.Head)
            {
                Check(req.RequestUri?.AbsoluteUri == "https://ai.lubeiluchen.com/v1" && req.Headers.Authorization == null, "云模式探测目标与凭证");
                return new(HttpStatusCode.MethodNotAllowed);
            }
            bool custom = req.RequestUri!.IdnHost == "example.test";
            Check(req.Headers.Authorization?.Parameter == (custom ? Secret : "test-session"), "路由凭证");
            Check(custom ? !req.Headers.Contains("X-Pane-Client") : req.Headers.GetValues("X-Pane-Client").Single() == "pane/1.0", "客户端头");
            var path = req.RequestUri.AbsolutePath;
            string json;
            if (path.EndsWith("/chat/completions"))
            {
                Check(custom || req.RequestUri.GetLeftPart(UriPartial.Path) == "https://ai.lubeiluchen.com/v1/chat/completions", "网关目标");
                var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
                Model = (string?)body["model"];
                Effort = (string?)body["reasoning_effort"];
                ImageSent = body["messages"]!.AsArray().Last()!["content"] is JsonArray blocks &&
                    blocks.Any(b => (string?)b?["type"] == "image_url" && ((string?)b?["image_url"]?["url"])?.StartsWith("data:image/") == true);
                if (Status != 200) return new((HttpStatusCode)Status) { Content = new StringContent(new JsonObject { ["error"] = Error }.ToJsonString()) };
                return new(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n") };
            }
            switch (path)
            {
                case "/api/v1/ai/wallet":
                    if (Interlocked.Increment(ref WalletCalls) >= 2) Refreshed.TrySetResult();
                    json = $$"""{"total_available_micro":9007199254740993,"grants":[{"id":1,"source":"year_sub","expires_at":1700000000}],"lifetime_discount_rate":1,"gateway_base_url":"{{Gateway}}"}""";
                    break;
                case "/api/v1/ai/models":
                    json = """{"models":[{"id":"main","display_name":"Main","modalities":["text","image","file"],"supports_tools":true,"speed_tier":"new"},{"id":"fast","display_name":"Fast","supports_thinking":true}]}""";
                    break;
                case "/api/v1/ai/plans":
                    json = """{"discount_rate":0.9,"plans":[{"id":"ai_pack_30","base_price":"30.00","actual_price":"27.00","points":3000,"bonus_points":150,"total_micro":31500000}]}""";
                    break;
                case "/api/v1/ai/keys":
                    if (req.Method == HttpMethod.Get) json = "{\"keys\":[" + Row + "]}";
                    else
                    {
                        var row = JsonNode.Parse(Row)!;
                        row["secret"] = Secret;
                        json = row.ToJsonString();
                    }
                    break;
                case "/api/v1/ai/keys/37/secret":
                    SecretCalls++;
                    json = new JsonObject { ["secret"] = Secret }.ToJsonString();
                    break;
                case "/api/v1/ai/keys/37":
                    if (req.Method == HttpMethod.Patch) Patch = await req.Content!.ReadAsStringAsync(ct);
                    json = "";
                    break;
                case "/api/v1/auth/logout": json = ""; break;
                default: throw new InvalidOperationException(path);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    public static async Task Run(PaneSettings defaults)
    {
        var directory = TestResults.NewDirectory();
        var options = new AiSettings { UseCloud = true, Provider = AiProvider.ChatGpt, CloudModel = "retired",
            CloudTranslationModel = "fast", Reasoning = AiReasoningEffort.High };
        var store = new SettingsStore(directory, defaults with { Ai = options });
        var fake = new Handler();
        using var ai = new AiService(store, new() { WrapHandler = _ => fake });
        ai.SetModuleEnabled(false);
        Check(ai.Status == AiStatus.NotConfigured && ai.CloudProblem == null, "AI 停用");
        ai.SetModuleEnabled(true);
        Check(ai.Status == AiStatus.CloudUnavailable && ai.CloudProblem == AiCloudProblem.CloudOff, "云停用");
        await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.CloudOff);
        await ExpectProblem(() => ai.TestProxyAsync(default), AiCloudProblem.CloudOff);
        Check(fake.Calls == 0, "云停用时零请求");
        await using (var anonymous = new AccountService(directory, "1.0", new Handler()))
        using (var empty = new AiCloudService(anonymous))
        {
            ai.SetCloud(empty);
            Check(ai.Status == AiStatus.CloudUnavailable && ai.CloudProblem == AiCloudProblem.SignInRequired, "未登录");
            await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.SignInRequired);
            Check((await empty.GetKeysAsync(default)).Error == "unauthorized", "未登录取 Key");
            ai.SetCloud(null);
        }

        var secretStore = new SecretStore(Path.Combine(directory, "cloud"));
        secretStore.Write("session.dpapi", """{"token":"test-session"}""");
        await using var account = new AccountService(directory, "1.0", fake);
        using var service = new AiCloudService(account);
        ai.SetCloud(service);
        // 账号请求串行，排在启动刷新的后面。
        var plans = (await service.GetPlansAsync(default)).Value!;
        Check(ai.Status == AiStatus.Ready && ai.CloudProblem == null && fake.WalletCalls == 1, "启动刷新一次");
        Check(service.Wallet is { TotalAvailableMicro: 9007199254740993, LifetimeDiscountRate: null } &&
            service.Wallet.Grants.Single() is { Source: AiGrantSource.YearSub } grant && grant.ExpiresAt.ToUnixTimeSeconds() == 1700000000, "钱包与赠额");
        Check(plans is { DiscountRate: 0.9 } && plans.Plans.Single() is { ActualPrice: "27.00", BasePrice: "30.00", Points: 3150, BonusPoints: 150 }, "含赠点与金额格式");
        Check(service.Models![0] is { Speed: AiSpeedTier.Balanced, Capabilities: AiCapability.Text | AiCapability.Image | AiCapability.File | AiCapability.Tools }, "模型能力与速度");
        Check((await ai.ListModelsAsync(default)).Select(m => m.DisplayName).SequenceEqual(["Main","Fast"]), "目录显示名");
        var before = Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        var created = (await service.CreateKeyAsync("example", 0, default)).Value!;
        Check(created.Secret == fake.Secret && created.Key is { QuotaMicro: 0, UsedMicro: 5000000001, LastUsedAt: null }, "创建与不限额");
        for (int i=0; i<2; i++) Check((await service.GetKeySecretAsync(37, default)).Value == fake.Secret, "获取密钥");
        Check(fake.SecretCalls == 2, "完整密钥每次向服务端取");
        Check((await service.UpdateKeyAsync(37, new(Disabled:false), default)).Value?.Id == 37 && fake.Patch == """{"disabled":false}""", "空体 PATCH 与字段省略");
        Check((await service.DeleteKeyAsync(37, default)).Ok, "空体 DELETE");
        Check(Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToHashSet().SetEquals(before.Keys)
            && before.All(f => File.ReadAllBytes(f.Key).SequenceEqual(f.Value)), "取完整密钥不写设置、日志或缓存");

        await ai.TestProxyAsync(default);
        await ai.TestAsync(default);
        Check(fake.Model == "main" && fake.Effort == null, "失效主模型按目录首项且省略思考");
        var output = new StringBuilder();
        await foreach (var part in ai.RunAsync(new("translate","sample","zh",null), default)) output.Append(part);
        Check(fake.Model == "fast" && fake.Effort == "high" && output.ToString() == "OK", "翻译与流式输出");
        var image = Path.Combine(directory, "fixture.png");
        File.WriteAllBytes(image, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jY9sAAAAASUVORK5CYII="));
        await foreach (var _ in ai.ChatAsync([new(AiChatRole.User,"sample",[image])], "fast", default)) { }
        Check(fake.Model == "fast" && fake.Effort == "high" && fake.ImageSent, "显式对话模型与识图消息");
        fake.Status = 402; fake.Error = "insufficient_points";
        await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.InsufficientPoints);
        await fake.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(6));
        Check(fake.WalletCalls == 2, "连续请求结算刷新合并");
        fake.Status = 403; fake.Error = "model_not_allowed";
        await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.ModelNotAllowed);
        fake.Gateway = "https://example.test/v1";
        Check((await service.RefreshAsync(default)).Error == "network" && service.GatewayBaseUrl != fake.Gateway, "拒绝跨域会话转发");
        fake.Status = 401; fake.Error = "unauthorized";
        await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.SignInRequired);
        Check(ai.CloudProblem == AiCloudProblem.SignInRequired && service.Wallet == null, "会话失效清空余额");
        ai.SetCloud(null);
        service.Dispose();
        int idle = fake.Calls;
        Check((await service.GetPlansAsync(default)).Error == "unauthorized" && fake.Calls == idle, "停用后旧引用零请求");
        var custom = new AiEndpoint("custom-12345678", "Example", "https://example.test/v1", AiApiFormat.OpenAi, "main", null);
        store.Save(store.Current with { Ai = new() { ApiEndpoint = custom.Id, Endpoints = [custom] } });
        ai.SaveApiKey(fake.Secret);
        Check(ai.Status == AiStatus.Ready && ai.CloudProblem == null, "自定义路径独立");
        fake.Status = 402; fake.Error = "insufficient_points";
        await ExpectProblem(() => ai.TestAsync(default), AiCloudProblem.InsufficientPoints, false);
        foreach (var (status, code) in new[] { (403, "key_disabled"), (401, "unauthorized") })
        {
            fake.Status = status; fake.Error = code;
            try { await ai.TestAsync(default); throw new InvalidOperationException("自定义接口错误映射"); }
            catch (AiCredentialException ex) { Check(status != 403 || ex.Message == code, "Key 停用保留服务端消息"); }
        }
        fake.Status = 200;
        await ai.TestAsync(default);
        Console.WriteLine("PASS 云 AI 账号接口、网关路由、结算刷新与凭证隔离");
    }
}
