// 剪贴板拖出（设计负责人，PANE-115，issue 143）。docs/design.md「从剪贴板拖出」。
// 条目按住移动超过 6 像素开始拖，单击照常粘贴（同启动器、文件窗口）；面板的淡出、穿透、恢复由宿主做（IPanelDragSource）。
// 交给目标的内容同粘贴：文字（带格式的连同格式）、图片文件、文件本身。
using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Pane.Contracts;
using Pane.Localization;
using Pane.Views.Clipboard;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;

namespace Pane.Views;

public sealed partial class ClipboardView
{
    public event EventHandler? DragOutStarted;
    public event EventHandler<bool>? DragOutEnded;
    /// <summary>正在拖出：悬停、按键、历史变化都先不动列表。</summary>
    internal bool DraggingOut { get; private set; }

    FrameworkElement? pressRow;
    Point pressAt;
    IAsyncOperation<DataPackageOperation>? dragOperation;

    // 触摸留给滚动。叠在启动器上打开时是挑一条交给启动器，不拖出
    void OnListPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(Sections);
        pressRow = p.Properties.IsLeftButtonPressed && e.Pointer.PointerDeviceType != PointerDeviceType.Touch
            && !InMode && !ForLauncher && !DraggingOut && RowFrom(e.OriginalSource) is { } row ? ContainerOf(row) : null;
        pressAt = p.Position;
    }

    async void TryStartDrag(PointerRoutedEventArgs e)
    {
        if (pressRow is not { } element || RowFrom(element) is not { } row) { pressRow = null; return; }
        var p = e.GetCurrentPoint(Sections);
        if (!p.Properties.IsLeftButtonPressed) { pressRow = null; return; }
        if (Math.Abs(p.Position.X - pressAt.X) < 6 && Math.Abs(p.Position.Y - pressAt.Y) < 6) return;
        pressRow = null;
        if (row.Index != selected) Select(row.Index, scroll: false);
        if (FetchInsteadOfDrag(row.Entry)) return;

        var id = row.Entry.Id;
        var result = DataPackageOperation.None;
        element.DragStarting += OnRowDragStarting;
        DraggingOut = true;
        DragOutStarted?.Invoke(this, EventArgs.Empty);
        try
        {
            dragOperation = element.StartDragAsync(e.GetCurrentPoint(element));
            result = await dragOperation;
        }
        catch (Exception) { }   // 取消（Esc）或目标出错都按没放下处理；内容取不出来时 OnRowDragStarting 已提示
        finally
        {
            element.DragStarting -= OnRowDragStarting;
            dragOperation = null;
            DraggingOut = false;
        }
        bool dropped = result != DataPackageOperation.None;
        DragOutEnded?.Invoke(this, dropped);
        if (dropped) { history.MarkDropped(id); if (visible) AfterUse(); }
        else if (visible) Render(keepSelection: true);
    }

    void CancelDrag() => dragOperation?.Cancel();

    // 别的电脑来的内容还不在本机：同粘贴先获取，这次不拖，条目上显示进度；收好后再拖
    bool FetchInsteadOfDrag(ClipEntry e)
    {
        if (FetchInsteadOfPaste(e)) return true;
        if (e.Kind != ClipKind.Image || e.SourceDevice is null || e.Original == ClipOriginal.Local) return false;
        if (e.Original != ClipOriginal.Downloading) _ = FetchImage(e.Id);
        return true;
    }

    async Task FetchImage(string id)
    {
        try { await history.DragContentAsync(id, CancellationToken.None); }
        catch (Exception e) { ((App)Application.Current).ReportFailure(Strings.Clipboard_DragOut, e); }
    }

    async void OnRowDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (RowFrom(sender) is not { } row) { args.Cancel = true; return; }
        var deferral = args.GetDeferral();
        try
        {
            var content = await history.DragContentAsync(row.Entry.Id, CancellationToken.None);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            args.AllowedOperations = DataPackageOperation.Copy;
            if (content.Paths.Count > 0)
            {
                var items = new List<IStorageItem>();
                foreach (var path in content.Paths)
                    items.Add(Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path));
                args.Data.SetStorageItems(items);
                return;
            }
            args.Data.SetText(content.Text ?? "");
            // 保存的是系统给的原始字节，末尾可能有 0；CF_HTML 头里的偏移按 UTF-8 字节算，原样交回去就对得上
            if (content.Html is { Length: > 0 } html) args.Data.SetHtmlFormat(Encoding.UTF8.GetString(html).TrimEnd('\0'));
            if (content.Rtf is { Length: > 0 } rtf) args.Data.SetRtf(Encoding.Latin1.GetString(rtf).TrimEnd('\0'));
        }
        catch (Exception e)
        {
            args.Cancel = true;
            ((App)Application.Current).ReportFailure(Strings.Clipboard_DragOut, e);
        }
        finally { deferral.Complete(); }
    }
}
