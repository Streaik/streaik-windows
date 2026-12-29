using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using UIMessage = Streaik.Vercel.Models.UIMessage;
using UIMessagePart = Streaik.Vercel.Models.UIMessagePart;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record Selector(string Model, string Instructions);
    private sealed record ChatRun(AgentChatRoute Route, ChatProtocol OriginalProtocol, CatalogItem Model, string? AgentKey,
        string? Instructions, AppAgentDefinition? InlineAgent, IReadOnlyDictionary<string, JsonObject>? ProviderSettings,
        HostedModelSelection? Hosted = null, DateTimeToolSettings? Clock = null, AppAgentDefinition? Definition = null);

    private Grid _chatProgress = null!;
    private ProgressRing _chatSpinner = null!;
    private TextBlock _chatProgressText = null!;
    private string? _chatProgressStatus;
    private const string ChoosingModel = "Choosing a model…";
    private const string Responding = "Assistant is responding…";
    private const string RunningTool = "Running tool…";

    private FrameworkElement BuildChatProgress()
    {
        _chatProgress = new Grid { Name = "ChatProgress", HorizontalAlignment = HorizontalAlignment.Center,
            ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        _chatProgress.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _chatProgress.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _chatSpinner = new ProgressRing { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(_chatSpinner, AccessibilityView.Raw);
        _chatProgressText = Caption("");
        _chatProgressText.Name = "ChatProgressText";
        _chatProgressText.VerticalAlignment = VerticalAlignment.Center;
        _chatProgressText.TextWrapping = TextWrapping.Wrap;
        Grid.SetColumn(_chatProgressText, 1);
        AutomationProperties.SetLiveSetting(_chatProgressText, AutomationLiveSetting.Polite);
        _chatProgress.Children.Add(_chatSpinner);
        _chatProgress.Children.Add(_chatProgressText);
        return _chatProgress;
    }

    private void SetChatProgress(string? text)
    {
        _chatProgressStatus = text;
        RefreshChatProgress();
    }

    private void RefreshChatProgress()
    {
        if (_closed) return;
        var text = _conversation.Messages.Count == 0 ? null : _chatProgressStatus;
        _chatProgress.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        _chatSpinner.IsActive = text is not null;
        text ??= "";
        if (_chatProgressText.Text == text) return;
        _chatProgressText.Text = text;
        if (text.Length != 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            FrameworkElementAutomationPeer.FromElement(_chatProgressText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private Selector? SelectorFor(string role)
    {
        if (_preferences.DecisionEndpoint == DecisionEndpoint.Off || _edition.Gateway is null) return null;
        var entry = ResolveAppAgent(role);
        return entry is not null && ChatDecisions.Selector(entry.Definition, _models, requireCatalog: role == AppAgentRole.SelectAgent) is { } model
            ? new(model, entry.Definition.Instructions) : null;
    }

    private sealed record TurnSelection(bool AgentMode, string? AgentKey, AppAgentDefinition? Agent, AgentChatRoute? RequestedRoute,
        ChatMcpServer[] Servers, ChatMcpSettings Options, IReadOnlyList<LocalTool> Tools, string? Instructions);

    private async Task<ChatRun> ResolveChatRunAsync(TurnSelection selection, AgentChatRoute route, CatalogItem[] models, CatalogItem[] agents, string profile,
        IEnumerable<UIMessage> history, List<UIMessagePart> activity, bool hasTools, Action<string> progress, CancellationToken token)
    {
        if (route.Target == ChatTarget.Direct)
        {
            var definition = selection.AgentMode ? selection.Agent : null;
            var model = (selection.AgentMode ? DirectAgentModel(definition, route.Protocol) : models.FirstOrDefault())
                ?? throw new ClientFailure("No compatible model is available on the selected Direct route.");
            if (Direct?.Supports(model, route.Protocol) != true)
                throw new ClientFailure("This model does not support the selected Direct route.");
            var options = selection.AgentMode ? ChatProviderSettings.AgentOptions(definition, model.Id, direct: true)
                : ModelChatOptions(profile, route, [model.Id]);
            token.ThrowIfCancellationRequested();
            return new(route, route.Protocol, model, selection.AgentMode ? selection.AgentKey : null,
                selection.AgentMode ? definition?.Instructions : selection.Instructions, null, options, null,
                selection.AgentMode ? DateTimeToolSettings.ForAgent(definition) : null, definition);
        }
        var source = _edition.Gateway;
        var endpoint = _preferences.DecisionEndpoint;
        var execution = _preferences.DecisionExecution;
        CatalogItem? selected;
        AppAgentDefinition? agent = null;
        AppAgentDefinition? inline = null;
        string? agentKey = null;
        string? instructions = null;
        var agentModels = Array.Empty<CatalogItem>();

        if (selection.AgentMode)
        {
            var choice = agents.FirstOrDefault() ?? throw new ClientFailure("Select an available agent.");
            if (agents.Length > 1 && SelectorFor(AppAgentRole.SelectAgent) is { } selector)
            {
                progress("Choosing an agent…");
                var definitions = await Task.WhenAll(agents.Select(item => ReadChatAgentAsync(item.Id, token)));
                var request = new DecisionRequest(endpoint, selector.Model, selector.Instructions,
                    agents.Select((item, i) => ChatDecisions.AgentOption(item, definitions[i])).ToArray(),
                    ChatDecisions.ConversationInput(history));
                var result = await DecideAsync(DecisionKind.Agent, request);
                var index = Array.FindIndex(agents, item => item.Id == result!.Choice);
                choice = agents[index];
                agent = definitions[index];
                activity.Add(ChatDecisions.Activity(DecisionKind.Agent, request, choice.Name, result));
            }
            else if (route.Target == ChatTarget.Gateway || !RunsCatalogAgentById || !choice.Id.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal))
                agent = await ReadChatAgentAsync(choice.Id, token);

            var remote = choice.Id.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal);
            agentKey = choice.Id;
            route = AgentChatRoute.Resolve(selection.RequestedRoute, source is not null,
                _edition.Agents is not null && (remote || agent is not null), agent?.Transport)
                ?? throw new ClientFailure("No chat route is available for the selected agent.");
            if (route.Target == ChatTarget.Gateway)
            {
                if (agent is null) throw new ClientFailure(RunsCatalogAgentById ? "This agent has no readable definition. Choose the Agents route to run it."
                    : "This agent has no readable definition for the selected route.");
                agentModels = AgentChatRoute.GatewayModels(agent, GatewayChatModels, models.FirstOrDefault(), useCatalogTypes: !remote);
                instructions = agent.Instructions;
                selected = agentModels.FirstOrDefault();
            }
            else if (remote && RunsCatalogAgentById) selected = _agents.FirstOrDefault(item => item.Id == choice.Id[RemoteAgentPrefix.Length..]);
            else
            {
                if (remote && agent is null) throw new ClientFailure("This agent has no readable definition for the selected Agents runtime.");
                inline = InlineChatAgent(agent);
                selected = InlineChatItem(inline);
            }
        }
        else
        {
            selected = models.FirstOrDefault();
            instructions = selection.Instructions;
        }

        if (selected is null) throw new ClientFailure("No compatible model is available on the selected route.");
        var originalProtocol = route.Protocol;
        HostedModelSelection? hosted = null;
        if (route.Target == ChatTarget.Gateway && !selection.AgentMode && models.Length > 1 && SelectorFor(AppAgentRole.SelectModel) is { } modelSelector)
        {
            var request = ModelRequest(modelSelector, models);
            progress(ChoosingModel);
            if (execution == DecisionExecution.Hosted && HostedModelSelection.Supports(route.Protocol, models))
                hosted = new(request, models);
            else
            {
                var result = await DecideAsync(DecisionKind.Model, request);
                selected = models.First(item => item.Id == result!.Choice);
                activity.Add(ChatDecisions.Activity(DecisionKind.Model, request, selected.Id, result));
            }
        }
        else if (endpoint != DecisionEndpoint.Off && agent is not null && agentModels.Length > 1
            && AgentChatRoute.GatewayRouter(agent, _models) is { } agentRouter)
        {
            progress(ChoosingModel);
            var request = ModelRequest(new(agentRouter, ChatDecisions.AgentModelInstructions), agentModels, agent);
            var result = await DecideAsync(DecisionKind.Model, request, allowFallback: true);
            if (result is not null) selected = agentModels.First(item => item.Id == result.Choice);
            activity.Add(ChatDecisions.Activity(DecisionKind.Model, request, selected.Id, result, fallback: result is null));
        }

        var routeSelector = route.Target == ChatTarget.Gateway && execution == DecisionExecution.Client && _preferences.RouteDecision
            && AgentChatRoute.ParseTransport(agent?.Transport) is null ? SelectorFor(AppAgentRole.SelectRoute) : null;
        var settings = selection.AgentMode ? ChatProviderSettings.AgentOptions(agent, selected.Id)
            : ModelChatOptions(profile, route, hosted?.Candidates.Select(item => item.Id).ToArray() ?? [selected.Id]);
        if (routeSelector is not null && ChatDecisions.RouteRequest(endpoint, routeSelector.Model, routeSelector.Instructions,
            route.Protocol, selected.Id, history, settings, hasTools) is { } routeRequest)
        {
            progress("Choosing a route…");
            var result = await DecideAsync(DecisionKind.Route, routeRequest, allowFallback: true);
            route = route with { Protocol = AgentChatRoute.ParseTransport(result?.Choice) ?? originalProtocol };
            activity.Add(ChatDecisions.Activity(DecisionKind.Route, routeRequest, "/" + route.Protocol.Path(), result, fallback: result is null));
        }

        token.ThrowIfCancellationRequested();
        return new(route, originalProtocol, selected, agentKey, instructions, inline, settings, hosted,
            selection.AgentMode ? DateTimeToolSettings.ForAgent(agent ?? selection.Agent) : null, agent);

        DecisionRequest ModelRequest(Selector selector, CatalogItem[] candidates, AppAgentDefinition? context = null) => new(endpoint,
            selector.Model, selector.Instructions, candidates.Select(ChatDecisions.ModelOption).ToArray(), ChatDecisions.ConversationInput(history, context), context);

        async Task<DecisionResult?> DecideAsync(DecisionKind kind, DecisionRequest request, bool allowFallback = false)
        {
            try { return await source!.DecideAsync(request, token); }
            catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (allowFallback) return null;
                activity.Add(ChatDecisions.Activity(kind, request, null));
                throw;
            }
        }
    }

    private async Task<AppAgentDefinition?> ReadChatAgentAsync(string key, CancellationToken token)
    {
        if (!key.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal))
            return FindLocalAgent(key)?.Definition;
        var id = key[RemoteAgentPrefix.Length..];
        if (_resolvedAgentId == id && _remoteAgentDefinition is not null) return _remoteAgentDefinition;
        if (_edition.AgentDirectory is not { } backend) return null;
        try { return AppAgentDefinition.FromDetails(await backend.AgentDetailsAsync(id, token)); }
        catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
        { token.ThrowIfCancellationRequested(); return null; }
    }
}
