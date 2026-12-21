// 设置窗口：Agent 接口（设计负责人，PANE-99，任务 200 第七、九节）。Agent 能力启用时才出现在导航里；
// 阶段一只有「密钥库」一组，阶段二加命令行、敏感识别、调用记录（PANE-98，SettingsView.AgentPanel.cs）。
// PANE-98 还给密钥库加了：读不出 vault.json 的提示（LoadProblem）、列表预检「无法读取」（CanReveal）、权限档位（直接用 / 用前确认）、
// 「测试」接通 TestAsync、值可以多行输入（私钥）。
// 列表行沿用 AI「外部 API Key」的写法（锁图块 + 名字 + 掩码 / 明文 + 说明；行尾 显示、复制、修改），修改在这一条下面就地展开，
// 添加顶替「添加密钥」那一行展开（Reveal），删除点两次。值只在添加和「替换值」时输入，列表只显示 hint（任务 200 6.5）。
// 剪贴板条目菜单的「存入密钥库」打开这里，表单同添加，值取自条目（AddFromClip，多片段时让用户选片段）。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Localization;
using Pane.Views.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // ================= Agent 接口 → 密钥库 =================

    // 演示模式没有真实服务（App.SecretVault 为 null），用 DesignData 的假数据
    ISecretVault? Vault => app.SecretVault ?? (Environment.GetEnvironmentVariable("PANE_DEMO") == "1" ? SecretVaultSample.Shared : null);
    ISecretVault? vaultHooked;

    // 本次打开设置期间点了「显示」的明文：点「隐藏」、离开这个分区、关窗时清掉，不在别处留副本
    readonly Dictionary<string, string> vaultShown = [];
    // 点「显示」「复制」时解不开的（Unreadable）：行上标「无法读取」，下面给「替换值」
    readonly HashSet<string> vaultUnreadable = [];
    string? vaultEditing;              // 正在修改的密钥 Id（在它下面展开）
    bool vaultAdding;                  // 「添加密钥」表单开着（含从剪贴板存入）
    ClipEntry? vaultClip;              // 从剪贴板存入的来源条目；null = 手动添加
    IReadOnlyList<SensitivePart>? vaultParts;   // 条目里的片段（只有元数据）；条目还没识别过时由 PartRequired 带回
    int? vaultPart;                    // 选中的片段编号（从 1 开始）
    bool? vaultRemoveClip;             // 用户拨过「存入后从剪贴板历史删除」才有值；null = 按默认规则
    string? vaultError;                // 最近一次失败的说明
    string? vaultErrorAt;              // 失败显示在哪：new（添加表单）、edit（修改面板）、list（列表底下）
    string? vaultNotice;
    string vaultNoticeAt = "vault";    // 提示显示在哪一组：cli（复制路径、skill）、vault、calls（清空调用记录）
    readonly HashSet<string> vaultChecked = [];   // 已预检过能否解开的（CanReveal）；增删改后重查
    readonly Dictionary<string, VaultTest> vaultTests = [];   // 各条「测试」的状态（本次打开设置期间）
    bool vaultMultiline;               // 值输入框切到多行（私钥）：添加表单和「替换值」共用，收起表单复原
    string? vaultArmed;                // 「删除」点过一次的 Id，3 秒内再点才删
    bool vaultFocusReplace;            // 打开修改面板时把焦点给「替换值」（从「无法读取」那一行进来）
    bool vaultScrollForm;              // 从剪贴板进来：表单开头（来源、片段）滚到上方，不滚到底
    VaultForm vaultForm = new();

    // 添加表单里正在填的内容（输入框重建后照样带回）
    sealed class VaultForm
    {
        public string Name = "", Value = "", Service = "", Endpoint = "", Note = "", Tags = "";
        public SecretType Type = SecretType.ApiKey;
        public string? NameFrom;       // 名字是从片段的变量名带出来的（换片段时跟着换；用户改过就不再动）
    }

    // 「测试」的一次结果：running 进行中；done 有结果；unavailable 服务还没接通（TestAsync 抛 NotSupportedException）；error 别的失败
    sealed record VaultTest(string State, SecretTestResult? Result = null, string? Error = null);

    void HookVault()
    {
        HookAgentPanel();   // 命令行、调用记录（SettingsView.AgentPanel.cs）
        if (Vault is not { } v) return;
        vaultHooked = v;
        v.Changed += OnVaultChanged;
        DesignAgentPreview();
    }

    void UnhookVault()
    {
        UnhookAgentPanel();
        if (vaultHooked != null) vaultHooked.Changed -= OnVaultChanged;
        vaultHooked = null;
        ForgetVaultValues();
    }

    // 增删改后触发，可能来自后台线程（Agent 的 pane secret add / remove）；能否解开要重查
    void OnVaultChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { vaultChecked.Clear(); if (current.Id == "agent") Later(0); });

    // 离开分区、关窗：显示过的明文不留；测试结果、预检、调用记录翻到的位置也复原
    void ForgetVaultValues() { vaultShown.Clear(); vaultChecked.Clear(); vaultTests.Clear(); ResetAgentPanel(); }

    static string VaultRowId(string id) => "secret:" + id;

    // 一组开头的提示行（复制、添加、删除、清空之后 3 秒）
    FrameworkElement? NoticeRow(string at) => vaultNotice is { } notice && vaultNoticeAt == at ? Row("", null, Status(true, notice)) : null;

    void RenderAgent()
    {
        AgentCliGroup();
        RenderVault();
        AgentSensitiveGroup();
        AgentCallsGroup();
    }

    void RenderVault()
    {
        var vault = Vault;
        var rows = new List<FrameworkElement>();
        if (NoticeRow("vault") is { } notice) rows.Add(notice);
        if (vault == null)
        {
            // 能力刚停用、分区还没从导航收起的那一下
            rows.Add(Row(Strings.Settings_Agent_Disabled, null));
            Group(Strings.Settings_Agent_Vault, rows.ToArray(), Strings.Settings_Agent_VaultNote);
            return;
        }
        var all = vault.All;
        // vault.json 读不出（被占用、没有权限）：和「还没有密钥」分开说，给「重试」（重新取列表时服务会再读一次）
        if (vault.LoadProblem is { } problem)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            label.Children.Add(new PaneIcon { Glyph = "warn", Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xf5, 0xa5, 0x24)) });
            label.Children.Add(Text(Strings.Settings_Agent_LoadFailed, LabelProto));
            rows.Add(Row(label, string.Format(Strings.Settings_Agent_LoadFailedDescription, problem.TrimEnd('。', '.')), [Button(Strings.Common_Retry, null, () => { vaultChecked.Clear(); Later(0); })]));
            Group(Strings.Settings_Agent_Vault, rows.ToArray(), Strings.Settings_Agent_VaultNote);
            return;
        }
        if (all.Count == 0) rows.Add(Row(Strings.Settings_Agent_Empty, Strings.Settings_Agent_EmptyDescription));
        // 预检能否解开（PANE-98）：列表一出来就标出「无法读取」，不用等点「显示」
        foreach (var s in all)
            if (vaultChecked.Add(s.Id) && !vault.CanReveal(s.Id)) vaultUnreadable.Add(s.Id);
        foreach (var s in all)
        {
            rows.Add(Appear(VaultRowId(s.Id), SecretRow(vault, s)));
            if (vaultEditing == s.Id) rows.Add(Reveal("vault-edit", SecretEditRows(vault, s)));
            else if (vaultUnreadable.Contains(s.Id)) rows.Add(UnreadableRow(s));
        }
        if (vaultError != null && vaultErrorAt == "list") rows.Add(Row(Strings.Common_NotSaved, null, Status(false, vaultError)));
        FrameworkElement AddButton() => AddRow(Button(Strings.Settings_Agent_Add, "plus", () => VaultPanel(() => StartVaultAdd(null))));
        rows.Add(vaultAdding ? Reveal("vault-new", NewSecretRows(vault), AddButton) : AddButton());
        Group(Strings.Settings_Agent_Vault, rows.ToArray(), Strings.Settings_Agent_VaultNote);
    }

    // 一条密钥：名字（解不开时加「无法读取」）；hint 或显示中的明文（等宽、可选中）；类型 · 服务名 · 最近使用。行尾：显示、复制、修改
    FrameworkElement SecretRow(ISecretVault vault, SecretInfo s)
    {
        bool bad = vaultUnreadable.Contains(s.Id);
        var row = new Grid { MinHeight = 64, Padding = new Thickness(14, 10, 14, 10), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lead = ListRowIcon(new PaneIcon { Glyph = "lock", Width = 16, Height = 16, Foreground = IconProto.Foreground });
        lead.VerticalAlignment = VerticalAlignment.Center;
        lead.Opacity = bad ? 0.5 : 1;
        row.Children.Add(lead);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        name.Children.Add(Text(s.Name, LabelProto));
        if (bad) name.Children.Add(Chip(Strings.Settings_Agent_Unreadable));
        text.Children.Add(name);
        bool shown = vaultShown.TryGetValue(s.Id, out var plain);
        text.Children.Add(new TextBlock
        {
            Text = shown ? plain : s.Hint, FontFamily = MonoProto.FontFamily, FontSize = MonoProto.FontSize, Foreground = shown ? LabelProto.Foreground : MonoProto.Foreground,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = shown,
        });
        var facts = new List<string> { SecretTypeText(s.Type) };
        if (s.Service is { Length: > 0 } service) facts.Add(service);
        if (s.Permission == SecretPermission.Confirm) facts.Add(Strings.Settings_Agent_PermissionConfirm);
        facts.Add(s.LastUsed is { } t ? string.Format(Strings.Settings_Ai_KeyLastUsed, AiWhen(t)) : Strings.Settings_Ai_KeyNeverUsed);
        text.Children.Add(Text(string.Join(" · ", facts), DescProto));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(IconButton(shown ? "eye-off" : "eye", shown ? Strings.Settings_Agent_HideValue : Strings.Settings_Agent_ShowValue, () =>
        {
            if (vaultShown.Remove(s.Id)) { Later(0); return; }
            if (VaultReveal(vault, s) is { } value) { vaultShown[s.Id] = value; Later(0); }
        }));
        tools.Children.Add(IconButton("copy", Strings.Settings_Agent_CopyValue, () =>
        {
            if (VaultReveal(vault, s) is not { } value) return;
            VaultCopy(value);
            VaultNotify(Strings.Settings_Account_Copied);
        }));
        tools.Children.Add(IconButton("pencil", Strings.Settings_Agent_EditSecret, () =>
        {
            if (vaultEditing == s.Id) Collapse("vault-edit", () => { vaultEditing = null; VaultClearError(); Render(); });
            else VaultPanel(() => { vaultEditing = s.Id; vaultArmed = null; revealKey = "vault-edit"; });
        }));
        Grid.SetColumn(tools, 2);
        row.Children.Add(tools);
        return row;
    }

    // 解不开的那一条下面：说明原因（多半是便携版换了电脑），给「替换值」
    FrameworkElement UnreadableRow(SecretInfo s)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(new PaneIcon { Glyph = "warn", Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xf5, 0xa5, 0x24)) });
        label.Children.Add(Text(Strings.Settings_Agent_Unreadable, LabelProto));
        return Row(label, Strings.Settings_Agent_UnreadableMessage,
            [Button(Strings.Settings_Agent_ReplaceValue, null, () => VaultPanel(() => { vaultEditing = s.Id; vaultArmed = null; vaultFocusReplace = true; revealKey = "vault-edit"; }))]);
    }

    // 修改：名称、类型、服务名、服务地址、说明、标签（离开输入框或回车保存）；替换值；测试（阶段二）；删除（点两次）+ 完成
    IEnumerable<FrameworkElement> SecretEditRows(ISecretVault vault, SecretInfo s)
    {
        string? Save(Func<SecretDraft, SecretDraft> change)
        {
            try { vault.Update(s.Id, change(new SecretDraft(s.Name, s.Type, s.Service, s.Description, s.Endpoint, s.Tags, s.Permission))); return null; }
            catch (Exception e) { return VaultErrorText(e); }
        }
        yield return Row(Strings.Settings_Agent_Name, Strings.Settings_Agent_NameDescription, VaultCommitField("OPENAI_API_KEY", 220, s.Name, v =>
            ValidSecretName(v) ? Save(d => d with { Name = v }) : Strings.Settings_Agent_NameInvalid, maxLength: 64));
        yield return Row(Strings.Settings_Agent_Type, null, SecretTypeSeg(s.Type, t => { vaultError = Save(d => d with { Type = t }); vaultErrorAt = "edit"; Later(); }));
        // 权限档位（阶段二，任务 200 7.7）：直接用（默认）/ 用前确认，走 Update
        yield return Row(Strings.Settings_Agent_Permission, Strings.Settings_Agent_PermissionDescription,
            Seg([(nameof(SecretPermission.Direct), Strings.Settings_Agent_PermissionDirect), (nameof(SecretPermission.Confirm), Strings.Settings_Agent_PermissionConfirm)], s.Permission.ToString(),
                v => { vaultError = Save(d => d with { Permission = Enum.Parse<SecretPermission>(v) }); vaultErrorAt = "edit"; Later(); }));
        yield return Row(Strings.Settings_Agent_Service, Strings.Settings_Agent_ServiceDescription, VaultCommitField("OpenAI", 220, s.Service ?? "", v => Save(d => d with { Service = v })));
        yield return Row(Strings.Settings_Agent_Endpoint, Strings.Settings_Agent_EndpointDescription, VaultCommitField("https://api.openai.com/v1", 260, s.Endpoint ?? "", v =>
            v.Length == 0 || ValidEndpoint(v) ? Save(d => d with { Endpoint = v }) : Strings.Settings_Agent_EndpointInvalid));
        yield return Row(Strings.Settings_Agent_Note, Strings.Settings_Agent_NoteDescription, VaultCommitField(Strings.Settings_Agent_NotePlaceholder, 260, s.Description ?? "", v => Save(d => d with { Description = v }), maxLength: 200));
        yield return Row(Strings.Settings_Agent_Tags, Strings.Settings_Agent_TagsDescription, VaultCommitField("ai", 220, string.Join(", ", s.Tags), v => Save(d => d with { Tags = SplitTags(v) })));
        // 替换值：输入框只在要换的时候用，替换后清空；成功后去掉「无法读取」
        string replacement = "";
        void Replace()
        {
            if (VaultValueProblem(replacement) is { } problem) { vaultError = problem; vaultErrorAt = "edit"; Later(0); return; }
            try
            {
                vault.ReplaceValue(s.Id, replacement);
                vaultUnreadable.Remove(s.Id); vaultShown.Remove(s.Id); VaultClearError();
                VaultNotify(string.Format(Strings.Settings_Agent_Replaced, s.Name));
            }
            catch (Exception e) { vaultError = VaultErrorText(e); vaultErrorAt = "edit"; Later(0); }
        }
        var box = VaultValueBox(220, "", v => replacement = v, Replace, focus: vaultFocusReplace);
        vaultFocusReplace = false;
        yield return Row(Strings.Settings_Agent_ReplaceValue, vaultMultiline ? Strings.Settings_Agent_MultilineDescription : Strings.Settings_Agent_ReplaceValueDescription,
            box, MultilineToggle(), Button(Strings.Settings_Agent_Replace, null, Replace));
        yield return SecretTestRow(vault, s);
        if (vaultError != null && vaultErrorAt == "edit") yield return Row(Strings.Common_NotSaved, null, Status(false, vaultError));
        bool armed = vaultArmed == s.Id;
        var delete = Button(armed ? Strings.Settings_Ai_ConfirmDeleteEndpoint : Strings.Common_Delete, "trash", () =>
        {
            if (vaultArmed != s.Id)
            {
                vaultArmed = s.Id; Later(0);
                DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (vaultArmed == s.Id) { vaultArmed = null; if (current.Id == "agent") Later(0); } });
                return;
            }
            vaultArmed = null;
            try
            {
                vault.Delete(s.Id);
                vaultShown.Remove(s.Id); vaultUnreadable.Remove(s.Id);
                Collapse("vault-edit", () => { vaultEditing = null; VaultClearError(); Render(); });
                VaultNotify(string.Format(Strings.Settings_Agent_Deleted, s.Name));
            }
            catch (Exception e) { vaultError = VaultErrorText(e); vaultErrorAt = "edit"; Later(0); }
        });
        yield return Row(Strings.Settings_Agent_Delete, Strings.Settings_Agent_DeleteDescription, delete,
            Button(Strings.Common_Done, null, () => Collapse("vault-edit", () => { vaultEditing = null; VaultClearError(); Render(); })));
    }

    // 添加 / 从剪贴板存入：名称（必填）、值（手动添加才有）、类型、服务名、服务地址、说明、标签；从剪贴板时多出来源、片段、存入后删除
    IEnumerable<FrameworkElement> NewSecretRows(ISecretVault vault)
    {
        var f = vaultForm;
        if (vaultClip is { } clip)
        {
            var parts = vaultParts ?? [];
            var chosen = vaultPart is { } p ? parts.FirstOrDefault(x => x.Index == p) : parts.Count == 1 ? parts[0] : null;
            // 来源：来源程序 · 选中片段（或整条）的 hint；多个片段还没选时只写来源程序
            string source = chosen != null ? string.Format(Strings.Settings_Agent_FromClipDescription, clip.Source, chosen.Hint)
                : parts.Count > 1 ? clip.Source : string.Format(Strings.Settings_Agent_FromClipDescription, clip.Source, clip.Sensitivity?.Hint ?? "••••");
            var from = Row(Strings.Settings_Agent_FromClip, source);
            if (vaultScrollForm)
            {
                // 等展开落定再滚：来源和片段要先看到，名称框获得焦点时只做最小滚动
                vaultScrollForm = false;
                from.Loaded += (_, _) => DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(300);
                    if (!from.IsLoaded || Scroller.Content is not UIElement content) return;
                    double y = from.TransformToVisual(content).TransformPoint(default).Y;
                    Scroller.ChangeView(null, Math.Max(0, y - 72), null, false);   // 上面留一行列表，看得出存进的是哪个密钥库
                });
            }
            yield return from;
            if (parts.Count > 1)
            {
                // 片段：一排标签（同 AI 服务商），选中的主题色描边；只给编号或变量名 + hint，不出明文
                var chips = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Margin = new Thickness(14, 0, 14, 10) };
                foreach (var part in parts)
                {
                    var chip = Chip(string.Format(Strings.Settings_Agent_PartChip, part.Label ?? part.Index.ToString(), part.Hint));
                    chip.Height = PaneTokens.ControlSm;
                    chip.CornerRadius = new CornerRadius(PaneTokens.ControlSm / 2);
                    if (part.Index == vaultPart) chip.BorderBrush = Accent();
                    else chip.Tapped += (_, _) => { PickVaultPart(part); Later(0); };
                    chips.Children.Add(chip);
                }
                var stack = new StackPanel();
                stack.Children.Add(Row(Strings.Settings_Agent_Part, string.Format(Strings.Settings_Agent_PartDescription, parts.Count)));
                stack.Children.Add(chips);
                yield return stack;
            }
            bool removeDefault = parts.Count <= 1;
            yield return Row(Strings.Settings_Agent_RemoveClip, removeDefault ? Strings.Settings_Agent_RemoveClipDescription : Strings.Settings_Agent_RemoveClipKeepDescription,
                Switch(vaultRemoveClip ?? removeDefault, v => vaultRemoveClip = v));
        }
        var name = Field("OPENAI_API_KEY", 220);
        name.Text = f.Name;
        name.MaxLength = 64;
        name.TextChanged += (_, _) => { if (name.Text != f.Name) { f.Name = name.Text; f.NameFrom = null; } };
        name.Loaded += (_, _) => { if (f.Name.Length == 0) name.Focus(FocusState.Programmatic); };
        yield return Row(Strings.Settings_Agent_Name, Strings.Settings_Agent_NameDescription, Wrap(name));
        if (vaultClip == null)
            yield return Row(Strings.Settings_Agent_Value, vaultMultiline ? Strings.Settings_Agent_MultilineDescription : Strings.Settings_Agent_ValueDescription,
                VaultValueBox(220, f.Value, v => f.Value = v, () => SubmitVaultForm(vault)), MultilineToggle());
        yield return Row(Strings.Settings_Agent_Type, null, SecretTypeSeg(f.Type, t => f.Type = t));
        yield return Row(Strings.Settings_Agent_Service, Strings.Settings_Agent_ServiceDescription, VaultFormField("OpenAI", 220, f.Service, v => f.Service = v));
        yield return Row(Strings.Settings_Agent_Endpoint, Strings.Settings_Agent_EndpointDescription, VaultFormField("https://api.openai.com/v1", 260, f.Endpoint, v => f.Endpoint = v));
        yield return Row(Strings.Settings_Agent_Note, Strings.Settings_Agent_NoteDescription, VaultFormField(Strings.Settings_Agent_NotePlaceholder, 260, f.Note, v => f.Note = v, maxLength: 200));
        yield return Row(Strings.Settings_Agent_Tags, Strings.Settings_Agent_TagsDescription, VaultFormField("ai", 220, f.Tags, v => f.Tags = v));
        if (vaultError != null && vaultErrorAt == "new") yield return Row(Strings.Common_NotSaved, null, Status(false, vaultError));
        yield return Row("", null, Button(Strings.Common_Cancel, null, CloseVaultForm),
            RowPrimary(vaultClip == null ? Strings.Settings_Agent_Create : Strings.Settings_Agent_Store, () => SubmitVaultForm(vault)));
    }

    /// <summary>剪贴板条目菜单「存入密钥库」（App.SaveClipToVault）：打开存入表单，值取自这一条。</summary>
    public void StartVaultFromClip(ClipEntry entry)
    {
        if (current.Id != "agent") return;   // 分区没出来（能力停用）
        void Open() { StartVaultAdd(entry); Render(); }
        if (vaultAdding) Collapse("vault-new", () => { vaultAdding = false; Open(); });
        else if (vaultEditing != null) Collapse("vault-edit", () => { vaultEditing = null; Open(); });
        else Open();
    }

    void StartVaultAdd(ClipEntry? clip)
    {
        vaultAdding = true; vaultClip = clip; vaultForm = new(); vaultPart = null; vaultRemoveClip = null; vaultScrollForm = clip != null;
        VaultClearError();
        vaultParts = clip?.Sensitivity is { Sensitive: true } s ? s.Parts : null;
        if (vaultParts is { Count: 1 } one) PickVaultPart(one[0]);
        revealKey = "vault-new";
    }

    // 选片段：变量名合规时带进名称（用户自己填过的不动），类型按片段的 kind 推（契约 SecretTypes.FromKind，同服务）
    void PickVaultPart(SensitivePart part)
    {
        var f = vaultForm;
        vaultPart = part.Index;
        if ((f.Name.Length == 0 || f.NameFrom != null) && part.Label is { } label && ValidSecretName(label)) { f.Name = label; f.NameFrom = label; }
        f.Type = SecretTypes.FromKind(part.Kind);
    }

    void CloseVaultForm() => Collapse("vault-new", () => { vaultAdding = false; vaultClip = null; vaultParts = null; vaultMultiline = false; VaultClearError(); Render(); });

    void SubmitVaultForm(ISecretVault vault)
    {
        var f = vaultForm;
        string name = f.Name.Trim();
        string? problem = !ValidSecretName(name) ? Strings.Settings_Agent_NameInvalid
            : f.Endpoint.Trim() is { Length: > 0 } endpoint && !ValidEndpoint(endpoint) ? Strings.Settings_Agent_EndpointInvalid
            : vaultClip == null ? VaultValueProblem(f.Value)
            : vaultParts is { Count: > 1 } && vaultPart == null ? Strings.Settings_Agent_PartRequired : null;
        if (problem != null) { vaultError = problem; vaultErrorAt = "new"; Later(0); return; }
        var draft = new SecretDraft(name, f.Type, f.Service, f.Note, f.Endpoint, SplitTags(f.Tags));
        try
        {
            SecretInfo made;
            bool removed = false;
            if (vaultClip is { } clip)
            {
                // 删没删以服务的结果为准（PANE-98：AddFromClip 带回 ClipRemoved）
                var saved = vault.AddFromClip(draft, clip.Id, vaultPart, vaultRemoveClip);
                made = saved.Secret;
                removed = saved.ClipRemoved;
            }
            else made = vault.Add(draft, f.Value);
            f.Value = "";
            Collapse("vault-new", () =>
            {
                vaultAdding = false; vaultClip = null; vaultParts = null; vaultMultiline = false; VaultClearError();
                appearing.Add(VaultRowId(made.Id));
                Render();
            });
            VaultNotify(string.Format(vaultClip == null ? Strings.Settings_Agent_Added : removed ? Strings.Settings_Agent_StoredRemoved : Strings.Settings_Agent_Stored, made.Name));
        }
        catch (SecretVaultException e) when (e.Problem is SecretProblem.PartRequired or SecretProblem.PartNotFound && e.Parts is { Count: > 0 } parts)
        {
            // 条目还没识别过（补扫没到）时这里才知道有几个片段：列出来让用户选
            vaultParts = parts; vaultPart = null;
            vaultError = VaultErrorText(e); vaultErrorAt = "new";
            Later(0);
        }
        catch (Exception e) { vaultError = VaultErrorText(e); vaultErrorAt = "new"; Later(0); }
    }

    // 新建、修改同一时间只开一个：先把开着的收回去，再打开这个（同 AI 外部 API Key）
    void VaultPanel(Action open)
    {
        void Go() { VaultClearError(); vaultMultiline = false; open(); Render(); }
        if (vaultAdding) Collapse("vault-new", () => { vaultAdding = false; vaultClip = null; vaultParts = null; Go(); });
        else if (vaultEditing != null) Collapse("vault-edit", () => { vaultEditing = null; Go(); });
        else Go();
    }

    // 取明文（「显示」「复制」）：解不开记进 vaultUnreadable，行上标出来
    string? VaultReveal(ISecretVault vault, SecretInfo s)
    {
        try
        {
            var value = vault.Reveal(s.Id);
            if (vaultUnreadable.Remove(s.Id)) Later(0);
            return value;
        }
        catch (SecretVaultException e) when (e.Problem == SecretProblem.Unreadable) { vaultUnreadable.Add(s.Id); Later(0); }
        catch (Exception e) { vaultError = VaultErrorText(e); vaultErrorAt = vaultEditing == s.Id ? "edit" : "list"; Later(0); }
        return null;
    }

    // 复制明文：标成「不进剪贴板历史、不漫游」，Pane 自己的剪贴板历史（遵守标记时）和 Windows 剪贴板历史都不记
    static void VaultCopy(string text)
    {
        if (Environment.GetEnvironmentVariable("PANE_DEMO") == "1") return;   // 演示实例不碰真实剪贴板，只出「已复制」提示
        var data = new DataPackage();
        data.SetText(text);
        try { Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }); }
        catch (Exception) { }
    }

    void VaultNotify(string text, string at = "vault")
    {
        vaultNotice = text; vaultNoticeAt = at; Later(0);
        DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (vaultNotice == text) { vaultNotice = null; if (current.Id == "agent") Later(0); } });
    }

    void VaultClearError() { vaultError = null; vaultErrorAt = null; }

    // 服务的失败说法换成界面的（命令行文案带 --part、参数 NAME、条目 id 这类，界面不用）
    static string VaultErrorText(Exception e) => e switch
    {
        SecretVaultException v => v.Problem switch
        {
            SecretProblem.InvalidName => Strings.Settings_Agent_NameInvalid,
            SecretProblem.NameTaken => string.Format(Strings.Settings_Agent_NameTaken, NameFromMessage(v)),
            SecretProblem.ValueTooShort => Strings.Settings_Agent_ValueTooShort,
            SecretProblem.ValueTooLong => Strings.Settings_Agent_ValueTooLong,
            SecretProblem.InvalidEndpoint => Strings.Settings_Agent_EndpointInvalid,
            SecretProblem.NotFound => Strings.Settings_Agent_NotFound,
            SecretProblem.ClipNotFound => Strings.Settings_Agent_ClipNotFound,
            SecretProblem.ClipNotText => Strings.Settings_Agent_ClipNotText,
            SecretProblem.PartRequired => Strings.Settings_Agent_PartRequired,
            SecretProblem.PartNotFound => Strings.Settings_Agent_PartNotFound,
            SecretProblem.Unreadable => Strings.Settings_Agent_UnreadableMessage,
            SecretProblem.ValueHasNul => Strings.Settings_Agent_ValueInvalid,   // 界面已先拦下，兜底
            SecretProblem.DescriptionTooLong => Strings.Settings_Agent_NoteTooLong,   // 输入框限 200 字，兜底
            _ => v.Message,   // Storage：「保存失败：系统给的原因」
        },
        InvalidOperationException => Strings.Settings_Agent_Disabled,
        ArgumentException => Strings.Settings_SaveInvalid,
        _ => App.FailureReason(e) ?? Strings.Settings_SaveFailed,
    };

    // 重名的说法要带名字：服务的 message 是「已有名为 X 的密钥」，名字是其中唯一一段变量名写法的文字
    static string NameFromMessage(SecretVaultException e)
    {
        var m = System.Text.RegularExpressions.Regex.Match(e.Message, "[A-Za-z_][A-Za-z0-9_]{0,63}");
        return m.Success ? m.Value : "";
    }

    // 值的要求（任务 200 5.4）：去掉首尾空白后 8～16384 个字符，不含 NUL。先在界面拦下，服务只当兜底
    static string? VaultValueProblem(string value)
    {
        var v = value.Trim();
        if (v.Length == 0) return Strings.Settings_Agent_ValueRequired;
        if (v.Contains('\0')) return Strings.Settings_Agent_ValueInvalid;
        if (v.Length < 8) return Strings.Settings_Agent_ValueTooShort;
        if (v.Length > 16384) return Strings.Settings_Agent_ValueTooLong;
        return null;
    }

    // 名字规则同服务（任务 200 5.4）：^[A-Za-z_][A-Za-z0-9_]{0,63}$
    static bool ValidSecretName(string name) =>
        name.Length is > 0 and <= 64 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    static bool ValidEndpoint(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    // 标签：逗号（全角、半角）或顿号分隔，去空、去重
    static IReadOnlyList<string> SplitTags(string text) =>
        text.Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    static string SecretTypeText(SecretType type) => type switch
    {
        SecretType.ApiKey => Strings.Settings_Agent_TypeApiKey,
        SecretType.Token => Strings.Settings_Agent_TypeToken,
        SecretType.Webhook => Strings.Settings_Agent_TypeWebhook,
        SecretType.ConnectionString => Strings.Settings_Agent_TypeConnection,
        _ => Strings.Settings_Agent_TypeOther,
    };

    PaneSegmented SecretTypeSeg(SecretType value, Action<SecretType> changed) =>
        Seg([.. new[] { SecretType.ApiKey, SecretType.Token, SecretType.Webhook, SecretType.ConnectionString, SecretType.Other }.Select(t => (t.ToString(), SecretTypeText(t)))],
            value.ToString(), v => changed(Enum.Parse<SecretType>(v)));

    // 修改面板的输入框：离开或回车时提交；commit 返回 null 表示保存成功，否则是要显示的错误
    Border VaultCommitField(string placeholder, double width, string value, Func<string, string?> commit, int maxLength = 0)
    {
        var box = Field(placeholder, width);
        box.Text = value;
        if (maxLength > 0) box.MaxLength = maxLength;
        void Commit()
        {
            var v = box.Text.Trim();
            if (v == value) return;
            vaultError = commit(v); vaultErrorAt = "edit";
            Later(0);
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
        return Wrap(box);
    }

    // 添加表单的输入框：只记下内容，点「添加」时一起交
    Border VaultFormField(string placeholder, double width, string value, Action<string> changed, int maxLength = 0)
    {
        var box = Field(placeholder, width);
        box.Text = value;
        if (maxLength > 0) box.MaxLength = maxLength;
        box.TextChanged += (_, _) => changed(box.Text);
        return Wrap(box);
    }

    // 值的输入框：密码框（不显示明文），同 AI 的 API Key 框
    Border VaultPassword(string placeholder, double width, string value, Action<string> changed, Action enter, bool focus = false)
    {
        var box = new PasswordBox
        {
            Password = value, PlaceholderText = placeholder, Width = width, Height = PaneTokens.ControlMd, Padding = new Thickness(10, 6, 10, 0),
            FontFamily = SmallStrongProto.FontFamily, FontSize = SmallStrongProto.FontSize, MaxLength = 16384,
        };
        box.PasswordChanged += (_, _) => changed(box.Password);
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { enter(); e.Handled = true; } };
        if (focus) box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.StartBringIntoView(); };
        return new Border
        {
            Child = box, CornerRadius = new CornerRadius(((CornerRadius)Application.Current.Resources["PaneRadiusControl"]).TopLeft),
            Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        };
    }

    // 值的输入框：平时是密码框（不显示明文）；切到多行（私钥）时是等宽多行文本框，回车换行、不提交，内容可见
    Border VaultValueBox(double width, string value, Action<string> changed, Action enter, bool focus = false)
    {
        if (!vaultMultiline) return VaultPassword(Strings.Settings_Agent_ValuePlaceholder, width, value, changed, enter, focus);
        // AcceptsReturn 要先于 Text 设：反过来赋值时只留第一行
        var box = new TextBox
        {
            AcceptsReturn = true, Text = value, PlaceholderText = Strings.Settings_Agent_MultilinePlaceholder, Width = width + 40, Height = 112, Padding = new Thickness(10, 6, 10, 6),
            TextWrapping = TextWrapping.Wrap, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            FontFamily = MonoProto.FontFamily, FontSize = MonoProto.FontSize, MaxLength = 16384,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        // 多行框读回来的换行是 \r，私钥要 \n 才能用
        box.TextChanged += (_, _) => changed(box.Text.Replace("\r\n", "\n").Replace('\r', '\n'));
        box.Loaded += (_, _) => { if (focus || vaultMultilineFocus) { vaultMultilineFocus = false; box.Focus(FocusState.Programmatic); box.StartBringIntoView(); } };
        return Wrap(box);
    }

    bool vaultMultilineFocus;

    // 「多行」开关按钮：私钥这类多行内容在密码框里粘不进换行。切换时已填的内容带过去（换行在密码框里会丢，所以从多行切回单行时清空）
    FrameworkElement MultilineToggle()
    {
        var b = Button(vaultMultiline ? Strings.Settings_Agent_SingleLine : Strings.Settings_Agent_Multiline, null, () =>
        {
            vaultMultiline = !vaultMultiline;
            if (!vaultMultiline && vaultForm.Value.Contains('\n')) vaultForm.Value = "";
            vaultMultilineFocus = vaultMultiline;
            Later(0);
        });
        return b;
    }

    // 测试（任务 200 5.4 secret test 表，阶段二 TestAsync）：同 AI「测试连接」那一行。结果写在说明里，状态图标在按钮左边；
    // 服务还没接通（NotSupportedException）时照旧显示「暂不支持」、按钮停用
    FrameworkElement SecretTestRow(ISecretVault vault, SecretInfo s)
    {
        vaultTests.TryGetValue(s.Id, out var test);
        var button = Button(test?.State == "running" ? Strings.Settings_Agent_Testing : Strings.Common_Test, null, () => _ = RunSecretTest(vault, s));
        Enable(button, test?.State is not ("running" or "unavailable"));
        if (test == null) return Row(Strings.Settings_Ai_TestConnection, Strings.Settings_Agent_TestDescription, button);
        if (test.State == "running") return Row(Strings.Settings_Ai_TestConnection, Strings.Settings_Agent_TestDescription, button);
        if (test.State == "unavailable") return Row(Strings.Settings_Ai_TestConnection, Strings.Settings_Agent_TestUnavailable, button);
        if (test.State == "error") return Row(Strings.Settings_Ai_TestConnection, Strings.Settings_Agent_TestDescription, Status(false, test.Error ?? Strings.Settings_SaveFailed), button);
        var r = test.Result!;
        string ms = ((int)r.Elapsed.TotalMilliseconds).ToString();
        var (ok, text) = r.Status switch
        {
            SecretTestStatus.Valid => (true, string.Format(Strings.Settings_Agent_TestValid, r.HttpStatus, ms)),
            SecretTestStatus.Rejected => (false, string.Format(Strings.Settings_Agent_TestRejected, r.HttpStatus)),
            SecretTestStatus.Unknown => (false, string.Format(Strings.Settings_Agent_TestUnknown, r.HttpStatus)),
            SecretTestStatus.Unreachable => (false, r.Message is { Length: > 0 } m ? string.Format(Strings.Settings_Agent_TestUnreachable, m) : Strings.Settings_Agent_TestUnreachableNoReason),
            _ => (false, Strings.Settings_Agent_TestUnsupported),
        };
        // 说明写实际发出的请求（不含 Key），看得出测的是哪个服务；不支持测试的提示填写服务地址
        string desc = r.Target is { Length: > 0 } target ? target : r.Status == SecretTestStatus.Unsupported ? Strings.Settings_Agent_TestUnsupportedHint : Strings.Settings_Agent_TestDescription;
        var row = Row(Strings.Settings_Ai_TestConnection, desc, Status(ok, text), button);
        if (r.Target is { Length: > 0 } && ((StackPanel)row.Children[0]).Children.OfType<TextBlock>().Skip(1).FirstOrDefault() is { } line)
        {
            line.FontFamily = MonoProto.FontFamily;
            line.FontSize = MonoProto.FontSize;
        }
        return row;
    }

    async Task RunSecretTest(ISecretVault vault, SecretInfo s)
    {
        vaultTests[s.Id] = new("running");
        Later(0);
        VaultTest result;
        try { result = new("done", await vault.TestAsync(s.Id, CancellationToken.None)); }
        catch (NotSupportedException) { result = new("unavailable"); }
        catch (Exception e) { result = new("error", Error: VaultErrorText(e)); }
        // 关窗、离开分区后不再改（ForgetVaultValues 清掉了这一条就说明已经离开过）
        if (!vaultTests.TryGetValue(s.Id, out var now) || now.State != "running") return;
        vaultTests[s.Id] = result;
        if (current.Id == "agent") Later(0);
    }

    // 设计预览（只在演示模式）：PANE_DESIGN_AGENT 就地打开各状态，配合 PANE_DESIGN_SETTINGS=agent 截图
    //   add 添加表单；add-error 名称不合规；storage 添加时存储失败；edit 修改面板；delete 删除点过一次；shown 显示明文；
    //   unreadable 解不开；unreadable-edit 解不开后打开修改；clip 从剪贴板存入（多片段，未选）；clip-part 选了第 2 个片段；
    //   clip-single 单个 key 的条目；notice 刚添加完的提示
    //   （PANE-98）load-failed vault.json 读不出；permission 修改面板、档位是用前确认；multiline 添加表单切到多行；
    //   test-valid / test-rejected / test-unknown / test-unreachable / test-unsupported / test-running / test-unavailable「测试」各结果；
    //   cli-problem 命令服务没在听；scan-running / scan-failed / scan-idle 补扫各状态；calls-empty / calls-more / calls-clear 调用记录
    void DesignAgentPreview()
    {
        if (Environment.GetEnvironmentVariable("PANE_DEMO") != "1" || Environment.GetEnvironmentVariable("PANE_DESIGN_AGENT") is not { Length: > 0 } mode) return;
        var vault = SecretVaultSample.Shared;
        ClipEntry? Clip(int parts) => ClipboardSample.Current?.Snapshot().FirstOrDefault(e => e.Sensitivity?.Parts.Count == parts);
        switch (mode)
        {
            case "add": StartVaultAdd(null); break;
            case "add-error":
                StartVaultAdd(null); vaultForm.Name = "openai key"; vaultForm.Value = "sk-proj-DEMO";
                vaultError = Strings.Settings_Agent_NameInvalid; vaultErrorAt = "new"; break;
            case "storage":
                StartVaultAdd(null); vaultForm.Name = "OPENAI_API_KEY"; vaultForm.Value = "sk-proj-DEMO0000fakeKEYforPaneUIonly0000ab12"; vaultForm.Service = "OpenAI";
                try { vault.Add(new SecretDraft("OPENAI_KEY_2"), vaultForm.Value); } catch (Exception e) { vaultError = VaultErrorText(e); vaultErrorAt = "new"; }
                break;
            case "edit": vaultEditing = "sec_demo_openai"; break;
            case "delete": vaultEditing = "sec_demo_openai"; vaultArmed = "sec_demo_openai"; break;
            case "shown": vaultShown["sec_demo_openai"] = vault.Reveal("sec_demo_openai"); break;
            case "unreadable": vaultUnreadable.Add("sec_demo_github"); break;
            case "unreadable-edit": vaultUnreadable.Add("sec_demo_github"); vaultEditing = "sec_demo_github"; vaultFocusReplace = true; break;
            case "clip" or "clip-part" when Clip(3) is { } multi:
                StartVaultAdd(multi);
                if (mode == "clip-part") PickVaultPart(multi.Sensitivity!.Parts[1]);
                break;
            case "clip-single" when Clip(1) is { } single: StartVaultAdd(single); break;
            case "notice": vaultNotice = string.Format(Strings.Settings_Agent_Added, "OPENAI_API_KEY"); break;
            case "permission":
                vault.Update("sec_demo_deepseek", new SecretDraft("DEEPSEEK_API_KEY", SecretType.ApiKey, "DeepSeek", null, "https://api.deepseek.com/v1", ["ai"], SecretPermission.Confirm));
                vaultEditing = "sec_demo_deepseek"; break;
            case "multiline": StartVaultAdd(null); vaultMultiline = true; vaultForm.Name = "DEPLOY_KEY"; vaultForm.Type = SecretType.Other;
                vaultForm.Value = "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW\nDEMO0000fakeKEYforPaneUIonly0000DEMO0000fakeKEYforPaneUIonly00\n-----END OPENSSH PRIVATE KEY-----"; break;
            case "test-valid" or "test-rejected" or "test-unknown" or "test-unreachable" or "test-unsupported" or "test-running" or "test-unavailable":
            {
                var (id, test) = mode switch
                {
                    "test-valid" => ("sec_demo_openai", new VaultTest("done", new(SecretTestStatus.Valid, 200, "GET https://api.openai.com/v1/models", TimeSpan.FromMilliseconds(412), null))),
                    "test-rejected" => ("sec_demo_deepseek", new VaultTest("done", new(SecretTestStatus.Rejected, 401, "GET https://api.deepseek.com/v1/models", TimeSpan.FromMilliseconds(388), null))),
                    "test-unknown" => ("sec_demo_deepseek", new VaultTest("done", new(SecretTestStatus.Unknown, 503, "GET https://api.deepseek.com/v1/models", TimeSpan.FromMilliseconds(1210), null))),
                    "test-unreachable" => ("sec_demo_openai", new VaultTest("done", new(SecretTestStatus.Unreachable, null, "GET https://api.openai.com/v1/models", TimeSpan.FromSeconds(15), "连接超时"))), // 不翻译：演示数据
                    "test-unsupported" => ("sec_demo_slack", new VaultTest("done", new(SecretTestStatus.Unsupported, null, null, TimeSpan.Zero, null))),
                    "test-running" => ("sec_demo_openai", new VaultTest("running")),
                    _ => ("sec_demo_openai", new VaultTest("unavailable")),
                };
                vaultTests[id] = test; vaultEditing = id; break;
            }
            case "calls-more": callsLimit = CallsPage + CallsMore; break;
            case "calls-clear": callsArmed = true; break;
        }
        revealKey = null;   // 截图要落定的样子：直接展开，不播动画
        // 添加表单、修改面板滚到开头（上面留一行列表）；从剪贴板进来的几种自己滚（vaultScrollForm）。
        // 命令行、补扫、调用记录各组用 PANE_DESIGN_SETTINGS=agent@像素 滚到位置
        string? key = vaultAdding && vaultClip == null ? "vault-new" : vaultEditing != null ? "vault-edit" : null;
        if (key != null)
            Loaded += (_, _) => DispatcherQueue.TryEnqueue(async () =>
            {
                await Task.Delay(300);
                if (!reveals.TryGetValue(key, out var r) || !r.Host.IsLoaded || Scroller.Content is not UIElement content) return;
                double y = r.Host.TransformToVisual(content).TransformPoint(default).Y;
                Scroller.ChangeView(null, Math.Max(0, y - 80), null, true);
            });
    }
}
