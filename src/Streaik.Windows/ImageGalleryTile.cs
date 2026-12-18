using Microsoft.UI.Xaml;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Streaik.Client;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;

namespace Streaik.Windows;

internal sealed record ImageGalleryItem(LibraryImage? Saved = null, GeneratedImage? Unsaved = null, string? UnsavedModel = null,
    JsonElement UnsavedResponse = default)
{
    public bool Pending => Saved is null && Unsaved is null;
    public string Model => Saved?.Model ?? UnsavedModel ?? "";
    public string Extension => Saved is { } saved ? Path.GetExtension(saved.Path) : Unsaved!.Extension;

    public async Task<ImageSource?> LoadSourceAsync(int width, bool autoplay, CancellationToken token = default)
    {
        try
        {
            using IRandomAccessStream stream = Saved is { } saved
                ? await (await StorageFile.GetFileFromPathAsync(saved.Path).AsTask(token)).OpenReadAsync().AsTask(token)
                : new MemoryStream(Unsaved!.Bytes, writable: false).AsRandomAccessStream();
            if (Extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
            {
                var svg = new SvgImageSource { RasterizePixelWidth = width };
                return await svg.SetSourceAsync(stream).AsTask(token) == SvgImageSourceLoadStatus.Success ? svg : null;
            }
            var bitmap = new BitmapImage { DecodePixelWidth = width, AutoPlay = autoplay };
            await bitmap.SetSourceAsync(stream).AsTask(token);
            return bitmap;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
            or System.Runtime.InteropServices.COMException or NotSupportedException) { return null; }
    }
}

public sealed class ImageGalleryTile : UserControl
{
    private const double Size = 176;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _placeholder = new() { Text = "Preview unavailable", TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _model = new() { FontSize = 12, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _badge;
    private readonly Grid _skeleton;
    private readonly Storyboard _shimmer = new() { RepeatBehavior = RepeatBehavior.Forever };
    private readonly GradientStop _highlight = new() { Offset = .5 };
    private CancellationTokenSource? _decode;

    public ImageGalleryTile()
    {
        Brush Brush(string key) => (Brush)Application.Current.Resources[key];
        var card = new Grid { Width = Size, Height = Size, CornerRadius = new(8), Background = Brush("CardBackgroundFillColorDefaultBrush") };
        card.Children.Add(_image);
        card.Children.Add(_placeholder);
        _badge = new Border { Background = Brush("SolidBackgroundFillColorBaseBrush"), Padding = new(6, 3, 6, 3), Margin = new(6),
            CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left, Child = _model };
        card.Children.Add(_badge);

        _skeleton = new Grid { Background = Brush("ControlFillColorSecondaryBrush"),
            Clip = new RectangleGeometry { Rect = new(0, 0, Size, Size) } };
        var transform = new TranslateTransform { X = -Size };
        var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, .3) };
        gradient.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = .2 });
        gradient.GradientStops.Add(_highlight);
        gradient.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = .8 });
        _skeleton.Children.Add(new Border { Background = gradient, RenderTransform = transform });
        card.Children.Add(_skeleton);
        Content = card;
        var sweep = new DoubleAnimation { From = -Size, To = Size, Duration = new Duration(TimeSpan.FromSeconds(1.6)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        Storyboard.SetTarget(sweep, transform);
        Storyboard.SetTargetProperty(sweep, "X");
        _shimmer.Children.Add(sweep);
        ActualThemeChanged += (_, _) => SetHighlight();
        Loaded += async (_, _) => await RefreshAsync();
        DataContextChanged += async (_, _) => { if (IsLoaded) await RefreshAsync(); };
        Unloaded += (_, _) => Reset();
        Reset();
    }

    private void SetHighlight() => _highlight.Color = ActualTheme == ElementTheme.Dark
        ? global::Windows.UI.Color.FromArgb(46, 255, 255, 255) : global::Windows.UI.Color.FromArgb(32, 0, 0, 0);

    private void Reset()
    {
        _decode?.Cancel();
        _decode = null;
        _shimmer.Stop();
        _image.Source = null;
        _placeholder.Visibility = _badge.Visibility = _skeleton.Visibility = Visibility.Collapsed;
    }

    private async Task RefreshAsync()
    {
        Reset();
        if (DataContext is not ImageGalleryItem item) return;
        if (item.Pending)
        {
            _skeleton.Visibility = Visibility.Visible;
            SetHighlight();
            if (new UISettings().AnimationsEnabled) _shimmer.Begin();
            return;
        }

        _model.Text = item.Model;
        _badge.Visibility = string.IsNullOrEmpty(item.Model) ? Visibility.Collapsed : Visibility.Visible;
        using var decode = new CancellationTokenSource();
        _decode = decode;
        try
        {
            var source = await item.LoadSourceAsync((int)Size * 2, autoplay: false, decode.Token);
            if (!ReferenceEquals(_decode, decode)) return;
            _image.Source = source;
            _placeholder.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (decode.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_decode, decode)) _decode = null; }
    }
}
