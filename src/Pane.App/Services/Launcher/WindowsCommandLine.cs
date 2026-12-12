using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Pane.Services;

internal static class WindowsCommandLine
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);

    internal static string[] Split(string command)
    {
        var memory = CommandLineToArgvW(command, out int count);
        if (memory == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(memory); }
    }
}
