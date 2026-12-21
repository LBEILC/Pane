// 设置窗口：Agent 接口的命令行入口、敏感识别、调用记录（设计负责人，PANE-98，任务 200 第六、八、九节、10.1）。
// 密钥库一组在 SettingsView.Agent.cs。分区从上到下：命令行 → 密钥库 → 敏感识别 → 调用记录。
// 调用记录只留底、不限制、只存本机：列表不显示任何明文（目标只有记录当时的说明：类型 · 来源应用 + kind hint、备忘录标题、密钥名字）。
// 补扫进度和新的调用记录可能很密：进度就地改那一行的字，状态变了才整页重建；正在输入时新记录先不重建，离开分区或下次重建时带上。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Localization;
using Pane.Views.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Pane.Views;

public sealed partial class SettingsView
{
    static bool AgentDemo => Environment.GetEnvironmentVariable("PANE_DEMO") == "1";
    // 演示模式没有真实服务，用 DesignData 的假数据
    IAgentHost? AgentHostNow => app.AgentHost ?? (AgentDemo ? AgentHostSample.Shared : null);
    IAgentCallLog? CallLog => app.AgentCallLog ?? (AgentDemo ? AgentCallLogSample.Shared : null);
    ISensitiveScan? ScanNow => app.SensitiveScan ?? (AgentDemo ? SensitiveScanSample.Shared : null);

    IAgentHost? hostHooked;
    IAgentCallLog? callsHooked;
    ISensitiveScan? scanHooked;     // 剪贴板能力重启会换一个补扫实例：每次建页时对一下
    int callsLimit = CallsPage;     // 调用记录显示多少条（「显示更早的记录」每次多 20 条，离开分区复原）
    const int CallsPage = 10, CallsMore = 20;
    bool callsArmed;                // 「清空调用记录」点过一次，3 秒内再点才清空
    TextBlock? scanDesc;            // 补扫那一行的说明和百分比：进度变了就地改字
    TextBlock? scanPercent;
    SensitiveScanStatus? scanShown;

    void HookAgentPanel()
    {
        if (AgentHostNow is { } host) { hostHooked = host; host.Changed += OnAgentHostChanged; }
        if (CallLog is { } log) { callsHooked = log; log.Changed += OnCallsChanged; }
    }

    void UnhookAgentPanel()
    {
        if (hostHooked != null) hostHooked.Changed -= OnAgentHostChanged;
        if (callsHooked != null) callsHooked.Changed -= OnCallsChanged;
        if (scanHooked != null) scanHooked.Changed -= OnScanChanged;
        hostHooked = null; callsHooked = null; scanHooked = null;
    }

    void HookScan()
    {
        var scan = ScanNow;
        if (ReferenceEquals(scan, scanHooked)) return;
        if (scanHooked != null) scanHooked.Changed -= OnScanChanged;
        scanHooked = scan;
        if (scan != null) scan.Changed += OnScanChanged;
    }

    // 可能在后台线程触发
    void OnAgentHostChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "agent") AgentLater(); });

    void OnCallsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "agent") AgentLater(); });

    // 补扫进度：状态没变就地改字（每批 200 条一次，可能很密），状态变了再整页重建
    void OnScanChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (current.Id != "agent" || sender is not ISensitiveScan scan) return;
        var state = scan.State;
        if (state.Status == scanShown && scanDesc is { IsLoaded: true } desc)
        {
            desc.Text = ScanText(state);
            if (scanPercent != null) scanPercent.Text = ScanPercent(state);
            return;
        }
        AgentLater();
    });

    // 正在输入（密钥表单、修改面板）时不整页重建，免得输入框被换掉丢了焦点；离开输入框后的下一次重建会带上
    void AgentLater()
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or PasswordBox) return;
        Later(0);
    }

    void ResetAgentPanel() { callsLimit = CallsPage; callsArmed = false; }

    // ================= 命令行 =================

    // pane.exe 位置（可复制）、命令服务状态、复制 skill；组说明一句话讲怎么让 AI 工具用起来
    void AgentCliGroup()
    {
        var host = AgentHostNow;
        if (host == null) return;
        var rows = new List<FrameworkElement>();
        if (NoticeRow("cli") is { } notice) rows.Add(notice);
        var path = Text(host.EntryPath, MonoProto);
        path.TextWrapping = TextWrapping.Wrap;
        path.IsTextSelectionEnabled = true;
        path.Margin = new Thickness(0, 2, 0, 0);
        var entryLabel = new StackPanel();
        entryLabel.Children.Add(Text(Strings.Settings_Agent_Entry, LabelProto));
        entryLabel.Children.Add(path);
        rows.Add(Row(entryLabel, Strings.Settings_Agent_EntryDescription, [IconButton("copy", Strings.Common_CopyPath, () => { AgentCopy(host.EntryPath); VaultNotify(Strings.Settings_Agent_PathCopied, "cli"); })]));
        // 状态胶囊只写「运行中 / 未运行」，系统给的原因可能很长，放说明行
        var status = Status(host.Listening, host.Listening ? Strings.Settings_Agent_PipeListening : Strings.Settings_Agent_PipeStopped);
        string pipeDesc = host.Listening ? Strings.Settings_Agent_PipeDescription
            : host.Problem is { Length: > 0 } problem ? string.Format(Strings.Settings_Agent_PipeProblem, problem.TrimEnd('。', '.')) : Strings.Settings_Agent_PipeRestart;
        rows.Add(Row(Strings.Settings_Agent_Pipe, pipeDesc, status));
        string skill = host.SkillText;
        var copy = Button(Strings.Settings_Agent_CopySkill, "copy", () => { AgentCopy(skill); VaultNotify(Strings.Settings_Agent_SkillCopied, "cli"); });
        Enable(copy, skill.Length > 0);
        rows.Add(Row(Strings.Settings_Agent_Skill, skill.Length > 0 ? Strings.Settings_Agent_SkillDescription : Strings.Settings_Agent_SkillMissing, copy));
        Group(Strings.Settings_Agent_Cli, rows.ToArray(), Strings.Settings_Agent_CliNote);
    }

    // 复制路径、skill：普通复制（不是密钥，进剪贴板历史也无妨）；演示实例不碰真实剪贴板，只出提示
    static void AgentCopy(string text)
    {
        if (AgentDemo) return;
        var data = new DataPackage();
        data.SetText(text);
        try { Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data); } catch (Exception) { }
    }

    // ================= 敏感识别 =================

    // 「高熵长串识别」开关（改了重扫全部历史）、补扫进度与结果、手动标记的说明
    void AgentSensitiveGroup()
    {
        HookScan();
        var rows = new List<FrameworkElement>
        {
            Row(Strings.Settings_Agent_Entropy, Strings.Settings_Agent_EntropyDescription, Switch(app.Store.Current.Agent.EntropyDetection, on =>
            {
                app.Store.Save(app.Store.Current with { Agent = app.Store.Current.Agent with { EntropyDetection = on } });
                // Restart 要等上一轮停下（会 Join 补扫线程），放到后台线程，界面不等
                if (ScanNow is { } scan) _ = Task.Run(scan.Restart);
            })),
            ScanRow(),
            Row(Strings.Settings_Agent_Manual, Strings.Settings_Agent_ManualDescription),
        };
        Group(Strings.Settings_Agent_Sensitive, rows.ToArray(), Strings.Settings_Agent_SensitiveNote);
    }

    FrameworkElement ScanRow()
    {
        scanDesc = null; scanPercent = null; scanShown = null;
        if (ScanNow is not { } scan) return Row(Strings.Settings_Agent_Scan, Strings.Settings_Agent_ScanUnavailable);
        var state = scan.State;
        scanShown = state.Status;
        var controls = new List<FrameworkElement>();
        if (state.Status == SensitiveScanStatus.Running)
        {
            var chip = Chip(ScanPercent(state));
            scanPercent = (TextBlock)chip.Child;
            controls.Add(chip);
        }
        else if (state.Status == SensitiveScanStatus.Failed)
        {
            controls.Add(Status(false, Strings.Settings_Agent_ScanFailed));
            controls.Add(Button(Strings.Common_Retry, null, () => _ = Task.Run(scan.Restart)));
        }
        else if (state.Status == SensitiveScanStatus.Done) controls.Add(Status(true, Strings.Settings_Agent_ScanDone));
        var row = Row(Strings.Settings_Agent_Scan, ScanText(state), controls);
        scanDesc = ((StackPanel)row.Children[0]).Children.OfType<TextBlock>().Skip(1).FirstOrDefault();
        return row;
    }

    static string ScanPercent(SensitiveScanState s) => s.Total > 0 ? $"{Math.Min(100, s.Scanned * 100 / s.Total)}%" : "0%";

    static string ScanText(SensitiveScanState s) => s.Status switch
    {
        SensitiveScanStatus.Running => string.Format(Strings.Settings_Agent_ScanRunning, s.Scanned.ToString("N0"), s.Total.ToString("N0"), s.Found),
        SensitiveScanStatus.Done when s.Total == 0 => Strings.Settings_Agent_ScanUpToDate,
        SensitiveScanStatus.Done => string.Format(Strings.Settings_Agent_ScanDoneDescription, s.Scanned.ToString("N0"), s.Found, s.FinishedAt is { } at ? AiWhen(at) : ""),
        SensitiveScanStatus.Failed => s.Problem is { Length: > 0 } p ? string.Format(Strings.Settings_Agent_ScanFailedDescription, s.Scanned.ToString("N0"), s.Total.ToString("N0"), p) : Strings.Settings_Agent_ScanFailed,
        _ => Strings.Settings_Agent_ScanIdle,
    };

    // ================= 调用记录 =================

    // 从新到旧，先显示 10 条，「显示更早的记录」每次多 20 条；最下面「清空调用记录」点两次。只读说明，不出明文
    void AgentCallsGroup()
    {
        var log = CallLog;
        if (log == null) return;
        int count = log.Count;
        var rows = new List<FrameworkElement>();
        if (NoticeRow("calls") is { } notice) rows.Add(notice);
        if (count == 0) rows.Add(Row(Strings.Settings_Agent_CallsEmpty, Strings.Settings_Agent_CallsEmptyDescription));
        else
        {
            var page = log.Page(callsLimit);
            foreach (var call in page) rows.Add(CallRow(call));
            if (page.Count < count)
                rows.Add(AddRow(Button(string.Format(Strings.Settings_Agent_CallsMore, Math.Min(CallsMore, count - page.Count)), "history", () => { callsLimit = page.Count + CallsMore; Later(0); })));
            var clear = Button(callsArmed ? Strings.Settings_Clipboard_ConfirmClear : Strings.Settings_Agent_CallsClear, "trash", () =>
            {
                if (!callsArmed)
                {
                    callsArmed = true; Later(0);
                    DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (callsArmed) { callsArmed = false; if (current.Id == "agent") Later(0); } });
                    return;
                }
                callsArmed = false;
                callsLimit = CallsPage;
                log.Clear();
                VaultNotify(Strings.Settings_Agent_CallsCleared, "calls");
            });
            rows.Add(Row(Strings.Settings_Agent_CallsClear, string.Format(Strings.Settings_Agent_CallsClearDescription, count), clear));
        }
        Group(Strings.Settings_Agent_Calls, rows.ToArray(), Strings.Settings_Agent_CallsNote);
    }

    // 一条：图块按命令的组（剪贴板 / 备忘录 / 密钥 / 其他）；标题是命令 + 调用方；下面一行是用到了什么和结果；行尾时间
    FrameworkElement CallRow(AgentCall call)
    {
        string group = call.Command.Split(' ')[0];
        string glyph = call.Result is "ok" ? group switch { "clip" => "clipboard", "memo" => "note", "secret" => "lock", _ => "terminal" } : "warn";
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        title.Children.Add(Text(call.Command, LabelProto));
        title.Children.Add(Chip(call.CallerLabel));
        var facts = new List<string>();
        if (call.Targets.Count > 0)
            facts.Add(call.Targets.Count == 1 ? call.Targets[0].Label : string.Format(Strings.Settings_Agent_CallTargets, call.Targets[0].Label, call.Targets.Count));
        if (call.Program is { Length: > 0 } program) facts.Add(string.Format(Strings.Settings_Agent_CallProgram, program));
        if (call.Count is { } n) facts.Add(string.Format(Strings.Settings_Agent_CallCount, n));
        if (call.Query is { Length: > 0 } query) facts.Add(string.Format(Strings.Settings_Agent_CallQuery, query));
        if (call.Result == "aborted") facts.Add(Strings.Settings_Agent_CallAborted);
        else if (call.Result != "ok") facts.Add(string.Format(Strings.Settings_Agent_CallFailed, call.Result));
        if (facts.Count == 0) facts.Add(Strings.Settings_Agent_CallNoTarget);
        var lead = ListRowIcon(new PaneIcon { Glyph = glyph, Width = 16, Height = 16, Foreground = call.Result is "ok" ? IconProto.Foreground : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xf5, 0xa5, 0x24)) });
        var row = ListRow(lead, title, string.Join(" · ", facts), false, Text(CallWhen(call.At), DescProto));
        // 说明可能很长（剪贴板来源 + kind hint）：一行放不下就截断，悬停看全
        if (row is Grid g && g.Children[1] is StackPanel text && text.Children[1] is TextBlock sub)
        {
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            sub.TextWrapping = TextWrapping.NoWrap;
            ToolTipService.SetToolTip(sub, sub.Text);
        }
        return row;
    }

    // 今天只写时分；今年写月日时分；更早带年
    static string CallWhen(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var now = DateTimeOffset.Now;
        return local.Date == now.Date ? local.ToString("HH:mm")
            : local.Year == now.Year ? local.ToString(Strings.Settings_Agent_CallDateFormat)
            : local.ToString("yyyy-MM-dd HH:mm");
    }
}
