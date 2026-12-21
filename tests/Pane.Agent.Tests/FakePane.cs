using Pane.Services.Agent;

// 被入口以 --background 拉起的「假 Pane」：和真 Pane 一样先占单实例互斥体，再开专用管道。
// PANE_FAKE_LOG：记录目录（每次拉起写一份 launch-<pid>.txt，写入 stop 文件即退出）；
// PANE_FAKE_DELAY_MS：开管道前等多久（模拟启动耗时）；PANE_FAKE_EXIT：不开管道，直接以这个退出码退出。
internal static class FakePane
{
    public static async Task<int> Run(string log)
    {
        string key = AgentWire.InstanceKey(true, Environment.GetEnvironmentVariable("PANE_INSTANCE"), Environment.UserName);
        using var mutex = new Mutex(true, AgentWire.InstanceMutex(key), out bool first);
        // 已有实例在运行：同 --autostart 直接退出（退出码 0）。
        if (!first) return 0;
        Directory.CreateDirectory(log);
        File.WriteAllText(Path.Combine(log, $"launch-{Environment.ProcessId}.txt"), string.Join('\n',
            "argv=" + string.Join(' ', Environment.GetCommandLineArgs().Skip(1)),
            "verify=" + (Environment.GetEnvironmentVariable("PANE_VERIFY") ?? "<none>"),
            "design=" + (Environment.GetEnvironmentVariable("PANE_DESIGN_TEST") ?? "<none>"),
            "data=" + (Environment.GetEnvironmentVariable("PANE_DATA_DIR") ?? "<none>"),
            "cwd=" + Environment.CurrentDirectory));
        if (int.TryParse(Environment.GetEnvironmentVariable("PANE_FAKE_EXIT"), out int exit)) return exit;
        string stop = Path.Combine(log, "stop");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int delay = int.TryParse(Environment.GetEnvironmentVariable("PANE_FAKE_DELAY_MS"), out int ms) ? ms : 0;
        while (watch.ElapsedMilliseconds < delay) { if (File.Exists(stop)) return 0; await Task.Delay(20); }
        var service = new AgentService("9.9.9", _ => true, () => false, enabled: false);
        service.Listen(AgentWire.PipeName(key));
        while (!File.Exists(stop) && watch.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(30);
        await service.DisposeAsync();
        return 0;
    }
}
