using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pane.Contracts;
using Pane.Settings;

namespace Pane.Services.Ocr;

internal sealed class OcrHost(TimeSpan idle,TimeSpan timeout) : IDisposable
{
    readonly object sync=new();
    Process? process;
    SafeFileHandle? job;
    OcrFiles? pins;
    Timer? timer;
    long expires;
    uint sequence;
    bool disposed;
    [DllImport("kernel32",SetLastError=true)] static extern SafeFileHandle CreateJobObjectW(nint security,nint name);
    [DllImport("kernel32",SetLastError=true)] static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);
    [DllImport("kernel32",SetLastError=true)] static extern bool SetInformationJobObject(SafeFileHandle job,int type,ref JobLimits limits,int size);
    [StructLayout(LayoutKind.Sequential)] struct JobLimits {
        internal long ProcessTime,JobTime;
        internal uint Flags;
        internal nuint MinWorkingSet,MaxWorkingSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority,Scheduling;
        internal ulong Reads,Writes,Other,ReadBytes,WriteBytes,OtherBytes;
        internal nuint ProcessMemory,JobMemory,PeakProcess,PeakJob;
    }
    internal int? ProcessId {get {lock(sync)return process?.Id;}}
    void Start(string engine,string models,OcrCatalog catalog,CancellationToken ct)
    {
        pins=new();
        pins.Pin(engine,catalog.Engine,ct,true);pins.Pin(models,catalog.Models,ct);
        job=CreateJobObjectW(0,0);
        var limits=new JobLimits {Flags=0x2000|0x8,ActiveProcesses=1};
        if(job.IsInvalid || !SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<JobLimits>())) throw new Win32Exception();
        var info=new ProcessStartInfo(Path.Combine(engine,"Pane.OcrHost.exe")){
            WorkingDirectory=Environment.SystemDirectory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        info.Environment.Clear();
        info.Environment["SystemRoot"]=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["PATH"]=Environment.SystemDirectory;
        info.ArgumentList.Add(models);
        process=Process.Start(info)??throw new IOException();
        if(!AssignProcessToJobObject(job,process.SafeHandle)) throw new Win32Exception();
        using var handshake=new BinaryWriter(process.StandardInput.BaseStream,Encoding.UTF8,true);
        handshake.Write(0x3152434f);handshake.Flush();
    }
    internal async Task<OcrRecognitionResult> Read(ScreenshotImage image,string engine,string models,OcrCatalog catalog,CancellationToken ct)
    {
        if(image.Width is <=0 or >32768 || image.Height is <=0 or >32768 || image.Pixels.Length>128*1024*1024 ||
            (long)image.Width*image.Height*4!=image.Pixels.Length) throw new InvalidDataException();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try {
            Process child;
            uint id;
            lock(sync) {
                ObjectDisposedException.ThrowIf(disposed,this);
                expires=0;timer?.Change(Timeout.Infinite,Timeout.Infinite);
                if(process?.HasExited==true) StopCore();
                if(process==null) Start(engine,models,catalog,deadline.Token);
                child=process!;id=++sequence;if(id==0)id=++sequence;
            }
            // 匿名管道的同步读写在部分 Windows 版本不响应令牌，关闭 Job 保证读写返回。
            using var reg=deadline.Token.Register(()=>{lock(sync) if(process==child) job?.Dispose();});
            var result=await Task.Run(()=>{
                using var writer=new BinaryWriter(child.StandardInput.BaseStream,Encoding.UTF8,true);
                writer.Write(0x3152434f);writer.Write(id);writer.Write(image.Width);writer.Write(image.Height);
                writer.Write(image.Pixels.Length);writer.Write(image.Pixels);writer.Flush();
                using var input=new BinaryReader(child.StandardOutput.BaseStream,Encoding.UTF8,true);
                if(input.ReadInt32()!=0x3152434f || input.ReadUInt32()!=id) throw new InvalidDataException();
                int count=input.ReadInt32(),total=0;
                if(count is <0 or >2048) throw new InvalidDataException();
                var lines=new List<OcrTextLine>(count);
                for(int i=0;i<count;i++) {
                    int x=input.ReadInt32(),y=input.ReadInt32(),r=input.ReadInt32(),b=input.ReadInt32();
                    float confidence=input.ReadSingle();int size=input.ReadInt32();
                    if(size is <1 or >65536 || (total+=size)>4*1024*1024 || x<0 || y<0 || r>image.Width || b>image.Height ||
                        r<=x || b<=y || !float.IsFinite(confidence) || confidence is <0 or >1.001f) throw new InvalidDataException();
                    byte[] bytes=new byte[size];input.BaseStream.ReadExactly(bytes);
                    lines.Add(new(new UTF8Encoding(false,true).GetString(bytes),new(x,y,r-x,b-y),Math.Min(confidence,1)));
                }
                string text=string.Join('\n',lines.Select(l=>l.Text));
                return new OcrRecognitionResult(string.IsNullOrWhiteSpace(text)?OcrOutcome.NoText:OcrOutcome.Text,text,OcrEngineKind.Offline,lines,catalog.Version);
            }).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            lock(sync) if(process==child) {
                expires=Environment.TickCount64+(long)idle.TotalMilliseconds;
                timer??=new Timer(_=>{
                    lock(sync) if(expires!=0) {
                        long remaining=expires-Environment.TickCount64;
                        if(remaining<=0)StopCore();else timer?.Change(remaining,Timeout.Infinite);
                    }
                });
                timer.Change(idle,Timeout.InfiniteTimeSpan);
            }
            return result;
        } catch {Stop();ct.ThrowIfCancellationRequested();if(deadline.IsCancellationRequested)throw new TimeoutException();throw;}
    }
    void StopCore()
    {
        expires=0;timer?.Dispose();timer=null;
        job?.Dispose();job=null;
        if(process!=null) {
            try {if(!process.HasExited) process.Kill();process.WaitForExit();}
            catch(InvalidOperationException){}
            finally {process.Dispose();process=null;}
        }
        pins?.Dispose();pins=null;
    }
    internal void Stop(){lock(sync)StopCore();}
    public void Dispose(){lock(sync){disposed=true;StopCore();}}
}
