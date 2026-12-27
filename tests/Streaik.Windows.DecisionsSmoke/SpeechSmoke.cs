using System.Text.Json;
using FluentIcons.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    internal async Task RunSpeechPreviewSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count > 0 && !_connecting);
        L.Use(UiLanguage.English);
        var first = new CatalogItem("mistral/voxtral-mini-tts-3-0/en_paul_neutral", "First Preview Fixture", null, ["mistral"], "speech") { Tags = ["voice"] };
        var second = new CatalogItem("astica/fixture-voice", "Second Preview Fixture", null, ["astica"], "speech") { Tags = ["voice"] };
        var baseModel = new CatalogItem("mistral/voxtral-mini-tts-3-0", "Base Preview Fixture", null, ["mistral"], "speech") { Tags = ["realtime"] };
        var language = new CatalogItem("openai/language-preview", "Language Preview Fixture", null, ["openai"], "language") { Tags = ["voice"] };
        _models = (CatalogItem[])[.. _models, first, second, baseModel, language];
        _speechSelection = [first.Id];
        const string custom = "My sample.\nAnother line.";

        var settings = ShowUserSettingsAsync();
        await WaitFor(() => _settingsDialog?.Content is NavigationView);
        var tabs = (NavigationView)_settingsDialog!.Content;
        tabs.SelectedItem = tabs.MenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Content, "Speech"));
        await WaitFor(() => VideoVisuals<TextBox>(tabs).Any(box => AutomationProperties.GetName(box) == "Preview"));
        var field = VideoVisuals<TextBox>(tabs).Single(box => AutomationProperties.GetName(box) == "Preview");
        var toggle = VideoVisuals<ToggleSwitch>(tabs).Single(item => AutomationProperties.GetName(item) == "Show Voice Models");
        Check(field.AcceptsReturn && field.Text == "Hello, this is what my voice sounds like. How can I help you today?" && toggle.IsOn,
            "Speech settings default to the localized sample and show voice models.");
        field.Text = custom;
        toggle.IsOn = false;
        await WaitFor(() => _state.ReadPreferences() is { ShowVoiceModels: false, SpeechPreviewText: custom });
        Check(SpeechChoices().SequenceEqual([baseModel]) && !SpeechModels.Contains(first), "Hiding voice entries replaces the hidden speech choice only in the picker.");
        _settingsDialog.Hide();
        await settings;

        ShowPage("models");
        VideoVisuals<TextBox>(PageHost).Single(box => AutomationProperties.GetName(box) == L.Text("SearchModels")).Text = "Preview Fixture";
        Button? Play(CatalogItem model) => VideoVisuals<Button>(PageHost).FirstOrDefault(button => AutomationProperties.GetName(button) == L.Text("PlaySpeechPreview", model.Name));
        await WaitFor(() => Play(first) is not null && Play(second) is not null);
        Check(Play(language) is null && Play(baseModel) is null && Play(first)!.Content is FluentIcon { Icon: Icon.Play },
            "Only voice-tagged speech cards have Play, even with voice models hidden from pickers.");
        L.Use("nl");
        Check(VideoVisuals<StackPanel>(PageHost).Any(panel => panel.Children.Count == 2
            && panel.Children[0] is FluentIcon { Icon: Icon.Speaker2 } && panel.Children[1] is TextBlock { Text: "Stem" }),
            "The voice tag must use the localized label and speaker icon.");
        L.Use(UiLanguage.English);
        var firstButton = Play(first)!;
        var secondButton = Play(second)!;
        _speechSettings = _speechSettings with { Vercel = new(Voice: "another-voice", OutputFormat: "pcm") };
        Invoke(firstButton);
        await WaitFor(() => _edition.SpeechPreviews.Count == 1 && firstButton.Content is FluentIcon { Icon: Icon.Stop });
        Invoke(secondButton);
        await WaitFor(() => _edition.SpeechPreviews.Count == 2 && secondButton.Content is FluentIcon { Icon: Icon.Stop });
        Check(firstButton.Content is FluentIcon { Icon: Icon.Play }, "Starting another preview stops the previous one.");
        Invoke(secondButton);
        Check(secondButton.Content is FluentIcon { Icon: Icon.Play } && _stopModelSpeechPreview is null, "Stop returns the card to Play immediately.");
        Check(_edition.SpeechPreviews.SequenceEqual(new[] { (first.Id, custom), (second.Id, custom) }), "Preview requests must receive the clicked ID and custom text exactly.");
        Invoke(firstButton);
        await WaitFor(() => _edition.SpeechPreviews.Count == 3 && _stopModelSpeechPreview is null);
        Check(!VideoVisuals<InfoBar>(PageHost).Any(info => info.IsOpen && info.Severity == InfoBarSeverity.Error), "A WAV preview plays to completion without an error.");
        Check((await _state.SpeechLibrary(_edition.Profile!).ListAsync(_lifetime.Token)).Count == 0, "Previews must not write clips to history.");
    }

    internal async Task RunSpeechSmokeAsync()
    {
        await WaitFor(() => _agentCatalogReady && _models.Count > 0 && !_connecting);
        _appAgentChoices[AppAgentRole.Welcome] = new(false);
        L.Use(UiLanguage.English);
        _preferences.ShowProviderLogo = false;
        const string model = "google/gemini-3.8-flash-tts";
        var realtime = new CatalogItem(RealtimeChatModels.Robotics, "Live fixture", null, ["google"], "language") { Tags = ["realtime"] };
        _models = (CatalogItem[])[.. _models, new(model, "Speech fixture", null, ["google"], "speech"), realtime];
        _speechSelection = [model];
        var library = _state.SpeechLibrary(_edition.Profile!);
        var audio = new SpeechAudio(Silence(), "audio/wav", "wav", DateTimeOffset.UtcNow.AddMinutes(-3), [])
        {
            SpeechResponse = JsonSerializer.SerializeToElement(new
            {
                providerMetadata = new { gateway = new { cost = 0 }, google = new { fixture = true } },
                usage = new { provider_count = 7 }
            })
        };
        var longPreview = string.Concat(Enumerable.Repeat("First sample with enough words to fill several lines. ", 15)).TrimEnd();
        await library.SaveAsync(SpeechClip.Create(longPreview, model, audio), audio.Bytes, _lifetime.Token);
        var legacy = new SpeechClip(Guid.NewGuid(), "Second sample", model, audio.Timestamp.AddSeconds(-1), audio.MediaType, audio.Format);
        await library.SaveAsync(legacy, audio.Bytes, _lifetime.Token);

        var scale = Shell.XamlRoot.RasterizationScale;
        AppWindow.Resize(new((int)(1250 * scale), (int)(800 * scale)));
        ShowPage("speech");
        await WaitFor(() => _speechClips.Count == 2 && VideoVisuals<TextBlock>(Shell).Any(text => text.Text == longPreview));
        var preview = VideoVisuals<TextBlock>(Shell).Single(text => text.Text == longPreview);
        var card = (Border)((StackPanel)preview.Parent).Parent;
        var cards = (Grid)card.Parent;
        await WaitFor(() => cards.ColumnDefinitions.Count == 2 && cards.RowDefinitions.Count == 1);
        Check(preview.MaxLines == 1 && preview.TextWrapping == TextWrapping.NoWrap && preview.TextTrimming == TextTrimming.CharacterEllipsis,
            "Speech card snippets are limited to one line.");
        Check(VideoVisuals<TextBlock>(card).Any(text => text.Text == "Speech fixture" && Equals(ToolTipService.GetToolTip(text), model))
            && !VideoVisuals<ProviderLogo>(card).Any(), "The Speech heading keeps its catalog name and model ID tooltip when logos are disabled.");
        Check(VideoVisuals<Border>(card).Any(badge => Equals(ToolTipService.GetToolTip(badge), audio.Timestamp.ToLocalTime().ToString("F")))
            && VideoVisuals<TextBlock>(card).Any(text => text.Text == RelativeMessageTime(audio.Timestamp, DateTimeOffset.UtcNow)),
            "The Speech creation badge must show relative time and the exact local time on hover.");
        Check(HasCost(card, 0) && !HasCost((Border)cards.Children[1]), "Show zero and hide missing cost on an older clip.");
        Check(VideoVisuals<TextBlock>(cards.Children[1]).Any(text => text.Text == legacy.Title), "Older clips still show their stored snippet.");
        L.Use("nl");
        Check(VideoVisuals<TextBox>(PageHost).Any(box => box.Visibility == Visibility.Visible && AutomationProperties.GetName(box) == L.Text("SearchSpeech")),
            "The speech library search must update to Dutch in place.");
        var (details, sections) = await OpenDetailsAsync(card);
        var tabs = sections.MenuItems.OfType<NavigationViewItem>().ToArray();
        Check(tabs.All(item => !Equals(item.Content, L.Text("Gateway"))) && tabs.Any(item => Equals(item.Content, "Google")),
            "Speech details hide Gateway but keep provider metadata.");
        await WaitFor(() => VideoVisuals<TextBlock>(details).Any(text => text.Text == model));
        Check(!VideoVisuals<ProviderLogo>(details).Any() && VideoVisuals<TextBlock>(details)
            .Any(text => text.Text == RelativeMessageTime(audio.Timestamp, DateTimeOffset.UtcNow)),
            "Speech details show relative time and fall back to the full ID when logos are disabled.");
        Check(VideoVisuals<Border>(details).Any(badge => Equals(ToolTipService.GetToolTip(badge), L.Text("GatewayCost"))
            && VideoVisuals<TextBlock>(badge).Any(text => text.Text == $"{0d:0.00######}")), "Speech details retain the zero cost badge.");
        sections.SelectedItem = tabs.Single(item => Equals(item.Content, "Verbruik"));
        await WaitFor(() => VideoVisuals<TreeView>(details).Any(tree => AutomationProperties.GetName(tree) == "Verbruik"
            && tree.RootNodes[0].Children.Any(node => Equals(node.Content, "provider_count: 7"))));
        details.Hide();
        await WaitFor(() => _settingsDialog is null);
        L.Use(UiLanguage.English);

        var (legacyDetails, legacySections) = await OpenDetailsAsync((Border)cards.Children[1]);
        Check(!legacySections.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Content, "Usage")), "Older clips without usage omit the tab.");
        legacyDetails.Hide();
        await WaitFor(() => _settingsDialog is null);

        var download = VideoVisuals<Button>(card).Single(button => button.Content is FluentIcon { Icon: Icon.ArrowDownload });
        Check(AutomationProperties.GetName(download).Length > 0, "Speech download must be accessible and icon-only.");
        CheckMenu(card);
        var player = VideoVisuals<MediaPlayerElement>(card).Single();
        await WaitFor(() => player.Visibility == Visibility.Visible && player.MediaPlayer is not null && player.ActualHeight >= player.Height);
        Check(player.AreTransportControlsEnabled, "Speech cards keep their native playback controls.");
        AppWindow.Resize(new((int)(570 * scale), (int)(680 * scale)));
        await WaitFor(() => cards.ColumnDefinitions.Count == 1 && cards.RowDefinitions.Count == 2);
        Check(player.ActualHeight >= player.Height, "The player must stay fully measured after narrowing the window.");

        _speechDraft = "Speech in progress";
        var generating = GenerateSpeechAsync();
        await _edition.SpeechRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cards.Children.Count == 3 && !VideoVisuals<TextBlock>(cards.Children[0]).Any(text => text.Text.Length != 0)
            && !VideoVisuals<TextBlock>(Shell).Any(text => text.Text == L.Text("GeneratingSpeech")), "The pending card and space below the composer should not display generation text.");
        Invoke(VideoVisuals<Button>(Shell).Single(button => button.Visibility == Visibility.Visible
            && AutomationProperties.GetName(button) == L.Text("StopSpeechGeneration")));
        await generating.WaitAsync(TimeSpan.FromSeconds(5));
        Check(cards.Children.Count == 2 && _speechDraft == "Speech in progress", "Stopping removes the shimmer without dropping the draft or saving a partial clip.");

        var transcript = new Transcript(longPreview, []) { ProviderMetadata = JsonSerializer.SerializeToElement(new { gateway = new { cost = 0.00125m } }) };
        var transcriptionLibrary = _state.TranscriptionLibrary(_edition.Profile!);
        await transcriptionLibrary.SaveAsync(new(Guid.NewGuid(), "openai/whisper-1", "fixture.wav", audio.Timestamp, transcript), _lifetime.Token);
        ShowPage("transcriptions");
        TextBlock? transcriptPreview = null;
        await WaitFor(() => (transcriptPreview = VideoVisuals<TextBlock>(PageHost).FirstOrDefault(text => text.Text == longPreview)) is not null);
        CheckPreview(transcriptPreview!);
        var transcriptCard = (Border)((StackPanel)transcriptPreview!.Parent).Parent;
        CheckMenu(transcriptCard);
        Check(HasCost(transcriptCard, 0.00125) && transcriptPreview.IsTextSelectionEnabled
            && VideoVisuals<Button>(transcriptCard).Any(button => button.Content is FluentIcon { Icon: Icon.Copy })
            && VideoVisuals<Button>(transcriptCard).Any(button => button.Content is FluentIcon { Icon: Icon.ArrowDownload }),
            "Transcription shows the reported price and keeps transcript copy and download actions.");

        ShowPage("images");
        await WaitFor(() => _imageLibrary is not null && !_loadingImageLibrary);
        const string imagePrompt = "A quiet street at night.";
        Check(_imageModelSelection is null && ResolveAppAgent(AppAgentRole.Image)?.Definition.Instructions is { Length: > 0 },
            "The test must use a default image agent with instructions.");
        _imagePrompt = imagePrompt;
        await GenerateImagesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(_edition.ImageCalls.SequenceEqual(new[] { Edition.ImageWinner }) && _edition.LastImagePrompt == imagePrompt,
            "The default agent selects the image model but does not insert instructions into the prompt.");

        StartCatalogChat(ChatTarget.Gateway, realtime);
        var voice = InvokeComposerActionAsync();
        await _edition.VoiceRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(_voiceStartupSpinner.IsActive && _voiceStartupSpinner.Visibility == Visibility.Visible && _composerActionIcon.Visibility == Visibility.Collapsed
            && _send.IsEnabled && _status.Length == 0, "Voice startup must show only a cancellable composer spinner.");
        Invoke(_send);
        await voice.WaitAsync(TimeSpan.FromSeconds(5));
        Check(_realtimeChat is null && !_voiceStartupSpinner.IsActive && _composerActionIcon.Visibility == Visibility.Visible,
            "Canceling startup must restore the normal voice action.");

        async Task<(ContentDialog Dialog, NavigationView Sections)> OpenDetailsAsync(Border root)
        {
            Invoke(VideoVisuals<Button>(root).Single(button => button.Content is FluentIcon { Icon: Icon.Info }));
            await WaitFor(() => _settingsDialog?.Content is Grid grid && grid.Children.OfType<NavigationView>().Any());
            var dialog = _settingsDialog!;
            return (dialog, ((Grid)dialog.Content).Children.OfType<NavigationView>().Single());
        }

        static void CheckPreview(TextBlock text) => Check(text.MaxLines == 3 && text.TextWrapping == TextWrapping.Wrap
            && text.TextTrimming == TextTrimming.CharacterEllipsis, "Card previews must wrap with a three-line ellipsis.");

        static void CheckMenu(Border root)
        {
            var more = VideoVisuals<Button>(root).Single(button => button.Content is FluentIcon { Icon: Icon.MoreVertical });
            Check(more.Flyout is MenuFlyout menu && menu.Items.OfType<MenuFlyoutItem>().Single().Text == L.Text("Deletef6fdb"),
                "Delete must be in the vertical card header menu.");
        }

        static bool HasCost(Border root, double? cost = null) => VideoVisuals<Border>(root).Any(badge =>
            Equals(ToolTipService.GetToolTip(badge), L.Text("EstimatedCostActualCostsMayVary"))
            && (cost is null || VideoVisuals<TextBlock>(badge).Any(text => text.Text == $"{cost:0.00######}")));
    }

    internal static byte[] Silence()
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
