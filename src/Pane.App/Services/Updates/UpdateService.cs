using Pane.Localization;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Services.Setup;

namespace Pane.Services.Updates;

internal sealed partial class UpdateService : IUpdateService, IDisposable
{
    internal static readonly Uri ProductionSource = new("https://api.github.com/repos/LBEILC/Pane/releases/latest");
    readonly HttpClient http;
    readonly Uri source;
    readonly string directory;
    readonly bool portable;
    readonly Func<bool> automatic;
    readonly Action<string> install;
    readonly SemaphoreSlim gate = new(1);
    readonly CancellationTokenSource lifetime = new();
    readonly Timer timer;
    DateTimeOffset retryAfter;
    Uri? asset, sums;
    string? readyPath;
    bool disposed;
    public string CurrentVersion { get; }
    public UpdateState State { get; private set; }
    public UpdateStep? FailedStep { get; private set; }
    UpdateStep activeStep;
    public UpdateRelease? Latest { get; private set; }
    public double DownloadProgress { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? LastChecked { get; private set; }
    public event EventHandler? Changed;

    // 测试源只由测试宿主显式注入；产品接线不读取任何更新源环境变量。
    public UpdateService(string version, string data, Func<bool> automatic, Action<string> install, Uri? testSource = null,
        Func<UpdateSource>? selectedSource = null, Uri? testMirrorSource = null, string? testBaseline = null, bool portable = false)
    {
        this.portable = portable;
        CurrentVersion = version; directory = Path.Combine(data, "updates");
        baseline = testBaseline ?? AppContext.BaseDirectory;
        this.automatic = automatic; this.install = install; source = testSource ?? ProductionSource;
        if (testSource != null && (testSource.Scheme != "http" || testSource.Host != "127.0.0.1"))
            throw new ArgumentException("测试源必须是本机 HTTP 服务"); // 不翻译：测试异常
        http = new(new HttpClientHandler { UseCookies = false, UseDefaultCredentials = false, AllowAutoRedirect = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Pane/" + version);
        http.Timeout = TimeSpan.FromMinutes(10);
        InitializeMirror(data, selectedSource, testMirrorSource);
        timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));
        if (!portable) RestoreReady();
    }
    async Task TickAsync() { if (!disposed && automatic()) await CheckOperation(lifetime.Token, true).ConfigureAwait(false); }
    void Set(UpdateState state, string? error = null) { State = state; Error = error; FailedStep = state == UpdateState.Failed ? activeStep : null; Changed?.Invoke(this, EventArgs.Empty); }
    public Task CheckAsync(CancellationToken cancellationToken) => CheckOperation(cancellationToken, false);
    async Task CheckCore(CancellationToken token, bool scheduled)
    {
            var selection = selectedSource();
            if (selection == UpdateSource.GitHub && DateTimeOffset.UtcNow < retryAfter) return;
            activeStep = UpdateStep.Check;
            Set(UpdateState.Checking); LastChecked = DateTimeOffset.UtcNow;
            Latest = null; readyPath = null; asset = sums = null; mirrorTicket = null; DownloadFrom = null;
            incremental = null;
            cloudFiles = null;
            CloudFallbackReason = null;
            CheckedFrom = null;
            bool allowAutomatic = true;
            if (selection == UpdateSource.MirrorChyan && await CheckMirror(token).ConfigureAwait(false))
                allowAutomatic = CdkStatus is not (MirrorCdkStatus.Invalid or MirrorCdkStatus.Mismatched or MirrorCdkStatus.Blocked);
            else if (selection != UpdateSource.PaneCloud || !await CheckCloud(token, !scheduled).ConfigureAwait(false))
                await CheckGitHub(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (Latest == null) { if (State != UpdateState.Failed) Set(UpdateState.UpToDate); return; }
            Set(UpdateState.Available);
            if (portable) return;
            if (TryReuseReady()) return;
            if (!automatic() || !allowAutomatic) return;
            var delay = availableAt - DateTimeOffset.UtcNow;
            if (cloudFiles != null && delay > TimeSpan.Zero)
                timer.Change(delay, TimeSpan.FromHours(24));
            else await DownloadCore(token).ConfigureAwait(false);
    }
    async Task CheckGitHub(CancellationToken token)
    {
            CheckedFrom = UpdateOrigin.GitHub;
            if (DateTimeOffset.UtcNow < retryAfter) { Set(UpdateState.Failed, Strings.Update_RateLimited); return; }
            using var response = await GetAsync(source, token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            var root = json.RootElement;
            string version = root.GetProperty("tag_name").GetString()!.TrimStart('v');
            if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean() ||
                !Regex.IsMatch(version, @"^\d+\.\d+\.\d+(\.\d+)?$") || SetupFiles.CompareVersions(version, CurrentVersion) <= 0)
            { Set(UpdateState.UpToDate); return; }
            string name = $"Pane-Setup-{version}.exe";
            var files = root.GetProperty("assets").EnumerateArray().ToArray();
            var package = files.Single(f => f.GetProperty("name").GetString() == name);
            asset = ValidateUrl(package.GetProperty("browser_download_url").GetString()!);
            sums = ValidateUrl(files.Single(f => f.GetProperty("name").GetString() == "SHA256SUMS.txt").GetProperty("browser_download_url").GetString()!);
            string body = root.GetProperty("body").GetString() ?? "";
            var published = root.GetProperty("published_at").GetDateTimeOffset();
            Latest = new(version, PlainNotes(body), published, package.GetProperty("size").GetInt64(),
                ValidateUrl(root.GetProperty("html_url").GetString()!).AbsoluteUri, ReleaseNotesCatalog.ParseMarkdown(body, version, published));
            DownloadFrom = UpdateOrigin.GitHub;
            if (selectedSource() != UpdateSource.MirrorChyan) SelectIncremental(files, version);
    }
    public async Task DownloadAsync(CancellationToken cancellationToken)
    {
        if (portable) throw new InvalidOperationException();
        if (disposed || !await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            if (Latest != null && CloudFallbackReason == "low_quota" && selectedSource() == UpdateSource.PaneCloud &&
                ActiveCloudAccount?.Profile?.Subscription.Traffic?.RemainingBytes > 0 && await CheckCloud(cancel.Token, true).ConfigureAwait(false))
                CloudFallbackReason = null;
            if (Latest != null) await DownloadCore(cancel.Token, usePack: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { Set(cancel.IsCancellationRequested ? UpdateState.Available : UpdateState.Failed, cancel.IsCancellationRequested ? null : Strings.Update_DownloadTimeout); }
        catch (Exception e) when (Expected(e)) { Set(UpdateState.Failed, Message(e)); }
        finally { gate.Release(); }
    }
    async Task DownloadCore(CancellationToken token, bool usePack = false)
    {
        activeStep = UpdateStep.Download;
        if (TryReuseReady()) return;
        if (cloudFiles != null)
        {
            try { await DownloadCloud(token, usePack).ConfigureAwait(false); return; }
            catch (CloudUnavailable failure)
            {
                CloudFallbackReason = failure.Message;
                cloudFiles = null; incremental = null; Latest = null;
                await CheckGitHub(token).ConfigureAwait(false);
                if (Latest == null) return;
            }
        }
        if (DownloadFrom == UpdateOrigin.MirrorChyan) { await DownloadMirror(token).ConfigureAwait(false); return; }
        if (DateTimeOffset.UtcNow < retryAfter) { Set(UpdateState.Failed, Strings.Update_RateLimited); return; }
        if (asset == null || sums == null) await LoadGitHubAssets(token).ConfigureAwait(false);
        Directory.CreateDirectory(directory);
        string name = $"Pane-Setup-{Latest!.Version}.exe", target = Path.Combine(directory, name), partial = target + ".partial";
        readyPath = null; DownloadProgress = 0; Set(UpdateState.Downloading);
        try
        {
            using var checksum = await GetAsync(sums!, token).ConfigureAwait(false);
            string text = await checksum.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (incremental is {} assets)
            {
                try { await PrepareIncremental(assets, text, token).ConfigureAwait(false); return; }
                catch (Exception e) when (Expected(e) || e is OperationCanceledException && !token.IsCancellationRequested)
                {
                    token.ThrowIfCancellationRequested();
                    LogPatchFailure(e);
                    incremental = null;
                    Latest = Latest with { SizeBytes = assets.InstallerSize, Incremental = false };
                    DownloadProgress = 0;
                    Set(UpdateState.Downloading);
                }
            }
            string hash = Checksum(text, name);
            if (File.Exists(target) && await Valid(target, hash, token).ConfigureAwait(false)) { CacheReady(target, hash); return; }
            File.Delete(target);
            using var response = await GetAsync(asset!, token).ConfigureAwait(false);
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536]; long received = 0; double notified = 0; var watch = Stopwatch.StartNew();
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false); received += read;
                    double progress = Latest.SizeBytes > 0 ? Math.Min(1, (double)received / Latest.SizeBytes) : 0;
                    if (progress - notified >= .01 || watch.ElapsedMilliseconds >= 200)
                    { DownloadProgress = progress; notified = progress; watch.Restart(); Changed?.Invoke(this, EventArgs.Empty); }
                }
            }
            if (!await Valid(partial, hash, token).ConfigureAwait(false)) throw new InvalidDataException();
            File.Move(partial, target, true); CacheReady(target, hash);
        }
        finally { File.Delete(partial); }
    }
    async Task<bool> Valid(string path, string hash, CancellationToken token)
    {
        if (new FileInfo(path).Length != Latest!.SizeBytes) return false;
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }
    void Ready(string path)
    {
        foreach (string old in Directory.EnumerateFiles(directory, "Pane-Setup-*.exe")) if (old != path) File.Delete(old);
        readyPath = path; DownloadProgress = 1; Set(UpdateState.Ready);
    }
    Uri ValidateUrl(string text)
    {
        var url = new Uri(text);
        bool allowed = source != ProductionSource ? url.Scheme == "http" && url.Host == "127.0.0.1" && url.Port == source.Port :
            url.Scheme == "https" && (url.Host == "github.com" || url.Host == "api.github.com" || url.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));
        if (!allowed || url.UserInfo.Length != 0) throw new InvalidDataException();
        return url;
    }
    void CacheReady(string path, string hash, Guid? directoryId = null)
    {
        string record = Path.Combine(directory, "ready.json"), temporary = record + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new CachedUpdate(Latest!, hash, DownloadFrom,
            directoryId, directoryId.HasValue ? CurrentVersion : null), ReleaseNotesJson.Default.CachedUpdate));
        File.Move(temporary, record, true);
        Ready(path);
    }
    void RestoreReady()
    {
        try
        {
            string record = Path.Combine(directory, "ready.json");
            if (!File.Exists(record)) return;
            var cache = JsonSerializer.Deserialize(File.ReadAllText(record), ReleaseNotesJson.Default.CachedUpdate);
            if (cache?.Release is not {} release || !Regex.IsMatch(release.Version, @"^\d+\.\d+\.\d+(\.\d+)?$")) return;
            if (SetupFiles.CompareVersions(release.Version, CurrentVersion) <= 0)
            {
                if (cache.DirectoryId is Guid id)
                    SetupFiles.Delete(Path.Combine(directory, "patch-" + id.ToString("N")));
                return;
            }
            string path;
            if (release.Incremental)
            {
                if (selectedSource() == UpdateSource.MirrorChyan) return;
                path = RestoreIncremental(cache);
            }
            else
            {
                path = Path.Combine(directory, $"Pane-Setup-{release.Version}.exe");
                if (!File.Exists(path) || new FileInfo(path).Length != release.SizeBytes) return;
                using var stream = File.OpenRead(path);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(cache.Hash, StringComparison.OrdinalIgnoreCase)) return;
            }
            Latest = release; readyPath = path; DownloadProgress = 1; State = UpdateState.Ready; DownloadFrom = cache.Origin;
        }
        catch (Exception e) when (Expected(e)) { new SelectionLog(Path.GetDirectoryName(directory)!).Write("update-cache skipped: " + e.GetType().Name); }
    }
    async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
    {
        for (int redirects = 0; redirects < 6; redirects++)
        {
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 403 or 429)
            {
                retryAfter = DateTimeOffset.UtcNow.AddHours(1);
                if (response.Headers.RetryAfter?.Date is {} date && date > retryAfter) retryAfter = date;
                if (response.Headers.RetryAfter?.Delta is {} delay && DateTimeOffset.UtcNow + delay > retryAfter) retryAfter = DateTimeOffset.UtcNow + delay;
                if (response.Headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out long seconds))
                { var reset = DateTimeOffset.FromUnixTimeSeconds(seconds); if (reset > retryAfter) retryAfter = reset; }
                response.Dispose(); throw new HttpRequestException("限流", null, HttpStatusCode.TooManyRequests); // 不翻译：内部异常
            }
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location; response.Dispose();
                url = ValidateUrl(new Uri(url, location ?? throw new InvalidDataException()).AbsoluteUri); continue;
            }
            if (!response.IsSuccessStatusCode) { var status = response.StatusCode; response.Dispose(); throw new HttpRequestException("请求失败", null, status); } // 不翻译：内部异常
            return response;
        }
        throw new HttpRequestException("重定向过多"); // 不翻译：内部异常
    }
    internal static string PlainNotes(string notes)
    {
        notes = Regex.Replace(notes, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        notes = Regex.Replace(notes, @"(?m)^\s{0,3}(#{1,6}\s*|>\s*|[-*+]\s+)", "");
        notes = Regex.Replace(notes, @"<[^>]+>|[`*_~]", "").Trim();
        return notes[..Math.Min(2000, notes.Length)];
    }
    static bool Expected(Exception e) => e is InvalidDataException or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException;
    // TODO(design): 请确认网络、限流、磁盘和启动失败的短句；校验失败沿用任务说明。
    static string Message(Exception e) => e switch
    {
        InvalidDataException => Strings.Update_InvalidDownload,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => Strings.Update_RateLimited,
        HttpRequestException => Strings.Update_NetworkFailed,
        UnauthorizedAccessException or IOException => Strings.Update_StorageFailed,
        _ => Strings.Update_InvalidResponse
    };
    public void InstallAndRestart()
    {
        if (portable) throw new InvalidOperationException();
        if (disposed || State != UpdateState.Ready || readyPath == null) return;
        activeStep = UpdateStep.Install;
        try { install(readyPath); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { Set(UpdateState.Failed, Strings.Update_InstallLaunchFailed); }
    }
    public void Dispose() { if (disposed) return; disposed = true; timer.Dispose(); lifetime.Cancel(); http.Dispose(); }
}
