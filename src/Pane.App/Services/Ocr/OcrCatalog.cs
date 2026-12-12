using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Ocr;

internal sealed record OcrMember(string Name, long Length, string Hash);
internal sealed record OcrArchive(string Name,long Length,string Hash,long Expanded,Uri[] Urls,OcrMember[] Files);
internal sealed record OcrCatalog(string Version,OcrArchive Engine,OcrArchive Models,Version MinimumPane)
{
    internal static readonly OcrCatalog Product=Read();
    internal bool Compatible=>System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64 &&
        typeof(OcrCatalog).Assembly.GetName().Version>=MinimumPane;
    internal OcrPackInfo Info => new("cjk",OcrPackKind.Base,Version,"PP-OCRv6 small",["zh-Hans","zh-Hant","en","ja"],
        Engine.Length+Models.Length,Models.Expanded,Engine.Expanded);
    internal static OcrCatalog Read()
    {
        using var stream=typeof(OcrCatalog).Assembly.GetManifestResourceStream("Pane.Ocr.catalog.json")!;
        using var doc=JsonDocument.Parse(stream);
        var root=doc.RootElement;
        string version=root.GetProperty("version").GetString()!;
        if(!Regex.IsMatch(version,@"^[1-9]\d{3}\.(?:[1-9]|1[0-2])\.[1-9]\d*$",RegexOptions.CultureInvariant) ||
            root.GetProperty("abi").GetInt32()!=1 || root.GetProperty("architecture").GetString()!="x64" ||
            !System.Version.TryParse(root.GetProperty("minimumPane").GetString(),out var minimum)) throw Bad();
        return new(version,Archive("engine"),Archive("models"),minimum);
        OcrArchive Archive(string kind)
        {
            var item=root.GetProperty(kind);
            string Hash(JsonElement entry)
            {
                string hash=entry.GetProperty("hash").GetString()!;
                if(hash.Length!=64 || !hash.All(Uri.IsHexDigit)) throw Bad();
                return hash;
            }
            var files=item.GetProperty("files").EnumerateArray().Select(f=>new OcrMember(f.GetProperty("name").GetString()!,
                f.GetProperty("length").GetInt64(),Hash(f))).ToArray();
            var urls=item.GetProperty("urls").EnumerateArray().Select(u=>new Uri(u.GetString()!)).ToArray();
            long expanded=item.GetProperty("expanded").GetInt64(),length=item.GetProperty("length").GetInt64();
            if(files.Length is 0 or >32 || files.Any(f=>!SafeName(f.Name) || f.Length<=0 ||
                !(Path.GetExtension(f.Name).ToLowerInvariant() switch {
                    ".onnx"=>kind=="models", ".dll" or ".exe"=>kind=="engine", ".txt" or ".md"=>true,_=>false})) ||
                files.DistinctBy(f=>f.Name,StringComparer.OrdinalIgnoreCase).Count()!=files.Length ||
                expanded!=files.Sum(f=>f.Length) || expanded>128*1024*1024 || length is <=0 or >134217728 ||
                urls.Any(u=>u.Scheme!="https" || u.UserInfo.Length!=0) || urls.Length!=2) throw Bad();
            return new(item.GetProperty("name").GetString()!,length,Hash(item),expanded,urls,files);
        }
    }
    internal static bool SafeName(string name) => name.Length is >0 and <128 && name.All(c=>char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') &&
        !name.StartsWith('.') && !name.EndsWith('.') && !Regex.IsMatch(name,@"^(CON|NUL|PRN|AUX|COM[0-9]|LPT[0-9])(\.|$)",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    internal static InvalidDataException Bad()=>new(Strings.Settings_Ocr_ErrorVerify);
    internal static void Verify(Stream input,long length,string hash,CancellationToken ct)
    {
        if(input.Length!=length) throw Bad();
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] bytes=new byte[65536];
        int n;
        while((n=input.Read(bytes))>0) { ct.ThrowIfCancellationRequested(); digest.AppendData(bytes,0,n); }
        if(!Convert.ToHexString(digest.GetHashAndReset()).Equals(hash,StringComparison.OrdinalIgnoreCase)) throw Bad();
    }
}
