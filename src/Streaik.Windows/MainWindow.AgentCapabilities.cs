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
            var client = _data["mcpClient"] as JsonObject ?? new();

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
                    if (Text(tool["execution"]) != "provider")
                        Toggle(row, "Form", SupportsForm(tool["capabilities"]), value => SetMcpForm(tool, value));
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
            foreach (var (type, title) in new[] { ("date_time", "DateTimeTool"), ("tool_search", "ToolSearch"),
                (ResourceReadSettings.Kind, "ReadResources"), ("resource_search", "ResourceSearch"), ("skill_discovery", "SkillDiscovery") })
            {
                var tool = ToolsOfType(type).FirstOrDefault();
                if (type == ResourceReadSettings.Kind)
                {
                    if (!_edit && tool is null) continue;
                    var readRow = Columns(panel, 4);
                    var selector = new StackPanel { MinWidth = 0 };
                    var enabled = tool?["enabled"] is not JsonValue state || !state.TryGetValue<bool>(out var on) || on;
                    AddColumn(readRow, LabelToggle(L.Text(title), enabled, next => SaveRead(next, Text(tool?["execution"]))), 0);
                    AddColumn(readRow, selector, 1);
                    DrawSelector();
                    continue;

                    void SaveRead(bool next, string execution)
                    {
                        if (next && execution.Length == 0)
                        {
                            if (tool is not null) RemoveTool(tool);
                            tool = null;
                        }
                        else
                        {
                            tool ??= AddTool(type);
                            Set(tool, "enabled", next ? (bool?)null : false);
                            Set(tool, "execution", NonEmpty(execution));
                        }
                        enabled = next;
                        DrawSelector();
                        RefreshConfiguration();
                    }

                    void DrawSelector()
                    {
                        selector.Children.Clear();
                        if (enabled) Choice(selector, "Execution", Text(tool?["execution"]),
                            [("", L.Text("Default")), ("client", L.Text("Client")), ("server", L.Text("Hosted"))], value => SaveRead(true, value));
                    }
                }
                if (!_edit && tool is null) continue;
                var row = Columns(panel, 4);
                var execution = new StackPanel { MinWidth = 0 };
                var model = new StackPanel { MinWidth = 0 };
                var approval = new StackPanel { MinWidth = 0 };
                AddColumn(row, LabelToggle(L.Text(title), tool is not null, value =>
                {
                    if (value) tool ??= AddTool(type);
                    else { foreach (var existing in ToolsOfType(type).ToArray()) RemoveTool(existing); tool = null; }
                    RenderControls();
                    RefreshConfiguration();
                }), 0);
                AddColumn(row, execution, 1);
                AddColumn(row, model, 2);
                AddColumn(row, approval, type == "date_time" ? 2 : 3);
                RenderControls();

                void RenderControls()
                {
                    execution.Children.Clear();
                    model.Children.Clear();
                    execution.Visibility = model.Visibility = approval.Visibility = tool is null ? Visibility.Collapsed : Visibility.Visible;
                    if (tool is null) return;
                    var mode = Text(tool["execution"]);
                    Choice(execution, "Execution", type == "date_time" && mode != "server" ? "client" : mode,
                        type == "date_time" ? [("client", L.Text("Client")), ("server", L.Text("Hosted"))] : ExecutionChoices(), value =>
                    {
                        if (tool is null) return;
                        Set(tool, "execution", NonEmpty(value));
                        if (approval.Children.FirstOrDefault() is ComboBox field) field.IsEnabled = value == "server";
                        RefreshConfiguration();
                    });
                    if (type != "date_time")
                    {
                        var savedModel = Text(tool["model"]);
                        var picker = Choice(model, "Model", savedModel, [("", L.Text("Default")), ..models],
                            value => { if (tool is { } configured) Set(configured, "model", NonEmpty(value)); });
                        // Display an unavailable saved model without offering it as a new selection.
                        if (savedModel.Length > 0 && !models.Any(item => item.Id == savedModel) && picker?.SelectedItem is ComboBoxItem unavailable)
                            unavailable.IsEnabled = false;
                    }
                    if (type != "tool_search")
                    {
                        var saved = Text(tool["require_approval"]);
                        Choice(approval, "RequireApproval", saved is "always" or "never" ? saved : "",
                            [("", L.Text("Default")), ("always", L.Text("Always")), ("never", L.Text("Never"))],
                            value => { if (tool is { } configured && Text(configured["execution"]) == "server") Set(configured, "require_approval", NonEmpty(value)); },
                            enabled: mode == "server");
                    }
                }
            }
            if (!_edit)
            {
                foreach (var tool in ToolItems().Where(tool => Text(tool["type"]) is not ("date_time" or "tool_search" or "resource_search" or ResourceReadSettings.Kind or "skill_discovery" or "mcp" or "skills" or "function" or "read_resource")))
                    Display(panel, "Tools", Text(tool["type"]));
                if (panel.Children.Count == 0) Empty(panel, "NoAgentSettings");
            }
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
            foreach (var (type, label) in new[] { ("date_time", "DateTimeTool"), ("resource_search", "ResourceSearch"), ("skill_discovery", "SkillDiscovery") })
            foreach (var tool in ToolsOfType(type).Where(item => Text(item["execution"]) == "server"))
                ToolOptions(Group(panel, label), tool);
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
            Choice(panel, "DeferredLoading", FlagKey(Flag(tool["defer_loading"] ?? inherit?["defer_loading"])), DefaultFlags(),
                value => Set(ensure?.Invoke() ?? tool, "defer_loading", ParseFlag(value)));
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
