namespace Streaik.Client;

public static class ReplyIdentity
{
    public static string? ProviderId(ChatTarget target, CatalogItem selected)
    {
        var slash = selected.Id.IndexOf('/');
        if (target is ChatTarget.Gateway or ChatTarget.Direct && slash > 0 && ProviderDirectory.Find(selected.Id[..slash]) is { } owner)
            return owner.Id;

        // Agent IDs can contain slashes without identifying the underlying provider.
        var providers = selected.Providers.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return providers.Length == 1 ? ProviderDirectory.Find(providers[0])?.Id : null;
    }

    public static string? DisplayModelId(ChatTarget target, string? modelId, string? providerId, bool logoVisible)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        if (target == ChatTarget.Agents || !logoVisible || string.IsNullOrWhiteSpace(providerId)) return modelId;
        var prefix = providerId + "/";
        return modelId.Length > prefix.Length && modelId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? modelId[prefix.Length..] : modelId;
    }
}
