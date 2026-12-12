// 同步的演示服务（设计负责人，2026-12-07，186 阶段 A）：Pane 云、网盘文件夹、WebDAV 三种后端共用一份演示状态。
// Pane 云能力启用时由 CloudSample 转发到这里（app.Sync）；停用时设置页直接用 Shared（演示模式才用，真实服务由工程接上）。
// 预览环境变量（只在 PANE_DEMO=1 时有效）：
//   PANE_DESIGN_SYNC_BACKEND = cloud（默认）/ folder / webdav
//   PANE_DESIGN_SYNC = off（默认）/ idle / error / expired / needssignin / merge（Pane 云的几种）；
//     免费后端另有 setup（还没选位置）/ unlock / missing / nolibrary / auth / locked / full / weak / others
//   PANE_DESIGN_SYNC_PROBE = existing（默认，位置里已有一个库）/ empty / many / weak（WebDAV 没有可靠的条件写入）
//   PANE_DESIGN_SYNC_FORM = create / join / many / weak / forgot / change：设置页直接展开对应表单截图核对（SettingsView.SyncFree.cs）
// 演示规则：主口令 12345678 视为不正确；WebDAV 密码填 wrong 视为被拒。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class SyncSample : ISyncService
{
    static readonly string mode = Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC") ?? "off";
    static readonly string probe = Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC_PROBE") ?? "existing";
    static readonly SyncBackendKind backend = (Environment.GetEnvironmentVariable("PANE_DESIGN_SYNC_BACKEND") ?? "cloud") switch
    {
        "folder" => SyncBackendKind.Folder, "webdav" => SyncBackendKind.WebDav, _ => SyncBackendKind.Cloud,
    };
    const string BadPassphrase = "12345678";
    static readonly SyncBackendKind[] all = [SyncBackendKind.Cloud, SyncBackendKind.Folder, SyncBackendKind.WebDav];
    internal static SyncLibraryInfo Home => home;
    internal static SyncLibraryInfo Twin => twin;
    internal static SyncTarget SampleTarget(SyncBackendKind kind) => kind == SyncBackendKind.Folder
        ? new(SyncBackendKind.Folder, FolderPath: @"C:\Users\你\OneDrive\Pane")
        : new(SyncBackendKind.WebDav, DavUrl: "https://dav.example.com/dav/Pane/", DavUser: "name@example.com");
    static readonly SyncLibraryInfo home = new("7f3c9a2e-5b1d-4c8e-9a61-2d0e4f8b6c13", new DateTimeOffset(2026, 12, 1, 21, 40, 0, TimeSpan.FromHours(8)), 2, "书房台式机");
    static readonly SyncLibraryInfo twin = new("c41e07b8-9d2a-4f63-8e15-6a7b3c9d0f22", new DateTimeOffset(2026, 12, 7, 9, 12, 0, TimeSpan.FromHours(8)), 1, "笔记本");

    // 放在上面这些静态字段之后：静态初始化按声明顺序，先读到环境变量再建实例
    public static SyncSample Shared { get; } = new();

    SyncState state;
    SyncPauseReason? pause;
    string? error;
    SyncLibrary? library;

    /// <summary>CloudSample 设：Pane 云登录状态和设备（剪贴板设备筛选、Pane 云的暂停原因用）。</summary>
    internal Func<bool> SignedIn { get; set; } = () => false;
    internal Func<IReadOnlyList<CloudDevice>> CloudDevices { get; set; } = () => [];

    SyncSample()
    {
        if (backend == SyncBackendKind.Cloud)
        {
            Options = mode == "off" ? new() : new(Enabled: true, Clipboard: true, ExcludedApps: ["KeePassXC.exe"]);
            (state, pause, error) = mode switch
            {
                "error" => (SyncState.Error, null, "network"),
                "expired" => (SyncState.Paused, SyncPauseReason.NoSubscription, (string?)null),
                "needssignin" => (SyncState.Paused, SyncPauseReason.NeedsSignIn, null),
                "merge" => (SyncState.Paused, SyncPauseReason.NeedsMergeChoice, null),
                _ => (SyncState.Idle, (SyncPauseReason?)null, (string?)null),
            };
            return;
        }
        var target = SampleTarget(backend) with { AllowWeakEtag = backend == SyncBackendKind.WebDav && mode == "weak" };
        if (mode == "setup")
        {
            Options = new(Backend: backend, FolderPath: target.FolderPath, DavUrl: target.DavUrl, DavUser: target.DavUser);
            return;
        }
        Options = new(Enabled: mode != "off", Backend: backend, FolderPath: target.FolderPath, DavUrl: target.DavUrl, DavUser: target.DavUser,
            LibraryId: home.Id, DavAllowWeakEtag: target.AllowWeakEtag, RememberKey: mode != "unlock");
        library = new(home, target, Location(target), mode != "unlock", target.AllowWeakEtag);
        if (mode == "others") OtherLibraries = [twin];
        (state, pause, error) = mode switch
        {
            "unlock" => (SyncState.Paused, SyncPauseReason.NeedsUnlock, (string?)null),
            "missing" => (SyncState.Paused, SyncPauseReason.LocationUnavailable, null),
            "nolibrary" => (SyncState.Paused, SyncPauseReason.LibraryMissing, null),
            "auth" => (SyncState.Paused, SyncPauseReason.CredentialsRejected, null),
            "locked" => (SyncState.Error, null, "dav_locked"),
            "full" => (SyncState.Error, null, "storage_full"),
            "error" => (SyncState.Error, null, "network"),
            _ => (SyncState.Idle, (SyncPauseReason?)null, (string?)null),
        };
    }

    // 文件夹原样；WebDAV 写「地址 · 用户名」
    static string Location(SyncTarget t) => t.Kind == SyncBackendKind.Folder ? t.FolderPath ?? "" : $"{t.DavUrl} · {t.DavUser}";

    public SyncState State => Options.Enabled ? state == SyncState.Off ? SyncState.Idle : state : SyncState.Off;
    public SyncPauseReason? PauseReason => Options.Enabled && state == SyncState.Paused ? pause : null;
    public string? ErrorCode => Options.Enabled && state == SyncState.Error ? error : null;
    public DateTimeOffset? LastSuccessAt { get; private set; } = DateTimeOffset.Now.AddMinutes(-2);
    public SyncOptions Options { get; private set; } = new();
    public IReadOnlyList<CloudDevice> OtherDevices => Options.Backend == SyncBackendKind.Cloud
        ? SignedIn() ? CloudDevices().Where(d => !d.Current).ToArray() : []
        : library != null ? [new("laptop", "笔记本", false, home.CreatedAt, DateTimeOffset.Now.AddHours(-3))] : [];
    public event EventHandler? Changed;

    public IReadOnlyList<SyncBackendKind> Backends => all;
    public SyncLibrary? Library => Options.Backend != SyncBackendKind.Cloud && library?.Target.Kind == Options.Backend ? library : null;
    public IReadOnlyList<SyncLibraryInfo> OtherLibraries { get; private set; } = [];

    async Task<CloudResult> Update(CancellationToken ct, Action action, int ms = 160)
    {
        await Task.Delay(ms, ct);
        action();
        Changed?.Invoke(this, EventArgs.Empty);
        return CloudResult.Success;
    }

    void Ok() { state = SyncState.Idle; pause = null; error = null; LastSuccessAt = DateTimeOffset.Now; }

    public Task ApplyAsync(SyncOptions options, CancellationToken ct) => Update(ct, () =>
    {
        bool switched = options.Backend != Options.Backend;
        Options = options;
        if (switched || state == SyncState.Off) Ok();
        if (!options.RememberKey && library != null) library = library with { KeyRemembered = false };
        if (options.RememberKey && library != null && pause != SyncPauseReason.NeedsUnlock) library = library with { KeyRemembered = true };
    });

    public Task SyncNowAsync(CancellationToken ct) => Update(ct, () =>
    {
        if (pause is SyncPauseReason.NeedsUnlock or SyncPauseReason.CredentialsRejected or SyncPauseReason.NeedsMergeChoice) return;
        Ok();
    }, 900);

    public Task ResolveMergeAsync(SyncMergeChoice choice, CancellationToken ct) => Update(ct, Ok);

    public async Task<CloudResult<SyncProbe>> ProbeAsync(SyncTarget target, string? davPassword, CancellationToken ct)
    {
        await Task.Delay(700, ct);
        if (target.Kind == SyncBackendKind.Folder && string.IsNullOrWhiteSpace(target.FolderPath)) return new(null, "folder_missing");
        if (target.Kind == SyncBackendKind.WebDav)
        {
            if (target.DavUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) != true) return new(null, "dav_https");
            if (davPassword == "wrong") return new(null, "dav_auth");
        }
        IReadOnlyList<SyncLibraryInfo> libraries = probe switch { "empty" => [], "many" => [home, twin], _ => [home] };
        return new(new(libraries, target.Kind == SyncBackendKind.Folder || probe != "weak"));
    }

    CloudResult? Refuse(SyncTarget target) =>
        target.Kind == SyncBackendKind.WebDav && probe == "weak" && !target.AllowWeakEtag ? new("weak_etag") : null;

    void Use(SyncTarget target, SyncLibraryInfo info, bool remember)
    {
        Options = Options with
        {
            Enabled = true, Backend = target.Kind, LibraryId = info.Id, RememberKey = remember, DavAllowWeakEtag = target.AllowWeakEtag,
            FolderPath = target.Kind == SyncBackendKind.Folder ? target.FolderPath : Options.FolderPath,
            DavUrl = target.Kind == SyncBackendKind.WebDav ? target.DavUrl : Options.DavUrl,
            DavUser = target.Kind == SyncBackendKind.WebDav ? target.DavUser : Options.DavUser,
        };
        library = new(info, target, Location(target), remember, target.AllowWeakEtag);
        OtherLibraries = [];
        Ok();
    }

    public async Task<CloudResult> CreateLibraryAsync(SyncTarget target, string? davPassword, string passphrase, bool rememberKey, CancellationToken ct)
    {
        if (Refuse(target) is { } refused) return refused;
        if (probe != "empty") { await Task.Delay(400, ct); return new("library_exists"); }
        return await Update(ct, () => Use(target, new(Guid.NewGuid().ToString(), DateTimeOffset.Now, 1, Environment.MachineName), rememberKey), 900);
    }

    public async Task<CloudResult> JoinLibraryAsync(SyncTarget target, string? davPassword, string libraryId, SyncJoinChoice choice, string passphrase, bool rememberKey, CancellationToken ct)
    {
        if (Refuse(target) is { } refused) return refused;
        if (passphrase == BadPassphrase) { await Task.Delay(600, ct); return new("bad_passphrase"); }
        var info = libraryId == twin.Id ? twin : home;
        return await Update(ct, () => Use(target, info with { Devices = info.Devices + 1 }, rememberKey), 1200);
    }

    public async Task<CloudResult> UnlockAsync(string passphrase, bool rememberKey, CancellationToken ct)
    {
        if (passphrase == BadPassphrase) { await Task.Delay(600, ct); return new("bad_passphrase"); }
        return await Update(ct, () =>
        {
            Options = Options with { RememberKey = rememberKey };
            if (library != null) library = library with { KeyRemembered = rememberKey };
            Ok();
        }, 600);
    }

    public async Task<CloudResult> ChangePassphraseAsync(string currentPassphrase, string newPassphrase, CancellationToken ct)
    {
        if (currentPassphrase == BadPassphrase) { await Task.Delay(600, ct); return new("bad_passphrase"); }
        return await Update(ct, () => { }, 900);
    }

    public Task<CloudResult> UpdateLocationAsync(SyncTarget target, string? davPassword, CancellationToken ct) => Update(ct, () =>
    {
        if (library != null) Use(target, library.Info, library.KeyRemembered);
    }, 700);

    public Task<CloudResult> ForgetLibraryAsync(CancellationToken ct) => Update(ct, () =>
    {
        library = null;
        OtherLibraries = [];
        Options = Options with { Enabled = false, LibraryId = null, DavAllowWeakEtag = false };
        state = SyncState.Off; pause = null; error = null;
    });
}
