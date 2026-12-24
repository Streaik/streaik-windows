using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;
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
        var delete = new MenuFlyoutItem { Icon = FluentIconOf(Icon.Delete) }.Localize(MenuFlyoutItem.TextProperty, "Deletef6fdb");
        var text = CardPreview.Text(entry.Transcript.Text.Length == 0 ? L.Text("NoSpeechDetected") : entry.Transcript.Text);
        var header = AudioCardHeader(entry.Model, entry.Timestamp, entry.Transcript.GatewayCost, delete, entry.SourceName, entry.Transcript.Language);
        text.IsTextSelectionEnabled = true;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        actions.Children.Add(IconButton(L.Ref("CopyTranscript"), Icon.Copy, (_, _) => Copy()));
        var download = IconButton(L.Ref("SaveACopy"), Icon.ArrowDownload);
        delete.Click += async (_, _) => await DeleteAsync();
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
        actions.Children.Insert(0, IconButton(L.Ref("Details", entry.SourceName), Icon.Info, async (_, _) => await ShowDetailsAsync()));

        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(header);
        card.Children.Add(text);
        if (entry.Transcript.ProviderMetadata is { ValueKind: JsonValueKind.Object } metadata && metadata.TryGetProperty("aircapsai", out var airCaps)
            && airCaps.ValueKind == JsonValueKind.Object)
        {
            if (airCaps.TryGetProperty("cleanup", out var cleanup) && cleanup.ValueKind == JsonValueKind.Object
                && cleanup.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.False)
                card.Children.Add(BodyText(L.Text("AirCaps transcript deletion could not be confirmed.")));
            if (airCaps.TryGetProperty("billed_ms", out var usage) && usage.ValueKind == JsonValueKind.Number && usage.TryGetInt64(out var billed))
                card.Children.Add(BodyText($"{L.Text("Billed audio")}: {billed / 1000d:0.###} s"));
        }
        card.Children.Add(MediaCardFooter(actions));
        return TranscriptionCard(card);

        async Task ShowDetailsAsync()
        {
            if (!CanShowSettings || !CurrentTranscriptionsPage(version)) return;
            var full = BodyText(text.Text);
            full.IsTextSelectionEnabled = true;
            var panel = new StackPanel { Spacing = 8, Children = { full } };
            if (entry.Transcript.Segments.Length > 0) panel.Children.Add(Segments());
            await ShowMediaDetailsAsync(L.Text("Transcription"), entry.Model, entry.Timestamp, (double?)entry.Transcript.GatewayCost,
                entry.Transcript.TranscriptionResponse ?? default, [(L.Text("Text"), panel)], 480,
                fallbackProviders: entry.Transcript.ProviderMetadata ?? default);
        }

        Expander Segments()
        {
            var segments = new Expander { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch }
                .Localize(Expander.HeaderProperty, "TranscriptionSegments");
            var formatting = false;
            segments.Expanding += async (_, _) =>
            {
                if (formatting || segments.Content is not null) return;
                formatting = true;
                try
                {
                    var lines = await Task.Run(() => string.Join('\n', entry.Transcript.Segments.Select(segment =>
                        $"{segment.StartSecond:0.##}–{segment.EndSecond:0.##} s{(segment.Speaker is { } speaker ? $" · {speaker}" : "")}  {segment.Text}")), _lifetime.Token);
                    if (!CurrentTranscriptionsPage(version) || !segments.IsLoaded) return;
                    var body = BodyText(lines);
                    body.IsTextSelectionEnabled = true;
                    segments.Content = new ScrollViewer { MaxHeight = 220, Content = body };
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
                finally { formatting = false; }
            };
            return segments;
        }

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

        async Task DeleteAsync()
        {
            if (!delete.IsEnabled || !CurrentTranscriptionsPage(version) || _transcriptionLibrary is not { } library) return;
            delete.IsEnabled = false;
            try
            {
                await Task.Run(() => library.DeleteAsync(entry, _lifetime.Token));
                if (_closed || !ReferenceEquals(library, _transcriptionLibrary)) return;
                _transcriptions.Remove(entry);
                _renderTranscriptions?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (error is not ContentStorageFailure) Report("DeleteTranscriptionFailed");
                else if (CurrentTranscriptionsPage(version)) { _transcriptionError = error.Message; _refreshTranscriptionPage?.Invoke(); }
            }
            finally { delete.IsEnabled = true; }
        }

        void Report(string key)
        {
            if (!CurrentTranscriptionsPage(version)) return;
            _transcriptionError = L.Text(key);
            _refreshTranscriptionPage?.Invoke();
        }
    }
}
