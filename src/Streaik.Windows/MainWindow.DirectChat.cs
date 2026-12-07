using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private DirectChatClient? Direct => _edition.Routes.Has(InferenceRoute.Direct) ? ((IEditionSession)_edition).Direct : null;
    private IReadOnlyList<CatalogItem> _directModels = [];
    private AgentChatRoute? _restoredModelRoute;

    private AgentChatRoute ModelChatRoute
    {
        get
        {
            if (_restoredModelRoute is { } restored && (restored.Target == ChatTarget.Direct ? Direct is not null
                    : _edition.SelectedRoute(ChatTarget.Gateway) != InferenceRoute.None)) return restored;
            if (Direct is not { } direct) return new(ChatTarget.Gateway, _preferences.GatewayProtocol);
            if (_preferences.DirectProtocol is { } preferred) return new(ChatTarget.Direct, preferred);
            if (_edition.SelectedRoute(ChatTarget.Gateway) != InferenceRoute.None)
                return new(ChatTarget.Gateway, _preferences.GatewayProtocol);
            return new(ChatTarget.Direct, direct.Routes(_directModels).FirstOrDefault(ChatProtocol.Responses));
        }
    }

    private ChatProtocol[] DirectRoutesForModels()
    {
        if (Direct is not { } direct) return [];
        // A Gateway alias must also be independently discoverable on Direct.
        var selected = _modelCandidates is { } ids
            ? ids.Select(id => _directModels.FirstOrDefault(model => model.Id == id)).ToArray()
            : ModelChoices().Cast<CatalogItem?>().ToArray();
        if (selected.Length == 0) return direct.Routes(_directModels);
        var discovered = _directModels.ToDictionary(model => model.Id, StringComparer.Ordinal);
        if (selected.Any(model => model is null || !discovered.ContainsKey(model.Id))) return [];
        return direct.Routes(selected.Select(model => discovered[model!.Id]), requireAll: true);
    }

    private ChatProtocol[] DirectRoutesForAgent(AppAgentDefinition? agent, bool useCatalogTypes)
    {
        if (Direct is not { } direct || agent is null) return [];
        if (!agent.ConfiguredModels.Any())
        {
            var model = SelectedModelChatItem();
            return model is not null && _directModels.FirstOrDefault(candidate => candidate.Id == model.Id) is { } preferred
                ? direct.Routes(new[] { preferred }) : direct.Routes(_directModels);
        }
        return direct.Routes(AgentChatRoute.GatewayModels(agent, _directModels, null, useCatalogTypes));
    }

    private CatalogItem? DirectAgentModel(AppAgentDefinition? agent, ChatProtocol protocol) =>
        Direct is { } direct ? AgentChatRoute.DirectModel(agent, _directModels.Where(model => direct.Supports(model, protocol)),
            SelectedModelChatItem(), useCatalogTypes: LocalChatAgent is not null) : null;

    private bool CanChatOn(ChatTarget? target) => target == ChatTarget.Direct ? Direct is not null : ChatApi(target) is not null;

    private void UpdateDirectProtocolForModel()
    {
        if (ModelChatRoute is not { Target: ChatTarget.Direct } route || Direct is not { } direct
            || _selectedModelId is not { } id || _directModels.FirstOrDefault(model => model.Id == id) is not { } model
            || direct.Supports(model, route.Protocol)) return;
        if (direct.Routes(new[] { model }) is [var first, ..])
        {
            _restoredModelRoute = new(ChatTarget.Direct, first);
            if (_preferences.DirectProtocol is not null) { _preferences.DirectProtocol = first; SavePreferences(); }
            ResetWelcome();
            QueueWelcome();
        }
    }
}
