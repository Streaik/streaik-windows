using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal sealed class OpenAIAudioChatSettingsForm : IChatProviderForm
{
    private static readonly string[] Voices = ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer", "verse", "marin", "cedar"];
    private readonly StackPanel _view = new() { Spacing = 10 };

    public FrameworkElement View => _view;
    public JsonObject Draft { get; }

    public OpenAIAudioChatSettingsForm(ChatProviderFormContext context)
    {
        Draft = (JsonObject)context.Options.DeepClone();
        NativeField Field(string key) => new(() => Draft[key], value => NativeField.Set(Draft, key, value));
        var modalities = Field("modalities");
        var audio = Field("audio");
        var voice = audio.At("voice");
        var outputFields = new StackPanel { Spacing = 10 };
        var customFields = new StackPanel { Spacing = 10 };
        var chosen = voice.Text;
        var voiceChoices = Voices.Concat(chosen is null ? [] : new[] { chosen }).Distinct()
            .Select(name => (name, name)).Append(("custom", "Custom voice")).ToArray();
        var fields = new ChatProviderFields(_view, edit =>
        {
            edit();
            RefreshVisibility();
            context.Changed();
        });
        fields.Choice("Output", () => modalities.HasMember("audio") ? "audio" : "text", value =>
        {
            var enabled = value == "audio";
            modalities.Write(enabled ? new JsonArray("text", "audio") : new JsonArray("text"));
            audio.Write(enabled ? new JsonObject { ["voice"] = "alloy", ["format"] = "pcm16" } : null);
            fields.Refresh();
        }, [("text", "Text"), ("audio", "Text + Audio")], optional: false);
        _view.Children.Add(outputFields);
        var controls = fields.Into(outputFields);
        controls.Pair(left => left.Choice("Voice", () => voice.Object is not null ? "custom" : voice.Text ?? "alloy", value =>
        {
            voice.Write(value == "custom" ? new JsonObject { ["id"] = "" } : JsonValue.Create(value ?? "alloy"));
        }, voiceChoices, optional: false), right => right.Choice("Format", () => audio.At("format").Text ?? "pcm16",
            _ => { }, [("pcm16", "PCM16")], optional: false));
        outputFields.Children.Add(customFields);
        fields.Into(customFields).Text("Voice ID", voice.At("id"));
        RefreshVisibility();

        void RefreshVisibility()
        {
            outputFields.Visibility = modalities.HasMember("audio") ? Visibility.Visible : Visibility.Collapsed;
            customFields.Visibility = voice.Object is not null ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
