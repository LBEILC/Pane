using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Pane.Hosting;

public sealed partial class GlassPanel
{
    const uint IconicThumbnail = 0x0323, IconicLivePreview = 0x0326;
    bool thumbnailSupplied;
    int thumbnailRequest;

    bool HandlePreview(uint message, nint size)
    {
        if (message == IconicLivePreview)
        {
            // Windows 有时仍会索取桌面速览。交付一个完全透明的 BGRA 像素，避免回退到只含文字的 Input。
            if (!disposing) SendPreviewBitmap(1, 1, [0, 0, 0, 0], live: true);
            return true;
        }
        if (message != IconicThumbnail) return false;
        if (!disposing && root != null) _ = SupplyThumbnail((int)((size >> 16) & 0xffff), (int)(size & 0xffff));
        return true;
    }

    void PreviewLayoutUpdated(object? sender, object e)
    {
        if (!thumbnailSupplied || disposing) return;
        thumbnailSupplied = false;
        DwmInvalidateIconicBitmaps(Input);
    }

    async Task SupplyThumbnail(int maxWidth, int maxHeight)
    {
        if (maxWidth == 0 || maxHeight == 0 || root.ActualWidth <= 0 || root.ActualHeight <= 0) return;
        int request = ++thumbnailRequest;
        double scale = Math.Min(dpi, Math.Min(maxWidth / root.ActualWidth, maxHeight / root.ActualHeight));
        int width = Math.Max(1, (int)(root.ActualWidth * scale));
        int height = Math.Max(1, (int)(root.ActualHeight * scale));
        var bitmap = new RenderTargetBitmap();
        try
        {
            await bitmap.RenderAsync(root, width, height);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            if (disposing || request != thumbnailRequest || pixels.Length == 0) return;
            // 缩略图没有桌面采样源，使用玻璃的实底回退色，保留文本和图标自身的预乘透明度。
            int rg = parameters.Dark ? 22 : 249, blue = parameters.Dark ? 25 : 250;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int missing = 255 - pixels[i + 3];
                pixels[i] += (byte)(blue * missing / 255);
                pixels[i + 1] += (byte)(rg * missing / 255);
                pixels[i + 2] += (byte)(rg * missing / 255);
                pixels[i + 3] = 255;
            }
            thumbnailSupplied = SendPreviewBitmap(bitmap.PixelWidth, bitmap.PixelHeight, pixels, live: false) >= 0;
        }
        catch (Exception e) when (e is COMException or ArgumentException or ObjectDisposedException)
        {
            // 岛刚卸载或渲染设备不可用时，Shell 可沿用上一张缩略图或程序图标。
        }
    }

    int SendPreviewBitmap(int width, int height, byte[] pixels, bool live)
    {
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        nint bitmap = CreateDIBSection(0, ref info, 0, out var bits, 0, 0);
        if (bitmap == 0) return unchecked((int)0x8007000e);
        try
        {
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            return live ? DwmSetIconicLivePreviewBitmap(Input, bitmap, 0, 0) : DwmSetIconicThumbnail(Input, bitmap, 0);
        }
        finally { Native.DeleteObject(bitmap); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XResolution, YResolution, Colors, ImportantColors, ColorTable;
    }
    [DllImport("gdi32")] static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("dwmapi")] static extern int DwmSetIconicLivePreviewBitmap(nint window, nint bitmap, nint point, uint flags);
    [DllImport("dwmapi")] static extern int DwmSetIconicThumbnail(nint window, nint bitmap, uint flags);
    [DllImport("dwmapi")] static extern int DwmInvalidateIconicBitmaps(nint window);
}
