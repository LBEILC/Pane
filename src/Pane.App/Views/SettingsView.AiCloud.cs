// 设置窗口：AI → Pane 云 AI（设计负责人，PANE-35，2026-12-02）。照原型 prototype/settings.html#ai，接口见 Contracts/AiCloud.cs（IAiCloud）。
// 「服务方式」选 Pane 云 AI 时：可用点数（点卡 · 永久赠送 · 本月会员赠额）、充值点数（扫码付款）、消耗明细（网页）；
// 「Pane 云模型」一组：具体模型名、Id、能力标签、每百万 token 参考点数，点「使用」切换；
// 「外部 API Key」一组（登录了就有，不论服务方式）：服务地址、Key 列表（默认掩码，可随时显示 / 复制完整 Key）、新建、改名和额度上限、停用、删除。
// 停用了「Pane 云」：只提示「可重新启用，或改用自定义接口」，不连服务器。设置页没有对话框，管理 Key、充值都在页内就地展开。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pane.Contracts;
using Pane.Hosting;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // ================= AI → Pane 云 AI =================

    IAiCloud? aiCloudHooked;
    IAccountService? aiAccountHooked;
    bool aiCloudLoaded, aiDesignPreview;
    string? aiCloudBusy;                 // 正在进行的 Pane 云操作（按钮先禁用）
    string? aiCloudError;                // Pane 云操作的错误（显示在对应分组底部）
    string? aiCloudErrorAt;              // 错误是哪类操作的："refresh"（服务分组）/ "buy"（充值）/ "key"（外部 API Key）
    bool aiKeysLoading;
    string? aiNotice;                    // 「已复制」「已创建…」这类 3 秒提示
    // 充值
    bool aiRecharging;
    AiPointsPlans? aiPlans;
    CloudOrder? aiOrder;
    AiPointsPlan? aiOrderPlan;
    string? aiOrderNote;
    CancellationTokenSource? aiPoll;
    // 外部 API Key
    bool aiKeysOpen, aiKeyCreating;
    IReadOnlyList<AiApiKey>? aiKeys;
    readonly Dictionary<long, string> aiSecrets = [];   // 本次打开设置期间取到的完整 Key（只在内存里）
    readonly HashSet<long> aiShown = [];                // 正在显示完整 Key 的
    long? aiKeyEditing, aiKeyArmed;
    string aiNewName = "", aiNewQuota = "";

    bool CloudModuleOn => app.Modules.IsActive(ModuleIds.Cloud);
    bool CloudSignedIn => app.Account?.State == AccountState.SignedIn;

    void HookAiCloud()
    {
        if (!ReferenceEquals(aiCloudHooked, app.AiCloud))
        {
            if (aiCloudHooked != null) aiCloudHooked.Changed -= OnAiCloudChanged;
            aiCloudHooked = app.AiCloud;
            if (aiCloudHooked != null) aiCloudHooked.Changed += OnAiCloudChanged;
            aiCloudLoaded = false; aiKeys = null; aiSecrets.Clear(); aiShown.Clear();
        }
        if (!ReferenceEquals(aiAccountHooked, app.Account))
        {
            if (aiAccountHooked != null) aiAccountHooked.Changed -= OnAiCloudChanged;
            aiAccountHooked = app.Account;
            if (aiAccountHooked != null) aiAccountHooked.Changed += OnAiCloudChanged;
        }
        if (aiCloudHooked is { } cloud && CloudSignedIn && !aiCloudLoaded)
        {
            aiCloudLoaded = true;
            _ = AiCloudRun("refresh", t => cloud.RefreshAsync(t));
        }
        // 设计预览（只在演示模式）：PANE_DESIGN_AI_SOURCE = cloud / custom 打开设置时先切到对应的服务方式
        if (!aiDesignPreview && Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_AI_SOURCE") is "cloud" or "custom" && app.Store.Current.Ai.UseCloud != (Environment.GetEnvironmentVariable("PANE_DESIGN_AI_SOURCE") == "cloud"))
            SaveAi(x => x with { UseCloud = Environment.GetEnvironmentVariable("PANE_DESIGN_AI_SOURCE") == "cloud" });
        // 设计预览（只在演示模式）：PANE_DESIGN_AI_PANEL = recharge / pay / keys / newkey / edit，直接展开对应部分截图核对
        if (!aiDesignPreview && Environment.GetEnvironmentVariable("PANE_DEMO") == "1" && Environment.GetEnvironmentVariable("PANE_DESIGN_AI_PANEL") is { Length: > 0 } panel && aiCloudHooked is { } c)
        {
            aiDesignPreview = true;
            if (panel is "recharge" or "pay" && AiCloudGuide.RechargeEnabled) AiOpenRecharge(c);   // 充值暂不开放时不展开
            if (panel == "pay" && AiCloudGuide.RechargeEnabled) _ = AiBuy(new AiPointsPlan("ai_pack_30", "30.00", "30.00", 3150, 150, 730));
            if (panel is "keys" or "newkey" or "edit") { aiKeysOpen = true; _ = AiLoadKeys(c, show: panel == "keys" ? 1 : null); }
            if (panel == "newkey") aiKeyCreating = true;
            if (panel == "edit") aiKeyEditing = 2;
        }
    }

    void OnAiCloudChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => { if (current.Id == "ai" && aiBusy == null) Later(0); });

    // 「服务方式」选了 Pane 云 AI 时，服务分组里接在分段下面的几行
    IEnumerable<FrameworkElement> CloudServiceRows()
    {
        if (!CloudModuleOn)
        {
            // 停用了「Pane 云」：不连服务器，只说明两条路
            yield return Row(Strings.Settings_Ai_CloudOff, Strings.Settings_Ai_CloudOffDescription,
                Button(Strings.Settings_Ai_EnableCloud, "cloud", () => ShowSection("modules")),
                Button(Strings.Settings_Ai_UseCustom, null, () => { SaveAi(x => x with { UseCloud = false }); Later(0); }));
            yield break;
        }
        if (app.AiCloud is not { } cloud) yield break;
        if (!CloudSignedIn)
        {
            yield return Row(Strings.Settings_Ai_CloudSignIn, Strings.Settings_Ai_CloudSignInDescription,
                RowPrimary(Strings.Settings_Ai_GoToSignIn, () => ShowSection("account")));
            yield break;
        }
        var w = cloud.Wallet;
        var refresh = IconButton("refresh", Strings.Settings_Ai_RefreshCloud, () => _ = AiCloudRun("refresh", t => cloud.RefreshAsync(t)));
        Enable(refresh, aiCloudBusy == null);
        var usage = Button(Strings.Settings_Ai_Usage, "external", () => OpenUrl(cloud.UsageUrl));
        var points = string.Format(Strings.Settings_Ai_Points, w is null ? "—" : AiPoints.Format(w.TotalAvailableMicro));
        if (AiCloudGuide.RechargeEnabled)
        {
            var recharge = aiRecharging ? Button(Strings.Common_Collapse, null, AiCloseRecharge) : RowPrimary(Strings.Settings_Ai_Recharge, () => AiOpenRecharge(cloud));
            yield return Row(points, w is null ? null : AiWalletText(w), recharge, usage, refresh);
        }
        else yield return Row(points, w is null ? null : AiWalletText(w), usage, refresh);   // 充值暂不开放：只看点数和消耗明细
        if (aiCloudError != null && aiCloudErrorAt == "refresh") yield return Row("", null, Status(false, aiCloudError));
    }

    // 「点卡 1,000 点 · 永久赠送 4,000 点 · 本月会员赠额 150 点，仅限 Pane 内使用，12月31日清零」；没有的部分不写
    static string AiWalletText(AiWallet w)
    {
        if (w.TotalAvailableMicro <= 0)
        {
            var used = w.ExternalKeyUnlocked || w.Grants.Count > 0 || w.LifetimeBonusMicro > 0;
            if (!AiCloudGuide.RechargeEnabled) return used ? Strings.Settings_Ai_PointsEmptyNoRecharge : Strings.Settings_Ai_PointsNoneNoRecharge;
            return used ? Strings.Settings_Ai_PointsEmpty : Strings.Settings_Ai_PointsNone;
        }
        var parts = new List<string>();
        if (w.PurchasedMicro > 0) parts.Add(string.Format(Strings.Settings_Ai_PointsPurchased, AiPoints.Format(w.PurchasedMicro)));
        if (w.LifetimeBonusMicro > 0) parts.Add(string.Format(Strings.Settings_Ai_PointsBonus, AiPoints.Format(w.LifetimeBonusMicro)));
        if (w.GrantAvailableMicro > 0)
        {
            var end = w.Grants.Where(g => g.ClientOnly).Select(g => (DateTimeOffset?)g.ExpiresAt).Min() ?? w.Grants.Select(g => (DateTimeOffset?)g.ExpiresAt).Min();
            parts.Add(string.Format(Strings.Settings_Ai_PointsGrant, AiPoints.Format(w.GrantAvailableMicro), end is { } e ? e.ToLocalTime().ToString("M月d日") : "—"));
        }
        return string.Join(" · ", parts);
    }

    // ---------- 充值 ----------

    void AiOpenRecharge(IAiCloud cloud)
    {
        if (!AiCloudGuide.RechargeEnabled) return;   // 充值暂不开放：任何入口都不能把充值区打开
        aiRecharging = true; aiOrder = null; aiOrderNote = null; aiCloudError = null;
        revealKey = "ai-recharge";
        Later(0);
        if (aiPlans == null) _ = Task.Run(async () =>
        {
            var r = await cloud.GetPlansAsync(CancellationToken.None);
            DispatcherQueue.TryEnqueue(() => { if (r.Ok) aiPlans = r.Value; else AiFail("buy", r); Later(0); });
        });
    }

    void AiCloseRecharge() => Collapse("ai-recharge", () => { aiPoll?.Cancel(); aiRecharging = false; aiOrder = null; aiOrderNote = null; Render(); });

    void RenderAiRecharge()
    {
        if (!aiRecharging || !AiCloudGuide.RechargeEnabled) return;
        var rows = new List<FrameworkElement>();
        if (aiOrder is { } order && aiOrderPlan is { } bought)
        {
            // 照账号的付款：左边二维码（手机扫码在爱发电付款），右边金额、说明、等待状态和按钮
            var pay = new Grid { ColumnSpacing = 18, Padding = new Thickness(14, 14, 14, 14) };
            pay.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (order.PayUrl is { } link && AcQr(link) is { } qr) pay.Children.Add(qr);
            var side = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            side.Children.Add(Text(string.Format(Strings.Settings_Account_PayTitle, order.Amount), LabelProto));
            side.Children.Add(Text(string.Format(Strings.Settings_Ai_PackTitle, bought.Points.ToString("#,0")), SmallProto));
            side.Children.Add(new TextBlock { Text = aiOrderNote ?? Strings.Settings_Account_PayDescription, TextWrapping = TextWrapping.Wrap, LineHeight = 18,
                FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground });
            if (aiOrderNote == null)
            {
                var wait = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 4) };
                wait.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center });
                wait.Children.Add(Text(Strings.Settings_Account_PayWaiting, SmallProto));
                side.Children.Add(wait);
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (order.PayUrl is { } url) buttons.Children.Add(Button(Strings.Settings_Account_PayInBrowser, "external", () => OpenUrl(url)));
            buttons.Children.Add(Button(Strings.Common_Cancel, null, () => { aiPoll?.Cancel(); aiOrder = null; aiOrderNote = null; Later(0); }));
            side.Children.Add(buttons);
            Grid.SetColumn(side, 1);
            pay.Children.Add(side);
            rows.Add(pay);
        }
        else if (aiPlans is { } plans)
        {
            foreach (var plan in plans.Plans)
            {
                var desc = new List<string> { plan.ValidDays % 365 == 0 ? string.Format(Strings.Settings_Ai_PackValidYears, plan.ValidDays / 365) : string.Format(Strings.Settings_Ai_PackValidDays, plan.ValidDays) };
                if (plan.BonusPoints > 0) desc.Add(string.Format(Strings.Settings_Ai_PackBonus, plan.BonusPoints.ToString("#,0")));
                if (plan.ActualPrice != plan.BasePrice && plans.DiscountRate is { } rate) desc.Add(string.Format(Strings.Settings_Ai_PackDiscount, (rate * 10).ToString("0.#"), plan.BasePrice));
                desc.Add(Strings.Settings_Ai_PackUnlocksKeys);
                var buy = Button(Strings.Settings_Account_Buy, null, () => _ = AiBuy(plan));
                Enable(buy, aiCloudBusy == null);
                rows.Add(Row($"{string.Format(Strings.Settings_Ai_PackTitle, plan.Points.ToString("#,0"))}  ¥{plan.ActualPrice}", string.Join(" · ", desc), buy));
            }
        }
        else rows.Add(Row(Strings.Settings_Ai_CloudModelsLoading, null));
        if (aiCloudError != null && aiCloudErrorAt == "buy") rows.Add(Row("", null, Status(false, aiCloudError)));
        Group(Strings.Settings_Ai_Recharge, [Reveal("ai-recharge", rows)], Strings.Settings_Ai_RechargeNote);
    }

    async Task AiBuy(AiPointsPlan plan)
    {
        if (aiCloudBusy != null || app.Account is not { } account) return;
        aiCloudBusy = "buy"; aiCloudError = null; Later(0);
        var r = await account.CreateOrderAsync(plan.Id, CancellationToken.None);
        aiCloudBusy = null;
        if (!r.Ok || r.Value is not { } order) { AiFail("buy", r); Later(0); return; }
        aiOrder = order; aiOrderPlan = plan; aiOrderNote = null; Later(0);
        aiPoll?.Cancel();
        var cts = aiPoll = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(3000, cts.Token);
                var o = await account.GetOrderAsync(order.OrderNo, cts.Token);
                if (!o.Ok || o.Value is not { } now) continue;
                if (now.Status == CloudOrderStatus.Paid)
                {
                    aiOrder = null; aiRecharging = false; aiPlans = null;
                    AiNotify(string.Format(Strings.Settings_Ai_RechargeDone, plan.Points.ToString("#,0")));
                    if (app.AiCloud is { } cloud) _ = AiCloudRun("refresh", t => cloud.RefreshAsync(t));
                    return;
                }
                if (now.Status == CloudOrderStatus.Underpaid) { aiOrderNote = Strings.Settings_Account_PayUnderpaid; Later(0); return; }
                if (now.Status == CloudOrderStatus.Expired) { aiOrderNote = Strings.Settings_Account_PayExpired; Later(0); return; }
            }
        }
        catch (OperationCanceledException) { }
        if (aiOrder != null && aiOrderNote == null && cts.Token.IsCancellationRequested && ReferenceEquals(aiPoll, cts)) { aiOrderNote = Strings.Settings_Account_PayTimeout; Later(0); }
    }

    // ---------- 模型目录 ----------

    void RenderCloudModels(IAiCloud cloud, AiSettings a)
    {
        if (cloud.Models is not { Count: > 0 } models) { Group(Strings.Settings_Ai_CloudModels, Row(Strings.Settings_Ai_CloudModelsLoading, null)); return; }
        string current = CloudModelId(a.CloudModel, models);
        // 只有会员赠额（没买过点数包、没有永久赠送）：不能用赠额的模型标「需点数包」
        bool grantOnly = cloud.Wallet is { } w && w.PurchasedMicro == 0 && w.LifetimeBonusMicro == 0;
        var rows = models.Select(m => CloudModelRow(m, m.Id == current, grantOnly, () => { SaveAi(x => x with { CloudModel = m.Id == models[0].Id ? null : m.Id }); Later(0); })).ToArray();
        Group(Strings.Settings_Ai_CloudModels, rows, Strings.Settings_Ai_CloudModelsNote);
    }

    /// <summary>设置里存的模型在目录里找不到（下架了）或没存时，用目录第一项（服务端推荐）。</summary>
    static string CloudModelId(string? saved, IReadOnlyList<AiCloudModel> models) => saved is { } id && models.Any(m => m.Id == id) ? id : models[0].Id;

    // 一个模型一行：名字 + 能力标签；Id（等宽）；速度定位 · 每百万 token 参考点数。右边「使用中」或「使用」
    FrameworkElement CloudModelRow(AiCloudModel m, bool selected, bool grantOnly, Action use)
    {
        var row = new Grid { MinHeight = 64, Padding = new Thickness(14, 10, 14, 10), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var lead = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
            Background = FillProto.Background, BorderBrush = selected ? Accent() : FillProto.BorderBrush, BorderThickness = new Thickness(1),
            Child = new PaneIcon { Glyph = selected ? "check" : "ai", Width = 16, Height = 16, Foreground = IconProto.Foreground },
        };
        row.Children.Add(lead);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var name = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 4 };
        name.Children.Add(Text(m.DisplayName, LabelProto));
        foreach (var (flag, label) in new[] { (AiCapability.Image, Strings.Settings_Ai_CapImage), (AiCapability.File, Strings.Settings_Ai_CapFile), (AiCapability.Thinking, Strings.Settings_Ai_CapThinking), (AiCapability.Tools, Strings.Settings_Ai_CapTools) })
            if (m.Capabilities.HasFlag(flag)) name.Children.Add(Chip(label));
        if (m.GrantEligible) name.Children.Add(Chip(Strings.Settings_Ai_GrantEligible));
        else if (grantOnly) name.Children.Add(Chip(AiCloudGuide.RechargeEnabled ? Strings.Settings_Ai_NeedsPack : Strings.Settings_Ai_GrantIneligible));   // 充值暂不开放时只说状态，不暗示能买
        text.Children.Add(name);
        var id = Text(m.Id, MonoProto);
        id.IsTextSelectionEnabled = true;
        text.Children.Add(id);
        string speed = m.Speed switch { AiSpeedTier.Fast => Strings.Settings_Ai_SpeedFast, AiSpeedTier.Deep => Strings.Settings_Ai_SpeedDeep, _ => Strings.Settings_Ai_SpeedBalanced };
        text.Children.Add(new TextBlock
        {
            Text = $"{speed} · {string.Format(Strings.Settings_Ai_CloudModelPrice, AiPoints.Format(m.InputMicroPer1M), AiPoints.Format(m.OutputMicroPer1M))}",
            TextWrapping = TextWrapping.Wrap, FontFamily = DescProto.FontFamily, FontSize = DescProto.FontSize, Foreground = DescProto.Foreground,
        });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        FrameworkElement tail = selected ? Status(true, Strings.Settings_Ai_CloudModelInUse) : Button(Strings.Settings_Ai_CloudModelUse, null, use);
        tail.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tail, 2);
        row.Children.Add(tail);
        return row;
    }

    // 翻译模型（Pane 云）：「和主模型相同」+ 目录里的模型，推荐翻译的排前面
    FrameworkElement CloudTranslationModelRow(AiSettings a)
    {
        var row = Row(Strings.Settings_Ai_TranslationModel, Strings.Settings_Ai_CloudTranslationModelDescription);
        if (app.AiCloud?.Models is not { Count: > 0 } models) return row;
        string? current = a.CloudTranslationModel is { } id && models.Any(m => m.Id == id) ? id : null;
        var chips = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Margin = new Thickness(14, 0, 14, 10) };
        void Add(string label, string? value)
        {
            var chip = Chip(label);
            chip.Height = PaneTokens.ControlSm; chip.CornerRadius = new CornerRadius(PaneTokens.ControlSm / 2);
            if (value == current) chip.BorderBrush = Accent();
            chip.Tapped += (_, _) => { SaveAi(x => x with { CloudTranslationModel = value }); Later(0); };
            chips.Children.Add(chip);
        }
        Add(Strings.Settings_Ai_SameAsMain, null);
        foreach (var m in models.OrderBy(m => m.RecommendedFor.Contains("translate") ? 0 : 1)) Add(m.DisplayName, m.Id);
        var stack = new StackPanel();
        stack.Children.Add(row);
        stack.Children.Add(chips);
        return stack;
    }

    // ---------- 外部 API Key ----------

    void RenderExternalKeys(IAiCloud cloud)
    {
        if (cloud.Wallet is not { } w) return;
        if (!w.ExternalKeyUnlocked)
        {
            // 没买过点数包就不能创建；充值暂不开放时没有解锁的路，整组不显示（买过的照常管理）
            if (!AiCloudGuide.RechargeEnabled) return;
            Group(Strings.Settings_Ai_ExternalKeys, [Row(Strings.Settings_Ai_NewKey, Strings.Settings_Ai_ExternalKeysLocked,
                Button(Strings.Settings_Ai_Recharge, null, () => AiOpenRecharge(cloud)))], Strings.Settings_Ai_ExternalKeysNote);
            return;
        }
        var head = Row(aiKeys is not { } list ? Strings.Settings_Ai_ExternalKeys : list.Count == 0 ? Strings.Settings_Ai_ExternalKeysEmpty : string.Format(Strings.Settings_Ai_ExternalKeysCount, list.Count),
            Strings.Settings_Ai_ExternalKeysUsage,
            Button(aiKeysOpen ? Strings.Common_Collapse : Strings.Settings_Ai_Manage, null, () =>
            {
                if (aiKeysOpen) { Collapse("ai-keys", () => { aiKeysOpen = false; aiKeyCreating = false; aiKeyEditing = null; Render(); }); return; }
                aiKeysOpen = true; revealKey = "ai-keys";
                Render();
            }));
        if (aiKeys == null && !aiKeysLoading) _ = AiLoadKeys(cloud);   // 标题行的「已创建 N 个」
        var rows = new List<FrameworkElement> { head };
        if (aiKeysOpen) rows.Add(Reveal("ai-keys", ExternalKeyRows(cloud)));
        Group(Strings.Settings_Ai_ExternalKeys, rows.ToArray(), Strings.Settings_Ai_ExternalKeysNote);
    }

    IEnumerable<FrameworkElement> ExternalKeyRows(IAiCloud cloud)
    {
        if (aiNotice is { } notice) yield return Row("", null, Status(true, notice));   // 管理展开时提示放这里，收起时放页面顶上
        // 服务地址：OpenAI / Anthropic 兼容的工具都填它
        var url = new TextBlock { Text = cloud.GatewayBaseUrl, FontFamily = MonoProto.FontFamily, FontSize = MonoProto.FontSize, Foreground = SmallProto.Foreground, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
        yield return Row(Strings.Settings_Ai_Endpoint, Strings.Settings_Ai_GatewayDescription, url,
            IconButton("copy", Strings.Settings_Ai_CopyUrl, () => { AcCopy(cloud.GatewayBaseUrl); AiNotify(Strings.Settings_Account_Copied); }));
        if (aiKeys is not { } keys) { yield return Row(Strings.Settings_Ai_CloudModelsLoading, null); yield break; }
        // 2026-12-10：修改在这把 Key 下面展开 / 收起，新建顶替「新建 Key」那一行（Reveal），建好的 Key 长出来（Appear）；原来直接重建，几行一下子出现 / 消失
        foreach (var k in keys)
        {
            yield return Appear(AiKeyId(k.Id), ExternalKeyRow(cloud, k));
            if (aiKeyEditing == k.Id) yield return Reveal("ai-keyedit", ExternalKeyEditRows(cloud, k));
        }
        FrameworkElement NewKey() => (aiKeys?.Count ?? 0) >= 20 ? Row(Strings.Settings_Ai_NewKey, Strings.Settings_Ai_KeysFull)
            : AddRow(Button(Strings.Settings_Ai_NewKey, "plus", () => AiKeyPanel(() => { aiKeyCreating = true; aiNewName = ""; aiNewQuota = ""; aiCloudError = null; revealKey = "ai-newkey"; })));
        yield return aiKeyCreating ? Reveal("ai-newkey", NewKeyRows(cloud), NewKey) : NewKey();
        if (aiCloudError != null && aiCloudErrorAt == "key") yield return Row("", null, Status(false, aiCloudError));
    }

    static string AiKeyId(long id) => "aikey:" + id;

    // 新建、修改同一时间只开一个：先把开着的那个收回去，再打开这个
    void AiKeyPanel(Action open)
    {
        void Go() { open(); Render(); }
        if (aiKeyCreating) Collapse("ai-newkey", () => { aiKeyCreating = false; aiCloudError = null; Go(); });
        else if (aiKeyEditing != null) Collapse("ai-keyedit", () => { aiKeyEditing = null; aiFieldError = null; Go(); });
        else Go();
    }

    // 一把 Key 一行：名字（停用了加标签）；掩码或完整 Key（等宽、可选中）；已用 · 上限 · 最近使用。右边：显示、复制、修改、启用开关
    FrameworkElement ExternalKeyRow(IAiCloud cloud, AiApiKey k)
    {
        var row = new Grid { MinHeight = 64, Padding = new Thickness(14, 10, 14, 10), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center, Opacity = k.Disabled ? 0.5 : 1,
            Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
            Child = new PaneIcon { Glyph = "lock", Width = 16, Height = 16, Foreground = IconProto.Foreground },
        });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        name.Children.Add(Text(k.Name, LabelProto));
        if (k.Disabled) name.Children.Add(Chip(Strings.Settings_Ai_KeyDisabled));
        text.Children.Add(name);
        bool shown = aiShown.Contains(k.Id) && aiSecrets.ContainsKey(k.Id);
        var secret = new TextBlock { Text = shown ? aiSecrets[k.Id] : k.Mask, FontFamily = MonoProto.FontFamily, FontSize = MonoProto.FontSize, Foreground = shown ? LabelProto.Foreground : MonoProto.Foreground,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = shown };
        text.Children.Add(secret);
        var facts = new List<string> { string.Format(Strings.Settings_Ai_KeyUsed, AiPoints.Format(k.UsedMicro)),
            k.QuotaMicro > 0 ? string.Format(Strings.Settings_Ai_KeyQuota, AiPoints.Format(k.QuotaMicro)) : Strings.Settings_Ai_KeyNoQuota,
            k.LastUsedAt is { } t ? string.Format(Strings.Settings_Ai_KeyLastUsed, AiWhen(t)) : Strings.Settings_Ai_KeyNeverUsed };
        text.Children.Add(Text(string.Join(" · ", facts), DescProto));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        tools.Children.Add(IconButton(shown ? "eye-off" : "eye", shown ? Strings.Settings_Ai_HideKey : Strings.Settings_Ai_ShowKey, () =>
        {
            if (shown) { aiShown.Remove(k.Id); Later(0); return; }
            _ = AiWithSecret(cloud, k, _ => { aiShown.Add(k.Id); Later(0); });
        }));
        tools.Children.Add(IconButton("copy", Strings.Settings_Ai_CopyKey, () => _ = AiWithSecret(cloud, k, s => { AcCopy(s); AiNotify(Strings.Settings_Account_Copied); })));
        tools.Children.Add(IconButton("pencil", Strings.Settings_Ai_EditKey, () =>
        {
            if (aiKeyEditing == k.Id) Collapse("ai-keyedit", () => { aiKeyEditing = null; aiFieldError = null; Render(); });
            else AiKeyPanel(() => { aiKeyEditing = k.Id; aiKeyArmed = null; aiCloudError = null; revealKey = "ai-keyedit"; });
        }));
        var on = Switch(!k.Disabled, v => _ = AiUpdateKey(cloud, k.Id, new(Disabled: !v)));
        ToolTipService.SetToolTip(on, Strings.Settings_Ai_KeyEnabled);
        on.Margin = new Thickness(8, 0, 0, 0);
        tools.Children.Add(on);
        Grid.SetColumn(tools, 2);
        row.Children.Add(tools);
        return row;
    }

    static string AiWhen(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        return local.Date == today ? local.ToString("HH:mm") : local.Year == today.Year ? local.ToString("M月d日") : local.ToString("yyyy年M月d日");
    }

    // 修改：名称、额度上限（离开输入框或回车保存），删除（点两次）
    IEnumerable<FrameworkElement> ExternalKeyEditRows(IAiCloud cloud, AiApiKey k)
    {
        yield return Row(Strings.Common_Name, Strings.Settings_Ai_KeyNameDescription, CommitField("Cursor", 220, k.Name, v =>
        {
            if (v.Length is 0 or > 40) return Strings.Settings_Ai_KeyNameInvalid;
            _ = AiUpdateKey(cloud, k.Id, new(Name: v));
            return null;
        }));
        yield return Row(Strings.Settings_Ai_KeyLimit, Strings.Settings_Ai_KeyLimitDescription, CommitField("0", 120, k.QuotaMicro > 0 ? (k.QuotaMicro / AiPoints.MicroPerPoint).ToString() : "0", v =>
        {
            if (!long.TryParse(v, out var points) || points < 0 || points > 100_000_000) return Strings.Settings_Ai_KeyLimitInvalid;
            _ = AiUpdateKey(cloud, k.Id, new(QuotaMicro: points * AiPoints.MicroPerPoint));
            return null;
        }));
        if (aiFieldError != null) yield return Row(Strings.Common_NotSaved, null, Status(false, aiFieldError));
        bool armed = aiKeyArmed == k.Id;
        var delete = Button(armed ? Strings.Settings_Ai_ConfirmDeleteEndpoint : Strings.Common_Delete, "trash", () =>
        {
            if (aiKeyArmed != k.Id)
            {
                aiKeyArmed = k.Id; Later(0);
                DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (aiKeyArmed == k.Id) { aiKeyArmed = null; Later(0); } });
                return;
            }
            aiKeyArmed = null;
            _ = AiCloudRun("key", async t =>
            {
                var r = await cloud.DeleteKeyAsync(k.Id, t);
                if (r.Ok) { aiKeyEditing = null; aiSecrets.Remove(k.Id); aiShown.Remove(k.Id); aiKeys = aiKeys?.Where(x => x.Id != k.Id).ToArray(); }
                return r;
            });
        });
        Enable(delete, aiCloudBusy == null);
        yield return Row(Strings.Settings_Ai_DeleteExternalKey, Strings.Settings_Ai_DeleteExternalKeyDescription, delete,
            Button(Strings.Common_Done, null, () => Collapse("ai-keyedit", () => { aiKeyEditing = null; aiFieldError = null; Render(); })));
    }

    // 新建：名称（必填）、额度上限（空 = 0 不限）
    IEnumerable<FrameworkElement> NewKeyRows(IAiCloud cloud)
    {
        var name = Field("Cursor", 220); name.Text = aiNewName; name.TextChanged += (_, _) => aiNewName = name.Text;
        name.Loaded += (_, _) => name.Focus(FocusState.Programmatic);
        var quota = Field("0", 120); quota.Text = aiNewQuota; quota.TextChanged += (_, _) => aiNewQuota = quota.Text;
        yield return Row(Strings.Common_Name, Strings.Settings_Ai_KeyNameDescription, Wrap(name));
        yield return Row(Strings.Settings_Ai_KeyLimit, Strings.Settings_Ai_KeyLimitDescription, Wrap(quota));
        var create = RowPrimary(Strings.Settings_Ai_CreateKey, () =>
        {
            var n = aiNewName.Trim();
            if (n.Length is 0 or > 40) { aiCloudError = Strings.Settings_Ai_KeyNameInvalid; aiCloudErrorAt = "key"; Later(0); return; }
            long points = 0;
            if (aiNewQuota.Trim() is { Length: > 0 } q && (!long.TryParse(q, out points) || points < 0 || points > 100_000_000)) { aiCloudError = Strings.Settings_Ai_KeyLimitInvalid; aiCloudErrorAt = "key"; Later(0); return; }
            _ = AiCloudRun("key", async t =>
            {
                var r = await cloud.CreateKeyAsync(n, points * AiPoints.MicroPerPoint, t);
                if (r.Ok && r.Value is { } made)
                {
                    aiSecrets[made.Key.Id] = made.Secret; aiShown.Add(made.Key.Id);
                    // 表单收回成「新建 Key」那一行，建好的这把接着在它上面长出来（收起中别处的重建先等着，HoldRender）
                    Collapse("ai-newkey", () =>
                    {
                        aiKeys = [.. aiKeys ?? [], made.Key];
                        aiKeyCreating = false; aiNewName = aiNewQuota = "";
                        appearing.Add(AiKeyId(made.Key.Id));
                        Render();
                    });
                    AiNotify(Strings.Settings_Ai_KeyCreated);
                }
                return r;
            });
        });
        Enable(create, aiCloudBusy == null);
        yield return Row("", null, Button(Strings.Common_Cancel, null, () => Collapse("ai-newkey", () => { aiKeyCreating = false; aiCloudError = null; Render(); })), create);
    }

    async Task AiLoadKeys(IAiCloud cloud, long? show = null)
    {
        aiKeysLoading = true;
        var r = await cloud.GetKeysAsync(CancellationToken.None);
        aiKeysLoading = false;
        if (r.Ok) aiKeys = r.Value; else AiFail("key", r);
        if (show is { } id && r.Ok) { await AiWithSecret(cloud, aiKeys!.First(k => k.Id == id), _ => aiShown.Add(id)); }
        if (current.Id is "ai" or "translate") Later(0);
    }

    async Task AiUpdateKey(IAiCloud cloud, long id, AiApiKeyChange change) => await AiCloudRun("key", async t =>
    {
        var r = await cloud.UpdateKeyAsync(id, change, t);
        if (r.Ok && r.Value is { } updated) aiKeys = aiKeys?.Select(k => k.Id == id ? updated : k).ToArray();
        return r;
    }, rerender: change.Disabled is null);   // 拨开关：等开关动画播完再重绘（Later 默认延时）

    // 完整 Key：本次打开设置期间取过就直接用，没有就向服务要（随时可重复取）
    async Task AiWithSecret(IAiCloud cloud, AiApiKey k, Action<string> use)
    {
        if (aiSecrets.TryGetValue(k.Id, out var cached)) { use(cached); return; }
        var r = await cloud.GetKeySecretAsync(k.Id, CancellationToken.None);
        if (r.Ok && r.Value is { } s) { aiSecrets[k.Id] = s; use(s); }
        else { AiFail("key", r); Later(0); }
    }

    // Pane 云操作：同一时间一个；失败写进 aiCloudError
    async Task AiCloudRun(string what, Func<CancellationToken, Task<CloudResult>> work, bool rerender = true)
    {
        if (aiCloudBusy != null) return;
        aiCloudBusy = what; aiCloudError = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var r = await work(timeout.Token);
            if (!r.Ok) AiFail(what, r);
        }
        catch (OperationCanceledException) { AiFail(what, new CloudResult("network")); }
        finally { aiCloudBusy = null; }
        if (current.Id is "ai" or "translate") { if (rerender) Later(0); else Later(); }
    }

    void AiFail(string where, CloudResult r) { aiCloudError = AiErrorText(r); aiCloudErrorAt = where; }

    void AiNotify(string text)
    {
        aiNotice = text; Later(0);
        DispatcherQueue.TryEnqueue(async () => { await Task.Delay(3000); if (aiNotice == text) { aiNotice = null; if (current.Id == "ai") Later(0); } });
    }

    static string AiErrorText(CloudResult r) => r.Error switch
    {
        "insufficient_points" => AiCloudGuide.RechargeEnabled ? Strings.Cloud_Error_InsufficientPoints : Strings.Cloud_Error_InsufficientPointsNoRecharge,
        "external_key_locked" => Strings.Cloud_Error_ExternalKeyLocked,
        "key_limit" => Strings.Cloud_Error_KeyLimit,
        "not_found" => Strings.Cloud_Error_KeyNotFound,
        "unauthorized" => Strings.Settings_Account_NeedsSignIn,
        _ => AcErrorText(r),
    };
}
