using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed class ProviderLogo : Grid
{
    public ProviderLogo(ProviderProfile provider, Action<bool> setLogoVisible, double size = 18, double trailingSpace = 6)
    {
        VerticalAlignment = VerticalAlignment.Center;
        if (provider.FaviconUri() is not { } uri) return;

        var image = new Image { Stretch = Stretch.Uniform, Width = size, Height = size,
            Margin = new(0, 0, trailingSpace, 0), Opacity = 0 };
        AutomationProperties.SetName(image, provider.Name);
        ToolTipService.SetToolTip(image, provider.Name);
        image.ImageOpened += (_, _) => { image.Opacity = 1; setLogoVisible(true); };
        image.ImageFailed += (_, _) => { image.Visibility = Visibility.Collapsed; setLogoVisible(false); };
        Children.Add(image);
        Loaded += (_, _) => image.Source ??= new BitmapImage(uri);
    }
}
