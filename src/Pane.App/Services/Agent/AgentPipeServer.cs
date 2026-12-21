using System.Diagnostics;
using System.IO.Pipes;
using Pane.Contracts;

namespace Pane.Services.Agent;

/// <summary>一次连接上的一个请求。Caller 只在处理方要求时（能力启用）于开始处理前取得。</summary>
internal sealed class AgentConnection(AgentRequest request, AgentCaller? caller, Func<string, string, Task> waiting, DateTimeOffset? receivedAt = null)
{
    readonly object gate = new();
    readonly List<AgentCallTarget> targets = [];
    string? command;
    int? count;
    string? query;
    string? program;

    public AgentRequest Request { get; } = request;
    public AgentCaller? Caller { get; } = caller;
    /// <summary>收到请求帧的时间；测试直接构造且未传时为 null，由调用记录按当前时钟兜底。</summary>
    public DateTimeOffset? ReceivedAt { get; } = receivedAt;
    /// <summary>发一条等待通知（入口写到标准错误）。只在开始等待时发一条，不必定时发。</summary>
    public Task SendWaitingAsync(string reason, string message) => waiting(reason, message);

    // 以下字段由命令分发与各命令处理填写，供调用记录（PANE-108）在 CallCompleted 时读取；
    // 挂在连接上而不是 Outcome 上，保证命令中途被调用方中止（aborted）时已记下的目标和命令名不丢。
    public string? Command { get { lock (gate) return command; } set { lock (gate) command = value; } }
    public int? Count { get { lock (gate) return count; } set { lock (gate) count = value; } }
    public string? Query { get { lock (gate) return query; } set { lock (gate) query = value; } }
    public string? Program { get { lock (gate) return program; } set { lock (gate) program = value; } }
    public IReadOnlyList<AgentCallTarget> Targets { get { lock (gate) return [.. targets]; } }

    public void AddTarget(AgentCallTarget target) { lock (gate) targets.Add(target); }
    public void SetTargets(IEnumerable<AgentCallTarget> items) { lock (gate) { targets.Clear(); targets.AddRange(items); } }
}

/// <param name="Result">ok，或错误码（调用记录用，PANE-108）。</param>
internal sealed record AgentOutcome(AgentResponse Response, string Result);

internal interface IAgentRequestHandler
{
    /// <summary>此刻要不要识别调用方（能力停用时的请求不记调用记录，不必识别）。</summary>
    bool WantsCaller { get; }
    /// <summary>处理一个请求。token 在入口发来取消帧、断开连接或 Pane 退出时取消。</summary>
    Task<AgentOutcome> HandleAsync(AgentConnection connection, CancellationToken token);
    /// <summary>
    /// 一次请求结束（已写回结果，或被调用方中止：result 为 aborted）。调用记录（PANE-108）从这里接。
    /// 在后台线程调用，不能抛异常。
    /// </summary>
    void Completed(AgentConnection connection, string result, TimeSpan duration) { }
}

// 专用管道服务（任务 200 3.2）：Pane-agent-<实例键>，同时最多 16 个连接，每个连接独立异步处理，一次连接只处理一个请求。
// 不复用 SingleInstance 的管道：一条等确认的请求不能挡住单实例转发和安装器的 --exit。
internal sealed class AgentPipeServer(string pipeName, IAgentRequestHandler handler) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly List<Task> slots = [];
    int listening;
    /// <summary>至少有一个槽在等连接。</summary>
    public bool Listening => Volatile.Read(ref listening) > 0;
    /// <summary>建不了管道时的原因（日志用，不翻译）。</summary>
    public string? Problem { get; private set; }
    public event EventHandler? Changed;
    /// <summary>等请求帧的上限：入口连上后立即发请求。</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>记录请求到达时间的时钟，测试可注入假时钟。</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public void Start()
    {
        for (int i = 0; i < AgentWire.MaxConnections; i++) slots.Add(Task.Run(() => Serve(stop.Token)));
    }

    async Task Serve(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new(pipeName, PipeDirection.InOut, AgentWire.MaxConnections, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 管道名被占用（别的进程先建了同名管道）或资源不足：稍后再试。
                Problem = error.Message; Changed?.Invoke(this, EventArgs.Empty);
                try { await Task.Delay(1000, token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            if (Problem != null) { Problem = null; Changed?.Invoke(this, EventArgs.Empty); }
            Interlocked.Increment(ref listening);
            try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { await pipe.DisposeAsync().ConfigureAwait(false); return; }
            catch (IOException) { await pipe.DisposeAsync().ConfigureAwait(false); continue; }
            finally { Interlocked.Decrement(ref listening); }
            try { await Handle(pipe, token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or InvalidDataException or EndOfStreamException or OperationCanceledException or ObjectDisposedException) { }
            catch (Exception error) { Trace.WriteLine(error); }
            finally { await pipe.DisposeAsync().ConfigureAwait(false); }
        }
    }

    async Task Handle(NamedPipeServerStream pipe, CancellationToken token)
    {
        byte[]? payload;
        using (var first = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            first.CancelAfter(RequestTimeout);
            payload = await AgentWire.ReadFrameAsync(pipe, first.Token).ConfigureAwait(false);
        }
        if (payload == null) return;
        var frame = AgentWire.Decode(payload);
        if (frame.Type != "request" || frame.Request == null) return;
        var request = frame.Request;
        var receivedAt = Clock.GetLocalNow();
        var watch = Stopwatch.StartNew();
        var writing = new SemaphoreSlim(1);
        async Task Send(byte[] bytes)
        {
            await writing.WaitAsync(token).ConfigureAwait(false);
            try { await AgentWire.WriteFrameAsync(pipe, bytes, token).ConfigureAwait(false); }
            finally { writing.Release(); }
        }
        // 请求的协议版本高于本版：按 v=1 的格式回 version_mismatch，旧入口也能读懂。
        if (request.V > AgentWire.Version)
        {
            await Send(AgentWire.Encode(new AgentResponse(request.Id, AgentErrors.ExitCode("version_mismatch"),
                AgentOutput.Error("version_mismatch", false), null))).ConfigureAwait(false);
            return;
        }
        // 识别调用方要在写回结果之前做（入口等结果才退出，这时一定还在）。
        var caller = handler.WantsCaller ? CallerInspector.Inspect(pipe) : null;
        using var call = CancellationTokenSource.CreateLinkedTokenSource(token);
        var watcher = Watch(pipe, request.Id, call);
        var connection = new AgentConnection(request, caller, (reason, message) => Send(AgentWire.EncodeWaiting(request.Id, reason, message)), receivedAt);
        AgentOutcome outcome;
        try { outcome = await handler.HandleAsync(connection, call.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (call.IsCancellationRequested)
        {
            if (!token.IsCancellationRequested) Finish(connection, "aborted", watch.Elapsed);
            return;
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            outcome = new(new(request.Id, AgentErrors.ExitCode("internal_error"),
                AgentOutput.Error("internal_error", AgentOutput.WantsPretty(request.Argv), null, error.GetType().Name), null), "internal_error");
        }
        if (call.IsCancellationRequested) { if (!token.IsCancellationRequested) Finish(connection, "aborted", watch.Elapsed); return; }
        byte[] bytes = AgentWire.Encode(outcome.Response);
        if (bytes.Length > AgentWire.MaxFrame)
        {
            // 结果超过单帧上限：改回 response_too_large。原始输出命令的错误写标准错误。
            string text = AgentOutput.Error("response_too_large", AgentOutput.WantsPretty(request.Argv));
            bool raw = AgentOutput.IsRaw(request.Argv);
            outcome = new(new(request.Id, AgentErrors.ExitCode("response_too_large"), raw ? null : text, raw ? text : null), "response_too_large");
            bytes = AgentWire.Encode(outcome.Response);
        }
        await Send(bytes).ConfigureAwait(false);
        Finish(connection, outcome.Result, watch.Elapsed);
        // 等入口读完关掉连接再释放（最多 2 秒），免得回复还在缓冲区里就被断开。
        await Task.WhenAny(watcher, Task.Delay(2000, token)).ConfigureAwait(false);
    }

    void Finish(AgentConnection connection, string result, TimeSpan duration)
    {
        try { handler.Completed(connection, result, duration); }
        catch (Exception error) { Trace.WriteLine(error); }
    }

    // 读后续帧：取消帧或断开都视同取消。
    static async Task Watch(NamedPipeServerStream pipe, string id, CancellationTokenSource call)
    {
        try
        {
            while (true)
            {
                var payload = await AgentWire.ReadFrameAsync(pipe, call.Token).ConfigureAwait(false);
                if (payload == null) break;
                var frame = AgentWire.Decode(payload);
                if (frame.Type == "cancel" && frame.Id == id) break;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is IOException or InvalidDataException or EndOfStreamException or ObjectDisposedException) { }
        try { call.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await Task.WhenAll(slots).ConfigureAwait(false); } catch { }
        stop.Dispose();
    }
}
