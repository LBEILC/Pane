using System.Runtime.InteropServices;
using Pane.Contracts;
using Pane.Services.Clipboard;
using Windows.Graphics.Imaging;

namespace Pane.Services;

internal static class ScreenshotPinReader
{
    const int MaxText = 20000;
    const uint MaxSide = 16384;
    const long MaxPixels = 64_000_000;

    const int MaxGif = 32 * 1024 * 1024;
    enum Format { Gif, GifFile, Png, DibV5, Dib, ImageFile, Text }
    sealed record Candidate(Format Format, byte[]? Bytes=null, string? Value=null, int FirstFrameEnd=0);

    [DllImport("Pane.Native.dll")] static extern int PaneClipFormatBitmapAlloc(uint format,out nint data,out int length);

    static bool ImagePath(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp";

    // HGLOBAL 可能带有分配器填充。沿 GIF 数据块找到文件尾；超限或尾部损坏时只复制首帧。
    static unsafe Candidate? ReadGif(nint handle)
    {
        nint data=NativeClip.GlobalLock(handle);
        if(data==0) return null;
        try
        {
            var bytes=new ReadOnlySpan<byte>((void*)data,(int)Math.Min((ulong)NativeClip.GlobalSize(handle),int.MaxValue));
            return GifPayload(bytes,null);
        }
        finally { NativeClip.GlobalUnlock(handle); }
    }
    static Candidate? GifPayload(ReadOnlySpan<byte> bytes,byte[]? original)
    {
        if(bytes.Length<13 || !(bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))) return null;
        static int Palette(byte flags)=>(flags & 128)==0 ? 0 : 6 << (flags & 7);
        int i=13+Palette(bytes[10]), firstEnd=0;
        while(i<bytes.Length)
        {
            byte tag=bytes[i++];
            if(tag==0x3b && firstEnd!=0 && bytes.Length<=MaxGif)
                return new(Format.Gif,original??bytes[..i].ToArray(),FirstFrameEnd:firstEnd);
            if(tag==0x2c && bytes.Length-i>=9)
            {
                int descriptor=9+Palette(bytes[i+8]);
                if(descriptor>bytes.Length-i) break;
                i+=descriptor;
            }
            else if(tag!=0x21) break;
            // 扩展块的标签或图像的 LZW 码宽，后面都是以长度开头的子块。
            if(i>=bytes.Length) break;
            i++;
            while(i<bytes.Length && bytes[i]!=0)
            {
                int count=bytes[i++];
                if(count>bytes.Length-i) { i=bytes.Length; break; }
                i+=count;
            }
            if(i==bytes.Length) break;
            i++;
            if(tag==0x2c && firstEnd==0)
            {
                firstEnd=i;
                if(bytes.Length>MaxGif) break;
            }
        }
        if(firstEnd==0) return null;
        return new(Format.Gif,FirstFrame(bytes,firstEnd));
    }

    static byte[] FirstFrame(ReadOnlySpan<byte> bytes,int end)
    {
        var frame=new byte[checked(end+1)];
        bytes[..end].CopyTo(frame);
        frame[end]=0x3b;
        return frame;
    }
    // 只复制第一个可用候选。解码失败再按同一序列号重开，避免重复复制低优先级大图。
    static (bool Opened,Candidate? Item) Snapshot(uint sequence,Format start)
    {
        if(!NativeClip.OpenClipboard(0)) return (false,null);
        try
        {
            if(sequence!=0 && SelectionNative.GetClipboardSequenceNumber()!=sequence)
                throw new IOException("剪贴板内容已更改");
            for(var kind=start;kind<=Format.Text;kind++)
            {
                uint id=kind switch {
                    Format.Gif=>NativeClip.RegisterClipboardFormatW("GIF"),
                    Format.GifFile or Format.ImageFile=>15, Format.Png=>NativeClip.RegisterClipboardFormatW("PNG"),
                    Format.DibV5=>17, Format.Dib=>8, _=>13 };
                if(!NativeClip.IsClipboardFormatAvailable(id)) continue;
                if(kind is Format.Png or Format.DibV5 or Format.Dib)
                {
                    if(PaneClipFormatBitmapAlloc(id,out var data,out int length)==0) continue;
                    try
                    {
                        var bytes=new byte[length];
                        Marshal.Copy(data,bytes,0,length);
                        return (true,new(kind,bytes));
                    }
                    finally { Marshal.FreeCoTaskMem(data); }
                }
                var handle=NativeClip.GetClipboardData(id);
                if(handle==0) continue;
                if(kind==Format.Gif)
                {
                    if(ReadGif(handle) is {} gif) return (true,gif);
                }
                else if(kind is Format.GifFile or Format.ImageFile)
                {
                    if(NativeClip.DragQueryFileW(handle,uint.MaxValue,null,0)!=1) continue;
                    var name=new System.Text.StringBuilder((int)NativeClip.DragQueryFileW(handle,0,null,0)+1);
                    NativeClip.DragQueryFileW(handle,0,name,(uint)name.Capacity);
                    string path=name.ToString();
                    bool gif=Path.GetExtension(path).Equals(".gif",StringComparison.OrdinalIgnoreCase);
                    if(ImagePath(path) && gif==(kind==Format.GifFile)) return (true,new(kind,Value:path));
                }
                else
                {
                    nint chars=NativeClip.GlobalLock(handle);
                    if(chars==0) continue;
                    try
                    {
                        int length=(int)Math.Min((ulong)NativeClip.GlobalSize(handle)/2,MaxText+1);
                        string value=Marshal.PtrToStringUni(chars,length)!;
                        int end=value.IndexOf('\0');
                        return (true,new(kind,Value:end<0 ? value : value[..end]));
                    }
                    finally { NativeClip.GlobalUnlock(handle); }
                }
            }
            return (true,null);
        }
        finally { NativeClip.CloseClipboard(); }
    }

    internal static async Task<PinContent?> ReadAsync(CancellationToken token)
    {
        uint sequence=SelectionNative.GetClipboardSequenceNumber();
        Format start=Format.Gif;
        for(int attempt=0;;)
        {
            token.ThrowIfCancellationRequested();
            var snapshot=await Sta.Run(()=>Snapshot(sequence,start)).ConfigureAwait(false);
            if(!snapshot.Opened)
            {
                if(attempt==ClipboardCapture.Delays.Length) throw new IOException("无法打开剪贴板");
                await Task.Delay(ClipboardCapture.Delays[attempt++],token).ConfigureAwait(false);
                continue;
            }
            var item=snapshot.Item;
            if(item==null) return null;
            if(item.Format==Format.Text) return Text(item.Value,true);
            try
            {
                if(item.Value is {} path) return await ReadFile(path,item.Format==Format.GifFile,token).ConfigureAwait(false);
                return await DecodeCandidate(item,token).ConfigureAwait(false);
            }
            catch(Exception ex) when(InvalidSource(ex))
            {
                start=item.Format+1;
                attempt=0;
            }
        }
    }

    static bool InvalidSource(Exception ex)=>ex is IOException or UnauthorizedAccessException or
        ArgumentException or COMException or NotSupportedException or InvalidDataException or FormatException ||
        (uint)ex.HResult>>16==0x8898; // WIC 解码错误的托管投影随错误码而异。

    static async Task<PinContent> DecodeCandidate(Candidate item,CancellationToken token)
    {
        var data=item.Bytes!;
        try
        {
            using var stream=new MemoryStream(data,false);
            var pin=await Decode(stream,token).ConfigureAwait(false);
            return item.FirstFrameEnd>0 ? pin with { Gif=data } : pin;
        }
        catch(Exception ex) when(item.FirstFrameEnd>0 && InvalidSource(ex))
        {
            using var stream=new MemoryStream(FirstFrame(data,item.FirstFrameEnd),false);
            return await Decode(stream,token).ConfigureAwait(false);
        }
    }

    internal static Task<PinContent?> ReadAsync(ClipEntry entry,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(entry.Kind is ClipKind.Text or ClipKind.Code or ClipKind.Link) return Task.FromResult(Text(entry.Text,false));
        if(entry.Kind==ClipKind.Color && entry.Text is {} color && ClipboardClassifier.Classify(color)==ClipKind.Color)
            return Task.FromResult<PinContent?>(new(PinContentKind.Color,Text:$"#{ClipboardHistory.ColorRgb(color):X6}"));
        if(entry.Kind==ClipKind.Image && entry.ContentPath is {} path) return ReadFile(path,false,token);
        if(entry.Kind==ClipKind.Files && entry.Files is [var file] && ImagePath(file))
            return ReadFile(file,Path.GetExtension(file).Equals(".gif",StringComparison.OrdinalIgnoreCase),token);
        return Task.FromResult<PinContent?>(null);
    }

    static Task<PinContent?> ReadFile(string path,bool gif,CancellationToken token)=>Task.Run<PinContent?>(async ()=>
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(gif && file.Length<=MaxGif)
        {
            var data=new byte[(int)file.Length];
            await file.ReadExactlyAsync(data,token).ConfigureAwait(false);
            var payload=GifPayload(data,data);
            return await DecodeCandidate(payload??new(Format.Gif,data),token).ConfigureAwait(false);
        }
        return await Decode(file,token).ConfigureAwait(false);
    },token);

    static PinContent? Text(string? value, bool detectColor)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (detectColor && value.Length <= MaxText)
        {
            string text = value.Trim();
            if ((text.StartsWith('#') && text.Length is 4 or 7 || text.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase))
                && ClipboardClassifier.Classify(text) == ClipKind.Color)
                return new(PinContentKind.Color, Text: $"#{ClipboardHistory.ColorRgb(text):X6}");
        }
        if (value.Length > MaxText)
        {
            int limit = char.IsSurrogatePair(value, MaxText - 1) ? MaxText - 1 : MaxText;
            value = value[..limit];
        }
        return new(PinContentKind.Text, Text: value);
    }

    static async Task<PinContent> Decode(Stream bytes, CancellationToken token)
    {
        using var stream = bytes.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        uint w = decoder.PixelWidth, h = decoder.PixelHeight;
        if (w == 0 || h == 0) throw new InvalidDataException();
        double scale = Math.Min(1, Math.Min((double)MaxSide / Math.Max(w, h), Math.Sqrt(MaxPixels / ((double)w * h))));
        var transform = new BitmapTransform { ScaledWidth = Math.Max(1, (uint)(w * scale)), ScaledHeight = Math.Max(1, (uint)(h * scale)) };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
        byte[] bgra = pixels.DetachPixelData();
        // 某些解码器在 Ignore 模式下保留填充字节；截图接口约定所有像素不透明。
        for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        return new(PinContentKind.Image, new((int)transform.ScaledWidth, (int)transform.ScaledHeight, bgra));
    }
}
