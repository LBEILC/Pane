using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Pane.Services.Clipboard;

// 持有祖先目录的句柄，直到读写、移动或删除结束。禁止同期开重解析写句柄和重命名。
internal sealed class ClipFilePaths : IDisposable
{
    readonly List<SafeFileHandle> held = [];

    internal static ClipFilePaths Lock(string directory, bool create = false)
    {
        string path = Path.GetFullPath(directory);
        if (!Path.IsPathFullyQualified(directory) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new IOException();
        var parents = new Stack<DirectoryInfo>();
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent) parents.Push(d);
        var guard = new ClipFilePaths();
        try
        {
            foreach (var dir in parents)
            {
                if (create && !dir.Exists) Directory.CreateDirectory(dir.FullName);
                var handle = CreateFileW(dir.FullName, 0x80, FileShare.Read, 0, 3, 0x02200000, 0);
                guard.held.Add(handle);
                if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new IOException();
            }
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    internal static FileStream OpenSource(string path, bool touch = false)
    {
        var handle = CreateFileW(path, touch ? 0x80000100u : 0x80000000u, FileShare.Read, 0, 3, 0x08200000, 0);
        try
        {
            if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                throw new IOException("source_changed");
            if (touch) File.SetLastAccessTimeUtc(handle, DateTime.UtcNow);
            return new FileStream(handle, FileAccess.Read, 65536, false);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static FileStream CreatePartial(string path)
    {
        var h = CreateFileW(path, 0x40010000, FileShare.None, 0, 1, 0x48200000, 0);
        if (h.IsInvalid) { var error = Marshal.GetLastWin32Error(); h.Dispose(); throw IoError(error); }
        return new FileStream(h, FileAccess.Write, 65536, true);
    }

    static IOException IoError(int code) => new(new System.ComponentModel.Win32Exception(code).Message, unchecked((int)0x80070000) | code);

    internal static void Publish(FileStream stream, string path)
    {
        // FILE_RENAME_INFO 使用完整路径和同一个独占打开的源句柄，不存在关文件与重命名之间的替换窗口。
        var name = System.Text.Encoding.Unicode.GetBytes(path);
        int lengthOffset = 2 * IntPtr.Size, nameOffset = lengthOffset + sizeof(int);
        byte[] data = new byte[nameOffset + name.Length + 2];
        BitConverter.GetBytes(name.Length).CopyTo(data, lengthOffset); name.CopyTo(data, nameOffset);
        if (!SetFileInformationByHandle(stream.SafeFileHandle, 3, data, (uint)data.Length)) throw IoError(Marshal.GetLastWin32Error());
    }

    internal static void Discard(FileStream stream)
    {
        if (!SetFileInformationByHandle(stream.SafeFileHandle, 4, [1,0,0,0], 4)) throw IoError(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, byte[] info, uint length);

    public void Dispose()
    {
        foreach (var handle in held) handle.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);
}
