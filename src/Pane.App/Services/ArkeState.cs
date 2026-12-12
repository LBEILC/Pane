using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Pane.Contracts;

namespace Pane.Services;

internal sealed record ArkeFolders(nint Window, IReadOnlyList<FolderJumpEntry> Entries)
{
    internal static readonly ArkeFolders Empty = new(0, []);
}

internal sealed class ArkeState(string windowClass, Func<long>? clock = null) : IDisposable
{
    readonly object gate = new();
    readonly Func<long> milliseconds = clock ?? (() => Environment.TickCount64);
    Thread? thread;
    internal bool HasWorker { get { lock (gate) return thread != null; } }
    Request? pending;
    bool disposed;
    nint coolingWindow;
    long retryAfter;

    internal sealed class Request(ArkeState owner, nint window, long started) : IDisposable
    {
        internal readonly nint Window = window;
        internal readonly long Started = started;
        internal int Readers;
        internal bool Finished;
        public void Dispose() => owner.Release(this);
        internal long? CallerTimedOutAt;
        internal readonly TaskCompletionSource<ArkeFolders> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Request? Begin()
    {
        var started = Stopwatch.GetTimestamp();
        var window = PaneArkeFind(windowClass);
        if (window == 0) return null;
        lock (gate)
        {
            if (disposed || (window == coolingWindow && milliseconds() < retryAfter)) return null;
            if (pending == null || (pending.Finished && pending.Window != window))
            {
                pending = new(this, window, started);
                if (thread == null)
                {
                    thread = new Thread(Run) { IsBackground = true, Name = "Pane.Arke" };
                    thread.Start();
                }
                Monitor.Pulse(gate);
            }
            if (pending.Window != window) return null;
            pending.Readers++;
            return pending;
        }
    }

    void Release(Request request)
    {
        lock (gate)
        {
            if (--request.Readers == 0 && request.Finished && pending == request) pending = null;
        }
    }

    internal ArkeFolders Read()
    {
        using var request = Begin();
        return Finish(request);
    }

    internal ArkeFolders Finish(Request? request)
    {
        if (request == null) return ArkeFolders.Empty;
        // 给 Windows 等待精度和返回列表留余量；包括建线程、解析和盘符显示名的时间。
        var remaining = 90 - (int)Stopwatch.GetElapsedTime(request.Started).TotalMilliseconds;
        if (request.Result.Task.Wait(Math.Max(0, remaining))) return request.Result.Task.Result;
        lock (gate)
        {
            // 调用方可能比发送线程先到截止时间，从首次超时开始计冷却。
            if (pending == request && request.CallerTimedOutAt == null)
            {
                request.CallerTimedOutAt = milliseconds();
                request.Result.TrySetResult(ArkeFolders.Empty);
            }
        }
        return ArkeFolders.Empty;
    }

    void Run()
    {
        while (true)
        {
            Request request;
            lock (gate)
            {
                while (!disposed && (pending == null || pending.Finished)) Monitor.Wait(gate);
                if (disposed) return;
                request = pending!;
            }
            var result = ArkeFolders.Empty;
            bool timedOut = false;
            try
            {
                // 回调发生在原生发送已经返回、应答窗口已销毁之后。
                Consume consume = (data, size) =>
                {
                    try
                    {
                        var bytes = new byte[size];
                        Marshal.Copy(data, bytes, 0, size);
                        result = Parse(bytes);
                    }
                    catch (Exception) { /* 异常不能越过原生回调边界。 */ }
                };
                timedOut = PaneArkeQuery(request.Window, windowClass, consume);
            }
            catch (Exception) { /* 对方已退出或协议不可读。 */ }
            finally
            {
                lock (gate)
                {
                    // 只有原生发送确认挂起才冷却；偶尔解析较慢时下次仍可查询。
                    coolingWindow = timedOut ? request.Window : 0;
                    retryAfter = timedOut ? (request.CallerTimedOutAt ?? milliseconds()) + 30_000 : 0;
                    request.Result.TrySetResult(result);
                    // 同一轮 Entries 仍在枚举 Shell 时，后到的调用也能共用已完成的应答。
                    request.Finished = true;
                    if (request.Readers == 0) pending = null;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            pending?.Result.TrySetResult(ArkeFolders.Empty);
            Monitor.Pulse(gate);
        }
        thread?.Join(120);
    }

    internal static ArkeFolders Parse(byte[] bytes)
    {
        if (bytes.Length > 1024 * 1024) return ArkeFolders.Empty;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var v) || v != 1 || !Array(root, "windows", out var windows)) return ArkeFolders.Empty;
            nint first = 0;
            var entries = new List<FolderJumpEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in windows.EnumerateArray())
            {
                if (!Array(window, "tabs", out var tabs) || !Active(window).HasValue ||
                    !window.TryGetProperty("hwnd", out var hwnd) || hwnd.ValueKind != JsonValueKind.String) continue;
                var hex = hwnd.GetString()!;
                if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                    !nuint.TryParse(hex.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var handle) || handle == 0) continue;
                if (first == 0) first = (nint)handle;
                foreach (var tab in ActiveFirst(tabs))
                {
                    if (!Array(tab, "panes", out var panes)) continue;
                    foreach (var pane in ActiveFirst(panes))
                    {
                        if (!pane.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object ||
                            !location.TryGetProperty("kind", out var kind) || (kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("folder")) ||
                            !location.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String) continue;
                        var key = FolderJumpOrder.Key(path.GetString()!);
                        if (!AbsoluteFolder(key) || !seen.Add(key)) continue;
                        var name = key[(key.LastIndexOf('\\') + 1)..];
                        if (name.Length == 0)
                        {
                            var display = new StringBuilder(260);
                            name = PaneArkeDriveName(key, display, display.Capacity) != 0 ? display.ToString() : key;
                        }
                        entries.Add(new(key, name, FolderJumpSource.Arke));
                        if (entries.Count == 8) return new(first, entries);
                    }
                }
            }
            return new(first, entries);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return ArkeFolders.Empty; }
    }

    static bool AbsoluteFolder(string path)
    {
        if (path.Contains('\0')) return false;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\') return true;
        if (!path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        var split = path.IndexOf('\\', 2);
        return split > 2 && split + 1 < path.Length && path[split + 1] != '\\' && path[2..split] is not ("?" or ".");
    }

    static bool Array(JsonElement parent, string key, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Array;
    }

    static bool? Active(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        if (!item.TryGetProperty("active", out var active)) return false;
        return active.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    }

    static IEnumerable<JsonElement> ActiveFirst(JsonElement array)
    {
        foreach (var item in array.EnumerateArray()) if (Active(item) == true) yield return item;
        foreach (var item in array.EnumerateArray()) if (Active(item) == false) yield return item;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void Consume(nint data, int size);
    [DllImport("Pane.Native.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern nint PaneArkeFind(string name);
    [DllImport("Pane.Native.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.I1)] static extern bool PaneArkeQuery(nint window, string name, Consume consume);
    [DllImport("Pane.Native.dll", ExactSpelling = true, CharSet = CharSet.Unicode)] static extern int PaneArkeDriveName(string root, StringBuilder name, int size);
}

internal static class FolderJumpOrder
{
    internal static string Key(string path)
    {
        path = path.Replace('/', '\\');
        int end = path.Length;
        while (end > 3 && path[end - 1] == '\\') end--;
        return path[..end];
    }

    internal static IReadOnlyList<FolderJumpEntry> Merge(IReadOnlyList<FolderJumpEntry> shell, IReadOnlyList<FolderJumpEntry> arke,
        ulong explorerOrder, ulong arkeOrder, bool arkeAbove, bool showRecent)
    {
        bool arkeFirst = arkeOrder > explorerOrder || (arkeOrder == 0 && explorerOrder == 0 && arkeAbove);
        var explorer = shell.Where(e => e.Source == FolderJumpSource.Explorer);
        var open = arkeFirst ? arke.Concat(explorer) : explorer.Concat(arke);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = open.Where(e => seen.Add(Key(e.Path))).ToList();
        if (showRecent) result.AddRange(shell.Where(e => e.Source == FolderJumpSource.Recent && seen.Add(Key(e.Path))).Take(8));
        return result;
    }
}
