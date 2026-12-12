using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Launcher;

internal sealed record ActionTarget(string Path,string[] Arguments) { public string? RawArguments {get;init;} public bool AliasOnly {get;init;} }
internal sealed record UninstallEntry(string Id,string? Location,string? Icon,string? Command,bool SystemComponent,string? QuietCommand=null);

internal static class UninstallMatching
{
    internal static string? Normalize(string? value,bool localOnly=true)
    {
        if(string.IsNullOrWhiteSpace(value))return null;
        try {
            var path=Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
            if(!Path.IsPathFullyQualified(path)||localOnly&&path.StartsWith(@"\\")||path.IndexOf(':',2)>=0)return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }catch(ArgumentException){return null;}catch(NotSupportedException){return null;}
    }
    internal static HashSet<string> Executables(IEnumerable<UninstallEntry> entries)
    {
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in entries)
        foreach(var value in new[]{entry.Command,entry.QuietCommand})
        {
            if(string.IsNullOrWhiteSpace(value))continue;
            string command=Environment.ExpandEnvironmentVariables(value.Trim());
            // 兼容登记里未加引号的带空格路径。
            int end=command.IndexOf(".exe",StringComparison.OrdinalIgnoreCase);
            string executable=command[0]!='"'&&end>=0&&(end+4==command.Length||char.IsWhiteSpace(command[end+4]))
                ?command[..(end+4)]:WindowsCommandLine.Split(command)[0];
            if(Normalize(executable,false) is {} path)paths.Add(path);
        }
        return paths;
    }
    internal static bool Broad(string path)
    {
        if(string.Equals(path,Path.GetPathRoot(path),StringComparison.OrdinalIgnoreCase))return true;
        string[] roots=[Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),Environment.GetFolderPath(Environment.SpecialFolder.Windows),Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),@"C:\Program Files",@"C:\Program Files (x86)"];
        return roots.Any(root=>string.Equals(path,Normalize(root),StringComparison.OrdinalIgnoreCase))
            ||new[]{"Program Files","Program Files (x86)","Windows","Users","ProgramData","Common Files"}.Contains(Path.GetFileName(path),StringComparer.OrdinalIgnoreCase);
    }
    internal static UninstallEntry? Match(string target,IEnumerable<UninstallEntry> entries)
    {
        var path=Normalize(target);if(path==null)return null;
        var matches=entries.Where(e=>!e.SystemComponent&&!string.IsNullOrWhiteSpace(e.Command)).Where(e=>{
            var location=Normalize(e.Location);
            // 宽目录登记整条排除，即使图标恰好相同也不展示卸载。
            if(location!=null&&Broad(location))return false;
            var icon=e.Icon?.Trim();
            if(icon!=null){int comma=icon.LastIndexOf(',');if(comma>=0&&int.TryParse(icon[(comma+1)..],out _))icon=icon[..comma];}
            return location!=null&&path.StartsWith(location+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                ||string.Equals(path,Normalize(icon),StringComparison.OrdinalIgnoreCase);
        }).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
}

internal abstract class LauncherActionPlatform
{
    internal abstract ActionTarget? Resolve(string launch);
    internal virtual string? ExecutionAlias(string appId) => null;
    internal virtual string? DefaultTerminalAppId() => null;
    internal abstract IReadOnlyList<UninstallEntry> ReadUninstall();
    internal abstract Task PropertiesAsync(string path,CancellationToken token);
}

internal sealed class WindowsLauncherActionPlatform:LauncherActionPlatform
{
    internal const string TerminalId="Microsoft.WindowsTerminal_8wekyb3d8bbwe!App";
    internal const string TerminalPreviewId="Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe!App";

    internal static string? TerminalAppId(string? delegation) =>
        Guid.TryParse(delegation,out var id) ? id.ToString() switch
        {
            "e12cff52-a866-4c77-9a90-f570a7aa2c6b" => TerminalId,
            "86633f1f-6454-40ec-89ce-da4eba977ee2" => TerminalPreviewId,
            _ => null
        } : null;

    internal override string? DefaultTerminalAppId()
    {
        try
        {
            using var key=Registry.CurrentUser.OpenSubKey(@"Console\%%Startup");
            return TerminalAppId(key?.GetValue("DelegationTerminal") as string);
        }
        catch(Exception e) when(RegistryUnavailable(e)) { return null; }
    }

    internal override string? ExecutionAlias(string appId)
    {
        int bang = appId.IndexOf('!');
        if (bang < 1) return null;
        var package = new StringBuilder(32768);
        if (LauncherNative.PaneLauncherPackagePath(appId, package, package.Capacity) != 1) return null;
        string aliases = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", appId[..bang]);
        try
        {
            var manifest = XElement.Load(Path.Combine(package.ToString(), "AppxManifest.xml"));
            var application = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application" &&
                (string?)e.Attribute("Id") == appId[(bang + 1)..]);
            if (application == null) return null;
            foreach (var extension in application.Descendants().Where(e =>
                (string?)e.Attribute("Category") == "windows.appExecutionAlias"))
            {
                // 仅桌面进程可用 runas；扩展可以覆盖应用的入口和信任级别。
                var entry = (string?)(extension.Attribute("EntryPoint") ?? application.Attribute("EntryPoint"));
                var trust = (extension.Attributes().Concat(application.Attributes())
                    .FirstOrDefault(a => a.Name.LocalName == "TrustLevel"))?.Value;
                if (trust != null ? trust != "mediumIL" : entry != "Windows.FullTrustApplication") continue;
                foreach (var alias in extension.Descendants().Where(e => e.Name.LocalName == "ExecutionAlias"))
                {
                    string? name = (string?)alias.Attribute("Alias");
                    if (name == null || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = Path.Combine(aliases, name);
                    if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return path;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        return null;
    }
    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved,uint flags);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] static extern bool SHObjectProperties(nint owner,uint type,string path,string? page);
    internal override ActionTarget? Resolve(string launch)
    {
        string? path=UninstallMatching.Normalize(launch);string[] args=[];string raw="";
        if(path==null||!Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)){
            int hr=CoInitializeEx(0,0);
            try{
                var target=new StringBuilder(32768);var arguments=new StringBuilder(32768);var icon=new StringBuilder(32768);
                if(LauncherNative.PaneLauncherResolve(launch,target,arguments,icon,out _)!=1)return null;
                path=UninstallMatching.Normalize(target.ToString());
                raw=arguments.ToString();if(arguments.Length>0)args=WindowsCommandLine.Split("placeholder.exe "+arguments)[1..];
            }finally{if(hr>=0)CoUninitialize();}
        }
        return path!=null&&Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)&&File.Exists(path)?new(path,args){RawArguments=raw}:null;
    }
    static bool RegistryUnavailable(Exception e)=>e is UnauthorizedAccessException or IOException or System.Security.SecurityException;
    internal override IReadOnlyList<UninstallEntry> ReadUninstall()
    {
        // 按需读取，无常驻监听；每次执行重新匹配，避免使用过期卸载登记。
        var rows=new List<UninstallEntry>();
        foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
        foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32}){
            try{
                using var root=RegistryKey.OpenBaseKey(hive,view);
                using var uninstall=root.OpenSubKey(hive==RegistryHive.CurrentUser&&view==RegistryView.Registry32?@"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall":@"Software\Microsoft\Windows\CurrentVersion\Uninstall");if(uninstall==null)continue;
                foreach(var name in uninstall.GetSubKeyNames()){
                    try{
                        using var key=uninstall.OpenSubKey(name);if(key==null)continue;
                        rows.Add(new($"{hive}/{view}/{name}",key.GetValue("InstallLocation") as string,key.GetValue("DisplayIcon") as string,key.GetValue("UninstallString") as string,Equals(key.GetValue("SystemComponent"),1),key.GetValue("QuietUninstallString") as string));
                    }catch(Exception e) when(RegistryUnavailable(e)){}
                }
            }catch(Exception e) when(RegistryUnavailable(e)){}
        }
        return rows;
    }
    internal override Task PropertiesAsync(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Shell 属性扩展在独立 STA 线程中运行，属性页关闭后释放线程和 COM。
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            int hr=CoInitializeEx(0,2);
            try{token.ThrowIfCancellationRequested();if(hr<0)Marshal.ThrowExceptionForHR(hr);if(!SHObjectProperties(0,2,path,null))throw new Win32Exception(Marshal.GetLastWin32Error());completion.TrySetResult();}
            catch(OperationCanceledException){completion.TrySetCanceled(token);}
            catch(Exception e){completion.TrySetException(e);}
            finally{if(hr>=0)CoUninitialize();}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();return completion.Task;
    }
}

internal sealed class LauncherActions(LauncherActionPlatform platform,ILauncherExecutor executor,ILaunchProcess process)
{
    static bool CanUseTerminal(ActionTarget target)
    {
        if(Path.GetFileName(target.Path).ToLowerInvariant() is not ("cmd.exe" or "powershell.exe" or "pwsh.exe"))
            return false;
        // wt 会重组子命令行，只给含空格的参数补引号，且会解释分号和环境变量。
        // 仅当这次重组能原样保留快捷方式的参数时才转发（包括 pwsh -WorkingDirectory ~）。
        string original=target.RawArguments??string.Join(' ',target.Arguments.Select(PortableCatalog.Quote));
        string forwarded=string.Join(' ',target.Arguments.Select(arg=>arg.Contains(' ')?$"\"{arg}\"":arg));
        return target.Path.IndexOfAny(['%', ';'])<0 && original.IndexOfAny(['%', ';'])<0 && original==forwarded;
    }

    LaunchRequest ElevatedRequest(ActionTarget target)
    {
        string directory=Path.GetDirectoryName(target.Path)!;
        if(CanUseTerminal(target) && platform.DefaultTerminalAppId() is {} appId && platform.ExecutionAlias(appId) is {} terminal)
            return new(terminal,["-w","new","new-tab","-d",directory,"--",target.Path,..target.Arguments],directory,true);
        return new(target.Path,target.Arguments,directory,true,target.RawArguments);
    }

    internal ActionTarget? Target(LauncherItem item,IndexedApp? app)=>item.Kind switch {
        LauncherItemKind.App when app is {Packaged:true} => platform.ExecutionAlias(app.Launch) is {} alias
            ? new(alias, []) { AliasOnly = true } : null,
        LauncherItemKind.App=>app != null ? platform.Resolve(app.Launch) : null,
        LauncherItemKind.File or LauncherItemKind.Folder=>UninstallMatching.Normalize(item.Id.StartsWith("favorite:")?item.Id[9..]:item.Id.StartsWith("file:")?item.Id[5..]:item.Id.StartsWith("direct:path:",StringComparison.Ordinal)?OpenTargetService.LocalPath(item.Id[12..]):null,false) is {} path?new(path,[]):null,
        _=>null
    };
    internal IReadOnlyList<LauncherItemAction> Get(LauncherItem item,ActionTarget? target,bool portable=false)
    {
        if(target==null)return [];
        if(target.AliasOnly)return [LauncherItemAction.RunAsAdmin];
        var result=new List<LauncherItemAction>();
        if(item.Kind==LauncherItemKind.App)result.Add(LauncherItemAction.RunAsAdmin);
        result.AddRange([LauncherItemAction.OpenLocation,LauncherItemAction.CopyPath,LauncherItemAction.Properties]);
        if(!portable&&item.Kind==LauncherItemKind.App&&UninstallMatching.Match(target.Path,platform.ReadUninstall())!=null)result.Add(LauncherItemAction.Uninstall);
        return result;
    }
    internal async Task Run(LauncherItem item,ActionTarget? target,LauncherItemAction action,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(target?.AliasOnly == true && action != LauncherItemAction.RunAsAdmin)
            throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
        if(target==null||!Enum.IsDefined(action)||item.Kind!=LauncherItemKind.App&&action is LauncherItemAction.RunAsAdmin or LauncherItemAction.Uninstall)throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
        switch(action){
            case LauncherItemAction.RunAsAdmin:await process.StartAsync(ElevatedRequest(target),token);break;
            case LauncherItemAction.OpenLocation:await executor.RevealAsync(target.Path,token);break;
            case LauncherItemAction.CopyPath:await executor.CopyAsync(target.Path,token);break;
            case LauncherItemAction.Properties:await platform.PropertiesAsync(target.Path,token);break;
            case LauncherItemAction.Uninstall:
                var entry=UninstallMatching.Match(target.Path,platform.ReadUninstall())??throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
                var parts=WindowsCommandLine.Split(entry.Command!);token.ThrowIfCancellationRequested();
                await process.StartAsync(new(parts[0],parts[1..],""),token);break;
        }
    }
}

internal sealed partial class LauncherSearch
{
    readonly LauncherActions actions;
    IndexedApp? ActionApp(LauncherItem item)=>AppIndex.Current.Apps.FirstOrDefault(a=>a.Id==item.Id);
    public async Task<IReadOnlyList<LauncherItemAction>> GetActionsAsync(LauncherItem item,CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var app = ActionApp(item);
                var target = actions.Target(item, app);
                var result = actions.Get(item, target, app?.PortablePath != null).ToList();
                if (item.Kind == LauncherItemKind.App && app != null)
                {
                    if (store.Current.Launcher.SwitchToOpenWindow && FindAppWindows(app, target?.Path).Count > 0)
                        result.Insert(0, LauncherItemAction.NewWindow);
                    if (app.PortableKind is Pane.Settings.PortableKind.Program or Pane.Settings.PortableKind.Learned)
                        result.Add(LauncherItemAction.RemoveFromApps);
                    result.Add(LauncherItemAction.EditAliases);
                    lock (sync) if (uses.ContainsKey(item.Id)) result.Add(LauncherItemAction.RemoveFromRecent);
                }
                if (CanHide(item)) result.Add(LauncherItemAction.HideFromSearch);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception){throw new LauncherActionException(Strings.Launcher_ActionFailed);}
    }
    public Task RunAsync(LauncherItem item,LauncherItemAction action,CancellationToken cancellationToken)
    {
        if (action == LauncherItemAction.NewWindow)
        {
            if (item.Kind != LauncherItemKind.App) throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
            return ExecuteCoreAsync(item, SelectionQuery(item), cancellationToken, false);
        }
        return RunCoreAsync(item, action, action == LauncherItemAction.RunAsAdmin ? SelectionQuery(item) : null, cancellationToken);
    }
    async Task RunCoreAsync(LauncherItem item,LauncherItemAction action,string? query,CancellationToken cancellationToken,bool openIfElevationUnavailable=false)
    {
        if(action==LauncherItemAction.EditAliases)throw new NotSupportedException(nameof(LauncherItemAction.EditAliases));
        try
        {
            await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (action == LauncherItemAction.HideFromSearch) { Hide(item); return; }
                if (action == LauncherItemAction.RemoveFromRecent) { RemoveRecent(item); return; }
                if (action == LauncherItemAction.RemoveFromApps) { RemovePortable(item); return; }
                var app = ActionApp(item);
                if (app?.PortablePath != null && action == LauncherItemAction.Uninstall)
                    throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
                var target = actions.Target(item, app);
                if (target == null && openIfElevationUnavailable && !store.Current.Launcher.AdminApps.Contains(item.Id))
                {
                    await ExecuteCoreAsync(item, query, cancellationToken, false).ConfigureAwait(false);
                    return;
                }
                await actions.Run(item, target, action, cancellationToken).ConfigureAwait(false);
                if (action == LauncherItemAction.RunAsAdmin)
                {
                    RecordUse(item.Id);
                    RecordSelection(query,item);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch(Win32Exception e) when(e.NativeErrorCode==1223){}
        catch(OperationCanceledException){throw;}
        catch(LauncherActionException){throw;}
        catch(Exception){throw new LauncherActionException(Strings.Launcher_ActionFailed);}
    }
    void RemoveRecent(LauncherItem item)
    {
        if(item.Kind!=LauncherItemKind.App)throw new LauncherActionException(Strings.Launcher_ActionUnavailable);
        lock(sync)uses.Remove(item.Id);
        SearchMemory.Remove(item.Id);
        SaveUsage();
    }
}
