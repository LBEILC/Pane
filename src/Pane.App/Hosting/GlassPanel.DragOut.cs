using System.Diagnostics;

namespace Pane.Hosting;

public sealed partial class GlassPanel
{
    const nuint DragOutTimer = 178;
    bool dragOut, dragYielded;
    readonly Stopwatch dragFade = new();
    float dragStartOpacity;

    void BeginDragOut(object? sender, EventArgs args)
    {
        if (disposing || !Shown || dragOut) return;
        dragOut = true;
        // 窗口的 WM_TIMER 在 OLE 模态消息循环中也能分发。
        Native.SetTimer(Input, DragOutTimer, 40, 0);
    }

    void CheckDragOut()
    {
        if (dragYielded) { StepDragFade(); return; }
        if (Native.GetCursorPos(out var point)) CheckDragOutAt(point.X, point.Y);
    }

    void CheckDragOutAt(int x, int y)
    {
        if (!dragOut || dragYielded || !Shown) return;
        double left = positionX + 48 * dpi, top = positionY + 48 * dpi;
        if (x >= left && x < left + Width * dpi && y >= top && y < top + Height * dpi) return;
        dragYielded = true;
        if (animating) { animating = false; StopAnimations(); scale = 1; Layout(positionX, positionY); }
        dragStartOpacity = opacity;
        dragFade.Restart();
        windows.SetDragThrough(true);
        // OLE 拖动中常规队列计时器可能暂停；窗口计时器也推进同一份透明度。
        Native.SetTimer(Input, DragOutTimer, 16, 0);
    }

    void StepDragFade()
    {
        if (!dragFade.IsRunning || animating) return;
        double duration = Math.Max(1, GlassParameters.Token("PaneDurFast") * parameters.Current.MotionSpeed);
        double t = Math.Min(1, dragFade.Elapsed.TotalMilliseconds / duration);
        opacity = (float)(dragStartOpacity * (1 - Ease(t, smooth)));
        windows.SetOpacity(opacity);
        if (t >= 1) { dragFade.Stop(); Native.KillTimer(Input, DragOutTimer); }
    }

    void EndDragOut(object? sender, bool dropped)
    {
        if (!dragOut) return;
        Native.KillTimer(Input, DragOutTimer);
        if (dragYielded)
        {
            dragFade.Stop();
            windows.SetDragThrough(false);
            opacity = dropped && !IsPinned || !Shown ? 0 : 1;   // 钉住的剪贴板放下后留着，要恢复显示
            windows.SetOpacity(opacity);
            dragYielded = false;
        }
        if (!dropped) Refocus();
        dragOut = false;
    }

    void DetachDragSource()
    {
        if (view is not IPanelDragSource source) return;
        source.DragOutStarted -= BeginDragOut;
        source.DragOutEnded -= EndDragOut;
        EndDragOut(null, true);
    }
}
