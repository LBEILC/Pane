// 设置窗口：「翻译」分区（设计负责人，2026-12-09，PANE-47，issue 118，任务 196，docs/design.md「在线翻译与原位译文」，原型 prototype/settings.html#translate）。
// 2026-12-09 用户定「翻译」从「AI」拆成独立能力：本分区跟着「翻译」能力显示，停用 AI 不影响；原来 AI 分区里的「翻译」组搬到这里，AI 分区只留一行联动说明。
// 「服务」组：翻译服务 AI（「AI」设置里的服务 + 这里的翻译模型，旧行为，默认）/ 在线翻译（用户自己账号的机器翻译服务商，不需要 AI 服务、不消耗点数）。
//   选 AI 而 AI 能力停用：给「启用 AI」；AI 服务没配置：给「前往 AI 设置」。都不影响改用在线翻译。
//   服务商一排标签（Azure 翻译 / 有道智云 / DeepL / LibreTranslate），各记各的配置和密钥（密钥只显示掩码，加密存本机、不同步）；「测试」翻译一句固定短句。
//   只有服务给了 ITranslationSetup（阶段 B，或演示模式 PANE_DESIGN_TRANSLATE）才出「翻译服务」分段，否则只有 AI 翻译的几行。
// 「语言与自动翻译」组：目标语言、超级面板自动翻译（设置字段仍在 AiSettings 里，没有搬家，旧配置不用迁移）。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pane.Contracts;
using Pane.Localization;
using Pane.Settings;
using Pane.Views.Controls;
using Pane.Views.Screenshot;

namespace Pane.Views;

public sealed partial class SettingsView
{
    string? trBusy;                       // 正在测试
    (bool Ok, string Text)? trResult;     // 测试结果（只在本次打开设置窗口期间保留）
    string? trError;                      // 输入框没保存的原因

    void RenderTranslate()
    {
        var a = app.Store.Current.Ai;
        var t = a.TranslationOptions;
        var setup = app.TranslationSetup;
        bool online = setup != null && t.Source == TranslationSource.Online;
        bool aiOn = a.Enabled && app.Modules.IsActive(ModuleIds.Ai);
        bool cloud = (app.AiCloud != null || a.UseCloud) && a.UseCloud;
        if (cloud) HookAiCloud();   // Pane 云 AI 的翻译模型目录

        // 服务：翻译服务（AI / 在线翻译）及其配置
        var rows = new List<FrameworkElement>();
        // 翻译服务一换，下面那几行和组下的隐私说明由另一组顶替：切换容器 tr-source（PANE-62）
        if (setup != null)
            rows.Add(SwapText("tr-source", Row(Strings.Settings_Translation_Source, online ? Strings.Settings_Translation_OnlineDescription : Strings.Settings_Translation_AiDescription,
                Seg([("Ai", "AI"), ("Online", Strings.Settings_Translation_Online)], online ? "Online" : "Ai", v =>
                {
                    trError = Try(() => SaveTranslation(x => x with { Source = Enum.Parse<TranslationSource>(v) }));
                    trResult = null;
                    Later(0);
                }, swap: "tr-source"))));
        var source = new List<FrameworkElement>();
        if (online) source.AddRange(OnlineRows(t, setup!));
        else if (!aiOn)
            // AI 能力停用：翻译能力照常开着，只是 AI 翻译用不了；就地启用（连带的确认照「能力」页的规矩）
            source.Add(Row(Strings.Settings_Translation_AiOff, setup != null ? Strings.Settings_Translation_AiOffDescription : Strings.Settings_Translation_AiOffOnlyDescription,
                Button(Strings.Settings_Translation_EnableAi, "ai", () => SetModule(ModuleIds.Ai, true))));
        else
        {
            if (app.Ai.Status == AiStatus.NotConfigured)
                source.Add(Row(Strings.Settings_Translation_AiNotConfigured, Strings.Settings_Translation_AiNotConfiguredDescription,
                    Button(Strings.Settings_Translation_GoToAi, null, () => ShowSection("ai"))));
            source.Add(cloud ? CloudTranslationModelRow(a) : TranslationModelRow(a));
        }
        rows.Add(Swap("tr-source", source));
        Group(Strings.Settings_Ai_Service, rows.ToArray(), online ? Strings.Settings_Translation_PrivacyNote : null, null, "tr-source.note");   // 组名同 AI 分区「服务」

        // 语言与自动翻译
        bool configured = online ? app.Translator?.Status == TranslationStatus.Ready : aiOn && app.Ai.Status != AiStatus.NotConfigured;
        var autoSwitch = Switch(a.AutoTranslateSelection, v => SaveAi(x => x with { AutoTranslateSelection = v }));
        autoSwitch.IsEnabled = configured;
        autoSwitch.Opacity = configured ? 1 : 0.4;
        Group(Strings.Settings_Translation_Preferences,
            Row(Strings.Settings_Ai_TargetLanguage, a.TranslateTarget == "auto" ? Strings.Settings_Ai_AutoLanguageDescription : null,
                Seg([("auto", Strings.Common_Auto), ("zh", Strings.Translate_LanguageChinese), ("en", Strings.Translate_LanguageEnglish), ("ja", Strings.Translate_LanguageJapanese)], a.TranslateTarget,
                    v => SaveAi(x => x with { TranslateTarget = v }))),
            // 超级面板自动翻译：所选服务没配好时开关灰掉（2026-10-30；PANE-47 起在线翻译看服务商是否配好，AI 看能力和服务）
            Row(Strings.Settings_Ai_AutoTranslate,
                !configured ? (online ? Strings.Settings_Translation_ConfigureFirst : Strings.Settings_Translation_AiFirst)
                : online ? Strings.Settings_Translation_AutoOnlineDescription : Strings.Settings_Ai_AutoTranslateDescription, autoSwitch));
    }

    // AI 分区里的联动说明（任务 196）：翻译能力开着时一行，说明翻译现在用不用 AI，并直达「翻译」分区
    void RenderAiTranslationLink(AiSettings a)
    {
        if (!app.Modules.IsActive(ModuleIds.Translation)) return;
        bool online = app.TranslationSetup != null && a.TranslationOptions.Source == TranslationSource.Online;
        Group(Strings.Common_Translate,
            Row(Strings.Settings_Translation_Source,
                online ? string.Format(Strings.Settings_Ai_TranslationUsesOnline, VendorLabel(a.TranslationOptions.Vendor)) : Strings.Settings_Ai_TranslationUsesAi,
                Button(Strings.Settings_Ai_OpenTranslation, null, () => ShowSection("translate"))));
    }

    IEnumerable<FrameworkElement> OnlineRows(TranslationSettings t, ITranslationSetup setup)
    {
        // 服务商：一排标签，同 AI 服务商；右边按钮打开该服务商的开通说明
        var chips = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6, Margin = new Thickness(14, 0, 14, 10) };
        foreach (var vendor in Enum.GetValues<TranslationVendor>())
        {
            var chip = Chip(VendorLabel(vendor));
            chip.Height = PaneTokens.ControlSm;
            chip.CornerRadius = new CornerRadius(PaneTokens.ControlSm / 2);
            if (vendor == t.Vendor) chip.BorderBrush = Accent();
            else chip.Tapped += (_, _) =>
            {
                BeginSwap("tr-vendor");   // 密钥、区域 / 应用 ID / 服务地址和测试换成这一家的（PANE-62）
                trError = Try(() => SaveTranslation(x => x with { Vendor = vendor }));
                trResult = null;
                Later(0);
            };
            chips.Children.Add(chip);
        }
        var stack = new StackPanel();
        stack.Children.Add(SwapText("tr-vendor", Row(Strings.Settings_Ai_Vendor, VendorDescription(t.Vendor),
            Button(t.Vendor == TranslationVendor.Libre ? Strings.Settings_Translation_Docs : Strings.Settings_Ai_GetKey, "external", () => OpenUrl(VendorUrl(t.Vendor))))));
        stack.Children.Add(chips);
        yield return stack;
        yield return Swap("tr-vendor", VendorRows(t, setup));
    }

    // 当前翻译服务商的配置几行和测试：换服务商时整块交接（tr-vendor）
    IEnumerable<FrameworkElement> VendorRows(TranslationSettings t, ITranslationSetup setup)
    {
        switch (t.Vendor)
        {
            case TranslationVendor.Azure:
                yield return SecretRow(setup, t.Vendor, "API Key", null);
                yield return Row(Strings.Settings_Translation_Region, Strings.Settings_Translation_RegionDescription,
                    CommitField("eastasia", 180, t.AzureRegion ?? "", TrCommit(v =>
                    {
                        if (v.Length > 0 && !TranslationSettings.ValidRegion(v.ToLowerInvariant())) return Strings.Settings_Translation_RegionInvalid;
                        return Try(() => SaveTranslation(x => x with { AzureRegion = v.Length == 0 ? null : v.ToLowerInvariant() }));
                    })));
                break;
            case TranslationVendor.Youdao:
                yield return Row(Strings.Settings_Translation_AppId, null,
                    CommitField(Strings.Settings_Translation_AppIdPlaceholder, 240, t.YoudaoAppId ?? "", TrCommit(v => Try(() => SaveTranslation(x => x with { YoudaoAppId = v.Length == 0 ? null : v })))));
                yield return SecretRow(setup, t.Vendor, Strings.Settings_Translation_AppSecret, null);
                break;
            case TranslationVendor.DeepL:
                yield return SecretRow(setup, t.Vendor, "API Key", Strings.Settings_Translation_DeepLKeyDescription);
                break;
            case TranslationVendor.Libre:
                yield return Row(Strings.Settings_Translation_Url, Strings.Settings_Translation_UrlDescription,
                    CommitField("https://translate.example.com", 300, t.LibreUrl ?? "", TrCommit(v =>
                    {
                        var url = v.TrimEnd('/');
                        if (url.Length > 0 && !TranslationSettings.ValidLibreUrl(url)) return Strings.Settings_Translation_UrlInvalid;
                        return Try(() => SaveTranslation(x => x with { LibreUrl = url.Length == 0 ? null : url }));
                    })));
                yield return SecretRow(setup, t.Vendor, "API Key", Strings.Settings_Translation_LibreKeyDescription);
                break;
        }

        var test = Button(trBusy != null ? Strings.Settings_Ai_Testing : Strings.Common_Test, null, () => _ = TestTranslation(setup, t.Vendor));
        Enable(test, trBusy == null);
        yield return trResult is { } r
            ? Row(Strings.Settings_Ai_TestConnection, null, Status(r.Ok, r.Text), test)
            : Row(Strings.Settings_Ai_TestConnection, Strings.Settings_Translation_TestDescription, test);
        if (trError != null) yield return Row(Strings.Common_NotSaved, null, Status(false, trError));
    }

    // 密钥：只显示掩码；输入框只在要改的时候用，保存后清空（同 AI 的 API Key）
    FrameworkElement SecretRow(ITranslationSetup setup, TranslationVendor vendor, string label, string? description)
    {
        var mask = setup.SecretMask(vendor);
        var box = new PasswordBox
        {
            PlaceholderText = mask == null ? Strings.Settings_Translation_SecretPlaceholder : Strings.Settings_Ai_ReplaceKey, Width = 220, Height = PaneTokens.ControlMd, Padding = new Thickness(10, 6, 10, 0),
            FontFamily = SmallStrongProto.FontFamily, FontSize = SmallStrongProto.FontSize,
        };
        void Save()
        {
            if (box.Password.Trim() is not { Length: > 0 } secret) return;
            trError = Try(() => setup.SaveSecret(vendor, secret));
            trResult = null;
            Later(0);
        }
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Save(); e.Handled = true; } };
        var wrap = new Border
        {
            Child = box, CornerRadius = new CornerRadius(((CornerRadius)Application.Current.Resources["PaneRadiusControl"]).TopLeft),
            Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        };
        var controls = new List<FrameworkElement> { wrap, Button(Strings.Common_Save, "check", Save) };
        if (mask != null) controls.Add(IconButton("close", Strings.Settings_Ai_DeleteKey, () => { trError = Try(() => setup.SaveSecret(vendor, "")); trResult = null; Later(0); }));
        return Row(label, mask != null ? string.Format(Strings.Settings_Ai_KeySaved, (object?)mask) : description ?? Strings.Settings_Ai_KeyDescription, controls);
    }

    async Task TestTranslation(ITranslationSetup setup, TranslationVendor vendor)
    {
        if (trBusy != null) return;
        trBusy = "test";
        trResult = null;
        Render();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var sample = await setup.TestAsync(vendor, timeout.Token);
            trResult = (true, string.Format(Strings.Settings_Translation_TestOk, sample));
        }
        catch (OperationCanceledException) { trResult = (false, Strings.Translation_Network); }
        catch (TranslationException e) { trResult = (false, TranslationText.Message(e)); }
        catch (Exception e) { trResult = (false, App.FailureReason(e) ?? Strings.Common_UnexpectedProblem); }
        finally { trBusy = null; }
        if (current.Id == "translate") Render();
    }

    // 输入框的错误显示在「翻译」组里，不进 AI 服务组的「未保存」
    Func<string, string?> TrCommit(Func<string, string?> commit) => v => { trError = commit(v); trResult = null; return null; };

    void SaveTranslation(Func<TranslationSettings, TranslationSettings> change) =>
        SaveAi(x => x with { Translation = change(x.TranslationOptions) });

    static string VendorLabel(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Azure => Strings.Settings_Translation_Azure,
        TranslationVendor.Youdao => Strings.Settings_Translation_Youdao,
        TranslationVendor.DeepL => "DeepL",
        _ => "LibreTranslate",
    };

    static string VendorDescription(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Azure => Strings.Settings_Translation_AzureDescription,
        TranslationVendor.Youdao => Strings.Settings_Translation_YoudaoDescription,
        TranslationVendor.DeepL => Strings.Settings_Translation_DeepLDescription,
        _ => Strings.Settings_Translation_LibreDescription,
    };

    // 不翻译：厂商开通说明的地址
    static string VendorUrl(TranslationVendor vendor) => vendor switch
    {
        TranslationVendor.Azure => "https://learn.microsoft.com/azure/ai-services/translator/create-translator-resource",
        TranslationVendor.Youdao => "https://ai.youdao.com/DOCSIRMA/html/trans/api/wbfy/index.html",
        TranslationVendor.DeepL => "https://www.deepl.com/your-account/keys",
        _ => "https://docs.libretranslate.com/",
    };
}
