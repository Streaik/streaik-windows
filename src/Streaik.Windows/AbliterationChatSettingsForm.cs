using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal sealed class AbliterationChatSettingsForm : IChatProviderForm
{
    public FrameworkElement View { get; }
    public JsonObject Draft { get; }

    public AbliterationChatSettingsForm(ChatProviderFormContext context, bool messages = false)
    {
        Draft = (JsonObject)context.Options.DeepClone();
        var panel = new StackPanel { Spacing = 8 };
        View = panel;
        Add("WebSearch", "web_search");
        if (messages) Add("WebFetch", "web_fetch");

        void Add(string label, string name)
        {
            var type = messages ? $"{name}_2025_03_05" : name;
            bool Matches(JsonNode? node) => node is JsonObject entry && entry["type"] is JsonValue field
                && field.TryGetValue<string>(out var current) && (messages ? current == type
                    : current is "web_search" or "web_search_preview" or "web_search_2025_08_26" or "web_search_preview_2025_03_11");
            var toggle = new ToggleSwitch { IsOn = (Draft["tools"] as JsonArray)?.Any(Matches) == true,
                OnContent = "", OffContent = "", MinWidth = 0 }.Localize(ToggleSwitch.HeaderProperty, label);
            toggle.Toggled += (_, _) =>
            {
                var tools = Draft["tools"] as JsonArray;
                if (toggle.IsOn == (tools?.Any(Matches) == true)) return;
                if (toggle.IsOn)
                {
                    if (tools is null) Draft["tools"] = tools = new();
                    var tool = new JsonObject { ["type"] = type };
                    if (messages) tool["name"] = name;
                    tools.Add(tool);
                }
                else if (tools is not null)
                {
                    for (var i = tools.Count - 1; i >= 0; i--) if (Matches(tools[i])) tools.RemoveAt(i);
                    if (tools.Count == 0) Draft.Remove("tools");
                }
                context.Changed();
            };
            panel.Children.Add(toggle);
        }
    }
}
