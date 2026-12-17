using System.Buffers.Binary;
using System.Diagnostics;
using Pane.Contracts;
using Pane.Services;
using Pane.Services.Clipboard;
using Pane.Settings;

static partial class Program
{
    static async Task FileThumbnailTests()
    {
        int before=checks;string root=TestRoot();Directory.CreateDirectory(root);
        string image=Path.Combine(root,"fixture.png"),second=Path.Combine(root,"second.png"),text=Path.Combine(root,"plain.txt"),bad=Path.Combine(root,"bad.jpg"),large=Path.Combine(root,"large.png");
        byte[] original=Png(1280,720,9);File.WriteAllBytes(image,original);File.WriteAllBytes(second,Png(900,1200,2));File.WriteAllText(text,"fixture");File.WriteAllText(bad,"invalid");
        using(var file=File.Create(large))file.SetLength(50L*1024*1024+1);
        var codec=new WindowsClipboardImages();
        foreach(string path in new[]{text,bad,large,@"\\server\share\fixture.png",@"//server/share/fixture.png"})Check(codec.Thumbnail(path,Path.Combine(root,"reject.png"))==null,"skip unsupported file");
        var source=new FakeSource();var gate=new GatedImages(codec);
        var settings=new SettingsStore(root,Defaults());string id;
        using(var history=new ClipboardHistory(settings,source,new FakeWriter(),gate)){
            await history.Ready;int changed=0;history.Changed+=(_,_)=>Interlocked.Increment(ref changed);
            var watch=Stopwatch.StartNew();source.Emit(new(Files:[image]));
            Check(watch.ElapsedMilliseconds<500,"capture does not wait for decoder");
            Check(gate.Started.Wait(5000)&&history.Snapshot()[0].Thumbnail==null,"thumbnail deferred");
            gate.Release.Set();await Until(()=>history.Snapshot()[0].Thumbnail!=null);var entry=history.Snapshot()[0];id=entry.Id;
            Check(entry.Kind==ClipKind.Files&&entry.ContentPath==null&&entry.Files![0]==image,"file semantics unchanged");
            Check(entry.ImageWidth==1280&&entry.ImageHeight==720,"file image dimensions");
            byte[] thumb=File.ReadAllBytes(entry.Thumbnail!.Path!);
            Check(BinaryPrimitives.ReadInt32BigEndian(thumb.AsSpan(16,4))==640&&BinaryPrimitives.ReadInt32BigEndian(thumb.AsSpan(20,4))==360,"640 thumbnail");
            await Until(()=>changed>=2);Check(changed>=2,"thumbnail notifies");
            source.Emit(new(Files:[text,bad,image,second]));await Until(()=>history.Snapshot()[0].Thumbnail!=null);
            Check(history.Snapshot()[0].ImageWidth==1280,"first decodable image in mixed files");
            source.Emit(new(Files:[text]));Check(history.Snapshot()[0].Thumbnail==null,"non-image file retained");
        }
        Check(File.ReadAllBytes(image).SequenceEqual(original),"original bytes unchanged");
        Check(Directory.GetFiles(Path.Combine(root,"clipboard"),"*.png").All(p=>p.EndsWith(".thumb.png")),"no full copy for files");
        using(var history=new ClipboardHistory(settings,new FakeSource(),new FakeWriter(),codec)){
            await history.Ready;Check(history.Snapshot().Single(e=>e.Id==id).Thumbnail is {} t&&File.Exists(t.Path),"file thumbnail survives reload cleanup");
        }
        await MovableImage(root,codec,original);
        Console.WriteLine($"PASS file thumbnails assertions={checks-before}");
    }

    static async Task MovableImage(string root, WindowsClipboardImages codec, byte[] png)
    {
        string path = Path.Combine(root, "cut.png"), thumb = Path.Combine(root, "cut.thumb.png");
        var entry = new ClipEntry("cut", ClipKind.Files, null, [path], null, null, null, "", null, DateTimeOffset.Now, false);
        File.WriteAllBytes(path, png);
        // 预先持有 DELETE 访问权，稳定检查解码器是否允许移动，不依赖读图耗时。
        using (File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.DeleteOnClose))
        {
            var pin = ScreenshotPinReader.ReadAsync(entry, default);
            Check(codec.Thumbnail(path, thumb) == (1280, 720), "移动请求与缩略图读取兼容");
            Check((await pin)?.Image is { Width: 1280, Height: 720 }, "移动请求与贴图读取兼容");
        }
        Check(!File.Exists(path), "解码完成后无源文件占用");
        File.WriteAllText(path, "invalid");
        Check(codec.Thumbnail(path, thumb) == null, "损坏图片不生成缩略图");
        using (File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.WriteAllBytes(path, png);
        Check(codec.Thumbnail(path, Path.Combine(root, "missing", "thumb.png")) == null, "缩略图输出失败");
        string moved = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "target")).FullName, "renamed.png");
        File.Move(path, moved);
        Check(codec.Thumbnail(path, thumb) == null && codec.Thumbnail(moved, thumb) == (1280, 720), "移走后跳过旧路径，新路径能正常解码");
        Check(File.ReadAllBytes(moved).SequenceEqual(png), "移动不改原图");
    }
    sealed class GatedImages(IClipboardImages inner):IClipboardImages
    {
        public readonly ManualResetEventSlim Started=new(),Release=new();
        public (int Width,int Height) Save(byte[] png,string full,string thumbnail)=>inner.Save(png,full,thumbnail);
        public (int Width,int Height)? Thumbnail(string path,string thumbnail){Started.Set();if(!Release.Wait(10000))throw new TimeoutException();return inner.Thumbnail(path,thumbnail);}
    }
}
