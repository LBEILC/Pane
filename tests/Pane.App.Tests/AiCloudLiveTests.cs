using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Services.Cloud;
using Pane.Settings;

internal static class AiCloudLiveTests
{
    static T Value<T>(CloudResult<T> result) where T : class =>
        result.Value ?? throw new InvalidOperationException(result.Error ?? "缺少返回值");

    public static async Task Run()
    {
        var api = new Uri(Environment.GetEnvironmentVariable("PANE_CLOUD_BASE") ?? "");
        if (!api.IsLoopback) throw new ArgumentException("联调地址必须是本机回环地址");
        string email = Environment.GetEnvironmentVariable("PANE_AI_TEST_EMAIL") ?? throw new ArgumentException("缺少测试账号");
        string password = Environment.GetEnvironmentVariable("PANE_AI_TEST_PASSWORD") ?? throw new ArgumentException("缺少测试口令");
        string dir = TestResults.NewDirectory();
        PaneSettings settings = new(1, new(false,true,ThemeMode.Dark,"#FF5874C9",20,1,new(.2,.2,1,1,1,0),new(.2,.2,1,1,1,0)),
            new(new(KeyModifiers.Ctrl,32)),new(new(KeyModifiers.Ctrl,86))) { Ai = new() { UseCloud = true } };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var account = new AccountService(dir, "1.0.0");
        var login = await account.SignInAsync(email, password, ct);
        if (!login.Ok) throw new InvalidOperationException(login.Error);
        using var cloud = new AiCloudService(account);
        using var ai = new AiService(new SettingsStore(dir, settings));
        ai.SetCloud(cloud);
        try
        {
            var plans = Value(await cloud.GetPlansAsync(ct));
            if (!((await cloud.RefreshAsync(ct)).Ok && cloud.Wallet is { ExternalKeyUnlocked: true } wallet &&
                cloud.Models is { Count: > 0 } catalog && new Uri(cloud.GatewayBaseUrl).IsLoopback))
                throw new InvalidOperationException("需要已解锁测试额度与回环网关");
            var pack = plans.Plans.First(p => p.Id.StartsWith("ai_pack_", StringComparison.Ordinal));
            var order = Value(await account.CreateOrderAsync(pack.Id, ct));
            var pending = Value(await account.GetOrderAsync(order.OrderNo, ct));
            if (pending.Status != CloudOrderStatus.Pending || pending.Amount != pack.ActualPrice || string.IsNullOrEmpty(order.PayUrl))
                throw new InvalidOperationException("点数包待支付状态或金额错误");
            var key = Value(await cloud.CreateKeyAsync("test", 0, ct));
            try
            {
                if (key.Secret != Value(await cloud.GetKeySecretAsync(key.Key.Id, ct)) ||
                    !Value(await cloud.GetKeysAsync(ct)).Any(k => k.Id == key.Key.Id && k.Mask == key.Key.Mask))
                    throw new InvalidOperationException("密钥读取结果不一致");
                var updated = Value(await cloud.UpdateKeyAsync(key.Key.Id, new(Name:"renamed"), ct));
                var limited = Value(await cloud.UpdateKeyAsync(key.Key.Id, new(QuotaMicro:100000), ct));
                var disabled = Value(await cloud.UpdateKeyAsync(key.Key.Id, new(Disabled:true), ct));
                if (updated.Name != "renamed" || limited.QuotaMicro != 100000 || !disabled.Disabled)
                    throw new InvalidOperationException("密钥更新结果不一致");
            }
            finally { if (!(await cloud.DeleteKeyAsync(key.Key.Id, ct)).Ok) throw new InvalidOperationException("删除密钥失败"); }
            if (Value(await cloud.GetKeysAsync(ct)).Any(k => k.Id == key.Key.Id)) throw new InvalidOperationException("删除后列表仍有密钥");

            int characters = 0;
            await foreach (var part in ai.RunAsync(new("translate", "Hello", "zh", null), ct)) characters += part.Length;
            if (characters == 0) throw new InvalidOperationException("翻译响应为空");
            Console.WriteLine($"PASS 本机联调：目录 {catalog.Count} 个模型，钱包 {wallet.TotalAvailableMicro} 微点，{plans.Plans.Count} 个点数包，订单待付款，Key 增查改删通过，译文 {characters} 字符");
        }
        finally { await account.SignOutAsync(CancellationToken.None); }
        TestResults.Pass();
    }
}
