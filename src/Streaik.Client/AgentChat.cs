namespace Streaik.Client;

public readonly record struct AgentChatRoute(ChatTarget Target, ChatProtocol Protocol)
{
    public static AgentChatRoute? Resolve(AgentChatRoute? requested, bool gateway, bool hosted, string? transport)
    {
        if (requested is { } route && (route.Target == ChatTarget.Gateway ? gateway : hosted)) return route;
        if (gateway) return new(ChatTarget.Gateway, ParseTransport(transport) ?? ChatProtocol.ApiChat);
        return hosted && (requested is null || requested.Value.Target == ChatTarget.Agents)
            ? new(ChatTarget.Agents, ChatProtocol.ApiChat) : null;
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
    {
        if (definition is null) return null;
        var configured = definition.ConfiguredModels.ToArray();
        var available = compatible.ToDictionary(model => model.Id, StringComparer.Ordinal);
        return configured.Length == 0 ? (preferred is null ? null : available.GetValueOrDefault(preferred.Id)) ?? available.Values.FirstOrDefault()
            : configured.Where(model => model.Type is null or "language").Select(model => available.GetValueOrDefault(model.Id)).FirstOrDefault(model => model is not null);
    }
}
