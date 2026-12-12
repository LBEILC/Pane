using Pane.Localization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Ai;

public sealed partial class AiService : IAiService,IAiSetup,IDisposable
{
    volatile bool moduleEnabled=true;
    CancellationTokenSource moduleLifetime=new();
    CancellationToken ModuleToken(){lock(gate){if(!moduleEnabled)throw new AiCredentialException("AI 未启用");return moduleLifetime.Token;}} // TODO(design): 移入资源。
    internal void SetModuleEnabled(bool enabled)
    {
        lock(gate){if(moduleEnabled==enabled)return;moduleEnabled=enabled;if(enabled){moduleLifetime.Dispose();moduleLifetime=new();}else{moduleLifetime.Cancel();pendingLogin?.Cancel();foreach(var client in clients.Values){client.CancelPendingRequests();client.Dispose();}clients.Clear();}}
        Notify();
    }
    readonly SettingsStore store;
    readonly SecretStore secrets;
    readonly AiEndpoints endpoints;
    readonly object gate=new();
    readonly Dictionary<(AiProxyMode Mode,string Url),HttpClient> clients=[];
    readonly HashSet<(AiProvider Provider,string Endpoint,string Model)> unsupportedReasoning=[];
    readonly CancellationTokenSource lifetime=new();
    CancellationTokenSource session=new();
    HashSet<string> customIds=[];
    LoginRecord login=new();
    IReadOnlyList<AiModel> models=[];
    string? modelsSource;
    internal TimeSpan FirstTimeout {get;set;}=TimeSpan.FromSeconds(30);
    internal TimeSpan TotalTimeout {get;set;}=TimeSpan.FromSeconds(120);
    public AiService(SettingsStore store):this(store,new()){}
    internal AiService(SettingsStore store,AiEndpoints endpoints)
    {
        this.store=store;this.endpoints=endpoints;secrets=new(store.DirectoryPath);
        var legacy=Path.Combine(store.DirectoryPath,"ai-key.bin");
        var destination=Path.Combine(store.DirectoryPath,KeyFile(store.Current.Ai.CurrentEndpoint.Id));
        if(File.Exists(legacy)){
            // 直接移动 DPAPI 密文；崩溃恢复时保留已经保存的新密钥。
            if(!File.Exists(destination))File.Move(legacy,destination);else File.Delete(legacy);
        }
        customIds=CustomIds(store.Current.Ai);
        try{var saved=secrets.Read("ai-account.bin");if(saved!=null)login=JsonSerializer.Deserialize(saved,AiJson.Default.LoginRecord)??new();}catch(Exception e) when(e is AiException or JsonException){}
        store.Changed+=SettingsChanged;
    }
    public event EventHandler? StatusChanged;
    public event EventHandler? Changed;
    void Notify(){StatusChanged?.Invoke(this,EventArgs.Empty);Changed?.Invoke(this,EventArgs.Empty);}
    internal static string KeyFile(string id)
    {
        if(AiPresets.Find(id)==null&&!AiSettings.CustomId(id))throw new ArgumentException(Strings.Settings_Ai_Invalid);
        return "ai-key-"+id+".bin";
    }
    static HashSet<string> CustomIds(AiSettings settings)=>(settings.Endpoints??[]).Where(e=>AiSettings.CustomId(e.Id)).Select(e=>e.Id).ToHashSet(StringComparer.Ordinal);
    string? Key(AiSettings settings){lock(gate){try{return secrets.Read(KeyFile(settings.CurrentEndpoint.Id));}catch(AiException){return null;}}}
    void SettingsChanged(object? sender,EventArgs e){lock(gate){
        var next=CustomIds(store.Current.Ai);
        foreach(var id in customIds.Except(next))secrets.Write(KeyFile(id),null);
        customIds=next;models=[];modelsSource=null;
    }Notify();}
    public AiStatus Status
    {
        get
        {
            if (!moduleEnabled) return AiStatus.NotConfigured;
            var settings = store.Current.Ai;
            if (settings.UseCloud) return CloudProblem == null ? AiStatus.Ready : AiStatus.CloudUnavailable;
            if (settings.Provider != AiProvider.Api) return Account != null ? AiStatus.Ready : AiStatus.NeedsSignIn;
            var endpoint = settings.CurrentEndpoint;
            return AiSettings.ValidUrl(endpoint.BaseUrl) && !string.IsNullOrWhiteSpace(Key(settings)) &&
                !string.IsNullOrWhiteSpace(endpoint.Model) ? AiStatus.Ready : AiStatus.NotConfigured;
        }
    }
    public string? CurrentModelId {get{var s=store.Current.Ai;return s.UseCloud?CloudModel(cloud?.Models,s,null)?.Id:s.Provider==AiProvider.Api?s.CurrentEndpoint.Model:s.ChatGptModel??models.FirstOrDefault()?.Id;}}
    string? ModelName(string? id){lock(gate)return modelsSource==ModelSource(store.Current.Ai)?models.FirstOrDefault(m=>m.Id==id)?.DisplayName??id:id;}
    public string? CurrentModelName => store.Current.Ai.UseCloud ? CloudModel(cloud?.Models, store.Current.Ai, null)?.DisplayName : ModelName(CurrentModelId);
    static string? TranslationModel(AiSettings s)=>s.UseCloud?s.CloudTranslationModel:s.Provider==AiProvider.ChatGpt?s.TranslationModel:s.CurrentEndpoint.TranslationModel;
    public string? TranslationModelName => store.Current.Ai.UseCloud ? CloudModel(cloud?.Models, store.Current.Ai, store.Current.Ai.CloudTranslationModel)?.DisplayName : ModelName(TranslationModel(store.Current.Ai)??CurrentModelId);
    public IReadOnlyList<AiAction> Actions=>store.Current.Ai.Actions.Select(a=>new AiAction(a.Id,a.Label,a.Glyph,a.PromptTemplate)).ToArray();
    public string? ApiKeyMask {get{var value=Key(store.Current.Ai);return value==null?null:value.Length<=8?"••••":value[..4]+"…"+value[^4..];}}
    internal event Action? ApiKeyChanged;
    public void SaveApiKey(string value){value=value.Trim();if(value.Any(char.IsControl))throw new AiCredentialException(Strings.Ai_InvalidKeyFormat);lock(gate){secrets.Write(KeyFile(store.Current.Ai.CurrentEndpoint.Id),value.Length==0?null:value);}ApiKeyChanged?.Invoke();Notify();}
    internal static SocketsHttpHandler CreateHandler(AiSettings settings)
    {
        var handler=new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,PooledConnectionIdleTimeout=TimeSpan.FromSeconds(30)};
        if(settings.Proxy==AiProxyMode.None)handler.UseProxy=false;
        if(settings.Proxy==AiProxyMode.Custom){
            var uri=new Uri(settings.ProxyUrl!);
            // .NET 的 socks5 已把域名交给代理解析；socks5h 是同一行为的别名。
            var address=new UriBuilder(uri){Scheme=uri.Scheme=="socks5h"?"socks5":uri.Scheme,UserName="",Password=""};
            var proxy=new WebProxy(address.Uri);
            if(uri.UserInfo.Length>0){var parts=uri.UserInfo.Split(':',2);proxy.Credentials=new NetworkCredential(Uri.UnescapeDataString(parts[0]),parts.Length==2?Uri.UnescapeDataString(parts[1]):"");}
            handler.Proxy=proxy;
        }
        return handler;
    }
    internal HttpClient Client(AiSettings settings)
    {
        lock(gate){if(!moduleEnabled)throw new AiCredentialException("AI 未启用"); /* TODO(design): 移入资源。 */ ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested,this);var proxy=(settings.Proxy,settings.Proxy==AiProxyMode.Custom?settings.ProxyUrl??"":"");
            if(!clients.TryGetValue(proxy,out var client)){
                var handler=CreateHandler(settings);
                clients[proxy]=client=new HttpClient(endpoints.WrapHandler?.Invoke(handler)??handler){Timeout=Timeout.InfiniteTimeSpan};
            }return client;
        }
    }
    public async Task TestProxyAsync(CancellationToken cancellationToken)
    {
        var settings=store.Current.Ai;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token,ModuleToken());
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var service = settings.UseCloud ? RequireCloud() : null;
        if(service == null && settings.Provider==AiProvider.Api&&!AiSettings.ValidUrl(settings.CurrentEndpoint.BaseUrl))throw new AiCredentialException(Strings.Ai_NotConfigured);
        // 只探测地址，不发送认证、正文，也不跟随重定向。
        using var request=new HttpRequestMessage(HttpMethod.Head,service?.GatewayBaseUrl ?? (settings.Provider==AiProvider.ChatGpt?endpoints.Probe:settings.CurrentEndpoint.BaseUrl));
        try{
            using var response=service == null ? await Client(settings).SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
                : await service.ProbeAsync(request, timeout.Token);
            if(response.StatusCode==HttpStatusCode.ProxyAuthenticationRequired)throw new AiNetworkException(Strings.Ai_ProxyAuthenticationFailed);
            if((int)response.StatusCode>=500)throw new AiNetworkException(Strings.Ai_EndpointUnreachable);
            // 401、403、404、405 等响应也证明目标 HTTP 服务可达。
        }catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested&&!lifetime.IsCancellationRequested){throw new AiNetworkException(Strings.Ai_ConnectionTimeout);}
        catch(HttpRequestException e){
            throw new AiNetworkException(e.HttpRequestError==HttpRequestError.ProxyTunnelError?Strings.Ai_ProxyRejected:service == null && settings.Proxy==AiProxyMode.Custom&&e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError?Strings.Ai_ProxyUnreachable:Strings.Ai_EndpointNetworkFailed);
        }catch(IOException){throw new AiNetworkException(Strings.Ai_ConnectionInterrupted);}
    }
    internal async Task<HttpResponseMessage> Send(HttpRequestMessage request,AiSettings settings,CancellationToken ct)
    {
        try{return await Client(settings).SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);}
        catch(OperationCanceledException){throw;}
        catch(Exception e) when(e is HttpRequestException or IOException){throw new AiNetworkException(Strings.Ai_NetworkFailed);}
    }
    internal static async Task<JsonElement> Json(HttpResponseMessage response,CancellationToken ct)
    {
        try{using var stream=await response.Content.ReadAsStreamAsync(ct);using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);return doc.RootElement.Clone();}
        catch(JsonException){return default;}
        catch(IOException){throw new AiNetworkException(Strings.Ai_StreamInterrupted);}
    }
    async Task<HttpResponseMessage> Authorized(AiSettings settings,string path,byte[]? body,CancellationToken ct,Func<JsonElement,byte[]?>? retryBody=null, bool hasImages=false)
    {
        bool chat=settings.Provider==AiProvider.ChatGpt;
        bool anthropic=!chat&&settings.CurrentEndpoint.Format==AiApiFormat.Anthropic;
        if(!chat&&!AiSettings.ValidUrl(settings.CurrentEndpoint.BaseUrl))throw new AiCredentialException(Strings.Ai_NotConfigured);
        var apiKey=chat?null:Key(settings);
        bool refreshed=false;
        for(;;){
            var bearer=chat?(await Access(settings,ct)).AccessToken:apiKey;
            if(string.IsNullOrEmpty(bearer))throw new AiCredentialException(Strings.Ai_NotConfigured);
            using var request=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,(chat?endpoints.Api:settings.CurrentEndpoint.BaseUrl).TrimEnd('/')+path);
            if(anthropic){request.Headers.Add("x-api-key",bearer);request.Headers.Add("anthropic-version","2023-06-01");}
            else request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearer);
            request.Headers.Accept.ParseAdd(body==null?"application/json":"text/event-stream");
            if(body!=null||anthropic){request.Content=new ByteArrayContent(body??[]);request.Content.Headers.ContentType=new("application/json");}
            var response=await Send(request,settings,ct);
            if(response.IsSuccessStatusCode)return response;
            using(response){if(chat&&response.StatusCode==HttpStatusCode.Unauthorized&&!refreshed){refreshed=true;await Access(settings,ct,true);continue;}
                var bodyError=await Json(response,ct);
                if (!chat && (apiKey?.StartsWith("sk-pane-", StringComparison.Ordinal) == true ||
                    request.RequestUri?.IdnHost == "ai.lubeiluchen.com"))
                {
                    var code = GatewayError(bodyError);
                    if ((int)response.StatusCode == 402 && code == "insufficient_points")
                        throw new AiCloudException(AiCloudProblem.InsufficientPoints, false);
                    if (response.StatusCode == HttpStatusCode.Forbidden && code == "key_disabled")
                        throw new AiCredentialException(AiProtocol.String(bodyError.GetProperty("error"), "message") ?? AiProtocol.String(bodyError, "message") ?? code);
                }
                if (hasImages && (int)response.StatusCode is >=400 and <500 && AiProtocol.UnsupportedImages(bodyError))
                    throw new AiUnsupportedInputException("当前模型不支持识别图片，换一个支持识图的模型再试");
                if((response.StatusCode==HttpStatusCode.BadRequest||!anthropic&&(int)response.StatusCode==422)&&retryBody!=null){var replacement=retryBody(bodyError);retryBody=null;if(replacement!=null){body=replacement;continue;}}
                if(chat&&bodyError.ValueKind==JsonValueKind.Object&&bodyError.TryGetProperty("error",out var detail)&&AiProtocol.String(detail,"code")=="subscription_sharing_user_not_eligible"){
                    lock(gate)SaveLogin(login with{PlanDenied=true});Notify();
                }
                var error=anthropic?AnthropicProtocol.Error((int)response.StatusCode,bodyError):AiProtocol.Error((int)response.StatusCode,bodyError,chat);
                if(error is AiSignInRequiredException)ClearSession();
                throw error;
            }
        }
    }
    public IAsyncEnumerable<string> RunAsync(AiRequest request,CancellationToken cancellationToken)
    {
        var settings=store.Current.Ai;
        return Stream(settings,[new(AiChatRole.User,AiProtocol.Prompt(settings,request))],request.ActionId=="translate"?TranslationModel(settings):null,cancellationToken);
    }
    public IAsyncEnumerable<string> ChatAsync(IReadOnlyList<AiChatMessage> messages,string? modelId,CancellationToken cancellationToken)
        // TODO(design): Kimi K3 系列要求回传完整 assistant（含 reasoning_content）；当前契约只有 Text，需设计扩展消息与流式结果，不能声称多轮完全兼容。
        =>Stream(store.Current.Ai,messages.ToArray(),modelId,cancellationToken);
    async IAsyncEnumerable<string> Stream(AiSettings settings,IReadOnlyList<AiChatMessage> messages,string? modelId,[EnumeratorCancellation] CancellationToken cancellationToken,bool test=false)
    {
        var moduleToken = ModuleToken();
        var service = settings.UseCloud ? RequireCloud() : null;
        var owner = service?.CurrentSession;
        if (service != null && owner == null) throw new AiCloudException(AiCloudProblem.SignInRequired);
        CancellationToken sessionToken;lock(gate)sessionToken=owner?.Token ?? (settings.Provider==AiProvider.ChatGpt?session.Token:default);
        using var total=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token,sessionToken,moduleToken);total.CancelAfter(TotalTimeout);
        using var first=CancellationTokenSource.CreateLinkedTokenSource(total.Token);first.CancelAfter(FirstTimeout);
        var stream = service == null ? RunCore(settings,messages,modelId,first,first.Token,test)
            : CloudStream(service,owner!,settings,messages,modelId,first,first.Token);
        await using var iterator=stream.GetAsyncEnumerator(first.Token);
        while(true){
            bool next;
            try{next=await iterator.MoveNextAsync();}
            catch(OperationCanceledException) when(owner?.Token.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
            { throw new AiCloudException(cloud == null ? AiCloudProblem.CloudOff : AiCloudProblem.SignInRequired); }
            catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested&&!lifetime.IsCancellationRequested&&!sessionToken.IsCancellationRequested&&moduleEnabled){throw new AiNetworkException(Strings.Ai_NoResponse);}
            catch(IOException){throw new AiNetworkException(Strings.Ai_StreamInterrupted);}
            catch(HttpRequestException){throw new AiNetworkException(Strings.Ai_StreamInterrupted);}
            if(!next)yield break;yield return iterator.Current;
        }
    }
    async IAsyncEnumerable<string> RunCore(AiSettings settings,IReadOnlyList<AiChatMessage> messages,string? modelId,CancellationTokenSource first,[EnumeratorCancellation] CancellationToken ct,bool test=false)
    {
        bool chat=settings.Provider==AiProvider.ChatGpt;
        bool anthropic=!chat&&settings.CurrentEndpoint.Format==AiApiFormat.Anthropic;
        if(chat){await Access(settings,ct);if(Account?.CanUsePlan!=true)throw new AiQuotaException(Strings.Ai_SubscriptionUnavailable);}
        string? model=modelId??(chat?settings.ChatGptModel:settings.CurrentEndpoint.Model);
        if(chat&&model==null){lock(gate){if(modelsSource==ModelSource(settings))model=models.FirstOrDefault()?.Id;}model??=(await Models(settings,ct)).FirstOrDefault()?.Id;}
        if(string.IsNullOrWhiteSpace(model))throw new AiCredentialException(Strings.Ai_ModelRequired);
        var capability=(settings.Provider,chat?endpoints.Api:ModelSource(settings),model);
        AiReasoningEffort effort;lock(gate)effort=test||unsupportedReasoning.Contains(capability)?AiReasoningEffort.Default:settings.Reasoning;
        var images = await AiImage.Prepare(messages, ct);
        byte[] Body(AiReasoningEffort value)=>anthropic?AnthropicProtocol.Body(model,messages,value,test,images):AiProtocol.Body(model,messages,chat,value,images);
        using var response=await Authorized(settings,chat?"/responses":anthropic?"/messages":"/chat/completions",Body(effort),ct,error=>{
            if(effort==AiReasoningEffort.Default||!(anthropic?AnthropicProtocol.UnsupportedThinking(error):AiProtocol.UnsupportedReasoning(error)))return null;
            lock(gate)unsupportedReasoning.Add(capability);
            return Body(AiReasoningEffort.Default);
        }, hasImages: images != null);
        await foreach (var part in ReadStream(response,chat,anthropic,first,ct)) yield return part;
    }
    static async IAsyncEnumerable<string> ReadStream(HttpResponseMessage response,bool chat,bool anthropic,CancellationTokenSource first,[EnumeratorCancellation] CancellationToken ct)
    {
        using var stream=await response.Content.ReadAsStreamAsync(ct);using var reader=new StreamReader(stream,Encoding.UTF8);
        var frame=new StringBuilder();bool firstText=true;
        while(true){
            var line=await reader.ReadLineAsync(ct);
            if(line==null)throw new AiNetworkException(Strings.Ai_StreamIncomplete);
            if(line.Length==0){if(frame.Length==0)continue;var result=anthropic?AnthropicProtocol.Frame(frame.ToString().TrimEnd('\n')):AiProtocol.Frame(frame.ToString().TrimEnd('\n'),chat);frame.Clear();
                if(result.Done)yield break;
                // 思考增量也表示已收到首个 token；仍受总超时限制，不把思考内容输出给界面。
                if(firstText&&result.Progress){first.CancelAfter(Timeout.InfiniteTimeSpan);firstText=false;}
                if(!string.IsNullOrEmpty(result.Text))yield return result.Text;
            }else if(line.StartsWith("data:",StringComparison.Ordinal)){frame.Append(line.AsSpan(5).TrimStart());frame.Append('\n');if(frame.Length>4*1024*1024)throw new AiNetworkException(Strings.Ai_ResponseTooLarge);}
        }
    }
    string ModelSource(AiSettings settings)=>settings.Provider+":"+(settings.Provider==AiProvider.Api?settings.CurrentEndpoint.Id+":"+settings.CurrentEndpoint.Format+":"+settings.CurrentEndpoint.BaseUrl:login.ClientId);
    async Task<IReadOnlyList<AiModel>> Models(AiSettings settings,CancellationToken ct)
    {
        string source=ModelSource(settings);
        using var response=await Authorized(settings,"/models",null,ct);var root=await Json(response,ct);var result=new List<AiModel>();
        if(root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("data",out var data)&&data.ValueKind==JsonValueKind.Array)
            foreach(var item in data.EnumerateArray()){var id=AiProtocol.String(item,"id");if(!string.IsNullOrEmpty(id))result.Add(new(id,AiProtocol.String(item,"display_name")??id));}
        else if(root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("models",out data)&&data.ValueKind==JsonValueKind.Array)
            foreach(var item in data.EnumerateArray()){var id=AiProtocol.String(item,"slug");if(AiProtocol.String(item,"visibility")=="list"&&!string.IsNullOrEmpty(id))result.Add(new(id,AiProtocol.String(item,"display_name")??id));}
        if(result.Count==0)throw new AiCredentialException(Strings.Ai_NoModels);
        lock(gate){if(source==ModelSource(store.Current.Ai)){models=result;modelsSource=source;}}return result;
    }
    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var settings=store.Current.Ai;
        if (settings.UseCloud)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ModuleToken(), lifetime.Token);
            deadline.CancelAfter(FirstTimeout);
            var catalog = await Catalog(RequireCloud(), deadline.Token);
            return catalog.Select(m => new AiModel(m.Id, m.DisplayName)).ToArray();
        }
        CancellationToken sessionToken;lock(gate)sessionToken=settings.Provider==AiProvider.ChatGpt?session.Token:default;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,lifetime.Token,sessionToken,ModuleToken());timeout.CancelAfter(FirstTimeout);
        try{return await Models(settings,timeout.Token);}catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested&&!lifetime.IsCancellationRequested&&!sessionToken.IsCancellationRequested&&moduleEnabled){throw new AiNetworkException(Strings.Ai_NoResponse);}
    }
    public async Task TestAsync(CancellationToken cancellationToken)
    {
        var settings = store.Current.Ai;
        bool anthropic = !settings.UseCloud && settings.Provider == AiProvider.Api && settings.CurrentEndpoint.Format == AiApiFormat.Anthropic;
        await foreach (var _ in Stream(settings, [new(AiChatRole.User,"只回答一个字：好")], null, cancellationToken, anthropic)) { } // 不翻译：协议提示词
    }
    public void Dispose(){if(cloud!=null)cloud.Changed-=CloudChanged;store.Changed-=SettingsChanged;lifetime.Cancel();moduleLifetime.Cancel();lock(gate){pendingLogin?.Cancel();foreach(var client in clients.Values)client.Dispose();clients.Clear();}}
}

internal sealed record AiEndpoints
{
    internal Func<SocketsHttpHandler,HttpMessageHandler>? WrapHandler {get;init;}
    internal string Probe {get;init;}="https://chatgpt.com";
    internal string Issuer {get;init;}="https://auth.openai.com";
    internal string Api {get;init;}="https://api.openai.com/v1";
    internal Action<string> OpenBrowser {get;init;}=url=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url){UseShellExecute=true});
}
