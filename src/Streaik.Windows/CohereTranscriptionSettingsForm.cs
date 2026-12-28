using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal sealed class CohereTranscriptionSettingsForm : IChatProviderForm
{
    public FrameworkElement View { get; }
    public JsonObject Draft { get; }

    public CohereTranscriptionSettingsForm(string model, JsonObject saved)
    {
        const string prefix = "cohere/cohere-transcribe-";
        var modern = model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Version.TryParse(model[prefix.Length..].Split('-', 2)[0], out var version) && version.Major >= 2;
        Draft = (JsonObject)saved.DeepClone();
        var form = new StackPanel { Spacing = 10 };
        View = form;

        var language = new TextBox { Text = ReadString("language") ?? "", PlaceholderText = modern ? "auto" : "", MaxLength = 4 }
            .Localize(TextBox.HeaderProperty, "Language");
        language.TextChanged += (_, _) => Set("language", string.IsNullOrWhiteSpace(language.Text) ? null : JsonValue.Create(language.Text.Trim()));
        form.Children.Add(language);
        var temperature = new NumberBox
        {
            Value = Draft["temperature"] is JsonValue value && value.TryGetValue<double>(out var number) ? number : double.NaN,
            Minimum = 0, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1
        }.Localize(NumberBox.HeaderProperty, "TranscriptionTemperature");
        temperature.ValueChanged += (_, args) => Set("temperature", double.IsFinite(args.NewValue) ? JsonValue.Create(args.NewValue) : null);
        form.Children.Add(temperature);
        if (!modern) return;

        var format = Choice("Format", "response_format", ["json", "verbose_json"]);
        var words = new ToggleSwitch
        {
            IsOn = Draft["timestamp_granularities"] is JsonArray values && values.Any(item =>
                item is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text == "word")
        }.Localize(ToggleSwitch.HeaderProperty, "TranscriptionWordTimestamps");
        format.SelectionChanged += (_, _) => { if (format.SelectedIndex == 1) words.IsOn = false; };
        words.Toggled += (_, _) =>
        {
            if (words.IsOn && format.SelectedIndex == 1) format.SelectedIndex = 2;
            Set("timestamp_granularities", words.IsOn ? new JsonArray(JsonValue.Create("word")) : null);
        };
        form.Children.Add(words);
        Choice("Mode", "transcript_mode", ["verbatim", "clean"]);

        ComboBox Choice(string label, string field, string[] choices)
        {
            var input = new ComboBox { ItemsSource = new[] { L.Text("Default") }.Concat(choices).ToArray(),
                SelectedIndex = Array.IndexOf(choices, ReadString(field)) + 1 }.Localize(ComboBox.HeaderProperty, label);
            input.SelectionChanged += (_, _) => Set(field, input.SelectedIndex > 0 ? JsonValue.Create(choices[input.SelectedIndex - 1]) : null);
            form.Children.Add(input);
            return input;
        }
    }

    private string? ReadString(string name) => Draft[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private void Set(string name, JsonNode? value)
    {
        if (value is null) Draft.Remove(name);
        else Draft[name] = value;
    }
}
