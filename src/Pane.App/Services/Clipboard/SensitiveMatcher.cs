namespace Pane.Services.Clipboard;

/// <summary>
/// 轻量级 ASCII 多模式匹配器（Aho-Corasick 自动机，任务 200 第六节、第十四节）。
/// 统一按 ASCII 小写建表，单次线性扫描找出全部候选锚点，由调用方按词边界与格式做精确核对；不依赖第三方包。
/// </summary>
internal sealed class AsciiMultiMatcher
{
    readonly int[] alphabet = new int[128];
    readonly int alphabetSize;
    readonly int[] next;
    readonly int[] head;
    readonly int[] matchPattern;
    readonly int[] matchNext;
    readonly int[] patternLengths;

    public AsciiMultiMatcher(IReadOnlyList<string> patterns)
    {
        Array.Fill(alphabet, -1);
        int alpha = 0;
        patternLengths = new int[patterns.Count];
        for (int i = 0; i < patterns.Count; i++)
        {
            string p = patterns[i];
            patternLengths[i] = p.Length;
            foreach (char raw in p)
            {
                char c = ToAsciiLower(raw);
                if (c < 128 && alphabet[c] < 0) alphabet[c] = alpha++;
            }
        }
        alphabetSize = Math.Max(1, alpha);

        // 先按 Trie 构造，再通过 BFS 补齐失配转移与输出链，形成完整 DFA（扫描时 O(1) 一步跳转）。
        var trie = new List<int[]> { NewRow(alphabetSize) };
        var outputs = new List<List<int>> { new() };
        for (int i = 0; i < patterns.Count; i++)
        {
            string p = patterns[i];
            if (p.Length == 0) continue;
            int state = 0;
            foreach (char raw in p)
            {
                int sym = alphabet[ToAsciiLower(raw)];
                int child = trie[state][sym];
                if (child < 0)
                {
                    child = trie.Count;
                    trie[state][sym] = child;
                    trie.Add(NewRow(alphabetSize));
                    outputs.Add(new());
                }
                state = child;
            }
            outputs[state].Add(i);
        }

        int stateCount = trie.Count;
        var fail = new int[stateCount];
        var queue = new Queue<int>();
        for (int sym = 0; sym < alphabetSize; sym++)
        {
            int child = trie[0][sym];
            if (child >= 0)
            {
                fail[child] = 0;
                queue.Enqueue(child);
            }
            else
            {
                trie[0][sym] = 0;
            }
        }

        while (queue.Count > 0)
        {
            int u = queue.Dequeue();
            for (int sym = 0; sym < alphabetSize; sym++)
            {
                int v = trie[u][sym];
                if (v >= 0)
                {
                    int f = trie[fail[u]][sym];
                    fail[v] = f;
                    if (outputs[f].Count > 0) outputs[v].AddRange(outputs[f]);
                    queue.Enqueue(v);
                }
                else
                {
                    trie[u][sym] = trie[fail[u]][sym];
                }
            }
        }

        next = new int[stateCount * alphabetSize];
        for (int s = 0; s < stateCount; s++)
            Array.Copy(trie[s], 0, next, s * alphabetSize, alphabetSize);

        head = new int[stateCount];
        Array.Fill(head, -1);
        var mp = new List<int>();
        var mn = new List<int>();
        for (int s = 0; s < stateCount; s++)
        {
            foreach (int pid in outputs[s])
            {
                int idx = mp.Count;
                mp.Add(pid);
                mn.Add(head[s]);
                head[s] = idx;
            }
        }
        matchPattern = mp.ToArray();
        matchNext = mn.ToArray();
    }

    /// <summary>单遍线性扫描文本，命中每个模式时回调 (模式序号, 起始下标, 模式长度)。</summary>
    public void Scan(ReadOnlySpan<char> text, Action<int, int, int> onMatch)
    {
        int state = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= 128)
            {
                state = 0;
                continue;
            }
            if ((uint)(c - 'A') <= 'Z' - 'A') c = (char)(c | 0x20);
            int sym = alphabet[c];
            if (sym < 0)
            {
                state = 0;
                continue;
            }
            state = next[state * alphabetSize + sym];
            for (int m = head[state]; m >= 0; m = matchNext[m])
            {
                int pid = matchPattern[m];
                int len = patternLengths[pid];
                onMatch(pid, i - len + 1, len);
            }
        }
    }

    static int[] NewRow(int size)
    {
        var row = new int[size];
        Array.Fill(row, -1);
        return row;
    }

    static char ToAsciiLower(char c) => (uint)(c - 'A') <= 'Z' - 'A' ? (char)(c | 0x20) : c;
}
