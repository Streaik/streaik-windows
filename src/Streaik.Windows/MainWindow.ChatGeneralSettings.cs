using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Streaik.Client;
using Windows.System;
using static Streaik.Client.AgentFields;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private (StackPanel Panel, Action Refresh) BuildGeneralChatSettings(CancellationToken token)
    {
        var structure = new ComboBox();
        structure.Localize(ComboBox.HeaderProperty, "ChatStructure");
        structure.Localize(AutomationProperties.NameProperty, "ChatStructure");
        structure.Items.Add(new ComboBoxItem().Localize(ContentControl.ContentProperty, "Default"));
        structure.SelectedIndex = 0;
        var effort = ChatEffortPicker();
        effort.Localize(ComboBox.HeaderProperty, "ChatEffort");
        effort.Localize(AutomationProperties.NameProperty, "ChatEffort");
        var fields = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { structure, effort } };
        var card = HostedChatToolCard(new StackPanel { Spacing = 8,
            Children = { HostedChatToolTitle(L.Text("ChatArtificialIntelligence")), fields } });
        var (save, refreshSave) = BuildChatConfigurationSave(token);
        var panel = new StackPanel { Spacing = 8, Children = { card, save } };
        if (CanScheduleDraft) panel.Children.Insert(1, BuildScheduleCard());
        Refresh();
        return (panel, Refresh);

        void Refresh()
        {
            SyncChatEffort(effort);
            structure.IsEnabled = effort.IsEnabled = CanEditChatAttachments;
            refreshSave();
        }
    }

    private (Border Card, Action Refresh) BuildChatConfigurationSave(CancellationToken token)
    {
        var profile = _edition.Profile;
        var chat = _conversation.Id;
        var route = ActiveChatRoute;
        var agentKey = _agentMode ? _selectedAgentKey : null;
        var isAgent = _agentMode;
        var kind = new ComboBox();
        kind.Localize(AutomationProperties.NameProperty, "ChatSaveAs");
        var plugin = new ComboBoxItem().Localize(ContentControl.ContentProperty, "Plugin");
        var agent = new ComboBoxItem().Localize(ContentControl.ContentProperty, "Agent");
        var name = new TextBox { MaxLength = 256 }.Localize(TextBox.PlaceholderTextProperty, "ChatSaveName");
        name.Localize(AutomationProperties.NameProperty, "Name");
        var save = new Button { Style = (Style)Application.Current.Resources["AccentButtonStyle"] }
            .Localize(ContentControl.ContentProperty, "Save");
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(name, 1);
        Grid.SetColumn(save, 2);
        row.Children.Add(kind); row.Children.Add(name); row.Children.Add(save);
        var status = Caption("");
        status.TextWrapping = TextWrapping.Wrap;
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var card = HostedChatToolCard(new StackPanel { Spacing = 8, Children = { HostedChatToolTitle(L.Text("Save")), row, status } });
        card.Name = "ChatConfigurationSave";
        card.Visibility = Visibility.Collapsed;
        var busy = false;
        var refreshing = false;
        kind.SelectionChanged += (_, _) => { if (!refreshing) { Feedback(null); Refresh(); } };
        name.TextChanged += (_, _) => { Feedback(null); Refresh(); };
        name.KeyDown += async (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; await SaveAsync(); } };
        save.Click += async (_, _) => await SaveAsync();
        return (card, Refresh);

        bool Current() => !token.IsCancellationRequested && !_closed && profile == _edition.Profile && chat == _conversation.Id &&
            route == ActiveChatRoute && isAgent == _agentMode && (!isAgent || agentKey == _selectedAgentKey);

        (AppAgentDefinition? Definition, ChatMcpServer[] Servers, ComposerSkills? Skills, ChatPluginPreview? Plugins, int Count, bool Visible) Context()
        {
            if (!Current() || route is not { } active) return (null, [], null, null, 0, false);
            var definition = isAgent ? SelectedAgentDefinition : null;
            var servers = active.Target is ChatTarget.Gateway or ChatTarget.Direct
                ? SelectedChatMcp(chat).ToArray() : [];
            var skills = RealtimeChatChoice() is null ? ComposerSkillsFor(active) : null;
            var preview = _chatPluginPreview is { } current && IsCurrent(current) ? current : null;
            var count = ChatConfigurationSave.StandaloneCount(definition, servers, (skills?.Local.Length ?? 0) + (skills?.Providers.Length ?? 0));
            return (definition, servers, skills, preview, count, count > 0 || ChatConfigurationSave.HasPlugins(definition) ||
                (!isAgent && ChatMcpOptions.FileReadPreference(_preferences.ConvertAttachmentsToText).Enabled) ||
                preview?.Catalog?.Selected(preview.Preferences).Any() == true);
        }

        void Refresh()
        {
            if (refreshing) return;
            refreshing = true;
            var context = Context();
            var allowPlugin = context.Count >= 2;
            if (kind.Items.Count == 0 || allowPlugin != kind.Items.Contains(plugin))
            {
                var previous = kind.SelectedItem;
                kind.Items.Clear();
                if (allowPlugin) kind.Items.Add(plugin);
                kind.Items.Add(agent);
                kind.SelectedItem = allowPlugin && (card.Visibility == Visibility.Collapsed || !ReferenceEquals(previous, agent)) ? plugin : agent;
            }
            card.Visibility = context.Visible ? Visibility.Visible : Visibility.Collapsed;
            var editable = context.Visible && !busy && CanChangeConnection && (!isAgent || context.Definition is not null) &&
                (context.Plugins is null || context.Plugins.Catalog is not null);
            kind.IsEnabled = name.IsEnabled = editable;
            save.IsEnabled = editable && !string.IsNullOrWhiteSpace(name.Text) && (ReferenceEquals(kind.SelectedItem, plugin) || _agentLibraryIssue is null);
            refreshing = false;
        }

        void Feedback(string? message)
        {
            status.Text = message ?? "";
            status.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }

        async Task SaveAsync()
        {
            Refresh();
            if (!save.IsEnabled || route is not { } active) return;
            var asPlugin = ReferenceEquals(kind.SelectedItem, plugin);
            var title = name.Text.Trim();
            if (asPlugin && !AgentPluginPackage.IsName(title)) { Feedback(L.Text("PluginInvalidName")); return; }
            var context = Context();
            busy = true;
            Feedback(null);
            Refresh();
            try
            {
                var draft = Read(context.Definition);
                var tools = new JsonArray((draft["tools"] as JsonArray ?? []).Where(tool => tool is not JsonObject configured || Text(configured["type"]) != "function")
                    .Select(tool => tool?.DeepClone()).ToArray());
                draft["tools"] = tools;
                if (!isAgent)
                {
                    if (!asPlugin && ChatMcpOptions.FileReadPreference(_preferences.ConvertAttachmentsToText) is { Enabled: true } fileRead)
                        tools.Add(new JsonObject { ["type"] = ChatAttachments.FileReadKind, ["execution"] = fileRead.Execution });
                    LoadChatProviderSettings(profile);
                    draft["models"] = new JsonArray(ModelChoices().Select(model =>
                    {
                        var entry = new JsonObject { ["id"] = model.Id };
                        if (model.Type is { Length: > 0 } type) entry["type"] = type;
                        if (ChatProviderSettings.ProviderId(model.Id) is { } provider && _chatProviderOptions.TryGetValue(provider, out var metadata))
                            entry["providerMetadata"] = metadata.DeepClone();
                        return (JsonNode)entry;
                    }).ToArray());
                }
                if (draft["transport"] is null && active.Target != ChatTarget.Agents) draft["transport"] = active.Protocol.Path();
                var options = ProjectChatMcpOptions(active, ChatMcpOptions);
                var existing = tools.OfType<JsonObject>().Where(tool => Text(tool["type"]) == "mcp").Select(tool => Text(tool["server_url"]))
                    .ToHashSet(StringComparer.Ordinal);
                var labels = tools.OfType<JsonObject>().Where(tool => Text(tool["type"]) == "mcp").Select(tool => Text(tool["server_label"]))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var omitted = false;
                foreach (var server in context.Servers.Where(server => !server.FromPlugin && existing.Add(server.Server.Remote.Endpoint)))
                {
                    var item = ChatConfigurationSave.McpTool(server, active, options, asPlugin);
                    var label = Text(item.Tool["server_label"]);
                    for (var i = 2; !labels.Add(Text(item.Tool["server_label"])); i++) item.Tool["server_label"] = $"{label} ({i})";
                    tools.Add(item.Tool);
                    omitted |= item.Omitted;
                }
                var preview = context.Plugins;
                var installed = preview?.Catalog?.Selected(preview.Preferences).ToArray() ?? [];
                var hostedPlugins = preview?.Preferences.UseHosted(active.Target) == true && installed.Length > 0;
                var hosted = new ChatMcpTurn(active.Target, active.Protocol, options, context.Servers,
                    localTools: EnabledChatLocalTools(), hostedPlugins: hostedPlugins).HostedPreview;
                foreach (var descriptor in hosted)
                {
                    var type = descriptor.GetProperty("type").GetString();
                    if (type is null or "mcp" || tools.OfType<JsonObject>().Any(tool => Text(tool["type"]) == type)) continue;
                    var tool = JsonObject.Create(descriptor.GetProperty("options")) ?? new();
                    tool["type"] = type;
                    tool["execution"] = "server";
                    tools.Add(tool);
                }
                var central = context.Skills?.Providers ?? [];
                var execution = context.Skills is { } skills ? _state.ReadChatSkillPreferences(skills.Profile, skills.Gateway.SkillGatewayScope).Execution : SkillExecution.Default;
                var local = profile is null ? [] : await Task.Run(() => _state.ReadSkills(profile), token);
                var gateway = _edition.Gateway;
                if (!Current() || !CanChangeConnection) return;
                if (asPlugin)
                {
                    var result = await Task.Run(() => ChatConfigurationSave.PluginAsync(title, draft, local, central,
                        gateway, execution, installed, hostedPlugins, omitted, token), token);
                    if (!Current() || !CanChangeConnection) return;
                    await PluginLibraryAsync(profile, library => library.Any(item => item.Manifest.Name == title)
                        ? throw new ClientFailure(L.Text("ChatSaveDuplicatePlugin")) : [.. library, result.Package], token);
                    InvalidateChatPluginLibrary(profile);
                    omitted = result.Omitted;
                }
                else
                {
                    var definition = await Task.Run(() => ChatConfigurationSave.AgentAsync(title, draft,
                        context.Skills is null ? [] : local.Where(skill => skill.Enabled), central, execution, installed, hostedPlugins, token), token);
                    if (!Current() || !CanChangeConnection) return;
                    ChangeAgentLibrary(profile, library => library.Local.Values.Any(item => string.Equals(item.Name.Trim(), title, StringComparison.OrdinalIgnoreCase))
                        ? throw new ClientFailure(L.Text("ChatSaveDuplicateAgent")) : library.Save(_appAgentCatalog, null, definition));
                    omitted = false;
                }
                if (!Current()) return;
                name.Text = "";
                var message = L.Text("ChatSaveSaved", title);
                if (omitted) message += " " + L.Text("ChatSaveOmitted");
                if (profile is null) message += " " + L.Text("ChatSaveSessionOnly");
                Feedback(message);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is ClientFailure or IOException or UnauthorizedAccessException or JsonException or HttpRequestException or FormatException or OperationCanceledException)
            { if (Current()) Feedback(Problem(error)); }
            finally { busy = false; if (Current()) Refresh(); }
        }
    }
}
