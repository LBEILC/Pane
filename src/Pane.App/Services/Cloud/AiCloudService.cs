using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed class AiCloudService : IAiCloud, IDisposable
{
    internal sealed class Session(string bearer, CancellationTokenSource lifetime)
    {
        internal string Bearer { get; } = bearer;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal CancellationToken Token { get; } = lifetime.Token;
        internal long RefreshDue;
        internal bool RefreshScheduled;
    }

    const string DefaultGateway = "https://ai.lubeiluchen.com/v1";
    readonly AccountService account;
    readonly object gate = new();
    volatile Session? session;
    volatile AiWallet? wallet;
    volatile IReadOnlyList<AiCloudModel>? models;
    volatile string gateway = DefaultGateway;
    bool disposed;

    internal AiCloudService(AccountService account)
    {
        this.account = account;
        if (account.SyncToken is {} bearer) session = new Session(bearer, new());
        account.Changed += AccountChanged;
        if (session is {} owner) _ = RefreshWhileSignedIn(owner);
    }

    internal Session? CurrentSession => session;
    public AiWallet? Wallet => wallet;
    public IReadOnlyList<AiCloudModel>? Models => models;
    public string GatewayBaseUrl => gateway;
    public string UsageUrl => new Uri(account.BaseAddress, "/account/#ai").AbsoluteUri;
    public event EventHandler? Changed;

    void AccountChanged(object? sender, EventArgs args)
    {
        if (session?.Bearer != account.SyncToken) Dispose();
    }

    static void Stop(Session? old)
    {
        if (old == null) return;
        old.Lifetime.Cancel();
        old.Lifetime.Dispose();
    }

    internal void RefreshAfterRequest(Session owner)
    {
        lock (owner)
        {
            if (owner.Token.IsCancellationRequested) return;
            owner.RefreshDue = Environment.TickCount64 + 2000;
            if (owner.RefreshScheduled) return;
            owner.RefreshScheduled = true;
        }
        _ = RefreshAfterSettlement(owner);
    }

    async Task RefreshAfterSettlement(Session owner)
    {
        try
        {
            while (true)
            {
                long delay;
                lock (owner)
                {
                    if (owner.RefreshDue == 0) { owner.RefreshScheduled = false; return; }
                    delay = owner.RefreshDue - Environment.TickCount64;
                    if (delay <= 0) owner.RefreshDue = 0;
                }
                if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), owner.Token).ConfigureAwait(false);
                else await Refresh(owner, owner.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (owner.Token.IsCancellationRequested) { }
    }

    async Task RefreshWhileSignedIn(Session owner)
    {
        try { await Refresh(owner, owner.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (owner.Token.IsCancellationRequested) { }
    }

    // 账号锁将一次操作的所有 HTTP 步骤与注销、重新登录串行化；排队期间换号的操作直接结束。
    async Task<CloudResult<T>> Run<T>(Session? owner, CancellationToken caller, Func<CancellationToken, Task<T>> action)
    {
        if (owner == null || owner != session) return new(default, "unauthorized");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, owner.Token);
        try
        {
            return await account.Run<T>(linked.Token, async ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (owner != session || owner.Bearer != account.SyncToken) throw new OperationCanceledException(owner.Token);
                try { return await action(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException or ArgumentOutOfRangeException)
                { throw new JsonException("云服务响应字段无效", ex); }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && (owner.Token.IsCancellationRequested || owner != session))
        { return new(default, "unauthorized"); }
    }

    string Gateway(string? value)
    {
        if (value == null) return DefaultGateway;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath.TrimEnd('/') != "/v1")
            throw new JsonException();
        bool production = uri.Scheme == "https" && uri.IsDefaultPort && uri.IdnHost == "ai.lubeiluchen.com";
        bool development = account.BaseAddress.IsLoopback && uri.IsLoopback &&
            uri.GetLeftPart(UriPartial.Authority) == account.BaseAddress.GetLeftPart(UriPartial.Authority);
        if (!production && !development) throw new JsonException();
        return uri.AbsoluteUri.TrimEnd('/');
    }

    internal async Task<HttpResponseMessage> ChatAsync(Session owner, byte[] body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner != session) throw new AiCloudException(AiCloudProblem.SignInRequired);
        using var request = new HttpRequestMessage(HttpMethod.Post, GatewayBaseUrl + "/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Bearer);
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new("application/json");
        return await account.SendGatewayAsync(request, ct).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> ProbeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var owner = session ?? throw new AiCloudException(AiCloudProblem.SignInRequired);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, owner.Token);
        return await account.SendGatewayAsync(request, linked.Token).ConfigureAwait(false);
    }

    internal Task ExpireAsync(Session owner) => account.ExpireAsync(owner.Bearer, owner.Token);
    public Task<CloudResult> RefreshAsync(CancellationToken ct) => Refresh(session, ct);
    async Task<CloudResult> Refresh(Session? owner, CancellationToken ct)
    {
        return await Run(owner, ct, async t =>
        {
            var data = await account.Send(HttpMethod.Get, "ai/wallet", t).ConfigureAwait(false);
            var updatedWallet = AiCloudJson.Wallet(data);
            var updatedGateway = Gateway((string?)data["gateway_base_url"]);
            var catalog = await account.Send(HttpMethod.Get, "ai/models", t).ConfigureAwait(false);
            var updatedModels = AiCloudJson.Models(catalog);
            lock (gate)
            {
                t.ThrowIfCancellationRequested();
                if (session != owner) throw new OperationCanceledException(t);
                wallet = updatedWallet;
                gateway = updatedGateway;
                models = updatedModels;
            }
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }).ConfigureAwait(false);
    }

    public Task<CloudResult<AiPointsPlans>> GetPlansAsync(CancellationToken ct) =>
        Run(session, ct, async t => AiCloudJson.Plans(await account.Send(HttpMethod.Get, "ai/plans", t)));

    async Task<IReadOnlyList<AiApiKey>> Keys(CancellationToken ct) =>
        AiCloudJson.Keys(await account.Send(HttpMethod.Get, "ai/keys", ct));
    public Task<CloudResult<IReadOnlyList<AiApiKey>>> GetKeysAsync(CancellationToken ct) =>
        Run(session, ct, Keys);

    public Task<CloudResult<AiApiKeyCreated>> CreateKeyAsync(string name, long quotaMicro, CancellationToken ct) =>
        Run(session, ct, async t =>
        {
            var result = await account.Send(HttpMethod.Post, "ai/keys", t, new() { ["name"] = name, ["quota_micro"] = quotaMicro });
            return new AiApiKeyCreated(AiCloudJson.Key(result), AiCloudJson.Required(result, "secret"));
        });

    public Task<CloudResult<string>> GetKeySecretAsync(long id, CancellationToken ct) =>
        Run(session, ct, async t => AiCloudJson.Required(await account.Send(HttpMethod.Get, $"ai/keys/{id}/secret", t), "secret"));

    public Task<CloudResult<AiApiKey>> UpdateKeyAsync(long id, AiApiKeyChange change, CancellationToken ct) =>
        Run(session, ct, async t =>
        {
            JsonObject body = new();
            if (change.Name != null) body["name"] = change.Name;
            if (change.QuotaMicro.HasValue) body["quota_micro"] = change.QuotaMicro.Value;
            if (change.Disabled.HasValue) body["disabled"] = change.Disabled.Value;
            var result = await account.Send(HttpMethod.Patch, $"ai/keys/{id}", t, body);
            if ((long?)result["id"] == id && result["key_mask"] != null && result["name"] != null && result["created_at"] != null &&
                result["quota_micro"] != null && result["used_micro"] != null && result["disabled"] != null)
                return AiCloudJson.Key(result);
            return (await Keys(t)).FirstOrDefault(k => k.Id == id) ?? throw new AccountService.Failure("not_found");
        });

    public async Task<CloudResult> DeleteKeyAsync(long id, CancellationToken ct) =>
        await Run(session, ct, t => account.Send(HttpMethod.Delete, $"ai/keys/{id}", t));

    public void Dispose()
    {
        Session? old;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            old = session;
            session = null;
            wallet = null;
            models = null;
            gateway = DefaultGateway;
        }
        account.Changed -= AccountChanged;
        Stop(old);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
