using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using UIMessagePart = Streaik.Vercel.Models.UIMessagePart;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record Selector(string Model, string Instructions);
    private sealed record ChatRun(AgentChatRoute Route, ChatProtocol OriginalProtocol, CatalogItem Model, string? AgentKey,
        string? Instructions, AppAgentDefinition? InlineAgent, IReadOnlyDictionary<string, JsonObject>? ProviderSettings,
        HostedModelSelection? Hosted = null);

    private Grid _chatProgress = null!;
    private ProgressRing _chatSpinner = null!;
    private TextBlock _chatProgressText = null!;

    private FrameworkElement BuildChatProgress()
    {
        _chatProgress = new Grid { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        _chatProgress.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _chatProgress.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        _chatSpinner = new ProgressRing { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(_chatSpinner, AccessibilityView.Raw);
        _chatProgressText = Caption("");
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
        if (_closed) return;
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

    private async Task<ChatRun> ResolveChatRunAsync(AgentChatRoute route, CatalogItem[] models, CatalogItem[] agents, string profile,
        Conversation conversation, List<UIMessagePart> activity, bool hasTools, Action<string, string?> progress, CancellationToken token)
    {
        var source = _edition.Gateway;
        var endpoint = _preferences.DecisionEndpoint;
        var execution = _preferences.DecisionExecution;
        CatalogItem? selected;
        AppAgentDefinition? agent = null;
        AppAgentDefinition? inline = null;
        string? agentKey = null;
        string? instructions = null;
        var agentModels = Array.Empty<CatalogItem>();

        if (_agentMode)
        {
            var choice = agents.FirstOrDefault() ?? throw new ClientFailure("Select an available agent.");
            if (agents.Length > 1 && SelectorFor(AppAgentRole.SelectAgent) is { } selector)
            {
                progress("Choosing an agent…", null);
                var definitions = await Task.WhenAll(agents.Select(item => ReadChatAgentAsync(item.Id, token)));
                var request = new DecisionRequest(endpoint, selector.Model, selector.Instructions,
                    agents.Select((item, i) => ChatDecisions.AgentOption(item, definitions[i])).ToArray(),
                    ChatDecisions.ConversationInput(conversation.Messages));
                var result = await DecideAsync(DecisionKind.Agent, request);
                var index = Array.FindIndex(agents, item => item.Id == result!.Choice);
                choice = agents[index];
                agent = definitions[index];
                activity.Add(ChatDecisions.Activity(DecisionKind.Agent, request, choice.Name, result));
                progress("Preparing the reply…", $"Agent: {choice.Name}");
            }
            else if (route.Target == ChatTarget.Gateway || !choice.Id.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal))
                agent = await ReadChatAgentAsync(choice.Id, token);

            var remote = choice.Id.StartsWith(RemoteAgentPrefix, StringComparison.Ordinal);
            agentKey = choice.Id;
            route = AgentChatRoute.Resolve(_requestedAgentRoute, source is not null,
                _agentCatalogReady && _edition.Agents is not null && (remote || agent is not null), agent?.Transport)
                ?? throw new ClientFailure("No chat route is available for the selected agent.");
            if (route.Target == ChatTarget.Gateway)
            {
                if (agent is null) throw new ClientFailure("This agent has no readable definition. Choose the Agents route to run it.");
                agentModels = AgentChatRoute.GatewayModels(agent, ChatModels, models.FirstOrDefault());
                instructions = agent.Instructions;
                selected = agentModels.FirstOrDefault();
            }
            else if (remote) selected = _agents.FirstOrDefault(item => item.Id == choice.Id[RemoteAgentPrefix.Length..]);
            else
            {
                inline = InlineChatAgent(agent);
                selected = InlineChatItem(inline);
            }
        }
        else
        {
            selected = models.FirstOrDefault();
            if (selected is not null) instructions = ActiveChatInstructions(selected);
        }

        if (selected is null) throw new ClientFailure("No compatible model is available on the selected route.");
        var originalProtocol = route.Protocol;
        HostedModelSelection? hosted = null;
        if (route.Target == ChatTarget.Gateway && !_agentMode && models.Length > 1 && SelectorFor(AppAgentRole.SelectModel) is { } modelSelector)
        {
            var request = ModelRequest(modelSelector, models);
            progress("Choosing a model…", null);
            if (execution == DecisionExecution.Hosted && HostedModelSelection.Supports(route.Protocol, models))
                hosted = new(request, models);
            else
            {
                var result = await DecideAsync(DecisionKind.Model, request);
                selected = models.First(item => item.Id == result!.Choice);
                activity.Add(ChatDecisions.Activity(DecisionKind.Model, request, selected.Id, result));
                progress("Preparing the reply…", $"Model: {selected.Name}");
            }
        }
        else if (endpoint != DecisionEndpoint.Off && agent is not null && agentModels.Length > 1
            && AgentChatRoute.GatewayRouter(agent, _models) is { } agentRouter)
        {
            progress("Choosing a model…", null);
            var request = ModelRequest(new(agentRouter, ChatDecisions.AgentModelInstructions), agentModels, agent);
            var result = await DecideAsync(DecisionKind.Model, request, allowFallback: true);
            if (result is not null) selected = agentModels.First(item => item.Id == result.Choice);
            activity.Add(ChatDecisions.Activity(DecisionKind.Model, request, selected.Id, result, fallback: result is null));
            progress("Preparing the reply…", $"Model: {selected.Name}");
        }

        var routeSelector = route.Target == ChatTarget.Gateway && execution == DecisionExecution.Client && _preferences.RouteDecision
            && AgentChatRoute.ParseTransport(agent?.Transport) is null ? SelectorFor(AppAgentRole.SelectRoute) : null;
        var settings = _agentMode ? ChatProviderSettings.AgentOptions(agent, selected.Id)
            : ModelChatOptions(profile, route, selected.Id, routeSelector is not null);
        if (hosted is not null && settings is null)
            settings = hosted.Candidates.Select(item => ModelChatOptions(profile, route, item.Id, false)).FirstOrDefault(options => options is not null);
        if (routeSelector is not null && ChatDecisions.RouteRequest(endpoint, routeSelector.Model, routeSelector.Instructions,
            route.Protocol, selected.Id, conversation.Messages, settings, hasTools) is { } routeRequest)
        {
            progress("Choosing a route…", null);
            var result = await DecideAsync(DecisionKind.Route, routeRequest, allowFallback: true);
            route = route with { Protocol = AgentChatRoute.ParseTransport(result?.Choice) ?? originalProtocol };
            activity.Add(ChatDecisions.Activity(DecisionKind.Route, routeRequest, "/" + route.Protocol.Path(), result, fallback: result is null));
            progress("Preparing the reply…", $"Route: /{route.Protocol.Path()}");
        }

        token.ThrowIfCancellationRequested();
        return new(route, originalProtocol, selected, agentKey, instructions, inline, settings, hosted);

        DecisionRequest ModelRequest(Selector selector, CatalogItem[] candidates, AppAgentDefinition? context = null) => new(endpoint,
            selector.Model, selector.Instructions, candidates.Select(ChatDecisions.ModelOption).ToArray(), ChatDecisions.ConversationInput(conversation.Messages, context), context);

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
            return _appAgentCatalog.Defaults.FirstOrDefault(entry => entry.Key == key)?.Definition;
        var id = key[RemoteAgentPrefix.Length..];
        if (_resolvedAgentId == id && _remoteAgentDefinition is not null) return _remoteAgentDefinition;
        if (_edition.Agents is not { } backend) return null;
        try { return AppAgentDefinition.FromDetails(await backend.AgentDetailsAsync(id, token)); }
        catch (Exception error) when (error is ClientFailure or HttpRequestException or IOException or JsonException or OperationCanceledException)
        { token.ThrowIfCancellationRequested(); return null; }
    }
}
