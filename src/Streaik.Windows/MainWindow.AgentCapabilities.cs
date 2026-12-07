using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed partial class AgentForm
    {
        private readonly List<NavigationViewItem> _providerTabs = [];

        private IEnumerable<JsonObject> ToolItems() => (_data["tools"] as JsonArray)?.OfType<JsonObject>() ?? [];
        private IEnumerable<JsonObject> ToolsOfType(string type) => ToolItems().Where(tool => Text(tool["type"]) == type);

        private JsonObject AddTool(string type)
        {
            if (_data["tools"] is not JsonArray tools) _data["tools"] = tools = new();
            var tool = new JsonObject { ["type"] = type };
            tools.Add(tool);
            return tool;
        }

        private static void RemoveTool(JsonObject tool) => (tool.Parent as JsonArray)?.Remove(tool);

        private void BuildModelContext(StackPanel panel)
        {
            var elicitationPanel = Group(panel, "Elicitation");
            var client = _data["mcpClient"] as JsonObject ?? new();
            var cap = client["capabilities"] as JsonObject ?? new();
            var elicitation = cap["elicitation"] as JsonObject ?? new();
            var formSetting = elicitation["form"] as JsonObject ?? new();
            var modes = Columns(elicitationPanel, 2);
            AddColumn(modes, LabelToggle(L.Text("Form"), elicitation["form"] is JsonObject, value =>
            {
                Set(elicitation, "form", value ? formSetting : null);
                SetChild(cap, "elicitation", elicitation);
                SetChild(client, "capabilities", cap);
                SetChild(_data, "mcpClient", client);
            }), 0);
            AddColumn(modes, LabelToggle(L.Text("URL"), elicitation["url"] is JsonObject, change: null), 1);
            if (_edit) _commit.Add(() => PruneEmptyElicitation(_data));

            var policy = client["policy"] as JsonObject ?? new();
            var policyPanel = Group(panel, "Policy");
            Grid? row = null;
            var index = 0;
            foreach (var (key, label) in new[] { ("openWorldHint", "OpenWorld"), ("destructiveHint", "Destructive"),
                ("readOnlyHint", "ReadOnly"), ("idempotentHint", "Idempotent") })
            {
                if (index % 2 == 0) row = Columns(policyPanel, 2);
                AddColumn(row!, LabelToggle(L.Text(label), Flag(policy[key]) == true, value =>
                {
                    policy[key] = value;
                    SetChild(client, "policy", policy);
                    SetChild(_data, "mcpClient", client);
                }), index++ % 2);
            }

            var servers = Group(panel, "Servers");
            var rows = new StackPanel { Spacing = 10 };
            var originalUrls = ToolsOfType("mcp").ToDictionary(tool => tool, tool => Text(tool["server_url"]));
            if (_edit) _validation.Add((ModelContext, () => ToolsOfType("mcp").Any(tool =>
                (!originalUrls.TryGetValue(tool, out var original) || Text(tool["server_url"]) != original)
                && AgentEndpoint(Text(tool["server_url"])) is null) ? L.Text("AgentServerInvalid") : null));
            servers.Children.Add(rows);
            RenderServers();
            if (!_edit) return;
            var labelBox = Input("ServerName", "", 1);
            var address = Input("ServerURL", "", 1);
            servers.Children.Add(labelBox);
            servers.Children.Add(address);
            ActionButton(servers, "AddServer", () =>
            {
                var label = labelBox.Text.Trim();
                var url = address.Text.Trim();
                if (label.Length == 0 || AgentEndpoint(url) is null) { Error(L.Text("AgentServerInvalid")); return; }
                if (ToolsOfType("mcp").Any(tool => Text(tool["server_label"]).Equals(label, StringComparison.OrdinalIgnoreCase)))
                { Error(L.Text("AgentServerNameTaken")); return; }
                var tool = AddTool("mcp");
                tool["server_label"] = label;
                tool["server_url"] = url;
                labelBox.Text = address.Text = "";
                Status("");
                RenderServers();
                RefreshConfiguration();
            });

            void RenderServers()
            {
                rows.Children.Clear();
                foreach (var tool in ToolsOfType("mcp"))
                {
                    var row = Group(rows, NonEmpty(Text(tool["server_label"])) ?? L.Text("Server"), raw: true);
                    // Endpoints and credential rows are not fetched or sent anywhere by the editor.
                    if (_edit) StringField(row, "ServerURL", tool, "server_url", trim: true);
                    else if (AgentEndpoint(Text(tool["server_url"])) is { } url) Display(row, "ServerURL", url.GetLeftPart(UriPartial.Path));
                    StringField(row, "Description", tool, "server_description");
                    ToolOptions(row, tool);
                    Toggle(row, "Namespace", Flag(tool["namespace"]) == true, value => Set(tool, "namespace", value ? true : null));
                    var options = tool["allowed_tools"] as JsonObject;
                    var allowed = Strings(options?["tool_names"] ?? tool["allowed_tools"]);
                    StringList(row, "AllowedTools", allowed, names =>
                    {
                        SetAllowedTools(tool, names.Length > 0 ? ArrayOf(names) : null, Flag((tool["allowed_tools"] as JsonObject)?["read_only"]));
                        RefreshConfiguration();
                    });
                    Toggle(row, "ReadOnly", Flag(options?["read_only"]) == true, value =>
                        SetAllowedTools(tool, ((tool["allowed_tools"] as JsonObject)?["tool_names"] ?? tool["allowed_tools"] as JsonArray)?.DeepClone(), value ? true : null));
                    if (_edit) ActionButton(row, "Remove", () => { RemoveTool(tool); RenderServers(); RefreshConfiguration(); });
                }
                if (rows.Children.Count == 0) Empty(rows, "NoAgentServers");
            }
        }

        private static Uri? AgentEndpoint(string url) => McpCatalog.Endpoint(url) is { } endpoint && endpoint.UserInfo.Length == 0 ? endpoint : null;

        private static void SetAllowedTools(JsonObject server, JsonNode? names, bool? readOnly)
        {
            var filter = server["allowed_tools"] as JsonObject ?? new();
            Set(filter, "read_only", readOnly);
            Set(filter, "tool_names", names?.DeepClone());
            if (filter.ContainsKey("read_only") || filter.Any(pair => pair.Key != "tool_names"))
            { if (filter.Parent is null) server["allowed_tools"] = filter; }
            else Set(server, "allowed_tools", names);
        }

        private void BuildTools(StackPanel panel)
        {
            var models = _catalog.Where(model => model.Type == "decision").DistinctBy(model => model.Id)
                .Select(model => (model.Id, ModelName(model))).ToArray();
            foreach (var (type, title) in new[] { ("date_time", "DateTimeTool"), ("tool_search", "ToolSearch"), ("resource_search", "ResourceSearch") })
            {
                var tool = ToolsOfType(type).FirstOrDefault();
                var row = Columns(panel, 3);
                var execution = new StackPanel { MinWidth = 0 };
                var model = new StackPanel { MinWidth = 0 };
                AddColumn(row, LabelToggle(L.Text(title), tool is not null, value =>
                {
                    if (value) tool ??= AddTool(type);
                    else { foreach (var existing in ToolsOfType(type).ToArray()) RemoveTool(existing); tool = null; }
                    RenderControls();
                }), 0);
                AddColumn(row, execution, 1);
                AddColumn(row, model, 2);
                RenderControls();

                void RenderControls()
                {
                    execution.Children.Clear();
                    model.Children.Clear();
                    if (type == "date_time")
                    {
                        if (tool is { } clock)
                            Choice(execution, "Execution", Text(clock["execution"]) == "server" ? "server" : "client",
                                [("client", L.Text("Client")), ("server", L.Text("Hosted"))], value => Set(clock, "execution", value));
                        return;
                    }
                    if (!_edit && tool is null) return;
                    Choice(execution, "Execution", Text(tool?["execution"]), ExecutionChoices(),
                        value => { if (tool is { } configured) Set(configured, "execution", NonEmpty(value)); }, enabled: tool is not null);
                    var savedModel = Text(tool?["model"]);
                    var picker = Choice(model, "Model", savedModel, [("", L.Text("Default")), ..models],
                        value => { if (tool is { } configured) Set(configured, "model", NonEmpty(value)); }, enabled: tool is not null);
                    // Display a saved model missing from the decision catalog, but only offer decision models for new selections.
                    if (savedModel.Length > 0 && !models.Any(item => item.Id == savedModel) && picker?.SelectedItem is ComboBoxItem unavailable)
                        unavailable.IsEnabled = false;
                }
            }
            if (!_edit)
                foreach (var tool in ToolItems().Where(tool => Text(tool["type"]) is not ("date_time" or "tool_search" or "resource_search" or "mcp" or "skills" or "function" or "read_resource")))
                    Display(panel, "Tools", Text(tool["type"]));
        }

        private void RefreshConfiguration() => BuildConfiguration(_sections[Configuration]);

        private void BuildConfiguration(StackPanel panel)
        {
            panel.Children.Clear();
            var rows = new Dictionary<string, (JsonObject? Tool, JsonObject? Server)>(StringComparer.Ordinal);
            foreach (var server in ToolsOfType("mcp"))
            foreach (var name in Strings((server["allowed_tools"] as JsonObject)?["tool_names"] ?? server["allowed_tools"]))
                rows.TryAdd(name, (null, server));
            foreach (var tool in ToolsOfType("function"))
            {
                var name = Text(tool["name"]);
                if (name.Length > 0) rows[name] = (tool, rows.GetValueOrDefault(name).Server);
            }
            foreach (var (name, (existing, server)) in rows)
            {
                var tool = existing;
                var row = Group(panel, name, raw: true);
                if (server is not null) Display(row, "Server", Text(server["server_label"]));
                ToolOptions(row, tool ?? new(), () =>
                {
                    if (tool is null)
                    {
                        tool = AddTool("function");
                        tool["name"] = name;
                    }
                    return tool;
                }, server);
            }
            foreach (var tool in ToolsOfType("read_resource")) ToolOptions(Group(panel, "ReadResource"), tool);
            if (panel.Children.Count == 0) Empty(panel, "NoAgentToolConfiguration");
        }

        private void ToolOptions(StackPanel panel, JsonObject tool, Func<JsonObject>? ensure = null, JsonObject? inherit = null)
        {
            var callers = Strings(tool["allowed_callers"] ?? inherit?["allowed_callers"]);
            var method = callers.Where(value => value is "direct" or "programmatic").Order().ToArray();
            var mode = method.Length == 0 ? (tool["allowed_callers"] is JsonArray ? "none" : "") : method.Length == 2 ? "both" : method[0];
            Choice(panel, "Method", mode, [("", L.Text("Default")), ("both", L.Text("Both")), ("direct", L.Text("Direct")),
                ("programmatic", L.Text("Programmatic")), ("none", L.Text("None"))], value =>
            {
                var selected = value switch { "both" => new[] { "direct", "programmatic" }, "none" or "" => [], _ => [value] };
                var next = callers.Where(caller => caller is not ("direct" or "programmatic")).Concat(selected).ToArray();
                Set(ensure?.Invoke() ?? tool, "allowed_callers", value.Length > 0 || next.Length > 0 ? ArrayOf(next) : null);
            });
            Choice(panel, "ToolSearch", FlagKey(Flag(tool["defer_loading"] ?? inherit?["defer_loading"])), DefaultFlags(),
                value => Set(ensure?.Invoke() ?? tool, "defer_loading", ParseFlag(value)));
        }

        private void RefreshProviders()
        {
            var selected = _tabs.SelectedItem as NavigationViewItem;
            var previousProvider = selected is not null && _providerTabs.Contains(selected) ? selected.Content as string : null;
            if (previousProvider is not null) _tabs.SelectedItem = _tabs.MenuItems[0];
            foreach (var tab in _providerTabs) _tabs.MenuItems.Remove(tab);
            _providerTabs.Clear();
            foreach (var group in Models(_data).Where(model => Text(model["type"]) is "" or "language")
                .Select(model => (Model: model, Provider: ChatProviderSettings.ProviderId(Text(model["id"]))))
                .Where(item => item.Provider is not null).GroupBy(item => item.Provider!, StringComparer.Ordinal))
            {
                var registration = ChatProviderForms.Find(group.Key);
                if (registration is null && !group.Any(item => item.Model["providerMetadata"] is JsonObject { Count: > 0 })) continue;
                var label = registration?.Label ?? ProviderDirectory.Find(group.Key)?.Name ?? group.Key;
                var panel = new StackPanel { Spacing = 10 };
                foreach (var (model, _) in group)
                {
                    var id = Text(model["id"]);
                    var catalog = _catalog.FirstOrDefault(item => item.Type == "language" && item.Id == id)
                        ?? new CatalogItem(id, id, null, [group.Key], "language");
                    var options = model["providerMetadata"] as JsonObject;
                    var section = Group(panel, ModelName(catalog), raw: true);
                    if (registration is null || !_edit)
                    {
                        if (options is not { Count: > 0 }) Empty(section, "NoAgentSettings");
                        else Display(section, "Configuration", string.Join(" · ", options.Select(pair => pair.Key)));
                        continue;
                    }
                    IChatProviderForm? form = null;
                    form = registration.Create(new(catalog, options is null ? new() : (JsonObject)options.DeepClone(), () =>
                    {
                        if (form is null) return;
                        Set(model, "providerMetadata", form.Draft.Count == 0 ? null : form.Draft.DeepClone());
                    }, _token, AllowTransientSecrets: false));
                    section.Children.Add(form.View);
                }
                AddSection(_tabs, label, SettingsScroll(panel));
                var tab = (NavigationViewItem)_tabs.MenuItems[^1];
                _providerTabs.Add(tab);
                if (label == previousProvider) _tabs.SelectedItem = tab;
            }
        }

        private void Toggle(StackPanel panel, string label, bool value, Action<bool>? change)
        {
            if (!_edit) { Display(panel, label, L.Text(value ? "On" : "Off")); return; }
            var toggle = new ToggleSwitch { Header = L.Text(label), IsOn = value, IsEnabled = change is not null };
            if (change is not null) toggle.Toggled += (_, _) => change(toggle.IsOn);
            panel.Children.Add(toggle);
        }

        private ToggleSwitch LabelToggle(string label, bool value, Action<bool>? change, bool showHeader = true)
        {
            var toggle = new ToggleSwitch { Header = showHeader ? label : null, OnContent = null, OffContent = null,
                MinWidth = 0, IsOn = value, IsEnabled = _edit && change is not null, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(toggle, label);
            if (_edit && change is not null) toggle.Toggled += (_, _) => change(toggle.IsOn);
            return toggle;
        }

        private static Grid Columns(StackPanel panel, int count)
        {
            var row = new Grid { ColumnSpacing = 12 };
            for (var index = 0; index < count; index++) row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            panel.Children.Add(row);
            return row;
        }

        private static void AddColumn(Grid row, FrameworkElement element, int index)
        {
            Grid.SetColumn(element, index);
            row.Children.Add(element);
        }

        private static bool? Flag(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag) ? flag : null;
        private static string FlagKey(bool? flag) => flag is null ? "" : flag.Value ? "yes" : "no";
        private static JsonNode? ParseFlag(string value) => value.Length == 0 ? null : JsonValue.Create(value == "yes");
        private static (string, string)[] DefaultFlags() => [("", L.Text("Default")), ("yes", L.Text("On")), ("no", L.Text("Off"))];
        private static (string, string)[] ExecutionChoices() => [("", L.Text("Default")), ("server", L.Text("Hosted")), ("client", L.Text("Client"))];
    }
}
