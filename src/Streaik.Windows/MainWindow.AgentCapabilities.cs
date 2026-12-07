using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed partial class AgentForm
    {
        private readonly List<NavigationViewItem> _providerTabs = [];
        private bool _attachingSkill;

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
            var capabilities = Group(panel, "Capabilities");
            var client = _data["mcpClient"] as JsonObject ?? new();
            var cap = client["capabilities"] as JsonObject ?? new();
            var elicitation = cap["elicitation"] as JsonObject ?? new();
            var formSetting = elicitation["form"] as JsonObject ?? new();
            var enabled = cap["elicitation"] is JsonObject;
            var modes = new StackPanel { Spacing = 4 };
            Toggle(capabilities, "Elicitation", enabled, value =>
            {
                Set(cap, "elicitation", value ? elicitation : null);
                SetChild(client, "capabilities", cap);
                SetChild(_data, "mcpClient", client);
                modes.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            });
            Toggle(modes, "Form", elicitation["form"] is JsonObject, value => Set(elicitation, "form", value ? formSetting : null));
            Toggle(modes, "URL", elicitation["url"] is JsonObject, change: null);
            modes.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            capabilities.Children.Add(modes);
            var policy = client["policy"] as JsonObject ?? new();
            var policyPanel = Group(panel, "Policy");
            foreach (var (key, label) in new[] { ("openWorldHint", "OpenWorld"), ("destructiveHint", "Destructive"),
                ("readOnlyHint", "ReadOnly"), ("idempotentHint", "Idempotent") })
            {
                var initial = Flag(policy[key]);
                Choice(policyPanel, label, FlagKey(initial), DefaultFlags(), value =>
                {
                    Set(policy, key, ParseFlag(value));
                    SetChild(client, "policy", policy);
                    SetChild(_data, "mcpClient", client);
                });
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

        private void BuildSkills(StackPanel panel)
        {
            var saved = Group(panel, "AttachedSkills");
            var rows = new StackPanel { Spacing = 8 };
            var tool = ToolsOfType("skills").FirstOrDefault();
            JsonObject EnsureTool() => tool ??= AddTool("skills");
            Choice(saved, "Execution", Text(tool?["execution"]), ExecutionChoices(), value => Set(EnsureTool(), "execution", NonEmpty(value)));
            saved.Children.Add(rows);
            Refresh();
            if (!_edit) return;
            var local = Group(panel, "Local");
            var central = Group(panel, "Central");
            var profile = _window._edition.Profile;
            var gateway = _window._edition.Gateway;
            var localRows = new StackPanel { Spacing = 6 };
            var centralRows = new StackPanel { Spacing = 6 };
            local.Children.Add(localRows);
            central.Children.Add(centralRows);
            IReadOnlyList<LocalSkill>? localSkills = null;
            ActionButton(local, "BrowseLocalSkills", async () =>
            {
                try
                {
                    localSkills ??= profile is null ? _window._guestSkills : await Task.Run(() => _window._state.ReadSkills(profile), _token);
                    if (!Current()) return;
                    localRows.Children.Clear();
                    var choices = localSkills.ToDictionary(skill => skill.Id.ToString("N"));
                    if (choices.Count == 0) { Empty(localRows, "NoLocalSkills"); return; }
                    Choice(localRows, "ChooseSkill", "", [("", L.Text("ChooseSkill")), ..choices.Select(pair => (pair.Key, pair.Value.Current.Draft.Name))], key =>
                    {
                        if (choices.TryGetValue(key, out var skill)) AddLocalSkill(skill);
                    });
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                { if (Current()) Error(Problem(error)); }
            });

            if (gateway is null) { Empty(central, "AgentSkillsRequireGateway"); return; }
            var available = new Dictionary<string, CentralSkill>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            Button? browse = null;
            browse = ActionButton(central, "BrowseCentralSkills", async () =>
            {
                browse!.IsEnabled = false;
                try
                {
                    var page = await gateway.ListSkillsAsync(cursor, _token);
                    if (!Current() || gateway != _window._edition.Gateway) return;
                    foreach (var item in page.Skills)
                        if (OpenAIShellSkills.TryCentralId(item.Id, out _, out _)) available[item.Id] = item;
                    centralRows.Children.Clear();
                    if (available.Count == 0) Empty(centralRows, "NoAgentSettings");
                    else Choice(centralRows, "ChooseSkill", "", [("", L.Text("ChooseSkill")), ..available.Select(pair => (pair.Key, pair.Value.Name))], id =>
                    {
                        if (available.ContainsKey(id) && !SkillsList().Any(entry => Text(entry["skill_id"]) == id))
                        {
                            Append(new() { ["type"] = "skill_reference", ["skill_id"] = id, ["version"] = "latest" });
                            Refresh();
                        }
                    });
                    cursor = page.NextCursor;
                    browse.Content = L.Text("LoadMore");
                    browse.Visibility = cursor is not null && cursors.Add(cursor) ? Visibility.Visible : Visibility.Collapsed;
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or HttpRequestException or JsonException or OperationCanceledException)
                { if (Current()) Error(Problem(error)); }
                finally { if (Current()) browse.IsEnabled = true; }
            });

            bool Current() => !_token.IsCancellationRequested && !_window._closed && _window._edition.Profile == profile;

            async void AddLocalSkill(LocalSkill localSkill)
            {
                var skill = localSkill.Current.Draft;
                if (_attachingSkill || SkillsList().Any(entry => Text(entry["name"]) == skill.Name)) return;
                _attachingSkill = true;
                Status(L.Text("AttachingAgentSkill"));
                try
                {
                    var item = await Task.Run(() => OpenAIShellSkills.InlineLocalAsync(skill, _token), _token);
                    if (!Current()) return;
                    Append(item);
                    Refresh();
                    Status("");
                }
                catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
                catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException)
                { if (Current()) Error(Problem(error)); }
                finally { _attachingSkill = false; }
            }

            IEnumerable<JsonObject> SkillsList() => (tool?["skills"] as JsonArray)?.OfType<JsonObject>() ?? [];

            void Append(JsonObject item)
            {
                var target = EnsureTool();
                if (target["skills"] is not JsonArray items) target["skills"] = items = new();
                items.Add(item);
            }

            void Refresh()
            {
                rows.Children.Clear();
                foreach (var entry in SkillsList())
                {
                    var type = Text(entry["type"]);
                    var name = NonEmpty(Text(entry["name"])) ?? NonEmpty(Text(entry["skill_id"])) ?? type;
                    var row = Group(rows, name, raw: true);
                    Display(row, "Description", Text(entry["description"]));
                    if (type == "skill_reference")
                    {
                        Choice(row, "Version", Text(entry["version"]), [("", L.Text("Default")), ("latest", L.Text("Latest"))],
                            value => Set(entry, "version", NonEmpty(value)));
                    }
                    else Display(row, "Attachment", type == "inline" ? L.Text("Inline") : type);
                    if (_edit) ActionButton(row, "Remove", () => { (entry.Parent as JsonArray)?.Remove(entry); Refresh(); });
                }
                if (rows.Children.Count == 0) Empty(rows, "NoAgentSkills");
            }
        }

        private void BuildTools(StackPanel panel)
        {
            foreach (var (type, title) in new[] { ("tool_search", "ToolSearch"), ("resource_search", "ResourceSearch") })
            {
                var tool = ToolsOfType(type).FirstOrDefault();
                var group = Group(panel, title);
                var controls = new StackPanel { Spacing = 8 };
                Toggle(group, "Enabled", tool is not null, value =>
                {
                    if (value) tool ??= AddTool(type);
                    else { foreach (var existing in ToolsOfType(type).ToArray()) RemoveTool(existing); tool = null; }
                    RenderControls();
                });
                group.Children.Add(controls);
                RenderControls();

                void RenderControls()
                {
                    controls.Children.Clear();
                    if (tool is { } configured) Choice(controls, "Execution", Text(configured["execution"]), ExecutionChoices(),
                        value => Set(configured, "execution", NonEmpty(value)));
                }
            }
            if (!_edit)
                foreach (var tool in ToolItems().Where(tool => Text(tool["type"]) is not ("tool_search" or "resource_search" or "mcp" or "skills" or "function" or "read_resource")))
                    Display(panel, "Tools", Text(tool["type"]));
            else Empty(panel, "AgentToolRuntimeHint");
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

        private static bool? Flag(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag) ? flag : null;
        private static string FlagKey(bool? flag) => flag is null ? "" : flag.Value ? "yes" : "no";
        private static JsonNode? ParseFlag(string value) => value.Length == 0 ? null : JsonValue.Create(value == "yes");
        private static (string, string)[] DefaultFlags() => [("", L.Text("Default")), ("yes", L.Text("On")), ("no", L.Text("Off"))];
        private static (string, string)[] ExecutionChoices() => [("", L.Text("Default")), ("server", L.Text("Hosted")), ("client", L.Text("Client"))];
    }
}
