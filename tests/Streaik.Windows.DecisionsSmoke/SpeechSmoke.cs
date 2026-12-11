using FluentIcons.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    internal async Task RunSpeechSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count > 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        L.Use(UiLanguage.English);
        const string model = "google/gemini-3.8-flash-tts";
        var realtime = new CatalogItem(RealtimeChatModels.Robotics, "Live fixture", null, ["google"], "language") { Tags = ["realtime"] };
        _models = (CatalogItem[])[.. _models, new(model, "Speech fixture", null, ["google"], "speech"), realtime];
        _speechSelection = [model];
        var library = _state.SpeechLibrary(_edition.Profile!);
        var audio = new SpeechAudio(Silence(), "audio/wav", "wav", DateTimeOffset.UtcNow, []);
        foreach (var name in new[] { "First sample", "Second sample" })
            await library.SaveAsync(SpeechClip.Create(name, model, audio), audio.Bytes, _lifetime.Token);

        var scale = Shell.XamlRoot.RasterizationScale;
        AppWindow.Resize(new((int)(1250 * scale), (int)(800 * scale)));
        ShowPage("speech");
        await WaitFor(() => _speechClips.Count == 2 && VideoVisuals<TextBlock>(Shell).Any(text => text.Text == "My speech"));
        var title = VideoVisuals<TextBlock>(Shell).Single(text => text.Text == "First sample");
        var card = (Border)((StackPanel)((Grid)title.Parent).Parent).Parent;
        var cards = (Grid)card.Parent;
        await WaitFor(() => cards.ColumnDefinitions.Count == 2 && cards.RowDefinitions.Count == 1);
        L.Use("nl");
        Check(VideoVisuals<TextBlock>(Shell).Any(text => text.Text == "Mijn spraak"), "The speech library heading must update to Dutch in place.");
        L.Use(UiLanguage.English);

        var download = VideoVisuals<Button>(card).Single(button => button.Content is FluentIcon { Icon: Icon.ArrowDownload });
        var more = VideoVisuals<Button>(card).Single(button => button.Content is FluentIcon { Icon: Icon.MoreHorizontal });
        Check(AutomationProperties.GetName(download).Length > 0 && more.Flyout is MenuFlyout menu
            && menu.Items.OfType<MenuFlyoutItem>().Single().Text == L.Text("Deletef6fdb"), "Download must be icon-only and Delete must be in the header menu.");
        Invoke(VideoVisuals<Button>(card).Single(button => button.Content is FluentIcon { Icon: Icon.Play }));
        var player = VideoVisuals<MediaPlayerElement>(card).Single();
        await WaitFor(() => player.Visibility == Visibility.Visible && player.ActualHeight >= 104);
        AppWindow.Resize(new((int)(570 * scale), (int)(680 * scale)));
        await WaitFor(() => cards.ColumnDefinitions.Count == 1 && cards.RowDefinitions.Count == 2);
        Check(player.ActualHeight >= 104, "The player must stay fully measured after narrowing the window.");

        _speechDraft = "Speech in progress";
        var generating = GenerateSpeechAsync();
        await _edition.SpeechRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cards.Children.Count == 3 && !VideoVisuals<TextBlock>(cards.Children[0]).Any(text => text.Text.Length != 0)
            && !VideoVisuals<TextBlock>(Shell).Any(text => text.Text == L.Text("GeneratingSpeech")), "The pending card and space below the composer should not display generation text.");
        Invoke(VideoVisuals<Button>(Shell).Single(button => button.Visibility == Visibility.Visible
            && AutomationProperties.GetName(button) == L.Text("StopSpeechGeneration")));
        await generating.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cards.Children.Count == 2 && _speechDraft == "Speech in progress", "Stopping removes the shimmer without dropping the draft or saving a partial clip.");

        StartCatalogChat(ChatTarget.Gateway, realtime);
        var voice = InvokeComposerActionAsync();
        await _edition.VoiceRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(_voiceStartupSpinner.IsActive && _voiceStartupSpinner.Visibility == Visibility.Visible && _composerActionIcon.Visibility == Visibility.Collapsed
            && _send.IsEnabled && _status.Length == 0, "Voice startup must show only a cancellable composer spinner.");
        Invoke(_send);
        await voice.WaitAsync(TimeSpan.FromSeconds(5));
        Check(_realtimeChat is null && !_voiceStartupSpinner.IsActive && _composerActionIcon.Visibility == Visibility.Visible,
            "Canceling startup must restore the normal voice action.");
    }

    private static byte[] Silence()
    {
        const int length = 24000 * 2 * 2;
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8); writer.Write(36 + length); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(24000); writer.Write(48000);
        writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(length); writer.Write(new byte[length]);
        return buffer.ToArray();
    }
}
