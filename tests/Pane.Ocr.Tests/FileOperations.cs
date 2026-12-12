using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Pane.Contracts;
using Pane.Services.Ocr;

namespace Pane.Ocr.Tests;

internal static class FileOperations
{
    internal static async Task Access(OcrModelManager manager,string root,AssetServer server)
    {
        var target=Directory.CreateDirectory(Path.Combine(root,"restricted"));
        var acl=target.GetAccessControl();
        var restricted=target.GetAccessControl();
        using var identity=WindowsIdentity.GetCurrent();
        restricted.AddAccessRule(new FileSystemAccessRule(identity.User!,
            FileSystemRights.CreateFiles|FileSystemRights.CreateDirectories,AccessControlType.Deny));
        target.SetAccessControl(restricted);
        try {
            Program.Check((await manager.CheckFolderAsync(target.FullName,default)).Verdict==OcrFolderVerdict.Unusable,"目录 ACL 预检");
            using var denied=new OcrModelManager(Path.Combine(root,"denied-data"),target.FullName,a=>a(),_=>Task.CompletedTask,sources:server.Sources);
            int requests=server.Requests;
            try{await denied.DownloadAsync(default);throw new InvalidOperationException("安装根目录只读仍可安装");}
            catch(OcrModelException){Program.Check(server.Requests==requests,"安装目录无权时不下载");}
        }finally{target.SetAccessControl(acl);}

        string link=Path.Combine(root,"junction");
        var start=new ProcessStartInfo("powershell.exe"){CreateNoWindow=true,UseShellExecute=false};
        foreach(var arg in new[]{"-NoProfile","-File",Path.GetFullPath("tests/Pane.App.Tests/create-junction.ps1"),"-Link",link,"-Target",root})
            start.ArgumentList.Add(arg);
        using(var create=Process.Start(start)!){await create.WaitForExitAsync();Program.Check(create.ExitCode==0,"创建测试目录联接");}
        try {Program.Check((await manager.CheckFolderAsync(link,default)).Verdict==OcrFolderVerdict.Unusable,"拒绝重解析点");}
        finally{Directory.Delete(link,false);}
    }

    internal static async Task CrossVolume(OcrModelManager manager,string original,int requests,AssetServer server)
    {
        // 临时盘和工作树若在不同卷，用两个真实卷；单卷机仍执行与跨卷完全相同的复制和切换路径。
        string volume=Path.GetFullPath("out");
        string? previousTmp=Environment.GetEnvironmentVariable("TMP"),previousTemp=Environment.GetEnvironmentVariable("TEMP");
        Directory.CreateDirectory(volume);
        Environment.SetEnvironmentVariable("TMP",volume);Environment.SetEnvironmentVariable("TEMP",volume);
        try {
            using var scope=TestTemp.EnvironmentScope.Enter("Pane-Ocr-Volume-");
            string other=(await manager.CheckFolderAsync(Path.GetTempPath(),default)).Directory;
            await manager.MoveAsync(other,OcrMoveMode.Migrate,default);
            Program.Check(manager.State.Status==OcrModelStatus.Ready && server.Requests==requests,"跨卷不下载");
            await manager.MoveAsync(original,OcrMoveMode.Migrate,default);
            Console.WriteLine($"VOLUMES distinct={Path.GetPathRoot(other)!=Path.GetPathRoot(original)} commits=2");
        }finally{
            Environment.SetEnvironmentVariable("TMP",previousTmp);Environment.SetEnvironmentVariable("TEMP",previousTemp);
        }
    }
}
