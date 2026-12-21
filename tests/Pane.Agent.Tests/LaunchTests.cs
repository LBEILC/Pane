using System.Diagnostics;
using Pane.Services.Agent;
using static Program;

// 拉起测试（任务 200 3.4、12.2 场景 2、3a）：入口经 PANE_APP_EXE 拉起「假 Pane」（本测试程序自己）。
internal static class LaunchTests
{
    public static async Task Run(string entry)
    {
        string self = Environment.ProcessPath!;
        string work = Directory.CreateTempSubdirectory("pane102-launch-").FullName;
        Dictionary<string, string?> Env(string log, params (string, string?)[] extra)
        {
            var env = new Dictionary<string, string?>
            {
                ["PANE_INSTANCE"] = "pane102-launch-" + Guid.NewGuid().ToString("N")[..8],
                ["PANE_APP_EXE"] = self, ["PANE_FAKE_LOG"] = log,
            };
            foreach (var (name, value) in extra) env[name] = value;
            return env;
        }
        static string[] Launches(string log) => Directory.Exists(log) ? Directory.GetFiles(log, "launch-*.txt") : [];
        static async Task Stop(string log)
        {
            Directory.CreateDirectory(log);
            File.WriteAllText(Path.Combine(log, "stop"), "");
            foreach (var file in Launches(log))
            {
                int pid = int.Parse(Path.GetFileNameWithoutExtension(file)["launch-".Length..]);
                try { using var process = Process.GetProcessById(pid); if (!process.WaitForExit(5000)) { process.Kill(); throw new Exception("假 Pane 没有按时退出"); } }
                catch (ArgumentException) { }
            }
        }
        try
        {
            // 3a：Pane 没运行时 4 个入口同时运行 --version → 跳过首探直接拉起，只拉起一个，4 个都返回版本。
            string log = Path.Combine(work, "a");
            var env = Env(log, ("PANE_FAKE_DELAY_MS", "700"), ("PANE_VERIFY", "1"), ("PANE_DESIGN_TEST", "1"), ("PANE_DATA_DIR", "rel-data"));
            try
            {
                var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => EntryRunner.Run(entry, ["--version"], env, cwd: work)));
                Check(results.All(r => r.Exit == 0 && r.Json().GetProperty("result").GetProperty("pane").GetString() == "9.9.9"), "4 个入口都返回版本");
                Check(Launches(log).Length == 1, "只拉起一个 Pane");
                Console.WriteLine($"MEASURE cold-launch fake(700ms startup) n=4 max={results.Max(r => r.Ms):F1}ms min={results.Min(r => r.Ms):F1}ms");
                string record = File.ReadAllText(Launches(log)[0]);
                Check(record.Contains("argv=--background\n"), "以 --background 拉起");
                Check(record.Contains("verify=<none>") && record.Contains("design=<none>"), "去掉演示和诊断用的环境变量");
                Check(record.Contains("data=" + Path.Combine(work, "rel-data")), "相对的 PANE_DATA_DIR 按调用方工作目录解析");
                Check(record.Contains("cwd=" + Path.GetDirectoryName(self)), "以主程序所在目录为工作目录，不占用调用方目录");
                // 已运行：互斥体在、管道已开 → 首探直接连上，不再拉起。
                var again = await EntryRunner.Run(entry, ["--version"], env, cwd: work);
                Check(again.Exit == 0 && Launches(log).Length == 1 && again.Ms < 2000, "再运行一次走已运行的实例");
                Console.WriteLine($"MEASURE already-running elapsed={again.Ms:F1}ms");
            }
            finally { await Stop(log); }

            // 正在启动（互斥体在、管道未开）：不重复拉起，先首探再退避重连，管道一开即返回。
            log = Path.Combine(work, "starting");
            string startingInstance = "pane102-starting-" + Guid.NewGuid().ToString("N")[..8];
            string startingKey = AgentWire.InstanceKey(EntryRunner.Production(entry), startingInstance, Environment.UserName);
            var startingEnv = Env(log, ("PANE_INSTANCE", startingInstance));
            var startingService = new AgentService("8.8.8", _ => true, () => false, enabled: false);
            try
            {
                using var startingMutex = new Mutex(false, AgentWire.InstanceMutex(startingKey));
                var pending = EntryRunner.Run(entry, ["--version"], startingEnv);
                await Task.Delay(260);
                Check(!pending.IsCompleted, "管道尚未开启时入口仍在等待");
                Check(Launches(log).Length == 0, "单实例互斥体已在时不拉起新实例");
                startingService.Listen(AgentWire.PipeName(startingKey));
                var ready = await pending;
                Check(ready.Exit == 0 && ready.Json().GetProperty("result").GetProperty("pane").GetString() == "8.8.8", "管道就绪后重连成功");
                Check(Launches(log).Length == 0, "整个启动等待期间未拉起新实例");
                Console.WriteLine($"MEASURE starting-mutex-only elapsed={ready.Ms:F1}ms");
            }
            finally { await startingService.DisposeAsync(); await Stop(log); }

            // 拉起的进程在管道可连之前以非 0 退出 → 跳过首探直接拉起并提早失败。
            log = Path.Combine(work, "b");
            var failed = await EntryRunner.Run(entry, ["--version"], Env(log, ("PANE_FAKE_EXIT", "3")));
            Check(failed.Exit == 6 && failed.Code() == "pane_start_failed" && failed.Ms < 4000, "启动出错提早失败");
            Console.WriteLine($"MEASURE early-fail exit=3 elapsed={failed.Ms:F1}ms");

            // 以 0 退出又没有实例在跑 → 再试几次后 pane_start_failed。
            log = Path.Combine(work, "c");
            var zero = await EntryRunner.Run(entry, ["--version"], Env(log, ("PANE_FAKE_EXIT", "0")));
            Check(zero.Exit == 6 && zero.Code() == "pane_start_failed" && zero.Ms < 5000, "以 0 退出且没有实例时判定启动失败");

            // 没运行且找不到主程序 → 跳过 200 ms 首探，立即报 pane_start_failed。
            var missing = await EntryRunner.Run(entry, ["--version"], Env(Path.Combine(work, "d"), ("PANE_APP_EXE", Path.Combine(work, "missing.exe"))));
            Check(missing.Exit == 6 && missing.Code() == "pane_start_failed" && !Directory.Exists(Path.Combine(work, "d")), "找不到主程序报 pane_start_failed");
            Check(missing.Ms < 200, $"没运行时跳过首探直接进入拉起流程（实际 {missing.Ms:F1}ms）");
            Console.WriteLine($"MEASURE not-running-missing elapsed={missing.Ms:F1}ms");

            // 到总超时仍连不上 → pane_start_timeout；PANE_AGENT_START_TIMEOUT 可调（5～120 秒）。
            log = Path.Combine(work, "e");
            try
            {
                var slow = await EntryRunner.Run(entry, ["--version"], Env(log, ("PANE_FAKE_DELAY_MS", "60000"), ("PANE_AGENT_START_TIMEOUT", "5")));
                Check(slow.Exit == 6 && slow.Code() == "pane_start_timeout" && slow.Ms is > 4800 and < 7000, "总超时报 pane_start_timeout");
                Console.WriteLine($"MEASURE start-timeout(5s) elapsed={slow.Ms:F1}ms");
            }
            finally { await Stop(log); }

            // 原始输出命令的入口错误写标准错误。
            var raw = await EntryRunner.Run(entry, ["secret", "get", "X"], Env(Path.Combine(work, "f"), ("PANE_APP_EXE", Path.Combine(work, "missing.exe"))));
            Check(raw.Exit == 6 && raw.Out.Length == 0 && raw.Code(stderr: true) == "pane_start_failed", "secret get 的连接错误写标准错误");
            Console.WriteLine("PASS launch tests");
        }
        finally { TestTemp.Delete(work, "pane102-launch-"); }
    }
}
