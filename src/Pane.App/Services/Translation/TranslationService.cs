using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Services.Ai;
using Pane.Settings;

namespace Pane.Services.Translation;

internal sealed partial class TranslationService : ITranslationService, ITranslationSetup, IDisposable
{
    readonly SettingsStore store;
    readonly IAiService ai;
    readonly Func<bool> aiEnabled;
    readonly SecretStore secrets;
    readonly object gate = new();
    readonly Func<AiSettings, HttpMessageHandler> handler;
    CancellationTokenSource? generation = new();
    AiSettings previous;
    readonly SemaphoreSlim youdao = new(1);

    internal TranslationService(SettingsStore store, IAiService ai, Func<bool> aiEnabled,
        Func<AiSettings, HttpMessageHandler>? handler = null)
    {
        this.store = store;
        this.ai = ai;
        this.aiEnabled = aiEnabled;
        this.handler = handler ?? AiService.CreateHandler;
        secrets = new(store.DirectoryPath);
        previous = store.Current.Ai;
        store.Changed += SettingsChanged;
        ai.StatusChanged += AiChanged;
        if (ai is AiService real) real.ApiKeyChanged += AiKeyChanged;
    }

    public event EventHandler? Changed;
    internal void Notify() => Changed?.Invoke(this, EventArgs.Empty);

    void SettingsChanged(object? sender, EventArgs e)
    {
        var next = store.Current.Ai;
        AiSettings old;
        lock (gate) { old = previous; previous = next; }
        bool aiChanged = next.TranslationOptions.Source == TranslationSource.Ai &&
            (old.Enabled != next.Enabled || old.UseCloud != next.UseCloud || old.Provider != next.Provider ||
             old.CurrentEndpoint != next.CurrentEndpoint || old.CloudModel != next.CloudModel || old.CloudTranslationModel != next.CloudTranslationModel ||
             old.ChatGptModel != next.ChatGptModel || old.TranslationModel != next.TranslationModel || old.Reasoning != next.Reasoning ||
             !old.Actions.SequenceEqual(next.Actions));
        if (old.TranslationOptions != next.TranslationOptions || old.TranslateTarget != next.TranslateTarget ||
            old.AutoTranslateSelection != next.AutoTranslateSelection || old.Proxy != next.Proxy || old.ProxyUrl != next.ProxyUrl || aiChanged)
            Invalidate();
    }

    void AiKeyChanged()
    {
        if (store.Current.Ai.TranslationOptions.Source == TranslationSource.Ai) Invalidate();
    }

    void AiChanged(object? sender, EventArgs e)
    {
        // AI 登录续期、模型目录刷新也会在本次翻译过程中通知，不能据此取消请求。
        Notify();
    }

    void Invalidate()
    {
        CancellationTokenSource retired;
        lock (gate)
        {
            if (generation is null) return;
            retired = generation;
            generation = new();
        }
        retired.Cancel();
        retired.Dispose();
        Notify();
    }

    public void Dispose()
    {
        store.Changed -= SettingsChanged;
        ai.StatusChanged -= AiChanged;
        if (ai is AiService real) real.ApiKeyChanged -= AiKeyChanged;
        CancellationTokenSource? retired;
        lock (gate) { retired = generation; generation = null; }
        if (retired is null) return;
        retired.Cancel();
        retired.Dispose();
        Notify();
    }

    internal CancellationTokenSource Begin(CancellationToken ct)
    {
        lock (gate) return CancellationTokenSource.CreateLinkedTokenSource(ct, generation?.Token ?? new CancellationToken(true));
    }

    static string VendorName(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Azure => "Microsoft Translator",
        TranslationVendor.Youdao => "有道智云", // 不翻译：厂商署名
        TranslationVendor.DeepL => "DeepL",
        TranslationVendor.Libre => "LibreTranslate",
        _ => throw new TranslationException(TranslationProblem.Unsupported)
    };

    TranslationProvider Provider(TranslationSettings options) => new(options.Source, options.Vendor,
        options.Source == TranslationSource.Ai ? ai.TranslationModelName ?? "AI" : VendorName(options.Vendor));
    public TranslationProvider Current => Provider(store.Current.Ai.TranslationOptions);
    public TranslationStatus Status
    {
        get
        {
            var options = store.Current.Ai.TranslationOptions;
            if (options.Source == TranslationSource.Ai)
                return !aiEnabled() ? TranslationStatus.AiDisabled : ai.Status == AiStatus.Ready ? TranslationStatus.Ready : TranslationStatus.AiUnavailable;
            try { _ = Credential(options); return TranslationStatus.Ready; }
            catch (TranslationException) { return TranslationStatus.NotConfigured; }
        }
    }

    static string KeyFile(TranslationVendor vendor) => "translation-" + vendor + ".bin";
    static string Origin(TranslationSettings options)
    {
        if (options.Vendor != TranslationVendor.Libre) return options.Vendor.ToString();
        if (!TranslationSettings.ValidLibreUrl(options.LibreUrl)) throw new TranslationException(TranslationProblem.NotConfigured);
        return new Uri(options.LibreUrl!).GetLeftPart(UriPartial.Authority);
    }

    string? ReadSecret(TranslationSettings options)
    {
        var origin = Origin(options);
        string? entry;
        try { lock (gate) entry = secrets.Read(KeyFile(options.Vendor)); }
        catch (AiCredentialException) { throw new TranslationException(TranslationProblem.Credential); }
        if (entry is null) return null;
        int separator = entry.IndexOf('\n');
        if (separator < 0 || entry[..separator] != origin) throw new TranslationException(TranslationProblem.NotConfigured);
        return entry[(separator + 1)..];
    }

    string? Credential(TranslationSettings options)
    {
        var key = ReadSecret(options);
        if (options.Vendor != TranslationVendor.Libre && key is null ||
            options.Vendor == TranslationVendor.Youdao && string.IsNullOrWhiteSpace(options.YoudaoAppId))
            throw new TranslationException(TranslationProblem.NotConfigured);
        return key;
    }

    public string? SecretMask(TranslationVendor vendor)
    {
        try
        {
            var key = ReadSecret(store.Current.Ai.TranslationOptions with { Vendor = vendor });
            return key == null ? null : key.Length <= 8 ? "••••" : key[..4] + "…" + key[^4..];
        }
        catch (TranslationException) { return null; }
    }

    public void SaveSecret(TranslationVendor vendor, string secret)
    {
        if (!Enum.IsDefined(vendor) || secret.Any(char.IsControl)) throw new TranslationException(TranslationProblem.Credential);
        var key = secret.Trim();
        var entry = key.Length == 0 ? null : Origin(store.Current.Ai.TranslationOptions with { Vendor = vendor }) + "\n" + key;
        try { lock (gate) secrets.Write(KeyFile(vendor), entry); }
        catch (AiCredentialException) { throw new TranslationException(TranslationProblem.Credential); }
        Invalidate();
    }

    public async Task<string> TestAsync(TranslationVendor vendor, CancellationToken cancellationToken)
    {
        using var run = Begin(cancellationToken);
        var settings = store.Current.Ai;
        var options = settings.TranslationOptions with { Source = TranslationSource.Online, Vendor = vendor };
        var result = await Online(settings, options, new([new(0, "Hello")], "zh"), run.Token).ConfigureAwait(false);
        run.Token.ThrowIfCancellationRequested();
        return result.Items[0].Text!;
    }

    // 只替换非空行的正文，行首缩进、行尾空白、空行和原换行符直接从输入复制。
    [GeneratedRegex(@"[^\s\r\n](?:[^\r\n]*[^\s\r\n])?")]
    private static partial Regex TextRuns();

    public async IAsyncEnumerable<string> TranslateTextAsync(string text, string target,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var run = Begin(cancellationToken);
        var ct = run.Token;
        ct.ThrowIfCancellationRequested();
        var settings = store.Current.Ai;
        var options = settings.TranslationOptions;
        if (options.Source == TranslationSource.Ai)
        {
            if (!aiEnabled()) throw new TranslationException(TranslationProblem.AiDisabled);
            await foreach (var piece in ai.RunAsync(new("translate", text, target, null), ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                yield return piece;
            }
            yield break;
        }
        var spans = TextRuns().Matches(text);
        var items = spans.Select((m, i) => new TranslationItem(i, m.Value)).ToArray();
        var result = await Online(settings, options, new(items, target, Context: TranslationContext.Text), ct).ConfigureAwait(false);
        var output = new StringBuilder();
        int start = 0;
        foreach (var item in result.Items)
        {
            if (item.Problem is { } problem) throw new TranslationException(problem);
            var match = spans[item.Id];
            output.Append(text, start, match.Index - start).Append(item.Text);
            start = match.Index + match.Length;
        }
        ct.ThrowIfCancellationRequested();
        yield return output.Append(text, start, text.Length - start).ToString();
    }

    public async Task<TranslationBatchResult> TranslateBlocksAsync(TranslationRequest request, CancellationToken cancellationToken)
    {
        using var run = Begin(cancellationToken);
        var ct = run.Token;
        ct.ThrowIfCancellationRequested();
        var settings = store.Current.Ai;
        var options = settings.TranslationOptions;
        if (options.Source == TranslationSource.Ai && !aiEnabled()) throw new TranslationException(TranslationProblem.AiDisabled);
        var ids = request.Items.Select(i => i.Id).ToHashSet();
        if (ids.Count != request.Items.Count) throw new TranslationException(TranslationProblem.Mismatch);
        if (options.Source == TranslationSource.Online)
        {
            var result = await Online(settings, options, request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        var provider = Provider(options);
        if (ids.Count == 0) return new([], provider);
        var prompt = new StringBuilder("逐项翻译，只返回每项一行，保留行首 [编号]，不要增删或重复编号。\n"); // 不翻译：协议提示词
        foreach (var item in request.Items) prompt.Append('[').Append(item.Id.ToString(CultureInfo.InvariantCulture)).Append("] ").AppendLine(item.Text.ReplaceLineEndings(" "));
        var answer = new StringBuilder();
        await foreach (string piece in ai.RunAsync(new("translate", prompt.ToString(), request.Target, null), ct).ConfigureAwait(false)) answer.Append(piece);
        ct.ThrowIfCancellationRequested();
        var translated = new Dictionary<int, string>();
        foreach (var line in answer.ToString().Trim().ReplaceLineEndings("\n").Split('\n'))
        {
            int end = line.IndexOf(']');
            if (!line.StartsWith('[') || end < 2 || !int.TryParse(line.AsSpan(1, end - 1), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var id) || !ids.Contains(id) || line[(end + 1)..].Trim() is not { Length: > 0 } value ||
                !translated.TryAdd(id, value)) throw new TranslationException(TranslationProblem.Mismatch);
        }
        if (translated.Count != ids.Count) throw new TranslationException(TranslationProblem.Mismatch);
        return new(request.Items.Select(i => new TranslatedItem(i.Id, translated[i.Id])).ToArray(), provider);
    }

    async Task<TranslationBatchResult> Online(AiSettings settings, TranslationSettings options, TranslationRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = Credential(options);
        using var client = new HttpClient(handler(settings)) { Timeout = TimeSpan.FromSeconds(40) };
        var adapter = new OnlineTranslation(client, options, key, youdao);
        return await adapter.Translate(request, Provider(options), ct).ConfigureAwait(false);
    }
}
