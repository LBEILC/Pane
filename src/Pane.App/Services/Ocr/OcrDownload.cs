using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Pane.Localization;

namespace Pane.Services.Ocr;

internal sealed class OcrDownload(HttpClient client,Func<OcrArchive,Uri[]> sources,bool loopback)
{
    static readonly HashSet<string> AssetHosts=new(StringComparer.OrdinalIgnoreCase){"release-assets.githubusercontent.com","objects.githubusercontent.com"};
    void Check(Uri uri,Uri source)
    {
        if(uri.UserInfo.Length==0 && (uri.Scheme=="https" && uri.IsDefaultPort &&
            (uri.Host==source.Host || AssetHosts.Contains(uri.Host)) ||
            loopback && uri.IsLoopback && uri.Scheme=="http" && uri.Authority==source.Authority)) return;
        throw OcrCatalog.Bad();
    }
    async Task<HttpResponseMessage> Get(Uri source,long offset,string? etag,CancellationToken ct)
    {
        Uri uri=source;
        for(int attempt=0;attempt<5;attempt++) {
            Check(uri,source);
            using var request=new HttpRequestMessage(HttpMethod.Get,uri);
            if(offset>0) {
                request.Headers.Range=new RangeHeaderValue(offset,null);
                if(EntityTagHeaderValue.TryParse(etag,out var tag) && !tag.IsWeak) request.Headers.IfRange=new(tag);
            }
            var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if((int)response.StatusCode is <300 or >=400) return response;
            using(response) {uri=new Uri(uri,response.Headers.Location??throw OcrCatalog.Bad());}
        }
        throw OcrCatalog.Bad();
    }
    internal async Task<string> Fetch(OcrArchive archive,string cache,Action<long> progress,CancellationToken ct)
    {
        using var dirs=new OcrFiles();
        dirs.DirectoryLock(cache,true,true);
        string part=Path.Combine(cache,archive.Name+"."+archive.Hash+".part"),stamp=part+".etag";
        Exception? last=null;
        foreach(var source in sources(archive)) {
            try {
                for(int attempt=0;attempt<2;attempt++) {
                    using var file=OcrFiles.Write(part,true);
                    long offset=file.Length;
                    string? tag=null;
                    if(File.Exists(stamp)) {
                        using var id=OcrFiles.Read(stamp);
                        if(id.Length<=4096) {
                            using var reader=new StreamReader(id);
                            if(reader.ReadLine()==source.AbsoluteUri) tag=reader.ReadLine();
                            else offset=0;
                        } else offset=0;
                    } else offset=0;
                    if(offset>archive.Length) offset=0;
                    using var response=await Get(source,offset,tag,ct).ConfigureAwait(false);
                    if(response.StatusCode==HttpStatusCode.RequestedRangeNotSatisfiable) {
                        if(offset==archive.Length && response.Content.Headers.ContentRange?.Length==offset) {
                            file.Position=0; OcrCatalog.Verify(file,archive.Length,archive.Hash,ct); return part;
                        }
                        file.SetLength(0); continue;
                    }
                    response.EnsureSuccessStatusCode();
                    if(response.StatusCode==HttpStatusCode.PartialContent) {
                        var range=response.Content.Headers.ContentRange;
                        if(range?.Unit!="bytes" || range.From!=offset || range.To!=archive.Length-1 || range.Length!=archive.Length ||
                            tag!=null && response.Headers.ETag?.ToString()!=tag) {file.SetLength(0);continue;}
                    } else if(response.StatusCode==HttpStatusCode.OK) offset=0;
                    else throw OcrCatalog.Bad();
                    if(response.Content.Headers.ContentLength is long declared && declared!=archive.Length-offset) throw OcrCatalog.Bad();
                    file.SetLength(offset);file.Position=offset;
                    using(var id=OcrFiles.Write(stamp,true)){
                        id.SetLength(0);
                        id.Write(System.Text.Encoding.UTF8.GetBytes(source.AbsoluteUri+"\n"+response.Headers.ETag?.ToString()));
                    }
                    using var input=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    byte[] buffer=new byte[65536];
                    using var idle=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    while(true) {
                        idle.CancelAfter(TimeSpan.FromSeconds(30));
                        int n=await input.ReadAsync(buffer,idle.Token).ConfigureAwait(false);
                        if(n==0)break;
                        if(file.Position+n>archive.Length) throw OcrCatalog.Bad();
                        await file.WriteAsync(buffer.AsMemory(0,n),ct).ConfigureAwait(false);progress(file.Position);
                    }
                    if(file.Length!=archive.Length) throw new EndOfStreamException();
                    file.Flush(true);file.Position=0;
                    OcrCatalog.Verify(file,archive.Length,archive.Hash,ct);
                    return part;
                }
                throw OcrCatalog.Bad();
            } catch(InvalidDataException e) {last=e;File.Delete(part);File.Delete(stamp);}
            catch(IOException e) when((e.HResult&0xffff) is 39 or 112){
                throw new IOException(string.Format(Strings.Settings_Ocr_ErrorNoSpace,$"{archive.Length>>20} MiB"),e);
            }
            catch(Exception e) when(e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested) {last=e;}
        }
        ct.ThrowIfCancellationRequested();
        if(last is InvalidDataException) throw last;
        throw new IOException(Strings.Settings_Ocr_ErrorNetwork,last);
    }
    internal static void Extract(OcrArchive archive,string path,string stage,CancellationToken ct)
    {
        using var dirs=new OcrFiles(); dirs.DirectoryLock(stage,true);
        using var file=OcrFiles.Read(path);
        OcrCatalog.Verify(file,archive.Length,archive.Hash,ct);file.Position=0;
        using var zip=new ZipArchive(file,ZipArchiveMode.Read);
        if(zip.Entries.Count!=archive.Files.Length) throw OcrCatalog.Bad();
        var remaining=archive.Files.ToDictionary(f=>f.Name,StringComparer.Ordinal);
        foreach(var entry in zip.Entries) {
            int unixType=(entry.ExternalAttributes>>16)&0xf000;
            if(!OcrCatalog.SafeName(entry.FullName) || !remaining.Remove(entry.FullName,out var member) ||
                entry.Length!=member.Length || unixType is not (0 or 0x8000) ||
                (entry.ExternalAttributes&((int)FileAttributes.ReparsePoint|16))!=0) throw OcrCatalog.Bad();
            using var input=entry.Open();
            using var output=OcrFiles.Write(Path.Combine(stage,member.Name));
            Copy(input,output,member,ct,null);
        }
    }
    internal static void Copy(Stream input,FileStream output,OcrMember member,CancellationToken ct,Action<int>? progress)
    {
        byte[] data=new byte[65536]; int n;
        while((n=input.Read(data))>0) {
            ct.ThrowIfCancellationRequested();
            if(output.Position+n>member.Length) throw OcrCatalog.Bad();
            output.Write(data,0,n);progress?.Invoke(n);
        }
        output.Flush(true);output.Position=0;
        OcrCatalog.Verify(output,member.Length,member.Hash,ct);
    }
}
