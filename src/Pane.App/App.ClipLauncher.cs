using Pane.Contracts;
using Pane.Hosting;
using Pane.Views;

namespace Pane;

// 剪贴板配合启动器（设计，2026-11-08 用户定）：启动器开着时按剪贴板热键，启动器不收起、剪贴板叠在上面（激活方式）；
// 在剪贴板里选一条（Enter、点、Alt+数字）交给启动器：单行短文字填进输入框，别的当附件。剪贴板收起后焦点回到启动器。
public sealed partial class App
{
    bool clipboardOverLauncher;

    /// <summary>要叠在启动器上打开时返回启动器面板（呼出时不收起它），否则 null。</summary>
    GlassPanel? ClipboardOverLauncher(GlassPanel clipboard)
    {
        bool over = clipboard.View is ClipboardView && !clipboard.Shown && ModuleGate.On(ModuleIds.Launcher)
            && panels.TryGetValue("launcher", out var launcher) && launcher.Shown && ReferenceEquals(current, launcher);
        if (clipboard.View is ClipboardView view) view.ForLauncher = over;
        clipboardOverLauncher = over;
        return over ? panels["launcher"] : null;
    }

    /// <summary>剪贴板条目「存入密钥库」（PANE-99）：打开设置 → Agent 接口，存入表单的值取自这一条。Agent 接口没在运行时什么也不做。</summary>
    void SaveClipToVault(ClipEntry entry)
    {
        if (Modules?.IsActive(ModuleIds.Agent) != true) return;
        OpenSettings("agent");
        if (settings?.View is SettingsView v) v.StartVaultFromClip(entry);
    }

    /// <summary>剪贴板模块装配时接上（App.Modules）。</summary>
    void WireClipboardLauncher(GlassPanel panel, ClipboardView view)
    {
        view.OpenWords += (_, entry) => { if (entry.Text is { } text) ShowWords(text, entry.Source, fromClipboard: true); };   // 分词（093）
        view.OpenJson += (_, entry) => { if (entry.Text is { } text) ShowJson(text, string.Format(Localization.Strings.Words_FromClipboardApp, entry.Source), atClipboard: true); };   // JSON 工具（issue 135）
        view.OpenImage += (_, entry) => ShowImage(entry, null, fromLauncher: false);   // 识别图片（162）
        view.SaveMemo += (_, entry) => { if (entry.Text is { } text) SaveToMemo(text, entry.Tags); };   // 备忘录（123）；带上这条的标签（144）
        view.SaveToVault += (_, entry) => SaveClipToVault(entry);   // 存入密钥库（PANE-99）
        view.PinToScreen += (_, entry) => PinClipEntry(entry);   // 贴到屏幕（PANE-24）：面板自己按钉住与否决定收不收
        view.UseInLauncher += (_, entry) =>
        {
            launcherView?.Use(entry);
            panel.Hide();   // Hiding 里把焦点还给启动器
        };
        panel.Hiding += (_, _) =>
        {
            if (!clipboardOverLauncher) return;
            clipboardOverLauncher = false;
            view.ForLauncher = false;
            if (panels.TryGetValue("launcher", out var launcher) && launcher.Shown) { current = launcher; launcher.Refocus(); }
        };
    }
}
