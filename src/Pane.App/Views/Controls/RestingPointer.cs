// 静止的指针不抢选中：面板在指针下面出现、或列表在指针下面换了一批、滚了位置时，XAML 也会发 PointerMoved。
// 「悬停即选中」的列表先问一句指针真的动过没有，免得改掉默认选中项或键盘刚选的那一项（启动器 PR 142 的做法，2026-12-23 推到各面板）。
using Pane.Hosting;

namespace Pane.Views.Controls;

struct RestingPointer
{
    Native.Point at;
    bool released;

    /// <summary>以指针现在的位置为静止点。面板显示前调用。</summary>
    public void Rest() { Native.GetCursorPos(out at); released = false; }

    /// <summary>下一次移动事件不管位置变没变都算动过（滚轮滚动之后）。</summary>
    public void Release() => released = true;

    /// <summary>指针离开了上次的位置（或刚 Release 过）；同时记下新位置。</summary>
    public bool Moved()
    {
        Native.GetCursorPos(out var now);
        if (!released && now.Equals(at)) return false;
        at = now;
        released = false;
        return true;
    }
}
