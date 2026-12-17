// PANE-77 专用。只由 experiments/library-perf 的诊断构建链接，正式程序不加载。
using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace Pane.Views;

public sealed partial class AppLibraryView
{
    // 记录磨砂实际读取的高亮目标范围。屏幕像素仍由主线的菜单探针独立判断。
    void RecordSelection77(string prefix, string phase, Tile tile)
    {
        var hl = (openFolder == null ? highlight : cardHighlight).Backdrop(tile.Root);
        var rect = hl?.Bounds ?? default;
        var root = tile.Root;
        var icon = tile.Icon.TransformToVisual(root).TransformPoint(new Point(0, 0));
        var label = tile.Label.TransformToVisual(root).TransformPoint(new Point(0, 0));
        using var writer = File.AppendText(prefix + ".selection.csv");
        if (writer.BaseStream.Length == 0)
            writer.WriteLine("Case,Selected,W,H,X,Y,Width,Height,IconX,IconY,IconW,IconH,LabelX,LabelY,LabelW");
        writer.WriteLine(FormattableString.Invariant($"{phase},{Selected == tile},{root.ActualWidth},{root.ActualHeight},{rect.X},{rect.Y},{rect.Width},{rect.Height},{icon.X},{icon.Y},{tile.Icon.ActualWidth},{tile.Icon.ActualHeight},{label.X},{label.Y},{tile.Label.ActualWidth}"));
    }

    static class Lifetime77
    {
        static readonly string? kind = Environment.GetEnvironmentVariable("PANE_VERIFY") == "1"
            && Environment.GetEnvironmentVariable("PANE_OBSERVE") == "1"
            ? Environment.GetEnvironmentVariable("PANE_LIBRARY_77") : null;
        internal static readonly bool Memory = kind == "memory", Icons = kind == "icons";
        static string Prefix => Environment.GetEnvironmentVariable("PANE_RESULT")!;
        static int round, built, bitmaps, plates, subscriptions, changes, hiddenChanges;
        static long buildBytes, fillBytes, pictureBytes, translationBytes, started, showingEnd;
        static readonly List<(int Round, string Kind, WeakReference Ref)> samples = [];
        internal static long Bytes => Memory ? GC.GetAllocatedBytesForCurrentThread() : 0;

        internal static void Begin()
        {
            if (!Memory && !Icons) return;
            started = Stopwatch.GetTimestamp();
            round++;
            built = bitmaps = plates = changes = hiddenChanges = 0;
            buildBytes = fillBytes = pictureBytes = translationBytes = 0;
            if (Memory) Snapshot("begin");
        }

        internal static void EndShowing()
        {
            showingEnd = Stopwatch.GetTimestamp();
            if (Memory) Snapshot("showing");
        }

        internal static void Subscription(int delta) { if (Memory) subscriptions += delta; }
        internal static void Changed(bool showing) { if (Memory) { changes++; if (!showing) hiddenChanges++; } }
        internal static void Track(string name, object? target)
        {
            if (Memory && round > 0 && target != null) samples.Add((round, name, new WeakReference(target)));
        }

        internal static void Built(Tile tile, long start, long fill, long translation)
        {
            if (!Memory) return;
            buildBytes += Bytes - start;
            fillBytes += fill;
            translationBytes += translation;
            built++;
            if (tile.Plate != null) plates++;
            // 只在计量区间外读包装器，弱引用不能用来推断原生对象的引用计数。
            if ((built - 1) % 16 != 0 && built != 223) return;
            Track("tile", tile);
            Track("root", tile.Root);
            Track("plate", tile.Plate);
            Track("label", tile.Label);
            Track("icon", tile.Icon);
            Track("scaleTransition", tile.Icon.ScaleTransition);
            Track("visual", ElementCompositionPreview.GetElementVisual(tile.Root));
            if (tile.Icon.Children.Count > 0 && tile.Icon.Children[0] is Image image)
            {
                Track("image", image);
                Track("source", image.Source);
            }
        }

        internal static void Bitmap(long start)
        {
            if (Memory) { pictureBytes += Bytes - start; bitmaps++; }
        }

        internal static void Snapshot(string stage)
        {
            if (!Memory) return;
            long ticks = Stopwatch.GetTimestamp();
            var gc = GC.GetGCMemoryInfo();
            var path = Prefix + ".gc.csv";
            if (!File.Exists(path))
                File.WriteAllText(path, "Round,Stage,Ticks,Gen0,Gen1,Gen2,Index,Generation,Heap,Committed,Fragmented,Managed,Allocated,UiAllocated,Built,Plates,Bitmaps,BuildBytes,FillBytes,PictureBytes,TranslationBytes,Subscriptions,Changed,HiddenChanged\n");
            File.AppendAllText(path, FormattableString.Invariant($"{round},{stage},{ticks},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{gc.Index},{gc.Generation},{gc.HeapSizeBytes},{gc.TotalCommittedBytes},{gc.FragmentedBytes},{GC.GetTotalMemory(false)},{GC.GetTotalAllocatedBytes(false)},{Bytes},{built},{plates},{bitmaps},{buildBytes},{fillBytes},{pictureBytes},{translationBytes},{subscriptions},{changes},{hiddenChanges}\n"));
        }

        internal static void Checkpoint(string stage)
        {
            if (!Memory || stage is not ("idle" or "closed" or "delayed")) throw new InvalidOperationException();
            Snapshot(stage);
            using (var writer = File.AppendText(Prefix + ".weak.csv"))
            {
                if (writer.BaseStream.Length == 0) writer.WriteLine("Round,Stage,Cohort,Kind,Sampled,Alive");
                foreach (var group in samples.GroupBy(s => (s.Round, s.Kind)))
                    writer.WriteLine($"{round},{stage},{group.Key.Round},{group.Key.Kind},{group.Count()},{group.Count(s => s.Ref.IsAlive)}");
            }
            // 仅显式启用时遍历进程堆。会触页，不与普通样本混用。
            if (Environment.GetEnvironmentVariable("PANE_LIBRARY_77_HEAPS") == "1"
                && (stage != "closed" || round is 2 or 5 or 10))
            {
                long start = Stopwatch.GetTimestamp();
                var heap = NativeHeapProbe.Read();
                using var writer = File.AppendText(Prefix + ".heaps.csv");
                if (writer.BaseStream.Length == 0) writer.WriteLine("Round,Stage,Busy,Committed,Errors,Count,Start,End");
                writer.WriteLine($"{round},{stage},{heap.Busy},{heap.Committed},{heap.Errors},{heap.Count},{start},{Stopwatch.GetTimestamp()}");
            }
        }

        // 单独的图标组。仅用于固定的一图一项夹具，输出只含序号和时刻。
        sealed class Slot
        {
            internal long Uri, Assign, Bitmap, Open;
            internal int Coverage;
        }
        static readonly Dictionary<string, Slot> slots = [];
        static long stable, mapped;

        internal static void Attach(BitmapImage image, string path)
        {
            var slot = slots[path] = new Slot();
            image.ImageOpened += (_, _) => { imageRevision++; slot.Bitmap = Stopwatch.GetTimestamp(); };
            slot.Uri = Stopwatch.GetTimestamp();
        }

        internal static Image MakeImage(string path, Microsoft.UI.Xaml.Media.ImageSource source)
        {
            var slot = slots[path];
            var image = new Image { Width = 52, Height = 52 };
            image.ImageOpened += (_, _) => slot.Open = Stopwatch.GetTimestamp();
            image.Source = source;
            slot.Assign = Stopwatch.GetTimestamp();
            return image;
        }

        internal static void Shown(AppLibraryView view)
        {
            if (Memory) Snapshot("shown");
            if (!Icons) return;
            stable = Stopwatch.GetTimestamp();
            var scroll = view.Scroller;
            foreach (var tile in view.tiles)
            {
                if (tile.App?.Item.Icon.ImagePath is not { } path || !slots.TryGetValue(path, out var slot)) continue;
                var box = tile.Icon.TransformToVisual(scroll).TransformBounds(new Rect(0, 0, tile.Icon.ActualWidth, tile.Icon.ActualHeight));
                if (box.Width > 0 && box.Height > 0 && box.Bottom > 0 && box.Right > 0 &&
                    box.Left < scroll.ViewportWidth && box.Top < scroll.ViewportHeight)
                    slot.Coverage = box.Left >= 0 && box.Top >= 0 && box.Right <= scroll.ViewportWidth && box.Bottom <= scroll.ViewportHeight ? 2 : 1;
            }
            mapped = Stopwatch.GetTimestamp();
        }

        internal static void Hidden()
        {
            if (Memory) Snapshot("hidden");
            if (!Icons) return;
            using var writer = File.AppendText(Prefix + ".icons.csv");
            if (writer.BaseStream.Length == 0) writer.WriteLine("Round,Slot,Coverage,Start,Uri,Assign,Bitmap,Open,ShowingEnd,Stable,Mapped,Frequency");
            int index = 0;
            foreach (var s in slots.Values)
                writer.WriteLine($"{round},{++index},{s.Coverage},{started},{s.Uri},{s.Assign},{s.Bitmap},{s.Open},{showingEnd},{stable},{mapped},{Stopwatch.Frequency}");
            slots.Clear();
        }
    }

    internal static void SampleLifetime77(string stage) => Lifetime77.Checkpoint(stage);
}
