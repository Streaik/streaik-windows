using System.Text.Json.Nodes;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        const string result = "provider-settings-smoke-result.txt";
        var formsOnly = Environment.GetCommandLineArgs().Contains("--provider-forms");
        var window = new Window { Title = "Streaik provider settings smoke test" };
        try
        {
            var model = new CatalogItem("openai/fixture", "Fixture", null, ["openai"], "language");
            var registration = ChatProviderForms.Find(model, "/api/chat");
            Check(registration?.Label == "OpenAI" && ChatProviderForms.Find(model, "/v1/messages") is null, "Provider registration lookup failed.");
            var genericModel = new CatalogItem("zerog/fixture", "Generic fixture", null, ["zerog"], "language");
            var generic = ChatProviderForms.Find(genericModel, "/api/chat")!.Create(new(genericModel,
                JsonNode.Parse("""{"future":{"values":[0,false,null]}}""")!.AsObject(), () => { }, default));
            var toggle = ((StackPanel)generic.View).Children.OfType<ComboBox>().Single();
            toggle.SelectedIndex = 2;
            Check(generic is ProviderSchemaEditor && (bool?)generic.Draft["verify_tee"] == false
                && generic.Draft["future"]?["values"]?.ToJsonString() == "[0,false,null]", "Generic schema edit lost the native draft.");
            ProviderFormSchemas.AssertOutput("zerog", "language", genericModel.Id, generic.Draft, "/api/chat");
            CheckGoogleLabels();
            CheckToolBadges();
            var changes = 0;
            var options = JsonNode.Parse("""{"future":{"preserve":true}}""")!.AsObject();
            var form = registration!.Create(new(model, options, () => changes++, default,
                new(_ => Task.FromResult<IReadOnlyList<LocalSkill>>([]), null, null)));
            var cards = (StackPanel)form.View;
            Check(form is OpenAIChatSettingsForm && !cards.Children.OfType<Expander>().Any(expander => expander.Header as string == "Native options"),
                "A custom provider form must not append the generic editor.");
            string[] headers = [L.Text("Reasoning"), "Web search", "Image generation", "Tool search", L.Text("VideoRead"), "Tools by code", "Code interpreter",
                "Shell", "Text editor", "Multi-agent", "File search", "Prompt caching", "Context management", "Moderation",
                "Agent", "Environment", "Clock", "Other"];
            Check(cards.Children.Where(card => card is SettingsExpander or SettingsCard)
                .Select(card => card is SettingsExpander e ? e.Header : ((SettingsCard)card).Header).SequenceEqual(headers),
                "Missing or reordered provider cards.");

            var root = new Grid { RequestedTheme = ElementTheme.Light };
            var scroll = new ScrollViewer { Width = 600, Content = form.View, HorizontalScrollMode = ScrollMode.Disabled };
            root.Children.Add(scroll);
            window.Content = root;
            window.Activate();

            var cache = Card("prompt_cache_options");
            cache.IsExpanded = true;
            await Task.Delay(250);
            var cacheLifetime = Field<ComboBox>("prompt_cache_options", L.Text("Lifetime"));
            Check(cacheLifetime.ActualWidth > 0 && !cacheLifetime.Focus(FocusState.Keyboard)
                && ((ComboBoxItem)cacheLifetime.SelectedItem).Tag is "30m" && cache.Content is ToggleSwitch { IsOn: false, IsEnabled: true }
                && changes == 0 && JsonNode.DeepEquals(form.Draft, options),
                "Expanding disabled OpenAI caching should show its read-only fields without editing the draft.");

            Enable("reasoning"); Enable("prompt_cache_options"); Enable("moderation"); Enable("multi_agent");
            Enable("web_search"); Enable("image_generation"); Enable("file_search"); Enable("tool_search");
            Enable("code_interpreter"); Enable("shell"); Enable("agent"); Enable("environment");
            ((ToggleSwitch)cards.Children.OfType<SettingsCard>().Single(card => card.Name == "OpenAI_programmatic_tool_calling").Content).IsOn = true;
            ((ToggleSwitch)cards.Children.OfType<SettingsCard>().Single(card => card.Name == "OpenAI_apply_patch").Content).IsOn = true;
            await Task.Delay(250);

            Check((string?)form.Draft["reasoning"]?["effort"] == "medium" && (string?)form.Draft["prompt_cache_options"]?["ttl"] == "30m"
                && (string?)form.Draft["moderation"]?["policy"]?["input"]?["mode"] == "score" && (int?)form.Draft["multi_agent"]?["max_concurrent_subagents"] == 3,
                "Response defaults do not match the web form.");
            Choose("prompt_cache_options", L.Text("Lifetime"), "12h");
            Choose("image_generation", "Format", "gif");
            Field<TextBox>("image_generation", "Frame duration (ms)").Text = "84";
            Field<ToggleSwitch>("image_generation", "SVG").IsOn = true;
            Choose("image_generation", "SVG effort", "max");
            Field<TextBox>("web_search", "Country").Text = "NL";
            Field<ToggleSwitch>("web_search", "Search images").IsOn = true;
            Field<ToggleSwitch>("web_search", "Include image captions").IsOn = true;
            Field<ToggleSwitch>("reasoning", "Include encrypted content").IsOn = false;
            Field<TextBox>("file_search", "File search vector store IDs (one per line)").Text = "vs_fixture";
            Choose("tool_search", L.Text("Execution"), "client");
            Choose("code_interpreter", L.Text("NetworkPolicy"), "allowlist");
            Field<TextBox>("code_interpreter", L.Text("AllowedDomains")).Text = "example.org";
            Choose("agent", "Response format", "json_schema");
            var schema = Field<TextBox>("agent", "JSON schema");
            schema.Text = "{\"type\":\"object\"}";
            await Task.Delay(100); // WinUI raises TextChanged on its input/layout cycle.
            schema.Text = "[]";
            Choose("environment", "Network access", "restricted");
            Field<TextBox>("environment", "Blocked domains").Text = "blocked.example";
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
            ProviderFormSchemas.AssertOutput("openai", "language", model.Id, form.Draft, "/api/chat");
            if (formsOnly)
            {
                await CheckAnthropicAsync(root, scroll, formsOnly);
                File.WriteAllText(result, "Edited OpenAI and Anthropic provider drafts match the catalog schemas.");
                Environment.Exit(0);
                return;
            }

            var effort = Field<ComboBox>("reasoning", "Effort");
            var summary = Field<ComboBox>("reasoning", "Summary");
            await Task.Delay(250);
            Check(effort.ActualWidth > 0 && Grid.GetColumn((StackPanel)summary.Parent) == 1, "Wide native controls did not show in two columns.");
            root.RequestedTheme = ElementTheme.Dark;
            scroll.Width = 340;
            await Task.Delay(250);
            Check(cards.ActualTheme == ElementTheme.Dark && Grid.GetRow((StackPanel)summary.Parent) == 1 && effort.Focus(FocusState.Keyboard),
                "Narrow or dark layout broke the native keyboard-accessible form.");
            Check(options.Count == 1 && changes > 20 && (bool?)form.Draft["future"]?["preserve"] == true, "Draft edits changed the source or discarded unknown fields.");
            ((ToggleSwitch)cache.Content).IsOn = false;
            Check(cache.IsExpanded && Field<ComboBox>("prompt_cache_options", L.Text("Lifetime")).SelectedItem is ComboBoxItem { Tag: "30m" }
                && !form.Draft.ContainsKey("prompt_cache_options"), "Turning a card off must keep its preview visible without saving its values.");
            await CheckAnthropicAsync(root, scroll);
            File.WriteAllText(result, "OpenAI and Anthropic provider cards, default and edited JSON, draft isolation, responsive layout and theme checks passed.");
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

    private static void CheckGoogleLabels()
    {
        var model = new CatalogItem("google/gemini-3.8-flash", "Gemini", null, ["google"], "language");
        var registration = ChatProviderForms.Find(model, "/api/chat")!;
        var previousLanguage = L.Language;
        try
        {
            L.Use("nl");
            var input = JsonNode.Parse("""{"generation_config":{"thinking_level":"low","thinking_summaries":"auto"}}""")!.AsObject();
            var form = registration.Create(new(model, input, () => { }, default));
            var fields = Descendants(form.View).OfType<ComboBox>().ToArray();
            Check(form is ProviderSchemaEditor && Descendants(form.View).OfType<TextBlock>().Any(label => label.Text == "Nadenken") &&
                fields.Any(field => Equals(field.Header, "Niveau")) && fields.Any(field => Equals(field.Header, "Samenvatting")) &&
                JsonNode.DeepEquals(input, form.Draft), "Google's localized labels must not alter catalog-driven native values.");
        }
        finally { L.Use(previousLanguage); }
    }

    private static void CheckToolBadges()
    {
        var saved = new Dictionary<string, JsonObject>
        {
            ["openai"] = JsonNode.Parse("""{"tools":[{"type":"image_generation"},{"type":"future_TOOL_20261010","name":"Not the type"}]}""")!.AsObject(),
            ["anthropic"] = JsonNode.Parse("""{"tools":[{"type":"web_fetch_20260318","name":"web_fetch"}]}""")!.AsObject(),
        };
        var previousLanguage = L.Language;
        try
        {
            var openAIModels = new[] { "openai/fixture" };
            var openAI = ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.ApiChat, openAIModels, saved);
            var anthropic = ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.ApiChat, new[] { "anthropic/fixture" }, saved);
            L.Use("en-US");
            Check(openAI.Select(ChatProviderToolLabels.Caption).SequenceEqual(new[] { "Image generation", "future_TOOL_20261010" })
                && anthropic.Select(ChatProviderToolLabels.Caption).Single() == "Web fetch", "Badges must prefer translated types and preserve unknown types verbatim.");
            L.Use("nl");
            Check(openAI.Select(ChatProviderToolLabels.Caption).SequenceEqual(new[] { "Afbeeldingen maken", "future_TOOL_20261010" })
                && anthropic.Select(ChatProviderToolLabels.Caption).Single() == "Web lezen", "Badges must follow the UI locale.");
            var dismissed = ChatProviderSettings.WithoutTool(saved, openAI[0])!;
            Check(ChatProviderSettings.ToolBadges(ChatTarget.Gateway, ChatProtocol.ApiChat, openAIModels, dismissed).Single().NativeType
                == "future_TOOL_20261010", "Dismissing a badge must not remove other tools for the current model.");
        }
        finally { L.Use(previousLanguage); }
    }

    private static async Task CheckAnthropicAsync(Grid root, ScrollViewer scroll, bool formsOnly = false)
    {
        var model = new CatalogItem("anthropic/fixture", "Claude", null, ["anthropic"], "language");
        var registration = ChatProviderForms.Find(model, "/v1/messages");
        Check(registration?.Label == "Anthropic", "Anthropic provider registration failed.");
        var changes = 0;
        IChatProviderForm Create(JsonObject options) => registration!.Create(new(model, options, () => changes++, default));
        var fresh = Create(new());
        Check(fresh.Draft.Count == 0 && changes == 0
            && Descendants(fresh.View).OfType<TextBox>().Single(box => Equals(box.Header, "Maximum output tokens")).Text == "128000",
            "A fresh Anthropic form must show the effective output limit without writing a default override.");

        var source = JsonNode.Parse("""
            {"future":{"preserve":[null,false,0]},"container":"container_fixture",
             "output_config":{"effort":"medium","format":{"type":"json_schema","schema":{"type":"object"}}},
             "tools":[{"type":"future_tool","name":"future","more":{"raw":true}}]}
            """)!.AsObject();
        var untouched = source.DeepClone();
        var form = Create(source);
        var cards = (StackPanel)form.View;
        root.RequestedTheme = ElementTheme.Light;
        scroll.Width = 600;
        scroll.Content = form.View;
        Card("web_fetch").IsExpanded = true;
        Card("headers").IsExpanded = true;
        await Task.Delay(100);
        var headers = new[] { "Cache", "Context compaction", "Thinking", "Output", "Container", "Web search", "Web fetch", "Code execution", "Text editor",
            "Memory", "Advisor", "Tool search (BM25)", "Tool search (regex)", "Context management", "Session budget", "Resumption", "Other", "Headers" };
        Check(cards.Children.OfType<SettingsExpander>().Select(card => card.Header).SequenceEqual(headers), "Anthropic is missing Web form cards.");
        var version = Field<ComboBox>("headers", "Anthropic API version");
        Check(((StackPanel)((Border)Card("headers").ItemsHeader).Child).Children[0] == version
            && version.SelectedItem is ComboBoxItem { Tag: "2026-10-21" }, "Headers must start with the effective API version.");
        var fetchLimit = Field<TextBox>("web_fetch", "Maximum uses");
        Check(fetchLimit.ActualWidth > 0 && fetchLimit.Text == "5" && !fetchLimit.Focus(FocusState.Keyboard)
            && changes == 0 && JsonNode.DeepEquals(form.Draft, source),
            "Expanding disabled Anthropic web fetch should preview its starter configuration without editing the draft.");
        foreach (var key in new[] { "cache_control", "thinking", "output_config", "web_search", "web_fetch", "code_execution", "text_editor",
            "memory", "advisor", "tool_search_tool_bm25", "tool_search_tool_regex", "budget" }) Enable(key);
        await Task.Delay(100);
        Check(!form.Draft.ContainsKey("max_tokens") && !form.Draft.ContainsKey("anthropic-version") && !form.Draft.ContainsKey("budget")
            && (string?)form.Draft["cache_control"]?["type"] == "ephemeral" && (string?)form.Draft["thinking"]?["type"] == "adaptive"
            && (string?)form.Draft["output_config"]?["effort"] == "medium", "Anthropic starter sections did not match Web or an incomplete budget was saved.");
        Check((int?)Tool("web_search")["max_uses"] == 5 && (int?)Tool("web_fetch")["max_uses"] == 5
            && (bool?)Tool("web_fetch")["citations"]?["enabled"] == true && (string?)Tool("advisor")["model"] == "claude-sonnet-5-5" &&
            new[] { "web_search", "web_fetch", "code_execution", "text_editor", "memory", "tool_search_tool_bm25", "tool_search_tool_regex" }
                .All(tool => (string?)Tool(tool)["allowed_callers"]?[0] == "direct"), "Tool activation didn't create Web starter configurations.");
        Check(Field<ToggleSwitch>("headers", "advisor-tool-2026-03-01") is { IsOn: true, IsEnabled: false }, "Advisor beta was not locked on.");

        foreach (var key in new[] { "web_search", "web_fetch", "code_execution", "text_editor", "memory", "tool_search_tool_bm25", "tool_search_tool_regex" })
        {
            var method = Field<DropDownButton>(key, "Method");
            var choices = ((MenuFlyout)method.Flyout).Items.OfType<ToggleMenuFlyoutItem>().ToArray();
            Check(choices.Select(item => item.Tag as string).SequenceEqual(new[] { "direct", "code_execution_20260521", "code_execution_20260120", "code_execution_20250825" }) &&
                choices.Count(item => item.IsChecked) == 1 && choices[0].IsChecked && method.HorizontalAlignment == HorizontalAlignment.Left,
                "Method must stay compact and keep native caller IDs and the default selection.");
            var search = Field<ToggleSwitch>(key, "Search");
            var strict = Field<ToggleSwitch>(key, "Strict");
            search.IsOn = strict.IsOn = true;
            Check((bool?)Tool(key)["defer_loading"] == true && (bool?)Tool(key)["strict"] == true, "Enabled flags must be native booleans.");
            search.IsOn = strict.IsOn = false;
            Check(!Tool(key).ContainsKey("defer_loading") && !Tool(key).ContainsKey("strict"), "Disabled flags must be omitted.");
        }

        Choose("thinking", "Mode", "enabled");
        Check((int?)form.Draft["thinking"]?["budget_tokens"] == 1024, "Enabled thinking did not get its required budget.");
        Choose("thinking", "Display", "updates");
        Choose("thinking", "Block prefix mismatch", "drop_block");
        Choose("thinking", "Mode", "disabled");
        Check(form.Draft["thinking"]?.AsObject().Count == 1, "Changing thinking variants retained incompatible fields.");
        Choose("output_config", "Effort", "xhigh");
        Choose("headers", "Anthropic API version", "2023-06-01");
        Card("container").IsExpanded = true;
        Check(!Descendants((Border)Card("container").ItemsHeader).OfType<TextBox>().Any(box => Equals(box.Header, "Container ID")),
            "A saved container reference must not be editable as a manual ID.");
        Check(!Descendants((Border)Card("output_config").ItemsHeader).OfType<TextBox>().Any(box => Equals(box.Header, "Output format")) &&
            JsonNode.DeepEquals(source["output_config"]?["format"], form.Draft["output_config"]?["format"]),
            "Output format must not be manually editable or overwritten by adjacent fields.");
        Field<ToggleSwitch>("container", "PDF").IsOn = true;
        var custom = Field<TextBox>("container", L.Text("CustomSkillIds"));
        custom.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(250);
        Check(!custom.AcceptsReturn && !Field<Button>("container", L.Text("AddSkill")).IsEnabled, "A custom skill must use a single-line ID entry.");
        Check(custom.Focus(FocusState.Keyboard), "The custom skill ID field must be keyboard accessible.");
        custom.Text = "skill_keep";
        await Task.Delay(100);
        Check(Field<Button>("container", L.Text("AddSkill")).IsEnabled, "A nonempty custom skill ID must enable Add.");
        await Press(L.Text("AddSkill"), "container");
        custom.Text = "skill_keep";
        await Task.Delay(100);
        Check(!Field<Button>("container", L.Text("AddSkill")).IsEnabled, "Adding a duplicate skill must be disabled.");
        custom.Text = "skill_remove";
        await Task.Delay(100);
        await Press(L.Text("AddSkill"), "container");
        await Press(L.Text("RemoveCustomSkill", "skill_remove"), "container");
        var skills = form.Draft["container"]?["skills"]?.AsArray();
        Check(skills is { Count: 2 } && (string?)skills[0]?["skill_id"] == "pdf" && (string?)skills[1]?["skill_id"] == "skill_keep",
            "Editing custom skill IDs must preserve other entries and their order.");
        Check(Grid.GetColumn(Field<ToggleSwitch>("container", "PDF")) == 3, "Built-in skills did not share a row at wide widths.");
        scroll.Width = 340;
        await Task.Delay(250);
        Check(Grid.GetRow(Field<ToggleSwitch>("container", "PDF")) == 1, "Built-in skills did not wrap into two rows.");
        scroll.Width = 600;
        Check((string?)form.Draft["output_config"]?["effort"] == "xhigh" && (string?)form.Draft["anthropic-version"] == "2023-06-01",
            "The edited effort or API version was not recorded.");
        Check((string?)form.Draft["container"]?["id"] == "container_fixture" && (string?)form.Draft["container"]?["skills"]?[0]?["version"] == "latest",
            "Editing the container did not preserve its ID and write native skills.");
        ProviderFormSchemas.AssertOutput("anthropic", "language", model.Id, form.Draft, "/api/chat");
        if (formsOnly) return;

        Field<TextBox>("output_config", "Task budget").Text = "5000";
        Field<TextBox>("budget", "Maximum list cost (USD)").Text = "1.25";
        Choose("web_fetch", "Citations", "false");
        Choose("web_fetch", "Use cache", "true");
        Choose("web_fetch", "Response inclusion", "excluded");
        var allowedDomains = Field<TextBox>("web_fetch", "Allowed domains");
        allowedDomains.Text = "example.com\r\nexample.org";
        Field<TextBox>("text_editor", "Maximum characters").Text = "123";
        Field<TextBox>("text_editor", "Input examples").Text = "[{\"command\":\"view\"}]";
        await Task.Delay(100);
        Check(Tool("web_fetch")["allowed_domains"]?.AsArray().Count == 2,
            $"A multivalue Anthropic list was not split correctly. Input: {System.Text.Json.JsonSerializer.Serialize(allowedDomains.Text)}. Tool: {Tool("web_fetch").ToJsonString()}");
        Field<TextBox>("web_fetch", "Blocked domains").Text = "blocked.example";
        await Task.Delay(100);
        Check(Tool("web_fetch")["allowed_domains"] is null && Field<TextBox>("web_fetch", "Allowed domains").Text == "", "Domain lists must be mutually exclusive.");
        Choose("web_fetch", "Version", "web_fetch_20250910");
        Choose("text_editor", "Version", "text_editor_20250124");
        Check((bool?)Tool("web_fetch")["citations"]?["enabled"] == false && Tool("web_fetch")["use_cache"] is null && Tool("web_fetch")["response_inclusion"] is null
            && (string?)Tool("text_editor")["name"] == "str_replace_editor" && Tool("text_editor")["max_characters"] is null
            && (string?)Tool("text_editor")["input_examples"]?[0]?["command"] == "view", "Tool version and conditional edits are not native.");
        Check((string?)form.Draft["output_config"]?["effort"] == "xhigh" && (long?)form.Draft["output_config"]?["task_budget"]?["total"] == 5000
            && (string?)form.Draft["output_config"]?["format"]?["type"] == "json_schema" && (string?)form.Draft["budget"]?["max_list_cost"]?["amount"] == "125"
            && (string?)form.Draft["container"]?["id"] == "container_fixture" && (string?)form.Draft["container"]?["skills"]?[0]?["version"] == "latest",
            "Nested JSON, USD minor units, or native container values were not preserved.");

        Choose("headers", "Anthropic API version", "2026-10-21");
        Check(!form.Draft.ContainsKey("anthropic-version"), "Selecting the effective API version default must clear the override.");
        Field<ToggleSwitch>("headers", "compact-2026-09-04").IsOn = true;
        Check((string?)form.Draft["compaction"]?["type"] == "summarize", "The explicit compaction beta should enable compaction.");
        Card("context_management").IsExpanded = true;
        await Press("Add context edit");
        Choose("context_management", "Edit type", "clear_thinking_20251015");
        Choose("context_management", "Keep", "all_literal");
        await Press("Add context edit");
        var edits = form.Draft["context_management"]!["edits"]!.AsArray();
        Check(edits.Count == 2 && (string?)edits[0]?["keep"] == "all" && (int?)edits[1]?["trigger"]?["value"] == 10000
            && form.Draft["compaction"] is null && form.Draft["anthropic-beta"] is null
            && Field<ToggleSwitch>("headers", "context-management-2025-06-27") is { IsOn: true, IsEnabled: false },
            "Context edit variants, starter limits, and compaction exclusivity did not match the native form.");
        await Press("Move context edit 2 up");
        Check((string?)edits[0]?["type"] == "clear_tool_uses_20250919", "Context edits did not reorder.");
        await Press("Remove context edit 1");
        await Press("Remove context edit 1");
        Check(form.Draft["context_management"] is null && Field<ToggleSwitch>("headers", "context-management-2025-06-27") is { IsOn: false, IsEnabled: true },
            "Removing the final context edit did not remove its required beta.");

        var reopened = Create(form.Draft);
        Check(JsonNode.DeepEquals(source, untouched) && JsonNode.DeepEquals(form.Draft, reopened.Draft)
            && JsonNode.DeepEquals(source["future"], form.Draft["future"]) && JsonNode.DeepEquals(source["tools"]?[0], form.Draft["tools"]?[0])
            && Create(new()).Draft.Count == 0 && changes > 20, "Editing, reopening, or resetting Anthropic settings corrupted the draft.");

        SettingsExpander Card(string key) => cards.Children.OfType<SettingsExpander>().Single(card => card.Name == "Anthropic_" + key);
        void Enable(string key) { var card = Card(key); ((ToggleSwitch)card.Content).IsOn = true; card.IsExpanded = true; }
        T Field<T>(string key, string name) where T : FrameworkElement => Descendants((Border)Card(key).ItemsHeader).OfType<T>()
            .Single(element => AutomationProperties.GetName(element) == name);
        void Choose(string key, string name, string value)
        {
            var box = Field<ComboBox>(key, name);
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, value));
        }
        JsonObject Tool(string name) => form.Draft["tools"]!.AsArray().OfType<JsonObject>().Single(tool => ((string?)tool["type"])!.StartsWith(name + "_", StringComparison.Ordinal));

        async Task Press(string name, string card = "context_management")
        {
            var button = Descendants((Border)Card(card).ItemsHeader).OfType<Button>()
                .Single(control => Equals(control.Content, name) || AutomationProperties.GetName(control) == name);
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            await Task.Delay(100);
        }
    }

    private static IEnumerable<FrameworkElement> Descendants(FrameworkElement element)
    {
        yield return element;
        if (element is Border { Child: FrameworkElement child })
            foreach (var item in Descendants(child)) yield return item;
        if (element is ContentControl { Content: FrameworkElement content })
            foreach (var item in Descendants(content)) yield return item;
        if (element is Panel panel)
            foreach (var entry in panel.Children.OfType<FrameworkElement>())
                foreach (var item in Descendants(entry)) yield return item;
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
