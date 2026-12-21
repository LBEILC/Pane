using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pane.Services;

internal static class SourceProgram
{
    internal static (string Path, string Display) Read(nint window)
    {
        string path = "", display = "";
        GetWindowThreadProcessId(window, out uint pid);
        if (pid != 0) try
        {
            using var process = Process.GetProcessById((int)pid);
            path = process.MainModule?.FileName ?? "";
            display = FileVersionInfo.GetVersionInfo(path).FileDescription ?? "";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { }
        return (path, display);
    }
    internal static string? Name(nint window)
    {
        var (path, display) = Read(window);
        string name = string.IsNullOrWhiteSpace(display) ? System.IO.Path.GetFileName(path) : display;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
    /// <summary>
    /// 读取复制时前台窗口的标题（任务 200 6.6）：仅当前台窗口属于剪贴板所有者进程时返回，否则为 null。
    /// 跨进程 GetWindowTextW 由内核直接返回标题，不发送 WM_GETTEXT，不会因目标窗口卡死而阻塞。
    /// </summary>
    internal static string? ForegroundTitle(nint ownerWindow)
    {
        if (ownerWindow == 0) return null;
        GetWindowThreadProcessId(ownerWindow, out uint ownerPid);
        if (ownerPid == 0) return null;
        nint foreground = GetForegroundWindow();
        if (foreground == 0) return null;
        GetWindowThreadProcessId(foreground, out uint foregroundPid);
        if (foregroundPid == 0 || foregroundPid != ownerPid) return null;

        // 同进程窗口使用带超时的 WM_GETTEXT，避免跨线程调用导致 STA 线程阻塞。
        if (ownerPid == (uint)Environment.ProcessId)
        {
            const uint wmGetText = 0x000D, smtoAbortIfHung = 0x0002;
            var buffer = new char[513];
            unsafe
            {
                fixed (char* ptr = buffer)
                {
                    if (SendMessageTimeoutW(foreground, wmGetText, (nuint)buffer.Length, (nint)ptr, smtoAbortIfHung, 50, out nuint written) == 0)
                        return null;
                    int count = (int)Math.Min((nuint)(buffer.Length - 1), written);
                    if (count <= 0) return null;
                    string s = new string(buffer, 0, count).Trim();
                    return s.Length == 0 ? null : s;
                }
            }
        }

        int len = GetWindowTextLengthW(foreground);
        if (len <= 0) return null;
        int cap = Math.Min(len, 512) + 1;
        Span<char> chars = stackalloc char[cap];
        int actual;
        unsafe
        {
            fixed (char* ptr = chars) actual = GetWindowTextW(foreground, ptr, cap);
        }
        if (actual <= 0) return null;
        string title = chars[..actual].Trim().ToString();
        return title.Length == 0 ? null : title;
    }
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLengthW(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern unsafe int GetWindowTextW(nint window, char* text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SendMessageTimeoutW(nint window, uint msg, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
