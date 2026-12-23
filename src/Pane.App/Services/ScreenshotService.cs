using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Pane.Settings;
using Windows.Graphics.Imaging;

namespace Pane.Services;

internal sealed partial class ScreenshotService : IScreenshotService, IDisposable
{
    readonly DispatcherQueue queue=DispatcherQueue.GetForCurrentThread();
    readonly string temporary;
    readonly Func<string> pictures;
    readonly bool bind;
    readonly Ocr.OcrModelManager models;
    public IOcrModelManager OcrModels=>models;
    readonly object cleanupGate=new();
    System.Threading.Timer? cleanup;
    readonly Native.Proc proc;
    readonly string className="PaneScreenshot"+Guid.NewGuid().ToString("N");
    nint window;
    Hotkey? captureKey, pinKey;
    // 4 留给倒计时 Esc，管理键的顺序与 ScreenshotHotkey.PinsToggle 起的枚举一致。
    const int FirstManagementId=5;
    readonly Hotkey?[] managementKeys=new Hotkey?[5];
    readonly string?[] managementProblems=new string?[5];
    public event EventHandler? RecordRequested;
    public event EventHandler? ExtractRequested;
    public event EventHandler? PinsToggleRequested;
    public event EventHandler? PinRestoreRequested;
    public event EventHandler? PinPassThroughOffRequested;
    readonly HashSet<Hosting.LivePinWindow> livePins=[];
    public ILivePin? OpenLivePin(nint window,ScreenRect source,ScreenRect at)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var pin=Hosting.LivePinWindow.Open(window,source,at);
        if(pin==null) return null;
        livePins.Add(pin);
        pin.Closed+=(_,_)=>livePins.Remove(pin);
        return pin;
    }
    void ReleaseManagementKeys()
    {
        for(int i=0;i<managementKeys.Length;i++) ReleaseKey(FirstManagementId+i,ref managementKeys[i]);
    }
    bool disposed, recording;
    ScreenshotSettings settings=new();
    internal Func<Hotkey,bool>? DuplicateLocalKey {get;init;}
    internal bool OverlayActive { get; set; }
    internal bool CaptureActive => OverlayActive || activeRecording!=null || activeLongShot!=null;
    public string? HotkeyProblem { get; private set; }
    public string? PinHotkeyProblem { get; private set; }
    public event EventHandler? PinRequested;
    public event EventHandler? PinInCapture;
    public event EventHandler? ProblemChanged;
    public event EventHandler<ScreenshotSource>? Requested;

    internal ScreenshotService(string directory,bool bind,Func<string>? pictures=null,SettingsStore? store=null)
    {
        temporary=Path.Combine(directory,"temp","screenshots");
        this.bind=bind;
        models=new(directory,AppContext.BaseDirectory,action=>queue.TryEnqueue(()=>action()),folder=>{
            var saved=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if(!queue.TryEnqueue(()=>{
                try {
                    if(store==null)throw new InvalidOperationException();
                    store.Update(s=>s with {Screenshot=s.Screenshot with {Ocr=s.Screenshot.OcrOptions with {ModelDirectory=folder}}});
                    saved.SetResult();
                } catch(Exception e){saved.SetException(e);}
            }))saved.SetCanceled();
            return saved.Task;
        },defaultDirectory:Hosting.RuntimeMode.Current.IsProduction && !Hosting.RuntimeMode.Current.IsPortable &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PANE_DATA_DIR")) &&
            Ocr.OcrFiles.Same(directory,SettingsStore.ProductionDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Pane","ocr-models"):null);
        this.pictures=pictures??(()=>Environment.GetFolderPath(Environment.SpecialFolder.MyPictures,Environment.SpecialFolderOption.DoNotVerify));
        proc=WindowProc;
        CleanTemporary();
    }

    internal void SetRecording(bool value)
    {
        if(recording==value) return;
        recording=value;
        if(value) { ReleaseKey(1, ref captureKey); ReleaseKey(2, ref pinKey); ReleaseKey(3, ref delayKey); ReleaseManagementKeys(); CancelDelayed(); }
        if(!value) Apply(settings);
    }
    public void Apply(ScreenshotSettings value)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var key=value.EffectiveHotkey;

        settings=value;
        models.Apply(value.OcrOptions);
        if (!bind || recording) return;
        if (window==0)
        {
            var wc=new Native.WndClass {size=(uint)Marshal.SizeOf<Native.WndClass>(),name=className,proc=proc,instance=Native.GetModuleHandleW(null)};
            if (Native.RegisterClassExW(ref wc)==0) throw new Win32Exception();
            window=Native.CreateWindowExW(0,className,"",0,0,0,0,0,-3,0,wc.instance,0);
            if (window==0) { Native.UnregisterClassW(className,wc.instance); throw new Win32Exception(); }
        }
        // 同时改键时先释放所有旧组合，允许不同动作互换热键。
        if (captureKey != key) ReleaseKey(1, ref captureKey);
        if (pinKey != value.PinHotkey) ReleaseKey(2, ref pinKey);
        if (delayKey != value.DelayHotkey) ReleaseKey(3, ref delayKey);
        Hotkey?[] requested=[value.PinsToggleHotkey,value.PinRestoreHotkey,value.PinPassThroughHotkey,value.RecordHotkey,value.ExtractHotkey];
        for(int i=0;i<requested.Length;i++)
            if(requested[i]!=managementKeys[i]) ReleaseKey(FirstManagementId+i,ref managementKeys[i]);
        string? captureProblem = RegisterKey(1, key, ref captureKey);
        string? pinProblem = RegisterKey(2, value.PinHotkey, ref pinKey);
        string? delayProblem = RegisterKey(3, value.DelayHotkey, ref delayKey);
        bool changed=false;
        for(int i=0;i<requested.Length;i++)
        {
            string? problem=RegisterKey(FirstManagementId+i,requested[i],ref managementKeys[i]);
            changed |= managementProblems[i]!=problem;
            managementProblems[i]=problem;
        }
        if (changed || captureProblem != HotkeyProblem || pinProblem != PinHotkeyProblem || delayProblem != delayHotkeyProblem)
        {
            HotkeyProblem = captureProblem;
            PinHotkeyProblem = pinProblem;
            delayHotkeyProblem = delayProblem;
            ProblemChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    void ReleaseKey(int id, ref Hotkey? bound)
    {
        if (bound == null) return;
        UnbindShortcut(window, id);
        bound = null;
    }
    string? RegisterKey(int id, Hotkey? key, ref Hotkey? bound)
    {
        if(key!=null && DuplicateLocalKey?.Invoke(key)==true){
            ReleaseKey(id,ref bound);
            return Pane.Localization.Strings.Settings_Hotkey_Duplicate;
        }
        if (key is null or { IsUnset: true } || HotkeyPolicy.IsMouse(key) || bound != null) return null;
        if (!HotkeyPolicy.Allows(key, HotkeyUse.GlobalRestricted)) return Pane.Localization.Strings.Settings_Hotkey_Invalid;
        if (!BindShortcut(window, id, HotkeyPolicy.RegistrationModifiers(key.Modifiers), key.VirtualKey))
            return string.Format(Pane.Localization.Strings.Settings_Hotkey_Occupied, Views.Controls.HotkeyBox.Text(key));
        bound = key;
        return null;
    }
    nint WindowProc(nint hwnd,uint msg,nuint w,nint l)
    {
        if (msg==0x312 && w==LongEscapeId && activeLongShot is {} shot) { shot.Cancel(); return 0; }
        if (msg==0x312 && (w==1 && captureKey!=null || w==2 && pinKey!=null || w==3 && delayKey!=null ||
            w>=FirstManagementId && w<(nuint)(FirstManagementId+managementKeys.Length) && managementKeys[(int)w-FirstManagementId]!=null))
        {
            DispatchHotkey((int)w);
            return 0;
        }
        if (msg==0x312 && w==4 && escapeBound) { CancelDelayed(); return 0; }
        if (msg==0x312 && w==RecordEscapeId) { activeRecording?.Escape(); return 0; }
        if (msg==0x7e || (msg==0x2b1 && w==7) || (msg==0x218 && w==4)) activeRecording?.Interrupt();
        if ((msg==0x218 && w is 4 or 7 or 18) || (msg==0x2B1 && w is 2 or 4 or 6 or 7)) CancelDelayed();
        return Native.DefWindowProcW(hwnd,msg,w,l);
    }
    internal void DispatchHotkey(int id)
    {
        if (disposed || recording) return;
        switch (id) {
            case 1 when activeLongShot is {} shot: shot.Finish(); break;
            case 1: Request(ScreenshotSource.Hotkey); break;
            case 2: (OverlayActive ? PinInCapture : PinRequested)?.Invoke(this,EventArgs.Empty); break;
            case 3 when countdownTimer!=null: CancelDelayed(); break;
            case 3: DelayRequested?.Invoke(this,EventArgs.Empty); break;
            case 5: PinsToggleRequested?.Invoke(this,EventArgs.Empty); break;
            case 6: PinRestoreRequested?.Invoke(this,EventArgs.Empty); break;
            case 7: PinPassThroughOffRequested?.Invoke(this,EventArgs.Empty); break;
            case 8: RecordRequested?.Invoke(this,EventArgs.Empty); break;
            case 9: ExtractRequested?.Invoke(this,EventArgs.Empty); break;
        }
    }
    public void Request(ScreenshotSource source)
    {
        if (!queue.HasThreadAccess) { queue.TryEnqueue(()=>Request(source)); return; }
        if (disposed || CaptureActive) return;
        if (countdownTimer!=null) EndCountdown(0);
        Requested?.Invoke(this,source);
    }
    public Task<PinContent?> ReadPinAsync(CancellationToken ct) => ScreenshotPinReader.ReadAsync(ct);
    public Task<PinContent?> ReadPinAsync(ClipEntry entry, CancellationToken ct) => ScreenshotPinReader.ReadAsync(entry, ct);
    public Task<IScreenshotFrame> FreezeAsync(CancellationToken ct)=>Task.Run<IScreenshotFrame>(()=>ScreenshotFrame.Freeze(ct),ct);
    public async Task CopyAsync(ScreenshotImage image,CancellationToken ct)
    {
        string path=await SaveTempAsync(image,ct);
        try { await Sta.Run(()=>{
            ct.ThrowIfCancellationRequested();
            if (NativeClip.PaneClipWrite(null,path,null,0,ClipboardWriteMode.Screenshot)!=1) throw new IOException("截图写入剪贴板失败");
            return true;
        }); } finally { File.Delete(path); CleanTemporary(); }
    }
    public Task<string> SaveAsync(ScreenshotImage image,string? folder,CancellationToken ct)
    {
        return Write(image,SaveFolder(folder),SaveStem(),ct);
    }
    string SaveFolder(string? folder)=>Path.GetFullPath(folder??settings.SaveFolder??Path.Combine(pictures(),"Pane 截图"));
    static string SaveStem()=>"Pane 截图 "+DateTime.Now.ToString("yyyy-MM-dd HHmmss",System.Globalization.CultureInfo.InvariantCulture);

    public async Task<string> SaveAnimationAsync(byte[] gif,string? folder,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string directory=SaveFolder(folder),stem=SaveStem();
        Directory.CreateDirectory(directory);
        string staging=Path.Combine(directory,Path.GetRandomFileName());
        var file=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            using(file) await file.WriteAsync(gif,ct);
            return FinishSave(staging,directory,stem,".gif",ct);
        }
        finally { File.Delete(staging); }
    }
    public async Task<string> SaveTempAsync(ScreenshotImage image,CancellationToken ct)
    {
        string path=await Write(image,temporary,Guid.NewGuid().ToString("N"),ct);
        CleanTemporary();
        return path;
    }
    void CleanTemporary()
    {
        lock(cleanupGate)
        {
            if(disposed) return;
            DateTime now=DateTime.UtcNow;
            DateTime? next=null;
            try
            {
                if(Directory.Exists(temporary))
                    foreach(var file in Directory.EnumerateFiles(temporary,"*.png"))
                    {
                        if(!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file),"N",out _)) continue;
                        var expiry=File.GetLastWriteTimeUtc(file).AddDays(1);
                        if(expiry<=now) File.Delete(file);
                        else if(next==null || expiry<next) next=expiry;
                    }
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) { next=now.AddMinutes(5); }
            if(next==null) { cleanup?.Dispose(); cleanup=null; return; }
            cleanup??=new System.Threading.Timer(_=>CleanTemporary());
            cleanup.Change(TimeSpan.FromMilliseconds(Math.Clamp((next.Value-now).TotalMilliseconds,1,86400000)),Timeout.InfiniteTimeSpan);
        }
    }
    static async Task<string> Write(ScreenshotImage image,string folder,string stem,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(image.Width<=0 || image.Height<=0 || image.Pixels.Length!=checked(image.Width*image.Height*4)) throw new ArgumentException(nameof(image));
        Directory.CreateDirectory(folder);
        string staging=Path.Combine(folder,Path.GetRandomFileName());
        var file=new FileStream(staging,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try
        {
            using(file)
            using(var stream=file.AsRandomAccessStream())
            {
                var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8,image.Alpha ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore,(uint)image.Width,(uint)image.Height,96,96,image.Pixels);
                await encoder.FlushAsync().AsTask(ct);
            }
            return FinishSave(staging,folder,stem,".png",ct);
        }
        finally { File.Delete(staging); }
    }
    static string FinishSave(string staging,string folder,string stem,string extension,CancellationToken ct)
    {
        for(int n=1;;n++)
        {
            ct.ThrowIfCancellationRequested();
            string path=Path.Combine(folder,(n==1 ? stem : $"{stem} ({n})")+extension);
            try { File.Move(staging,path); return path; }
            catch(IOException) when(File.Exists(path)) { }
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        lock(cleanupGate) { disposed=true; cleanup?.Dispose(); cleanup=null; }
        FinishRecordingOnShutdown();
        EndCountdown(-1);
        activeLongShot?.Dispose();
        processing.Cancel();
        models.Dispose();
        processing.Dispose();
        foreach(var pin in livePins.ToArray()) pin.Close();
        if (window==0) return;
        ReleaseManagementKeys();
        ReleaseKey(1, ref captureKey);
        ReleaseKey(2, ref pinKey);
        ReleaseKey(3, ref delayKey);
        Native.DestroyWindow(window);
        Native.UnregisterClassW(className,Native.GetModuleHandleW(null));
        window=0;
    }
}
