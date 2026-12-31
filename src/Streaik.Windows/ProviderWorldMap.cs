using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Streaik.Client;
using Windows.System;

namespace Streaik.Windows;

internal sealed class ProviderWorldMap
{
    internal Viewbox View { get; } = new() { Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top };
    internal Dictionary<string, Action> Countries { get; } = new(StringComparer.OrdinalIgnoreCase);
    private ProviderProfile[] _providers = [];

    internal ProviderWorldMap()
    {
        View.Localize(AutomationProperties.NameProperty, "ProviderMap");
        View.Loaded += (_, _) => Render();
    }

    internal void Update(ProviderProfile[] providers)
    {
        _providers = providers;
        if (View.IsLoaded) Render();
    }

    private void Render()
    {
        // Load only the embedded, preprojected Natural Earth paths, once on first use.
        if (View.Child is not Canvas canvas)
        {
            using var stream = typeof(ProviderWorldMap).Assembly.GetManifestResourceStream("Streaik.ProviderWorld.xaml")!;
            using var reader = new StreamReader(stream);
            View.Child = canvas = (Canvas)XamlReader.Load(reader.ReadToEnd());
            foreach (Shape shape in canvas.Children)
            {
                if (!Countries.TryGetValue((string)shape.Tag, out var select)) continue;
                shape.IsTabStop = true;
                shape.Tapped += (_, _) => select();
                shape.KeyDown += (_, args) =>
                {
                    if (args.Key is not (VirtualKey.Enter or VirtualKey.Space)) return;
                    args.Handled = true;
                    select();
                };
            }
        }

        var counts = _providers.Select(p => p.Country).OfType<string>().Where(c => !string.IsNullOrWhiteSpace(c))
            .CountBy(c => c, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
        var maximum = Math.Log(1d + counts.Values.DefaultIfEmpty(1).Max());
        var land = (Style)Application.Current.Resources["ProviderLandStyle"];
        var origin = (Style)Application.Current.Resources["ProviderOriginStyle"];
        foreach (Shape shape in canvas.Children)
        {
            var code = (string)shape.Tag;
            var count = counts.GetValueOrDefault(code);
            if (shape is Ellipse)
            {
                shape.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
                if (count == 0) continue;
            }
            shape.Style = count == 0 ? land : origin;
            shape.Opacity = count == 0 ? 0.13 : 0.32 + 0.68 * Math.Log(1d + count) / maximum;
            var hint = L.Text(count == 1 ? "ProviderMapOne" : "ProviderMapMany", L.RegionName(code), count);
            AutomationProperties.SetName(shape, hint);
            ToolTipService.SetToolTip(shape, hint);
        }
    }
}
