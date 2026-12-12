using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Settings;
using Pane.Views.Controls;
using Windows.Graphics.Imaging;

namespace Pane.Views;

internal static class SuperActionIcon
{
    internal static FrameworkElement Create(string glyph, string? path, int size, Brush? foreground = null)
    {
        var fallback = new PaneIcon { Glyph = glyph, Width = size, Height = size };
        if (foreground != null) fallback.Foreground = foreground;
        if (path == null) return fallback;

        var box = new Border { Width = size, Height = size, Child = fallback, HorizontalAlignment = HorizontalAlignment.Center };
        box.Loaded += Load;
        return box;

        async void Load(object sender, RoutedEventArgs args)
        {
            box.Loaded -= Load;
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length is 0 or > SuperCustomAction.MaxIconBytes) return;
                using var stream = file.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if (decoder.PixelWidth > SuperCustomAction.MaxIconSide || decoder.PixelHeight > SuperCustomAction.MaxIconSide) return;
                stream.Seek(0);
                var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
                if (decoder.PixelWidth >= decoder.PixelHeight) bitmap.DecodePixelWidth = size;
                else bitmap.DecodePixelHeight = size;
                await bitmap.SetSourceAsync(stream);
                box.Child = new Image { Source = bitmap, Stretch = Stretch.Uniform };
            }
            catch (Exception) { } // 文件被移动、无读取权限或图片损坏时继续显示内置图标。
        }
    }
}
