using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Pane.Contracts;
using Pane.Localization;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Pane.Services;

internal sealed partial class ScreenshotService : ILayoutRecognizer
{
    readonly CancellationTokenSource processing=new();
    internal Func<OcrEngine?> CreateRecognizer { get; init; } = () =>
        OcrEngine.TryCreateFromLanguage(new Language(Strings.Culture.Name)) ?? OcrEngine.TryCreateFromUserProfileLanguages();

    CancellationTokenSource LinkOperation(CancellationToken ct)
    {
        lock(cleanupGate)
            return CancellationTokenSource.CreateLinkedTokenSource(ct,disposed ? new CancellationToken(true) : processing.Token);
    }
    public async Task<string?> RecognizeTextAsync(ScreenshotImage image,CancellationToken ct)
    {
        var result=await RecognizeAsync(new(image),ct).ConfigureAwait(false);
        return result.Outcome==OcrOutcome.Unavailable?null:result.Text;
    }
    public async Task<OcrLayout> RecognizeLayoutAsync(OcrRequest request, CancellationToken ct)
    {
        using var linked = LinkOperation(ct);
        return await Ocr.OcrRecognition.Layout(request, settings.OcrOptions.Engine, models, CreateRecognizer, linked.Token).ConfigureAwait(false);
    }
    public async Task<OcrRecognitionResult> RecognizeAsync(OcrRequest request,CancellationToken ct)
    {
        using var linked=LinkOperation(ct);
        var token=linked.Token;
        return await Ocr.OcrRecognition.Read(request,settings.OcrOptions.Engine,models,CreateRecognizer,token).ConfigureAwait(false);
    }
}

internal static class SystemScreenshotOcr
{
    internal static async Task<OcrRecognitionResult> Read(ScreenshotImage image,Func<OcrEngine?> createRecognizer,CancellationToken token, Action<double?>? angle = null)
    {
        try
        {
            return await Task.Run(async () =>
            {
                var engine=createRecognizer();
                if (engine==null) return OcrRecognitionResult.FromSystem(null);
                int longest=Math.Max(image.Width,image.Height);
                double limit=(double)OcrEngine.MaxImageDimension/longest;
                double scale=Math.Min(1,limit);
                async Task<OcrResult> Read(double factor)
                {
                    using var bitmap=OcrBitmap(image,factor,token);
                    return await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
                }
                var result=await Read(scale).ConfigureAwait(false);
                var heights=result.Lines.Where(l=>l.Words.Count>0).Select(l=>
                    l.Words.Max(w=>w.BoundingRect.Bottom)-l.Words.Min(w=>w.BoundingRect.Top));
                double retry=Math.Min(2,limit);
                if (retry>scale && heights.DefaultIfEmpty(0).Min()<20)
                {
                    scale=retry;
                    result=await Read(scale).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                angle?.Invoke(result.TextAngle);
                double sx = Math.Max(1, Math.Round(image.Width * scale)) / image.Width;
                double sy = Math.Max(1, Math.Round(image.Height * scale)) / image.Height;
                var lines=result.Lines.Where(l=>l.Words.Count!=0).Select(line=>
                {
                    var text=new StringBuilder();
                    bool previousCjk=false;
                    foreach(var word in line.Words)
                    {
                        if (word.Text.Length==0) continue;
                        bool cjk=word.Text.EnumerateRunes().All(r=>r.Value is
                            >=0x2e80 and <=0x9fff or >=0xac00 and <=0xd7af or >=0xf900 and <=0xfaff or
                            >=0x1100 and <=0x11ff or >=0x20000 and <=0x323af);
                        if (text.Length!=0 && !(cjk && previousCjk)) text.Append(' ');
                        text.Append(word.Text);
                        previousCjk=cjk;
                    }
                    int x=Math.Clamp((int)Math.Floor(line.Words.Min(w=>w.BoundingRect.Left)/sx),0,image.Width);
                    int y=Math.Clamp((int)Math.Floor(line.Words.Min(w=>w.BoundingRect.Top)/sy),0,image.Height);
                    int right=Math.Clamp((int)Math.Ceiling(line.Words.Max(w=>w.BoundingRect.Right)/sx),x,image.Width);
                    int bottom=Math.Clamp((int)Math.Ceiling(line.Words.Max(w=>w.BoundingRect.Bottom)/sy),y,image.Height);
                    return new OcrTextLine(text.ToString(),new(x,y,right-x,bottom-y));
                }).ToArray();
                return OcrRecognitionResult.FromSystem(string.Join('\n',lines.Select(l=>l.Text))) with {Lines=lines};
            },token).ConfigureAwait(false);
        }
        catch(Exception) { token.ThrowIfCancellationRequested(); return OcrRecognitionResult.FromSystem(null); }
    }
    static SoftwareBitmap OcrBitmap(ScreenshotImage image,double scale,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (scale==1) return SoftwareBitmap.CreateCopyFromBuffer(image.Pixels.AsBuffer(),BitmapPixelFormat.Bgra8,
            image.Width,image.Height,BitmapAlphaMode.Ignore);
        int width=Math.Max(1,(int)Math.Round(image.Width*scale)),height=Math.Max(1,(int)Math.Round(image.Height*scale));
        byte[] gray=new byte[checked(width*height)];
        int Luma(int x,int y)
        {
            int i=4*(y*image.Width+x);
            return (29*image.Pixels[i]+150*image.Pixels[i+1]+77*image.Pixels[i+2]+128)>>8;
        }
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            double sy=Math.Clamp((y+.5)*image.Height/height-.5,0,image.Height-1);
            int y0=(int)sy,y1=Math.Min(y0+1,image.Height-1);
            for(int x=0;x<width;x++)
            {
                double sx=Math.Clamp((x+.5)*image.Width/width-.5,0,image.Width-1);
                int x0=(int)sx,x1=Math.Min(x0+1,image.Width-1);
                double fx=sx-x0,fy=sy-y0;
                gray[y*width+x]=(byte)Math.Round((1-fy)*((1-fx)*Luma(x0,y0)+fx*Luma(x1,y0))
                    +fy*((1-fx)*Luma(x0,y1)+fx*Luma(x1,y1)));
            }
        }
        return SoftwareBitmap.CreateCopyFromBuffer(gray.AsBuffer(),BitmapPixelFormat.Gray8,width,height,BitmapAlphaMode.Ignore);
    }
}

internal sealed partial class ScreenshotService
{
    [StructLayout(LayoutKind.Sequential)] unsafe struct QrResult
    {
        internal int X,Y,Width,Height,Length;
        internal fixed char Text[4096];
    }
    [DllImport("Pane.Native.dll")] static extern unsafe int PaneQrScan(byte* bgra,int width,int height,QrResult* output,int* flag);
    public async Task<IReadOnlyList<ScreenshotQrCode>> ScanQrAsync(ScreenshotImage image,CancellationToken ct)
    {
        using var linked=LinkOperation(ct);
        var token=linked.Token;
        try { return await Task.Run(()=>Scan(image,token),token).ConfigureAwait(false); }
        catch(Exception) { token.ThrowIfCancellationRequested(); return []; }
    }
    static unsafe IReadOnlyList<ScreenshotQrCode> Scan(ScreenshotImage image,CancellationToken token)
    {
        if (image.Width<=0 || image.Height<=0 || (long)image.Width*image.Height*4!=image.Pixels.Length) return [];
        var output=new QrResult[4];
        int[] cancelled=[0];
        using var registration=token.Register(()=>Volatile.Write(ref cancelled[0],1));
        fixed (int* flag=cancelled)
        fixed (byte* pixels=image.Pixels)
        fixed (QrResult* results=output)
        {
            int count=PaneQrScan(pixels,image.Width,image.Height,results,flag);
            token.ThrowIfCancellationRequested();
            var codes=new List<ScreenshotQrCode>(count);
            for(int i=0;i<count;i++)
            {
                var p=results+i;
                codes.Add(new(new string(p->Text,0,p->Length),new(p->X,p->Y,p->Width,p->Height)));
            }
            return codes.OrderBy(code=>code.Bounds.Y).ThenBy(code=>code.Bounds.X).ToArray();
        }
    }
}
