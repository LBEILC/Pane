using System;
using System.IO;
using System.Threading;

// 只回收调用者持有的本轮路径。目录内逐级检查属性，不进入联接或符号链接。
internal static class TestTemp
{
    public static void Delete(string path, string prefix)
    {
        var target = Path.GetFullPath(path);
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(target), parent, comparison)
            || !Path.GetFileName(target).StartsWith(prefix, StringComparison.Ordinal) || prefix.Length == 0)
            throw new InvalidOperationException("临时清理路径无效：" + target);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                for (DirectoryInfo? dir = new(parent); dir != null; dir = dir.Parent)
                    RejectLink(dir.FullName);
                Remove(target);
                return;
            }
            catch (Exception e) when (attempt < 12 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200);
            }
        }
    }

    static FileAttributes RejectLink(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("拒绝清理重解析点：" + path);
        return attributes;
    }

    static void Remove(string path)
    {
        FileAttributes attributes;
        try { attributes = RejectLink(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        bool directory = (attributes & FileAttributes.Directory) != 0;
        if (directory)
            foreach (var child in Directory.EnumerateFileSystemEntries(path)) Remove(child);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        if (directory) Directory.Delete(path);
        else File.Delete(path);
    }

    // 安装器、维护助手及测试进程产生的日志与租约随本轮目录一起释放。
    internal sealed class EnvironmentScope : IDisposable
    {
        readonly string? previousTmp = Environment.GetEnvironmentVariable("TMP");
        readonly string? previousTemp = Environment.GetEnvironmentVariable("TEMP");
        readonly string directory, prefix;

        EnvironmentScope(string prefix)
        {
            this.prefix = prefix;
            directory = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public static EnvironmentScope Enter(string prefix)
        {
            var scope = new EnvironmentScope(prefix);
            try
            {
                Environment.SetEnvironmentVariable("TMP", scope.directory);
                Environment.SetEnvironmentVariable("TEMP", scope.directory);
                return scope;
            }
            catch { scope.Dispose(); throw; }
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("TMP", previousTmp);
            Environment.SetEnvironmentVariable("TEMP", previousTemp);
            Delete(directory, prefix);
        }
    }
}
