using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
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

    private static MediaPlayerElement SpeechPlayer() => new()
    {
        Height = 104, HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed,
        AreTransportControlsEnabled = true,
        TransportControls = new MediaTransportControls
        {
            IsCompact = true, IsZoomButtonVisible = false, IsZoomEnabled = false
        }
    };

    private Border BuildSpeechCard(SpeechClip clip, int version)
    {
        var content = new StackPanel { Spacing = 4 };
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = SettingsHeading(clip.Title);
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        ToolTipService.SetToolTip(title, clip.Title);
        header.Children.Add(title);
        var more = IconButton(L.Ref("MoreActions"), Icon.MoreHorizontal);
        Grid.SetColumn(more, 1);
        header.Children.Add(more);
        content.Children.Add(header);
        var detail = Caption(clip.Model + (clip.CanPlay ? "" : " · Save a copy to open this format"));
        detail.TextWrapping = TextWrapping.NoWrap;
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        content.Children.Add(detail);
        var element = SpeechPlayer();
        AutomationProperties.SetName(element, L.Text("Playback", clip.Title));
        content.Children.Add(element);
        var play = IconButton(L.Ref("Play", clip.Title), Icon.Play);
        play.Visibility = clip.CanPlay ? Visibility.Visible : Visibility.Collapsed;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var save = IconButton(L.Ref("SaveACopy"), Icon.ArrowDownload);
        save.Localize(AutomationProperties.NameProperty, "SaveACopyOf", clip.Title);
        actions.Children.Add(play);
        actions.Children.Add(save);
        content.Children.Add(actions);

        var card = SpeechCard(content);
        MediaPlayer? player = null;
        MediaSource? source = null;
        IRandomAccessStream? stream = null;
        var activation = 0;
        var delete = MenuItem(L.Ref("Deletef6fdb"), DeleteClip);
        delete.Localize(AutomationProperties.NameProperty, "Deletea92ec", clip.Title);
        delete.Icon = FluentIconOf(Icon.Delete);
        var menu = new MenuFlyout();
        menu.Items.Add(delete);
        more.Flyout = menu;
        play.Click += async (_, _) =>
        {
            if (!CurrentSpeechPage(version) || _speechLibrary is not { } library || !card.IsLoaded) return;
            CloseSpeechPlayback();
            var request = ++activation;
            _closeSpeechPlayback = Release;
            play.IsEnabled = false;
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
                    if (!CurrentSpeechPage(version) || request != activation) return;
                    source = MediaSource.CreateFromStorageFile(file);
                }
                player = new() { AutoPlay = false };
                player.MediaFailed += Failed;
                player.Source = source;
                element.SetMediaPlayer(player);
                element.Visibility = Visibility.Visible;
                play.Visibility = Visibility.Collapsed;
                player.Play();
            }
            catch (Exception) { if (CurrentSpeechPage(version) && request == activation) PlaybackError(); }
        };
        card.Unloaded += (_, _) => { if (_closeSpeechPlayback == Release) Release(); };
        save.Click += async (_, _) =>
        {
            if (!CurrentSpeechPage(version) || _speechLibrary is not { } library) return;
            save.IsEnabled = more.IsEnabled = false;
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
                    await using var bytes = File.OpenRead(original);
                    await using var target = await file.OpenStreamForWriteAsync();
                    target.SetLength(0);
                    await bytes.CopyToAsync(target, _lifetime.Token);
                }
            }
            catch (Exception) { if (CurrentSpeechPage(version)) Report("Windows could not save a copy of this speech clip."); }
            finally { if (CurrentSpeechPage(version)) save.IsEnabled = more.IsEnabled = true; }
        };
        return card;

        void DeleteClip()
        {
            if (!CurrentSpeechPage(version) || _speechLibrary is not { } library) return;
            if (_closeSpeechPlayback == Release) Release();
            try
            {
                if (_unsavedSpeech is { } unsaved && unsaved.Id == clip.Id) _unsavedSpeech = null;
                else library.Remove(clip.Id);
                _speechClips.RemoveAll(item => item.Id == clip.Id);
                _speechError = null;
                _renderSpeechClips?.Invoke();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report("Windows could not delete this speech clip."); }
        }

        void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => DispatcherQueue.TryEnqueue(() =>
        { if (ReferenceEquals(sender, player) && CurrentSpeechPage(version)) PlaybackError(); });

        void PlaybackError()
        {
            Release();
            Report("Windows could not play this clip. Save a copy to use another player.");
        }

        void Report(string message)
        {
            _speechError = message;
            _refreshSpeechPage?.Invoke();
        }

        void Release()
        {
            activation++;
            if (_closeSpeechPlayback == Release) _closeSpeechPlayback = null;
            if (player is { } active)
            {
                player = null;
                active.MediaFailed -= Failed;
                active.Pause();
                active.Source = null;
                element.SetMediaPlayer(null);
                active.Dispose();
            }
            source?.Dispose(); source = null;
            stream?.Dispose(); stream = null;
            element.Visibility = Visibility.Collapsed;
            play.Visibility = clip.CanPlay ? Visibility.Visible : Visibility.Collapsed;
            play.IsEnabled = true;
        }
    }
}
