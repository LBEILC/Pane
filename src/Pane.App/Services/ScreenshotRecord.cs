using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Pane.Contracts;
using Pane.Settings;
using static Pane.Services.ScreenshotRecordNative;

namespace Pane.Services;

internal sealed partial class ScreenshotService
{
    const int RecordEscapeId=177;   // 5～9 是管理键（ScreenshotService.FirstManagementId 起），176 是长截图的 Esc
    static readonly Lazy<RecordSupport> formats=new(PaneRecordSupport);
    public RecordSupport RecordSupport => formats.Value.HasFlag(RecordSupport.Mp4)
        ? formats.Value | PaneRecordAudioSupport() : formats.Value;
    ScreenRecording? activeRecording;
    internal Func<RecordRequest,int,int,IRecordFrameSource>? OpenRecordSource { get; init; }
    internal TimeSpan? RecordLimitForTest { get; init; }
    internal Func<bool,IRecordAudioInput?> OpenRecordAudio { get; init; } = WasapiRecordInput.Open;

    public IScreenRecording? StartRecording(RecordRequest request)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(CaptureActive) return null;
        nint panel=PaneGlassPanelInput(request.Window);
        if(panel!=0) {
            if(!Native.GetWindowRect(panel,out var r)) throw new ArgumentException("录制窗口无效");
            request=request with { Window=panel, Area=new(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top) };
        }
        var area=new Bounds(request.Area);
        if(request.Area.Width<=0 || request.Area.Height<=0 || (long)request.Area.Width*request.Area.Height>int.MaxValue/4 ||
            (request.Window==0 || panel!=0 ? !OneMonitor(ref area) : !IsWindow(request.Window)))
            throw new ArgumentException("录制区域无效");
        bool gif=request.Options.Format==RecordFormat.Gif;
        if(!RecordSupport.HasFlag(gif?RecordSupport.Gif:RecordSupport.Mp4))
            throw new NotSupportedException("系统缺少录制所需的编码器");
        CancelDelayed();
        var session=new ScreenRecording(this,request,panel!=0);
        activeRecording=session;
        try { session.Begin(); return session; }
        catch { session.Dispose(); throw; }
    }

    static bool OneMonitor(ref Bounds area)
    {
        var monitor=MonitorFromRect(ref area,0);
        var info=new Hosting.GlassPanel.MonitorInfo {Size=Marshal.SizeOf<Hosting.GlassPanel.MonitorInfo>()};
        return monitor!=0 && Hosting.GlassPanel.GetMonitorInfoW(monitor,ref info) &&
            area.Left>=info.Monitor.Left && area.Top>=info.Monitor.Top && area.Right<=info.Monitor.Right && area.Bottom<=info.Monitor.Bottom;
    }

    void FinishRecordingOnShutdown()
    {
        if(activeRecording is not {} session) return;
        try { session.StopAsync(default).GetAwaiter().GetResult(); }
        catch(OperationCanceledException) { }
        catch(Exception e) { Trace.TraceError("录屏收尾失败（0x{0:X8}）",e.HResult); }
        finally { session.Dispose(); }
    }

    sealed class ScreenRecording : IScreenRecording
    {
        readonly ScreenshotService host;
        readonly RecordRequest request;
        readonly string folder, staging, stem, extension;
        readonly int width,height,fps;
        readonly bool gif;
        readonly bool followPanel;
        readonly RecordAudio? audio;
        readonly object gate=new();
        readonly Stopwatch clock=new(), countdown=new(), progressTick=new();
        readonly Stopwatch finalFrameWait=new();
        readonly ManualResetEventSlim wake=new();
        readonly DispatcherQueueTimer timer;
        readonly TimeSpan limit;
        Task<RecordingResult>? worker, stop;
        nint overlay, power;
        bool escape, notified, finishing, discard, committed, released;
        int epoch;
        ScreenRect observedArea;
        long bytes;
        RecordingProgress progress;
        public RecordingProgress Progress => progress;
        public event EventHandler<RecordingProgress>? Changed;
        public event EventHandler? CancelRequested;

        internal ScreenRecording(ScreenshotService host,RecordRequest request,bool followPanel)
        {
            this.host=host; this.request=request;
            this.followPanel=followPanel;
            gif=request.Options.Format==RecordFormat.Gif;
            if(!gif && (request.Options.SystemAudio || request.Options.Microphone))
                audio=new(request.Options,host.OpenRecordAudio,AudioUnavailable);
            var (edge,gifFps)=RecordSettings.GifSpec(request.Options.Gif);
            fps=gif?gifFps:request.Options.EffectiveFps;
            var a=request.Area;
            double scale=gif?Math.Min(1d,(double)edge/Math.Max(a.Width,a.Height)):1d;
            width=gif?Math.Max(1,(int)Math.Round(a.Width*scale)):a.Width&~1;
            height=gif?Math.Max(1,(int)Math.Round(a.Height*scale)):a.Height&~1;
            if(width<1 || height<1) throw new ArgumentException("录制区域太小");
            limit=host.RecordLimitForTest??(gif?RecordLimits.MaxGif:RecordLimits.MaxMp4);
            string DefaultFolder() {
                string videos=Environment.GetFolderPath(Environment.SpecialFolder.MyVideos,Environment.SpecialFolderOption.DoNotVerify);
                if(string.IsNullOrEmpty(videos)) throw new DirectoryNotFoundException("找不到系统视频文件夹");
                return Path.Combine(videos,"Pane 录屏");
            }
            folder=Path.GetFullPath(request.Options.Folder??DefaultFolder());
            Directory.CreateDirectory(folder);
            extension=gif?".gif":".mp4";
            stem="Pane 录屏 "+DateTime.Now.ToString("yyyy-MM-dd HHmmss",System.Globalization.CultureInfo.InvariantCulture);
            staging=Path.Combine(folder,"."+Guid.NewGuid().ToString("N")+".tmp"+extension);
            observedArea=a;
            progress=new(request.Countdown>0?RecordingStatus.Countdown:RecordingStatus.Recording,request.Countdown,TimeSpan.Zero,0,a);
            timer=host.queue.CreateTimer();
            timer.Interval=TimeSpan.FromMilliseconds(request.Options.ShowInput?25:50);
            timer.Tick+=Tick;
        }

        internal void Begin()
        {
            uint Color(string name) {
                var c=(Windows.UI.Color)Microsoft.UI.Xaml.Application.Current.Resources[name];
                return (uint)(c.R<<16|c.G<<8|c.B);
            }
            Marshal.ThrowExceptionForHR(PaneRecordOverlayOpen(request.Options.ShowInput?1:0,Color("PaneAccentColor"),Color("PaneDangerColor"),out overlay));
            Paint();
            if(host.window!=0) {
                notified=WTSRegisterSessionNotification(host.window,0);
                power=RegisterSuspendResumeNotification(host.window,0);
            }
            if(request.Countdown>0) {
                if(host.bind) {
                    escape=host.BindShortcut(host.window,RecordEscapeId,0x4000,0x1b);
                    if(!escape) throw new InvalidOperationException("倒计时取消键已被占用");
                }
                countdown.Start();
            } else StartWorker();
            timer.Start();
        }
        void Paint() => Marshal.ThrowExceptionForHR(PaneRecordOverlayState(overlay,new(progress.Area),progress.Status));
        void UnbindEscape()
        {
            if(escape) host.UnbindShortcut(host.window,RecordEscapeId);
            escape=false;
        }
        void StartWorker()
        {
            UnbindEscape();
            progress=progress with {Status=RecordingStatus.Recording,Countdown=0};
            Paint();
            audio?.Resume(clock.Elapsed);
            clock.Start();progressTick.Start();
            worker=Task.Factory.StartNew(Run,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }
        void Tick(DispatcherQueueTimer sender,object args)
        {
            try {
                if(PaneRecordDisplayChanged(overlay)!=0) {Interrupt();return;}
                if(progress.Status==RecordingStatus.Countdown) {
                    int left=Math.Max(0,request.Countdown-(int)countdown.Elapsed.TotalSeconds);
                    if(left==progress.Countdown) return;
                    if(left==0) StartWorker(); else progress=progress with {Countdown=left};
                } else {
                    if(request.Options.ShowInput && progress.Status==RecordingStatus.Recording) {
                        uint combo=PaneRecordCombo(overlay);
                        var keys=combo==0?null:string.Join('\t',Views.Controls.HotkeyBox.Names(new Hotkey((KeyModifiers)(combo>>16),(ushort)combo)));
                        Marshal.ThrowExceptionForHR(PaneRecordAnimate(overlay,keys));
                    }
                    if(progressTick.ElapsedMilliseconds<250) return;
                    progressTick.Restart();
                    lock(gate) progress=progress with {Elapsed=clock.Elapsed,Area=observedArea,Bytes=bytes};
                    Paint();
                }
                Changed?.Invoke(this,progress);
            } catch { Interrupt(); }
        }
        internal void Escape()
        {
            if(progress.Status==RecordingStatus.Countdown) CancelRequested?.Invoke(this,EventArgs.Empty);
        }
        internal void Interrupt()
        {
            if(progress.Status==RecordingStatus.Countdown) {Escape();return;}
            End(RecordingNote.Interrupted);
        }
        void End(RecordingNote note)
        {
            if(progress.Status is not (RecordingStatus.Recording or RecordingStatus.Paused)) return;
            lock(gate) {clock.Stop();progress=progress with {Status=RecordingStatus.Ending,Elapsed=clock.Elapsed,Note=note};}
            timer.Stop();Paint();Changed?.Invoke(this,progress);
        }
        public void Pause() => SetPaused(true);
        public void Resume() => SetPaused(false);
        void AudioUnavailable(RecordingNote note) => host.queue.TryEnqueue(()=>{
            if(!released) Changed?.Invoke(this,progress with {Note=note});
        });
        void SetPaused(bool pause)
        {
            if(progress.Status!=(pause?RecordingStatus.Recording:RecordingStatus.Paused)) return;
            lock(gate) {
                if(pause) {clock.Stop();audio?.Pause(clock.Elapsed);}
                else {audio?.Resume(clock.Elapsed);clock.Start();}
                ++epoch;
                progress=progress with {Status=pause?RecordingStatus.Paused:RecordingStatus.Recording,Elapsed=clock.Elapsed};
                wake.Set();
            }
            Paint();Changed?.Invoke(this,progress);
        }
        public Task<RecordingResult> StopAsync(CancellationToken ct)
        {
            if(stop!=null) return stop;
            ct.ThrowIfCancellationRequested();
            if(released) return stop=worker??Task.FromCanceled<RecordingResult>(new CancellationToken(true));
            timer.Stop();UnbindEscape();
            lock(gate) {
                clock.Stop();finishing=true;
                finalFrameWait.Start();
                progress=progress with {Status=worker==null?RecordingStatus.Cancelled:RecordingStatus.Saving,Elapsed=clock.Elapsed};
                wake.Set();
            }
            if(overlay!=0) Paint();
            stop=worker??Task.FromCanceled<RecordingResult>(new CancellationToken(true));
            Changed?.Invoke(this,progress);
            if(worker==null) Release();
            return stop;
        }

        RecordingResult Run()
        {
            nint encoder=0;
            IRecordFrameSource? capture=null;
            byte[] current=new byte[checked(width*height*4)], previous=new byte[current.Length];
            // 显示器帧已经包含输入提示，只有独立窗口表面需要手动叠加。
            byte[]? composite=request.Window!=0 && !followPanel && request.Options.ShowInput?new byte[current.Length]:null;
            ScreenshotImage? poster=null;
            long stamp=0;
            bool haveSource=false;
            ulong echoRevision=0;
            int renderedEpoch=-1;
            var area=new Bounds(request.Area);
            var diskCheck=Stopwatch.StartNew();
            RecordingNote note=RecordingNote.None;
            int apartment=RoInitialize(1);
            try {
                Marshal.ThrowExceptionForHR(apartment);
                audio?.Open();
                Marshal.ThrowExceptionForHR(PaneRecordEncoderOpen(staging,gif,width,height,fps,audio!=null,out encoder));
                capture=host.OpenRecordSource?.Invoke(request,width,height)??new RecordFrameSource(request,width,height,followPanel);
                while(true) {
                    int version;
                    TimeSpan elapsed;
                    bool running;
                    lock(gate) {
                        if(discard || (finishing && (poster!=null || finalFrameWait.ElapsedMilliseconds>2000))) break;
                        elapsed=clock.Elapsed; version=epoch; running=clock.IsRunning || finishing;
                        wake.Reset();
                    }
                    if(elapsed>=limit) {note=RecordingNote.LimitReached;break;}
                    if(diskCheck.ElapsedMilliseconds>=250 || poster==null) {
                        diskCheck.Restart();
                        if(!GetDiskFreeSpaceExW(folder,out var free,out _,out _)) throw new IOException("无法查询录制磁盘的剩余空间");
                        if(free<RecordLimits.MinFreeBytes) {note=RecordingNote.DiskLow;break;}
                        lock(gate) bytes=new FileInfo(staging).Length;
                    }
                    var tick=Stopwatch.GetTimestamp();
                    PumpAudio(encoder,false);
                    int hr=capture.Read(current,ref area);
                    if(hr<0) {
                        note=hr==unchecked((int)0x80070578)?RecordingNote.SourceClosed:RecordingNote.Interrupted;
                        if(poster==null) Marshal.ThrowExceptionForHR(hr);
                        break;
                    }
                    if(hr==0) haveSource=true;
                    lock(gate) observedArea=area.Area;
                    if(!haveSource && elapsed.TotalSeconds>5) throw new IOException("未收到录制画面");
                    ulong revision=composite==null?0:PaneRecordEchoRevision(overlay);
                    // 有声音的静止画面每秒交给容器一次，限制等待视频样本的音频缓存。
                    bool refresh=audio!=null && elapsed.Ticks-stamp>=TimeSpan.TicksPerSecond;
                    if(running && haveSource && (refresh || hr==0 || revision!=echoRevision || version!=renderedEpoch || poster==null)) {
                        echoRevision=revision;
                        renderedEpoch=version;
                        var pixels=current;
                        if(composite!=null) {
                            current.CopyTo(composite,0);
                            PaneRecordBlend(overlay,composite,width,height,area);
                            pixels=composite;
                        }
                        bool changed=refresh || poster==null || !pixels.AsSpan().SequenceEqual(previous);
                        lock(gate) changed &= !discard && ((version==epoch && clock.IsRunning && !finishing) || (finishing && poster==null));
                        if(changed) {
                            long next=poster==null?0:Math.Max(stamp+1,elapsed.Ticks);
                            if(poster!=null) Write(encoder,previous,stamp,next);
                            else poster=Poster(pixels,width,height);
                            pixels.CopyTo(previous,0); stamp=next;
                        }
                    }
                    wake.Wait(TimeSpan.FromMilliseconds(Math.Max(1,(running?1000d/fps:250)-Stopwatch.GetElapsedTime(tick).TotalMilliseconds)));
                }
                capture.Dispose();capture=null;
                if(note!=RecordingNote.None) {
                    lock(gate) clock.Stop();
                    PumpAudio(encoder,true);
                    audio?.Dispose();
                    host.queue.TryEnqueue(()=>End(note));
                    lock(gate) {if(!finishing && !discard) wake.Reset();}
                    wake.Wait();
                }
                TimeSpan duration;
                lock(gate) {
                    if(discard) throw new OperationCanceledException();
                    duration=clock.Elapsed>limit?limit:clock.Elapsed;
                    if(progress.Note!=RecordingNote.None) note=progress.Note;
                }
                if(poster==null) throw new IOException("没有可保存的录制帧");
                Write(encoder,previous,stamp,Math.Max(stamp+1,duration.Ticks));
                PumpAudio(encoder,true);
                audio?.Dispose();
                Marshal.ThrowExceptionForHR(PaneRecordFinalize(encoder));
                PaneRecordEncoderClose(encoder);encoder=0;
                RecordingResult result;
                lock(gate) {
                    if(discard) throw new OperationCanceledException();
                    long length=new FileInfo(staging).Length;
                    string path=FinishSave(staging,folder,stem,extension,default);
                    committed=true;
                    result=new(path,request.Options.Format,duration,length,width,height,poster,note==RecordingNote.Interrupted);
                }
                host.queue.TryEnqueue(()=>Completed(RecordingStatus.Saved,result.Bytes));
                return result;
            } catch(Exception e) {
                host.queue.TryEnqueue(()=>{
                    if(released) return;
                    if(stop==null && !discard) End(RecordingNote.Interrupted);
                    Completed(e is OperationCanceledException?RecordingStatus.Cancelled:RecordingStatus.Failed,bytes);
                });
                throw;
            } finally {
                audio?.Dispose();
                capture?.Dispose();
                if(encoder!=0) PaneRecordEncoderClose(encoder);
                if(apartment>=0) RoUninitialize();
                if(File.Exists(staging)) File.Delete(staging);
            }
        }
        void PumpAudio(nint encoder,bool final)
        {
            if(audio==null) return;
            audio.Collect();
            bool last;
            do {
                long origin,end;
                lock(gate) {
                    var elapsed=clock.Elapsed;
                    if(!audio.NextSpan(elapsed<limit?elapsed:limit,final,out origin,out end,out last)) return;
                }
                audio.Write(encoder,origin,end);
            } while(!last);
        }
        static void Write(nint encoder,byte[] frame,long start,long end) =>
            Marshal.ThrowExceptionForHR(PaneRecordWrite(encoder,frame,start,end-start));
        static ScreenshotImage Poster(byte[] frame,int w,int h)
        {
            int pw=Math.Min(560,w),ph=Math.Max(1,(int)((long)h*pw/w));
            var pixels=new byte[checked(pw*ph*4)];
            for(int y=0;y<ph;y++)
                for(int x=0;x<pw;x++)
                {
                    int target=(y*pw+x)*4;
                    Buffer.BlockCopy(frame,((int)((long)y*h/ph)*w+(int)((long)x*w/pw))*4,pixels,target,4);
                    pixels[target+3]=255;
                }
            return new(pw,ph,pixels);
        }
        void Completed(RecordingStatus status,long length)
        {
            if(released) return;
            progress=progress with {Status=status,Bytes=length};
            Release();Changed?.Invoke(this,progress);
        }
        void Release()
        {
            if(released) return;
            released=true;
            timer.Stop();timer.Tick-=Tick;UnbindEscape();
            if(notified) WTSUnRegisterSessionNotification(host.window);
            if(power!=0) UnregisterSuspendResumeNotification(power);
            if(overlay!=0) {PaneRecordOverlayClose(overlay);overlay=0;}
            if(host.activeRecording==this)host.activeRecording=null;
            wake.Dispose();
        }
        public void Dispose()
        {
            if(released) return;
            lock(gate) {discard=!committed;finishing=true;clock.Stop();wake.Set();}
            if(overlay!=0) PaneRecordOverlayState(overlay,new(progress.Area),RecordingStatus.Cancelled);
            try { worker?.GetAwaiter().GetResult(); }
            catch when(discard || worker?.IsCompleted==true) { }
            var status=worker?.IsFaulted==true && stop!=null?RecordingStatus.Failed:
                committed?RecordingStatus.Saved:RecordingStatus.Cancelled;
            progress=progress with {Status=status};
            Release();
        }
    }
}
