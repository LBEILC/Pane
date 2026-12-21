using System.Text.Json;
using Pane.Localization;

namespace Pane.Services.Agent;

// 命令输出（任务 200 4.2）：成功 {"ok":true,"result":{…}}，失败 {"ok":false,"error":{…}}。
// 默认紧凑单行，--pretty 缩进 2 格；message、hint 跟随 Pane 的界面语言。
internal static class AgentOutput
{
    public static bool WantsPretty(IReadOnlyList<string> argv) => argv.Contains("--pretty");

    /// <summary>secret get / secret run：标准输出是值或子进程的，自己的错误写标准错误。</summary>
    public static bool IsRaw(IReadOnlyList<string> argv) => argv.Count >= 2 && argv[0] == "secret" && argv[1] is "get" or "run";

    public static string Success(bool pretty, Action<Utf8JsonWriter> result) => AgentJson.Object(pretty, w =>
    {
        w.WriteBoolean("ok", true);
        w.WriteStartObject("result");
        result(w);
        w.WriteEndObject();
    });

    /// <summary>错误 JSON。values 依次填进 message 和 hint 的占位符。</summary>
    public static string Error(string code, bool pretty, IReadOnlyList<KeyValuePair<string, object?>>? details = null, params object?[] values)
    {
        var (message, hint) = Text(code);
        return AgentErrors.Json(code, string.Format(message, values), hint == null ? null : string.Format(hint, values), details, pretty);
    }

    /// <summary>Pane 这一侧会产生的错误码。入口自己的错误（第 6 类连接错误、stdin_unavailable、interrupted 等）由入口写。</summary>
    public static readonly string[] Codes =
    [
        "missing_command", "unknown_command", "missing_argument", "unknown_option", "invalid_argument", "conflicting_arguments",
        "stdin_unavailable", "command_missing", "part_required", "clip_not_found", "memo_not_found", "secret_not_found", "part_not_found",
        "capability_disabled", "module_disabled", "not_available", "history_unavailable", "clip_not_text", "image_not_local", "out_exists",
        "secret_exists", "value_too_short", "value_too_long", "permission_unsupported", "memo_busy", "memo_too_long", "response_too_large",
        "test_unsupported", "confirm_denied", "confirm_canceled", "confirm_timeout", "version_mismatch", "secret_unreadable",
        "storage_failed", "fetch_failed", "network_error", "internal_error", "secret_rejected",
    ];

    static (string Message, string? Hint) Text(string code) => code switch
    {
        "missing_command" => (Strings.Agent_MissingCommand_Message, Strings.Agent_MissingCommand_Hint),
        "unknown_command" => (Strings.Agent_UnknownCommand_Message, Strings.Agent_UnknownCommand_Hint),
        "missing_argument" => (Strings.Agent_MissingArgument_Message, Strings.Agent_MissingArgument_Hint),
        "unknown_option" => (Strings.Agent_UnknownOption_Message, Strings.Agent_UnknownOption_Hint),
        "invalid_argument" => (Strings.Agent_InvalidArgument_Message, Strings.Agent_InvalidArgument_Hint),
        "conflicting_arguments" => (Strings.Agent_ConflictingArguments_Message, Strings.Agent_ConflictingArguments_Hint),
        "stdin_unavailable" => (Strings.Agent_StdinUnavailable_Message, Strings.Agent_StdinUnavailable_Hint),
        "command_missing" => (Strings.Agent_CommandMissing_Message, Strings.Agent_CommandMissing_Hint),
        "part_required" => (Strings.Agent_PartRequired_Message, Strings.Agent_PartRequired_Hint),
        "clip_not_found" => (Strings.Agent_ClipNotFound_Message, Strings.Agent_ClipNotFound_Hint),
        "memo_not_found" => (Strings.Agent_MemoNotFound_Message, Strings.Agent_MemoNotFound_Hint),
        "secret_not_found" => (Strings.Agent_SecretNotFound_Message, Strings.Agent_SecretNotFound_Hint),
        "part_not_found" => (Strings.Agent_PartNotFound_Message, Strings.Agent_PartNotFound_Hint),
        "capability_disabled" => (Strings.Agent_CapabilityDisabled_Message, Strings.Agent_CapabilityDisabled_Hint),
        "module_disabled" => (Strings.Agent_ModuleDisabled_Message, Strings.Agent_ModuleDisabled_Hint),
        "not_available" => (Strings.Agent_NotAvailable_Message, Strings.Agent_NotAvailable_Hint),
        "history_unavailable" => (Strings.Agent_HistoryUnavailable_Message, Strings.Agent_HistoryUnavailable_Hint),
        "clip_not_text" => (Strings.Agent_ClipNotText_Message, Strings.Agent_ClipNotText_Hint),
        "image_not_local" => (Strings.Agent_ImageNotLocal_Message, Strings.Agent_ImageNotLocal_Hint),
        "out_exists" => (Strings.Agent_OutExists_Message, Strings.Agent_OutExists_Hint),
        "secret_exists" => (Strings.Agent_SecretExists_Message, Strings.Agent_SecretExists_Hint),
        "value_too_short" => (Strings.Agent_ValueTooShort_Message, Strings.Agent_ValueTooShort_Hint),
        "value_too_long" => (Strings.Agent_ValueTooLong_Message, Strings.Agent_ValueTooLong_Hint),
        "permission_unsupported" => (Strings.Agent_PermissionUnsupported_Message, Strings.Agent_PermissionUnsupported_Hint),
        "memo_busy" => (Strings.Agent_MemoBusy_Message, Strings.Agent_MemoBusy_Hint),
        "memo_too_long" => (Strings.Agent_MemoTooLong_Message, Strings.Agent_MemoTooLong_Hint),
        "response_too_large" => (Strings.Agent_ResponseTooLarge_Message, Strings.Agent_ResponseTooLarge_Hint),
        "test_unsupported" => (Strings.Agent_TestUnsupported_Message, Strings.Agent_TestUnsupported_Hint),
        "confirm_denied" => (Strings.Agent_ConfirmDenied_Message, Strings.Agent_ConfirmDenied_Hint),
        "confirm_canceled" => (Strings.Agent_ConfirmCanceled_Message, Strings.Agent_ConfirmCanceled_Hint),
        "confirm_timeout" => (Strings.Agent_ConfirmTimeout_Message, Strings.Agent_ConfirmTimeout_Hint),
        "version_mismatch" => (Strings.Agent_VersionMismatch_Message, Strings.Agent_VersionMismatch_Hint),
        "secret_unreadable" => (Strings.Agent_SecretUnreadable_Message, Strings.Agent_SecretUnreadable_Hint),
        "storage_failed" => (Strings.Agent_StorageFailed_Message, Strings.Agent_StorageFailed_Hint),
        "fetch_failed" => (Strings.Agent_FetchFailed_Message, Strings.Agent_FetchFailed_Hint),
        "network_error" => (Strings.Agent_NetworkError_Message, Strings.Agent_NetworkError_Hint),
        "internal_error" => (Strings.Agent_InternalError_Message, Strings.Agent_InternalError_Hint),
        "secret_rejected" => (Strings.Agent_SecretRejected_Message, Strings.Agent_SecretRejected_Hint),
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}
