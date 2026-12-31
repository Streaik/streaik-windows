using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Windows.Graphics.Imaging;

namespace Streaik.Windows;

internal static class PluginIcon
{
    public static async Task<BitmapImage?> DecodeAsync(byte[] data)
    {
        if (data.Length is < 33 or > AgentPluginPackage.IconLimit ||
            !data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return null;
        try
        {
            using var bytes = new MemoryStream(data, writable: false);
            using var stream = bytes.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            if (decoder.PixelWidth is 0 or > 4096 || decoder.PixelHeight is 0 or > 4096) return null;
            stream.Seek(0);
            var bitmap = new BitmapImage { AutoPlay = false };
            if (decoder.PixelWidth >= decoder.PixelHeight) bitmap.DecodePixelWidth = 96;
            else bitmap.DecodePixelHeight = 96;
            await bitmap.SetSourceAsync(stream);
            return bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0 ? bitmap : null;
        }
        catch (Exception) { return null; } // Optional artwork cannot invalidate the package.
    }

    public static Grid Preview(byte[]? data, FrameworkElement fallback)
    {
        var host = new Grid { Width = 42, Height = 42, Children = { fallback } };
        if (data is not null) host.Loaded += Load;
        return host;

        async void Load(object sender, RoutedEventArgs args)
        {
            host.Loaded -= Load;
            if (await DecodeAsync(data!) is not { } bitmap) return;
            var image = new Image();
            image.ImageOpened += (_, _) => fallback.Visibility = Visibility.Collapsed;
            image.ImageFailed += (_, _) => fallback.Visibility = Visibility.Visible;
            host.Children.Add(image);
            image.Source = bitmap;
        }
    }
}
