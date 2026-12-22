using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Streaik.Client;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

internal sealed record VideoTileItem(VideoJob Job, string? PendingMessage = null, Func<Task>? CheckStatus = null);

public sealed class VideoTile : UserControl
{
    private readonly StackPanel _body = new() { Spacing = 8 };

    public VideoTile()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = new Border
        {
            Padding = new(12), CornerRadius = new(8), BorderThickness = new(1),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"], Child = _body
        };
        Loaded += (_, _) => Render();
        DataContextChanged += (_, _) => { if (IsLoaded) Render(); };
        Unloaded += (_, _) => _body.Children.Clear();
    }

    private void Render()
    {
        _body.Children.Clear();
        if (DataContext is not VideoTileItem { Job: var job } item) return;
        if (job.Operation is not null || item.PendingMessage is not null)
        {
            if (item.CheckStatus is null) _body.Children.Add(Shimmer());
            var text = new TextBlock { Text = item.PendingMessage ?? "Generating video…", TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            _body.Children.Add(text);
            if (item.CheckStatus is { } check)
            {
                var button = new Button { Content = "Check status" };
                button.Click += async (_, _) => { button.IsEnabled = false; await check(); };
                _body.Children.Add(button);
            }
        }
        else if (job.Error is { } error)
            _body.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Error, Message = error });
        else if (job.Videos is { } videos)
            foreach (var (index, asset) in videos.Index())
                _body.Children.Add(new NativeVideoPlayer(asset, videos.Count == 1 ? "Play generated video" : $"Play generated video {index + 1}"));
        if (job.Model.Length != 0)
            _body.Children.Add(new TextBlock { Text = job.Model, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        var prompt = CardPreview.Text(job.Prompt);
        ToolTipService.SetToolTip(prompt, job.Prompt);
        _body.Children.Add(prompt);
    }

    internal static Grid Shimmer(double height = 160)
    {
        var clip = new RectangleGeometry();
        var skeleton = new Grid { Height = height, Clip = clip, IsHitTestVisible = false,
            Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"] };
        AutomationProperties.SetAccessibilityView(skeleton, AccessibilityView.Raw);
        var transform = new TranslateTransform();
        var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, .2) };
        var highlight = new GradientStop { Offset = .5 };
        gradient.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = .15 });
        gradient.GradientStops.Add(highlight);
        gradient.GradientStops.Add(new() { Color = Microsoft.UI.Colors.Transparent, Offset = .85 });
        skeleton.Children.Add(new Border { Background = gradient, RenderTransform = transform });
        var animation = new DoubleAnimation { Duration = new Duration(TimeSpan.FromSeconds(1.6)) };
        Storyboard.SetTarget(animation, transform);
        Storyboard.SetTargetProperty(animation, "X");
        var storyboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        storyboard.Children.Add(animation);
        void UpdateShimmer()
        {
            var width = skeleton.ActualWidth;
            clip.Rect = new(0, 0, width, skeleton.ActualHeight);
            storyboard.Stop();
            transform.X = -width;
            animation.From = -width;
            animation.To = width;
            if (width > 0 && skeleton.IsLoaded && new UISettings().AnimationsEnabled) storyboard.Begin();
        }
        void SetTheme() => highlight.Color = skeleton.ActualTheme == ElementTheme.Dark
            ? global::Windows.UI.Color.FromArgb(46, 255, 255, 255) : global::Windows.UI.Color.FromArgb(32, 0, 0, 0);
        skeleton.Loaded += (_, _) => { SetTheme(); UpdateShimmer(); };
        skeleton.SizeChanged += (_, _) => UpdateShimmer();
        skeleton.ActualThemeChanged += (_, _) => SetTheme();
        skeleton.Unloaded += (_, _) => storyboard.Stop();
        return skeleton;
    }
}

internal sealed class NativeVideoPlayer : Grid
{
    private readonly VideoAsset _asset;
    private readonly Button _play;
    private readonly MediaPlayerElement _element = new() { AreTransportControlsEnabled = true, AutoPlay = false, Visibility = Visibility.Collapsed };
    private readonly InfoBar _notice = new() { IsClosable = true, Severity = InfoBarSeverity.Error, VerticalAlignment = VerticalAlignment.Top,
        Message = "Could not play this video. The link may have expired or Windows may not support its format." };
    private MediaPlayer? _player;
    private MediaSource? _source;
    private IRandomAccessStream? _stream;
    private int _activation;

    public NativeVideoPlayer(VideoAsset asset, string label)
    {
        _asset = asset;
        Height = 160;
        Background = (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"];
        _element.Localize(AutomationProperties.NameProperty, "GeneratedVideo");
        Children.Add(_element);
        _play = MainWindow.IconButton(label, Icon.Play, async (_, _) => await PlayAsync());
        _play.HorizontalAlignment = HorizontalAlignment.Center;
        _play.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_play);
        Children.Add(_notice);
        SizeChanged += (_, args) => Height = Math.Clamp(args.NewSize.Width * 9 / 16, 160, 448);
        Unloaded += (_, _) => Release();
    }

    private async Task PlayAsync()
    {
        var activation = ++_activation;
        _notice.IsOpen = false;
        _play.IsEnabled = false;
        try
        {
            MediaSource source;
            if (_asset.Path is { } path)
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                if (activation != _activation || !IsLoaded) return;
                source = MediaSource.CreateFromStorageFile(file);
            }
            else if (_asset.Bytes is { } bytes && _asset.MediaType is { } mediaType)
            {
                _stream = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
                source = MediaSource.CreateFromStream(_stream, mediaType);
            }
            else if (_asset.Url is { } url) source = MediaSource.CreateFromUri(url); // Playback never uses the authenticated gateway client.
            else throw new IOException();
            _source = source;
            _player = new() { AutoPlay = false, IsLoopingEnabled = false };
            _player.MediaFailed += Failed;
            _player.Source = source;
            _element.SetMediaPlayer(_player);
            _element.Visibility = Visibility.Visible;
            _play.Visibility = Visibility.Collapsed;
            _player.Play();
        }
        catch (Exception) { if (activation == _activation && IsLoaded) ShowError(); }
    }

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        if (ReferenceEquals(sender, _player)) ShowError();
    });

    private void ShowError()
    {
        Release();
        _notice.IsOpen = true;
    }

    private void Release()
    {
        _activation++;
        if (_player is { } player)
        {
            _player = null;
            player.MediaFailed -= Failed;
            player.Pause();
            player.Source = null;
            _element.SetMediaPlayer(null);
            player.Dispose();
        }
        _source?.Dispose();
        _source = null;
        _stream?.Dispose();
        _stream = null;
        _element.Visibility = Visibility.Collapsed;
        _play.Visibility = Visibility.Visible;
        _play.IsEnabled = true;
    }
}
