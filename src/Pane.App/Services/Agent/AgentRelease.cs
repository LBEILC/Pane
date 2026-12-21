namespace Pane.Services.Agent;

// Agent 接口放出开关（任务 200 3.5、第九节）。2026-12-17 用户定放出：能力列进「能力」页（仍默认停用），
// 安装器把 <安装目录>\bin 写进用户 PATH。卸载时清理 PATH 不受它控制，始终执行。
internal static class AgentRelease
{
    public const bool Released = true;
}
