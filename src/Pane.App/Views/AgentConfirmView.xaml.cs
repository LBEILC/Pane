using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Windows.Foundation;

namespace Pane.Views;

/// <summary>确认面板里的一行密钥：Service 已带后面的「 · 」，没有服务名时为空。</summary>
public sealed partial class AgentConfirmRow(string name, string service, string hint)
{
    public string Name { get; } = name;
    public string Service { get; } = service;
    public string Hint { get; } = hint;
}

// Agent 确认面板（设计负责人，PANE-100，任务 200 7.7）。一个请求一个面板：宿主（App.AgentConfirm.cs）建、显示，用户选了以后收起并释放。
// 选择只发一次（Chosen）：按钮、关闭按钮、到期限（TimedOut）、宿主取消（Aborted）；Esc 由 GlassPanel 直接收起，宿主在 Hiding 里按取消处理。
// 剩余秒数每 250 毫秒刷新一次，只在面板开着时跑。
public sealed partial class AgentConfirmView : UserControl, IPanelView, IDisposable
{
    public const double PanelWidth = 360;
    const double RowHeight = 40, RowGap = 4, Peek = 24;
    const int MaxRows = 4;
    // 列表高：最多 4 行；更多时再露出第五行的一半，看得出下面还有（不能让用户在没看到的情况下一起放行）
    static double ListHeight(int rows) => Math.Min(Math.Max(1, rows), MaxRows) * (RowHeight + RowGap) - RowGap + (rows > MaxRows ? Peek : 0);
    // 头 24 + 命令 18 + 列表上 10 + 底部说明上 10 + 说明 18 + 按钮上 10 + 按钮 28，再加上下内边距 14 + 14
    const double Chrome = 14 + 24 + 18 + 10 + 10 + 18 + 10 + 28 + 14;

    readonly AgentConfirmRequest request;
    readonly Func<DateTimeOffset> now;
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer clock;
    int waiting;
    bool chosen;

    /// <summary>用户（或期限、宿主）做了选择。只发一次，之后面板收起。</summary>
    public event EventHandler<AgentConfirmChoice>? Chosen;

    public AgentConfirmView(AgentConfirmRequest request, Func<DateTimeOffset>? now = null)
    {
        InitializeComponent();
        this.request = request;
        this.now = now ?? (() => DateTimeOffset.Now);
        string caller = string.IsNullOrWhiteSpace(request.CallerLabel) ? "unknown" : request.CallerLabel;
        TitleText.Text = string.Format(request.Command switch
        {
            "secret remove" => Strings.AgentConfirm_RemoveTitle,
            "secret add" => Strings.AgentConfirm_ReplaceTitle,
            "secret test" => Strings.AgentConfirm_TestTitle,
            _ => Strings.AgentConfirm_UseTitle,
        }, caller);
        ToolTipService.SetToolTip(TitleText, string.Join(" ← ", request.Caller));
        // 命令行：pane secret run · python.exe（run 加子程序名）。只有命令名和程序名，不出参数。
        CommandText.Text = "pane " + request.Command + (string.IsNullOrEmpty(request.Program) ? "" : " · " + request.Program);
        ToolTipService.SetToolTip(CloseButton, Strings.Common_Close);
        // 删除时「总是允许」没有意义（这一条马上就没了），只留「允许一次」「拒绝」
        AlwaysButton.Visibility = request.Command == "secret remove" ? Visibility.Collapsed : Visibility.Visible;
        SecretList.ItemsSource = request.Secrets.Select(s => new AgentConfirmRow(s.Name, string.IsNullOrEmpty(s.Service) ? "" : s.Service + " · ", s.Hint)).ToList();
        ListScroll.MaxHeight = ListHeight(request.Secrets.Count);
        clock = DispatcherQueue.CreateTimer();
        clock.Interval = TimeSpan.FromMilliseconds(250);
        clock.Tick += OnClock;
        Refresh();
    }

    /// <summary>排在这一个后面还在等的请求数（服务通知，宿主转到界面线程再调）。</summary>
    public void SetWaiting(int count) { waiting = Math.Max(0, count); Refresh(); }

    void OnClock(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => Tick();

    // 到期限就按超时收起（只在面板开着时检查，构造时不触发）
    void Tick()
    {
        if (!chosen && request.Deadline <= now()) { Choose(AgentConfirmChoice.TimedOut); return; }
        Refresh();
    }

    void Refresh()
    {
        var left = request.Deadline - now();
        int seconds = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds));
        string text = string.Format(Strings.AgentConfirm_Left, seconds);
        if (request.Secrets.Count > MaxRows) text = string.Format(Strings.AgentConfirm_Total, request.Secrets.Count) + " · " + text;
        if (waiting > 0) text += " · " + string.Format(Strings.AgentConfirm_Queued, waiting);
        FootText.Text = text;
    }

    /// <summary>做出选择（按钮、期限到、宿主取消）。只认第一次；之后请宿主收起面板。</summary>
    public void Choose(AgentConfirmChoice choice)
    {
        if (chosen) return;
        chosen = true;
        clock.Stop();
        Chosen?.Invoke(this, choice);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public bool HasChosen => chosen;

    void OnOnce(object sender, RoutedEventArgs e) => Choose(AgentConfirmChoice.AllowOnce);
    void OnAlways(object sender, RoutedEventArgs e) => Choose(AgentConfirmChoice.AlwaysAllow);
    void OnDeny(object sender, RoutedEventArgs e) => Choose(AgentConfirmChoice.Deny);
    void OnClose(object sender, RoutedEventArgs e) => Choose(AgentConfirmChoice.Canceled);

    // ---------------- IPanelView ----------------

    public Size PreferredSize => new(PanelWidth, Chrome + ListHeight(request.Secrets.Count));
    public event EventHandler<Size>? SizeRequested { add { } remove { } }
    public event EventHandler? CloseRequested;
    public UIElement? DragRegion => null;
    public void OnShowing(PanelShowContext context) { Tick(); if (!chosen) clock.Start(); }
    public void OnShown() { }
    public void OnHidden() => Dispose();
    // 计时器不参与 XAML 引用跟踪，不退订 Tick 会把视图留住；宿主销毁面板时也会调用
    public void Dispose() { clock.Stop(); clock.Tick -= OnClock; }
}
