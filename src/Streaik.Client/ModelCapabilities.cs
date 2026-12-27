namespace Streaik.Client;

public static class ModelCapabilities
{
    private static readonly (string Key, string Label)[] Types =
    [
        ("language", "Language"), ("image", "Image"), ("decision", "Decision"), ("reranking", "Reranking"),
        ("realtime", "Realtime"), ("speech", "Speech"), ("transcription", "Transcription"), ("video", "Video"),
        ("embedding", "Embedding"), ("audio", "Audio"), ("moderation", "Moderation"), ("other", "Other")
    ];

    public static (string Key, string Label) Type(CatalogItem model) =>
        Types.FirstOrDefault(entry => entry.Key == model.Type, Types[^1]);

    public static bool Matches(CatalogItem model, string capability) => capability == "all" || Type(model).Key == capability
        || (capability is "realtime" or "agent" || capability == "voice" && model.Type == "speech")
            && model.Tags.Contains(capability, StringComparer.OrdinalIgnoreCase);

    public static (string Key, string Label, CatalogItem[] Models)[] ProviderGroups(string providerId, IEnumerable<CatalogItem> catalog)
    {
        var models = catalog.Where(model => string.Equals(ReplyIdentity.ProviderId(ChatTarget.Gateway, model), providerId, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(model => (model.Id, Type(model).Key)).ToArray();
        return Types.Select(type => (type.Key, type.Label, Models: models.Where(model => Matches(model, type.Key)).ToArray()))
            .Where(group => group.Models.Length > 0).ToArray();
    }

    public static IEnumerable<(string Key, string Label)> Tabs(IReadOnlyList<CatalogItem> models)
    {
        yield return ("all", "All");
        yield return ("agent", "Agent");
        yield return ("voice", "Voice");
        var available = models.Select(model => Type(model).Key).ToHashSet(StringComparer.Ordinal);
        available.Add("realtime"); // Discoverable even on a connection with no realtime models.
        foreach (var type in Types)
            if (available.Contains(type.Key)) yield return type;
    }
}
