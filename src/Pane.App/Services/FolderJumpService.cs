using Pane.Localization;
using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services;

// 原生边界只传字符串和 HWND，JIT / NativeAOT 共用，不依赖动态 COM 封送。
internal sealed class FolderJumpService : IFolderJump, IDisposable
{
    readonly object gate = new();
    readonly Trigger trigger;
    readonly ArkeState arke;
    internal DialogCallback? DialogObserver { get; set; }
    bool applied;
    readonly SemaphoreSlim jumping = new(1);
    nint service;
    bool disposed;
    FolderJumpSettings settings = new();
    long generation;
    string? problem;
    internal int DiagnosticBits { get { lock(gate) return disposed?0:PaneFolderJumpDiagnostics(service); } }
    public string? HotkeyProblem => Volatile.Read(ref problem);
    public event EventHandler? ProblemChanged;
    public event EventHandler<FolderJumpRequest>? MenuRequested;

    // 测试构造只枚举候选，不启动原生钩子和全局热键。
    internal FolderJumpService(ArkeState arke)
    {
        this.arke = arke;
        trigger = OnTrigger;
    }

    public FolderJumpService() : this(new ArkeState("ArkeWindow"))
    {
        service = PaneFolderJumpStart(trigger);
        if(service==0)throw new InvalidOperationException(Pane.Localization.Strings.Module_FolderJumpHookFailed);
    }

    public void Apply(FolderJumpSettings value)
    {
        lock (gate)
        {
            if (disposed) return;
            value = SettingsStore.NormalizeFolderJump(value);
            if (applied && settings == value) return;
            applied = true;
            bool keysChanged = settings.Jump != value.Jump || settings.Menu != value.Menu;
            settings = value; generation++;
            if (keysChanged || !value.Enabled) SetHotkeyProblem(0);
            PaneFolderJumpApplySearch(service, value.Enabled ? 1 : 0, Modifiers(value.Jump), value.Jump.VirtualKey,
                Modifiers(value.Menu), value.Menu.VirtualKey, value.AutoJump ? 1 : 0,
                value.Enabled && value.SearchBar ? DialogObserver : null, value.FilterByType ? 1 : 0);
        }
    }
    static uint Modifiers(Hotkey key) =>
        ((key.Modifiers & KeyModifiers.Ctrl) != 0 ? 2u : 0) |
        ((key.Modifiers & KeyModifiers.Alt) != 0 ? 1u : 0) |
        ((key.Modifiers & KeyModifiers.Shift) != 0 ? 4u : 0) |
        ((key.Modifiers & KeyModifiers.Win) != 0 ? 8u : 0);

    internal void SetHotkeyProblem(int x)
    {
        // 原生 Apply 同步等待事件线程，此处不能拿 gate 或同步调用界面。
        var value = settings;
        var next = x == 0 ? null : string.Format(Strings.Settings_Hotkey_Occupied, string.Join("、", new[] {
            (x & 1) != 0 ? HotkeyText(value.Jump) : null,
            (x & 2) != 0 ? HotkeyText(value.Menu) : null }.Where(n => n != null)));
        if (Interlocked.Exchange(ref problem, next) != next)
            _ = Task.Run(() => ProblemChanged?.Invoke(this, EventArgs.Empty));
    }

    void OnTrigger(nint dialog, int command, int x, int y)
    {
        if (command == 10)
        {
            SetHotkeyProblem(x);
            return;
        }
        var version = Interlocked.Read(ref generation);
        // 不阻塞前台事件线程；离开对话框时仍可立即注销热键。
        _ = Task.Run(async () =>
        {
            try
            {
                if (!Active(version) || GetForegroundWindow() != dialog) return;
                if (command is 1 or 3)
                {
                    var open = Entries(false);
                    var first = open.FirstOrDefault();
                    if (GetForegroundWindow() != dialog) return;
                    if (first != null && !ShouldRequestMenu(command, settings.MenuWhenMany, open))
                    { await JumpCore(dialog, first.Path, CancellationToken.None, command == 3, version); return; }
                    if (command == 3) return;
                }
                lock (gate)
                    if (!disposed && settings.Enabled && generation == version && GetForegroundWindow() == dialog) MenuRequested?.Invoke(this, new(dialog, x, y));
            }
            catch { /* 外部窗口已退出或 Shell 暂不可用时静默放弃。 */ }
        });
    }

    internal static bool ShouldRequestMenu(int command, bool menuWhenMany, IReadOnlyList<FolderJumpEntry> entries)
    {
        if (command != 1) return command == 2;
        int open = entries.Count(e => e.Source != FolderJumpSource.Recent);
        return open == 0 || (menuWhenMany && open >= 2);
    }

    public IReadOnlyList<FolderJumpEntry> Entries() => Entries(null);

    IReadOnlyList<FolderJumpEntry> Entries(bool? includeRecent)
    {
        if (Volatile.Read(ref disposed) || !Volatile.Read(ref settings).Enabled) return [];
        using var request = arke.Begin();
        var entries = new List<FolderJumpEntry>();
        nint explorer;
        ulong explorerOrder;
        bool recent;
        lock (gate)
        {
            if (disposed || !settings.Enabled) return entries;
            EntryCallback callback = (path, name, recent) => entries.Add(new(path, name, recent == 0 ? FolderJumpSource.Explorer : FolderJumpSource.Recent));
            recent = includeRecent ?? settings.ShowRecent;
            PaneFolderJumpCandidates(service, callback, recent ? 1 : 0, request == null ? 8 : 16,
                out explorer, out explorerOrder);
            GC.KeepAlive(callback);
        }
        if (request == null) return entries;
        // Shell 枚举与专用线程的查询同时进行，多个调用方在服务锁外等同一份应答。
        var folders = arke.Finish(request);
        lock (gate)
        {
            if (disposed || !settings.Enabled) return [];
            PaneFolderJumpArkeOrder(service, explorer, explorerOrder, folders.Window, out var arkeOrder, out var arkeAbove);
            return FolderJumpOrder.Merge(entries, folders.Entries, explorerOrder, arkeOrder, arkeAbove != 0, recent);
        }
    }

    bool Active(long version) { lock (gate) return !disposed && settings.Enabled && generation == version; }
    public Task JumpAsync(nint dialog, string path, CancellationToken cancellationToken) =>
        JumpCore(dialog, path, cancellationToken, false, Interlocked.Read(ref generation));
    internal Task NavigateAsync(nint dialog, string path, string? name, bool confirm, CancellationToken token) =>
        JumpCore(dialog, path, token, false, Interlocked.Read(ref generation), true, name, confirm);
    async Task JumpCore(nint dialog, string path, CancellationToken cancellationToken, bool automatic, long version,
        bool search = false, string? name = null, bool confirm = false)
    {
        await jumping.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                lock (gate)
                {
                    if (disposed || !settings.Enabled || generation != version || cancellationToken.IsCancellationRequested) return;
                    // 开始改文本以后必须完成恢复，取消不能把目标路径留在文件名框。
                    if (search)
                    {
                        if (settings.SearchBar) PaneDialogNavigate(dialog, path, name, confirm ? 1 : 0, cancellationToken.WaitHandle.SafeWaitHandle);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    else if (automatic) PaneFolderJumpAutoTo(service, dialog, path); else PaneFolderJumpTo(dialog, path);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { jumping.Release(); }
    }

    public void Dispose()
    {
        nint old;
        lock (gate) { if (disposed) return; disposed = true; old = service; service = 0; }
        arke.Dispose();
        if (old != 0) PaneFolderJumpStop(old);
        GC.KeepAlive(trigger);
    }

    // 与设置页 HotkeyBox.Names / KeyName 保持一致，避免后台服务依赖视图。
    static IEnumerable<string> Names(Hotkey h)
    {
        if (h.Modifiers.HasFlag(KeyModifiers.Ctrl)) yield return "Ctrl";
        if (h.Modifiers.HasFlag(KeyModifiers.Alt)) yield return "Alt";
        if (h.Modifiers.HasFlag(KeyModifiers.Shift)) yield return "Shift";
        if (h.Modifiers.HasFlag(KeyModifiers.Win)) yield return "Win";
        yield return KeyName(h.VirtualKey);
    }

    internal static string HotkeyText(Hotkey h) => string.Join("+", Names(h));

    // 不用 Enum.ToString（NativeAOT 下可能拿不到名字），常用键手写
    static string KeyName(ushort vk) => vk switch
    {
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        0x20 => "Space", 0x09 => "Tab", 0x0D => "Enter", 0x08 => "Backspace", 0x2E => "Delete", 0x2D => "Insert",
        0x24 => "Home", 0x23 => "End", 0x21 => "PgUp", 0x22 => "PgDn",
        0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
        0xC0 => "`", 0xBD => "-", 0xBB => "=", 0xDB => "[", 0xDD => "]", 0xDC => "\\", 0xBA => ";", 0xDE => "'", 0xBC => ",", 0xBE => ".", 0xBF => "/",
        _ => string.Format(Strings.FolderJump_KeyCode, (object?)(vk)),
    };
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern int PaneFolderJumpDiagnostics(nint service);
    [StructLayout(LayoutKind.Sequential)] internal struct Bounds { public int Left, Top, Right, Bottom; }
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal delegate void DialogCallback(nint dialog, Bounds bounds, int flags, [MarshalAs(UnmanagedType.LPWStr)] string type, [MarshalAs(UnmanagedType.LPWStr)] string appName);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneFolderJumpApplySearch(nint service, int enabled, uint jumpMods, uint jumpKey, uint menuMods, uint menuKey, int automatic, DialogCallback? callback, int filter);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] static extern int PaneDialogNavigate(nint dialog, string folder, string? name, int confirm, Microsoft.Win32.SafeHandles.SafeWaitHandle cancel);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneFolderJumpCandidates(nint service, EntryCallback callback, int recent, int recentLimit, out nint explorer, out ulong explorerOrder);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneFolderJumpArkeOrder(nint service, nint explorer, ulong explorerOrder, nint arke, out ulong arkeOrder, out int arkeAbove);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] static extern int PaneFolderJumpAutoTo(nint service, nint dialog, string path);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void Trigger(nint dialog, int command, int x, int y);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)] delegate void EntryCallback([MarshalAs(UnmanagedType.LPWStr)] string path, [MarshalAs(UnmanagedType.LPWStr)] string name, int recent);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern nint PaneFolderJumpStart(Trigger callback);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl)] static extern void PaneFolderJumpStop(nint service);
    [DllImport("Pane.Native.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] static extern int PaneFolderJumpTo(nint dialog, string path);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
}
