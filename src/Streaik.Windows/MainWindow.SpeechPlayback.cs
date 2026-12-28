using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const double SpeechClipPlayerHeight = 56;
    private const double SpeechClipPlayerTopGap = 6;

    private void CloseSpeechPlayback()
    {
        _closeSpeechPlayback?.Invoke();
        CloseSpeechPreview();
    }

    private void CloseSpeechPreview()
    {
        _speechPreview?.Dispose();
        _speechPreview = null;
    }

    private static MediaPlayerElement SpeechPlayer(bool visible = false, double height = 104) => new()
    {
        Height = height, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = visible ? Visibility.Visible : Visibility.Collapsed,
        AreTransportControlsEnabled = true,
        TransportControls = new MediaTransportControls
        {
            IsCompact = true, IsZoomButtonVisible = false, IsZoomEnabled = false
        }
    };

    private static Grid SpeechCardLayout()
    {
        // Both cards reserve the header, compact transport, single text line, and action bar.
        var body = new Grid { RowSpacing = 4 };
        foreach (var height in new[] { 44, SpeechClipPlayerHeight + SpeechClipPlayerTopGap, 20, 41 })
            body.RowDefinitions.Add(new() { Height = GridLength.Auto, MinHeight = height });
        return body;
    }

    private static Border PendingSpeechCard()
    {
        var body = SpeechCardLayout();
        var shimmer = VideoTile.Shimmer(double.NaN);
        Grid.SetRowSpan(shimmer, body.RowDefinitions.Count);
        body.Children.Add(shimmer);
        var card = TranscriptionCard(body);
        card.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(card, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return card;
    }

    private Border BuildSpeechCard(SpeechClip clip, int version)
    {
        var content = SpeechCardLayout();
        var delete = new MenuFlyoutItem { Icon = FluentIconOf(Icon.Delete) }.Localize(MenuFlyoutItem.TextProperty, "Deletef6fdb");
        delete.Localize(AutomationProperties.NameProperty, "Deletea92ec", clip.Title);
        Place(content, AudioCardHeader(clip.Model, clip.Timestamp, clip.DisplayGatewayCost, delete), 0);
        var element = SpeechPlayer(visible: true, height: SpeechClipPlayerHeight);
        // The native compact transport sits higher than the text's visual baseline.
        element.Margin = new(0, SpeechClipPlayerTopGap, 0, 0);
        AutomationProperties.SetName(element, L.Text("Playback", clip.Title));
        if (clip.CanPlay) Place(content, element, 1);
        else
        {
            var message = Caption("Save a copy to open this format");
            message.VerticalAlignment = VerticalAlignment.Center;
            Place(content, message, 1);
        }
        var save = IconButton(L.Ref("SaveACopy"), Icon.ArrowDownload);
        save.Localize(AutomationProperties.NameProperty, "SaveACopyOf", clip.Title);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        var text = clip.DisplayText.AsSpan().Trim();
        var lineEnd = text.IndexOfAny('\r', '\n');
        var snippet = lineEnd < 0 ? text.ToString() : text[..lineEnd].TrimEnd().ToString() + "…";
        var caption = CardPreview.Text(snippet);
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.MaxLines = 1;
        caption.VerticalAlignment = VerticalAlignment.Center;
        Place(content, caption, 2);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { save } };
        Place(content, MediaCardFooter(actions), 3);

        var card = TranscriptionCard(content);
        MediaPlayer? player = null;
        MediaPlayerElement activeElement = element;
        MediaSource? source = null;
        IRandomAccessStream? stream = null;
        var activation = 0;
        actions.Children.Insert(0, IconButton(L.Ref("Details", clip.Title), Icon.Info, async (_, _) => await ShowDetailsAsync()));
        delete.Click += async (_, _) => await DeleteClipAsync();
        if (clip.CanPlay)
        {
            card.Loaded += async (_, _) => await LoadPlayerAsync();
            card.Unloaded += (_, _) => Release();
        }
        save.Click += async (_, _) =>
        {
            if (!save.IsEnabled || !CurrentSpeechPage(version) || _speechLibrary is not { } library) return;
            save.IsEnabled = delete.IsEnabled = false;
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = "streaik-speech", SuggestedStartLocation = PickerLocationId.MusicLibrary };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                picker.FileTypeChoices.Add("Speech clip", new[] { clip.Extension });
                if (await picker.PickSaveFileAsync() is not { } file || !CurrentSpeechPage(version)) return;
                if (_unsavedSpeech is { } unsaved && unsaved.Id == clip.Id) await FileIO.WriteBytesAsync(file, unsaved.Bytes);
                else
                {
                    var original = library.AudioPath(clip);
                    if (string.Equals(original, file.Path, StringComparison.OrdinalIgnoreCase)) return;
                    await Task.Run(async () =>
                    {
                        await using var bytes = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await using var target = await file.OpenStreamForWriteAsync();
                        target.SetLength(0);
                        await bytes.CopyToAsync(target, _lifetime.Token);
                    }, _lifetime.Token);
                }
            }
            catch (Exception) { if (CurrentSpeechPage(version)) Report("Windows could not save a copy of this speech clip."); }
            finally { save.IsEnabled = delete.IsEnabled = true; }
        };
        return card;

        async Task LoadPlayerAsync()
        {
            if (player is not null || !clip.CanPlay || !card.IsLoaded || !CurrentSpeechPage(version) || _speechLibrary is not { } library) return;
            var request = ++activation;
            try
            {
                if (_unsavedSpeech is { } unsaved && unsaved.Id == clip.Id)
                {
                    stream = new MemoryStream(unsaved.Bytes, writable: false).AsRandomAccessStream();
                    source = MediaSource.CreateFromStream(stream, clip.MediaType);
                }
                else
                {
                    var file = await StorageFile.GetFileFromPathAsync(library.AudioPath(clip));
                    if (!CurrentSpeechPage(version) || request != activation || !card.IsLoaded) return;
                    source = MediaSource.CreateFromStorageFile(file);
                }
                player = new() { AutoPlay = false };
                player.MediaFailed += Failed;
                player.PlaybackSession.PlaybackStateChanged += PlaybackStateChanged;
                player.Source = source;
                activeElement.SetMediaPlayer(player);
                element.Visibility = Visibility.Visible;
            }
            catch (Exception) { if (CurrentSpeechPage(version) && request == activation) PlaybackError(); }
        }

        async Task ShowDetailsAsync()
        {
            if (!CanShowSettings || !CurrentSpeechPage(version)) return;
            CloseSpeechPlayback();
            FrameworkElement general = Caption("Save a copy to open this format");
            if (clip.CanPlay)
            {
                var modalPlayer = SpeechPlayer(visible: true, height: SpeechClipPlayerHeight);
                AutomationProperties.SetName(modalPlayer, L.Text("Playback", clip.Title));
                modalPlayer.Loaded += async (_, _) =>
                {
                    element.SetMediaPlayer(null);
                    activeElement = modalPlayer;
                    if (player is not null) modalPlayer.SetMediaPlayer(player);
                    else await LoadPlayerAsync();
                };
                modalPlayer.Unloaded += (_, _) => Detach(modalPlayer);
                general = modalPlayer;
            }
            var script = BodyText(clip.DisplayText);
            script.IsTextSelectionEnabled = true;
            var result = clip.SpeechResponse ?? default;
            var tabs = new List<(string Label, FrameworkElement Panel)> { (L.Text("General"), general), (L.Text("Text"), script) };
            if (MediaField(result, "usage") is { ValueKind: JsonValueKind.Object } usage)
            {
                var label = L.Text("TranscriptionUsage");
                tabs.Add((label, LazyMediaPanel(() => JsonViewer.ForValue(usage, label))));
            }
            try
            {
                await ShowMediaDetailsAsync(L.Text("Speech"), clip.Model, clip.Timestamp, (double?)clip.DisplayGatewayCost,
                    result, tabs.ToArray(), 420, audio: AudioDetails.Speech);
            }
            finally
            {
                if (!ReferenceEquals(activeElement, element)) Detach(activeElement);
            }

            void Detach(MediaPlayerElement modalPlayer)
            {
                if (!ReferenceEquals(activeElement, modalPlayer)) return;
                Pause();
                modalPlayer.SetMediaPlayer(null);
                activeElement = element;
                if (card.IsLoaded && player is not null) element.SetMediaPlayer(player);
            }
        }

        async Task DeleteClipAsync()
        {
            if (!delete.IsEnabled || !CurrentSpeechPage(version) || _speechLibrary is not { } library) return;
            delete.IsEnabled = save.IsEnabled = false;
            element.IsEnabled = false;
            Release();
            try
            {
                if (_unsavedSpeech is { } unsaved && unsaved.Id == clip.Id) _unsavedSpeech = null;
                else await Task.Run(() => library.RemoveAsync(clip, _lifetime.Token));
                if (_closed || !ReferenceEquals(library, _speechLibrary)) return;
                _speechClips.RemoveAll(item => item.Id == clip.Id);
                if (CurrentSpeechPage(version)) _speechError = null;
                _renderSpeechClips?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (CurrentSpeechPage(version))
                {
                    Report(error is ContentStorageFailure ? error.Message : "Windows could not delete this speech clip.");
                    await LoadPlayerAsync();
                }
            }
            finally { delete.IsEnabled = element.IsEnabled = save.IsEnabled = true; }
        }

        void PlaybackStateChanged(MediaPlaybackSession sender, object args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!CurrentSpeechPage(version) || player is not { } current || !ReferenceEquals(sender, current.PlaybackSession)
                || sender.PlaybackState != MediaPlaybackState.Playing || _closeSpeechPlayback == Pause) return;
            CloseSpeechPlayback();
            _closeSpeechPlayback = Pause;
        });

        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
        { if (ReferenceEquals(sender, player) && CurrentSpeechPage(version)) PlaybackError(); });

        void PlaybackError()
        {
            Release();
            element.Visibility = Visibility.Collapsed;
            Report("Windows could not play this clip. Save a copy to use another player.");
        }

        void Report(string message)
        {
            _speechError = message;
            _refreshSpeechPage?.Invoke();
        }

        void Pause()
        {
            if (_closeSpeechPlayback == Pause) _closeSpeechPlayback = null;
            player?.Pause();
        }

        void Release()
        {
            activation++;
            Pause();
            if (player is { } active)
            {
                player = null;
                active.MediaFailed -= Failed;
                active.PlaybackSession.PlaybackStateChanged -= PlaybackStateChanged;
                active.Source = null;
                activeElement.SetMediaPlayer(null);
                active.Dispose();
            }
            source?.Dispose(); source = null;
            stream?.Dispose(); stream = null;
        }
    }
}
