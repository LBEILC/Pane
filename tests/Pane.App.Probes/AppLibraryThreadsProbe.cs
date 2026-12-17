// 仅链接至 PANE-82 的隔离归档。所有阶段用同一个计数器，不创建后台工作或定时器。
namespace Pane;

internal static class ThreadStudy82
{
    internal static readonly string Mode = Environment.GetEnvironmentVariable("PANE_STUDY_82") ?? "";
    internal static int Ticks, Reads, Opens, Subscriptions, Adds, Removes, Changes, HiddenChanges, Foreground,
        Refresh, Started, Exited, Published, Collections, Delays, ExitEvents, Waits, LastChild, ExitCode;
    internal static long WaitTicks, CollectionTicks;
    static readonly List<string> rows = new(128);
    static long before;
    internal static bool ReplaceWait => Mode == "wait" && Published > 0;
    internal static bool Collect()
    {
        Published++;
        if (Mode == "skip" && Published > 1) return false;
        before = System.Diagnostics.Stopwatch.GetTimestamp();
        return true;
    }

    internal static void Collected()
    {
        CollectionTicks += System.Diagnostics.Stopwatch.GetTimestamp() - before;
        Collections++;
    }

    internal static void Mark(string stage)
    {
        var time = System.Diagnostics.Stopwatch.GetTimestamp();
        long pending = -1, completed = -1;
        int pool = -1;
        try { pool = ThreadPool.ThreadCount; pending = ThreadPool.PendingWorkItemCount; completed = ThreadPool.CompletedWorkItemCount; }
        catch (NotSupportedException) { }
        ThreadPool.GetAvailableThreads(out int free, out int ioFree);
        ThreadPool.GetMaxThreads(out int max, out int ioMax);
        lock (rows)
            rows.Add($"{time},{stage},{pool},{pending},{completed},{max-free},{ioMax-ioFree},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{GC.GetTotalMemory(false)},{Ticks},{Reads},{Opens},{Subscriptions},{Adds},{Removes},{Changes},{HiddenChanges},{Foreground},{Refresh},{Started},{Exited},{Published},{Collections},{Delays},{ExitEvents},{Waits},{WaitTicks},{CollectionTicks},{LastChild},{ExitCode}");
    }

    internal static void Flush()
    {
        Mark("stop");
        var path = Path.Combine(Environment.GetEnvironmentVariable("PANE_INSTANCE")!, "internal.csv");
        lock (rows)
        {
            using var file = File.CreateText(path);
            file.WriteLine("Time,Stage,Pool,Pending,Completed,Busy,IoBusy,Gen0,Gen1,Gen2,Managed,Ticks,Reads,Opens,Subscriptions,Adds,Removes,Changes,HiddenChanges,Foreground,Refresh,Started,Exited,Published,Collections,Delays,ExitEvents,Waits,WaitTicks,CollectionTicks,LastChild,ExitCode");
            foreach (var row in rows) file.WriteLine(row);
        }
    }
}
