using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static bool HasRealtimeTranscriptionSettings(CatalogItem model) => model.SupportsRealtime() &&
        ProviderDirectory.Form(model, "transcription", "websocket") is not null &&
        (model.Id.StartsWith("speechmatics/", StringComparison.Ordinal) || model.Id is "smallestai/pulse" or "cartesia/transcription/realtime/manual/ink-whisper");

    private async Task ShowTranscriptionSettingsAsync()
    {
        if (!CanShowSettings || !CanEditTranscriptions || TranscriptionChoice() is not { } model) return;
        if (HasRealtimeTranscriptionSettings(model)) { await ShowLiveTranscriptionSettingsAsync(model); return; }
        if (ProviderDirectory.Form(model, "transcription", "/" + _transcriptionSettings.Route.Path()) is not { } definition) return;
        if (ChatDecisions.QualifiedProvider(model.Id) is "khayaai" or "navana" && _transcriptionSettings.Route.SupportsFile(model))
        { await ShowHttpTranscriptionSettingsAsync(model); return; }
        if (definition.Provider is not ("openai" or "breadtts" or "voicemaker"))
        {
            await ShowSchemaTranscriptionSettingsAsync(model, definition);
            return;
        }
        var bread = model.Id.StartsWith("breadtts/", StringComparison.Ordinal);
        var voiceMaker = model.Id == "voicemaker/transcribe";
        var version = _transcriptionsPageVersion;
        var route = _transcriptionSettings.Route;
        var file = route.SupportsFile(model);
        var native = route == TranscriptionRoute.AudioTranscriptions;
        var whisper = bread || model.Id == "openai/whisper-1";
        var diarized = OpenAITranscriptionSettings.IsDiarized(model.Id);
        var draft = voiceMaker ? new OpenAITranscriptionSettings { Language = _transcriptionSettings.VoiceMakerLanguage }
            : bread ? _transcriptionSettings.BreadTTS : _transcriptionSettings.OpenAI;
        var host = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Place(body, host, 0);
        var reset = new Button().Localize(ContentControl.ContentProperty, "RestoreDefaults");
        Place(body, reset, 1);
        reset.Click += (_, _) => { draft = new(); Build(); };
        Build();

        await ShowSettingsDialogAsync(L.Text("TranscriptionSettings"), body, 540, 445, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || _transcriptionSettings.Route != route || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                _transcriptionSettings = voiceMaker ? _transcriptionSettings with { VoiceMakerLanguage = draft.Language }
                    : bread ? _transcriptionSettings with { BreadTTS = draft } : _transcriptionSettings with { OpenAI = draft };
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });

        void Build()
        {
            var form = new StackPanel { Spacing = 10 };
            if (voiceMaker)
            {
                string[] languages = ["auto", "en", "yo", "ig", "ha", "pcm"];
                var select = new ComboBox { ItemsSource = languages, SelectedIndex = Math.Max(0, Array.IndexOf(languages, draft.Language)) }
                    .Localize(ComboBox.HeaderProperty, "Language");
                select.SelectionChanged += (_, _) => draft = draft with { Language = select.SelectedItem as string };
                form.Children.Add(select);
                host.Content = form;
                return;
            }
            var language = new TextBox { Text = draft.Language ?? "", MaxLength = 35 }.Localize(TextBox.HeaderProperty, "Language");
            language.TextChanged += (_, _) => draft = draft with { Language = Optional(language.Text) };
            if (bread && model.SupportsRealtime())
            {
                string[] languages = ["auto", "en", "prefer_en"];
                var select = new ComboBox { ItemsSource = languages, SelectedIndex = Math.Max(0, System.Array.IndexOf(languages, draft.Language)) }
                    .Localize(ComboBox.HeaderProperty, "Language");
                select.SelectionChanged += (_, _) => draft = draft with { Language = select.SelectedItem as string };
                form.Children.Add(select);
            }
            else if (!bread) form.Children.Add(language);
            if (!bread && file && !diarized)
            {
                var prompt = new TextBox { Text = draft.Prompt ?? "", MaxLength = 1000 }.Localize(TextBox.HeaderProperty, "TranscriptionPrompt");
                prompt.TextChanged += (_, _) => draft = draft with { Prompt = Optional(prompt.Text) };
                var temperature = new NumberBox { Value = draft.Temperature ?? double.NaN, Minimum = 0, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1 }
                    .Localize(NumberBox.HeaderProperty, "TranscriptionTemperature");
                temperature.ValueChanged += (_, args) => draft = draft with { Temperature = double.IsNaN(args.NewValue) ? null : args.NewValue };
                form.Children.Add(prompt);
                form.Children.Add(temperature);
            }

            var timestamps = new StackPanel { Spacing = 4 };
            if (file && native)
            {
                var formats = OpenAITranscriptionSettings.Formats(model.Id);
                var format = new ComboBox { ItemsSource = new[] { $"{L.Text("Default")} ({formats[0]})" }.Concat(formats).ToArray(),
                    SelectedIndex = Array.IndexOf(formats, draft.ResponseFormat) + 1 }.Localize(ComboBox.HeaderProperty, "ResponseFormat");
                format.SelectionChanged += (_, _) =>
                {
                    draft = draft with { ResponseFormat = format.SelectedIndex > 0 ? formats[format.SelectedIndex - 1] : null };
                    UpdateTimestamps();
                };
                form.Children.Add(format);
                if (whisper)
                    foreach (var (value, key) in new[] { ("segment", "TranscriptionSegmentTimestamps"), ("word", "TranscriptionWordTimestamps") })
                    {
                        var toggle = new ToggleSwitch { IsOn = draft.Timestamps.Contains(value) }.Localize(ToggleSwitch.HeaderProperty, key);
                        toggle.Toggled += (_, _) => draft = draft with { Timestamps = toggle.IsOn ? [.. draft.Timestamps, value] : draft.Timestamps.Where(item => item != value).ToArray() };
                        timestamps.Children.Add(toggle);
                    }
            }
            else if (whisper && route == TranscriptionRoute.ApiTranscriptions)
            {
                var choices = new[] { "segment", "word" };
                var granularity = new ComboBox { ItemsSource = new[] { $"{L.Text("Default")} (segment)", L.Text("TranscriptionSegment"), L.Text("TranscriptionWord") },
                    SelectedIndex = Array.IndexOf(choices, draft.Timestamps.FirstOrDefault()) + 1 }.Localize(ComboBox.HeaderProperty, "TranscriptionTimestampGranularity");
                granularity.SelectionChanged += (_, _) => draft = draft with { Timestamps = granularity.SelectedIndex > 0 ? [choices[granularity.SelectedIndex - 1]] : [] };
                timestamps.Children.Add(granularity);
            }
            form.Children.Add(timestamps);
            UpdateTimestamps();
            host.Content = TopSections(L.Text("TranscriptionSettings"), [(native ? L.Text("General") : bread ? "BreadTTS" : "OpenAI", form)]);

            void UpdateTimestamps() => timestamps.Visibility = timestamps.Children.Count > 0 && (!native || draft.FormatFor(model.Id) == "verbose_json")
                ? Visibility.Visible : Visibility.Collapsed;
        }

        static string? Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private async Task ShowSchemaTranscriptionSettingsAsync(CatalogItem model, ProviderFormDefinition definition)
    {
        var version = _transcriptionsPageVersion;
        var route = _transcriptionSettings.Route;
        var editor = new ProviderSchemaEditor(definition.Schema, _transcriptionSettings.ByProvider?.GetValueOrDefault(definition.Provider) ?? new(), () => { });
        await ShowSettingsDialogAsync(L.Text("TranscriptionSettings"), SettingsScroll(editor.View), 460, 420, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || _transcriptionSettings.Route != route || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                var configs = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(_transcriptionSettings.ByProvider ?? [], StringComparer.Ordinal)
                { [definition.Provider] = editor.Draft };
                _transcriptionSettings = _transcriptionSettings with { ByProvider = configs };
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }

    private async Task ShowHttpTranscriptionSettingsAsync(CatalogItem model)
    {
        var existing = _transcriptionSettings;
        var version = _transcriptionsPageVersion;
        var khaya = model.Id.StartsWith("khayaai/", StringComparison.Ordinal);
        var language = new TextBox { Text = existing.KhayaLanguage ?? "", MaxLength = 35 }.Localize(TextBox.HeaderProperty, "Language");
        string[] timings = [L.Text("Default"), "word", "segment"];
        var timestamps = new ComboBox { Header = "Timestamps", ItemsSource = timings, SelectedIndex = Math.Max(0, Array.IndexOf(timings, existing.KhayaTimestamps)) };
        var aux = new CheckBox { Content = "Diagnostics", IsChecked = existing.NavanaDiagnostics == true };
        var parse = new CheckBox { Content = "Parse numbers", IsChecked = existing.NavanaParseNumber == true };
        var fields = new StackPanel { Spacing = 10 };
        if (khaya)
        {
            if (model.Id == "khayaai/speech-recognition") fields.Children.Add(language);
            fields.Children.Add(timestamps);
        }
        else { fields.Children.Add(aux); fields.Children.Add(parse); }
        await ShowSettingsDialogAsync(L.Text("TranscriptionSettings"), fields, 380, 240, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || _transcriptionSettings.Route != existing.Route || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                _transcriptionSettings = khaya
                    ? _transcriptionSettings with { KhayaLanguage = language.Text.Trim() is { Length: > 0 } code ? code : null,
                        KhayaTimestamps = timestamps.SelectedIndex > 0 ? timestamps.SelectedItem as string : null }
                    : _transcriptionSettings with { NavanaDiagnostics = aux.IsChecked == true ? true : null, NavanaParseNumber = parse.IsChecked == true ? true : null };
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }

    private async Task ShowLiveTranscriptionSettingsAsync(CatalogItem model)
    {
        var version = _transcriptionsPageVersion;
        var speechmatics = model.Id.StartsWith("speechmatics/", StringComparison.Ordinal);
        var fields = new StackPanel { Spacing = 10 };
        string[] regions = ["global", "eu", "us", "au"];
        var region = new ComboBox { Header = "Region", ItemsSource = regions, SelectedIndex = Math.Max(0, Array.IndexOf(regions, _transcriptionSettings.SpeechmaticsRegion)) };
        var language = new TextBox { Text = _transcriptionSettings.RealtimeLanguage(model) ?? "", MaxLength = 35 }.Localize(TextBox.HeaderProperty, "Language");
        if (speechmatics) fields.Children.Add(region);
        var multilingual = model.Id is "speechmatics/melia-1" or "speechmatics/oak-1";
        if (!multilingual) fields.Children.Add(language);
        await ShowSettingsDialogAsync(L.Text("TranscriptionSettings"), fields, 380, 240, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                var locale = string.IsNullOrWhiteSpace(language.Text) ? null : language.Text.Trim();
                _transcriptionSettings = speechmatics
                    ? _transcriptionSettings with { SpeechmaticsRegion = region.SelectedItem as string,
                        SpeechmaticsLanguage = multilingual ? _transcriptionSettings.SpeechmaticsLanguage : locale }
                    : model.Id == "smallestai/pulse" ? _transcriptionSettings with { SmallestPulseLanguage = locale }
                    : _transcriptionSettings with { CartesiaWhisperLanguage = locale };
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }
}
