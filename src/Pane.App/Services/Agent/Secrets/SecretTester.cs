using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Clipboard;

namespace Pane.Services.Agent;

/// <summary>一次测试实际要发的请求（不含值的部分用于输出 target）。</summary>
/// <param name="Url">完整地址（Google 的 key 在查询参数里，只在这里出现）。</param>
/// <param name="Target">给人看的「GET 地址」，不含 key、不含查询参数。</param>
/// <param name="OnlyAuth">「其他，且有 endpoint」：只看 401 / 403 和成功两种结果。</param>
internal sealed record SecretTestPlan(Uri Url, string Target, string? Bearer, IReadOnlyList<(string Name, string Value)> Headers, bool OnlyAuth);

/// <summary>测试结果：Status 照契约；Host、Reason 只在 Unreachable 时给（network_error 的 {host}、{reason}）。</summary>
internal sealed record SecretTestOutcome(SecretTestResult Result, string? Host, string? Reason);

/// <summary>
/// secret test（任务 200 5.4，PANE-109）：发一个最小的只读请求验证密钥。复用 AI 设置「测试连接」的网络层：
/// 处理器由 AiService.CreateHandler 按 AI 设置里的代理建（产品里由 App 注入，测试注入不走代理的处理器），不跟随重定向、不带 Cookie。
/// 不发送任何用户内容；只发 GET，正文不读。界面「测试」（ISecretVault.TestAsync）和命令共用。
/// </summary>
internal sealed class SecretTester(Func<HttpMessageHandler> handler)
{
    public const int DefaultTimeout = 15;
    const string OpenAiBase = "https://api.openai.com/v1";
    const string AnthropicBase = "https://api.anthropic.com/v1";
    const string GoogleBase = "https://generativelanguage.googleapis.com/v1beta";
    const string GitHubBase = "https://api.github.com";

    /// <summary>
    /// 按 kind / service / endpoint 选请求（5.4 的表）。kind 由值当场识别（同剪贴板的敏感识别）；没有对应规则、也没有 endpoint 时返回 null（test_unsupported）。
    /// 有 endpoint 时一律发到 endpoint（自建中转、企业版、本机测试用的假服务都走这里），没有时用各家官方地址。
    /// </summary>
    public static SecretTestPlan? Plan(SecretInfo secret, string value)
    {
        string kind = Kind(value);
        string? endpoint = string.IsNullOrWhiteSpace(secret.Endpoint) ? null : secret.Endpoint.Trim().TrimEnd('/');
        string service = (secret.Service ?? "").Trim().ToLowerInvariant();
        string Base(string fallback) => endpoint ?? fallback;
        switch (kind)
        {
            case "openai" or "sk" or "pane":
                return Get(Base(OpenAiBase) + "/models", value, []);
            case "anthropic":
                return Get(Base(AnthropicBase) + "/models", null, [("x-api-key", value), ("anthropic-version", "2023-06-01")]);
            case "google_api":
            {
                string url = Base(GoogleBase) + "/models";
                return Make(url + "?key=" + Uri.EscapeDataString(value), url, null, [], false);
            }
            case "github":
                return Get(Base(GitHubBase) + "/user", value, [("Accept", "application/vnd.github+json")]);
        }
        // 没认出 kind：服务名明确是这几家时照样按它们的规则；endpoint 是 OpenAI 兼容地址（路径以 /v1 结尾）也按 OpenAI。
        if (service is "openai" || endpoint != null && IsOpenAiCompatible(endpoint)) return Get(Base(OpenAiBase) + "/models", value, []);
        if (service is "anthropic" or "claude") return Get(Base(AnthropicBase) + "/models", null, [("x-api-key", value), ("anthropic-version", "2023-06-01")]);
        if (service is "github") return Get(Base(GitHubBase) + "/user", value, [("Accept", "application/vnd.github+json")]);
        if (endpoint != null) return Make(endpoint, endpoint, value, [], true);
        return null;
    }

    static SecretTestPlan? Get(string url, string? bearer, IReadOnlyList<(string, string)> headers) => Make(url, url, bearer, headers, false);

    static SecretTestPlan? Make(string url, string shown, string? bearer, IReadOnlyList<(string, string)> headers, bool onlyAuth)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        // target 不含查询参数（Google 的 key 在里面）和用户信息。
        var shownUri = new UriBuilder(new Uri(shown)) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri;
        return new(uri, "GET " + shownUri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped), bearer, headers, onlyAuth);
    }

    static bool IsOpenAiCompatible(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.OrdinalIgnoreCase);

    /// <summary>值的 kind：整段当作一条文字识别，取第一个片段的 kind；识别不出为空串。</summary>
    internal static string Kind(string value)
    {
        var result = SensitiveDetector.Evaluate(ClipKind.Text, value, ClipSourceMarkers.None, null, false);
        return result.Parts.Count > 0 ? result.Parts[0].Kind : "";
    }

    /// <summary>发请求。cancellationToken 取消时抛 OperationCanceledException；超时、连不上算 Unreachable。</summary>
    public async Task<SecretTestOutcome> RunAsync(SecretInfo secret, string value, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (Plan(secret, value) is not { } plan)
            return new(new(SecretTestStatus.Unsupported, null, null, watch.Elapsed, null), null, null);
        string host = plan.Url.Host;
        using var request = new HttpRequestMessage(HttpMethod.Get, plan.Url);
        if (plan.Bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plan.Bearer);
        foreach (var (name, headerValue) in plan.Headers) request.Headers.TryAddWithoutValidation(name, headerValue);
        // GitHub 等要求带 User-Agent；不带版本号和任何本机信息。
        request.Headers.UserAgent.ParseAdd("Pane");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        using var client = new HttpClient(handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            var elapsed = watch.Elapsed;
            if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                return Unreachable(plan, host, elapsed, Strings.Agent_NetReason_ProxyAuth);
            if (status is >= 200 and < 300) return new(new(SecretTestStatus.Valid, status, plan.Target, elapsed, null), null, null);
            if (status is 401 or 403) return new(new(SecretTestStatus.Rejected, status, plan.Target, elapsed, null), null, null);
            return new(new(SecretTestStatus.Unknown, status, plan.Target, elapsed, string.Format(Strings.Agent_Test_Unknown, status)), null, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unreachable(plan, host, watch.Elapsed, Strings.Agent_NetReason_Timeout);
        }
        catch (HttpRequestException error)
        {
            // 同 AI「测试连接」：代理隧道被拒和连不上目标分开说。
            return error.HttpRequestError switch
            {
                HttpRequestError.ProxyTunnelError => Unreachable(plan, host, watch.Elapsed, Strings.Agent_NetReason_ProxyRejected),
                HttpRequestError.NameResolutionError => Unreachable(plan, host, watch.Elapsed, Strings.Agent_NetReason_Dns),
                _ => Unreachable(plan, host, watch.Elapsed, Strings.Agent_NetReason_Failed),
            };
        }
        catch (IOException)
        {
            return Unreachable(plan, host, watch.Elapsed, Strings.Agent_NetReason_Interrupted);
        }
    }

    // Message 只给短原因：设置里拼成「无法连接：连接超时」，命令行拼成「无法连接 主机：连接超时」
    static SecretTestOutcome Unreachable(SecretTestPlan plan, string host, TimeSpan elapsed, string reason) =>
        new(new(SecretTestStatus.Unreachable, null, plan.Target, elapsed, reason), host, reason);
}
