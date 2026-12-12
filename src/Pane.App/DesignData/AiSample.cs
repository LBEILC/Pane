using Pane.Localization;
// 界面开发用的 AI 假服务：照原型 prototype/data.js 的 aiCanned，逐字吐出写好的结果。不联网。
// 环境变量 PANE_DESIGN_AI=notconfigured / error 用来预览「未配置」「出错」两种卡片；PANE_DESIGN_AI_INSTANT=1 一次吐完（截图用）。
// Pane 云 AI（PANE-35）：PANE_DESIGN_AI=points（点数已用完）/ keypoints（自定义接口里的 sk-pane- 额度用完）/ model（模型需要点数包）
// 在请求时报 AiCloudException；cloudoff / cloudsignin 直接让 Status 变成 CloudUnavailable（停用了 Pane 云 / 没登录）。
// 问题里带「公式」或「Markdown」时给一段含标题、公式、表格、引用、嵌套列表、代码块、链接的回答，看 Markdown 排版。
using System.Runtime.CompilerServices;
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class AiSample : IAiService
{
    static string? Design => Environment.GetEnvironmentVariable("PANE_DESIGN_AI");
    public AiStatus Status => Design switch { "notconfigured" => AiStatus.NotConfigured, "cloudoff" or "cloudsignin" => AiStatus.CloudUnavailable, _ => AiStatus.Ready };
    public AiCloudProblem? CloudProblem => Design switch { "cloudoff" => AiCloudProblem.CloudOff, "cloudsignin" => AiCloudProblem.SignInRequired, _ => null };
    static void ThrowDesigned()
    {
        switch (Design)
        {
            case "error": throw new AiNetworkException("连不上 AI 服务，请检查网络后重试。");
            case "points": throw new AiCloudException(AiCloudProblem.InsufficientPoints);
            case "keypoints": throw new AiCloudException(AiCloudProblem.InsufficientPoints, cloud: false);
            case "model": throw new AiCloudException(AiCloudProblem.ModelNotAllowed);
            case "cloudoff": throw new AiCloudException(AiCloudProblem.CloudOff);
            case "cloudsignin": throw new AiCloudException(AiCloudProblem.SignInRequired);
        }
    }
    public event EventHandler? StatusChanged { add { } remove { } }
    public string? CurrentModelName => Status == AiStatus.Ready ? "演示模型" : null;

    public IReadOnlyList<AiAction> Actions { get; } =
    [
        new("translate", "翻译", "translate", "把下面的文字翻译成{lang}：\n{text}"),
        new("summary", "总结", "note", "用一句话总结：\n{text}"),
        new("polish", "润色", "brush", "润色下面的文字，保持原意：\n{text}"),
        new("explain", "解释", "ai", "用通俗的话解释：\n{text}"),
    ];

    static readonly Dictionary<string, string> Translations = new()
    {
        ["Glassmorphism relies on background blur, translucency and a subtle highlight border."] = "玻璃拟态依靠背景模糊、半透明，以及一圈细微的高光边框。",
        ["Frosted glass makes the interface feel light, but text must stay readable."] = "磨砂玻璃让界面显得轻盈，但文字必须保持清晰可读。",
    };

    public async IAsyncEnumerable<string> RunAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // 模拟首字等待；设计预览 PANE_DESIGN_AI_WAIT=毫秒 拉长，好看清等待状态（issue 12）
        await Task.Delay(int.TryParse(Environment.GetEnvironmentVariable("PANE_DESIGN_AI_WAIT"), out var wait) ? wait : 350, cancellationToken);
        ThrowDesigned();
        var answer = request.ActionId switch
        {
            "translate" => Translations.GetValueOrDefault(request.Text)
                ?? (request.Text.Any(c => c is >= '一' and <= '龥') ? "(Demo) The English translation will appear here." : "（演示）这里显示 AI 返回的中文译文。"),
            "summary" => "（演示）一句话总结：界面要轻，但可读性优先。正式版由你配置的 AI 生成。",
            "polish" => "（演示）润色后：Frosted glass gives the interface a light, airy feel — as long as the text stays easy to read.",
            "explain" => "（演示）解释：Glassmorphism（玻璃拟态）是一种界面风格，用模糊的半透明面板模拟磨砂玻璃，再加细亮边增加层次。",
            _ => $"（演示）关于“{request.Question}”：正式版会把问题发给你在设置里配置的 AI 服务，回答像这样逐字出现。",
        };
        if (IsRich(request.Question)) answer = Rich;
        await foreach (var piece in Stream(answer, 28, cancellationToken)) yield return piece;
    }

    static bool IsRich(string? q) => q is not null && (q.Contains("公式") || q.Contains("Markdown", StringComparison.OrdinalIgnoreCase));

    static async IAsyncEnumerable<string> Stream(string answer, int delay, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("PANE_DESIGN_AI_INSTANT") == "1") { yield return answer; yield break; }
        var chars = answer.EnumerateRunes().Select(r => r.ToString()).ToArray();
        for (int i = 0; i < chars.Length; i += 2)
        {
            await Task.Delay(delay, cancellationToken);
            yield return string.Concat(chars.Skip(i).Take(2));
        }
    }

    const string Rich = "## 一元二次方程的求根公式\n\n"
        + "对于 $ax^2 + bx + c = 0$（$a \\neq 0$），两个根是：\n\n"
        + "$$x = \\frac{-b \\pm \\sqrt{b^2 - 4ac}}{2a}$$\n\n"
        + "其中**判别式** $\\Delta = b^2 - 4ac$ 决定根的情况：\n\n"
        + "| 判别式 | 根的情况 |\n|:--|:--|\n"
        + "| $\\Delta > 0$ | 两个不相等的实根 |\n| $\\Delta = 0$ | 两个相等的实根 |\n| $\\Delta < 0$ | 没有实根，有一对共轭复根 |\n\n"
        + "> 小提示：系数是小数时，先乘上公分母再算，*更不容易出错*。\n\n"
        + "1. 先算 $\\Delta$；\n2. 再代入公式：\n   - 取 `+` 得 $x_1$\n   - 取 `-` 得 $x_2$\n\n"
        + "```python\nimport math\nx1 = (-b + math.sqrt(b * b - 4 * a * c)) / (2 * a)\n```\n\n"
        + "更多推导见 [维基百科](https://zh.wikipedia.org/wiki/一元二次方程)。";

    public Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AiModel>>([new("demo", "演示模型"), new("demo-mini", "演示模型 mini")]);

    public string? TranslationModelName => Status == AiStatus.Ready ? "演示模型 mini" : null;
    public string? CurrentModelId => Status == AiStatus.Ready ? "demo" : null;

    // 对话：照原型 answerFor，按关键词给一段写好的回答（含列表、行内代码、代码块，看排版用）
    public async IAsyncEnumerable<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, string? modelId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(320, cancellationToken);
        ThrowDesigned();
        var q = messages.LastOrDefault(m => m.Role == AiChatRole.User)?.Text ?? "";
        string answer;
        // 识别图片（162）：演示图是原型 samples/ocr-notice.svg 那张群公告
        if (messages.Any(m => m.Images is { Count: > 0 }) && q == Strings.Image_OcrPrompt)
            answer = "**周四评审安排**\n发布于 11月26日 18:20\n\n时间：11月28日（周四）下午 3:00\n地点：3 楼大会议室，线上同步开腾讯会议\n议题：\n\n1. 启动器新版交互走查（20 分钟）\n2. 剪贴板图片识别方案（15 分钟）\n3. 下周排期（10 分钟）\n\n请各位提前看一遍原型，问题写在文档评论里。";
        else if (messages.Any(m => m.Images is { Count: > 0 }) && q == Strings.Image_DescribePrompt)
            answer = "这是一张群公告的截图：设计组通知 **11月28日（周四）下午 3:00** 在 3 楼大会议室开评审，线上同步开腾讯会议。\n\n- 议题三项：启动器交互走查、剪贴板图片识别方案、下周排期；\n- 要求提前看原型，问题写在文档评论里；\n- 底部有一个「我知道了」按钮。";
        else if (q.Contains("玻璃") || q.Contains("清晰") || q.Contains("glass", StringComparison.OrdinalIgnoreCase))
            answer = "让玻璃上的文字保持清晰，主要靠三件事：背景要糊、底色要压、文字要够实。\n\n- 模糊半径不低于 30 像素，背后的细节糊掉，文字才不打架；\n- 深色主题加一层深色着色（约 40%），亮壁纸也压得住；\n- 正文用不透明的文字色，`主题色` 只用在小面积的强调上。";
        else if (q.Contains("代码") || q.Contains("函数") || q.Contains("防抖"))
            answer = "可以用一个简单的防抖函数：每次输入都重新计时，停手 600 毫秒后才真正执行。\n\n```\nfunction debounce(fn, ms = 600) {\n  let t;\n  return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };\n}\n```";
        else if (IsRich(q))
            answer = Rich;
        else
            answer = $"（演示）关于「{q}」：正式版会把这段对话发给你在设置里配置的 AI，回答逐字流出来。\n\n可以接着追问，上下文会一直带着；关掉窗口就清空。";
        await foreach (var piece in Stream(answer, 24, cancellationToken)) yield return piece;
    }
}

/// <summary>超级面板非 AI 动作的假实现：什么都不做（不开网页、不写剪贴板、不粘贴）。</summary>
public sealed class SelectionActionsSample : ISelectionActions
{
    public Task SearchWebAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CopyAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReplaceSelectionAsync(string text, nint window, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CopyFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken) => Task.CompletedTask;   // PANE-31
    public Task SendKeysAsync(IReadOnlyList<Settings.Hotkey> keys, nint window, CancellationToken cancellationToken) => Task.CompletedTask;   // 184：演示不发键
    public Task OpenCustomAsync(Settings.SuperCustomAction action, SuperActionContext context, CancellationToken cancellationToken) => Task.CompletedTask;   // 184：演示不打开
}
