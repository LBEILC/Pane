using System.Runtime.InteropServices;
using Pane.Services.Agent;

namespace Pane.Cli;

// 入口自己产生的错误文案（任务 200 3.4 末段）。入口不读 Pane 的数据文件，取不到 Pane 的界面语言，
// 按系统界面语言选简繁：台湾、香港、澳门用繁体，其余用简体。错误码不受影响。
internal static class EntryText
{
    static readonly bool traditional = Traditional(GetUserDefaultUILanguage());

    internal static bool Traditional(ushort language) => language is 0x0404 or 0x0C04 or 0x1404;

    // code → (简体 message, 简体 hint, 繁体 message, 繁体 hint)；hint 为 null 表示不写。
    static readonly Dictionary<string, (string Message, string? Hint, string MessageHant, string? HintHant)> texts = new(StringComparer.Ordinal)
    {
        ["pane_start_failed"] = ("无法启动 Pane", "请用户确认 Pane 已安装且能正常打开",
            "無法啟動 Pane", "請使用者確認 Pane 已安裝且能正常開啟"),
        ["pane_start_timeout"] = ("Pane 启动超时", "稍后重试；仍失败请用户手动打开 Pane，或设置环境变量 PANE_AGENT_START_TIMEOUT 放宽等待",
            "Pane 啟動超時", "稍後重試；仍失敗請使用者手動開啟 Pane，或設定環境變數 PANE_AGENT_START_TIMEOUT 放寬等待"),
        ["pane_unreachable"] = ("无法连接 Pane", "稍后重试；仍失败请用户重启 Pane",
            "無法連線 Pane", "稍後重試；仍失敗請使用者重啟 Pane"),
        ["pane_elevated"] = ("Pane 与命令行的管理员权限不一致，无法连接", "请用户以相同权限运行 Pane 和终端（通常都用普通权限）",
            "Pane 與命令列的管理員權限不一致，無法連線", "請使用者以相同權限執行 Pane 和終端機（通常都用普通權限）"),
        ["pane_no_response"] = ("Pane 未在 {0} 秒内返回结果", "稍后重试；仍失败请用户重启 Pane",
            "Pane 未在 {0} 秒內返回結果", "稍後重試；仍失敗請使用者重啟 Pane"),
        ["stdin_unavailable"] = ("未从标准输入读到内容", "通过管道传入内容，或改用 --text",
            "未從標準輸入讀到內容", "透過管道傳入內容，或改用 --text"),
        ["invalid_argument"] = ("参数 {0} 的值无效：{1}", "按 pane guide 中的格式重新填写",
            "參數 {0} 的值無效：{1}", "按 pane guide 中的格式重新填寫"),
        ["interrupted"] = ("已中断", null, "已中斷", null),
        ["internal_error"] = ("Pane 内部错误（{0}）", "稍后重试；仍失败请用户反馈",
            "Pane 內部錯誤（{0}）", "稍後重試；仍失敗請使用者回報問題"),
        ["command_not_executable"] = ("无法运行程序：{0}", "确认程序存在且可以执行",
            "無法執行程式：{0}", "確認程式存在且可以執行"),
        ["command_not_found"] = ("找不到程序：{0}", "写完整路径，或确认程序在 PATH 中",
            "找不到程式：{0}", "寫完整路徑，或確認程式在 PATH 中"),
    };

    internal static IEnumerable<string> Codes => texts.Keys;

    /// <summary>「超过 1 MB」：--stdin 超限时 invalid_argument 的 reason。</summary>
    internal static string StdinTooLarge(bool? hant = null) => (hant ?? traditional) ? "超過 1 MB" : "超过 1 MB";

    /// <summary>secret run 运行 .cmd / .bat 而参数含换行时 invalid_argument 的 reason（cmd 无法安全接收这类参数）。</summary>
    internal static string BatchNewline(bool? hant = null) => (hant ?? traditional) ? "批次檔的參數不能含換行" : "批处理文件的参数不能含换行";

    /// <summary>错误 JSON（末尾换行）。args 依次填进 message 的占位符；details 原样写。</summary>
    internal static string Error(string code, bool pretty, IReadOnlyList<KeyValuePair<string, object?>>? details, bool? hant, params object?[] args)
    {
        var text = texts[code];
        bool t = hant ?? traditional;
        string message = string.Format(t ? text.MessageHant : text.Message, args);
        return AgentErrors.Json(code, message, t ? text.HintHant : text.Hint, details, pretty);
    }

    [DllImport("kernel32.dll")]
    static extern ushort GetUserDefaultUILanguage();
}
