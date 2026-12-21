using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

namespace Pane.Cli;

// secret run 的输出遮罩（任务 200 7.4）：子进程的标准输出、标准错误各自经过一个 StreamMasker，
// 把每个值出现的地方换成 [secret:标签]。按字节匹配，跨分块；多值重叠时取最靠前、同起点取最长的（包含关系下即最长的那个值）。
// 遮罩防的是 key 意外进到对话记录和日志里，不是安全边界：子进程有意把值变形后输出（倒序、Base64）是遮不住的。

/// <summary>
/// 多模式匹配表（自写 Aho-Corasick，按字节）。每个值生成三种字节形式：UTF-8、当前控制台代码页（与 UTF-8 不同且能无损表示时；
/// 没有控制台时用系统 ANSI 代码页，两者不同时都加）、网址编码（与原值不同时，大写和小写十六进制两种）。值短于 8 个字符的不遮。
/// </summary>
internal sealed class MaskPatterns
{
    public const int MinValueLength = 8;

    // 字典树：根是 0。根的转移用 256 项的稠密表，其余状态的子节点平铺在边数组里（多数状态只有一个子节点）。
    readonly int[] rootNext = new int[256];
    int[] edgeStart = [], edgeCount = [];
    byte[] edgeByte = [];
    int[] edgeTarget = [];
    /// <summary>失败链接。</summary>
    internal int[] Fail = [];
    /// <summary>状态在字典树里的深度：当前文本末尾能作为某个模式开头的最长后缀长度。</summary>
    internal int[] Depth = [];
    /// <summary>以这个状态结尾的最长模式编号，没有为 -1。</summary>
    internal int[] Out = [];
    /// <summary>各模式的字节长度和替换成的字节（[secret:标签] 的 UTF-8）。</summary>
    internal int[] Length = [];
    internal byte[][] Replacement = [];
    /// <summary>能作为模式开头的字节（在根状态下用来整段跳过不相干的字节）。</summary>
    internal SearchValues<byte> First = SearchValues.Create(ReadOnlySpan<byte>.Empty);
    /// <summary>能作为模式开头的两个字节（下标 = 第一个字节 &lt;&lt; 8 | 第二个字节）。</summary>
    internal readonly bool[] Pair = new bool[65536];
    public int Count => Length.Length;
    /// <summary>最长模式的字节数。</summary>
    public int MaxLength { get; private set; }

    readonly List<byte[]> patterns = [];

    public static MaskPatterns Create(IEnumerable<(string Label, string Value)> values) =>
        Create(values, GetConsoleOutputCP(), GetACP());

    /// <param name="consoleCodePage">当前控制台输出代码页，没有控制台为 0。</param><param name="ansiCodePage">系统 ANSI 代码页。</param>
    internal static MaskPatterns Create(IEnumerable<(string Label, string Value)> values, uint consoleCodePage, uint ansiCodePage)
    {
        var table = new MaskPatterns();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<byte[]>();
        foreach (var (label, value) in values)
        {
            if (string.IsNullOrEmpty(value) || value.Length < MinValueLength) continue;
            var replacement = Encoding.UTF8.GetBytes("[secret:" + label + "]");
            foreach (var form in Forms(value, consoleCodePage, ansiCodePage))
            {
                // 同样的字节只留第一个（先出现的标签）：UTF-8 与代码页形式相同、两个值相同时都会撞上。
                string key = Convert.ToBase64String(form);
                if (!seen.Add(key)) { Array.Clear(form); continue; }
                table.patterns.Add(form);
                labels.Add(replacement);
            }
        }
        table.Build(labels);
        return table;
    }

    /// <summary>一个值的各种字节形式（去重前）。</summary>
    internal static IEnumerable<byte[]> Forms(string value, uint consoleCodePage, uint ansiCodePage)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        yield return utf8;
        var pages = new List<uint>();
        if (consoleCodePage != 0) pages.Add(consoleCodePage);
        if (consoleCodePage == 0 || ansiCodePage != consoleCodePage) pages.Add(ansiCodePage);
        foreach (uint page in pages)
            if (page is not (0 or 65001) && CodePageBytes(value, page) is { } bytes)
            {
                if (bytes.AsSpan().SequenceEqual(utf8)) Array.Clear(bytes); else yield return bytes;
            }
        string escaped = Uri.EscapeDataString(value);
        if (escaped != value)
        {
            yield return Encoding.ASCII.GetBytes(escaped);
            string lower = LowerHex(escaped);
            if (lower != escaped) yield return Encoding.ASCII.GetBytes(lower);
        }
    }

    /// <summary>%2F → %2f。</summary>
    static string LowerHex(string escaped)
    {
        var chars = escaped.ToCharArray();
        for (int i = 0; i + 2 < chars.Length; i++)
            if (chars[i] == '%') { chars[i + 1] = char.ToLowerInvariant(chars[i + 1]); chars[i + 2] = char.ToLowerInvariant(chars[i + 2]); i += 2; }
        return new string(chars);
    }

    /// <summary>按代码页编码；不能无损表示（换回来对不上）时返回 null。</summary>
    static unsafe byte[]? CodePageBytes(string value, uint page)
    {
        fixed (char* text = value)
        {
            int size = WideCharToMultiByte(page, 0, text, value.Length, null, 0, 0, 0);
            if (size <= 0) return null;
            var bytes = new byte[size];
            fixed (byte* output = bytes)
            {
                if (WideCharToMultiByte(page, 0, text, value.Length, output, size, 0, 0) != size) return null;
                int back = MultiByteToWideChar(page, 0, output, size, null, 0);
                if (back != value.Length) { Array.Clear(bytes); return null; }
                var round = new char[back];
                fixed (char* r = round) MultiByteToWideChar(page, 0, output, size, r, back);
                bool same = round.AsSpan().SequenceEqual(value);
                Array.Clear(round);
                if (!same) { Array.Clear(bytes); return null; }
            }
            return bytes;
        }
    }

    void Build(List<byte[]> labels)
    {
        // 先用可变结构建字典树，再求失败链接和输出，最后平铺。
        var children = new List<List<(byte Byte, int Target)>> { new() };
        var depth = new List<int> { 0 };
        var terminal = new List<int> { -1 };
        var lengths = new int[patterns.Count];
        for (int p = 0; p < patterns.Count; p++)
        {
            int state = 0;
            foreach (byte b in patterns[p])
            {
                int next = -1;
                foreach (var (eb, et) in children[state]) if (eb == b) { next = et; break; }
                if (next < 0)
                {
                    next = children.Count;
                    children.Add([]); depth.Add(depth[state] + 1); terminal.Add(-1);
                    children[state].Add((b, next));
                }
                state = next;
            }
            // 同一串字节只会出现一次（建表前已去重）。
            terminal[state] = p;
            lengths[p] = patterns[p].Length;
            MaxLength = Math.Max(MaxLength, patterns[p].Length);
        }
        int n = children.Count;
        Fail = new int[n]; Depth = depth.ToArray(); Out = new int[n];
        Out[0] = -1;
        foreach (var (b, t) in children[0])
        {
            rootNext[b] = t;
            foreach (var (second, _) in children[t]) Pair[b << 8 | second] = true;
        }
        var queue = new Queue<int>();
        foreach (var (_, t) in children[0]) { Fail[t] = 0; queue.Enqueue(t); }
        edgeStart = new int[n]; edgeCount = new int[n];
        int edges = 0;
        for (int s = 0; s < n; s++) { edgeStart[s] = edges; edgeCount[s] = s == 0 ? 0 : children[s].Count; if (s != 0) edges += children[s].Count; }
        edgeByte = new byte[edges]; edgeTarget = new int[edges];
        for (int s = 1; s < n; s++)
            for (int i = 0; i < children[s].Count; i++) { edgeByte[edgeStart[s] + i] = children[s][i].Byte; edgeTarget[edgeStart[s] + i] = children[s][i].Target; }
        var visited = new List<int>();
        while (queue.Count > 0)
        {
            int s = queue.Dequeue();
            visited.Add(s);
            foreach (var (b, t) in children[s])
            {
                Fail[t] = Step(Fail[s], b);
                queue.Enqueue(t);
            }
        }
        // 输出：自己是某个模式的终点就是它（自己最长），否则沿失败链接取最长的。按广度优先顺序，失败目标一定先算好。
        foreach (int s in visited) Out[s] = terminal[s] >= 0 ? terminal[s] : Out[Fail[s]];
        Length = lengths;
        Replacement = labels.ToArray();
        First = SearchValues.Create(children[0].Select(c => c.Byte).ToArray());
        foreach (var pattern in patterns) Array.Clear(pattern);
        patterns.Clear();
    }

    internal int Step(int state, byte b)
    {
        while (true)
        {
            if (state == 0) return rootNext[b];
            int start = edgeStart[state], end = start + edgeCount[state];
            for (int i = start; i < end; i++) if (edgeByte[i] == b) return edgeTarget[i];
            state = Fail[state];
        }
    }

    [DllImport("kernel32.dll")] static extern uint GetConsoleOutputCP();
    [DllImport("kernel32.dll")] static extern uint GetACP();
    [DllImport("kernel32.dll")] static extern unsafe int WideCharToMultiByte(uint codePage, uint flags, char* wide, int wideLength, byte* multi, int multiLength, nint defaultChar, nint usedDefault);
    [DllImport("kernel32.dll")] static extern unsafe int MultiByteToWideChar(uint codePage, uint flags, byte* multi, int multiLength, char* wide, int wideLength);
}

/// <summary>
/// 一个流的遮罩状态。Write 读入一块数据，把能确定不属于任何值的部分写进 sink；末尾「可能是某个值的开头」的那一截先压着。
/// Flush 把压着的部分写出（完整的值照样替换），匹配状态保留：之后补齐的剩余部分照样换成 [secret:标签]（7.4 防卡住）。
/// </summary>
internal sealed class StreamMasker(MaskPatterns patterns)
{
    byte[] buffer = new byte[64 * 1024];
    int length;            // buffer[0, length) 是收到但还没写出的字节（从 head 起）
    int head;              // 第一个还没写出的字节
    int scan;              // 下一个要送进自动机的字节
    int state;
    int candidateStart = -1, candidateEnd, candidatePattern;   // 已完整出现、还在等是否有更长的值的匹配

    /// <summary>有压着没写出的字节。</summary>
    public bool Pending => length > head;

    public void Write(ReadOnlySpan<byte> data, IBufferWriter<byte> sink)
    {
        Compact();
        if (length + data.Length > buffer.Length)
        {
            var larger = new byte[Math.Max(buffer.Length * 2, length + data.Length)];
            buffer.AsSpan(0, length).CopyTo(larger);
            Array.Clear(buffer);
            buffer = larger;
        }
        data.CopyTo(buffer.AsSpan(length));
        length += data.Length;
        Process(sink);
    }

    /// <summary>把压着的全部写出；匹配状态保留（流结束时也调它）。</summary>
    public void Flush(IBufferWriter<byte> sink)
    {
        while (true)
        {
            Process(sink);
            if (candidateStart < 0) break;
            Commit(sink);
        }
        Emit(sink, head, length);
        head = length;
    }

    /// <summary>清掉缓冲区里的原始字节（用完时调）。</summary>
    public void Clear() { Array.Clear(buffer); length = head = scan = 0; }

    void Process(IBufferWriter<byte> sink)
    {
        var p = patterns;
        if (p.Count == 0) { scan = length; Emit(sink, head, length); head = length; return; }
        while (scan < length)
        {
            if (state == 0 && candidateStart < 0)
            {
                // 根状态下不可能开始匹配的字节整段跳过（向量化查找）；首字节对得上、但前两个字节不是任何值的开头的也跳过
                // （从根走一步后马上失配，失败链接回到根，和直接从下一个字节开始等价；值至少 8 个字节，走一步不会有输出）。
                int skip;
                while ((skip = buffer.AsSpan(scan, length - scan).IndexOfAny(p.First)) >= 0)
                {
                    scan += skip;
                    if (scan + 1 < length && !p.Pair[buffer[scan] << 8 | buffer[scan + 1]]) { scan++; continue; }
                    break;
                }
                if (skip < 0) { scan = length; break; }
            }
            state = p.Step(state, buffer[scan]);
            int end = ++scan;
            int o = p.Out[state];
            if (o >= 0)
            {
                // 开头已经被写出（防卡住时）的值：从还没写出的地方起替换。
                int start = Math.Max(end - p.Length[o], head);
                if (candidateStart < 0 || start < candidateStart || (start == candidateStart && end > candidateEnd))
                { candidateStart = start; candidateEnd = end; candidatePattern = o; }
            }
            // 以后的匹配只能从 end - Depth 起；它已经在候选的起点之后，候选就是最终的（最靠前、同起点最长）。
            if (candidateStart >= 0 && end - p.Depth[state] > candidateStart) Commit(sink);
        }
        // 以后的匹配只能从 scan - Depth 起，之前的字节可以写出。有候选时这个位置不会超过候选的起点（否则上面已经提交了）。
        int safe = scan - p.Depth[state];
        if (safe > head) { Emit(sink, head, safe); head = safe; }
    }

    /// <summary>写出候选之前的部分和替换文字；候选之后已经送进自动机的字节从根状态重新送（和被替换的值重叠的匹配不算）。</summary>
    void Commit(IBufferWriter<byte> sink)
    {
        Emit(sink, head, candidateStart);
        sink.Write(patterns.Replacement[candidatePattern]);
        head = scan = candidateEnd;
        state = 0;
        candidateStart = -1;
    }

    void Emit(IBufferWriter<byte> sink, int from, int to)
    {
        if (to > from) sink.Write(buffer.AsSpan(from, to - from));
    }

    void Compact()
    {
        if (head == 0) return;
        int keep = length - head;
        buffer.AsSpan(head, keep).CopyTo(buffer);
        buffer.AsSpan(keep, length - keep).Clear();
        length = keep; scan -= head;
        if (candidateStart >= 0) { candidateStart -= head; candidateEnd -= head; }
        head = 0;
    }
}

/// <summary>把一个流经遮罩搬到另一个流。压着的部分 hold（500 ms）内没有新数据就写出（子进程可能在等输入）。</summary>
internal static class MaskPump
{
    public static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(500);

    public static async Task RunAsync(Stream input, Stream output, MaskPatterns patterns, TimeSpan hold)
    {
        var masker = new StreamMasker(patterns);
        var sink = new ArrayBufferWriter<byte>(64 * 1024);
        var chunk = new byte[64 * 1024];
        bool broken = false;   // 输出被关掉（如调用方只读了开头）：继续读完子进程的输出，免得它写满管道卡住
        void Drain()
        {
            if (sink.WrittenCount == 0) return;
            if (!broken)
            {
                try { output.Write(sink.WrittenSpan); output.Flush(); }
                catch (IOException) { broken = true; }
            }
            sink.Clear();
        }
        try
        {
            while (true)
            {
                var read = input.ReadAsync(chunk).AsTask();
                if (masker.Pending && !read.IsCompleted && await Task.WhenAny(read, Task.Delay(hold)).ConfigureAwait(false) != read)
                {
                    masker.Flush(sink);
                    Drain();
                }
                int n;
                try { n = await read.ConfigureAwait(false); }
                catch (IOException) { n = 0; }
                if (n == 0) break;
                masker.Write(chunk.AsSpan(0, n), sink);
                Drain();
            }
            masker.Flush(sink);
            Drain();
        }
        finally
        {
            masker.Clear();
            Array.Clear(chunk);
        }
    }
}
