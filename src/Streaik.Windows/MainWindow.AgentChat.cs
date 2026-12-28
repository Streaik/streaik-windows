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
    private TextBlock _agentCaption = null!;
    private SelectionFavoriteButton _modelFavorite = null!;
    private SelectionFavoriteButton _agentFavorite = null!;
    private Button _clearAgent = null!;
    private TextBlock _agentChatHint = null!;
    private bool _agentMode;
    private readonly List<string> _agentCandidates = [];
    private string? _selectedAgentKey
    {
        get => _agentCandidates.FirstOrDefault();
        set { _agentCandidates.Clear(); if (value is not null) _agentCandidates.Add(value); }
    }
    private AgentChatRoute? _requestedAgentRoute;
    private string? _resolvedAgentId;
    private AppAgentDefinition? _remoteAgentDefinition;
    private CancellationTokenSource? _agentDetailsRequest;

    private AppAgentDefinition? LocalChatAgent => FindLocalAgent(_selectedAgentKey)?.Definition;
    private CatalogItem? RemoteChatAgent => _selectedAgentKey is { } key && key.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal)
        ? _agents.FirstOrDefault(agent => agent.Id == key[RemoteAgentPrefix.Length..]) : null;
    private AppAgentDefinition? SelectedAgentDefinition => LocalChatAgent ?? _remoteAgentDefinition;
    private bool RunsCatalogAgentById => _edition.Agents is { } runtime && ReferenceEquals(runtime, _edition.AgentDirectory);
    private bool CanUseHostedRoute => _agentMode && _edition.Agents is not null
        && (LocalChatAgent is not null || RemoteChatAgent is not null);

    private AgentChatRoute? ActiveChatRoute => _agentMode
        ? AgentChatRoute.Resolve(_requestedAgentRoute, _edition.Gateway is not null, CanUseHostedRoute, SelectedAgentDefinition?.Transport,
            Direct is null ? null : DirectRoutesForAgent(SelectedAgentDefinition, useCatalogTypes: LocalChatAgent is not null))
        : ModelChatRoute;

    private FrameworkElement BuildChatPickerBar()
    {
        var header = new StackPanel { Spacing = 4, Margin = new(12, 8, 12, 8) };
        var row = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _modelModeButton = ModeButton("Model chat", Icon.BrainCircuit, false);
        _agentModeButton = ModeButton("Agent chat", Icon.Bot, true);
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(0, 0, 4, 0) };
        modes.Children.Add(_modelModeButton);
        modes.Children.Add(_agentModeButton);
        row.Children.Add(modes);
        _modelFavorite = BuildSelectionFavoriteButton();
        var pickers = FavoritePickerRow(_model, _modelFavorite, _clearModel, clearFirst: true);
        Grid.SetColumn(pickers, 1);
        row.Children.Add(pickers);

        _agentCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        _agentPicker = new DropDownButton { Content = _agentCaption };
        _agentPicker.Localize(AutomationProperties.NameProperty, "SelectAgent");
        _agentPicker.Flyout = ChatPicker(L.Text("SearchAgents"), ChatAgentOptions, () => ActiveChatRoute?.Target != ChatTarget.Direct && SelectorFor(AppAgentRole.SelectAgent) is not null,
            () => AgentChoices().Select(agent => agent.Id).ToArray(), (removed, added, multiple) =>
            {
                if (!CanChangeConnection) return;
                ChangeCandidates(_agentCandidates, AgentChoices().Select(agent => agent.Id).ToArray(), removed, added, multiple);
                LoadChatAgentDetails();
                RefreshChatControls();
            });
        _clearAgent = IconButton(L.Ref("ClearAgentSelection"), Icon.Dismiss, (_, _) =>
        {
            if (!CanChangeConnection || !_agentMode) return;
            if (_agentPicker.Flyout.IsOpen) _agentPicker.Flyout.Hide();
            _selectedAgentKey = null;
            LoadChatAgentDetails();
            Control focus = _agentPicker.IsEnabled ? _agentPicker : _agentModeButton;
            focus.Focus(FocusState.Programmatic);
            RefreshChatControls();
        });
        _clearAgent.VerticalAlignment = VerticalAlignment.Center;
        _agentFavorite = BuildSelectionFavoriteButton(agents: true);
        AddFavoritePicker(pickers, _agentPicker, _agentFavorite, _clearAgent, clearFirst: true);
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

    private IEnumerable<CatalogItem> ChatAgentOptions() => _effectiveAppAgents.Defaults
        .Select(entry => new CatalogItem(entry.Key, entry.Definition.Name, entry.Definition.Description, [], null)
        { OwnedBy = AgentFields.Owner(entry.Definition), Tags = AgentFields.Tags(entry.Definition) })
        .Concat(_agents.Select(agent => agent with { Id = RemoteAgentKey(agent.Id) }));

    private CatalogItem[] AgentChoices() => PickedItems(ChatAgentOptions(), _agentCandidates,
        ActiveChatRoute?.Target != ChatTarget.Direct && SelectorFor(AppAgentRole.SelectAgent) is not null);

    private void StartAgentChat(string key, AgentChatRoute? requestedRoute = null)
    {
        if (_closed || !CanChangeConnection) return;
        _agentMode = true;
        _selectedAgentKey = key;
        _requestedAgentRoute = requestedRoute;
        LoadChatAgentDetails();
        ResetConversation();
        ShowPage("chat");
        _prompt.Focus(FocusState.Programmatic);
    }

    private void RestoreChatMode(Conversation conversation)
    {
        _selectedAgentKey = conversation.AgentKey;
        _agentMode = _selectedAgentKey is not null || conversation.Target == ChatTarget.Agents || conversation.AgentCandidates is { Length: > 0 };
        _selectedModelId = _agentMode ? null : conversation.Model;
        _restoredModelRoute = !_agentMode && Direct is not null && conversation.Target == ChatTarget.Direct
            && conversation.DirectProtocol is { } direct ? new(ChatTarget.Direct, direct)
            : !_agentMode && conversation.Messages.Count > 0 ? new(ChatTarget.Gateway, _preferences.GatewayProtocol) : null;
        if (conversation.AgentCandidates is { Length: > 0 } agentKeys) { _agentCandidates.Clear(); _agentCandidates.AddRange(agentKeys); }
        if (conversation.ModelCandidates is { Length: > 0 } modelIds) _modelCandidates = modelIds;
        _requestedAgentRoute = !_agentMode ? null
            : Direct is not null && conversation.Target == ChatTarget.Direct && conversation.DirectProtocol is { } protocol
                ? new(ChatTarget.Direct, protocol) : conversation.RequestedAgentRoute
                    ?? (conversation.AgentProtocol is null && conversation.Target == ChatTarget.Agents ? new(ChatTarget.Agents, _preferences.AgentProtocol) : null);
        LoadChatAgentDetails();
    }

    private void RefreshAgentChatControls(AgentChatRoute? route, CatalogItem? selected)
    {
        var hasLocal = _effectiveAppAgents.Defaults.Length > 0;
        var enabled = hasLocal || _edition.Routes.AgentDirectoryRoute != InferenceRoute.None || _agentMode;
        _modelModeButton.Visibility = _agentModeButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _modelModeButton.IsEnabled = _agentModeButton.IsEnabled = CanChangeConnection;
        _modelModeButton.IsChecked = !_agentMode;
        _agentModeButton.IsChecked = _agentMode;
        _model.Visibility = _agentMode ? Visibility.Collapsed : Visibility.Visible;
        _agentPicker.Visibility = _agentMode ? Visibility.Visible : Visibility.Collapsed;
        _modelFavorite.Visibility = _model.Visibility;
        _agentFavorite.Visibility = _agentPicker.Visibility;
        _agentPicker.IsEnabled = CanChangeConnection && (hasLocal || _agents.Count > 0);
        _clearAgent.Visibility = _agentMode && _agentCandidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _clearAgent.IsEnabled = CanChangeConnection;
        var choices = AgentChoices();
        _agentFavorite.Update(choices.Select(agent => new FavoriteItem(agent.Id, agent.Name, agent.Id)));
        _agentCaption.Text = PickerCaption(choices, L.Text("SelectAgent"));
        AutomationProperties.SetHelpText(_agentPicker, _agentCaption.Text);
        ToolTipService.SetToolTip(_agentPicker, route is { } active ? $"{active.Target} · /{active.Protocol.Path()}" : L.Text("NoAgentRouteAvailable"));
        _agentChatHint.Text = !_agentMode || _connecting ? ""
            : _selectedAgentKey is null ? (hasLocal || _agents.Count > 0 ? "" : L.Text("NoAgentsAvailable"))
            : choices.Length == 0 ? L.Text("ThisAgentIsNotAvailableSelectAnotherAgent")
            : route is null ? L.Text("NoChatRouteIsAvailableForThisAgent")
            : selected is not null || choices.Length > 1 ? ""
            : route.Value.Target == ChatTarget.Agents && RemoteChatAgent is null ? L.Text("ThisAgentNeedsACompatibleModel")
            : _agentDetailsRequest is not null ? L.Text("LoadingAgent")
            : SelectedAgentDefinition is null ? RunsCatalogAgentById ? L.Text("ThisAgentHasNoReadableDefinitionChooseTheAgentsRouteToRunIt")
                : L.Text("ThisAgentHasNoReadableDefinitionForTheSelectedRoute")
            : route.Value.Target == ChatTarget.Agents ? L.Text("ThisAgentNeedsACompatibleModel")
            : route.Value.Target == ChatTarget.Direct ? L.Text("NoCompatibleDirectModelIsAvailableForThisAgent")
            : L.Text("NoCompatibleGatewayModelIsAvailableForThisAgent");
        _agentChatHint.Visibility = _agentChatHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private CatalogItem? SelectedChatItem(AgentChatRoute? route)
    {
        if (!_agentMode)
        {
            var selected = SelectedModelChatItem();
            return route?.Target != ChatTarget.Direct || selected is not null && Direct?.Supports(selected, route.Value.Protocol) == true ? selected : null;
        }
        if (route?.Target == ChatTarget.Gateway)
            return AgentChatRoute.GatewayModel(SelectedAgentDefinition, GatewayChatModels, SelectedModelChatItem(), useCatalogTypes: LocalChatAgent is not null);
        if (route?.Target == ChatTarget.Direct) return DirectAgentModel(SelectedAgentDefinition, route.Value.Protocol);
        if (route?.Target != ChatTarget.Agents) return null;
        if (RunsCatalogAgentById && RemoteChatAgent is { } hosted) return hosted;
        return InlineChatItem(InlineChatAgent(SelectedAgentDefinition));
    }

    private static CatalogItem? InlineChatItem(AppAgentDefinition? definition) => definition is null ? null
        : new(definition.Name, definition.Name, definition.Description,
            definition.ConfiguredModels.Select(model => model.Id.Split('/', 2)).Where(id => id.Length == 2).Select(id => id[0]).Distinct().ToArray(), null);

    private AppAgentDefinition? InlineChatAgent(AppAgentDefinition? definition)
    {
        if (definition is null) return null;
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
        if (id is null || _closed || _connecting || _edition.AgentDirectory is not { } api) return;
        _resolvedAgentId = id;
        var request = _agentDetailsRequest = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = ReadAsync();

        async Task ReadAsync()
        {
            try
            {
                var definition = AppAgentDefinition.FromDetails(await api.AgentDetailsAsync(id, request.Token));
                if (!_closed && _agentDetailsRequest == request && api == _edition.AgentDirectory) _remoteAgentDefinition = definition;
            }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            { /* Definition availability affects client-run routes. Hosted agents can still run by ID. */ }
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
