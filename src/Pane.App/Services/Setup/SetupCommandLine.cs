using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Pane.Services.Setup;

// 命令行入口的安装落位与用户 PATH（任务 200 3.5）。
// <安装目录>\bin 只放 pane.exe 和 skill\SKILL.md；只把 bin 加进用户 PATH，不加 app\（270 多个 DLL 会进别的程序的搜索顺序）。

/// <summary>用户 PATH 的原始值：不展开 %USERPROFILE% 之类，保留值类型（REG_EXPAND_SZ / REG_SZ）。</summary>
internal sealed record UserPathValue(bool Exists, string Raw, RegistryValueKind Kind)
{
    public static readonly UserPathValue Missing = new(false, "", RegistryValueKind.ExpandString);
}

internal interface IUserPath
{
    UserPathValue Read();
    /// <summary>写入原值；Exists 为 false 时删掉这个值。</summary>
    void Write(UserPathValue value);
    /// <summary>广播 WM_SETTINGCHANGE("Environment")，新开的终端生效。</summary>
    void Broadcast();
}

/// <summary>HKCU\Environment 的 Path。只按原始值读写，不用 Environment.GetEnvironmentVariable(..., User)（会把引用展开写死）。</summary>
internal sealed class WindowsUserPath : IUserPath
{
    public UserPathValue Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        if (key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string raw) return UserPathValue.Missing;
        var kind = key.GetValueKind("Path");
        return new(true, raw, kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
    }
    public void Write(UserPathValue value)
    {
        using var key = Registry.CurrentUser.CreateSubKey("Environment", true);
        if (!value.Exists) { key.DeleteValue("Path", false); return; }
        key.SetValue("Path", value.Raw, value.Kind);
    }
    public void Broadcast()
    {
        const uint settingChange = 0x001A, abortIfHung = 0x0002;
        SendMessageTimeoutW(0xffff, settingChange, 0, "Environment", abortIfHung, 5000, out _);
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern nint SendMessageTimeoutW(nint window, uint message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}

/// <summary>安装器自测（isolatedRoot）用的假 PATH：读写 &lt;根&gt;\user-path.json，不碰真实注册表。</summary>
internal sealed class FileUserPath(string root) : IUserPath
{
    public string File => Path.Combine(root, "user-path.json");
    public int Broadcasts { get; private set; }
    public UserPathValue Read()
    {
        if (!System.IO.File.Exists(File)) return UserPathValue.Missing;
        using var document = JsonDocument.Parse(System.IO.File.ReadAllText(File));
        var node = document.RootElement;
        return new(true, node.GetProperty("value").GetString() ?? "",
            node.GetProperty("kind").GetString() == "String" ? RegistryValueKind.String : RegistryValueKind.ExpandString);
    }
    public void Write(UserPathValue value)
    {
        SetupFiles.Check(File);
        if (!value.Exists) { System.IO.File.Delete(File); return; }
        Directory.CreateDirectory(root);
        using var stream = System.IO.File.Create(File);
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("value", value.Raw);
        writer.WriteString("kind", value.Kind == RegistryValueKind.String ? "String" : "ExpandString");
        writer.WriteEndObject();
    }
    public void Broadcast() => Broadcasts++;
}

internal static class UserPathEdit
{
    // 去空白、外层引号和末尾 \ 后不分大小写比较。
    static string Normalize(string item) => item.Trim().Trim('"').TrimEnd('\\');
    static bool Same(string item, string directory) => Normalize(item).Equals(Normalize(directory), StringComparison.OrdinalIgnoreCase);

    /// <summary>已有就返回 null（不写），否则追加在末尾，其余项顺序不变。</summary>
    public static UserPathValue? Add(UserPathValue current, string directory)
    {
        if (current.Exists && current.Raw.Split(';').Any(item => Same(item, directory))) return null;
        if (!current.Exists || current.Raw.Length == 0) return new(true, directory, current.Exists ? current.Kind : RegistryValueKind.ExpandString);
        return current with { Raw = current.Raw + (current.Raw.EndsWith(';') ? "" : ";") + directory };
    }

    /// <summary>只精确删掉等于 directory 的项，其余原样；没有这一项返回 null（不写）。删完为空时删掉这个值。</summary>
    public static UserPathValue? Remove(UserPathValue current, string directory)
    {
        if (!current.Exists) return null;
        var items = current.Raw.Split(';');
        var kept = items.Where(item => !Same(item, directory) || Normalize(item).Length == 0).ToArray();
        if (kept.Length == items.Length) return null;
        string raw = string.Join(';', kept);
        return raw.Trim(';').Trim().Length == 0 ? UserPathValue.Missing : current with { Raw = raw };
    }
}

/// <summary>
/// 安装时把 app\bin（安装包里的那份，增量更新以 app\ 为基线所以保留）复制到 &lt;安装目录&gt;\bin。
/// 旧 pane.exe 可能正被一个阻塞中的调用占用：先改名为 pane.exe.old 再放新文件，提交后尽力清理。失败时 Rollback 还原。
/// </summary>
internal sealed class SetupEntryDeploy(string source, string target)
{
    readonly List<string> created = [];
    readonly Dictionary<string, byte[]> replaced = new(StringComparer.OrdinalIgnoreCase);
    bool targetExisted;
    string? renamed;
    public bool Started { get; private set; }

    public static bool Available(string source) => Directory.Exists(source) && File.Exists(Path.Combine(source, "pane.exe"));

    /// <param name="move">测试替身：改名。</param>
    public void Apply(Action<string, string>? move = null)
    {
        Started = true;
        SetupFiles.Check(target);
        targetExisted = Directory.Exists(target);
        if (targetExisted) CleanupOld(target);
        Directory.CreateDirectory(target);
        string entry = Path.Combine(target, "pane.exe");
        if (File.Exists(entry))
        {
            SetupFiles.Check(entry);
            renamed = FreeName(target);
            (move ?? ((a, b) => File.Move(a, b)))(entry, renamed);
        }
        Copy(source, target);
    }

    void Copy(string from, string to)
    {
        SetupFiles.Check(from); SetupFiles.Check(to);
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            SetupFiles.Check(file);
            string destination = Path.Combine(to, Path.GetFileName(file));
            SetupFiles.Check(destination);
            if (File.Exists(destination)) replaced.TryAdd(destination, File.ReadAllBytes(destination));
            else created.Add(destination);
            File.Copy(file, destination, true);
        }
        foreach (string directory in Directory.GetDirectories(from))
        {
            string destination = Path.Combine(to, Path.GetFileName(directory));
            if (!Directory.Exists(destination)) created.Add(destination);
            Copy(directory, destination);
        }
    }

    static string FreeName(string directory)
    {
        string name = Path.Combine(directory, "pane.exe.old");
        for (int i = 2; File.Exists(name); i++) name = Path.Combine(directory, $"pane.exe.{i}.old");
        return name;
    }

    /// <summary>提交点之后尽力清理改名留下的旧入口（还被占用就留到下次安装）。</summary>
    public static void CleanupOld(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (string old in Directory.GetFiles(directory, "pane.exe*.old"))
            try { SetupFiles.Check(old); File.Delete(old); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { UninstallChain.Log("cleanup-old-entry", "skipped", error, old); }
    }

    public void Rollback()
    {
        if (!Started) return;
        foreach (string path in Enumerable.Reverse(created))
        {
            SetupFiles.Check(path);
            if (Directory.Exists(path)) SetupFiles.Delete(path); else File.Delete(path);
        }
        foreach (var (path, bytes) in replaced) { SetupFiles.Check(path); File.WriteAllBytes(path, bytes); }
        if (renamed != null && File.Exists(renamed)) File.Move(renamed, Path.Combine(target, "pane.exe"), true);
        if (!targetExisted && Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) { SetupFiles.Check(target); Directory.Delete(target); }
    }
}
