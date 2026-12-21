using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Views;
namespace Pane;

// Agent 确认面板（设计负责人，PANE-100，任务 200 7.7）：IAgentConfirm 的界面实现，服务（AgentConfirmQueue）排队、一次只问一个。
// 焦点规则照定时关机的到点前提醒（docs/design.md「定时关机」）：玻璃面板贴主显示器工作区右下角，不激活出现（正在打字的窗口
// 保有前台和键盘焦点），可点；失焦、点外面都不收起；置顶。点过面板后面板才拿到键盘焦点，这时 Esc = 取消；按钮不进 Tab 顺序，
// Enter / 空格不会误点「允许」。到期限关窗返回 TimedOut，服务取消 token（调用方中途结束）关窗返回 Aborted。
public sealed partial class App
{
    AgentConfirmHost? agentConfirm;

    /// <summary>确认界面（服务在 StartAgent 里接上）。演示模式为 null。</summary>
    internal IAgentConfirm? AgentConfirm => agentConfirm;

    sealed class AgentConfirmHost(App app) : IAgentConfirm
    {
        int waiting;
        internal AgentConfirmView? Current;
        internal int Waiting => Volatile.Read(ref waiting);

        public Task<AgentConfirmChoice> AskAsync(AgentConfirmRequest request, CancellationToken token)
        {
            var done = new TaskCompletionSource<AgentConfirmChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (token.IsCancellationRequested) { done.TrySetResult(AgentConfirmChoice.Aborted); return done.Task; }
            if (!app.queue.TryEnqueue(() =>
            {
                // 面板建不出来时按取消处理（不放行）：不给结果的话这个请求会一直等，还会堵住后面排队的
                try { app.ShowAgentConfirm(this, request, token, done); }
                catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); done.TrySetResult(AgentConfirmChoice.Canceled); }
            }))
                done.TrySetResult(AgentConfirmChoice.Aborted);   // 界面线程已经退出（Pane 正在退出）
            return done.Task;
        }

        public void QueueChanged(int count)
        {
            Volatile.Write(ref waiting, Math.Max(0, count));
            app.queue.TryEnqueue(() => Current?.SetWaiting(Waiting));
        }
    }

    void ShowAgentConfirm(AgentConfirmHost host, AgentConfirmRequest request, CancellationToken token, TaskCompletionSource<AgentConfirmChoice> done)
    {
        if (closing || token.IsCancellationRequested) { done.TrySetResult(AgentConfirmChoice.Aborted); return; }
        // 上一个还在收起动画里：直接收掉，不和新的叠在同一处
        if (secondaries.TryGetValue(SecondaryId.AgentConfirm, out var old)) old.HideImmediately();
        var view = new AgentConfirmView(request);
        view.SetWaiting(host.Waiting);
        var panel = new GlassPanel(Strings.AgentConfirm_Name, view, view, Glass) { Placement = PanelPlacement.Tray, HideOnBlur = () => false };
        view.Chosen += (_, choice) => done.TrySetResult(choice);
        // Esc（GlassPanel 直接收起）= 取消
        panel.Hiding += (_, _) => { if (!view.HasChosen) view.Choose(AgentConfirmChoice.Canceled); };
        var registration = token.Register(() => queue.TryEnqueue(() => view.Choose(AgentConfirmChoice.Aborted)));
        _ = done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        WatchFrames(panel);
        panel.Hidden += (_, _) =>
        {
            if (secondaries.TryGetValue(SecondaryId.AgentConfirm, out var p) && p == panel) secondaries.Remove(SecondaryId.AgentConfirm);
            if (host.Current == view) host.Current = null;
            done.TrySetResult(AgentConfirmChoice.Canceled);   // 兜底：面板被别处收掉（退出、能力停用）
            panel.Dispose();
        };
        host.Current = view;
        panel.Prepare(); secondaries[SecondaryId.AgentConfirm] = panel;
        var (x, y) = AgentConfirmCorner();
        panel.Show(true, x, y, false);
        WakeFrames();
    }

    // 主显示器（托盘所在）工作区的右下角，离边 16；到点前提醒开着时放在它上面（提醒 132 高，间隔 12）
    (int X, int Y) AgentConfirmCorner()
    {
        var monitor = GlassPanel.MonitorFromPoint(new GlassPanel.Point(), 1);
        var info = new GlassPanel.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<GlassPanel.MonitorInfo>() };
        GlassPanel.GetMonitorInfoW(monitor, ref info);
        int bottom = info.Work.Bottom - 16;
        if (secondaries.TryGetValue(SecondaryId.Reminder, out var reminder) && reminder.Shown)
        {
            GlassPanel.GetDpiForMonitor(monitor, 0, out uint dpi, out _);
            bottom -= (int)Math.Round((132 + 12) * (dpi == 0 ? 1 : dpi / 96.0));
        }
        return (info.Work.Right - 16, bottom);
    }

    // 设计预览（只在演示模式）：PANE_DESIGN_OPEN=agent-confirm，PANE_DESIGN_CONFIRM 选样本：
    //   get（默认，一个密钥）、run（三个密钥 + 子程序名）、many（六个，列表滚动）、queue（另有 2 个在等）、remove、replace、test、
    //   long（很长的调用方和名称，看截断）、late（剩 3 秒，看到期收起）、abort（3 秒后调用方断开，看面板关闭）。演示数据全是假 key 的 hint。
    void DesignAgentConfirm()
    {
        // 按主题各截一遍：写进演示用的隔离设置（同 App.ScreenshotDesign.cs），只改内存会被启动时的 Store.Changed 盖掉
        if (Enum.TryParse<Settings.ThemeMode>(Environment.GetEnvironmentVariable("PANE_THEME"), true, out var theme) && Store.Current.General.Theme != theme)
            Store.Save(Store.Current with { General = Store.Current.General with { Theme = theme } });
        string mode = Environment.GetEnvironmentVariable("PANE_DESIGN_CONFIRM") ?? "get";
        var host = agentConfirm ??= new AgentConfirmHost(this);
        var request = Pane.DesignData.AgentConfirmSample.Request(mode);
        if (mode == "queue") host.QueueChanged(2);
        _ = host.AskAsync(request, mode == "abort" ? new CancellationTokenSource(3000).Token : default).ContinueWith(t =>
        {
            // 演示：选了以后几秒再弹一次，方便反复截图
            if (Environment.GetEnvironmentVariable("PANE_DESIGN_CONFIRM_REPEAT") is { Length: > 0 })
                queue.TryEnqueue(() => _ = Task.Delay(1500).ContinueWith(_ => queue.TryEnqueue(DesignAgentConfirm)));
        }, TaskScheduler.Default);
    }
}
