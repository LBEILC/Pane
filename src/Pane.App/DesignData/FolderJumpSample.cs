// 文件对话框跳转的演示数据（设计负责人，038）：两个开着的资源管理器、四个最近用过的文件夹；跳转什么都不做。
// 199：PANE_DESIGN_ARKE 加上 Arke 里打开的文件夹——不设 = 没有 Arke（和以前一样）；1 = Arke 组排在资源管理器后面；
// first = 最近用的是 Arke，Arke 组排第一（Ctrl+G 跳它）。超级面板和对话框搜索条的演示数据也认这个变量（Compose）。
using Pane.Contracts;

namespace Pane.DesignData;

public sealed class FolderJumpSample : IFolderJump
{
    public event EventHandler<FolderJumpRequest>? MenuRequested { add { } remove { } }

    public IReadOnlyList<FolderJumpEntry> Entries() => Compose(
    [
        new(@"D:\照片\2026-10 青岛", "2026-10 青岛", FolderJumpSource.Explorer),
        new(@"C:\Users\你\Downloads", "下载", FolderJumpSource.Explorer),
    ],
    [
        new(@"D:\项目\海报\导出", "导出", FolderJumpSource.Arke),
        new(@"D:\素材\字体", "字体", FolderJumpSource.Arke),
        new(@"\NAS\共享\合同", "合同", FolderJumpSource.Arke),
    ],
    [
        new(@"D:\工作\季度汇报", "季度汇报", FolderJumpSource.Recent),
        new(@"D:\工作\合同\2026", "2026", FolderJumpSource.Recent),
        new(@"C:\Users\你\Desktop", "桌面", FolderJumpSource.Recent),
        new(@"E:\", "本地磁盘 (E:)", FolderJumpSource.Recent),
    ]);

    /// <summary>按 PANE_DESIGN_ARKE 拼演示列表：开着的两组谁在前、要不要 Arke 组；最近使用始终在最后。</summary>
    public static IReadOnlyList<FolderJumpEntry> Compose(FolderJumpEntry[] explorer, FolderJumpEntry[] arke, FolderJumpEntry[] recent) =>
        Environment.GetEnvironmentVariable("PANE_DESIGN_ARKE") switch
        {
            null or "" or "0" => [.. explorer, .. recent],
            "first" => [.. arke, .. explorer, .. recent],
            _ => [.. explorer, .. arke, .. recent],
        };

    public Task JumpAsync(nint dialog, string path, CancellationToken cancellationToken) => Task.CompletedTask;
}
