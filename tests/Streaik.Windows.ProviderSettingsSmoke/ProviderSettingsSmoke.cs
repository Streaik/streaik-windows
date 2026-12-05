using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        const string result = "provider-settings-smoke-result.txt";
        var window = new Window { Title = "Streaik provider settings smoke test" };
        try
        {
            var model = new CatalogItem("openai/fixture", "Fixture", null, ["openai"], "language");
            var registration = ChatProviderForms.Find(ChatProviderSettings.ProviderId(model.Id)!);
            Check(registration?.Label == "OpenAI" && ChatProviderForms.Find("unregistered") is null, "Provider registration lookup failed.");
            var changes = 0;
            var options = JsonNode.Parse("""{"future":{"preserve":true}}""")!.AsObject();
            var form = registration!.Create(new(model, options, () => changes++, default,
                new(_ => Task.FromResult<IReadOnlyList<LocalSkill>>([]), null, null)));
            var cards = (StackPanel)form.View;
            string[] headers = ["Reasoning", "Context management", "Prompt caching", "Moderation", "Multi-agent", "Web search", "Image generation",
                "File search", "Tool search", "Programmatic tool calling", "Code interpreter", "Shell", "Apply Patch", "Managed agent session",
                "Managed environment session", "Other"];
            Check(cards.Children.Select(card => card is SettingsExpander e ? e.Header : ((SettingsCard)card).Header).SequenceEqual(headers),
                "Missing or reordered provider cards.");

            var root = new Grid { RequestedTheme = ElementTheme.Light };
            var scroll = new ScrollViewer { Width = 600, Content = form.View, HorizontalScrollMode = ScrollMode.Disabled };
            root.Children.Add(scroll);
            window.Content = root;
            window.Activate();

            Enable("reasoning"); Enable("prompt_cache_options"); Enable("moderation"); Enable("multi_agent");
            Enable("web_search"); Enable("image_generation"); Enable("file_search"); Enable("tool_search");
            Enable("code_interpreter"); Enable("shell"); Enable("agent"); Enable("environment");
            ((ToggleSwitch)cards.Children.OfType<SettingsCard>().Single(card => card.Name == "OpenAI_programmatic_tool_calling").Content).IsOn = true;
            ((ToggleSwitch)cards.Children.OfType<SettingsCard>().Single(card => card.Name == "OpenAI_apply_patch").Content).IsOn = true;
            await Task.Delay(250);

            Check((string?)form.Draft["reasoning"]?["effort"] == "medium" && (string?)form.Draft["prompt_cache_options"]?["ttl"] == "30m"
                && (string?)form.Draft["moderation"]?["policy"]?["input"]?["mode"] == "score" && (int?)form.Draft["multi_agent"]?["max_concurrent_subagents"] == 3,
                "Response defaults do not match the web form.");
            Choose("prompt_cache_options", "Cache lifetime", "12h");
            Choose("image_generation", "Image output format", "gif");
            Field<TextBox>("image_generation", "Frame duration (ms)").Text = "84";
            Field<ToggleSwitch>("image_generation", "Configure SVG generation").IsOn = true;
            Choose("image_generation", "SVG reasoning effort", "max");
            Field<TextBox>("web_search", "Country").Text = "NL";
            Field<ToggleSwitch>("web_search", "Search images").IsOn = true;
            Field<ToggleSwitch>("web_search", "Include image captions").IsOn = true;
            Field<ToggleSwitch>("reasoning", "Include encrypted reasoning").IsOn = false;
            Field<TextBox>("file_search", "File search vector store IDs (one per line)").Text = "vs_fixture";
            Choose("tool_search", "Tool search execution", "client");
            Choose("code_interpreter", "Container network policy", "allowlist");
            Field<TextBox>("code_interpreter", "Allowed container domains").Text = "example.org";
            Choose("agent", "Session response format", "json_schema");
            var schema = Field<TextBox>("agent", "Session response JSON schema");
            schema.Text = "{\"type\":\"object\"}";
            await Task.Delay(100); // WinUI raises TextChanged on its input/layout cycle.
            schema.Text = "[]";
            Choose("environment", "Environment network access", "restricted");
            Field<TextBox>("environment", "Environment blocked domains").Text = "blocked.example";
            Choose("other", "Parallel tool calls", "false");
            await Task.Delay(100);

            JsonObject Tool(string kind) => form.Draft["tools"]!.AsArray().OfType<JsonObject>().Single(tool => (string?)tool["type"] == kind);
            Check((string?)form.Draft["prompt_cache_options"]?["ttl"] == "12h" && (bool?)form.Draft["includeEncryptedReasoning"] == false
                && (bool?)form.Draft["parallel_tool_calls"] == false, "Response fields failed native JSON editing.");
            Check((string?)Tool("web_search")["user_location"]?["type"] == "approximate" && (bool?)Tool("web_search")["image_settings"]?["caption"] == true,
                "Web search edits did not reach their native fields.");
            Check((long?)Tool("image_generation")["frame_duration_ms"] == 84 && (string?)Tool("image_generation")["svg"]?["reasoning"]?["effort"] == "max",
                "Image generation edits did not reach their native fields.");
            Check((string?)Tool("file_search")["vector_store_ids"]?[0] == "vs_fixture", "File search edits did not reach their native fields.");
            Check((string?)Tool("tool_search")["execution"] == "client" && (string?)Tool("code_interpreter")["container"]?["network_policy"]?["allowed_domains"]?[0] == "example.org"
                && (string?)Tool("shell")["allowed_callers"]?[1] == "programmatic" && Tool("apply_patch").Count == 1, "Execution tool edits did not reach their native fields.");
            Check((string?)form.Draft["agent"]?["text"]?["format"]?["schema"]?["type"] == "object"
                && (string?)form.Draft["environment"]?["network"]?["blocked_domains"]?[0] == "blocked.example", "Managed native fields or schema validation failed.");

            var effort = Field<ComboBox>("reasoning", "Reasoning effort");
            var summary = Field<ComboBox>("reasoning", "Reasoning summary");
            await Task.Delay(250);
            Check(effort.ActualWidth > 0 && Grid.GetColumn((StackPanel)summary.Parent) == 1, "Wide native controls did not show in two columns.");
            root.RequestedTheme = ElementTheme.Dark;
            scroll.Width = 340;
            await Task.Delay(250);
            Check(cards.ActualTheme == ElementTheme.Dark && Grid.GetRow((StackPanel)summary.Parent) == 1 && effort.Focus(FocusState.Keyboard),
                "Narrow or dark layout broke the native keyboard-accessible form.");
            Check(options.Count == 1 && changes > 20 && (bool?)form.Draft["future"]?["preserve"] == true, "Draft edits changed the source or discarded unknown fields.");
            File.WriteAllText(result, "All 16 native cards, default and edited JSON, draft isolation, responsive layout and theme checks passed.");
            Environment.Exit(0);

            SettingsExpander Card(string key) => cards.Children.OfType<SettingsExpander>().Single(card => card.Name == "OpenAI_" + key);
            void Enable(string key) { var card = Card(key); ((ToggleSwitch)card.Content).IsOn = true; card.IsExpanded = true; }
            T Field<T>(string key, string name) where T : FrameworkElement => Descendants((Border)Card(key).ItemsHeader).OfType<T>()
                .Single(element => AutomationProperties.GetName(element) == name);
            void Choose(string key, string field, string value)
            {
                var box = Field<ComboBox>(key, field);
                box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => (string)item.Tag == value);
            }
        }
        catch (Exception error)
        {
            File.WriteAllText(result, error.ToString());
            Environment.Exit(1);
        }
    }

    private static IEnumerable<FrameworkElement> Descendants(FrameworkElement element)
    {
        yield return element;
        if (element is Border { Child: FrameworkElement child })
            foreach (var item in Descendants(child)) yield return item;
        if (element is Panel panel)
            foreach (var entry in panel.Children.OfType<FrameworkElement>())
                foreach (var item in Descendants(entry)) yield return item;
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
