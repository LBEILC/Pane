using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Pane.Localization;

namespace Pane.Services.Ocr;

// 每一层先以 OPEN_REPARSE_POINT 打开，再从句柄查属性。持有祖先目录，禁止换名和删除。
internal sealed class OcrFiles : IDisposable
{
    readonly List<IDisposable> locks=[];
    internal const string Marker=".pane-ocr";
    internal const string Signature="Pane OCR 1\n";
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint mode,uint flags,nint template);
    [StructLayout(LayoutKind.Sequential)] struct FileInfo {
        internal uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfo info);
    const uint OpenReparse=0x00200000,DirectoryHandle=0x02000000;
    internal static string Local(string path)
    {
        if(path.Length<3 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || !Path.IsPathFullyQualified(path) || path.AsSpan(2).Contains(':') ||
            path.Replace('/','\\').Split('\\').Skip(1).Any(s=>s is "." or ".." || s.EndsWith(' ') || s.EndsWith('.') ||
                s.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                System.Text.RegularExpressions.Regex.IsMatch(s,@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])(\.|$)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant)))
            throw new IOException(Strings.Settings_Ocr_FolderNetwork);
        string full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if(new DriveInfo(Path.GetPathRoot(full)!).DriveType==DriveType.Network) throw new IOException(Strings.Settings_Ocr_FolderNetwork);
        return full;
    }
    static SafeFileHandle Open(string path,uint access,uint share,uint mode,bool dir)
    {
        var h=CreateFileW(path,access,share,0,mode,OpenReparse|(dir?DirectoryHandle:0),0);
        if(h.IsInvalid) {
            int error=Marshal.GetLastWin32Error(); h.Dispose();
            throw error switch {2=>new FileNotFoundException(),3=>new DirectoryNotFoundException(),5=>new UnauthorizedAccessException(),
                _=>new IOException(new Win32Exception(error).Message)};
        }
        if(!GetFileInformationByHandle(h,out var info) || (info.Attributes&0x400)!=0 || ((info.Attributes&16)!=0)!=dir ||
            (!dir && info.Links!=1)) {h.Dispose();throw new IOException(Strings.Settings_Ocr_FolderLink);}
        return h;
    }
    internal void DirectoryLock(string path,bool create=false,bool writable=false)
    {
        var list=new Stack<string>();
        for(DirectoryInfo? d=new(Local(path));d!=null;d=d.Parent) list.Push(d.FullName);
        while(list.TryPop(out string? name))
        {
            var access=0x80u|(writable && Same(name,path)?6u:0);
            try {locks.Add(Open(name,access,3,3,true));}
            catch(Exception e) when(create && e is FileNotFoundException or DirectoryNotFoundException){
                Directory.CreateDirectory(name);
                locks.Add(Open(name,access,3,3,true));
            }
        }
    }
    internal static FileStream Read(string path)=>new(Open(path,0x80000000,1,3,false),FileAccess.Read);
    internal static FileStream Write(string path,bool existing=false)=>new(Open(path,0xc0000000,0,existing?4u:1u,false),FileAccess.ReadWrite);
    internal static bool Same(string a,string b)=>string.Equals(Path.TrimEndingDirectorySeparator(a),Path.TrimEndingDirectorySeparator(b),StringComparison.OrdinalIgnoreCase);
    internal static bool Inside(string path,string root)=>Same(path,root) || path.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    internal static string? Active(string root,string name=Marker)
    {
        using var dirs=new OcrFiles();
        try {
            dirs.DirectoryLock(root);
            using var marker=Read(Path.Combine(root,name));
            if(marker.Length>100) throw OcrCatalog.Bad();
            using var reader=new StreamReader(marker);
            string value=reader.ReadToEnd();
            if(!value.StartsWith(Signature,StringComparison.Ordinal) || !Guid.TryParseExact(value[Signature.Length..],"N",out var slot)) throw OcrCatalog.Bad();
            return Path.Combine(root,slot.ToString("N"));
        } catch(FileNotFoundException){return null;} catch(DirectoryNotFoundException){return null;}
    }
    internal static void Activate(string root,string slot)
    {
        using var dirs=new OcrFiles(); dirs.DirectoryLock(root);
        string tmp=Path.Combine(root,Guid.NewGuid().ToString("N")+".tmp");
        try {
            using(var file=Write(tmp)){file.Write(System.Text.Encoding.ASCII.GetBytes(Signature+Path.GetFileName(slot)));file.Flush(true);}
            _=Active(root);
            File.Move(tmp,Path.Combine(root,Marker),true);
        } finally {File.Delete(tmp);}
    }
    internal void Pin(string directory,OcrArchive archive,CancellationToken ct,bool exclusiveDirectory=false)
    {
        DirectoryLock(directory);
        if(exclusiveDirectory && Directory.EnumerateFileSystemEntries(directory).Any(p=>!archive.Files.Any(f=>Same(f.Name,Path.GetFileName(p)))))
            throw OcrCatalog.Bad();
        foreach(var member in archive.Files) {
            var file=Read(Path.Combine(directory,member.Name));locks.Add(file);
            OcrCatalog.Verify(file,member.Length,member.Hash,ct);
        }
    }
    internal static bool Valid(string directory,OcrArchive archive,CancellationToken ct,bool exclusive=false)
    {
        using var scope=new OcrFiles();
        try {scope.Pin(directory,archive,ct,exclusive);return true;}
        catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException) {return false;}
    }
    internal static long Clean(string directory,OcrArchive archive)
    {
        long freed=0;
        try {
            using(var dirs=new OcrFiles()){
                dirs.DirectoryLock(directory);
                foreach(var member in archive.Files) {
                    string path=Path.Combine(directory,member.Name);
                    try {long size;using(var file=Read(path))size=file.Length;File.Delete(path);freed+=size;}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
                }
            }
            Directory.Delete(directory,false);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException){}
        return freed;
    }
    public void Dispose(){for(int i=locks.Count-1;i>=0;i--)locks[i].Dispose();locks.Clear();}
}
