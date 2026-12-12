using System.Diagnostics;
using System.Text;
using Pane.Contracts;
using Pane.Services;

internal static class ArkeTests
{
    internal static int Run(bool measureRecent = false)
    {
        int checks = 0;
        void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }
        static ArkeFolders Parse(string json) => ArkeState.Parse(Encoding.UTF8.GetBytes(json));
        static string Pane(string path, string active = "false", string kind = "folder") =>
            $$$$"""{"active":{{{{active}}}},"extra":0,"location":{"kind":"{{{{kind}}}}","path":"{{{{path}}}}","extra":{}}}""";
        static string Tab(string panes, bool active = false) => "{\"active\":" + (active ? "true" : "false") + ",\"panes\":[" + panes + "]}";
        static string Window(string hwnd, string tabs) => "{\"extra\":[],\"hwnd\":\"" + hwnd + "\",\"tabs\":[" + tabs + "]}";
        static string State(params string[] windows) => "{\"extra\":1,\"windows\":[" + string.Join(',', windows) + "],\"v\":1}";
        var first = Window("0x1A", Tab(Pane(@"D:\\Third")) + "," + Tab(Pane(@"D:\\Second") + "," + Pane(@"D:\\First", "true"), true));
        var more = Window("0x2B", Tab(string.Join(',', Enumerable.Range(1, 10).Select(i => Pane(@"D:\\More" + i)))));
        var parsed = Parse(State(first, more));
        Check(parsed.Window == 0x1A && parsed.Entries.Select(e => e.Name).SequenceEqual(["First","Second","Third","More1","More2","More3","More4","More5"]), "窗口、标签、双栏顺序与上限");
        foreach (var invalid in new[] { "?", "[]", "{", "{}", """{"v":"1","windows":[]}""", """{"v":1,"windows":{}}""",
            State(first).Replace(",\"v\":1",""), State(first).Replace("\"v\":1","\"v\":2"), State(first).Replace("\"v\":1","\"error\":{}"), State(first).Replace("\"v\":1","\"v\":1,\"error\":{}") })
            Check(Parse(invalid).Entries.Count == 0, "不支持的应答");
        var invalidPanes = new[] { "remote","search","home","recycle_bin","other","zip" }.Select(kind => Pane(@"D:\\Bad", kind:kind))
            .Concat(new[] { "null", "{}", """{"location":{"kind":1,"path":"D:\\Bad"}}""", Pane("relative"), Pane("C:relative"), Pane(@"\\\\server"),
                            Pane(@"\\\\?\\C:\\device"), Pane(@"D:\\Bad","3"), Pane(@"\\\\server\\share\\资料"), Pane("//SERVER/share/资料/") });
        var mixed = Parse(State("42", Window("bad",Tab(Pane(@"D:\\Bad"))), Window("0x3","false," + Tab(string.Join(',',invalidPanes)))));
        Check(mixed.Entries.Count == 1 && mixed.Entries[0].Name == "资料", "跳过坏节点、非文件夹、相对路径，UNC 去重且不访问网络");
        Check(Parse(State(Window("0x4",Tab(Pane(@"C:\\"))))).Entries.Single().Name.Length > 0, "系统盘根目录显示名");
        FolderJumpEntry E(string path, FolderJumpSource source) => new(path, path, source);
        var exp = FolderJumpSource.Explorer; var arke = FolderJumpSource.Arke; var recent = FolderJumpSource.Recent;
        var shell = new[] { E(@"D:\Same", exp), E(@"C:\", exp), E(@"D:\OnlyArke", recent) }
            .Concat(Enumerable.Range(1,10).Select(i => E(@"D:\Recent" + i, recent))).ToArray();
        var paths = new[] { E("d:/same/",arke), E("c:/",arke), E(@"D:\OnlyArke",arke) };
        foreach (var (ex, ar, above, expected) in new[] { (1,2,false,arke),(2,1,true,exp),(0,0,true,arke),(0,0,false,exp),(1,0,true,exp),(0,1,false,arke) })
        {
            var merged = FolderJumpOrder.Merge(shell, paths, (ulong)ex, (ulong)ar, above, true);
            Check(merged[0].Source == expected && merged[1].Source == expected && merged.Count == 11 &&
                merged.Skip(3).All(e => e.Source == recent) && merged.Last().Path == @"D:\Recent8", "组间顺序、跨组去重和最近项补足");
        }
        Check(FolderJumpOrder.Merge(shell,paths,0,0,false,false).Count == 3, "关闭最近记录");

        var name = "PaneTestArke-" + Guid.NewGuid().ToString("N");
        long now = 0;
        using var state = new ArkeState(name, () => Interlocked.Read(ref now));
        using var service = new FolderJumpService(state);
        // 关闭最近记录以排除用户最近目录的网络延迟；仍完整枚举 Shell 窗口。
        service.Apply(new(ShowRecent:false));
        static double Measure(Action action)
        {
            var start = Stopwatch.GetTimestamp();
            action();
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        static string Times(double[] times)
        {
            Array.Sort(times);
            return $"n={times.Length}, median={times[times.Length/2]:F3}, max={times[^1]:F3} ms";
        }
        static double[] Sample(int count, Action action) => Enumerable.Range(0,count).Select(_ => Measure(action)).ToArray();
        Check(state.Read().Entries.Count == 0 && !state.HasWorker, "没有假窗口时不建线程和应答窗口");
        var absent = Sample(500, () => state.Read());
        _ = service.Entries();
        var absentEntries = Sample(15, () => service.Entries());
        double WithRecent()
        {
            service.Apply(new(ShowRecent:true));
            try { return Measure(() => service.Entries()); }
            finally { service.Apply(new(ShowRecent:false)); }
        }
        double defaultAbsent = measureRecent ? WithRecent() : 0;
        using (var popup = new FakeArkeWindow(name + ".Popup"))
            Check(state.Read().Entries.Count == 0 && popup.Requests == 0, "排除弹出层");
        using (var fake = new FakeArkeWindow(name))
        {
            var cold = Measure(() => Check(state.Read().Entries.Count == 1, "首次应答"));
            var normal = Sample(30, () => Check(state.Read().Entries.Count == 1, "正常应答"));
            var normalEntries = Sample(15, () => Check(service.Entries().Any(e => e.Source == arke), "服务接入"));
            double defaultNormal = measureRecent ? WithRecent() : 0;
            foreach (var mode in new[] { FakeArkeWindow.Behavior.Silent, FakeArkeWindow.Behavior.WrongTag, FakeArkeWindow.Behavior.WrongProcess, FakeArkeWindow.Behavior.Oversize })
            {
                fake.Mode = mode;
                Check(state.Read().Entries.Count == 0 && (mode == FakeArkeWindow.Behavior.Silent || fake.LastAccepted == 0), "拒绝无效应答 " + mode);
            }
            Check(!FakeArkeWindow.IsWindow(fake.LastReply), "请求结束后迟到消息没有应答窗口");
            fake.Mode = FakeArkeWindow.Behavior.Delay;
            fake.Entered.Reset();
            var count = fake.Requests;
            using (var shared = state.Begin())
            {
                Check(fake.Entered.Wait(1000), "假窗口正在处理请求");
                using var second = state.Begin();
                fake.Release.Set();
                Check(shared == second && state.Finish(second).Entries.Count == 1 && state.Finish(shared).Entries.Count == 1 &&
                    fake.Requests == count + 1, "并发复用同一请求");
                using var duringShell = state.Begin();
                Check(duringShell == shared && state.Finish(duringShell).Entries.Count == 1 && fake.Requests == count + 1,
                    "调用者仍在枚举 Shell 时，已完成的应答也可共用");
            }
            fake.Mode = FakeArkeWindow.Behavior.Slow;
            var timeout = Measure(() => Check(state.Read().Entries.Count == 0, "挂起时返回空"));
            count = fake.Requests;
            Interlocked.Add(ref now, 29_999);
            Check(state.Read().Entries.Count == 0 && fake.Requests == count && timeout <= 120, $"冷却或超时上限 {timeout:F2} ms");
            Thread.Sleep(190);
            Interlocked.Increment(ref now);
            fake.Mode = FakeArkeWindow.Behavior.Reply;
            Check(state.Read().Entries.Count == 1 && fake.Requests == count + 1, "30 秒后重试");
            fake.Mode = FakeArkeWindow.Behavior.Slow;
            var slowEntries = Measure(() => Check(service.Entries().All(e => e.Source != arke), "挂起时保留原生列表"));
            var cooled = Measure(() => service.Entries());
            Check(slowEntries - absentEntries.Order().ElementAt(absentEntries.Length / 2) <= 120, $"服务附加耗时 {slowEntries:F2} ms");
            if (measureRecent)
            {
                Thread.Sleep(190);
                Interlocked.Add(ref now, 30_000);
                double defaultSlow = WithRecent();
                Console.WriteLine($"Entries (ShowRecent=true) absent={defaultAbsent:F3}, normal={defaultNormal:F3}, timeout={defaultSlow:F3} ms");
            }
            Check(fake.ValidRequest, "只发带 selection:false 的 v1 state 请求");
            Console.WriteLine($"Arke query absent {Times(absent)}; first={cold:F3} ms; normal {Times(normal)}; timeout={timeout:F3} ms");
            Console.WriteLine($"Entries (ShowRecent=false) absent {Times(absentEntries)}; normal {Times(normalEntries)}; timeout={slowEntries:F3}, cooldown={cooled:F3} ms");
        }
        using (var restarted = new FakeArkeWindow(name))
            Check(state.Read().Entries.Count == 1 && restarted.Requests == 1, "句柄改变立即解除冷却");
        Console.WriteLine($"PASS Arke protocol and order assertions={checks}");
        return checks;
    }
}
