using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Streaik.Client;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static Border TranscriptionCard(UIElement content) => new()
    {
        Padding = new(12), CornerRadius = new(8), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Top,
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"], Child = content
    };

    private Border BuildTranscriptionCard(CompletedTranscription entry, int version)
    {
        var model = _models.FirstOrDefault(model => model.Id == entry.Model);
        var providerId = ChatDecisions.QualifiedProvider(entry.Model);
        var title = SettingsHeading(model is null ? ReplyIdentity.DisplayModelId(ChatTarget.Gateway, entry.Model, providerId, true) ?? entry.Model : ModelPickerPresentation.Label(model));
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level3);
        ToolTipService.SetToolTip(title, $"{entry.Model}\n{entry.SourceName}");
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (_preferences.ShowProviderLogo && providerId is not null && ProviderDirectory.Find(providerId) is { } provider)
            header.Children.Add(new ProviderLogo(provider, _ => { }));
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        var more = IconButton(L.Ref("MoreActions"), Icon.MoreHorizontal);
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem(L.Ref("Deletef6fdb"), Delete));
        more.Flyout = menu;
        Grid.SetColumn(more, 2);
        header.Children.Add(more);

        var time = Caption(RelativeMessageTime(entry.Timestamp, DateTimeOffset.UtcNow));
        ToolTipService.SetToolTip(time, entry.Timestamp.ToLocalTime().ToString("F"));
        var text = BodyText(entry.Transcript.Text.Length == 0 ? L.Text("NoSpeechDetected") : entry.Transcript.Text);
        text.IsTextSelectionEnabled = true;
        text.MaxLines = 8;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        actions.Children.Add(IconButton(L.Ref("CopyTranscript"), Icon.Copy, (_, _) => Copy()));
        var download = IconButton(L.Ref("SaveACopy"), Icon.ArrowDownload);
        download.Click += async (_, _) =>
        {
            if (!CurrentTranscriptionsPage(version)) return;
            download.IsEnabled = false;
            try
            {
                var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = Path.GetFileNameWithoutExtension(entry.SourceName) };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var extension = entry.Transcript.SubtitleFormat switch { "srt" => ".srt", "vtt" => ".vtt", _ => ".txt" };
                picker.FileTypeChoices.Add(L.Text("Transcription"), [extension]);
                if (await picker.PickSaveFileAsync() is { } file && CurrentTranscriptionsPage(version))
                    await FileIO.WriteTextAsync(file, extension != ".txt" ? entry.Transcript.SubtitleText ?? entry.Transcript.Text : entry.Transcript.Text);
            }
            catch (Exception) { Report("SaveTranscriptCopyFailed"); }
            finally { download.IsEnabled = true; }
        };
        actions.Children.Add(download);

        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(header);
        card.Children.Add(time);
        card.Children.Add(text);
        if (entry.Transcript.Segments.Length > 0)
        {
            var segments = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch }
                .Localize(Expander.HeaderProperty, "TranscriptionSegments");
            segments.Expanding += (_, _) =>
            {
                if (segments.Content is not null) return;
                var lines = entry.Transcript.Segments.Select(segment =>
                    $"{segment.StartSecond:0.##}–{segment.EndSecond:0.##} s{(segment.Speaker is { } speaker ? $" · {speaker}" : "")}  {segment.Text}");
                var body = BodyText(string.Join('\n', lines));
                body.IsTextSelectionEnabled = true;
                segments.Content = new ScrollViewer { MaxHeight = 220, Content = body };
            };
            card.Children.Add(segments);
        }
        card.Children.Add(actions);
        return TranscriptionCard(card);

        void Copy()
        {
            if (!CurrentTranscriptionsPage(version)) return;
            try
            {
                var data = new DataPackage();
                data.SetText(entry.Transcript.Text);
                Clipboard.SetContent(data);
                Clipboard.Flush();
            }
            catch (Exception) { Report("CopyFailed"); }
        }

        void Delete()
        {
            if (!CurrentTranscriptionsPage(version) || _transcriptionLibrary is not { } library) return;
            try
            {
                library.Delete(entry.Id);
                _transcriptions.Remove(entry);
                _renderTranscriptions?.Invoke();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report("DeleteTranscriptionFailed"); }
        }

        void Report(string key)
        {
            if (!CurrentTranscriptionsPage(version)) return;
            _transcriptionError = L.Text(key);
            _refreshTranscriptionPage?.Invoke();
        }
    }
}
