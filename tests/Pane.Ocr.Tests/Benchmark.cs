using System.Diagnostics;
using Pane.Contracts;
using Pane.Services.Ocr;
using Pane.Settings;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace Pane.Ocr.Tests;

internal static class Benchmark
{
    static readonly string[] Truth=["明天下午三点开会","軟體更新已完成","Quick brown fox","日本語の文字認識","total += items[i];","订单 AB-1024 已完成"];
    internal static ScreenshotImage Page(int width,int height,int px,bool dark,int? single=null)
        =>SamplePage.Draw(width,height,px,dark,single==null?Truth:[Truth[single.Value]]);
    static int Distance(string a,string b)
    {
        var row=Enumerable.Range(0,b.Length+1).ToArray();
        for(int i=1;i<=a.Length;i++){
            int diagonal=row[0];row[0]=i;
            for(int j=1;j<=b.Length;j++){int old=row[j];row[j]=Math.Min(Math.Min(row[j-1],old)+1,diagonal+(a[i-1]==b[j-1]?0:1));diagonal=old;}
        }
        return row[^1];
    }
    internal static OcrEngine? SystemEngine()=>OcrEngine.TryCreateFromLanguage(new Language("zh-Hans"))??OcrEngine.TryCreateFromUserProfileLanguages();
    internal static async Task Run(OcrModelManager m)
    {
        using var parent=Process.GetCurrentProcess();
        int baseline=Process.GetProcessesByName("Pane.OcrHost").Length;
        long before=parent.PrivateMemorySize64;
        Program.Check(!parent.Modules.Cast<ProcessModule>().Any(module=>module.ModuleName=="onnxruntime.dll"),"未使用时主进程零 ORT 映射");
        long privatePeak=0,wsPeak=0;
        int threadPeak=0;
        using var end=new CancellationTokenSource();
        var sample=Task.Run(async ()=>{
            while(!end.IsCancellationRequested) {
                try {
                    parent.Refresh();long bytes=parent.PrivateMemorySize64,ws=parent.WorkingSet64;int threads=parent.Threads.Count;
                    if(m.ProcessId is {} id){using var child=Process.GetProcessById(id);bytes+=child.PrivateMemorySize64;ws+=child.WorkingSet64;threads+=child.Threads.Count;}
                    privatePeak=Math.Max(privatePeak,bytes);wsPeak=Math.Max(wsPeak,ws);threadPeak=Math.Max(threadPeak,threads);
                } catch(Exception e) when(e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception){}
                await Task.Delay(15);
            }
        });
        try {
            foreach(var (w,h) in new[]{(1920,1080),(3840,2160)}) {
                m.Apply(new(OcrEngineKind.System,m.State.Directory));Program.Check(m.ProcessId==null,"停用回收");
                m.Apply(new(OcrEngineKind.Offline,m.State.Directory));
                var page=Page(w,h,18,false);
                double[] hot=new double[20];
                int? pid=null;
                for(int i=-1;i<20;i++){
                    var watch=Stopwatch.StartNew();
                    var (result,reason,detail)=await m.TryRead(page,default);
                    Program.Check(result?.Outcome==OcrOutcome.Text && reason==OcrFallback.None,$"真实辅助进程 {reason} {detail}");
                    Program.Check(result!.Lines.Count==Truth.Length,"分块边界去重后应恰有六行");
                    Program.Check(result!.Lines.All(l=>l.Bounds.X>=0 && l.Bounds.Y>=0 && l.Bounds.Right<=w && l.Bounds.Bottom<=h),"行框物理坐标");
                    double ms=watch.Elapsed.TotalMilliseconds;
                    if(i<0){
                        Console.WriteLine($"COLD {w}x{h} {ms:F1} ms lines={result.Lines.Count}");pid=m.ProcessId;
                        using var host=Process.GetProcessById(pid!.Value);
                        var dll=host.Modules.Cast<ProcessModule>().Single(module=>module.ModuleName=="onnxruntime.dll");
                        Program.Check(Path.GetDirectoryName(dll.FileName)==Path.GetDirectoryName(host.MainModule!.FileName),"ORT 只从受控引擎目录映射");
                    }
                    else {hot[i]=ms;Program.Check(m.ProcessId==pid,"20 次会话复用");}
                }
                Array.Sort(hot);
                Console.WriteLine($"HOT {w}x{h} n=20 p50={hot[9]:F1} p95={hot[18]:F1} ms");
            }
            for(int k=0;k<Truth.Length;k++){
                int edits=0,systemEdits=0,chars=0,exact=0,systemExact=0;
                foreach(int px in new[]{12,16,24})foreach(bool dark in new[]{false,true}){
                    var image=Page(420,72,px,dark,k);
                    var off=await OcrRecognition.Read(new(image),OcrEngineKind.Offline,m,()=>null,default);
                    var sys=await OcrRecognition.Read(new(image,OcrEngineKind.System),OcrEngineKind.Offline,m,SystemEngine,default);
                    Program.Check(off.Engine==OcrEngineKind.Offline && sys.Engine==OcrEngineKind.System,"实际引擎");
                    edits+=Distance(Truth[k],off.Text);systemEdits+=Distance(Truth[k],sys.Text);chars+=Truth[k].Length;
                    if(Truth[k]==off.Text)exact++;if(Truth[k]==sys.Text)systemExact++;
                }
                Console.WriteLine($"QUALITY {new[]{"zh-Hans","zh-Hant","en","ja","code","mixed"}[k]} n=6 chars={chars} edits={edits}/{systemEdits} exact={exact}/{systemExact}");
            }
            var blank=new ScreenshotImage(200,100,new byte[200*100*4]);
            Program.Check((await m.TryRead(blank,default)).Result?.Outcome==OcrOutcome.NoText,"空白结果");
            int idlePid=m.ProcessId!.Value;
            using var waiting=Process.GetProcessById(idlePid);
            var idleTimer=Stopwatch.StartNew();
            await waiting.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
            Program.Check(idleTimer.Elapsed>=TimeSpan.FromSeconds(29),"30 秒空闲回收");
            Console.WriteLine($"IDLE {idleTimer.Elapsed.TotalSeconds:F2}s children={Process.GetProcessesByName("Pane.OcrHost").Length-baseline}");
        } finally {end.Cancel();await sample;}
        parent.Refresh();
        Console.WriteLine($"MEMORY parent+child private_peak={privatePeak} working_peak={wsPeak} threads_peak={threadPeak} parent_before={before} parent_after_idle={parent.PrivateMemorySize64}");
    }
}
