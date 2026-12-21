using Pane.Contracts;

namespace Pane.Services.Memo;

/// <summary>
/// 备忘录窗口未保存编辑状态追踪（任务 200 11.3）：窗口编辑某条未写盘时登记，写盘、切走或关闭时撤销；
/// <see cref="NoteStore.Append"/> 在追加前查询，避免覆盖窗口尚未落盘的修改。
/// </summary>
internal sealed class NoteEditingTracker : INoteEditing
{
    readonly object gate = new();
    string? unsavedId;

    public void SetUnsaved(string? id)
    {
        lock (gate) unsavedId = string.IsNullOrEmpty(id) ? null : id;
    }

    public bool HasUnsavedEdits(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        lock (gate) return string.Equals(unsavedId, id, StringComparison.Ordinal);
    }
}
