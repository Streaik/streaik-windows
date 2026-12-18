using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;

namespace Streaik.Windows;

internal sealed record McpCardData(string Title, McpListing? Listing, string? Status,
    Func<(FrameworkElement? HeaderAction, FrameworkElement Footer)> Controls, Func<McpIcon[], string, CancellationToken, Task<byte[]?>> Artwork);

public sealed class McpCard : Grid
{
    public McpCard() => DataContextChanged += (_, e) =>
    {
        Children.Clear();
        if (e.NewValue is McpCardData data) Children.Add(Build(data));
    };

    internal static double MeasureHeight()
    {
        var sample = Build(new("Aa\nAa", new("a", "Aa", "Aa\nAa\nAa", "1.0", null, null, [], []), "Aa",
            () => (new ToggleSwitch(), new ComboBox { ItemsSource = new[] { "Aa" }, SelectedIndex = 0 }), (_, _, _) => Task.FromResult<byte[]?>(null)));
        sample.Measure(new(CatalogCard.CatalogItemWidth, double.PositiveInfinity));
        return Math.Ceiling(sample.DesiredSize.Height) + 8;
    }

    private static Border Build(McpCardData item)
    {
        var panel = new Grid { RowSpacing = 7 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var mark = ArtworkMark(item.Listing?.Icons, item.Artwork, 42, 21, 24);
        header.Children.Add(new Border { Style = ResourceStyle("CatalogBadgeStyle"), Child = mark, Padding = new(0), VerticalAlignment = VerticalAlignment.Top });
        var name = Text(item.Title, "BodyStrongTextBlockStyle", 2);
        AutomationProperties.SetHeadingLevel(name, AutomationHeadingLevel.Level2);
        var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(name);
        if (!string.IsNullOrWhiteSpace(item.Listing?.Version)) identity.Children.Add(Text(item.Listing.Version, "CaptionTextBlockStyle", 1));
        Grid.SetColumn(identity, 1);
        header.Children.Add(identity);
        var (action, footer) = item.Controls();
        if (action is not null)
        {
            Grid.SetColumn(action, 2);
            header.Children.Add(action);
        }
        MainWindowPlace(panel, header, 0);
        if (!string.IsNullOrWhiteSpace(item.Listing?.Description)) MainWindowPlace(panel, CardPreview.Text(item.Listing.Description), 1);
        if (!string.IsNullOrWhiteSpace(item.Status)) MainWindowPlace(panel, Text(item.Status, "CaptionTextBlockStyle", 1), 2);
        MainWindowPlace(panel, footer, 3);
        return new Border { Style = ResourceStyle("CatalogCardStyle"), Child = panel };
    }

    internal static Grid ArtworkMark(McpIcon[]? icons, Func<McpIcon[], string, CancellationToken, Task<byte[]?>> load,
        double size, double glyphSize, double imageSize)
    {
        var mark = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var fallback = new FluentIcons.WinUI.FluentIcon { Icon = MainWindow.ModelContextIcon, FontSize = glyphSize,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        mark.Children.Add(fallback);
        AutomationProperties.SetAccessibilityView(mark, AccessibilityView.Raw);
        if (icons is not { Length: > 0 }) return mark;
        var image = new Image { Width = imageSize, Height = imageSize, Visibility = Visibility.Collapsed };
        mark.Children.Add(image);
        CancellationTokenSource? pending = null;
        mark.Unloaded += (_, _) => pending?.Cancel();
        mark.Loaded += async (_, _) => await RefreshArtworkAsync();
        mark.ActualThemeChanged += async (_, _) => { if (mark.IsLoaded) await RefreshArtworkAsync(); };
        return mark;

        async Task RefreshArtworkAsync()
        {
            pending?.Cancel();
            using var request = pending = new();
            image.Source = null;
            image.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
            try
            {
                var bytes = await load(icons, mark.ActualTheme == ElementTheme.Dark ? "dark" : "light", request.Token);
                if (bytes is null || request.IsCancellationRequested) return;
                using var stream = new MemoryStream(bytes).AsRandomAccessStream();
                var bitmap = new BitmapImage { DecodePixelWidth = 48, DecodePixelHeight = 48 };
                await bitmap.SetSourceAsync(stream);
                if (request.IsCancellationRequested) return;
                image.Source = bitmap;
                image.Visibility = Visibility.Visible;
                fallback.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ArgumentException or System.Runtime.InteropServices.COMException) { }
            finally { if (pending == request) pending = null; }
        }
    }

    private static void MainWindowPlace(Grid grid, FrameworkElement element, int row) { Grid.SetRow(element, row); grid.Children.Add(element); }
    private static Style ResourceStyle(string key) => (Style)Application.Current.Resources[key];
    private static TextBlock Text(string value, string style, int lines) => new()
    {
        Text = value, Style = ResourceStyle(style), TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = lines
    };
}
