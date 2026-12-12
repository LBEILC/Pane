// Pane 云 AI 用不了时的引导（PANE-35，设计负责人）：AI 结果卡片、翻译窗口、对话窗口共用。
// 按原因给一句说明 + 一个直达按钮（充值、前往设置、前往登录），不自动改用别的接入方式。原型：prototype/settings.html#ai 的「原型演示」。
// 充值点数暂不开放（2026-12-11 用户定，2.0）：RechargeEnabled 关着时界面里没有任何充值入口，点数不足只说明并指向设置（改用自定义接口）。
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Views;

internal static class AiCloudGuide
{
    /// <summary>
    /// Pane 云 AI「充值点数」的总开关（2026-12-11 用户定：2.0 暂不开放）。关着时设置页的「充值点数」按钮、就地展开的充值区、
    /// 外部 API Key 未解锁时的「充值」按钮都不显示，窗口里的点数不足引导改为「前往设置」，文案不再提「请充值」。
    /// 充值代码都保留，重新开放只改这里（原型 prototype/settings.js 的 AI_RECHARGE_ENABLED 同步改）。
    /// 用 static readonly 而不是 const：避免关着时充值分支被编译器报「无法访问的代码」。
    /// </summary>
    public static readonly bool RechargeEnabled = false;

    /// <summary>说明、按钮文字、按钮打开的设置分区（"ai" / "account"）。cloud = false：请求走的是「自定义接口」里填的 sk-pane- 密钥。</summary>
    public static (string Text, string Button, string Section) For(AiCloudProblem problem, bool cloud = true) => problem switch
    {
        AiCloudProblem.InsufficientPoints when RechargeEnabled => (cloud ? Strings.Ai_Cloud_InsufficientPoints : Strings.Ai_Cloud_KeyInsufficientPoints, Strings.Ai_Cloud_Recharge, "ai"),
        AiCloudProblem.InsufficientPoints => (cloud ? Strings.Ai_Cloud_InsufficientPointsNoRecharge : Strings.Ai_Cloud_KeyInsufficientPointsNoRecharge, Strings.Common_GoToSettings, "ai"),
        AiCloudProblem.ModelNotAllowed => (RechargeEnabled ? Strings.Ai_Cloud_ModelNotAllowed : Strings.Ai_Cloud_ModelNotAllowedNoRecharge, Strings.Common_GoToSettings, "ai"),
        AiCloudProblem.SignInRequired => (Strings.Ai_Cloud_SignIn, Strings.Settings_Ai_GoToSignIn, "account"),
        _ => (Strings.Ai_Cloud_Off, Strings.Common_GoToSettings, "ai"),
    };

    public static (string Text, string Button, string Section) For(AiCloudException e) => For(e.Problem, e.Cloud);

    /// <summary>选了 Pane 云 AI 但现在用不了（AiStatus.CloudUnavailable）时的引导；不是这种状态返回 null。</summary>
    public static (string Text, string Button, string Section)? ForStatus(IAiService ai) =>
        ai.Status == AiStatus.CloudUnavailable ? For(ai.CloudProblem ?? AiCloudProblem.CloudOff) : null;

    public static void Open(string section) => ((App)Microsoft.UI.Xaml.Application.Current).OpenSettings(section);
}
