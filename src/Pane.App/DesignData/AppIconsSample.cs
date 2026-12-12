// 设置页「应用图标」的假数据（演示模式没有启动器索引）。没有位图，界面用占位图块。
using Pane.Contracts;
namespace Pane.DesignData;

public sealed class AppIconsSample : IAppIconCatalog
{
    public IReadOnlyList<AppIconInfo> Apps() =>
    [
        new("app:photoshop", "Adobe Photoshop", null, AppIconKind.Full),
        new("app:obs", "OBS Studio", null, AppIconKind.Plate),
        new("app:steam", "Steam", null, AppIconKind.Neutral),
        new("app:wechat", "微信", null, AppIconKind.Full),
        new("app:netease", "网易云音乐", null, AppIconKind.Plate),
        new("app:vscode", "Visual Studio Code", null, AppIconKind.Plate),
        // 2026-12-10 补到 22 个（Issue #127）：超级面板常用应用多于 8 个时分页，演示要能翻到第 3 页
        new("app:terminal", "终端", null, AppIconKind.Plate),
        new("app:notepad", "记事本", null, AppIconKind.Plate),
        new("app:calc", "计算器", null, AppIconKind.Plate),
        new("app:edge", "Microsoft Edge", null, AppIconKind.Full),
        new("app:explorer", "文件资源管理器", null, AppIconKind.Full),
        new("app:snip", "截图工具", null, AppIconKind.Plate),
        new("app:paint", "画图", null, AppIconKind.Full),
        new("app:meeting", "腾讯会议", null, AppIconKind.Full),
        new("app:qq", "QQ", null, AppIconKind.Full),
        new("app:dingtalk", "钉钉", null, AppIconKind.Full),
        new("app:word", "Word", null, AppIconKind.Full),
        new("app:excel", "Excel", null, AppIconKind.Full),
        new("app:powerpoint", "PowerPoint", null, AppIconKind.Full),
        new("app:figma", "Figma", null, AppIconKind.Neutral),
        new("app:blender", "Blender", null, AppIconKind.Neutral),
        new("app:settings", "设置", null, AppIconKind.Plate),
    ];
    public bool Rebuilding => false;
    public event EventHandler? Changed { add { } remove { } }
}
