namespace Streaik.Client;

public readonly record struct AgentChatRoute(ChatTarget Target, ChatProtocol Protocol)
{
    public static AgentChatRoute? Resolve(AgentChatRoute? requested, bool gateway, bool hosted, string? transport,
        IReadOnlyList<ChatProtocol>? direct = null)
    {
        if (requested is { Target: ChatTarget.Direct } explicitDirect && direct is not null) return explicitDirect;
        if (requested is { } route && (route.Target == ChatTarget.Gateway && gateway || route.Target == ChatTarget.Agents && hosted)) return route;
        if (gateway) return new(ChatTarget.Gateway, ParseTransport(transport) ?? ChatProtocol.ApiChat);
        if (hosted && (requested is null || requested.Value.Target == ChatTarget.Agents)) return new(ChatTarget.Agents, ChatProtocol.ApiChat);
        return direct is { Count: > 0 } ? new(ChatTarget.Direct, direct[0]) : null;
    }

    public static ChatProtocol? ParseTransport(string? transport) => transport?.Trim().TrimStart('/') switch
    {
        "api/chat" => ChatProtocol.ApiChat,
        "v1/responses" or "responses" => ChatProtocol.Responses,
        "v1/messages" => ChatProtocol.Messages,
        "v1/chat/completions" => ChatProtocol.ChatCompletions,
        _ => null
    };

    public static CatalogItem? GatewayModel(AppAgentDefinition? definition, IEnumerable<CatalogItem> compatible, CatalogItem? preferred)
        => GatewayModels(definition, compatible, preferred).FirstOrDefault();

    public static CatalogItem? DirectModel(AppAgentDefinition? definition, IEnumerable<CatalogItem> compatible, CatalogItem? preferred)
        => AnswerModels(definition, compatible, preferred).FirstOrDefault();

    public static string? GatewayRouter(AppAgentDefinition? definition, IReadOnlyList<CatalogItem> catalog)
    {
        var configured = definition?.ConfiguredModels.ToArray() ?? [];
        var selector = configured.FirstOrDefault(model => model.Type == "decision") ?? configured.FirstOrDefault(model =>
            model.Type is null or "language" && catalog.Any(item => item.Id == model.Id && item.Type == "decision"));
        return selector is not null && ChatDecisions.QualifiedProvider(selector.Id) is not null ? selector.Id : null;
    }

    public static CatalogItem[] GatewayModels(AppAgentDefinition? definition, IEnumerable<CatalogItem> compatible, CatalogItem? preferred)
        => AnswerModels(definition, compatible, preferred);

    private static CatalogItem[] AnswerModels(AppAgentDefinition? definition, IEnumerable<CatalogItem> compatible, CatalogItem? preferred)
    {
        if (definition is null) return [];
        var configured = definition.ConfiguredModels.ToArray();
        var available = compatible.ToDictionary(model => model.Id, StringComparer.Ordinal);
        if (configured.Length == 0)
            return ((preferred is null ? null : available.GetValueOrDefault(preferred.Id)) ?? available.Values.FirstOrDefault()) is { } fallback ? [fallback] : [];
        return configured.Where(model => model.Type is null or "language").Select(model => available.GetValueOrDefault(model.Id))
            .OfType<CatalogItem>().DistinctBy(model => model.Id).ToArray();
    }
}
