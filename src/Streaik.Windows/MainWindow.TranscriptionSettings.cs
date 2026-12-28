using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private static bool HasRealtimeTranscriptionSettings(CatalogItem model) => model.SupportsRealtime() &&
        ProviderDirectory.Form(model, "transcription", "websocket") is not null;

    private async Task ShowTranscriptionSettingsAsync(bool preferLive)
    {
        if (!CanShowSettings || !CanEditTranscriptions || TranscriptionChoice() is not { } model) return;
        var route = _transcriptionSettings.Route;
        var fileDefinition = ProviderDirectory.Form(model, "transcription", "/" + route.Path());
        var batch = route == TranscriptionRoute.ApiTranscriptions && route.SupportsFile(model);
        if ((preferLive || !batch && fileDefinition is null) && model.SupportsRealtime() && ProviderDirectory.Form(model, "transcription", "websocket") is { } liveDefinition)
        { await ShowLiveTranscriptionSettingsAsync(model, liveDefinition); return; }
        if (fileDefinition is null && !batch) return;
        var general = batch ? new BatchTimestampForm(_transcriptionSettings.TimestampGranularities) : null;
        if (fileDefinition is not null && ChatDecisions.QualifiedProvider(model.Id) is ("khayaai" or "navana") && route.SupportsFile(model))
        { await ShowHttpTranscriptionSettingsAsync(model, general); return; }
        if (fileDefinition?.Provider is not ("openai" or "breadtts" or "voicemaker"))
        {
            await ShowSchemaTranscriptionSettingsAsync(model, fileDefinition, general);
            return;
        }
        var providerLabel = ModelPickerPresentation.ProviderLabel(fileDefinition.Provider);
        var bread = model.Id.StartsWith("breadtts/", StringComparison.Ordinal);
        var voiceMaker = model.Id == "voicemaker/transcribe";
        var version = _transcriptionsPageVersion;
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
        reset.Click += (_, _) => { draft = new(); general?.Reset(); Build(); };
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
                if (general is not null) _transcriptionSettings = general.Apply(_transcriptionSettings);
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
                host.Content = general?.Build(form, providerLabel) ?? TopSections(L.Text("TranscriptionSettings"), [(providerLabel, form)]);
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
            host.Content = general?.Build(form, providerLabel) ?? TopSections(L.Text("TranscriptionSettings"), [(providerLabel, form)]);

            void UpdateTimestamps() => timestamps.Visibility = timestamps.Children.Count > 0 && (!native || draft.FormatFor(model.Id) == "verbose_json")
                ? Visibility.Visible : Visibility.Collapsed;
        }

        static string? Optional(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private sealed class BatchTimestampForm(string[] timestamps)
    {
        public void Reset() => timestamps = [];
        public TranscriptionSettings Apply(TranscriptionSettings settings) => settings with { TimestampGranularities = timestamps };

        public FrameworkElement Build(FrameworkElement? provider = null, string? label = null)
        {
            var form = new StackPanel { Spacing = 4 };
            form.Children.Add(new TextBlock().Localize(TextBlock.TextProperty, "TranscriptionTimestamps"));
            foreach (var (value, key) in new[] { ("word", "TranscriptionWords"), ("segment", "TranscriptionSegments") })
            {
                var option = new CheckBox { IsChecked = timestamps.Contains(value) }.Localize(ContentControl.ContentProperty, key);
                option.Checked += (_, _) => { if (!timestamps.Contains(value)) timestamps = [.. timestamps, value]; };
                option.Unchecked += (_, _) => timestamps = timestamps.Where(item => item != value).ToArray();
                form.Children.Add(option);
            }
            return provider is null ? TopSections(L.Text("Settings"), [(L.Text("General"), form)])
                : TopSections(L.Text("TranscriptionSettings"), [(L.Text("General"), form), (label!, provider)]);
        }
    }

    private async Task ShowSchemaTranscriptionSettingsAsync(CatalogItem model, ProviderFormDefinition? definition, BatchTimestampForm? general)
    {
        var version = _transcriptionsPageVersion;
        var route = _transcriptionSettings.Route;
        var saved = definition is null ? null : _transcriptionSettings.ByProvider?.GetValueOrDefault(definition.Provider);
        IChatProviderForm? editor = definition switch
        {
            null => null,
            { Id: "forms/cohere/transcription.json" } => new CohereTranscriptionSettingsForm(model.Id, saved ?? new()),
            _ => new ProviderSchemaEditor(definition.Schema, saved ?? new(), () => { }, compactStringLists: definition.Provider == "gladia")
        };
        var title = L.Text(definition is null ? "Settings" : "TranscriptionSettings");
        var providerLabel = ModelPickerPresentation.ProviderLabel(definition?.Provider);
        var body = general?.Build(editor?.View, providerLabel) ?? TopSections(title, [(providerLabel, editor!.View)]);
        await ShowSettingsDialogAsync(title, body, 460, 420, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || _transcriptionSettings.Route != route || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                if (definition is not null && editor is not null)
                {
                    var configs = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(_transcriptionSettings.ByProvider ?? [], StringComparer.Ordinal)
                    { [definition.Provider] = editor.Draft };
                    _transcriptionSettings = _transcriptionSettings with { ByProvider = configs };
                }
                if (general is not null) _transcriptionSettings = general.Apply(_transcriptionSettings);
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }

    private async Task ShowHttpTranscriptionSettingsAsync(CatalogItem model, BatchTimestampForm? general)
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
        var title = L.Text("TranscriptionSettings");
        var providerLabel = ModelPickerPresentation.ProviderLabel(ChatDecisions.QualifiedProvider(model.Id));
        await ShowSettingsDialogAsync(title, general?.Build(fields, providerLabel) ?? TopSections(title, [(providerLabel, fields)]), 380, 240, dialog =>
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
                if (general is not null) _transcriptionSettings = general.Apply(_transcriptionSettings);
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }

    private async Task ShowLiveTranscriptionSettingsAsync(CatalogItem model, ProviderFormDefinition definition)
    {
        var version = _transcriptionsPageVersion;
        var editor = new ProviderSchemaEditor(definition.Schema, _transcriptionSettings.LiveDraft(model), () => { },
            compactStringLists: definition.Provider == "gladia");
        var title = L.Text("TranscriptionSettings");
        await ShowSettingsDialogAsync(title, TopSections(title, [(ModelPickerPresentation.ProviderLabel(definition.Provider), editor.View)]), 460, 420, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentTranscriptionsPage(version) || !CanEditTranscriptions || TranscriptionChoice()?.Id != model.Id)
                { args.Cancel = true; return; }
                var options = new Dictionary<string, System.Text.Json.Nodes.JsonObject>(_transcriptionSettings.LiveOptions ?? [], StringComparer.Ordinal)
                { [model.Id] = editor.Draft };
                _transcriptionSettings = _transcriptionSettings with { LiveOptions = options };
                _transcriptionError = null;
                SaveTranscriptionSettings();
                _refreshTranscriptionPage?.Invoke();
            };
        });
    }
}
