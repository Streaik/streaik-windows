using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using FluentIcons.Common;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private async Task ShowSpeechSettingsAsync()
    {
        if (!CanEditSpeech || !CanShowSettings) return;
        var version = _speechPageVersion;
        var route = _speechSettings.Route;
        var native = route == SpeechRoute.AudioSpeech;
        var choices = SpeechChoices();
        var forms = choices.Select(model =>
        {
            var resolved = route.Resolve(model);
            return ProviderDirectory.Form(model, "speech", resolved == SpeechRoute.WebSocket ? "websocket" : "/" + resolved.Path());
        }).OfType<ProviderFormDefinition>().DistinctBy(form => form.Provider).ToArray();
        var draft = _speechSettings.Normalized();
        var inputs = new List<Func<string?>>();
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var host = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        Place(body, host, 0);
        var footer = new StackPanel { Spacing = 8 };
        var feedback = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        var reset = new Button().Localize(ContentControl.ContentProperty, "RestoreDefaults");
        footer.Children.Add(feedback);
        footer.Children.Add(reset);
        Place(body, footer, 1);
        var save = false;
        reset.Click += (_, _) => { draft = new() { Route = route }; feedback.IsOpen = false; BuildTabs(); };
        BuildTabs();
        await ShowSettingsDialogAsync(L.Text("SpeechSettings"), body, 540, 475, dialog =>
        {
            dialog.PrimaryButtonText = L.Text("Save");
            dialog.CloseButtonText = L.Text("Cancel");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (!CurrentSpeechPage(version) || !CanEditSpeech || _speechSettings.Route != route) { args.Cancel = true; return; }
                foreach (var input in inputs)
                    if (input() is { } issue) { ShowNotice(feedback, issue); args.Cancel = true; return; }
                save = true;
            };
        });
        if (!save || !CurrentSpeechPage(version) || _speechSettings.Route != route) return;
        _speechSettings = draft.Normalized();
        _speechError = null;
        SaveSpeechSettings();
        _refreshSpeechPage?.Invoke();

        void BuildTabs()
        {
            inputs.Clear();
            var tabs = new List<(string, FrameworkElement)> { ("General", Form(native, general: true)) };
            foreach (var form in forms)
            {
                var provider = form.Provider;
                if (provider == "openai" && !native) tabs.Add(("OpenAI", Form(compatible: true, general: false)));
                else if (provider == "google") tabs.Add((ModelPickerPresentation.ProviderLabel(provider), GoogleForm()));
                else if (form.Id == "forms/soynade/speech.json")
                    tabs.Add((ModelPickerPresentation.ProviderLabel(provider), SoynadeForm(form.Schema)));
                else if (form.Id == "forms/jassieai/speech/model/jassie-beat.json")
                {
                    var beat = new JassieBeatSpeechForm(draft.Providers.GetValueOrDefault(provider));
                    inputs.Add(() => { draft.Providers[provider] = beat.Read(); return null; });
                    tabs.Add((ModelPickerPresentation.ProviderLabel(provider), beat.View));
                }
                else if (SpeechSettings.ProviderFields.TryGetValue(provider, out var fields))
                {
                    var panel = new StackPanel { Spacing = 10 };
                    var container = SpeechSettings.FieldContainer(provider);
                    var document = draft.Providers.GetValueOrDefault(provider);
                    var options = container is null ? document : document?[container] as JsonObject;
                    foreach (var field in fields)
                    {
                        if (!form.Schema.TryGetProperty("properties", out var properties)) continue;
                        if (container is not null && (!properties.TryGetProperty(container, out var branch) || !branch.TryGetProperty("properties", out properties))) continue;
                        if (!properties.TryGetProperty(field.Key, out _)) continue;
                        var value = options?[field.Key] as JsonValue;
                        if (field.Choices is { } choices)
                        {
                            var choice = Choice(field.Label, choices, value?.TryGetValue<string>(out var selected) == true ? selected
                                : provider == "mayaresearch" && field.Key == "sample_rate" ? value?.ToJsonString() : null);
                            panel.Children.Add(choice);
                            var startingIndex = choice.SelectedIndex;
                            inputs.Add(() => { if (choice.SelectedIndex != startingIndex) Set(choice.SelectedIndex > 0 ? JsonValue.Create(choice.SelectedItem as string) : null); return null; });
                        }
                        else if (field.Min is { } min && field.Max is { } max)
                            AddNumber(panel, field.Label, value?.TryGetValue<double>(out var n) == true ? n : value?.TryGetValue<int>(out var i) == true ? i : null, min, max,
                                number => Set(number is { } next ? JsonValue.Create(next) : null), whole: field.Step == 1);
                        else
                        {
                            bool? initial = value?.TryGetValue<bool>(out var flag) == true ? flag : null;
                            var choice = Choice(field.Label, ["On", "Off"], initial is null ? null : initial.Value ? "On" : "Off");
                            panel.Children.Add(choice);
                            var startingIndex = choice.SelectedIndex;
                            inputs.Add(() => { if (choice.SelectedIndex != startingIndex) Set(choice.SelectedIndex == 0 ? null : JsonValue.Create(choice.SelectedIndex == 1)); return null; });
                        }
                        void Set(JsonValue? next)
                        {
                            if (!draft.Providers.TryGetValue(provider, out var targetOptions)) draft.Providers[provider] = targetOptions = new();
                            if (container is not null)
                            {
                                if (targetOptions[container] is not JsonObject nested) targetOptions[container] = nested = new JsonObject();
                                targetOptions = nested;
                            }
                            if (next is null) targetOptions.Remove(field.Key);
                            else targetOptions[field.Key] = next;
                        }
                    }
                    tabs.Add((ModelPickerPresentation.ProviderLabel(provider), panel));
                }
                else if (!(provider == "openai" && native))
                {
                    ProviderSchemaEditor? editor = null;
                    editor = new(form.Schema, draft.Providers.GetValueOrDefault(provider) ?? new(), () => draft.Providers[provider] = editor!.Draft);
                    tabs.Add((ModelPickerPresentation.ProviderLabel(provider), editor.View));
                }
            }
            host.Content = TopSections(L.Text("SpeechSettingsSections"), tabs.ToArray());
        }

        FrameworkElement SoynadeForm(JsonElement schema)
        {
            var options = draft.Providers.GetValueOrDefault("soynade") ?? new();
            var fields = JsonObject.Create(schema)!;
            var properties = fields["properties"]!.AsObject();
            var languages = properties["language"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
            properties.Remove("language");
            properties.Remove("reference_voice");
            var editor = new ProviderSchemaEditor(JsonSerializer.SerializeToElement(fields), options, () => { });
            var language = Choice(L.Text("Language"), languages, (string?)options["language"]);
            var speaker = Choice(L.Text("Voice"), [], null);
            void Refresh(string? selected)
            {
                var code = language.SelectedIndex > 0 ? language.SelectedItem as string : native ? null : draft.Vercel.Language;
                var group = code is "fr" or "en" ? code : "west";
                var names = schema.GetProperty("definitions").GetProperty(group).GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToArray();
                speaker.ItemsSource = names;
                speaker.SelectedIndex = Math.Max(0, Array.IndexOf(names, selected));
            }
            Refresh((string?)options["reference_voice"]);
            language.SelectionChanged += (_, _) => Refresh(speaker.SelectedItem as string);
            inputs.Add(() =>
            {
                var next = editor.Draft;
                if (language.SelectedIndex > 0) next["language"] = language.SelectedItem as string; else next.Remove("language");
                if (speaker.SelectedIndex > 0) next["reference_voice"] = speaker.SelectedItem as string; else next.Remove("reference_voice");
                draft.Providers["soynade"] = next;
                return null;
            });
            return new StackPanel { Spacing = 10, Children = { SpeechFieldRow(language, speaker), editor.View } };
        }

        FrameworkElement GoogleForm()
        {
            var (audio, readAudio) = GoogleSpeechFields(draft.GoogleSpeech);
            var speakerPanel = new StackPanel { Spacing = 8 };
            var panel = new StackPanel { Spacing = 10, Children = { audio, speakerPanel } };
            var speakers = draft.GoogleSpeakers.ToList();
            var names = GoogleSpeechTranscript.Parse(_speechDraft)?.Speakers ?? [];
            var voices = GoogleSpeechTranscript.Voices.ToArray();
            Draw();
            inputs.Add(() =>
            {
                var normalized = speakers.Select(row => row with { Speaker = row.Speaker.Trim() }).ToArray();
                if (normalized.Any(row => row.Speaker.Length == 0) || normalized.Select(row => row.Speaker).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
                    return L.Text("DifferentSpeakerNames");
                draft = draft with { GoogleSpeech = readAudio(), GoogleSpeakers = normalized };
                return null;
            });
            return panel;

            void Draw()
            {
                speakerPanel.Children.Clear();
                for (var i = 0; i < speakers.Count; i++)
                {
                    var index = i;
                    var row = speakers[i];
                    var name = new TextBox { Text = row.Speaker, MaxLength = 128 }.Localize(TextBox.HeaderProperty, "SpeakerName");
                    var voice = new ComboBox { Header = L.Text("Voice"), ItemsSource = voices, SelectedItem = row.Voice,
                        MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                    name.TextChanged += (_, _) => speakers[index] = speakers[index] with { Speaker = name.Text };
                    voice.SelectionChanged += (_, _) => { if (voice.SelectedItem is string selected) speakers[index] = speakers[index] with { Voice = selected }; };
                    var remove = IconButton(L.Ref("RemoveSpeaker"), Icon.Dismiss, (_, _) => { speakers.RemoveAt(index); Draw(); });
                    remove.VerticalAlignment = VerticalAlignment.Bottom;
                    var fields = SpeechFieldRow(name, voice);
                    fields.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    Grid.SetColumn(remove, 2);
                    fields.Children.Add(remove);
                    speakerPanel.Children.Add(fields);
                }
                if (speakers.Count >= 2) return;
                var add = new Button().Localize(ContentControl.ContentProperty, "AddSpeaker");
                add.Click += (_, _) =>
                {
                    speakers.Add(new(names.FirstOrDefault(name => speakers.All(row => row.Speaker != name)) ?? "", speakers.Count == 0 ? "Puck" : "Kore"));
                    Draw();
                };
                speakerPanel.Children.Add(add);
            }
        }

        FrameworkElement Form(bool compatible, bool general)
        {
            var panel = new StackPanel { Spacing = 10 };
            var options = compatible ? draft.Native : draft.Vercel;
            void Set(Func<SpeechOptions, SpeechOptions> change) => draft = compatible
                ? draft with { Native = change(draft.Native) } : draft with { Vercel = change(draft.Vercel) };
            if (general) panel.Children.Add(Caption(SpeechRouteLabel(SharedSpeechRoute(route, choices))));
            var speed = NumberField(L.Text("Speed"), options.Speed, compatible ? .25 : .5, compatible ? 4 : 2,
                n => Set(value => value with { Speed = n }), placeholder: "1");
            var formats = SpeechSettings.Formats.Select(format => format.ToUpperInvariant()).ToArray();
            var format = Choice(L.Text("Format"), formats, options.OutputFormat?.ToUpperInvariant());
            inputs.Add(() => { Set(value => value with { OutputFormat = format.SelectedIndex == 0 ? null : (format.SelectedItem as string)?.ToLowerInvariant() }); return null; });
            panel.Children.Add(SpeechFieldRow(speed, format));

            if (compatible)
            {
                var presets = SpeechSettings.Voices.Append("Custom").ToArray();
                var custom = options.Voice is { } knownVoice && !SpeechSettings.Voices.Contains(knownVoice);
                var voice = Choice(L.Text("Voice"), presets, custom ? "Custom" : options.Voice);
                var customVoice = new TextBox {  MaxLength = 200, Text = custom ? options.Voice! : "",
                    Visibility = custom ? Visibility.Visible : Visibility.Collapsed }.Localize(TextBox.HeaderProperty, "CustomVoice");
                voice.SelectionChanged += (_, _) => customVoice.Visibility = voice.SelectedItem is "Custom" ? Visibility.Visible : Visibility.Collapsed;
                panel.Children.Add(SpeechFieldRow(voice, customVoice));
                inputs.Add(() =>
                {
                    var name = voice.SelectedIndex == 0 ? null : voice.SelectedItem is "Custom" ? customVoice.Text.Trim() : voice.SelectedItem as string;
                    if (name is "") return "Enter a custom voice name or choose a preset.";
                    Set(value => value with { Voice = name });
                    return null;
                });
            }
            else panel.Children.Add(SpeechFieldRow(
                TextField(L.Text("Voice"), options.Voice, 200, voice => Set(value => value with { Voice = voice })),
                TextField(L.Text("Language"), options.Language, 35, language => Set(value => value with { Language = language }))));
            panel.Children.Add(TextField(L.Text("Instructions"), options.Instructions, 4096, instructions => Set(value => value with { Instructions = instructions }), multiline: true));
            return panel;

            TextBox TextField(string label, string? initial, int limit, Action<string?> set, bool multiline = false)
            {
                var field = new TextBox { Header = label, Text = initial ?? "", MaxLength = limit,  AcceptsReturn = multiline,
                    TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 100 : 0 }.Localize(TextBox.PlaceholderTextProperty, "Default");
                inputs.Add(() => { set(field.Text.Trim() is { Length: > 0 } text ? text : null); return null; });
                return field;
            }
        }

        void AddNumber(StackPanel panel, string label, double? initial, double min, double max, Action<double?> set, bool whole = false) =>
            panel.Children.Add(NumberField(label, initial, min, max, set, whole));

        TextBox NumberField(string label, double? initial, double min, double max, Action<double?> set, bool whole = false, string placeholder = "Default")
        {
            var field = new TextBox { Header = label, Text = initial?.ToString(CultureInfo.CurrentCulture) ?? "", PlaceholderText = placeholder };
            var startingText = field.Text;
            inputs.Add(() =>
            {
                if (field.Text == startingText) return null;
                if (string.IsNullOrWhiteSpace(field.Text)) { set(null); return null; }
                if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) || !double.IsFinite(number)
                    || number < min || number > max || whole && Math.Truncate(number) != number)
                    return $"{label}: enter {(whole ? "a whole number" : "a number")} from {min} to {max}, or leave it blank.";
                set(number);
                return null;
            });
            return field;
        }

        static ComboBox Choice(string label, string[] values, string? selected) => new()
        {
            Header = label, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Default" }.Concat(values).ToArray(),
            SelectedIndex = Array.IndexOf(values, selected) + 1
        };
    }

    private static Grid SpeechFieldRow(params FrameworkElement[] fields)
    {
        var row = new Grid { ColumnSpacing = 8 };
        for (var index = 0; index < fields.Length; index++)
        {
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Grid.SetColumn(fields[index], index);
            row.Children.Add(fields[index]);
        }
        return row;
    }

    private static (Grid View, Func<GoogleSingleSpeech> Read) GoogleSpeechFields(GoogleSingleSpeech? value)
    {
        var voice = new ComboBox { IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
            ItemsSource = GoogleSpeechTranscript.Voices.ToArray(), Text = value?.Voice ?? "" }
            .Localize(ComboBox.HeaderProperty, "Voice").Localize(ComboBox.PlaceholderTextProperty, "Default");
        var language = new TextBox { MaxLength = 35, Text = value?.Language ?? "" }
            .Localize(TextBox.HeaderProperty, "Language").Localize(TextBox.PlaceholderTextProperty, "Default");
        return (SpeechFieldRow(voice, language), () => new GoogleSingleSpeech(voice.Text, language.Text).Normalized());
    }
}
