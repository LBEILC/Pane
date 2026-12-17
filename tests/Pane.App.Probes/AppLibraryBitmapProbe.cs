// 只编译到 PANE-85 的隔离归档。UI 线程仅写入预分配记录，采样在驱动侧执行。
using System.Diagnostics;
namespace Pane;

internal static class BitmapStudy85
{
    internal static bool Empty => ThreadStudy82.Mode == "empty";
    internal static bool Load => ThreadStudy82.Mode is not ("empty" or "blank");
    internal sealed class Record
    {
        internal long Start, Ready, Shown, Hide, Hidden, FirstTile, LastTile, FirstBitmap, LastBitmap, FirstOpen, LastOpen;
        internal int Tiles, Images, Bitmaps, Assigned, Opened, Late, BeforeShown, BeforeHide;
        internal void Tile()
        {
            LastTile = Stopwatch.GetTimestamp();
            if (++Tiles == 1) FirstTile = LastTile;
        }
        internal void Bitmap()
        {
            LastBitmap = Stopwatch.GetTimestamp();
            if (++Bitmaps == 1) FirstBitmap = LastBitmap;
        }
        // 捕获所属轮次，迟到回调不计到下一轮。记录不持有图像或控件。
        internal void Open()
        {
            LastOpen = Stopwatch.GetTimestamp();
            if (++Opened == 1) FirstOpen = LastOpen;
            if (Shown == 0) BeforeShown++;
            if (Hide == 0) BeforeHide++;
            else Late++;
        }
    }
    static readonly Record[] rows = Enumerable.Range(0, 13).Select(_ => new Record()).ToArray();
    static int round;
    internal static Record Current => rows[round];
    internal static void Begin() => rows[++round].Start = Stopwatch.GetTimestamp();
    internal static long Now => Stopwatch.GetTimestamp();
    internal static void Flush()
    {
        using var file = File.CreateText(Path.Combine(Environment.GetEnvironmentVariable("PANE_INSTANCE")!, "stages.csv"));
        file.WriteLine("Round,Start,Ready,Shown,Hide,Hidden,FirstTile,LastTile,FirstBitmap,LastBitmap,FirstOpen,LastOpen,Tiles,Images,Bitmaps,Assigned,Opened,Late,BeforeShown,BeforeHide");
        for (int i=1; i<=round; i++)
        {
            var r=rows[i];
            file.WriteLine($"{i},{r.Start},{r.Ready},{r.Shown},{r.Hide},{r.Hidden},{r.FirstTile},{r.LastTile},{r.FirstBitmap},{r.LastBitmap},{r.FirstOpen},{r.LastOpen},{r.Tiles},{r.Images},{r.Bitmaps},{r.Assigned},{r.Opened},{r.Late},{r.BeforeShown},{r.BeforeHide}");
        }
    }
}
