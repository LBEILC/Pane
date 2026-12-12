using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Pane.Hosting;

public sealed partial class GlassPanel
{
    const nint TransparentStyle = 0x20;
    static float ReadWindowOpacity(nint window) =>
        GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) && (flags & 2) != 0 ? alpha / 255f : -1;
    [DllImport("user32")] static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    // 一份呈现状态对应一对 HWND。Input 接收系统的最小化/激活消息；Visual 不能抢激活。
    internal sealed class WindowPair(nint visual, nint input, bool taskbar)
    {
        const int ExtendedStyle = -20;
        const int DisallowPeek = 11, HasIconicBitmap = 10, ForceIconicRepresentation = 7;
        const uint NoMoveSizeActivate = 0x13, NoOwnerZOrder = 0x200;
        const nint NoActivate = 0x08000000;
        int lastAlpha = -1;
        bool? captureExcluded;
        nint inputDragStyle, visualDragStyle;

        public bool Initialize()
        {
            SetOpacity(1);
            return ConfigureDwm(Environment.OSVersion.Version.Build, visual, input, Native.DwmSetWindowAttribute, taskbar);
        }

        internal static bool ConfigureDwm(int build, nint visual, nint input, SetDwmAttribute set, bool taskbar)
        {
            int enabled = 1, noBorder = -2;
            foreach (var hwnd in new[] { visual, input })
            {
                if (build >= 22000)
                {
                    set(hwnd, 33, ref enabled, 4);
                    set(hwnd, 34, ref noBorder, 4);
                }
                Marshal.ThrowExceptionForHR(set(hwnd, 3, ref enabled, 4));
                if (taskbar) Marshal.ThrowExceptionForHR(set(hwnd, DisallowPeek, ref enabled, 4));
            }
            if (taskbar)
            {
                // 即使任务栏仍向 Input 请求速览，也只能取到本窗口提供的静态表示。
                Marshal.ThrowExceptionForHR(set(input, HasIconicBitmap, ref enabled, 4));
                Marshal.ThrowExceptionForHR(set(input, ForceIconicRepresentation, ref enabled, 4));
            }
            return build >= 22000 && set(visual, 17, ref enabled, 4) >= 0;
        }

        static void Attribute(nint hwnd, int attribute, int value) =>
            Marshal.ThrowExceptionForHR(Native.DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)));

        public void SetOpacity(float opacity)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
            if (alpha == lastAlpha) return;
            // 在两套合成树之外用同一个采样值调节整窗，XAML 的独立提交不再决定淡出的起始帧。
            bool glass = Native.SetLayeredWindowAttributes(visual, 0, alpha, 2);
            bool content = Native.SetLayeredWindowAttributes(input, 0, alpha, 2);
            if (!glass || !content) throw new Win32Exception();
            lastAlpha = alpha;
        }

        public void Cloak(bool on)
        {
            Attribute(visual, 13, on ? 1 : 0);
            Attribute(input, 13, on ? 1 : 0);
        }

        public void Show(bool topmost)
        {
            // 两扇窗一起显示，内容窗在上。SWP_NOOWNERZORDER 避免临时面板的 owner 联动重排。
            PlacePair(topmost ? -1 : 0, NoMoveSizeActivate | NoOwnerZOrder | 0x40);
        }

        public void Hide() => PlacePair(0, NoMoveSizeActivate | NoOwnerZOrder | 0x84);
        public void SetTopmost(bool on) => PlacePair(on ? -1 : -2, NoMoveSizeActivate | NoOwnerZOrder);

        public void Move(int vx, int vy, int vw, int vh, int ix, int iy, int iw, int ih)
        {
            nint batch = BeginDeferWindowPos(2);
            if (batch != 0) batch = DeferWindowPos(batch, visual, 0, vx, vy, vw, vh, 0x214);
            if (batch != 0) batch = DeferWindowPos(batch, input, 0, ix, iy, iw, ih, 0x214);
            if (batch == 0 || !EndDeferWindowPos(batch)) throw new Win32Exception();
        }

        public void ClipInput(nint region)
        {
            if (Native.SetWindowRgn(input, region, false) == 0 && region != 0) Native.DeleteObject(region);
        }

        void PlacePair(nint after, uint flags)
        {
            nint batch = BeginDeferWindowPos(2);
            if (batch != 0) batch = DeferWindowPos(batch, visual, after, 0, 0, 0, 0, flags);
            if (batch != 0) batch = DeferWindowPos(batch, input, after, 0, 0, 0, 0, flags);
            if (batch == 0 || !EndDeferWindowPos(batch)) throw new Win32Exception();
            if ((flags & 4) == 0) SyncToInput(false);
        }

        public void SyncToInput(bool minimized)
        {
            if (minimized) { Native.ShowWindow(visual, 0); return; }
            if (((GetWindowLongPtrW(visual, ExtendedStyle) ^ GetWindowLongPtrW(input, ExtendedStyle)) & 8) != 0)
            {
                bool topmost = (GetWindowLongPtrW(input, ExtendedStyle) & 8) != 0;
                Native.SetWindowPos(visual, topmost ? -1 : -2, 0, 0, 0, 0, NoMoveSizeActivate | NoOwnerZOrder);
            }
            Native.SetWindowPos(visual, input, 0, 0, 0, 0, NoMoveSizeActivate | NoOwnerZOrder | 0x40);
        }

        public void Minimize() => Native.ShowWindow(input, 6); // WM_SIZE 同步玻璃窗
        public void Restore() => Native.ShowWindow(input, 9);
        public void SetPassive(bool on) => ChangeStyle(input, NoActivate, on);

        static nint ChangeStyle(nint hwnd, nint bits, bool on)
        {
            nint old = GetWindowLongPtrW(hwnd, ExtendedStyle);
            nint next = on ? old | bits : old & ~bits;
            if (next != old) SetWindowLongPtrW(hwnd, ExtendedStyle, next);
            return old ^ next;
        }

        public void SetDragThrough(bool on)
        {
            if (on)
            {
                inputDragStyle = ChangeStyle(input, TransparentStyle, true);
                visualDragStyle = ChangeStyle(visual, TransparentStyle, true);
            }
            else
            {
                ChangeStyle(input, inputDragStyle, false);
                ChangeStyle(visual, visualDragStyle, false);
            }
        }

        public bool SetCaptureExclusion(bool exclude)
        {
            if (captureExcluded == exclude) return true;
            uint affinity = exclude ? 0x11u : 0u;
            bool glass = SetWindowDisplayAffinity(visual, affinity);
            bool content = SetWindowDisplayAffinity(input, affinity);
            if (glass && content) { captureExcluded = exclude; return true; }
            uint previous = captureExcluded == true ? 0x11u : 0u;
            if (glass) SetWindowDisplayAffinity(visual, previous);
            if (content) SetWindowDisplayAffinity(input, previous);
            captureExcluded = null;
            return false;
        }

        [DllImport("user32")] static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    }
}
