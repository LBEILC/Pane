using Pane.Localization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Pane.Contracts;
using Pane.Settings;
using Gestures = Pane.Gestures;
namespace Pane.Services;

// 014 在 WM_CLIPBOARDUPDATE 中传入序列号调用 TryConsume(sequence)。
// 活动事务忽略接下来的 N 次；完成后保留精确序列号，覆盖延后派送的通知。
public static class ClipboardHistorySuppression
{
    static int remaining;
    static readonly object sync=new();
    static readonly HashSet<uint> sequences=[];
    public static void IgnoreSequence(uint sequence){lock(sync){if(sequences.Count>=128)sequences.Clear();sequences.Add(sequence);}}
    public static bool TryConsume(uint sequence){lock(sync){if(sequences.Remove(sequence))return true;}return TryConsume();}
    public static void IgnoreNext(int count)=>Interlocked.Add(ref remaining,count);
    public static bool TryConsume(){while(true){int n=Volatile.Read(ref remaining);if(n==0)return false;if(Interlocked.CompareExchange(ref remaining,n-1,n)==n)return true;}}
    public static void CancelPending()=>Interlocked.Exchange(ref remaining,0);
}
internal interface ISelectionPlatform
{
    string? Program(nint window)=>null;
    string Target(nint window)=>"fixture";
    string Diagnostics=>"";
    nint Foreground {get;}
    SelectionResult Direct(nint window);
    object Snapshot();
    uint Sequence {get;}
    void Copy(nint window);
    string? ReadText();
    void Restore(object snapshot);
    void Release(object snapshot);
}
internal sealed class SelectionReader(ISelectionPlatform platform,Func<bool> fallback,SelectionLog? log=null,FileSelection? files=null,Func<nint,FileDialogInfo?>? readDialog=null) : ISelectionReader
{
    readonly SemaphoreSlim gate=new(1);
    readonly SelectionLog? logger=log??(platform is WindowsSelectionPlatform?new SelectionLog(Pane.Hosting.RuntimeMode.Current.DataDirectory):null);
    public async Task<SelectionResult> ReadAsync(CancellationToken cancellationToken)
    {
        nint window=platform.Foreground;
        string? program=platform.Program(window);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(600);
        try {
            if(!await gate.WaitAsync(0,deadline.Token)){logger?.Write($"target={platform.Target(window)} gate=busy result=Timeout length=0 totalMs=0");return new(null,window,SelectionFailure.Timeout){Program=program};}
            var token=deadline.Token;var work=Sta.Run(()=>{try{return Read(window,token);}finally{gate.Release();}});
            return (await work.WaitAsync(deadline.Token)) with { Program=program };
        }catch(OperationCanceledException){cancellationToken.ThrowIfCancellationRequested();return new(null,window,SelectionFailure.Timeout){Program=program};}
    }
    SelectionResult Read(nint window,CancellationToken token)
    {
        var trace=new StringBuilder("target="+platform.Target(window));var total=Stopwatch.StartNew();var step=Stopwatch.StartNew();
        SelectionFailure final=SelectionFailure.Timeout;int length=0;
        T Measure<T>(string name,Func<T> action){step.Restart();try{return action();}finally{trace.Append($" {name}Ms={step.Elapsed.TotalMilliseconds:F2}");if(name is "uia" or "snapshot" or "restore")trace.Append(' ').Append(platform.Diagnostics);}}
        SelectionResult Finish(SelectionResult value){final=value.Failure;length=value.Text?.Length??0;return value;}
        try{
        var selected=files?.Read(window,true);token.ThrowIfCancellationRequested();if(selected is {Count:>0})return Finish(new(null,window,SelectionFailure.None){Files=selected});
        var dialog=readDialog?.Invoke(window);token.ThrowIfCancellationRequested();
        if(dialog!=null){
            if(platform.Foreground!=window)return Finish(new(null,window,SelectionFailure.Timeout));
            return Finish(new(null,window,SelectionFailure.None){Dialog=dialog});
        }
        var result=Measure("uia",()=>platform.Direct(window));trace.Append($" uia={result.Failure}");token.ThrowIfCancellationRequested();
        if(result.Failure is SelectionFailure.None or SelectionFailure.Elevated or SelectionFailure.Timeout||!fallback())return Finish(result);
        object? saved=null;bool copying=false;uint before=platform.Sequence;
        try {
            try{saved=Measure("snapshot",platform.Snapshot);}catch(Exception e) when(e is InvalidOperationException or ExternalException){return Finish(new(null,window,SelectionFailure.ClipboardUnavailable));}token.ThrowIfCancellationRequested();
            if(platform.Sequence!=before||platform.Foreground!=window)return new(null,window,SelectionFailure.Timeout);
            ClipboardHistorySuppression.IgnoreNext(2);copying=true;Measure("copy",()=>{platform.Copy(window);return true;});
            step.Restart();
            long end=Environment.TickCount64+250;
            while(platform.Sequence==before&&Environment.TickCount64<end){token.ThrowIfCancellationRequested();Thread.Sleep(5);}
            trace.Append($" waitMs={step.Elapsed.TotalMilliseconds:F2} sequenceChanged={platform.Sequence!=before}");token.ThrowIfCancellationRequested();
            if(platform.Sequence==before)return new(null,window,SelectionFailure.Timeout);
            string? text=Measure("text",platform.ReadText);return Finish(new(text,window,string.IsNullOrEmpty(text)?SelectionFailure.Empty:SelectionFailure.None));
        }catch(OperationCanceledException){throw;}
        catch(Exception e) when(e is InvalidOperationException or ExternalException){return Finish(new(null,window,SelectionFailure.Unsupported));}
        finally{
            try{if(saved!=null){if(copying){if(platform.Sequence!=before)ClipboardHistorySuppression.IgnoreSequence(platform.Sequence);Measure("restore",()=>{platform.Restore(saved);return true;});ClipboardHistorySuppression.IgnoreSequence(platform.Sequence);}else platform.Release(saved);}}
            finally{ClipboardHistorySuppression.CancelPending();}
        }
        }catch(OperationCanceledException){final=SelectionFailure.Timeout;throw;}
        catch(Exception e) when(e is InvalidOperationException or ExternalException){trace.Append(" restoreFailed=True");return Finish(new(null,window,SelectionFailure.Unsupported));}
        catch{final=SelectionFailure.Unsupported;trace.Append(" exception=True");throw;}
        finally{logger?.Write($"{trace} result={final} length={length} totalMs={total.Elapsed.TotalMilliseconds:F2}");}
    }
}
internal static class Sta
{
    public static Task<T> Run<T>(Func<T> action){var source=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);var thread=new Thread(()=>{int hr=SelectionNative.OleInitialize(0);try{source.SetResult(action());}catch(Exception e){source.SetException(e);}finally{if(hr>=0)SelectionNative.OleUninitialize();}}){IsBackground=true,Name="Pane 选区"};thread.SetApartmentState(ApartmentState.STA);thread.Start();return source.Task;} // 不翻译：线程名称
}
internal sealed class WindowsSelectionPlatform : ISelectionPlatform
{
    public string? Program(nint window) => Gestures.WindowTargets.Describe(window, default, default).ExePath is { Length: > 0 } path ? path : null;
    public string Diagnostics=>Marshal.PtrToStringUni(SelectionNative.PaneSelectionDiagnostics())??"";
    public string Target(nint window){var cls=new StringBuilder(256);SelectionNative.GetClassName(window,cls,cls.Capacity);SelectionNative.GetWindowThreadProcessId(window,out uint pid);string name="unknown";try{using var p=Process.GetProcessById((int)pid);name=p.ProcessName+".exe";}catch(ArgumentException){}catch(System.ComponentModel.Win32Exception){}return name+" class="+cls;}
    public nint Foreground=>SelectionNative.GetForegroundWindow();
    public SelectionResult Direct(nint window){int code=SelectionNative.PaneSelectionDirectAlloc(window,out nint text);try{return new(code==0?Marshal.PtrToStringUni(text):null,window,(SelectionFailure)code);}finally{Marshal.FreeCoTaskMem(text);}}
    public object Snapshot(){nint data=SelectionNative.PaneClipboardSnapshot();if(data==0)throw new InvalidOperationException("无法完整保存剪贴板");return data;} // 不翻译：内部异常
    public uint Sequence=>SelectionNative.GetClipboardSequenceNumber();
    public void Copy(nint window){if(Foreground!=window)throw new InvalidOperationException("前台窗口已变化");SelectionNative.Chord(0x43);} // 不翻译：内部异常
    public string? ReadText(){int code=SelectionNative.PaneClipboardTextAlloc(out nint text);try{return code!=0?Marshal.PtrToStringUni(text):null;}finally{Marshal.FreeCoTaskMem(text);}}
    public void Release(object snapshot)=>SelectionNative.PaneClipboardRelease((nint)snapshot);
    public void Restore(object snapshot){if(SelectionNative.PaneClipboardRestore((nint)snapshot)==0)throw new InvalidOperationException("剪贴板恢复失败");} // 不翻译：内部异常
}
internal sealed class SelectionActions(Action<string,Clipboard.ClipboardWriteMode>? write=null,Func<Clipboard.IPastePlatform>? paste=null,
    Func<string, Clipboard.ClipboardWriteMode, bool>? writeFiles=null) : ISelectionActions
{
    public Task SendKeysAsync(IReadOnlyList<Hotkey> keys, nint window, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count is < 1 or > SuperCustomAction.MaxKeys || keys.Any(k => k is null || k.VirtualKey is 0 or > 255))
            throw new ArgumentException(null, nameof(keys));
        var command = new Gestures.HotkeyCommand(keys.Select(k =>
            new Gestures.KeyChord((Gestures.KeyModifiers)k.Modifiers, k.VirtualKey)).ToArray());
        var platform = paste?.Invoke() ?? new Clipboard.WindowsPastePlatform();
        var handle = window != 0 && platform.Exists(window) ? window : platform.Foreground;
        var target = Gestures.WindowTargets.Describe(handle, default, default);
        return Task.Run(() =>
        {
            if (platform.Higher(handle) == true) throw new InvalidOperationException(Strings.SuperPanel_KeysElevated);
            using var executor = new Gestures.CommandExecutor(new Gestures.WindowsSystem(() => { }));
            executor.Execute(command, target);
        }, cancellationToken);
    }

    public async Task OpenCustomAsync(SuperCustomAction action, SuperActionContext context, CancellationToken cancellationToken)
    {
        using var script = await Sta.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = SuperOpenTarget.Prepare(action, context);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var process = Process.Start(start);
                if (!start.UseShellExecute) return process; // 只有脚本由指定解释器运行，需要读取退出码。
                process?.Dispose();
                return null;
            }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 2 or 3)
            { throw new FileNotFoundException(Strings.SuperPanel_OpenTargetMissing, e); }
        });
        if (script != null)
        {
            await script.WaitForExitAsync(cancellationToken);
            if (script.ExitCode != 0) throw new InvalidOperationException(string.Format(Strings.SuperPanel_ScriptExit, script.ExitCode));
        }
    }
    public Task SearchWebAsync(string text,CancellationToken token){token.ThrowIfCancellationRequested();Process.Start(new ProcessStartInfo("https://www.bing.com/search?q="+Uri.EscapeDataString(text)){UseShellExecute=true})?.Dispose();return Task.CompletedTask;}
    public Task CopyAsync(string text,CancellationToken token)=>Sta.Run(()=>{token.ThrowIfCancellationRequested();Write(text);return true;});
    public async Task CopyFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(paths);
        string[] selection = paths.ToArray();
        if (selection.Length == 0) throw new ArgumentException(null, nameof(paths));
        string files = Clipboard.NativeClip.FileList(selection);
        const Clipboard.ClipboardWriteMode mode = Clipboard.ClipboardWriteMode.UserCopy;
        for (int attempt = 0; ; attempt++)
        {
            bool written = await Sta.Run(() =>
            {
                foreach (string path in selection)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!Path.Exists(path)) throw new FileNotFoundException(Strings.Files_CopyMissing);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return writeFiles != null ? writeFiles(files, mode)
                    : Clipboard.NativeClip.PaneClipWriteFormats(null, null, files, files.Length, mode, null, 0, null, 0) == 1;
            }).ConfigureAwait(false);
            if (written) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt == Clipboard.NativeClip.OpenRetryDelays.Length) throw new TimeoutException(Strings.Clipboard_WriteFailed);
            await Task.Delay(Clipboard.NativeClip.OpenRetryDelays[attempt], cancellationToken).ConfigureAwait(false);
        }
    }
    public Task ReplaceSelectionAsync(string text,nint window,CancellationToken token)
    {
        long started=Environment.TickCount64; var platform=paste?.Invoke()??new Pane.Services.Clipboard.WindowsPastePlatform();
        return Sta.Run(()=>{new Clipboard.PasteTransfer(platform,Clipboard.PasteTransfer.WriteLog).Run(window,()=>Write(text),token,started);return true;});
    }
    void Write(string text){if(write!=null){write(text,Clipboard.ClipboardWriteMode.UserCopy);return;}if(SelectionNative.PaneClipboardWrite(text,Clipboard.ClipboardWriteMode.UserCopy)==0)throw new InvalidOperationException(Strings.Common_ClipboardWriteFailed);}
}
internal static class SelectionNative
{
    const string Dll="Pane.Native.dll";
    [DllImport(Dll)] internal static extern nint PaneSelectionDiagnostics();
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="GetClassNameW")] internal static extern int GetClassName(nint window,StringBuilder name,int capacity);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window,out uint pid);
    [DllImport(Dll,CharSet=CharSet.Unicode)] internal static extern int PaneSelectionDirectAlloc(nint window,out nint text);
    [DllImport(Dll)] internal static extern nint PaneClipboardSnapshot();
    [DllImport(Dll)] internal static extern void PaneClipboardRelease(nint data);
    [DllImport(Dll)] internal static extern int PaneClipboardRestore(nint data);
    [DllImport(Dll,CharSet=CharSet.Unicode)] internal static extern int PaneClipboardTextAlloc(out nint text);
    [DllImport(Dll,CharSet=CharSet.Unicode,SetLastError=true)] internal static extern int PaneClipboardWrite(string text,Clipboard.ClipboardWriteMode mode);
    [DllImport(Dll,SetLastError=true)] internal static extern int PaneKey(ushort key,int down,int unicode);
    [DllImport("ole32.dll")] internal static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] internal static extern void OleUninitialize();
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll",SetLastError=true)] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    internal static bool ModifiersDown()=>new[]{16,17,18,91,92}.Any(k=>(GetAsyncKeyState(k)&0x8000)!=0);
    internal static void Chord(ushort key){long end=Environment.TickCount64+100;while(ModifiersDown()){if(Environment.TickCount64>=end)throw new TimeoutException(Strings.Common_ModifiersHeld);Thread.Sleep(5);}try{if(PaneKey(17,1,0)==0||PaneKey(key,1,0)==0)throw new InvalidOperationException(Strings.Common_InputRejected);}finally{PaneKey(key,0,0);PaneKey(17,0,0);}}
}
