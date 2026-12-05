using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Streaik.Client;
using Icon = FluentIcons.Common.Icon;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private const string RemoteAgentPrefix = "remote:";
    private ToggleButton _modelModeButton = null!;
    private ToggleButton _agentModeButton = null!;
    private DropDownButton _agentPicker = null!;
    private TextBlock _agentChatHint = null!;
    private bool _agentMode;
    private string? _selectedAgentKey;
    private AgentChatRoute? _requestedAgentRoute;
    private string? _resolvedAgentId;
    private AppAgentDefinition? _remoteAgentDefinition;
    private CancellationTokenSource? _agentDetailsRequest;

    private AppAgentDefinition? LocalChatAgent => _appAgentCatalog.Defaults.FirstOrDefault(entry => entry.Key == _selectedAgentKey)?.Definition;
    private CatalogItem? RemoteChatAgent => _selectedAgentKey is { } key && key.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal)
        ? _agents.FirstOrDefault(agent => agent.Id == key[RemoteAgentPrefix.Length..]) : null;
    private AppAgentDefinition? SelectedAgentDefinition => LocalChatAgent ?? _remoteAgentDefinition;
    private bool CanUseHostedRoute => _agentMode && _agentCatalogReady && _edition.Agents is not null
        && (LocalChatAgent is not null || RemoteChatAgent is not null);

    private AgentChatRoute? ActiveChatRoute => _agentMode
        ? AgentChatRoute.Resolve(_requestedAgentRoute, _edition.Gateway is not null, CanUseHostedRoute, SelectedAgentDefinition?.Transport)
        : new AgentChatRoute(ChatTarget.Gateway, _preferences.GatewayProtocol);

    private FrameworkElement BuildChatPickerBar()
    {
        var header = new StackPanel { Spacing = 4, Margin = new(12, 8, 12, 8) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _modelModeButton = ModeButton("Model chat", Icon.BrainCircuit, false);
        _agentModeButton = ModeButton("Agent chat", Icon.Bot, true);
        row.Children.Add(_modelModeButton);
        row.Children.Add(_agentModeButton);
        row.Children.Add(_model);

        var clear = new Button { Content = "Clear agent selection" };
        clear.Click += (_, _) => { SelectChatAgent(null); _agentPicker.Flyout.Hide(); };
        _agentPicker = new DropDownButton { MaxWidth = 310 };
        AutomationProperties.SetName(_agentPicker, "Select agent");
        _agentPicker.Flyout = CatalogPicker("Search agents", ChatAgentOptions, entry => SelectChatAgent(entry.Id), clear);
        row.Children.Add(_agentPicker);
        header.Children.Add(row);

        _agentChatHint = Caption("");
        _agentChatHint.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(_agentChatHint, AutomationLiveSetting.Polite);
        header.Children.Add(_agentChatHint);
        return header;

        ToggleButton ModeButton(string label, Icon icon, bool agentMode)
        {
            var button = new ToggleButton { Content = FluentIconOf(icon) };
            AutomationProperties.SetName(button, label);
            ToolTipService.SetToolTip(button, label);
            button.Click += (_, _) =>
            {
                if (CanChangeConnection && _agentMode != agentMode)
                {
                    _agentMode = agentMode;
                    ResetWelcome();
                    LoadChatAgentDetails();
                    QueueWelcome();
                }
                RefreshChatControls();
            };
            return button;
        }
    }

    private IEnumerable<CatalogItem> ChatAgentOptions() => _appAgentCatalog.Defaults
        .Select(entry => new CatalogItem(entry.Key, entry.Definition.Name, entry.Definition.Description, [], null))
        .Concat(_agents.Select(agent => agent with { Id = RemoteAgentPrefix + agent.Id }))
        .OrderBy(agent => agent.Name, StringComparer.CurrentCultureIgnoreCase);

    private void SelectChatAgent(string? key)
    {
        if (!CanChangeConnection) return;
        _selectedAgentKey = key;
        LoadChatAgentDetails();
        RefreshChatControls();
    }

    private void RestoreChatMode(Conversation conversation)
    {
        _selectedAgentKey = conversation.AgentKey;
        _agentMode = _selectedAgentKey is not null || conversation.Target == ChatTarget.Agents;
        _selectedModelId = _agentMode ? null : conversation.Model;
        _requestedAgentRoute = !_agentMode ? null : conversation.AgentProtocol is { } protocol
            ? new(conversation.Target, protocol)
            : conversation.Target == ChatTarget.Agents ? new(ChatTarget.Agents, _preferences.AgentProtocol) : null;
        LoadChatAgentDetails();
    }

    private void RefreshAgentChatControls(AgentChatRoute? route, CatalogItem? selected)
    {
        var enabled = _appAgentCatalog.Defaults.Length > 0 || _edition.Agents is not null || _agentMode;
        _modelModeButton.Visibility = _agentModeButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _modelModeButton.IsEnabled = _agentModeButton.IsEnabled = CanChangeConnection;
        _modelModeButton.IsChecked = !_agentMode;
        _agentModeButton.IsChecked = _agentMode;
        _model.Visibility = _agentMode ? Visibility.Collapsed : Visibility.Visible;
        _agentPicker.Visibility = _agentMode ? Visibility.Visible : Visibility.Collapsed;
        _agentPicker.IsEnabled = CanChangeConnection && (_appAgentCatalog.Defaults.Length > 0 || _agents.Count > 0);
        var name = LocalChatAgent?.Name ?? RemoteChatAgent?.Name;
        _agentPicker.Content = name ?? "Select an agent";
        ToolTipService.SetToolTip(_agentPicker, route is { } active ? $"{active.Target} · /{active.Protocol.Path()}" : "No agent route available");
        _agentChatHint.Text = !_agentMode || _connecting ? ""
            : _selectedAgentKey is null ? (_appAgentCatalog.Defaults.Length > 0 || _agents.Count > 0 ? "" : "No agents available.")
            : name is null ? "This agent is not available. Select another agent."
            : route is null ? "No chat route is available for this agent."
            : selected is not null ? ""
            : route.Value.Target == ChatTarget.Agents ? "This agent needs a compatible model."
            : _agentDetailsRequest is not null ? "Loading agent…"
            : SelectedAgentDefinition is null ? "This agent has no readable definition. Choose the Agents route to run it."
            : "No compatible Gateway model is available for this agent.";
        _agentChatHint.Visibility = _agentChatHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private CatalogItem? SelectedChatItem(AgentChatRoute? route)
    {
        if (!_agentMode) return SelectedModelChatItem();
        if (route?.Target == ChatTarget.Gateway)
            return AgentChatRoute.GatewayModel(SelectedAgentDefinition, ChatModels, SelectedModelChatItem());
        if (route?.Target != ChatTarget.Agents) return null;
        if (RemoteChatAgent is { } hosted) return hosted;
        var definition = InlineChatAgent();
        return definition is null ? null : new(definition.Name, definition.Name, definition.Description,
            definition.ConfiguredModels.Select(model => model.Id.Split('/', 2)).Where(id => id.Length == 2).Select(id => id[0]).Distinct().ToArray(), null);
    }

    private AppAgentDefinition? InlineChatAgent()
    {
        if (LocalChatAgent is not { } definition) return null;
        if (definition.ConfiguredModels.Any()) return definition;
        return SelectedModelChatItem() is { } model ? definition with { Model = new(model.Id) } : null;
    }

    private void ClearChatAgentDetails()
    {
        _agentDetailsRequest?.Cancel();
        _agentDetailsRequest = null;
        _resolvedAgentId = null;
        _remoteAgentDefinition = null;
    }

    private void LoadChatAgentDetails()
    {
        var id = _agentMode ? RemoteChatAgent?.Id : null;
        if (id == _resolvedAgentId) return;
        ClearChatAgentDetails();
        if (id is null || _closed || _connecting || _edition.Agents is not { } api) return;
        _resolvedAgentId = id;
        var request = _agentDetailsRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = ReadAsync();

        async Task ReadAsync()
        {
            try
            {
                var definition = AppAgentDefinition.FromDetails(await api.AgentDetailsAsync(id, request.Token));
                if (!_closed && _agentDetailsRequest == request) _remoteAgentDefinition = definition;
            }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            { /* Definition availability affects Gateway only. Hosted agents can still run by ID. */ }
            finally
            {
                if (_agentDetailsRequest == request)
                {
                    _agentDetailsRequest = null;
                    RefreshChatControls();
                }
                request.Dispose();
            }
        }
    }
}
