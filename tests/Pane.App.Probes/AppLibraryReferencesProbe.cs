// PANE-88 专用。仅在隔离归档内编译，不订阅额外的卸载或图像事件。
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
namespace Pane.Views;

public sealed partial class AppLibraryView
{
    internal static class References88
    {
        static bool Enabled => ThreadStudy82.Mode is "full" or "share" or "rush" or "swap";
        static WeakReference? panel, view, host;
        static int round, item;
        static readonly List<Sample> samples = [];
        static readonly List<Reading> readings = [];
        static readonly List<string> actions = [];
        internal static int Round => round;
        internal static void Attach(object parent, AppLibraryView v)
        {
            if (!Enabled) return;
            panel = new(parent);
            view = new(v);
            host = new(v.host);
        }
        internal static void Begin()
        {
            round++;
            item = 0;
        }
        sealed record Sample(int Origin, WeakReference Tile, WeakReference Root, WeakReference Image, WeakReference Source);
        static readonly List<(int Origin, WeakReference Handler, bool Library)> handlers = [];
        internal static T Handler<T>(T callback, bool library) where T:Delegate
        {
            if (Enabled && (library || BitmapStudy85.Current.Bitmaps % 16 == 1))
                handlers.Add((round, new(callback), library));
            return callback;
        }
        internal static void Callback(int origin)
        {
            if (Enabled && origin != round) CrossRound++;
        }
        static int CrossRound;
        static void Track(Tile tile)
        {
            if (!Enabled || tile.Icon.Children is not [Image image] || item++ % 16 != 0) return;
            samples.Add(new(round, new(tile), new(tile.Root), new(image), new(image.Source)));
        }
        internal static T Built<T>(T value)
        {
            if (value is Tile tile) Track(tile);
            return value;
        }
        struct Counts
        {
            internal int Count, Tiles, Roots, Images, Sources, Loaded, Attached, Same, Events, LiveEvents, Adds, LiveAdds;
        }
        // 只在读数时短暂获取对象，结果仅含整数。未取得包装器时不从原生源重新构造包装器。
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Inspect(Sample s, ref Counts c)
        {
            c.Count++;
            if (s.Tile.IsAlive) c.Tiles++;
            if (s.Root.Target is Grid root)
            {
                c.Roots++;
                if (root.Parent != null) c.Attached++;
            }
            var source = s.Source.Target;
            if (source != null) c.Sources++;
            if (s.Image.Target is Image image)
            {
                c.Images++;
                if (image.IsLoaded) c.Loaded++;
                if (source != null && ReferenceEquals(image.Source, source)) c.Same++;
            }
        }
        readonly record struct Reading(long Time, int Read, string Stage, int Round, int Origin, int Gen2,
            bool Panel, bool View, bool Host, int Board, int Card, int Cache, int Pictures, int Drag,
            int Subs, int Cross, Counts Counts, long Cost);
        internal static void Snapshot(object parent, AppLibraryView v, string stage)
        {
            if (!Enabled || round == 0 && readings.Count > 0) return;
            long start=Stopwatch.GetTimestamp();
            Span<Counts> counts=stackalloc Counts[13];
            counts.Clear();
            foreach (var s in samples) Inspect(s,ref counts[s.Origin]);
            foreach (var h in handlers)
            {
                ref var c=ref counts[h.Origin];
                if (h.Library) { c.Adds++; if (h.Handler.IsAlive) c.LiveAdds++; }
                else { c.Events++; if (h.Handler.IsAlive) c.LiveEvents++; }
            }
            for (int origin=Math.Min(1,round);origin<=round;origin++)
                readings.Add(new(start,ThreadStudy82.Reads,stage,round,origin,GC.CollectionCount(2),
                    ReferenceEquals(panel?.Target,parent),ReferenceEquals(view?.Target,v),ReferenceEquals(host?.Target,v.host),
                    v.Board.Children.Count,v.CardBoard.Children.Count,v.pool.Count+v.cardPool.Count,pictures.Count,
                    v.DragLayer.Children.Count,ThreadStudy82.Subscriptions,CrossRound,counts[origin],Stopwatch.GetTimestamp()-start));
        }
        internal static void Note(string action, string values) =>
            actions.Add($"{Stopwatch.GetTimestamp()},{round},{action},{values}");
        internal static void Flush()
        {
            if (!Enabled) return;
            var root=Environment.GetEnvironmentVariable("PANE_INSTANCE")!;
            File.WriteAllLines(Path.Combine(root,"actions.csv"),actions);
            using var w=File.CreateText(Path.Combine(root,"refs.csv"));
            w.WriteLine("Time,Read,Stage,Round,Origin,Gen2,Panel,View,Host,Board,Card,Cache,Pictures,Drag,Subs,Cross,Count,Tiles,Roots,Images,Sources,Loaded,Attached,Same,Events,LiveEvents,Adds,LiveAdds,Cost");
            foreach (var x in readings)
            {
                var c=x.Counts;
                w.WriteLine($"{x.Time},{x.Read},{x.Stage},{x.Round},{x.Origin},{x.Gen2},{x.Panel},{x.View},{x.Host},{x.Board},{x.Card},{x.Cache},{x.Pictures},{x.Drag},{x.Subs},{x.Cross},{c.Count},{c.Tiles},{c.Roots},{c.Images},{c.Sources},{c.Loaded},{c.Attached},{c.Same},{c.Events},{c.LiveEvents},{c.Adds},{c.LiveAdds},{x.Cost}");
            }
        }
    }


    // 单独交互进程，只处理测试应用 0。主区、缩略图、卡片与浮层均走原控件构造路径。
    internal async Task Interact88(string operation)
    {
        var result="error";
        const string id="app:sample-0";
        static Image MainImage(Tile t) => (Image)t.Icon.Children[0];
        try
        {
            if (!showing || !ThreadStudy82.Mode.Equals("share") && !ThreadStudy82.Mode.Equals("swap"))
                throw new InvalidOperationException();
            if (operation=="merge")
            {
                var folder=library!.CreateFolder("Test88",[id,"app:sample-1"],0);
                if (folder.Length==0) throw new InvalidOperationException();
                Update(false);
                OpenFolder(folder);
                result="ok";
            }
            else if (operation=="lift")
            {
                var original=MainImage(pool[id]);
                var mini=(Image)((Grid)pool[openFolder!].Icon.Children[1]).Children[0];
                var tile=cardPool[id];
                var card=MainImage(tile);
                var at=IconAt(tile);
                var p=new Point(at.X+26,at.Y+26);
                BeginDrag(new PressState(tile,p,true),p);
                var ghost=(Image)((Grid)drag!.Ghost.El.Children[1]).Children[0];
                var source=original.Source;
                result=$"{cardShown},{pool[id].Root.Parent==null},{mini.IsLoaded},{card.IsLoaded},{source!=null},{ReferenceEquals(source,mini.Source)},{ReferenceEquals(source,card.Source)},{ReferenceEquals(source,ghost.Source)},{DragLayer.Children.Count}";
            }
            else if (operation=="cancel")
            {
                CancelDrag(true);
                result="ok";
            }
            else if (operation=="settled")
            {
                result=$"{drag==null},{landing==null},{DragLayer.Children.Count},{cardShown},{cardTiles.Count}";
            }
            else if (operation=="refresh")
            {
                library!.Refresh();
                result="ok";
            }
            else if (operation=="pixel")
            {
                // 只回读隔离实例中此合成图标的两点，不截取任何桌面或窗口。
                var icon=MainImage(pool[id]);
                var path=((BitmapImage)icon.Source).UriSource.LocalPath;
                var key=Path.GetFileNameWithoutExtension(path);
                if (key.Length!=64 || !key.All(Uri.IsHexDigit)) key="raw";
                var bmp=new RenderTargetBitmap();
                await bmp.RenderAsync(icon,52,52);
                var buf=await bmp.GetPixelsAsync();
                var data=new byte[buf.Length];
                using (var reader=Windows.Storage.Streams.DataReader.FromBuffer(buf)) reader.ReadBytes(data);
                static string Pixel(byte[] b,int x) => Convert.ToHexString(b.AsSpan((26*52+x)*4,4));
                result=$"{key},{Pixel(data,8)},{Pixel(data,26)}";
            }
        }
        catch (Exception ex) { result="error-"+ex.GetType().Name; }
        References88.Note(operation,result);
        File.WriteAllText(Environment.GetEnvironmentVariable("PANE_RESULT")!+".action88",result);
    }
}
